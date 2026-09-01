#!/usr/bin/env ruby
# Targeted write-back: pushes ONLY pending edits (unified_attr.edited=1) into their target
# tables — fast instead of the ~10-minute full unified-writeback.sql. Handles:
#   - quest / quest_mission  -> delegates to writeback-quest.rb (file surgery + blobs)
#   - zone families          -> server table name derived from the zone id in the key
#   - families.json families -> ONE set-based UPDATE per (entity_type, attr, table), joined to
#                               unified_attr by rebuilding key_json from the table's key columns.
# Ref-encoded attrs (findings/zone-ref-encoding-client-vs-server.md): the overlay's canonical
# value is the CLIENT encoding (alias, or 'id:variant'); writing to a SERVER table translates
# back to the numeric id via the mapping table, so each side keeps its own convention.
# Usage: ruby writeback-targeted.rb <db>
require 'json'
require 'open3'

DB = ARGV[0] || 'D:/bnsfindings/scratch/bns-data.sqlite'
DIR = File.dirname(__FILE__)
DOTNET = 'C:/RE/dotnet10sdk/dotnet.exe'
LOADER = File.expand_path('../bns-xml-loader/bin/Release/net10.0/bns-xml-loader.dll', DIR)
ENV['DOTNET_ROOT'] ||= 'C:/RE/dotnet10sdk'

# zone families: server table name is derived from the zone id inside the key
ZONE_FAMILIES = {
  'zone'          => { keys: %w[id],       server_type: 'zonedata',         client: 'client_zone',         client_keys: %w[id] },
  'zone-area'     => { keys: %w[zone id],  server_type: 'zoneareadata',     client: 'client_zonearea',     client_keys: %w[zone id] },
  'zone-basecamp' => { keys: %w[zone id],  server_type: 'zonebasecampdata', client: 'client_zonebasecamp', client_keys: %w[zone id] },
  'zone-campfire' => { keys: %w[zone id],  server_type: 'zonecampfiredata', client: 'client_zonecampfire', client_keys: %w[zone id] },
}.freeze

# Ref-encoded attrs: which mapping table turns the canonical (client) value back into the
# server-side encoding, and what form the server value takes.
#   :id       -> m.id                              (server stores the target row's numeric id)
#   :zone_dot -> m.zone || '.' || m.id             (server stores '<zone>.<record-id>')
# Verified per-attr against the .dll-shipped TableDefs (all are type=ref) AND the server's own
# dominant convention (findings/zone-ref-encoding-client-vs-server.md). stance/effect-* and
# fielditem/target-first-filter-* deliberately NOT here: their server and client values point
# at genuinely different target rows (real conflicts, not encodings).
REF_TRANSLATIONS = {
  %w[zone area]                 => ['client_map_area',    :id],
  %w[zone basecamp]             => ['client_zonebasecamp', :zone_dot],
  %w[zone phase-zone]           => ['client_zone',         :id],
  %w[zone-basecamp area]        => ['client_zonearea',    :zone_dot],
  %w[cave2 zone]                => ['client_zone',        :id],
  %w[cave zone]                 => ['client_zone',        :id],
  %w[duel zone]                 => ['client_zone',        :id],
  %w[npc faction]               => ['client_faction',     :id],
  %w[faction hostile-faction]   => ['client_faction',     :id],
  %w[teleport activated-faction] => ['client_faction',    :id],
  # distributed tables -- maps are materialized as views (see alias-map-views.sql)
  %w[stance effect]             => ['v_effect_alias',     :id],
  %w[fielditem target-first-filter] => ['v_filter_alias',  :id],
}.freeze

