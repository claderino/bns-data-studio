// bns-xml-loader: generic loader for BnS's attribute-based <table><record .../></table> XML files
// (server-files, datafile.bin/localfile.bin dumps, config.dat payloads -- they all use the same shape)
// into one shared SQLite database, one table per source file, columns auto-discovered from whatever
// attributes actually appear. Built to eventually cover every XML this project cares about, not just
// items -- point it at any directory and it just works, no per-table-family code needed.
//
// Usage: bns-xml-loader <db-path> <table-prefix> <file-or-dir> [file-or-dir ...] [--recursive]
//
// Table naming: <prefix>_<relative-path-with-slashes-as-underscores, extension stripped>, sanitized to
// [A-Za-z0-9_]. E.g. prefix "server" + D:\server-files\weapondata_live.xml -> "server_weapondata_live".
// Re-running drops and recreates any table it touches, so it's safe to re-run after adding new files.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Data.Sqlite;

class Program
{
    static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "query")
        {
            // No sqlite3 CLI is installed on this box -- this doubles as one.
            // Usage: bns-xml-loader query <db-path> "<sql>"
            if (args.Length < 3) { Console.WriteLine("Usage: bns-xml-loader query <db-path> \"<sql>\""); return 1; }
            return RunQuery(args[1], args[2]);
        }

        if (args.Length >= 1 && args[0] == "script")
        {
            // Runs a multi-statement .sql file (e.g. building a joined/materialized table) via ExecuteNonQuery.
            // Usage: bns-xml-loader script <db-path> <sql-file>
            if (args.Length < 3) { Console.WriteLine("Usage: bns-xml-loader script <db-path> <sql-file>"); return 1; }
            using var sconn = new SqliteConnection($"Data Source={args[1]}");
            sconn.Open();
            using var scmd = sconn.CreateCommand();
            scmd.CommandText = File.ReadAllText(args[2]);
            scmd.ExecuteNonQuery();
            Console.WriteLine($"Script executed: {args[2]}");
            return 0;
        }

                if (args.Length >= 4 && args[0] == "export-tree")
        {
            // Bulk export: every table whose recorded source_path lives under <source-root>, written
            // back under <out-root> preserving subdirectory structure. Mirrors export per table but in
            // one process -- rebuilding the client tables root is ~850 tables and spawning per table
            // was minutes of pure process startup. Optional 5th arg filters table names by prefix.
            // Usage: bns-xml-loader export-tree <db-path> <source-root> <out-root> [table-prefix]
            return ExportTree(args[1], args[2], args[3], args.Length >= 5 ? args[4] : null);
        }

