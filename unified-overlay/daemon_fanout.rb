# Daemon fan-out: pushes server-side unified edits into every LIVE copy of the affected table
# under D:\service (findings/daemon-data-layout.md):
#   - the three full gamedaemon trees (GameDaemon01/ArenaDaemon01/DungeonDaemon01
#     data/GameData_GARENA.zip/...) -- independent file copies of the tree we edit via
#     D:\server-files - Copy; found the hard way that quest surgery had only patched the Copy.
#   - the six projection daemons (achievement/duelbot/arenalobby/craft/market/ranking), which
#     carry COLUMN SUBSETS of the same tables -- we only touch attributes the projection
#     actually has (surgical per-record attribute edit), so daemon-exclusive columns, row
#     subsets and formatting are preserved untouched.
# Values are supplied by the caller (read back from the SQLite server tables AFTER write-back,
# so projections receive the same possibly-ref-translated server encoding as gamedaemon).
#
# Used by writeback-targeted.rb (table edits) and writeback-quest.rb (quest surgery fan-out).

SERVICE_ROOT = 'D:/service'.freeze

# basename (lowercase) -> [absolute paths]; built once per process.
def daemon_file_index
  $daemon_index ||= begin
    h = Hash.new { |hash, k| hash[k] = [] }
    Dir.glob("#{SERVICE_ROOT}/*/data/**/*.xml").each do |f|
      h[File.basename(f).downcase] << f
    end
    h
  end
end

# All live copies of a table by basename (matched against the gamedaemon source file's name).
def daemon_copies_of(source_path)
  daemon_file_index[File.basename(source_path).downcase]
end

# All live copies of a file given just its basename (e.g. "questdata.947.xml" also matches the
# daemons' CamelCase "Quest/QuestData.947.xml").
def daemon_copies_by_basename(basename)
  daemon_file_index[basename.downcase]
end

# Surgical per-record attribute edit. key_attrs: e.g. {"alias"=>"X"} or {"id"=>"1476","level"=>"1"}.
# Only replaces attr="..." on the record line whose key attributes all match; leaves everything
# else (other records, daemon-exclusive attrs, comments, formatting) byte-identical.
# Returns :patched, :noop, :no_attr (projection strips this column), :no_row, or :error.
def surgical_attr_edit(path, key_attrs, attr, value)
  raw = File.binread(path)
  wanted = key_attrs.map { |k, v| "#{k}=\"#{v}\"" }
  lines = raw.split("\n", -1)
  seen_key_row = false
  patched = false
  lines.each_with_index do |line, i|
    next unless wanted.all? { |w| line.include?(w) }
    next unless line.include?("<")
    seen_key_row = true
    marker = "#{attr}=\""
    pos = line.index(marker)
    if pos.nil?
      # this projection row doesn't carry the column; keep scanning for another key row
      next
    end
    vend = line.index('"', pos + marker.length)
    cur = line[pos + marker.length...vend]
    return :noop if cur == value
    lines[i] = line[0...pos + marker.length] + value.to_s.gsub('"', '&quot;') + line[vend..-1]
    patched = true
  end
  return :no_row unless seen_key_row
  return :noop unless patched # key rows exist but none carry the attr (column-stripped projection)
  File.binwrite(path, lines.join("\n"))
  :patched
rescue StandardError => e
  warn "fanout: error patching #{path}: #{e.message}"
  :error
end