def ref_translation(etype, attr)
  REF_TRANSLATIONS.each do |(t, a), spec|
    return { table: spec[0], form: spec[1] } if etype == t && (a == attr || attr =~ /\A#{Regexp.escape(a)}-\d+\z/)
  end
  nil
end

def run_query(sql)
  out, _err, _st = Open3.capture3(DOTNET, LOADER, 'query', DB, sql)
  lines = out.lines.map(&:chomp)
  (lines[1..-1] || []).reject(&:empty?).map { |l| l.split("\t") }
end

def parse_key(key_json)
  h = {}
  key_json.scan(/"([^"]+)":"([^"]*)"/) { |k, v| h[k] = v }
  h
end

# Column cache: one sqlite_master query for ALL tables (parsed from CREATE TABLE) instead of a
# ~300ms dotnet spawn per pragma_table_info — the zone families alone span 1,100+ per-zone
# tables, which made bulk zone write-backs take 9+ minutes just on column lookups.
COLS = begin
  h = {}
  run_query('SELECT name, sql FROM sqlite_master WHERE type=\'table\'').each do |name, sql|
    s = sql.to_s
    inner = s[s.index('(') + 1..s.rindex(')') - 1] rescue nil
    next unless inner
    h[name] = inner.split(',').map do |c|
      c.strip[/^"([^"]+)"/, 1] || c.strip[/^([A-Za-z_][\w-]*)/, 1]
    end.compact
  end
  h
end

