#!/usr/bin/env ruby
# Derives families.json for gen_unified_sql.rb from the schema dump.
# Auto-matches client_*/server_* name pairs, then applies explicit overrides
# for families with special keys or multi-table sides.
require 'json'

lines = File.readlines(File.join(__dir__, 'schema-dump.txt')).map(&:chomp)
names = lines.map { |l| l.match(/^-- table: (\S+)/) { |m| m[1] } }.compact

cols = {}
lines.each do |l|
  m = l.match(/^CREATE TABLE "([^"]+)" \((.*)\)\s*$/)
  next unless m
  cols[m[1]] = m[2].scan(/"([^"]+)"/).flatten - %w[_row _attr_order _close_space]
end

client = names.select { |n| n.start_with?('client_') }.sort
server = names.select { |n| n.start_with?('server_') }.sort

# item families already bootstrapped from client_item_* lineage (keep verbatim)
ITEMS = {
  'weapon'    => { key_cols: %w[id level], client: ['client_item_weapon'],    server: %w[server_weapondata_live server_weapondata_default] },
  'accessory' => { key_cols: %w[id level], client: ['client_item_accessory', 'config_accessorydata_default'], server: ['server_accessorydata_live'] },
  'gem'       => { key_cols: %w[id level], client: ['client_item_gem'],       server: ['server_gemdata_default'] },
  'costume'   => { key_cols: %w[id level], client: ['client_item_costume'],   server: ['server_costumedata_live'] },
  'grocery'   => { key_cols: %w[id level], client: ['client_item_grocery'],   server: ['server_grocerydata_live'] },
}.freeze

EXPLICIT = {
  # server splits skill3 across many files; client is the 3-table datafile dump split.
  # No id on the server side -> alias is the join key (client skill3 tables have alias too).
  'skill3'  => { key_cols: %w[alias],
                 client: %w[client_skill3_active_skill client_skill3_passive_skill client_skill3_action],
                 server: server.select { |s| s =~ /\Aserver_skill3data_/ }.sort },
  'npc'     => { key_cols: %w[alias], client: ['client_npc'],  server: ['server_npcdata'] },
  'pcskill3'=> { key_cols: %w[alias], client: ['client_pcskill3'], server: ['server_pcskill3data'] },
  'stance'  => { key_cols: %w[stance-type], client: ['client_stance'], server: ['server_stancedata'] },
}.freeze

def key_for(ct, st)
  if ct.include?('id') && ct.include?('level') && st.include?('id') && st.include?('level')
    %w[id level]
  elsif ct.include?('id') && st.include?('id')
    %w[id]
  elsif ct.include?('alias') && st.include?('alias')
    %w[alias]
  end
end

families = {}
ITEMS.each { |k, v| families[k] = v.merge(entity_type: k) }

# auto-derive for name-matched pairs
norm = ->(n) { n.sub(/_(live|default|default_new)$/,'').sub(/data$/,'') }
client.each do |ct|
  base = ct.sub('client_','')
  cn = norm.(base)
  candidates = server.select { |s| norm.(s.sub('server_','')) == cn }
  next if candidates.empty?
  primary = candidates.find { |s| s.end_with?('_live') } || candidates.find { |s| s.end_with?('_default') } || candidates.sort.first
  next if families.key?(base)
  key = key_for(cols[ct], cols[primary])
  next unless key
  families[base] = { entity_type: base, key_cols: key, client: [ct], server: [primary] }
end

EXPLICIT.each { |k, v| families[k] = v.merge(entity_type: k) }

File.write(File.join(__dir__, 'families.json'), JSON.pretty_generate(families.values))
puts "families: #{families.size}"
puts families.values.sort_by { |f| f[:entity_type] }.map { |f|
  format('%-24s key=%-22s c:%-2d s:%-2d', f[:entity_type], f[:key_cols].join('+'), f[:client].size, f[:server].size)
}