if (args.Length >= 1 && args[0] == "export")
        {
            // Reconstructs a loaded table back into a <table><record .../></table> XML file, using the
            // root-element attrs/comment captured at load time (in _bns_table_meta) plus the data table's
            // own columns (in their original discovery order, via PRAGMA table_info). Round-trip check:
            // export a table, then semantically diff the result against the original source file.
            // Usage: bns-xml-loader export <db-path> <table> <output-file>
            if (args.Length < 4) { Console.WriteLine("Usage: bns-xml-loader export <db-path> <table> <output-file>"); return 1; }
            return ExportTable(args[1], args[2], args[3]);
        }

        if (args.Length < 3)
        {
            Console.WriteLine("Usage: bns-xml-loader <db-path> <table-prefix> <file-or-dir> [file-or-dir ...] [--recursive]");
            Console.WriteLine("       bns-xml-loader query <db-path> \"<sql>\"");
            Console.WriteLine("       bns-xml-loader script <db-path> <sql-file>");
            Console.WriteLine("       bns-xml-loader export <db-path> <table> <output-file>");
            return 1;
        }

        string dbPath = args[0];
        string prefix = args[1];
        bool recursive = args.Contains("--recursive");
        var inputs = args.Skip(2).Where(a => a != "--recursive").ToList();

        var roots = inputs.Where(Directory.Exists).ToList();
        var files = new List<string>();
        foreach (var inp in inputs)
        {
            if (Directory.Exists(inp))
            {
                var opt = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                files.AddRange(Directory.GetFiles(inp, "*.xml", opt));
            }
            else if (File.Exists(inp))
            {
                files.Add(inp);
            }
            else
            {
                Console.WriteLine($"WARN: not found: {inp}");
            }
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        Console.WriteLine($"Found {files.Count} .xml file(s) to load into {dbPath}");

        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var pragma = conn.CreateCommand()) { pragma.CommandText = "PRAGMA journal_mode=WAL;"; pragma.ExecuteNonQuery(); }

        int ok = 0, skipped = 0, failed = 0;
        foreach (var file in files)
        {
            string table = "?";
            try
            {
                table = TableName(prefix, file, roots);
                bool loaded = LoadFile(conn, file, table);
                if (loaded) ok++;
                else { skipped++; Console.WriteLine($"SKIP (no <record> elements found): {file}"); }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL: {file} [{table}] -> {ex.Message}");
            }
        }
        Console.WriteLine($"Done. ok={ok} skipped={skipped} failed={failed} total={files.Count}");
        return failed > 0 ? 2 : 0;
    }

    static int RunQuery(string dbPath, string sql)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        Console.WriteLine(string.Join("\t", names));
        int rows = 0;
        while (reader.Read())
        {
            var vals = Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i) ? "" : reader.GetValue(i)?.ToString() ?? "");
            Console.WriteLine(string.Join("\t", vals));
            rows++;
        }
        Console.Error.WriteLine($"({rows} rows)");
        return 0;
    }

    static string XmlEscapeAttr(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    static List<string> ParseSchemaFieldOrder(string comment)
    {
        var order = new List<string>();
        foreach (var rawLine in comment.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            var m = Regex.Match(line, @"^\S+\s+(\S+)\s*=");
            if (!m.Success) continue;
            var field = m.Groups[1].Value;
            var rm = Regex.Match(field, @"^(.+)-\((\d+)-(\d+)\)$");
            if (rm.Success)
            {
                string baseName = rm.Groups[1].Value;
                int lo = int.Parse(rm.Groups[2].Value), hi = int.Parse(rm.Groups[3].Value);
                for (int n = lo; n <= hi; n++) order.Add($"{baseName}-{n}");
            }
            else
            {
                order.Add(field);
            }
        }
        return order;
    }

    static int ExportTree(string dbPath, string sourceRoot, string outRoot, string tablePrefix)
    {
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            var rows = new List<(string table, string path)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT table_name, source_path FROM _bns_table_meta WHERE source_path IS NOT NULL AND source_path <> ''";
                if (!string.IsNullOrEmpty(tablePrefix))
                    cmd.CommandText += " AND table_name LIKE @p";
                if (!string.IsNullOrEmpty(tablePrefix))
                {
                    var p = cmd.Parameters.Add("@p", SqliteType.Text);
                    p.Value = tablePrefix + "%";
                }
                using var r = cmd.ExecuteReader();
                while (r.Read()) rows.Add((r.GetString(0), r.GetString(1)));
            }
            int done = 0, skipped = 0;
            var rootFull = Path.GetFullPath(sourceRoot);
            foreach (var (table, path) in rows)
            {
                var full = Path.GetFullPath(path);
                if (!full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) { skipped++; continue; }
                var rel = Path.GetRelativePath(rootFull, full);
                var outPath = Path.Combine(outRoot, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
                var rc = ExportTable(dbPath, table, outPath);
                if (rc != 0) Console.WriteLine($"FAIL {table} -> {outPath}");
                else done++;
            }
            Console.WriteLine($"export-tree: {done} tables written under {outRoot} ({skipped} outside root skipped)");
            return 0;
        }
    }

    static int ExportTable(string dbPath, string table, string outputFile)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();

        string rootElement = "table", comment = null, encodingName = "utf-8", indent = "  ", commentIndent = "  ", recordElement = "record", format = "flat";
        bool haveMeta = false, commentBeforeRoot = false, alphabeticalAttrs = true, trailingNewline = false;
        var rootAttrs = new List<string[]>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT root_element, comment, root_attrs_json, encoding, comment_before_root, alphabetical_attrs, indent, comment_indent, record_element, format, trailing_newline FROM _bns_table_meta WHERE table_name = @t;";
            cmd.Parameters.AddWithValue("@t", table);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                haveMeta = true;
                if (!r.IsDBNull(0)) rootElement = r.GetString(0);
                if (!r.IsDBNull(1)) comment = r.GetString(1);
                if (!r.IsDBNull(2)) rootAttrs = JsonSerializer.Deserialize<List<string[]>>(r.GetString(2));
                if (!r.IsDBNull(3)) encodingName = r.GetString(3);
                if (!r.IsDBNull(4)) commentBeforeRoot = r.GetInt64(4) != 0;
                if (!r.IsDBNull(5)) alphabeticalAttrs = r.GetInt64(5) != 0;
                if (!r.IsDBNull(6)) indent = r.GetString(6);
                if (!r.IsDBNull(7)) commentIndent = r.GetString(7);
                if (!r.IsDBNull(8)) recordElement = r.GetString(8);
                if (!r.IsDBNull(9)) format = r.GetString(9);
                if (!r.IsDBNull(10)) trailingNewline = r.GetInt64(10) != 0;
            }
            else
            {
                Console.WriteLine($"WARN: no metadata found for '{table}' (loaded before `export` was added, or table doesn't exist) -- exporting with a bare <table> root, no original attributes/comment, alphabetical attrs, utf-8.");
            }
        }

        if (format == "raw")
        {
            byte[] rawBytes;
            using (var rawConn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly"))
            {
                rawConn.Open();
                using var cmd = rawConn.CreateCommand();
                // Read as BYTES, not TEXT: on this DB the TEXT read path through
                // Microsoft.Data.Sqlite can hand back the value with its first character mangled
                // ('?xml' vs '<?xml') in ways that varied with reader method, connection mode and
                // prior queries on the connection (bisected 2026-09-01, see
                // findings/server-deploy-edit-once-2026-09-01.md). CAST(...AS BLOB) returns the
                // stored UTF-8 bytes verbatim; every raw table is utf-8 (meta encoding), so the
                // bytes ARE the file content. BOM handled at byte level: blob bytes from a normal
                // ingest never carry it (StreamReader with BOM detection consumes it), while blobs
                // refreshed by writeback-quest.rb start with EF BB BF; the file gets exactly one.
                cmd.CommandText = $"SELECT CAST(raw_content AS BLOB) FROM \"{table}\" WHERE _row = 1;";
                using var r = cmd.ExecuteReader();
                rawBytes = r.Read() && !r.IsDBNull(0) ? r.GetFieldValue<byte[]>(0) : null;
            }
            var hasBom = rawBytes is { Length: >= 3 } && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
            var bom = new byte[] { 0xEF, 0xBB, 0xBF };
            File.WriteAllBytes(outputFile, hasBom || rawBytes == null ? rawBytes : bom.Concat(rawBytes).ToArray());
            Console.WriteLine($"Exported (raw passthrough, non-tabular) -> {outputFile}");
            return 0;
        }

        // Column order: server-files sort attributes alphabetically per <record>; client dump files
        // (datafile.bin/localfile.bin/config.dat) preserve a fixed schema-declared order instead, which
        // discovery order (first-seen-across-records) reconstructs. Which applies is detected per-file
        // at load time (see LoadFile) and stored in alphabetical_attrs -- do NOT assume one or the other.
        var columns = new List<string>();
        bool hasAttrOrder = false, hasCloseSpace = false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA table_info(\"{table}\");";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var name = r.GetString(1);
                if (name == "_row") continue;
                if (name == "_attr_order") { hasAttrOrder = true; continue; }
                if (name == "_close_space") { hasCloseSpace = true; continue; }
                columns.Add(name);
            }
        }
        if (columns.Count == 0 && !haveMeta) { Console.WriteLine($"ERROR: table '{table}' not found or has no columns."); return 1; }
        // _attr_order (see LoadFile) records each record's own original attribute sequence -- when
        // present, that's used directly per-row below instead of one global order for the whole table,
        // which is the only way to round-trip a file that mixes conventions across its own records
        // (confirmed 2026-08-22: costumedata_default.xml is ~78% schema-order, ~22% alphabetical, WITHIN
        // the same file). The alphabetical/schema-comment logic below only still applies as a fallback
        // for tables loaded before _attr_order existed.
        if (hasAttrOrder)
        {
            // no global reorder -- per-row order used when writing records below
        }
        else if (alphabeticalAttrs)
        {
            columns.Sort(StringComparer.Ordinal);
        }
        else if (comment != null)
        {
            // Client dump files aren't alphabetical, but their leading schema-doc comment declares every
            // field in the table's real order (one "type name = default [enum]" line per field, with
            // "name-(lo-hi)" meaning fields name-lo..name-hi) -- use that instead of raw discovery order,
            // which can misplace an optional column that's absent from the very first record (confirmed
            //2026-08-22 against item/weapon.xml: "mesh-id-2" isn't on record id=1000, so discovery order
            // pushed it to the end instead of right after "mesh-id" where the schema puts it).
            var schemaOrder = ParseSchemaFieldOrder(comment);
            var rank = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < schemaOrder.Count; i++) if (!rank.ContainsKey(schemaOrder[i])) rank[schemaOrder[i]] = i;
            // Columns the schema doesn't declare (e.g. a leading "type" discriminator) aren't part of the
            // per-field schema at all -- keep those in discovery order, ahead of the declared ones (matches
            // every sample checked so far: undeclared columns are always the record's leading attribute).
            var undeclared = columns.Where(c => !rank.ContainsKey(c)).ToList();
            var declared = columns.Where(c => rank.ContainsKey(c)).OrderBy(c => rank[c]).ToList();
            columns = undeclared.Concat(declared).ToList();
        }

        Encoding enc = encodingName == "utf-16" ? Encoding.Unicode : new UTF8Encoding(true);
        using var writer = new StreamWriter(outputFile, false, enc);
        writer.NewLine = "\r\n";
        writer.WriteLine($"<?xml version=\"1.0\" encoding=\"{encodingName}\"?>");
        // XmlReader normalizes all line endings in comment/text content to bare \n per the XML spec,
        // regardless of what the source file used -- restore \r\n here to match this file's own
        // CRLF convention (confirmed 2026-08-22: the source schema-doc comment in client dump files
        // uses \r\n internally, which XmlReader silently collapsed to \n during load).
        if (comment != null) comment = comment.Replace("\r\n", "\n").Replace("\n", "\r\n");

        var attrText = string.Join(" ", rootAttrs.Select(a => $"{a[0]}=\"{XmlEscapeAttr(a[1])}\""));
        string rootTag = attrText.Length > 0 ? $"<{rootElement} {attrText}>" : $"<{rootElement}>";
        if (comment != null && commentBeforeRoot)
        {
            writer.WriteLine($"<!--{comment}-->");
            writer.WriteLine(rootTag);
        }
        else
        {
            writer.WriteLine(rootTag);
            if (comment != null) writer.WriteLine($"{commentIndent}<!--{comment}-->");
        }

        using (var cmd = conn.CreateCommand())
        {
            var colList = string.Join(", ", columns.Select(c => $"\"{c}\""));
            var extras = new List<string>();
            if (hasAttrOrder) extras.Add("_attr_order");
            if (hasCloseSpace) extras.Add("_close_space");
            string selectList = extras.Count > 0 ? (columns.Count > 0 ? string.Join(", ", extras) + ", " + colList : string.Join(", ", extras)) : colList;
            cmd.CommandText = (columns.Count > 0 || extras.Count > 0) ? $"SELECT {selectList} FROM \"{table}\" ORDER BY _row;" : $"SELECT _row FROM \"{table}\" ORDER BY _row;";
            using var r = cmd.ExecuteReader();
            int rowCount = 0;
            int dataOffset = extras.Count;
            int attrOrderIdx = hasAttrOrder ? extras.IndexOf("_attr_order") : -1;
            int closeSpaceIdx = hasCloseSpace ? extras.IndexOf("_close_space") : -1;
            while (r.Read())
            {
                var sb = new StringBuilder(indent + "<" + recordElement);
                if (hasAttrOrder)
                {
                    var order = r.IsDBNull(attrOrderIdx) ? Array.Empty<string>() : r.GetString(attrOrderIdx).Split(',', StringSplitOptions.RemoveEmptyEntries);
                    var valueByName = new Dictionary<string, string>(columns.Count, StringComparer.Ordinal);
                    for (int i = 0; i < columns.Count; i++)
                        if (!r.IsDBNull(i + dataOffset)) valueByName[columns[i]] = r.GetString(i + dataOffset);
                    foreach (var name in order)
                        if (valueByName.TryGetValue(name, out var val)) sb.Append($" {name}=\"{XmlEscapeAttr(val)}\"");
                }
                else
                {
                    for (int i = 0; i < columns.Count; i++)
                    {
                        if (r.IsDBNull(i + dataOffset)) continue; // attribute wasn't present on this record originally
                        sb.Append($" {columns[i]}=\"{XmlEscapeAttr(r.GetString(i + dataOffset))}\"");
                    }
                }
                bool closeSpace = closeSpaceIdx < 0 || r.IsDBNull(closeSpaceIdx) || r.GetInt64(closeSpaceIdx) != 0;
                sb.Append(closeSpace ? " />" : "/>");
                writer.WriteLine(sb.ToString());
                rowCount++;
            }
            Console.WriteLine($"Exported {rowCount} records, {columns.Count} possible attributes -> {outputFile}");
        }

        // Most source files have no trailing newline after the closing tag, but a couple (e.g.
        // store2data.xml, questrewarddata.xml) genuinely do -- tracked per-file, not assumed.
        if (trailingNewline) writer.WriteLine($"</{rootElement}>");
        else writer.Write($"</{rootElement}>");
        return 0;
    }

    static string TableName(string prefix, string file, List<string> roots)
    {
        string rel = Path.GetFileName(file);
        foreach (var root in roots)
        {
            var full = Path.GetFullPath(root);
            if (Path.GetFullPath(file).StartsWith(full, StringComparison.OrdinalIgnoreCase))
            {
                rel = Path.GetRelativePath(full, file);
                break;
            }
        }
        rel = Path.ChangeExtension(rel, null);
        var name = prefix + "_" + rel;
        name = Regex.Replace(name, @"[^A-Za-z0-9]+", "_").Trim('_').ToLowerInvariant();
        if (name.Length > 0 && char.IsDigit(name[0])) name = "_" + name;
        return name;
    }

    static XmlReaderSettings ReaderSettings() => new XmlReaderSettings
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        CheckCharacters = false,
    };

    static void EnsureMetaTable(SqliteConnection conn)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE IF NOT EXISTS _bns_table_meta (table_name TEXT PRIMARY KEY, root_element TEXT, comment TEXT, root_attrs_json TEXT, source_path TEXT, encoding TEXT, comment_before_root INTEGER, alphabetical_attrs INTEGER, indent TEXT, comment_indent TEXT, record_element TEXT, format TEXT, trailing_newline INTEGER);";
            cmd.ExecuteNonQuery();
        }
        // Older DBs created before these columns existed -- add them if missing. Ignore "duplicate column" errors.
        foreach (var col in new[] { "encoding TEXT", "comment_before_root INTEGER", "alphabetical_attrs INTEGER", "indent TEXT", "comment_indent TEXT", "record_element TEXT", "format TEXT", "trailing_newline INTEGER" })
        {
            try
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"ALTER TABLE _bns_table_meta ADD COLUMN {col};";
                cmd.ExecuteNonQuery();
            }
            catch (SqliteException) { /* column already exists */ }
        }
    }

    // Reads the whole file as text (auto-detecting UTF-8 vs UTF-16 from the BOM, same as the game's own
    // tooling expects) purely to recover things XmlReader doesn't expose: which encoding the source file
    // actually used, and the literal indentation in front of "<record" and "<!--" lines -- tracked
    // separately (confirmed 2026-08-22: factiondata.xml indents its filename comment with 2 spaces but
    // its <record> lines with a literal tab -- the two are not always the same character in this format).
    static (string encodingName, string indent, string commentIndent, string content) SniffFormat(string path, string recordElementName)
    {
        string content;
        Encoding detected;
        using (var sr = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
        {
            content = sr.ReadToEnd();
            detected = sr.CurrentEncoding;
        }
        string encodingName = detected.CodePage == 1200 || detected.CodePage == 1201 ? "utf-16" : "utf-8";

        // Majority vote across every occurrence, not just the first -- confirmed 2026-08-22 that
        // zonenpcspawndata_hookcanyon.xml's very first <record> is indented with 2 spaces but every
        // other one (154 of them) uses a literal tab, so "first occurrence" picked the wrong one.
        string IndentBefore(string needle)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int idx = 0;
            while (true)
            {
                idx = content.IndexOf(needle, idx, StringComparison.Ordinal);
                if (idx < 0) break;
                int lineStart = content.LastIndexOf('\n', idx) + 1;
                string ind = content.Substring(lineStart, idx - lineStart);
                counts[ind] = counts.TryGetValue(ind, out var n) ? n + 1 : 1;
                idx += needle.Length;
            }
            if (counts.Count == 0) return "  ";
            return counts.OrderByDescending(kv => kv.Value).First().Key;
        }
        return (encodingName, IndentBefore("<" + (recordElementName ?? "record")), IndentBefore("<!--"), content);
    }

    // Per-record whether "/>" was preceded by whitespace -- confirmed 2026-08-22 that rewarddata_dungeon.xml
    // has a few records self-closed as "...value=\"x\"/>" (no space) amid thousands written "...value=\"x\" />"
    // (with space). Assumes flat, non-nested records (only true when isFlat, and only called for those), so
    // each record's own "/>" is simply the next one in the raw text after its opening tag.
    static List<bool> DetectCloseSpacing(string content, string recordElementName)
    {
        var result = new List<bool>();
        string needle = "<" + recordElementName;
        int idx = 0;
        while (true)
        {
            idx = content.IndexOf(needle, idx, StringComparison.Ordinal);
            if (idx < 0) break;
            int closeIdx = content.IndexOf("/>", idx, StringComparison.Ordinal);
            if (closeIdx < 0) break;
            result.Add(closeIdx > 0 && (content[closeIdx - 1] == ' ' || content[closeIdx - 1] == '\t'));
            idx = closeIdx + 2;
        }
        return result;
    }

    static bool LoadFile(SqliteConnection conn, string path, string table)
    {
        // Pass 1: discover the union of attribute names across every <record>, in first-seen order.
        // Also capture the root element's own name/attributes and the first comment (if any) that
        // appears before the first <record> -- e.g. <table release-module="ItemData" ...> and
        // <!--weapondata_live.xml-->) -- so `export` can reconstruct a file the source format expects,
        // not just a bare list of <record> elements.
        var columns = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long recordCount = 0;
        string rootElement = null;
        string recordElementName = null; // "record" for <table>/<record> files, "option" for config.dat's <config>/<option> files -- whatever the first child element under root is named
        string comment = null;
        bool commentBeforeRoot = false;
        long alphabeticalRecords = 0, nonAlphabeticalRecords = 0;
        var rootAttrs = new List<(string, string)>();
        // Most files are flat: <root><rec attr="".../><rec .../></root>, every record the same element
        // name, no nesting. config.dat's release.config2.xml/system.config2.xml instead nest <option>
        // inside <group name="..."> inside <config> -- a real tree, not a table. Detect that shape (any
        // element at depth 2+, or a depth-1 sibling with a different name than the first) and fall back
        // to storing/restoring those files as an opaque blob rather than pretending they're tabular.
        bool isFlat = true;
        using (var reader = XmlReader.Create(path, ReaderSettings()))
        {
            bool sawRoot = false;
            bool sawRecord = false;
            while (reader.Read())
            {
                if (!sawRoot && reader.NodeType == XmlNodeType.Element)
                {
                    rootElement = reader.Name;
                    if (reader.HasAttributes)
                    {
                        for (int i = 0; i < reader.AttributeCount; i++)
                        {
                            reader.MoveToAttribute(i);
                            rootAttrs.Add((reader.Name, reader.Value));
                        }
                        reader.MoveToElement();
                    }
                    sawRoot = true;
                    continue;
                }
                if (!sawRecord && comment == null && reader.NodeType == XmlNodeType.Comment)
                {
                    comment = reader.Value;
                    commentBeforeRoot = !sawRoot;
                }
                if (reader.NodeType == XmlNodeType.Element && reader.Depth >= 2) isFlat = false;
                if (reader.NodeType == XmlNodeType.Element && reader.Depth == 1 && recordElementName != null && !string.Equals(reader.Name, recordElementName, StringComparison.Ordinal)) isFlat = false;
                if (reader.NodeType == XmlNodeType.Element && (recordElementName == null || string.Equals(reader.Name, recordElementName, StringComparison.Ordinal)))
                {
                    recordElementName ??= reader.Name;
                    sawRecord = true;
                    recordCount++;
                    if (reader.HasAttributes)
                    {
                        string prevName = null;
                        bool thisRecordAlphabetical = true;
                        for (int i = 0; i < reader.AttributeCount; i++)
                        {
                            reader.MoveToAttribute(i);
                            if (seen.Add(reader.Name)) columns.Add(reader.Name);
                            if (prevName != null && string.CompareOrdinal(prevName, reader.Name) > 0) thisRecordAlphabetical = false;
                            prevName = reader.Name;
                        }
                        if (reader.AttributeCount > 1) { if (thisRecordAlphabetical) alphabeticalRecords++; else nonAlphabeticalRecords++; }
                        reader.MoveToElement();
                    }
                }
            }
        }
        if (rootElement == null) return false;

        var (encodingName, indent, commentIndent, rawContent) = SniffFormat(path, recordElementName);

        if (!isFlat)
        {
            // Not a flat <root><rec .../></root> table (e.g. config.dat's nested <config><group><option/>
            // </group></config>) -- don't force it through the tabular model, just round-trip the whole
            // file verbatim. Nothing in this project's item/skill/npc mapping goal needs these edited.
            EnsureMetaTable(conn);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "INSERT OR REPLACE INTO _bns_table_meta (table_name, root_element, comment, root_attrs_json, source_path, encoding, format) VALUES (@t, @r, @c, @a, @p, @e, 'raw');";
                cmd.Parameters.AddWithValue("@t", table);
                cmd.Parameters.AddWithValue("@r", (object)rootElement ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@c", (object)comment ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@a", JsonSerializer.Serialize(rootAttrs.Select(a => new[] { a.Item1, a.Item2 })));
                cmd.Parameters.AddWithValue("@p", Path.GetFullPath(path));
                cmd.Parameters.AddWithValue("@e", encodingName);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"DROP TABLE IF EXISTS \"{table}\";";
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"CREATE TABLE \"{table}\" (_row INTEGER PRIMARY KEY, raw_content TEXT);";
                cmd.ExecuteNonQuery();
                cmd.CommandText = $"INSERT INTO \"{table}\" (_row, raw_content) VALUES (1, @c);";
                cmd.Parameters.AddWithValue("@c", rawContent);
                cmd.ExecuteNonQuery();
            }
            Console.WriteLine($"OK: {table} (raw passthrough, non-tabular) <- {path}");
            return true;
        }

        // Decide alphabetical-vs-schema-order per file by majority vote across records, not "any
        // violation" -- confirmed 2026-08-22 that weapondata_live.xml is genuinely alphabetical overall
        // but has a handful of anomalous source records (a known, already-documented data quirk) that
        // would otherwise flip the whole file to the wrong (discovery-order) reconstruction.
        bool alphabeticalAttrs = alphabeticalRecords >= nonAlphabeticalRecords;
        // Almost every server-file has no trailing newline after </table>, but a couple (store2data.xml,
        // questrewarddata.xml) genuinely do -- confirmed 2026-08-22, tracked per-file rather than assumed.
        bool trailingNewline = rawContent.EndsWith("\n");

        EnsureMetaTable(conn);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT OR REPLACE INTO _bns_table_meta (table_name, root_element, comment, root_attrs_json, source_path, encoding, comment_before_root, alphabetical_attrs, indent, comment_indent, record_element, format, trailing_newline) VALUES (@t, @r, @c, @a, @p, @e, @cbr, @aa, @i, @ci, @re, 'flat', @tn);";
            cmd.Parameters.AddWithValue("@t", table);
            cmd.Parameters.AddWithValue("@r", (object)rootElement ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@c", (object)comment ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@a", JsonSerializer.Serialize(rootAttrs.Select(a => new[] { a.Item1, a.Item2 })));
            cmd.Parameters.AddWithValue("@p", Path.GetFullPath(path));
            cmd.Parameters.AddWithValue("@e", encodingName);
            cmd.Parameters.AddWithValue("@cbr", commentBeforeRoot ? 1 : 0);
            cmd.Parameters.AddWithValue("@aa", alphabeticalAttrs ? 1 : 0);
            cmd.Parameters.AddWithValue("@i", indent);
            cmd.Parameters.AddWithValue("@ci", commentIndent);
            cmd.Parameters.AddWithValue("@re", (object)recordElementName ?? "record");
            cmd.Parameters.AddWithValue("@tn", trailingNewline ? 1 : 0);
            cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS \"{table}\";";
            cmd.ExecuteNonQuery();
        }
        var colDefs = columns.Count > 0 ? ", " + string.Join(", ", columns.Select(c => $"\"{c}\" TEXT")) : "";
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"CREATE TABLE \"{table}\" (_row INTEGER PRIMARY KEY, _attr_order TEXT, _close_space INTEGER{colDefs});";
            cmd.ExecuteNonQuery();
        }

        // Pass 2: stream + insert inside one transaction. _attr_order records each record's OWN original
        // attribute sequence (comma-joined, only the attributes actually present on it) -- confirmed
        // 2026-08-22 that some server-files (e.g. costumedata_default.xml, 1859 records) mix two
        // conventions WITHIN one file (~78% schema/discovery order, ~22% genuinely alphabetical), so no
        // single per-file sort mode can round-trip it; storing the real per-record order sidesteps that
        // entirely instead of guessing a file-wide convention. _close_space records whether THIS record's
        // "/>" was preceded by whitespace -- rewarddata_dungeon.xml mixes "...value=\"x\"/>" and
        // "...value=\"x\" />" within the same file too.
        var closeSpacing = DetectCloseSpacing(rawContent, recordElementName);
        using var tx = conn.BeginTransaction();
        using var insertCmd = conn.CreateCommand();
        insertCmd.Transaction = tx;
        var paramNames = columns.Select((c, i) => $"@p{i}").ToList();
        var colList = string.Join(", ", columns.Select(c => $"\"{c}\""));
        insertCmd.CommandText = $"INSERT INTO \"{table}\" (_row, _attr_order, _close_space, {colList}) VALUES (@row, @ord, @cs, {string.Join(", ", paramNames)});";
        var rowParam = insertCmd.Parameters.Add("@row", SqliteType.Integer);
        var ordParam = insertCmd.Parameters.Add("@ord", SqliteType.Text);
        var csParam = insertCmd.Parameters.Add("@cs", SqliteType.Integer);
        var colParams = new SqliteParameter[columns.Count];
        for (int i = 0; i < columns.Count; i++)
            colParams[i] = insertCmd.Parameters.Add(paramNames[i], SqliteType.Text);

        long rowIdx = 0;
        using (var reader = XmlReader.Create(path, ReaderSettings()))
        {
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && recordElementName != null && string.Equals(reader.Name, recordElementName, StringComparison.Ordinal))
                {
                    rowIdx++;
                    rowParam.Value = rowIdx;
                    csParam.Value = (rowIdx - 1 < closeSpacing.Count && !closeSpacing[(int)(rowIdx - 1)]) ? 0 : 1;
                    for (int i = 0; i < columns.Count; i++)
                    {
                        var val = reader.GetAttribute(columns[i]);
                        colParams[i].Value = (object)val ?? DBNull.Value;
                    }
                    var order = new List<string>(reader.AttributeCount);
                    if (reader.HasAttributes)
                    {
                        for (int i = 0; i < reader.AttributeCount; i++)
                        {
                            reader.MoveToAttribute(i);
                            order.Add(reader.Name);
                        }
                        reader.MoveToElement();
                    }
                    ordParam.Value = string.Join(",", order);
                    insertCmd.ExecuteNonQuery();
                }
            }
        }
        tx.Commit();

        Console.WriteLine($"OK: {table} ({rowIdx} rows, {columns.Count} cols) <- {path}");
        return true;
    }
}
