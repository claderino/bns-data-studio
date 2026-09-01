#!/usr/bin/env ruby
# Targeted write-back for quest-family edits (entity_type='quest').
#   client side: xmldat_quest_questdata_<id> are normal tabular tables -> plain UPDATEs
#   server side: server_questdata_<id> are raw XML blobs -> surgical attribute edit inside
#                the <quest ...> start tag on the source file (verbatim round-trip preserved),
#                file written back to disk AND the DB blob updated.
# Usage: ruby writeback-quest.rb <db-path>
require 'json'
require 'open3'

DB = ARGV[0] || 'D:/bnsfindings/scratch/bns-data.sqlite'
LOADER = File.expand_path('../bns-xml-loader/bin/Release/net10.0/bns-xml-loader.dll', File.dirname(__FILE__))
DOTNET = 'C:/RE/dotnet10sdk/dotnet.exe'
ENV['DOTNET_ROOT'] ||= 'C:/RE/dotnet10sdk'
# GUI-owned server working tree (matches AppConfig.ServerWorkingTree) -- quest surgery edits files
# HERE so the tree /api/deploy-server syncs into the live daemons carries them (the live daemon
# copies still get them immediately via the fan-out below). D:\server-files - Copy is a frozen
# reference copy now, not a write target.
SERVER_DIR = 'D:/bnsfindings/scratch/gui-workingtree/server-files/quest'
# GUI-owned unpacked xml.dat tree (client-dat\, matches AppConfig.ClientQuestSourceRoot) -- quest
# surgery edits files HERE and /api/build-client's reseed carries them into the template. The
# game folder's own unpacked trees are gone by design; only Deploy touches the install.
CLIENT_DIR = 'D:/bnsfindings/scratch/gui-workingtree/client-dat/xml.dat.files/quest'

def run_query(sql)
  out, _err, _st = Open3.capture3(DOTNET, LOADER, 'query', DB, sql)
  lines = out.lines.map(&:chomp)
  # stdout = header line + data rows (the "(N rows)" line goes to stderr)
  rows = lines[1..-1] || []
  rows.reject(&:empty?).map { |l| l.split("\t") }
end