def update_stmt(table, keys, keyvals, attr, value, etype, key_json)
  nv = value.to_s.gsub("'", "''")
  where = keys.map { |k| %("#{table}"."#{k}"='#{keyvals[k].gsub("'", "''")}') }.join(' AND ')
  kj = key_json.gsub("'", "''")
  # The guard compares the table against the value actually WRITTEN (nv, which may be a
  # translated ref id) -- comparing against the raw unified value would skip re-translating
  # a table that a pre-translation write-back had already filled with the canonical alias.
  <<~SQL
    UPDATE "#{table}" SET "#{attr}"='#{nv}',
      _attr_order = CASE WHEN _attr_order IS NULL THEN _attr_order WHEN instr(','||_attr_order||',', ',#{attr},') > 0 THEN _attr_order ELSE _attr_order || ',#{attr}' END
    WHERE #{where}
      AND EXISTS (SELECT 1 FROM unified_attr u WHERE u.entity_type='#{etype}' AND u.attr='#{attr}' AND u.key_json='#{kj}' AND u.edited=1)
      AND IFNULL("#{table}"."#{attr}",'') <> '#{nv}';
  SQL
end

# Rebuild the overlay's key_json from a table's key columns, e.g. for key_cols [id, level]:
#   '{' || '"id":"' || "t"."id" || '"' || ',' || '"level":"' || "t"."level" || '"' || '}'
# (each part closes its own quote -- joining without them produced {"id":"700001,"level":"1"}
# and the updates silently matched 0 rows). Must match how gen_unified_sql.rb built keys.
def key_json_expr(key_cols)
  parts = key_cols.map { |kc| "'\"#{kc}\":\"' || \"t\".\"#{kc}\" || '\"'" }
  "'{' || " + parts.join(" || ',' || ") + " || '}'"
end

# Set-based UPDATE. value_expr overrides the plain u.value pull -- used for ref-encoded attrs
# whose server copy must receive the id / zone.id form instead of the canonical alias.
def set_based_update(tbl, etype, attr, key_cols, server_side: false)
  a = attr.gsub("'", "''")
  kj = key_json_expr(key_cols)
  if server_side && (ref = ref_translation(etype, attr))
    map_expr = case ref[:form]
               when :zone_dot then "(SELECT m.zone || '.' || m.id FROM \"#{ref[:table]}\" m WHERE m.alias = u.value)"
               else "(SELECT m.id FROM \"#{ref[:table]}\" m WHERE m.alias = u.value)"
               end
    value_expr = "(SELECT CASE
        WHEN u.value NOT GLOB '*[^0-9]*' THEN u.value
        WHEN u.value LIKE '%:%' THEN substr(u.value, 1, instr(u.value, ':') - 1)
        ELSE IFNULL(#{map_expr}, u.value)
      END
      FROM unified_attr u WHERE u.entity_type='#{etype}' AND u.attr='#{a}' AND u.key_json = #{kj})"
  else
    value_expr = "(SELECT u.value FROM unified_attr u WHERE u.entity_type='#{etype}' AND u.attr='#{a}' AND u.key_json = #{kj})"
  end
  <<~SQL
    UPDATE "#{tbl}" AS t SET
      "#{attr}" = #{value_expr},
      _attr_order = CASE WHEN _attr_order IS NULL THEN _attr_order WHEN instr(','||_attr_order||',', ',#{attr},') > 0 THEN _attr_order ELSE _attr_order || ',#{attr}' END
    WHERE EXISTS (SELECT 1 FROM unified_attr u WHERE u.entity_type='#{etype}' AND u.attr='#{a}' AND u.key_json = #{kj} AND u.edited=1)
      AND IFNULL(t."#{attr}",'') <> IFNULL(#{value_expr}, '');
  SQL
end

# Ruby-side translation for the per-edit zone path (same rules as the SQL CASE above).
TRANS = {}
TRANS_ZONE_DOT = {}
def trans_value(etype, attr, value)
  ref = ref_translation(etype, attr)
  return value unless ref
  v = value.to_s
  return v if v.match?(/\A\d+\z/)
  return v.split(':', 2)[0] if v.include?(':')
  if ref[:form] == :zone_dot
    TRANS_ZONE_DOT[ref[:table]] ||= run_query("SELECT zone, id, alias FROM \"#{ref[:table]}\"").to_h { |r| [r[2], "#{r[0]}.#{r[1]}"] }
    TRANS_ZONE_DOT[ref[:table]][v] || v
  else
    TRANS[ref[:table]] ||= run_query("SELECT id, alias FROM \"#{ref[:table]}\"").to_h { |r| [r[1], r[0]] }
    TRANS[ref[:table]][v] || v
  end
end

edits = run_query('SELECT entity_type, key_json, attr, value FROM unified_attr WHERE edited=1;')
if edits.empty?
  puts 'no pending edits.'
  exit 0
end
puts "pending edits: #{edits.size}"

quest_edits, other_edits = edits.partition { |e| %w[quest quest_mission].include?(e[0]) }
if quest_edits.any?
  puts 'delegating quest/mission edits to writeback-quest.rb ...'
  _out, err, st = Open3.capture3('ruby', File.join(DIR, 'writeback-quest.rb'), DB)
  puts err unless st.success?
  abort "writeback-quest.rb failed: #{err[0, 300]}" unless st.success?
end

families = JSON.parse(File.read(File.join(DIR, 'families.json')))
fam_by_type = families.map { |f| [f['entity_type'], f] }.to_h

# group up-front: families -> {etype => {attr => n}}, zones -> per-edit rows (server table varies per key)
fam_edits = Hash.new { |h, k| h[k] = Hash.new(0) }
zone_rows = []
unmapped = {}
other_edits.each do |etype, key_json, attr, _value|
  if ZONE_FAMILIES.key?(etype)
    zone_rows << [etype, key_json, attr]
  elsif fam_by_type.key?(etype)
    fam_edits[etype][attr] += 1
  else
    unmapped[etype] = true
  end
end
unmapped.keys.each { |t| puts "WARN: no write-back mapping for entity_type '#{t}' (edits kept pending)" }

sql = ['BEGIN;']
handled = []

fam_edits.each do |etype, by_attr|
  fam = fam_by_type[etype]
  key_cols = fam['key_cols']
  fam['server'].each do |tbl|
    cols = COLS[tbl]
    next if cols.nil? || cols.empty?
    by_attr.each do |attr, n|
      next unless cols.include?(attr)
      sql << set_based_update(tbl, etype, attr, key_cols, server_side: true)
      handled << "#{etype}/#{attr} -> #{tbl} (#{n} edits#{ref_translation(etype, attr) ? ', ref-translated' : ''})"
    end
  end
  fam['client'].each do |tbl|
    cols = COLS[tbl]
    next if cols.nil? || cols.empty?
    by_attr.each do |attr, n|
      next unless cols.include?(attr)
      sql << set_based_update(tbl, etype, attr, key_cols, server_side: false)
      handled << "#{etype}/#{attr} -> #{tbl} (#{n} edits)"
    end
  end
end

fanout_zone = [] # [server_table, key_attrs, attr, translated_value] collected by the zone loop
zone_rows.each do |etype, key_json, attr|
  zf = ZONE_FAMILIES[etype]
  kv = parse_key(key_json)
  zone = etype == 'zone' ? kv['id'] : kv['zone']
  value = edits.find { |e| e[0] == etype && e[1] == key_json && e[2] == attr }[3]
  stable = "server_#{zone}_#{zf[:server_type]}_#{zone}"
  [[stable, zf[:keys], true], [zf[:client], zf[:client_keys], false]].each do |tbl, keys, srv|
    next if COLS[tbl].to_a.empty? || !COLS[tbl].include?(attr)
    v = srv ? trans_value(etype, attr, value) : value
    sql << update_stmt(tbl, keys, kv, attr, v, etype, key_json)
    handled << "#{etype}/#{attr} -> #{tbl}#{srv ? ' (ref-translated)' : ''}"
    # remember the server-side (translated) value for the daemon fan-out below
    fanout_zone << [stable, kv.select { |k, _| zf[:keys].include?(k) }, attr, v] if srv
  end
end

if sql.size > 1
  sql << 'COMMIT;'
  tmp = File.join(DIR, 'targeted_wb.tmp.sql')
  File.binwrite(tmp, sql.join("\n"))
  _out, err, st = Open3.capture3(DOTNET, LOADER, 'script', DB, tmp)
  abort "write-back failed: #{err[0, 300]}" unless st.success?
  puts handled.first(10)
  puts "(#{handled.size} table updates)" if handled.size > 10
end

# ---- Daemon fan-out (findings/daemon-data-layout.md) ----
# The live daemons under D:\service keep their own copies of these tables (three full
# gamedaemon trees + six column-subset projections). SQLite is now the post-translation
# server-side truth, so read final values back from it and surgically patch every copy --
# projections only receive attributes they actually carry; daemon-exclusive columns,
# row subsets and formatting are untouched.
require_relative 'daemon_fanout'
fanout_patched = 0
fanout_reports = []
$source_path_cache = {}
def server_source_path(table)
  $source_path_cache[table] ||= run_query("SELECT source_path FROM _bns_table_meta WHERE table_name='#{table}'").flatten.first
end

# families: batch-read each (server table, attr) column and index by key tuple
fam_edits.each do |etype, by_attr|
  fam = fam_by_type[etype]
  key_cols = fam['key_cols']
  fam['server'].each do |tbl|
    cols = COLS[tbl]
    next if cols.nil? || cols.empty?
    src = server_source_path(tbl)
    copies = src ? daemon_copies_of(src) : []
    next if copies.empty?
    by_attr.each do |attr, _n|
      next unless cols.include?(attr)
      sel = key_cols.map { |c| %("#{c}") }.join(', ') + ", \"#{attr}\""
      rows = run_query("SELECT #{sel} FROM \"#{tbl}\" WHERE \"#{attr}\" IS NOT NULL AND \"#{attr}\" <> ''")
      idx = {}
      rows.each { |r| idx[r[0, key_cols.size]] = r[key_cols.size] }
      edits.select { |e| e[0] == etype && e[2] == attr }.each do |e|
        kv = parse_key(e[1])
        tuple = key_cols.map { |c| kv[c] }
        v = idx[tuple]
        next if v.nil?
        copies.each do |dpath|
          st2 = surgical_attr_edit(dpath, kv.select { |k, _| key_cols.include?(k) }, attr, v)
          if st2 == :patched
            fanout_patched += 1
            fanout_reports << "#{etype}/#{attr} -> #{dpath.sub(SERVICE_ROOT + '/', '')}"
          end
        end
      end
    end
  end
end

# zone families: values already translated above
fanout_zone.each do |stable, key_attrs, attr, v|
  src = server_source_path(stable)
  next unless src
  daemon_copies_of(src).each do |dpath|
    st2 = surgical_attr_edit(dpath, key_attrs, attr, v)
    if st2 == :patched
      fanout_patched += 1
      fanout_reports << "#{stable}/#{attr} -> #{dpath.sub(SERVICE_ROOT + '/', '')}"
    end
  end
end

if fanout_patched.positive?
  puts fanout_reports.first(10)
  puts "(daemon fan-out: #{fanout_patched} file patches)" if fanout_reports.size > 10
end

# reset flags only for types we actually handled (unmapped types stay pending)
types = (fam_edits.keys + zone_rows.map(&:first)) - unmapped.keys
unless types.empty?
  tl = types.map { |t| "'#{t}'" }.join(',')
  reset = File.join(DIR, 'targeted_wb_reset.tmp.sql')
  File.binwrite(reset, "UPDATE unified_attr SET edited=0 WHERE entity_type IN (#{tl});\n")
  _o, _e, s = Open3.capture3(DOTNET, LOADER, 'script', DB, reset)
  abort 'flag reset failed' unless s.success?
end
puts 'targeted write-back complete.'