def xml_attr_edit(content, element_re, attr, xml_val)
  # surgically edit attr inside the first start tag matching element_re; byte-preserving elsewhere
  m = content.match(element_re)
  return nil unless m
  start_tag = m.begin(0)
  close = content.index(/>/, start_tag)
  region = content[start_tag...close]
  if region =~ /(\s)#{Regexp.escape(attr)}="[^"]*"/
    new_region = region.sub(/(\s)#{Regexp.escape(attr)}="[^"]*"/, "\\1#{attr}=\"#{xml_val}\"")
  else
    new_region = region.sub(/\s*\/?\z/, " #{attr}=\"#{xml_val}\"")
  end
  content[0...start_tag] + new_region + content[close..-1]
end

def refresh_blob(sql, table, new_content)
  cols = run_query("SELECT name FROM pragma_table_info('#{table}')").flatten
  if cols.include?('raw_content')
    blob = new_content.gsub("'", "''")
    sql << "UPDATE \"#{table}\" SET raw_content='#{blob}';"
    true
  else
    false
  end
end

edits = run_query("SELECT entity_type, key_json, attr, value FROM unified_attr WHERE entity_type IN ('quest','quest_mission') AND edited=1;")
if edits.empty?
  puts 'no pending quest/mission edits.'
  exit 0
end
puts "pending edits: #{edits.size}"

client_tables = run_query("SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'xmldat\\_quest\\_questdata\\_%' ESCAPE '\\'").flatten
client_cols = {}
sql = []
sql << 'BEGIN;'

edits.each do |etype, key_json, attr, value|
  id = key_json[/\"id\":\"(\d+)\"/, 1] || key_json[/\"id":"([^"]*)"/, 1]
  quest_id = etype == 'quest_mission' ? key_json[/\"quest\":\"(\d+)\"/, 1] : id
  abort "cannot parse ids from #{key_json}" unless id && quest_id
  xml_val = value.to_s.gsub('&', '&amp;').gsub('<', '&lt;').gsub('>', '&gt;').gsub('"', '&quot;')
  # the start tag this edit targets: the quest's own tag, or the mission's tag by id
  tag_re = etype == 'quest_mission' ? /<mission\s+[^>]*\bid="#{Regexp.escape(id)}"/ : /<quest[\s>]/
  label = etype == 'quest_mission' ? "quest #{quest_id} mission #{id}" : "quest #{id}"

  if etype == 'quest'
    # client side: tabular quest tables get column updates; mission-bearing (raw) quests
    # are handled below together with the client file edit
    ctable = "xmldat_quest_questdata_#{id}"
    if client_tables.include?(ctable)
      client_cols[ctable] ||= run_query("SELECT name FROM pragma_table_info('#{ctable}')").flatten
      if client_cols[ctable].include?(attr) && !client_cols[ctable].include?('raw_content')
        nv = value.to_s.gsub("'", "''")
        sql << "UPDATE \"#{ctable}\" SET \"#{attr}\"='#{nv}',"
        sql << "  _attr_order = CASE WHEN _attr_order IS NULL THEN _attr_order WHEN instr(','||_attr_order||',', ',#{attr},') > 0 THEN _attr_order ELSE _attr_order || ',#{attr}' END"
        sql << " WHERE EXISTS (SELECT 1 FROM unified_attr u WHERE u.entity_type='quest' AND u.attr='#{attr}' AND u.key_json='{\"id\":\"#{id}\"}' AND u.edited=1 AND IFNULL(u.value,'') <> IFNULL(\"#{ctable}\".\"#{attr}\",''));"
      end
    end
  else
    # mission edit: client file surgical edit + client raw blob refresh
    cpath = Dir.glob(File.join(CLIENT_DIR, "questdata.#{quest_id}.xml")).first
    if cpath
      ccontent = File.binread(cpath).force_encoding('UTF-8')
      cnew = xml_attr_edit(ccontent, tag_re, attr, xml_val)
      if cnew
        File.binwrite(cpath, cnew)
        refresh_blob(sql, "xmldat_quest_questdata_#{quest_id}", cnew)
        puts "client quest #{quest_id} mission #{id}: #{attr} -> #{value.inspect} (#{File.basename(cpath)} + DB blob)"
      else
        puts "WARN: client #{cpath}: target tag not found"
      end
    else
      puts "WARN: no client file for quest #{quest_id}"
    end
  end

  # server side: the DISK FILE is always surgically edited (quests live as files for the
  # server). Quest DB tables are MIXED MODE -- retired/flat quests loaded as normal tabular
  # tables (columns), mission-bearing ones as raw XML blobs (raw_content) -- the DB gets
  # whichever update matches its mode.
  stable = "server_questdata_#{quest_id}"
  candidates = Dir.glob(File.join(SERVER_DIR, "questdata.#{quest_id}.xml")) +
               Dir.glob(File.join(SERVER_DIR, "QuestData.#{quest_id}.xml"))
  if candidates.empty?
    puts "WARN: no server file for quest #{quest_id}"
    next
  end
  path = candidates.first
  content = File.binread(path).force_encoding('UTF-8')
  new_content = xml_attr_edit(content, tag_re, attr, xml_val)
  if new_content.nil?
    puts "WARN: server #{path}: target tag not found"
    next
  end
  File.binwrite(path, new_content)
  # Fan-out: the same quest file exists as INDEPENDENT copies under D:\service (the three live
  # gamedaemon trees' quest/ dirs + AchievementDaemon/data/Quest) -- patch them identically or
  # the live daemons keep serving the pre-edit quest.
  require_relative 'daemon_fanout'
  daemon_copies_by_basename("questdata.#{quest_id}.xml").each do |dpath|
    dcontent = File.binread(dpath).force_encoding('UTF-8')
    dnew = xml_attr_edit(dcontent, tag_re, attr, xml_val)
    if dnew
      File.binwrite(dpath, dnew)
      puts "  fan-out: #{dpath.sub(SERVICE_ROOT + '/', '')}"
    end
  end
  scols = run_query("SELECT name FROM pragma_table_info('#{stable}')").flatten
  if refresh_blob(sql, stable, new_content)
    puts "server #{label}: #{attr} -> #{value.inspect} (#{File.basename(path)} + DB blob)"
  elsif etype == 'quest' && scols.include?(attr)
    nv = value.to_s.gsub("'", "''")
    sql << "UPDATE \"#{stable}\" SET \"#{attr}\"='#{nv}',"
    sql << "  _attr_order = CASE WHEN _attr_order IS NULL THEN _attr_order WHEN instr(','||_attr_order||',', ',#{attr},') > 0 THEN _attr_order ELSE _attr_order || ',#{attr}' END"
    sql << " WHERE EXISTS (SELECT 1 FROM unified_attr u WHERE u.entity_type='quest' AND u.attr='#{attr}' AND u.key_json='{\"id\":\"#{quest_id}\"}' AND u.edited=1 AND IFNULL(u.value,'') <> IFNULL(\"#{stable}\".\"#{attr}\",''));"
    puts "server #{label}: #{attr} -> #{value.inspect} (tabular #{stable})"
  else
    puts "WARN: server #{label}: no writable DB target (raw file updated)"
  end
end

sql << 'COMMIT;'
tmp = File.join(File.dirname(__FILE__), 'quest_wb.tmp.sql')
# binwrite, NOT File.write: text mode translates \n -> \r\n on Windows, and the SQL literals here
# inline whole XML blobs -- CRLF content became \r\r\n inside every quest blob written this way
# (found 2026-09-01; questdata.947/1001/101 blobs repaired in the DB afterwards).
File.binwrite(tmp, sql.join("\n") + "\n")
_out, err, st = Open3.capture3(DOTNET, LOADER, 'script', DB, tmp)
abort "write-back script failed: #{err[0, 300]}" unless st.success?
# reset quest edit flags (script mode -- query mode expects a result set)
reset = File.join(File.dirname(__FILE__), 'quest_wb_reset.tmp.sql')
File.binwrite(reset, "UPDATE unified_attr SET edited=0 WHERE entity_type IN ('quest','quest_mission');\n")
_out2, err2, st2 = Open3.capture3(DOTNET, LOADER, 'script', DB, reset)
abort "flag reset failed: #{err2[0, 300]}" unless st2.success?
puts 'quest write-back complete.'
