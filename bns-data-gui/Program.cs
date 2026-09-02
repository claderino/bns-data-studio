// bns-data-gui: a local web app for browsing and editing BnS item data joined by
// scripts/sql/items-resolved.sql, saving edits two independent ways:
//   - "save" -- writes the edited server-side row into the SQLite dataset, then exports it back into a
//     working copy of D:\server-files. This is the real, immediate, gameplay-affecting change: the server
//     daemons (GameDaemon.exe etc.) read that XML directly, no compiled .bin involved at all.
//   - "build-client" -- exports client_text (display name/description only -- see README) into a working
//     copy of the client's own xml-dump tree, then runs bns-datafile-builder's from-scratch build to produce
//     a fresh datafile.bin/localfile.bin pair. Separate from "save" because it's a different source tree,
//     a heavier pipeline, and only covers display text, not gameplay stats -- see the project README.
//
// Neither working tree is the real D:\server-files or the real client install -- both are one-time-seeded
// copies under scratch/gui-workingtree/, so this tool can never silently mutate the actual reference data
// this whole project's findings are built from.
using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Data.Sqlite;

// Repo root (the folder holding bns-data-gui/, bns-datafile-builder/, bns-xml-loader/,
// bnsdat-cli/, unified-overlay/). Tool and manifest paths below resolve from here so the repo
// runs from wherever it is cloned; DATA paths (the DB, defs, working trees, game install) stay
// absolute -- they are machine-specific volumes, see README.md.
var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

var AppConfig = new
{
    DbPath = @"D:\BnSFindings\scratch\bns-data.sqlite",
    XmlLoaderExe = Path.Combine(repoRoot, @"bns-xml-loader\bin\Release\net10.0\bns-xml-loader.exe"),
    DatafileBuilderExe = Path.Combine(repoRoot, @"bns-datafile-builder\bin\Release\net6.0\bns-datafile-builder.exe"),
    ServerWorkingTree = @"D:\BnSFindings\scratch\gui-workingtree\server-files",
    // bns-datafile-builder's GetTableFiles() hardcodes "<tables-root>\tables\<name>.xml" (and
    // "...\tables\<parent>\<subtable>.xml" for split tables, e.g. item/weapon.xml) -- ClientWorkingTree here
    // is the tables-root passed to `build`, so the actual XML lives one level down, under "tables\".
    ClientWorkingTree = @"D:\BnSFindings\scratch\gui-workingtree\client-tablesroot",
    DefsPath = @"D:\BnSFindings\scratch\defs-extract\TableDefs_0.0.210.6668_x86 GARENA",
    ClientVersion = "0.0.210.6668",
    LocalfileManifest = Path.Combine(repoRoot, @"bns-datafile-builder\localfile-tables.txt"),
    // Which table Types the real client stores zlib-compressed (findings/bin-dat-container-formats.md:
    // writing these uncompressed ballooned localfile.bin 10MiB -> 90+MiB AND broke the live client --
    // the engine lazy-decompresses these tables unconditionally, so an uncompressed table reads as
    // garbage, the documented #invalid bug). REQUIRED for any build meant to run in the real client.
    CompressedTypesManifest = Path.Combine(repoRoot, @"bns-datafile-builder\compressed-table-types.txt"),
    // Server tree root -- used ONLY for the builder's dungeon proper-case alias merge (the
    // client's own dungeon table ships corrupted "ngeon_" aliases; the server copy has the
    // proper "Dungeon_" ones the official alias trie resolved instances through).
    ServerFilesRoot = @"D:\server-files - Copy",
    ClientBuildOutputDir = @"D:\BnSFindings\scratch\gui-workingtree\client-build-output",
    BnsDatCliExe = Path.Combine(repoRoot, @"bnsdat-cli\bin\Release\net10.0\bnsdat-cli.exe"),
    // Real unpacked copies of the actual installed client's xml.dat/local.dat (bnsdat-cli unpack), seeded
    // once -- everything except datafile.bin/localfile.bin themselves (loose sibling files like
    // client.config2.xml, dataversion.txt, text/, outsource/) stays as-is; each build overwrites just the
    // two .bin files in place before repacking, since round-trip repack was verified byte-identical.
    DatXmlTemplateDir = @"D:\BnSFindings\scratch\gui-workingtree\dat-template\xml.dat.files",
    // The real client install's unpacked xml.dat tree -- source root of the xmldat_quest_* blob
    // tables (see the quest-export pass in /api/build-client). GUI-OWNED copy under the working
    // tree (client-dat\, seeded once by unpacking the installed pair) -- the game folder itself
    /// is touched ONLY by the Deploy action, so builds keep working even if the install moves.
    ClientQuestSourceRoot = @"D:\BnSFindings\scratch\gui-workingtree\client-dat\xml.dat.files",
    // The real client's own localfile.bin (used by diagnostics) and its loose local.dat files tree
    // (the source for the template re-seed in /api/build-client) -- GUI-owned copies, same root.
    OriginalLocalfileBin = @"D:\BnSFindings\scratch\gui-workingtree\client-dat\local.dat.files\localfile.bin",
    OriginalLocalDatFiles = @"D:\BnSFindings\scratch\gui-workingtree\client-dat\local.dat.files",
    // Live install targets for the Deploy action -- the packed dats that the .files unpack roots
    // above were extracted FROM (same folders, next to the unpacked trees).
    GameXmlDatPath = @"D:\ClientFiles\Client\Blade & Soul Rebellion 1.8.1 - Stable\Game\contents\Local\GARENA\data\xml.dat",
    GameLocalDatPath = @"D:\ClientFiles\Client\Blade & Soul Rebellion 1.8.1 - Stable\Game\contents\Local\GARENA\THAI\data\local.dat",
    DatLocalTemplateDir = @"D:\BnSFindings\scratch\gui-workingtree\dat-template\local.dat.files",
    // Real source roots -- source_path values recorded at load time are absolute paths under these, used to
    // compute the RELATIVE path (preserving subdirectories like "item\weapon.xml" or
    // "zonetriggereventcond\npc-killed-event.xml") when exporting into a working tree. Server-files is flat
    // (no subdirs), but a large fraction of the real client dump is nested -- exporting by basename alone
    // would silently target the wrong (flat) path for every nested client table.
    ServerSourceRoot = @"D:\server-files - Copy",
    ClientSourceRoot = @"D:\BnSFindings\scratch\real-client-xmldat-verify\dump-retry\tables",
    // Table-scoped attribute -> {kind, options[], refTable} graph, plus reverse-ref edges, produced by
    // `bns-datafile-builder dump-schema-graph` from the same TableDefs schema this whole pipeline already
    // trusts -- lets the GUI render <select> dropdowns for enum-typed (seq/seq16/prop_seq/prop_field) columns
    // and reference-aware autocomplete for ref/tref/icon-typed columns instead of plain text inputs for
    // every field. Keyed by (schemaTable, attribute) -- unlike the old flattened field-types.json, a bare
    // attribute name that means different things on different tables resolves correctly per table.
    SchemaGraphPath = @"D:\BnSFindings\scratch\schema-graph.json",
    // Icon preview (research task, 2026-08-23): icon-typed columns (e.g. weapon/costume/accessory "icon")
    // store a bare Texture2D object name, sometimes with a trailing ":N" this project hasn't identified a
    // use for (always ":1" in every sample seen, so treated as a fixed, droppable suffix) -- e.g.
    // "Costume_60050_JinM_col2:1". Confirmed (findings/icon-asset-extraction.md) that essentially all such
    // costume/accessory icons live in one single shared 10k-texture atlas package, "00008758.upk", under
    // the real client's own CookedPC directory -- extracted headlessly via UModel's own CLI export mode
    // (umodel_64.exe -export -png), not the PackageExtract tool used elsewhere in this project (that one
    // dumps raw un-decoded texture properties, not an actual image).
    UmodelExe = @"D:\BnSFindings\scratch\umodel-inspect\umodel_64.exe",
    CookedPcDir = @"D:\ClientFiles\Client\Blade & Soul Rebellion 1.8.1 - Stable\Game\contents\bns\CookedPC",
    IconAtlasPackage = "00008758",
    IconCacheDir = @"D:\BnSFindings\scratch\gui-workingtree\icon-cache",
    // items_resolved is a materialized CREATE TABLE ... AS SELECT snapshot (scripts/sql/items-resolved.sql),
    // not a live view -- a newly duplicated item's rows land in server_*/client_*/client_text directly, so
    // items_resolved needs an explicit re-run (safe/idempotent, starts with its own DROP TABLE IF EXISTS) to
    // pick them up. The duplicate-item endpoint does this automatically so a new item is searchable right away.
    ItemsResolvedScriptPath = Path.Combine(repoRoot, @"sql\items-resolved.sql"),
    // Unified overlay write-back (findings/unified-overlay.md): pushes unified_attr edits into every
    // client/server copy (incl. quest/mission file surgery and zone name-derived tables), seconds per run.
    RubyExe = @"C:\Ruby26-x64\bin\ruby.exe",

    WritebackScript = Path.Combine(repoRoot, @"unified-overlay\writeback-targeted.rb"),

};

// ---- Web-configurable deploy settings (gui-settings.json next to the DB) ------------------------
// Deploy destinations live in a small JSON file so they can be repointed from the UI without a
// rebuild: the live server trees that "Deploy server" full-file-syncs into, and optional overrides
// for the game-install dat paths that "Deploy to game" installs into (the install may move; builds
// already read from workspace-owned trees). Absent/null values keep the compiled-in defaults.
// Written on first run with the current known-good D:\service layout as defaults.
var SettingsPath = Path.Combine(Path.GetDirectoryName(AppConfig.DbPath)!, "gui-settings.json");
var JsonOpts = new System.Text.Json.JsonSerializerOptions
{
    PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
    WriteIndented = true,
};
var Settings = LoadSettings();

GuiSettingsData LoadSettings()
{
    if (File.Exists(SettingsPath))
    {
        try
        {
            var s = System.Text.Json.JsonSerializer.Deserialize<GuiSettingsData>(File.ReadAllText(SettingsPath), JsonOpts);
            if (s != null) { s.ServerDeployTargets ??= new(); return s; }
        }
        catch (Exception ex) { Console.Error.WriteLine($"settings: cannot parse {SettingsPath}: {ex.Message} -- using defaults"); }
    }
    var fresh = new GuiSettingsData
    {
        // Full gamedaemon trees only. The projection daemons (achievement/duelbot/arenalobby/craft/
        // market/ranking) carry column/row SUBSETS of these tables (findings/daemon-data-layout.md) --
        // a full-file copy would clobber their subsets and daemon-exclusive columns. They stay served
        // by the unified write-back's surgical attribute fan-out instead. Addable below if ever needed.
        ServerDeployTargets = new()
        {
            new DeployTarget { Name = "GameDaemon01", Path = @"D:\service\GameDaemon01\data\GameData_GARENA.zip" },
            new DeployTarget { Name = "ArenaDaemon01", Path = @"D:\service\ArenaDaemon01\data\GameData_GARENA.zip" },
            new DeployTarget { Name = "DungeonDaemon01", Path = @"D:\service\DungeonDaemon01\data\GameData_GARENA.zip" },
        },
    };
    SaveSettings(fresh);
    return fresh;
}

void SaveSettings(GuiSettingsData s) =>
    File.WriteAllText(SettingsPath, System.Text.Json.JsonSerializer.Serialize(s, JsonOpts));

var Families = new Dictionary<string, FamilyConfig>
{
    ["weapon"] = new("server_weapondata_live", "client_weapon", null),
    ["accessory"] = new("server_accessorydata_live", "client_accessory", "config_accessorydata_default"),
    ["gem"] = new("server_gemdata_default", "client_gem", null),
    ["costume"] = new("server_costumedata_live", "client_costume", null),
    ["grocery"] = new("server_grocerydata_live", "client_grocery", null),
};

SchemaGraph LoadSchemaGraph(string path)
{
    var tables = new Dictionary<string, Dictionary<string, FieldTypeInfo>>();
    var reverse = new Dictionary<string, List<ReverseRefEntry>>();
    if (!File.Exists(path)) return new SchemaGraph(tables, reverse);
    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));

    foreach (var tableProp in doc.RootElement.GetProperty("tables").EnumerateObject())
    {
        var byAttr = new Dictionary<string, FieldTypeInfo>();
        foreach (var attrProp in tableProp.Value.EnumerateObject())
        {
            var kind = attrProp.Value.GetProperty("kind").GetString()!;
            string[]? options = attrProp.Value.TryGetProperty("options", out var opts)
                ? opts.EnumerateArray().Select(x => x.GetString()!).ToArray() : null;
            string? refTable = attrProp.Value.TryGetProperty("refTable", out var rt) ? rt.GetString() : null;
            byAttr[attrProp.Name] = new FieldTypeInfo(kind, options, refTable);
        }
        tables[tableProp.Name] = byAttr;
    }

    foreach (var targetProp in doc.RootElement.GetProperty("reverseRefs").EnumerateObject())
    {
        var list = new List<ReverseRefEntry>();
        foreach (var e in targetProp.Value.EnumerateArray())
            list.Add(new ReverseRefEntry(
                e.GetProperty("sourceTable").GetString()!,
                e.GetProperty("attr").GetString()!,
                e.TryGetProperty("repeat", out var rep) ? rep.GetInt32() : 1,
                e.TryGetProperty("required", out var req) && req.GetBoolean()));
        reverse[targetProp.Name] = list;
    }
    return new SchemaGraph(tables, reverse);
}

// Table-scoped: schemaTable must be a real key in graph.Tables (a TableDefs table or subtable name, e.g.
// "weapon", "npc", "effect" -- Families dict keys already ARE these names for the 5 item families; use
// ResolveSchemaTableName() below to get one for an arbitrary SQLite table name).
Dictionary<string, object> FieldTypesFor(string schemaTable, IEnumerable<string> cols, SchemaGraph graph)
{
    var result = new Dictionary<string, object>();
    if (!graph.Tables.TryGetValue(schemaTable, out var byAttr)) return result;
    foreach (var c in cols)
        if (byAttr.TryGetValue(c, out var info))
            result[c] = new { kind = info.Kind, options = info.Options, refTable = info.RefTable };
    return result;
}

SqliteConnection OpenDb()
{
    var conn = new SqliteConnection($"Data Source={AppConfig.DbPath}");
    conn.Open();
    return conn;
}

List<string> FindCandidateTablesUncached(SqliteConnection conn, string refTable)
{
    var target = NormalizeTableName(refTable);

    // Curated fallback for schema names that have a well-known real candidate set but no single SQLite table
    // literally named that -- fuzzy matching below can never find a table named exactly "item" or "effect".
    // Checked first (these two normalized names never collide with a real single-table exact match).
    if (target == "item")
        return new List<string> { "client_weapon", "client_accessory", "client_gem", "client_costume", "client_grocery" };
    if (target == "effect")
    {
        var effectTables = new List<string>();
        using var effCmd = conn.CreateCommand();
        effCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name LIKE 'server\\_effectdata\\_%' ESCAPE '\\' ORDER BY name";
        using var effReader = effCmd.ExecuteReader();
        while (effReader.Read()) effectTables.Add(effReader.GetString(0));
        return effectTables;
    }

    var candidates = new List<(string table, int score)>();
    using (var cmd = conn.CreateCommand())
    {
        // Restricted to server_/client_/config_-prefixed tables -- same universe every other table-browsing
        // endpoint here uses (see IsKnownPrefix). Without this, non-game-data helper tables built by other
        // endpoints (e.g. items_resolved, item_brand_resolved -- alias column present, but no _row column)
        // can fuzzy-match a common refTable like "item" and blow up resolve-ref's SELECT _row query below.
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE '\\_%' ESCAPE '\\' AND (name LIKE 'server_%' OR name LIKE 'client_%' OR name LIKE 'config_%')";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);
            var norm = NormalizeTableName(StripTablePrefixSuffix(name));
            if (norm == target) candidates.Add((name, 0));
            else if (norm.Contains(target) || target.Contains(norm)) candidates.Add((name, 1));
        }
    }
    // Prefer exact (score-0) matches over fuzzy (score-1) noise -- e.g. "item-brand" fuzzy-matching
    // "server_duelbotequippeditemdata" or "server_effectdata_assassin" before ever reaching the real
    // exact-match table. Only fall back to fuzzy matches when there are zero exact ones.
    var exactMatches = candidates.Where(c => c.score == 0).ToList();
    var chosen = exactMatches.Count > 0 ? exactMatches : candidates;
    return chosen.OrderBy(c => c.score).Take(10).Select(c => c.table).ToList();
}

HashSet<string> GetEditableColumnsUncached(SqliteConnection conn, string table)
{
    var cols = new HashSet<string>();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT name FROM pragma_table_info(@t)";
    cmd.Parameters.AddWithValue("@t", table);
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        var n = reader.GetString(0);
        if (n is "_row" or "_attr_order" or "_close_space") continue;
        cols.Add(n);
    }
    return cols;
}

string NormalizeTableName(string s) => s.Replace("-", "").Replace("_", "").ToLowerInvariant();

// Strips the same server_/client_/config_ prefix and _live/_default/data_live/data_default suffix
// FindCandidateTables already strips in the opposite direction -- factored out so both directions of the
// SQLite-name <-> schema-name mapping use one normalization rule, not two copies that could drift.
string StripTablePrefixSuffix(string sqliteTable)
{
    var stripped = sqliteTable;
    foreach (var prefix in new[] { "server_", "client_", "config_" })
        if (stripped.StartsWith(prefix)) { stripped = stripped[prefix.Length..]; break; }
    foreach (var suffix in new[] { "data_live", "data_default", "_live", "_default" })
        if (stripped.EndsWith(suffix)) { stripped = stripped[..^suffix.Length]; break; }
    return stripped;
}

// Inverse of FindCandidateTables: given a real SQLite table name (e.g. "server_effectdata_item",
// "client_npc"), find the TableDefs schema table/subtable name that best describes its columns (e.g.
// "effect", "npc"). Needed so table-scoped field-type/ref lookups work for the generic "All Tables"
// browser too, not just the 5 curated item families (which already know their own schema name via the
// Families dict key itself). Best effort, same "fuzzy is fine, exact wins when it exists" philosophy as
// FindCandidateTables: tier 1 is an exact normalized match; tier 2 picks the LONGEST schema name that's a
// substring of the stripped table name, so e.g. "effectdataitem" (from server_effectdata_item) resolves to
// "effect" (6 chars) rather than the shorter, also-matching "item" (4 chars).
string? ResolveSchemaTableName(string sqliteTable, SchemaGraph graph)
{
    var norm = NormalizeTableName(StripTablePrefixSuffix(sqliteTable));

    foreach (var schemaName in graph.Tables.Keys)
        if (NormalizeTableName(schemaName) == norm) return schemaName;

    string? best = null;
    int bestLen = 0;
    foreach (var schemaName in graph.Tables.Keys)
    {
        var schemaNorm = NormalizeTableName(schemaName);
        if (norm.Contains(schemaNorm) && schemaNorm.Length > bestLen) { best = schemaName; bestLen = schemaNorm.Length; }
    }
    return best;
}

string? ResolveText(SqliteConnection conn, string? alias)
{
    if (string.IsNullOrEmpty(alias)) return null;
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT text FROM client_text WHERE alias = @a LIMIT 1";
    cmd.Parameters.AddWithValue("@a", alias);
    return cmd.ExecuteScalar() as string;
}

// Classic edit distance, used to suggest attribute names for typo'd search filters.
int Levenshtein(string a, string b)
{
    var prev = new int[b.Length + 1];
    var cur = new int[b.Length + 1];
    for (var j = 0; j <= b.Length; j++) prev[j] = j;
    foreach (var ca in a)
    {
        cur[0] = prev[0] + 1;
        for (var j = 1; j <= b.Length; j++)
            cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (ca == b[j - 1] ? 0 : 1));
        (prev, cur) = (cur, prev);
    }
    return prev[b.Length];
}

string? GetSourcePath(SqliteConnection conn, string table)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT source_path FROM _bns_table_meta WHERE table_name = @t";
    cmd.Parameters.AddWithValue("@t", table);
    return cmd.ExecuteScalar() as string;
}

async Task<(bool ok, string output)> RunProcess(string exe, IEnumerable<string> args)
{
    var psi = new ProcessStartInfo(exe)
    {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
    };
    // bns-datafile-builder targets net6.0 (inherited from the vendored BnsBinTool.Core source) but only the
    // .NET 10 runtime is installed on this box -- roll-forward lets the installed 10.0 runtime host it
    // without needing a separate net6.0 install. No-op for bns-xml-loader, which already targets net10.0.
    psi.EnvironmentVariables["DOTNET_ROLL_FORWARD"] = "LatestMajor";
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var proc = Process.Start(psi)!;
    var stdout = await proc.StandardOutput.ReadToEndAsync();
    var stderr = await proc.StandardError.ReadToEndAsync();
    await proc.WaitForExitAsync();
    var output = stdout + (stderr.Length > 0 ? "\n[stderr]\n" + stderr : "");
    return (proc.ExitCode == 0, output);
}

// Mirror every file under src into dst (creating subdirs). The relative slice must not start with
// a separator: Path.Combine(dst, "\quest\...") treats it as ROOTED and writes to the drive root
// (found the hard way -- D:\quest et al. materialized). Compares mtimes so unchanged trees are a
// no-op.
void ReseedTree(string src, string dst)
{
    var srcRoot = Path.TrimEndingDirectorySeparator(src) + Path.DirectorySeparatorChar;
    Directory.CreateDirectory(dst);
    foreach (var dir in Directory.GetDirectories(src, "*", SearchOption.AllDirectories))
        Directory.CreateDirectory(Path.Combine(dst, dir.Substring(srcRoot.Length)));
    foreach (var file in Directory.GetFiles(src, "*", SearchOption.AllDirectories))
    {
        var target = Path.Combine(dst, file.Substring(srcRoot.Length));
        if (!File.Exists(target) || File.GetLastWriteTimeUtc(file) != File.GetLastWriteTimeUtc(target))
            File.Copy(file, target, overwrite: true);
    }
}

async Task<(bool ok, string output, string outPath)> ExportTable(SqliteConnection conn, string table, string workingTreeRoot, string realSourceRoot)
{
    var sourcePath = GetSourcePath(conn, table);
    if (sourcePath == null) return (false, $"no _bns_table_meta.source_path recorded for {table}", "");
    // Preserve subdirectory structure (e.g. "item\weapon.xml", "zonetriggereventcond\npc-killed-event.xml")
    // -- a large fraction of the real client dump is nested, and exporting by basename alone would silently
    // target the wrong (flat) path in the working tree for every one of those tables.
    var relative = Path.GetRelativePath(realSourceRoot, sourcePath);
    var outPath = Path.Combine(workingTreeRoot, relative);
    if (!File.Exists(outPath))
        return (false, $"{relative} not found under working tree {workingTreeRoot} (expected the one-time seed copy from {realSourceRoot} to have put it there)", outPath);
    var (ok, output) = await RunProcess(AppConfig.XmlLoaderExe, new[] { "export", AppConfig.DbPath, table, outPath });
    return (ok, output, outPath);
}

var SchemaGraphInstance = LoadSchemaGraph(AppConfig.SchemaGraphPath);

// Global (process-lifetime) memoization for FindCandidateTables -- the underlying sqlite_master table list
// never changes while the app is running, and heavily-referenced schema names (e.g. "effect" has ~508
// distinct reverse-ref source schemas) would otherwise re-run a full sqlite_master scan per candidate on
// every single /api/related request. Keyed by refTable (the raw string passed in, same as the function's
// own parameter), not by normalized name, since that's exactly what callers already key on.
var FindCandidateTablesCache = new System.Collections.Concurrent.ConcurrentDictionary<string, List<string>>();

// Cached wrapper around FindCandidateTablesUncached (defined above) -- see the comment on
// FindCandidateTablesCache. Public callers (/api/ref-options, /api/resolve-ref, /api/ref-template,
// /api/related) all keep calling this name; only the internals changed.
List<string> FindCandidateTables(SqliteConnection conn, string refTable)
{
    if (FindCandidateTablesCache.TryGetValue(refTable, out var cached)) return cached;
    var result = FindCandidateTablesUncached(conn, refTable);
    FindCandidateTablesCache[refTable] = result;
    return result;
}

// Same justification as FindCandidateTablesCache: a SQLite table's column set never changes during the
// process's lifetime, but /api/related used to re-run `PRAGMA table_info` once per raw reverse-ref edge
// (~1163 PRAGMA queries for schemaTable="item"), most of them for tables it had already inspected.
var GetEditableColumnsCache = new System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>>();

// Cached wrapper around GetEditableColumnsUncached (defined above). Every existing caller keeps the same
// name and signature; only the internals changed.
HashSet<string> GetEditableColumns(SqliteConnection conn, string table)
{
    if (GetEditableColumnsCache.TryGetValue(table, out var cached)) return cached;
    var result = GetEditableColumnsUncached(conn, table);
    GetEditableColumnsCache[table] = result;
    return result;
}

// Clones a row (by _row) into a new row in the same table, copying every real column verbatim (including
// _attr_order/_close_space, so the clone exports identically to the source until edited) except for whatever
// the caller overrides. Used for "duplicate as new item" -- cloning a known-good real row is what guarantees
// the result satisfies whatever required/default-value rules the schema has, without this project needing to
// re-derive them (bns-data-gui doesn't load the TableDefs schema itself, only bns-datafile-builder does).
async Task<(bool ok, long? newRow, string? error)> CloneRow(SqliteConnection conn, string table, long templateRow, Dictionary<string, object?> overrides)
{
    var colValues = new Dictionary<string, object?>();
    string? attrOrder = null;
    object? closeSpace = null;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = $"SELECT * FROM \"{table}\" WHERE _row = @row";
        cmd.Parameters.AddWithValue("@row", templateRow);
        using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return (false, null, "template row not found");
        for (int i = 0; i < r.FieldCount; i++)
        {
            var name = r.GetName(i);
            if (name == "_row") continue;
            if (name == "_attr_order") { attrOrder = r.IsDBNull(i) ? null : r.GetString(i); continue; }
            if (name == "_close_space") { closeSpace = r.IsDBNull(i) ? null : (object)r.GetInt64(i); continue; }
            colValues[name] = r.IsDBNull(i) ? null : r.GetValue(i);
        }
    }
    foreach (var (k, v) in overrides) colValues[k] = v;

    using var insertCmd = conn.CreateCommand();
    var cols = new List<string> { "\"_attr_order\"", "\"_close_space\"" };
    var pnames = new List<string> { "@ord", "@cs" };
    insertCmd.Parameters.AddWithValue("@ord", (object?)attrOrder ?? DBNull.Value);
    insertCmd.Parameters.AddWithValue("@cs", closeSpace ?? DBNull.Value);
    int p = 0;
    foreach (var (k, v) in colValues)
    {
        cols.Add($"\"{k}\"");
        var pn = $"@p{p++}";
        pnames.Add(pn);
        insertCmd.Parameters.AddWithValue(pn, v ?? DBNull.Value);
    }
    insertCmd.CommandText = $"INSERT INTO \"{table}\" ({string.Join(",", cols)}) VALUES ({string.Join(",", pnames)})";
    await insertCmd.ExecuteNonQueryAsync();
    using var lastId = conn.CreateCommand();
    lastId.CommandText = "SELECT last_insert_rowid()";
    var newRow = (long)(await lastId.ExecuteScalarAsync())!;
    return (true, newRow, null);
}

long NextFreeItemId(SqliteConnection conn, FamilyConfig fc)
{
    // Item ids are one keyspace across every family in the client's item library, so the next
    // free id must clear the max of ALL families' tables -- not just the family being inserted
    // into (an id colliding with another family's (id, level) pair would silently lose in-game).
    long max = 0;
    foreach (var ofc in Families.Values)
    {
        foreach (var table in new[] { ofc.ServerTable, ofc.ClientTable })
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COALESCE(MAX(CAST(id AS INTEGER)), 0) FROM \"{table}\"";
            max = Math.Max(max, (long)cmd.ExecuteScalar()!);
        }
    }
    return max + 1;
}

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();
// This is a local dev tool whose wwwroot changes without warning -- without explicit
// Cache-Control, browsers heuristically cache index.html/app.js/styles.css and serve stale
// UI after edits (bit us twice: versioned asset URLs got cached under their own version).
// no-cache still allows cheap 304 revalidation via ETag/Last-Modified.
app.Use(async (ctx, next) =>
{
    ctx.Response.OnStarting(() => { ctx.Response.Headers.CacheControl = "no-cache"; return Task.CompletedTask; });
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

// ================================================================================================
// Unified overlay API -- the primary data surface. One edit in unified_attr reaches both the
// client and server copies via scripts/unified-overlay/writeback-targeted.rb (see
// findings/unified-overlay.md). The old items_resolved-based list/detail/save endpoints were
// removed: they wrote client and server tables separately, which is exactly the edit-twice
// trap the overlay exists to eliminate.
// ================================================================================================

// ---- Overview: every entity family with counts (drives the sidebar + dashboard) ----
app.MapGet("/api/overview", () =>
{
    using var conn = OpenDb();
    var families = new List<object>();
    long totalEntities = 0, totalPending = 0, totalConflicts = 0;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = @"
SELECT t.entity_type, t.key_cols, t.server_table, t.client_table,
  (SELECT COUNT(*) FROM unified_entity e WHERE e.entity_type = t.entity_type),
  (SELECT COUNT(*) FROM unified_entity e WHERE e.entity_type = t.entity_type AND e.present_on = 'both'),
  (SELECT COUNT(*) FROM unified_conflict c WHERE c.entity_type = t.entity_type AND c.resolution IS NULL),
  (SELECT COUNT(*) FROM unified_attr a WHERE a.entity_type = t.entity_type AND a.edited = 1),
  (SELECT COUNT(*) FROM unified_attr_owner o WHERE o.entity_type = t.entity_type)
FROM unified_entity_type t ORDER BY t.entity_type";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var entities = r.GetInt64(4);
            var pending = r.GetInt64(7);
            var conflicts = r.GetInt64(6);
            totalEntities += entities; totalPending += pending; totalConflicts += conflicts;
            families.Add(new
            {
                entity_type = r.GetString(0),
                key_cols = r.GetString(1),
                server_table = r.IsDBNull(2) ? null : r.GetString(2),
                client_table = r.IsDBNull(3) ? null : r.GetString(3),
                entities,
                both = r.GetInt64(5),
                conflicts,
                pending,
                attrs = r.GetInt64(8),
            });
        }
    }
    return Results.Json(new { families, totalEntities, totalPending, totalConflicts });
});

// ---- Entity list for one family, with display-name resolution (name2 -> client_text) ----
app.MapGet("/api/entities", (string type, string? search, string? present, int? offset, int? limit) =>
{
    using var conn = OpenDb();
    var take = Math.Clamp(limit ?? 100, 1, 500);
    var skip = Math.Max(offset ?? 0, 0);
    var hasPresent = present is "server" or "client" or "both";

    // Search syntax: whitespace-separated tokens. Plain tokens fuzzy-match alias/id/name (AND-combined).
    // "attr<op>value" tokens filter on unified_attr, which covers BOTH the client and server copy of the
    // attribute: ":"/"=" exact (case-insensitive), "~" contains, "!=" not-equal, ">", ">=", "<", "<="
    // numeric. Example: "price:500 attack-power>=10".
    var plainTerms = new List<string>();
    var attrFilters = new List<(string attr, string op, string value)>();
    if (!string.IsNullOrWhiteSpace(search))
    {
        var tokenRe = new System.Text.RegularExpressions.Regex(@"^([A-Za-z0-9_-]+?)(>=|<=|!=|>|<|~|:|=)(.+)$");
        foreach (var tok in search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var m = tokenRe.Match(tok);
            if (!m.Success) { plainTerms.Add(tok); continue; }
            var attr = m.Groups[1].Value;
            // A typo'd attr name would otherwise just match 0 rows and look like "no results" --
            // validate it exists on this family and offer near-misses instead.
            using (var vc = conn.CreateCommand())
            {
                vc.CommandText = "SELECT 1 FROM unified_attr WHERE entity_type = @t AND attr = @a LIMIT 1";
                vc.Parameters.AddWithValue("@t", type);
                vc.Parameters.AddWithValue("@a", attr);
                if (vc.ExecuteScalar() == null)
                {
                    // Suggest near-misses: substring matches first, then edit-distance (catches
                    // transpositions like "prise" -> "price" that LIKE can't).
                    var candidates = new List<string>();
                    using (var sc = conn.CreateCommand())
                    {
                        sc.CommandText = "SELECT DISTINCT attr FROM unified_attr WHERE entity_type = @t";
                        sc.Parameters.AddWithValue("@t", type);
                        using var sr = sc.ExecuteReader();
                        while (sr.Read()) candidates.Add(sr.GetString(0));
                    }
                    var suggestions = candidates
                        .OrderBy(a => a.Contains(attr, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                        .ThenBy(a => Levenshtein(a, attr))
                        .Where(a => a.Contains(attr, StringComparison.OrdinalIgnoreCase) || Levenshtein(a, attr) <= Math.Max(2, attr.Length / 3))
                        .Take(5)
                        .ToList();
                    return Results.BadRequest(new
                    {
                        error = $"unknown attribute '{attr}' for {type}"
                            + (suggestions.Count > 0 ? $" — did you mean: {string.Join(", ", suggestions)}?" : ""),
                    });
                }
            }
            attrFilters.Add((attr, m.Groups[2].Value, m.Groups[3].Value));
        }
    }

    var where = new List<string> { "e.entity_type = @type" };
    var bind = new List<(string name, object value)> { ("@type", type) };
    if (hasPresent) { where.Add("e.present_on = @present"); bind.Add(("@present", present!)); }
    for (var i = 0; i < plainTerms.Count; i++)
    {
        where.Add($"(e.alias LIKE @p{i} OR e.key_json LIKE @p{i} OR t.text LIKE @p{i} OR na.value LIKE @p{i})");
        bind.Add(($"@p{i}", "%" + plainTerms[i] + "%"));
    }
    for (var i = 0; i < attrFilters.Count; i++)
    {
        var (attr, op, val) = attrFilters[i];
        var cond = op switch
        {
            "~" => "fa.value LIKE @v" + i,
            "!=" => "fa.value <> @v" + i + " COLLATE NOCASE",
            ">" or ">=" or "<" or "<=" => $"CAST(fa.value AS REAL) {op} CAST(@v{i} AS REAL)",
            _ => "fa.value = @v" + i + " COLLATE NOCASE",
        };
        where.Add($"EXISTS (SELECT 1 FROM unified_attr fa WHERE fa.entity_type = e.entity_type AND fa.key_json = e.key_json AND fa.attr = @a{i} AND {cond})");
        bind.Add(($"@a{i}", attr));
        bind.Add(($"@v{i}", op == "~" ? "%" + val + "%" : val));
    }
    var whereSql = string.Join(" AND ", where);
    var fromSql = @"FROM unified_entity e
LEFT JOIN unified_attr na ON na.entity_type = e.entity_type AND na.key_json = e.key_json AND na.attr = 'name2'
LEFT JOIN client_text t ON t.alias = na.value";

    long total;
    using (var countCmd = conn.CreateCommand())
    {
        countCmd.CommandText = $"SELECT COUNT(*) {fromSql} WHERE {whereSql}";
        foreach (var (n, v) in bind) countCmd.Parameters.AddWithValue(n, v);
        total = (long)countCmd.ExecuteScalar()!;
    }

    using var cmd = conn.CreateCommand();
    // edited-first ordering surfaces pending edits at the top of the list
    cmd.CommandText = $@"
SELECT e.key_json, e.alias, e.present_on, t.text,
  (SELECT COUNT(*) FROM unified_attr a WHERE a.entity_type = e.entity_type AND a.key_json = e.key_json AND a.edited = 1),
  (SELECT COUNT(*) FROM unified_conflict c WHERE c.entity_type = e.entity_type AND c.key_json = e.key_json AND c.resolution IS NULL),
  (SELECT a2.value FROM unified_attr a2 WHERE a2.entity_type = e.entity_type AND a2.key_json = e.key_json AND a2.attr = 'icon')
{fromSql} WHERE {whereSql}
ORDER BY 5 DESC, (t.text IS NULL), t.text, e.alias, e.key_json
LIMIT @take OFFSET @skip";
    foreach (var (n, v) in bind) cmd.Parameters.AddWithValue(n, v);
    cmd.Parameters.AddWithValue("@take", take);
    cmd.Parameters.AddWithValue("@skip", skip);

    var rows = new List<object>();
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        rows.Add(new
        {
            key_json = reader.GetString(0),
            alias = reader.IsDBNull(1) ? null : reader.GetString(1),
            present_on = reader.GetString(2),
            name = reader.IsDBNull(3) ? null : reader.GetString(3),
            pending = reader.GetInt64(4),
            conflicts = reader.GetInt64(5),
            icon = reader.IsDBNull(6) ? null : reader.GetString(6),
        });
    }
    return Results.Json(new { total, offset = skip, limit = take, entities = rows });
});

// ---- Entity detail: every attribute with ownership, conflict state, edit state ----
app.MapGet("/api/entity", (string type, string key) =>
{
    using var conn = OpenDb();
    string? alias = null, presentOn = null, name = null, description = null, nameAlias = null, descAlias = null;
    string? serverTable = null, clientTable = null, keyCols = null;
    using (var ecmd = conn.CreateCommand())
    {
        ecmd.CommandText = @"SELECT e.alias, e.present_on, t.server_table, t.client_table, t.key_cols FROM unified_entity e
JOIN unified_entity_type t ON t.entity_type = e.entity_type
WHERE e.entity_type = @t AND e.key_json = @k";
        ecmd.Parameters.AddWithValue("@t", type);
        ecmd.Parameters.AddWithValue("@k", key);
        using var r = ecmd.ExecuteReader();
        if (!r.Read()) return Results.NotFound(new { error = "entity not found" });
        alias = r.IsDBNull(0) ? null : r.GetString(0);
        presentOn = r.GetString(1);
        serverTable = r.IsDBNull(2) ? null : r.GetString(2);
        clientTable = r.IsDBNull(3) ? null : r.GetString(3);
        keyCols = r.GetString(4);
    }

    var attrs = new List<object>();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = @"
SELECT a.attr, a.value, a.edited, IFNULL(o.owner, 'both'), c.server_value, c.client_value, IFNULL(c.resolution, '')
FROM unified_attr a
LEFT JOIN unified_attr_owner o ON o.entity_type = a.entity_type AND o.attr = a.attr
LEFT JOIN unified_conflict c ON c.entity_type = a.entity_type AND c.key_json = a.key_json AND c.attr = a.attr
WHERE a.entity_type = @t AND a.key_json = @k
ORDER BY CASE IFNULL(o.owner,'both') WHEN 'both' THEN 0 WHEN 'client' THEN 1 ELSE 2 END, a.attr";
        cmd.Parameters.AddWithValue("@t", type);
        cmd.Parameters.AddWithValue("@k", key);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var attr = r.GetString(0);
            var value = r.IsDBNull(1) ? null : r.GetString(1);
            attrs.Add(new
            {
                attr,
                value,
                edited = r.GetInt64(2) != 0,
                owner = r.GetString(3),
                server_value = r.IsDBNull(4) ? null : r.GetString(4),
                client_value = r.IsDBNull(5) ? null : r.GetString(5),
                resolution = r.IsDBNull(6) ? null : r.GetString(6),
            });
            if (attr == "name2") { nameAlias = value; }
            if (attr == "description2") { descAlias = value; }
        }
    }
    name = ResolveText(conn, nameAlias);
    description = ResolveText(conn, descAlias);
    // The client resolves item display text KEY-FIRST: it looks up "Item.Name2.<row alias>" in the
    // text table and only falls back to the row the name2/description2 ref points at when that key
    // is missing (bnsre RE, in-game verified). When the ref is NOT the item's own key, the shown
    // text is INHERITED -- editing it would rewrite the shared row for every item falling back to
    // it, so the UI flags it and saveEdits creates the item's own key instead.
    var nameOwnKey = nameAlias != null && alias != null && nameAlias == "Item.Name2." + alias;
    var descOwnKey = descAlias != null && alias != null && descAlias == "Item.Desc2." + alias;

    // best-effort schema-table mapping so field types (dropdowns/ref autocomplete) still work
    string? schemaTable = SchemaGraphInstance.Tables.ContainsKey(type) ? type : null;
    if (schemaTable == null && serverTable != null && SchemaGraphInstance.Tables.Count > 0)
        schemaTable = ResolveSchemaTableName(serverTable, SchemaGraphInstance);
    var fieldTypes = schemaTable != null && SchemaGraphInstance.Tables.TryGetValue(schemaTable, out var byAttr)
        ? byAttr.ToDictionary(kv => kv.Key, kv => (object)new { kind = kv.Value.Kind, options = kv.Value.Options, refTable = kv.Value.RefTable })
        : new Dictionary<string, object>();

    return Results.Json(new
    {
        entity_type = type, key_json = key, alias, present_on = presentOn,
        server_table = serverTable, client_table = clientTable, key_cols = keyCols,
        attrs, fieldTypes, schemaTable,
        name, description, nameAlias, descAlias, nameOwnKey, descOwnKey,
    });
});

// ---- Edit: upsert unified_attr rows (edited=1). One write here = both sides after write-back. ----
var entityAttrCache = new Dictionary<string, List<(string attr, long count)>>(); // see /api/entity-attrs below
app.MapPut("/api/entity/{type}", (string type, EditRequest body) =>
{
    if (body.Edits is not { Count: > 0 }) return Results.BadRequest(new { error = "no edits" });
    using var conn = OpenDb();
    using (var v = conn.CreateCommand())
    {
        v.CommandText = "SELECT COUNT(*) FROM unified_entity_type WHERE entity_type = @t";
        v.Parameters.AddWithValue("@t", type);
        if ((long)v.ExecuteScalar() == 0) return Results.NotFound(new { error = "unknown entity type" });
    }
    using var tx = conn.BeginTransaction();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"
INSERT INTO unified_attr(entity_type, key_json, attr, value, edited, edited_at)
VALUES (@t, @k, @attr, @v, 1, datetime('now'))
ON CONFLICT(entity_type, key_json, attr) DO UPDATE
SET value = excluded.value, edited = 1, edited_at = datetime('now')";
    cmd.Parameters.AddWithValue("@t", type);
    cmd.Parameters.AddWithValue("@k", body.KeyJson);
    cmd.Transaction = tx;
    var attrP = cmd.Parameters.Add("@attr", SqliteType.Text);
    var valP = cmd.Parameters.Add("@v", SqliteType.Text);
    foreach (var (attr, value) in body.Edits)
    {
        attrP.Value = attr;
        valP.Value = (object?)value ?? DBNull.Value;
        cmd.ExecuteNonQuery();
    }
    tx.Commit();
    lock (entityAttrCache) entityAttrCache.Clear(); // an upsert can introduce an attr this family never had
    long pending;
    using (var p = conn.CreateCommand())
    {
        p.CommandText = "SELECT COUNT(*) FROM unified_attr WHERE edited = 1";
        pending = (long)p.ExecuteScalar()!;
    }
    return Results.Json(new { ok = true, applied = body.Edits.Count, pending });
});

// ---- Attribute-name autocomplete for the entity search box: the family's REAL attribute names
// with how many entities carry each. Prefix matches rank before substring matches. The per-family
// GROUP BY is a full scan of that family's rows, so the result is cached in-process; the cache is
// dropped by any edit that could have created a new attr (see PUT /api/entity above).
app.MapGet("/api/entity-attrs", (string type, string? q, int? limit) =>
{
    List<(string attr, long count)> attrs;
    lock (entityAttrCache)
    {
        if (!entityAttrCache.TryGetValue(type, out attrs))
        {
            using var conn = OpenDb();
            attrs = new List<(string, long)>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT attr, COUNT(*) FROM unified_attr WHERE entity_type = @t GROUP BY attr ORDER BY attr";
            cmd.Parameters.AddWithValue("@t", type);
            using var r = cmd.ExecuteReader();
            while (r.Read()) attrs.Add((r.GetString(0), r.GetInt64(1)));
            entityAttrCache[type] = attrs;
        }
    }
    var term = (q ?? "").Trim().ToLowerInvariant();
    IEnumerable<(string attr, long count)> ordered = attrs;
    if (term.Length > 0)
        ordered = attrs.Where(a => a.attr.ToLowerInvariant().StartsWith(term))
            .Concat(attrs.Where(a => !a.attr.ToLowerInvariant().StartsWith(term) && a.attr.ToLowerInvariant().Contains(term)));
    var take = Math.Clamp(limit ?? 8, 1, 25);
    return Results.Json(new
    {
        total = attrs.Count,
        attrs = ordered.Take(take).Select(a => new { attr = a.attr, entities = a.count }),
    });
});

// ---- Edit the display text itself (client_text rows referenced by name2/description2) ----
app.MapPut("/api/text", (TextEditRequest body) =>
{
    if (string.IsNullOrWhiteSpace(body.Alias)) return Results.BadRequest(new { error = "alias required" });
    using var conn = OpenDb();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "UPDATE client_text SET text = @t WHERE alias = @a";
    cmd.Parameters.AddWithValue("@t", (object?)body.Text ?? DBNull.Value);
    cmd.Parameters.AddWithValue("@a", body.Alias);
    var affected = cmd.ExecuteNonQuery();
    return affected == 0
        ? Results.NotFound(new { error = "no text row for alias" })
        : Results.Json(new { ok = true, rows = affected });
});

// Upsert variant used for own-key renames: the client resolves item text KEY-FIRST
// ("Item.Name2.<row alias>"), so giving an item a unique display name means creating that key
// when it doesn't exist yet (plus repointing the item's name2 ref at it -- done by the caller
// through the normal entity-edit queue). Insert takes the next sequential auto-id: text is an
// AutoKey table, ids are walk positions in the compiled library.
app.MapPut("/api/text-upsert", (TextEditRequest body) =>
{
    if (string.IsNullOrWhiteSpace(body.Alias)) return Results.BadRequest(new { error = "alias required" });
    using var conn = OpenDb();
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "UPDATE client_text SET text = @t WHERE alias = @a";
        cmd.Parameters.AddWithValue("@t", (object?)body.Text ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@a", body.Alias);
        if (cmd.ExecuteNonQuery() > 0)
            return Results.Json(new { ok = true, created = false });
    }
    long nextAutoId;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT COALESCE(MAX(CAST(\"auto-id\" AS INTEGER)), 0) + 1 FROM client_text";
        nextAutoId = (long)cmd.ExecuteScalar()!;
    }
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "INSERT INTO client_text (\"auto-id\", alias, text) VALUES (@a, @al, @t)";
        cmd.Parameters.AddWithValue("@a", nextAutoId);
        cmd.Parameters.AddWithValue("@al", body.Alias);
        cmd.Parameters.AddWithValue("@t", (object?)body.Text ?? "");
        cmd.ExecuteNonQuery();
    }
    return Results.Json(new { ok = true, created = true });
});

// ---- Run the targeted write-back (seconds; covers every family incl. quests/missions/zones) ----
app.MapPost("/api/writeback", async () =>
{
    var (ok, output) = await RunProcess(AppConfig.RubyExe, new[] { AppConfig.WritebackScript, AppConfig.DbPath });
    long pending;
    using (var conn = OpenDb())
    using (var p = conn.CreateCommand())
    {
        p.CommandText = "SELECT COUNT(*) FROM unified_attr WHERE edited = 1";
        pending = (long)p.ExecuteScalar()!;
    }
    return Results.Json(new { ok, pending, output });
});

// ---- Conflicts ----
// All conflict reads filter resolution IS NULL: a resolved conflict (per-attr keep, or the
// case-only bulk resolve below) is decided and staged as an edit -- triage shouldn't keep
// counting it. The rows stay in unified_conflict as a historical record until the next
// bootstrap re-compares the actual tables.
app.MapGet("/api/conflict-summary", () =>
{
    using var conn = OpenDb();
    var rows = new List<object>();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT entity_type, attr, conflicts, sample_server, sample_client FROM v_conflict_summary ORDER BY conflicts DESC";
    using var r = cmd.ExecuteReader();
    while (r.Read())
        rows.Add(new { entity_type = r.GetString(0), attr = r.GetString(1), conflicts = r.GetInt64(2), sample_server = r.IsDBNull(3) ? null : r.GetString(3), sample_client = r.IsDBNull(4) ? null : r.GetString(4) });
    return Results.Json(rows);
});

app.MapGet("/api/conflicts", (string? type, string? attr, int? offset, int? limit) =>
{
    using var conn = OpenDb();
    var take = Math.Clamp(limit ?? 100, 1, 500);
    var skip = Math.Max(offset ?? 0, 0);
    var where = new List<string> { "c.resolution IS NULL" };
    if (!string.IsNullOrWhiteSpace(type)) where.Add("c.entity_type = @type");
    if (!string.IsNullOrWhiteSpace(attr)) where.Add("c.attr = @attr");
    var whereSql = where.Count > 0 ? "WHERE " + string.Join(" AND ", where) : "";

    long total;
    using (var cc = conn.CreateCommand())
    {
        cc.CommandText = $"SELECT COUNT(*) FROM unified_conflict c {whereSql}";
        if (!string.IsNullOrWhiteSpace(type)) cc.Parameters.AddWithValue("@type", type);
        if (!string.IsNullOrWhiteSpace(attr)) cc.Parameters.AddWithValue("@attr", attr);
        total = (long)cc.ExecuteScalar()!;
    }
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $@"
SELECT c.entity_type, c.key_json, c.attr, c.server_value, c.client_value, c.resolution,
  (SELECT e.alias FROM unified_entity e WHERE e.entity_type = c.entity_type AND e.key_json = c.key_json)
FROM unified_conflict c {whereSql} ORDER BY c.entity_type, c.attr, c.key_json LIMIT @take OFFSET @skip";
    if (!string.IsNullOrWhiteSpace(type)) cmd.Parameters.AddWithValue("@type", type);
    if (!string.IsNullOrWhiteSpace(attr)) cmd.Parameters.AddWithValue("@attr", attr);
    cmd.Parameters.AddWithValue("@take", take);
    cmd.Parameters.AddWithValue("@skip", skip);
    var rows = new List<object>();
    using var r = cmd.ExecuteReader();
    while (r.Read())
        rows.Add(new { entity_type = r.GetString(0), key_json = r.GetString(1), attr = r.GetString(2), server_value = r.IsDBNull(3) ? null : r.GetString(3), client_value = r.IsDBNull(4) ? null : r.GetString(4), resolution = r.IsDBNull(5) ? null : r.GetString(5), alias = r.IsDBNull(6) ? null : r.GetString(6) });
    return Results.Json(new { total, offset = skip, limit = take, conflicts = rows });
});

// ---- Resolve a conflict: apply one side's value everywhere (edit-once semantics) ----
app.MapPost("/api/conflict-resolve", (ConflictResolveRequest body) =>
{
    using var conn = OpenDb();
    string? chosen;
    using (var c = conn.CreateCommand())
    {
        c.CommandText = "SELECT server_value, client_value FROM unified_conflict WHERE entity_type=@t AND key_json=@k AND attr=@a";
        c.Parameters.AddWithValue("@t", body.EntityType);
        c.Parameters.AddWithValue("@k", body.KeyJson);
        c.Parameters.AddWithValue("@a", body.Attr);
        using var r = c.ExecuteReader();
        if (!r.Read()) return Results.NotFound(new { error = "conflict not found" });
        chosen = body.Keep == "client" ? (r.IsDBNull(1) ? null : r.GetString(1)) : (r.IsDBNull(0) ? null : r.GetString(0));
    }
    using var tx = conn.BeginTransaction();
    using (var u = conn.CreateCommand())
    {
        u.Transaction = tx;
        u.CommandText = @"INSERT INTO unified_attr(entity_type, key_json, attr, value, edited, edited_at)
VALUES (@t, @k, @a, @v, 1, datetime('now'))
ON CONFLICT(entity_type, key_json, attr) DO UPDATE SET value = excluded.value, edited = 1, edited_at = datetime('now')";
        u.Parameters.AddWithValue("@t", body.EntityType);
        u.Parameters.AddWithValue("@k", body.KeyJson);
        u.Parameters.AddWithValue("@a", body.Attr);
        u.Parameters.AddWithValue("@v", (object?)chosen ?? DBNull.Value);
        u.ExecuteNonQuery();
    }
    using (var rc = conn.CreateCommand())
    {
        rc.Transaction = tx;
        rc.CommandText = "UPDATE unified_conflict SET resolution = @res WHERE entity_type=@t AND key_json=@k AND attr=@a";
        rc.Parameters.AddWithValue("@res", body.Keep == "client" ? "client" : "server");
        rc.Parameters.AddWithValue("@t", body.EntityType);
        rc.Parameters.AddWithValue("@k", body.KeyJson);
        rc.Parameters.AddWithValue("@a", body.Attr);
        rc.ExecuteNonQuery();
    }
    tx.Commit();
    return Results.Json(new { ok = true, applied = chosen, note = "queued as an edit -- run write-back to push it to both sides" });
});

// ---- Bulk-resolve conflicts whose ONLY difference is letter case, keeping the SERVER casing.
// ~68k of the ~82k conflicts are pure case drift (gem pouch-appearance "Normal-Box-Grade1" vs
// "normal-box-grade1", "Gem-1" vs "gem-1", ...). SQLite's lower() is ASCII-only, which is fine --
// these values are ASCII aliases. Same semantics as the per-attr resolve, just set-based: stage
// the server value as the unified value (edited=1), mark the conflict rows resolved; write-back
// then pushes the server casing into the client copy too.
app.MapGet("/api/conflict-case-count", () =>
{
    using var conn = OpenDb();
    using var c = conn.CreateCommand();
    c.CommandText = CaseOnlyWhereSql("SELECT COUNT(*) FROM unified_conflict", "");
    return Results.Json(new { count = (long)c.ExecuteScalar()! });
});

app.MapPost("/api/conflict-resolve-case", () =>
{
    using var conn = OpenDb();
    using var tx = conn.BeginTransaction();
    long staged;
    using (var u = conn.CreateCommand())
    {
        u.Transaction = tx;
        u.CommandText = CaseOnlyWhereSql(@"
INSERT INTO unified_attr(entity_type, key_json, attr, value, edited, edited_at)
SELECT c.entity_type, c.key_json, c.attr, c.server_value, 1, datetime('now')
FROM unified_conflict c", @"
ON CONFLICT(entity_type, key_json, attr) DO UPDATE
SET value = excluded.value, edited = 1, edited_at = datetime('now')");
        staged = u.ExecuteNonQuery();
    }
    using (var rc = conn.CreateCommand())
    {
        rc.Transaction = tx;
        rc.CommandText = CaseOnlyWhereSql("UPDATE unified_conflict SET resolution = 'server'", "");
        rc.ExecuteNonQuery();
    }
    tx.Commit();
    long pending;
    using (var p = conn.CreateCommand())
    {
        p.CommandText = "SELECT COUNT(*) FROM unified_attr WHERE edited = 1";
        pending = (long)p.ExecuteScalar()!;
    }
    return Results.Json(new { ok = true, staged, pending, note = "queued as edits -- run write-back to push server casing to both sides" });
});

string CaseOnlyWhereSql(string head, string tail) => $@"
{head}
WHERE server_value IS NOT NULL AND client_value IS NOT NULL
  AND server_value <> client_value
  AND lower(server_value) = lower(client_value)
  AND resolution IS NULL{tail}";

// ---- Bulk-resolve every unresolved conflict of one (entity_type, attr) pair with the chosen
// side's value -- the drill-down's "keep server/client for ALL N" buttons. Same staging
// semantics as the per-row resolve, just set-based (npc/run-speed alone is ~3.6k rows).
app.MapPost("/api/conflict-resolve-attr", (ConflictResolveAttrRequest body) =>
{
    if (body.Keep is not ("server" or "client")) return Results.BadRequest(new { error = "keep must be server or client" });
    using var conn = OpenDb();
    using var tx = conn.BeginTransaction();
    string valCol = body.Keep == "server" ? "server_value" : "client_value";
    long staged;
    using (var u = conn.CreateCommand())
    {
        u.Transaction = tx;
        u.CommandText = $@"
INSERT INTO unified_attr(entity_type, key_json, attr, value, edited, edited_at)
SELECT c.entity_type, c.key_json, c.attr, c.{valCol}, 1, datetime('now')
FROM unified_conflict c
WHERE c.entity_type = @t AND c.attr = @a AND c.resolution IS NULL
ON CONFLICT(entity_type, key_json, attr) DO UPDATE
SET value = excluded.value, edited = 1, edited_at = datetime('now')";
        u.Parameters.AddWithValue("@t", body.EntityType);
        u.Parameters.AddWithValue("@a", body.Attr);
        staged = u.ExecuteNonQuery();
    }
    using (var rc = conn.CreateCommand())
    {
        rc.Transaction = tx;
        rc.CommandText = "UPDATE unified_conflict SET resolution = @res WHERE entity_type = @t AND attr = @a AND resolution IS NULL";
        rc.Parameters.AddWithValue("@res", body.Keep);
        rc.Parameters.AddWithValue("@t", body.EntityType);
        rc.Parameters.AddWithValue("@a", body.Attr);
        rc.ExecuteNonQuery();
    }
    tx.Commit();
    long pending;
    using (var p = conn.CreateCommand())
    {
        p.CommandText = "SELECT COUNT(*) FROM unified_attr WHERE edited = 1";
        pending = (long)p.ExecuteScalar()!;
    }
    return Results.Json(new { ok = true, staged, pending, note = "queued as edits -- run write-back to apply them to both sides" });
});

// ---- Edit history (auto-filled by the unified_attr trigger) ----
app.MapGet("/api/edithistory", (int? limit) =>
{
    using var conn = OpenDb();
    var take = Math.Clamp(limit ?? 100, 1, 1000);
    var rows = new List<object>();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = @"SELECT id, entity_type, key_json, attr, old_value, new_value, at, by
FROM unified_edit_log ORDER BY id DESC LIMIT @take";
    cmd.Parameters.AddWithValue("@take", take);
    using var r = cmd.ExecuteReader();
    while (r.Read())
        rows.Add(new { id = r.GetInt64(0), entity_type = r.GetString(1), key_json = r.GetString(2), attr = r.GetString(3), old_value = r.IsDBNull(4) ? null : r.GetString(4), new_value = r.IsDBNull(5) ? null : r.GetString(5), at = r.GetString(6), by = r.IsDBNull(7) ? null : r.GetString(7) });
    return Results.Json(rows);
});

// ---- Revert an edit to its previous value (from the trigger's log) ----
app.MapPost("/api/edit-revert", (EditRevertRequest body) =>
{
    using var conn = OpenDb();
    string? oldValue;
    using (var c = conn.CreateCommand())
    {
        c.CommandText = "SELECT old_value FROM unified_edit_log WHERE entity_type=@t AND key_json=@k AND attr=@a ORDER BY id DESC LIMIT 1";
        c.Parameters.AddWithValue("@t", body.EntityType);
        c.Parameters.AddWithValue("@k", body.KeyJson);
        c.Parameters.AddWithValue("@a", body.Attr);
        var res = c.ExecuteScalar();
        if (res == null) return Results.NotFound(new { error = "no history for this edit" });
        oldValue = res as string;
    }
    using var u = conn.CreateCommand();
    u.CommandText = @"INSERT INTO unified_attr(entity_type, key_json, attr, value, edited, edited_at)
VALUES (@t, @k, @a, @v, 1, datetime('now'))
ON CONFLICT(entity_type, key_json, attr) DO UPDATE SET value = excluded.value, edited = 1, edited_at = datetime('now')";
    u.Parameters.AddWithValue("@t", body.EntityType);
    u.Parameters.AddWithValue("@k", body.KeyJson);
    u.Parameters.AddWithValue("@a", body.Attr);
    u.Parameters.AddWithValue("@v", (object?)oldValue ?? DBNull.Value);
    u.ExecuteNonQuery();
    return Results.Json(new { ok = true, revertedTo = oldValue });
});

// ---- Create a brand-new item by cloning an existing one (server + client rows + fresh client_text name/
// description entries) with a new id/level and new display text -- see findings/new-item-creation.md for
// why cloning a real row, rather than hand-building one from a blank form, is what's actually implemented
// here: it's the only way to guarantee every required/default-value field the schema demands is present
// without this project re-deriving that rule set (bns-data-gui doesn't load the TableDefs schema itself).
app.MapPost("/api/items/{family}/duplicate", async (string family, DuplicateItemRequest body) =>
{
    if (!Families.TryGetValue(family, out var fc)) return Results.NotFound(new { error = "unknown family" });
    if (string.IsNullOrWhiteSpace(body.Name)) return Results.BadRequest(new { error = "name is required" });
    using var conn = OpenDb();

    long templateServerRow, templateClientRow;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = $"SELECT _row FROM \"{fc.ServerTable}\" WHERE id=@id AND level=@level LIMIT 1";
        cmd.Parameters.AddWithValue("@id", body.TemplateId);
        cmd.Parameters.AddWithValue("@level", body.TemplateLevel);
        var result = cmd.ExecuteScalar();
        if (result == null) return Results.NotFound(new { error = "template item not found (server side)" });
        templateServerRow = (long)result;
    }
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = $"SELECT _row FROM \"{fc.ClientTable}\" WHERE id=@id AND level=@level LIMIT 1";
        cmd.Parameters.AddWithValue("@id", body.TemplateId);
        cmd.Parameters.AddWithValue("@level", body.TemplateLevel);
        var result = cmd.ExecuteScalar();
        if (result == null) return Results.NotFound(new { error = "template item not found (client side)" });
        templateClientRow = (long)result;
    }

    var newId = body.NewId ?? NextFreeItemId(conn, fc);
    var newLevel = body.NewLevel ?? 1;

    // The client's item library keys rows by (id, level) across ALL families as one keyspace --
    // a duplicate pair means the ORIGINAL row wins and the new one is silently ignored in-game
    // (bnsre RE, in-game verified). So the collision check must span every family's tables, not
    // just the one being inserted into.
    foreach (var (otherFamily, ofc) in Families)
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT COUNT(*) FROM \"{ofc.ServerTable}\" WHERE id=@id AND level=@level " +
                              $"UNION ALL SELECT COUNT(*) FROM \"{ofc.ClientTable}\" WHERE id=@id AND level=@level";
            cmd.Parameters.AddWithValue("@id", newId);
            cmd.Parameters.AddWithValue("@level", newLevel);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (r.GetInt64(0) > 0)
                    return Results.BadRequest(new { error = $"id {newId} level {newLevel} already exists in the {otherFamily} family -- the client item library keys rows by (id, level) as one shared keyspace, and the original row always wins" });
        }
    }

    var itemAlias = $"Custom_{family}_{newId}";
    var nameAlias = $"Item.Name2.Custom_{newId}";
    var descAlias = $"Item.Desc2.Custom_{newId}";

    long nextAutoId;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = "SELECT COALESCE(MAX(CAST(\"auto-id\" AS INTEGER)), 0) + 1 FROM client_text";
        nextAutoId = (long)cmd.ExecuteScalar()!;
    }
    async Task InsertText(string alias, string text)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO client_text (\"auto-id\", alias, text) VALUES (@a, @al, @t)";
        cmd.Parameters.AddWithValue("@a", nextAutoId++);
        cmd.Parameters.AddWithValue("@al", alias);
        cmd.Parameters.AddWithValue("@t", text);
        await cmd.ExecuteNonQueryAsync();
    }
    await InsertText(nameAlias, body.Name!);
    await InsertText(descAlias, body.Description ?? "");

    var (okClient, _, errClient) = await CloneRow(conn, fc.ClientTable, templateClientRow, new Dictionary<string, object?>
    {
        ["id"] = newId.ToString(), ["level"] = newLevel.ToString(), ["alias"] = itemAlias,
        ["name2"] = nameAlias, ["description2"] = descAlias,
    });
    if (!okClient) return Results.BadRequest(new { error = "client clone failed: " + errClient });

    var (okServer, _, errServer) = await CloneRow(conn, fc.ServerTable, templateServerRow, new Dictionary<string, object?>
    {
        ["id"] = newId.ToString(), ["level"] = newLevel.ToString(), ["alias"] = itemAlias,
    });
    if (!okServer) return Results.BadRequest(new { error = "server clone failed: " + errServer });

    // items_resolved is a materialized snapshot, not a live view -- refresh it so the new item is
    // immediately findable via the Items tab's search, not just directly by id/level.
    await RunProcess(AppConfig.XmlLoaderExe, new[] { "script", AppConfig.DbPath, AppConfig.ItemsResolvedScriptPath });

    return Results.Json(new
    {
        ok = true, family, id = newId, level = newLevel, alias = itemAlias,
        touchedTables = new[] { "client_text", fc.ClientTable, fc.ServerTable, "items_resolved" },
    });
});

// ---- Generic "create a new row by cloning an existing one" for a reference target that isn't an item
// family (e.g. item-brand's underlying table) -- reuses the same CloneRow() helper the item-duplicate
// flow already trusts, just addressed by raw table name instead of a curated FamilyConfig. Always sets a
// fresh "alias" (the column every ref-typed field's autocomplete is keyed on), leaves every other column
// as a verbatim copy of the template row -- same "clone a known-good row rather than build one from a
// blank form" reasoning as duplicate-item (see findings/new-item-creation.md).
app.MapPost("/api/tables/{table}/clone-row", async (string table, CloneRowRequest body) =>
{
    if (!IsKnownPrefix(table)) return Results.NotFound(new { error = "unknown table" });
    if (string.IsNullOrWhiteSpace(body.Alias)) return Results.BadRequest(new { error = "alias is required" });
    using var conn = OpenDb();

    var cols = GetEditableColumns(conn, table);
    if (!cols.Contains("alias")) return Results.BadRequest(new { error = $"{table} has no alias column" });

    using (var checkCmd = conn.CreateCommand())
    {
        checkCmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\" WHERE alias = @a";
        checkCmd.Parameters.AddWithValue("@a", body.Alias);
        if ((long)checkCmd.ExecuteScalar()! > 0)
            return Results.BadRequest(new { error = $"alias '{body.Alias}' already exists in {table}" });
    }

    var (ok, newRow, error) = await CloneRow(conn, table, body.TemplateRow, new Dictionary<string, object?>
    {
        ["alias"] = body.Alias,
    });
    if (!ok) return Results.BadRequest(new { error });
    return Results.Json(new { ok = true, row = newRow, alias = body.Alias });
});

// ---- Export the server-side row change into the working D:\server-files copy (real gameplay effect) ----
app.MapPost("/api/save-server/{family}", async (string family) =>
{
    if (!Families.TryGetValue(family, out var fc)) return Results.NotFound(new { error = "unknown family" });
    using var conn = OpenDb();
    var (ok, output, exportedTo) = await ExportTable(conn, fc.ServerTable, AppConfig.ServerWorkingTree, AppConfig.ServerSourceRoot);
    return Results.Json(new { ok, output, exportedTo });
});

// ---- Rebuild client datafile.bin/localfile.bin (display name/description only, see README) ----
app.MapPost("/api/build-client", async () =>
{
    using var conn = OpenDb();
    // Bulk-export EVERY client table from SQLite into the working tree first -- building from the
    // one-time-seeded tree alone would silently drop every client-side overlay change (found the
    // hard way: a rebuild that only refreshed client_text produced dats with none of the resolved
    // conflict values). export-tree is one process for ~850 tables (~25s).
    var (exportOk, exportOutput) = await RunProcess(AppConfig.XmlLoaderExe,
        new[] { "export-tree", AppConfig.DbPath, AppConfig.ClientSourceRoot, Path.Combine(AppConfig.ClientWorkingTree, "tables") });
    if (!exportOk)
        return Results.Json(new { ok = false, stage = "export", output = exportOutput });

    // The repack templates are PURE BUILD ARTIFACTS, not long-lived state: refresh every loose file
    // from the real client's own unpacked dats first (the DB only tracks the datafile tables +
    // quest files; contextscript/engine/config statics exist nowhere else and must be carried over
    // verbatim). Re-seeding each build also makes stale or corrupted template files structurally
    // impossible -- the 2026-08-24 crash hunt found 2,331 template files from the original seeding
    // missing their leading '<' (an old BXML-conversion artifact), which broke the alias harvest
    // and shipped garbage into xml.dat.
    var reseedNotes = new List<string>();
    foreach (var (src, dst) in new[]
                 {
                     (AppConfig.ClientQuestSourceRoot, AppConfig.DatXmlTemplateDir),
                     (AppConfig.OriginalLocalDatFiles, AppConfig.DatLocalTemplateDir),
                 })
    {
        if (!Directory.Exists(src))
        {
            // A missing reseed source must degrade to "template keeps its current loose files",
            // not a 500 -- the trees this reads from are workspace copies, not install-critical.
            reseedNotes.Add($"skipped reseed (source missing): {src}");
            continue;
        }
        ReseedTree(src, dst);
    }

    // Quest files need NO export pass: writeback-quest.rb surgically edits the quest XMLs ON DISK
    // in the real client's xml.dat.files tree, and the re-seed above copies those (edited) files
    // into the template verbatim. Routing them through the DB's raw_content blobs instead exposed
    // a blob-export defect (first char of BOM-less blobs lost on read-back) that shipped malformed
    // quest files; the disk-copy path is byte-exact by construction.

    Directory.CreateDirectory(AppConfig.ClientBuildOutputDir);
    var outDatafile = Path.Combine(AppConfig.ClientBuildOutputDir, "datafile.bin");
    var outLocalfile = Path.Combine(AppConfig.ClientBuildOutputDir, "localfile.bin");
    var (buildOk, buildOutput) = await RunProcess(AppConfig.DatafileBuilderExe, new[]
    {
        "build", AppConfig.ClientWorkingTree, AppConfig.DefsPath, AppConfig.ClientVersion,
        AppConfig.LocalfileManifest, outDatafile, outLocalfile,
        // aliasExtraRoot: quest etc. only exist as loose XML inside xml.dat -- a correct datafile
        // build needs their aliases even though they're not datafile tables (see builder's
        // HarvestAliases). aliasLocalDatRoot: the local.dat loose tree completes the alias universe.
        // aliasServerRoot: dungeon proper-case alias merge only (client's own aliases corrupted).
        AppConfig.DatXmlTemplateDir, AppConfig.CompressedTypesManifest, AppConfig.DatLocalTemplateDir,
        AppConfig.ServerFilesRoot,
    });
    if (!buildOk)
        return Results.Json(new { ok = false, stage = "build", exportOutput, buildOutput });

    // Repack into real, deployable xml.dat/local.dat -- verified 2026-08-23 with a byte-identical
    // unpack->repack->unpack round trip against the real installed client's own files. Overwrite the two
    // .bin files in the persistent template dirs (everything else in them is the real client's other loose
    // xml.dat/local.dat entries, untouched) then repack each in place.
    File.Copy(outDatafile, Path.Combine(AppConfig.DatXmlTemplateDir, "datafile.bin"), overwrite: true);
    File.Copy(outLocalfile, Path.Combine(AppConfig.DatLocalTemplateDir, "localfile.bin"), overwrite: true);
    var (xmlRepackOk, xmlRepackOutput) = await RunProcess(AppConfig.BnsDatCliExe, new[] { "repack", AppConfig.DatXmlTemplateDir });
    var (localRepackOk, localRepackOutput) = await RunProcess(AppConfig.BnsDatCliExe, new[] { "repack", AppConfig.DatLocalTemplateDir });
    var repackOk = xmlRepackOk && localRepackOk;
    var outXmlDat = AppConfig.DatXmlTemplateDir.Replace(".files", "");
    var outLocalDat = AppConfig.DatLocalTemplateDir.Replace(".files", "");

    return Results.Json(new
    {
        ok = repackOk,
        stage = repackOk ? "done" : "repack",
        reseedNotes,
        exportOutput,
        buildOutput,
        xmlRepackOutput,
        localRepackOutput,
        outDatafile,
        outLocalfile,
        outXmlDat = repackOk ? outXmlDat : null,
        outLocalDat = repackOk ? outLocalDat : null,
    });
});

// ---- Client build status + deploy-to-game -----------------------------------------------------
// "Rebuild client" only produces dat-template\xml.dat / local.dat; installing them into the live
// game folder used to be a manual copy-paste step. These close that gap: status reports what is
// built and whether the game folder already carries exactly that build (content compare), deploy
// backs the current game pair up ONCE (.zcode-bak, so the pre-tooling originals survive any
// number of deploys) then installs the fresh pair, and action=restore rolls the backup back.

app.MapGet("/api/client-build-status", () =>
{
    var pairs = BuildDeployPairs();
    var items = new List<object>();
    foreach (var (name, built, game) in pairs)
    {
        var hasBuilt = File.Exists(built);
        var hasGame = File.Exists(game);
        items.Add(new
        {
            name,
            builtPath = built,
            builtSize = hasBuilt ? new FileInfo(built).Length : 0,
            builtAt = hasBuilt ? new FileInfo(built).LastWriteTime.ToString("yyyy-MM-dd HH:mm") : null,
            gamePath = game,
            installed = hasBuilt && hasGame && FileHash(built) == FileHash(game),
            backupExists = File.Exists(game + ".zcode-bak"),
        });
    }
    return Results.Json(new { ok = true, items });
});

app.MapPost("/api/deploy-client", (string? action) =>
{
    var restore = action == "restore";
    var pairs = BuildDeployPairs();
    var results = new List<object>();
    var allOk = true;
    foreach (var (name, built, game) in pairs)
    {
        try
        {
            if (restore)
            {
                var bak = game + ".zcode-bak";
                if (!File.Exists(bak))
                {
                    allOk = false;
                    results.Add(new { name, ok = false, error = "no backup exists" });
                    continue;
                }
                File.Copy(bak, game, overwrite: true);
                results.Add(new { name, ok = true, detail = "backup restored" });
            }
            else
            {
                if (!File.Exists(built))
                {
                    allOk = false;
                    results.Add(new { name, ok = false, error = "not built yet (run Rebuild client first)" });
                    continue;
                }
                if (File.Exists(game) && !File.Exists(game + ".zcode-bak"))
                    File.Copy(game, game + ".zcode-bak"); // first deploy keeps the pre-tooling original
                File.Copy(built, game, overwrite: true);
                results.Add(new { name, ok = true, detail = $"installed ({new FileInfo(game).Length:N0} bytes)" });
            }
        }
        catch (Exception ex)
        {
            allOk = false;
            results.Add(new { name, ok = false, error = ex.Message });
        }
    }
    return Results.Json(new { ok = allOk, results });
});

(string name, string built, string game)[] BuildDeployPairs() => new[]
{
    ("xml.dat", AppConfig.DatXmlTemplateDir.Replace(".files", ""), Settings.GameXmlDatPath ?? AppConfig.GameXmlDatPath),
    ("local.dat", AppConfig.DatLocalTemplateDir.Replace(".files", ""), Settings.GameLocalDatPath ?? AppConfig.GameLocalDatPath),
};

string FileHash(string path)
{
    using var md5 = System.Security.Cryptography.MD5.Create();
    using var fs = File.OpenRead(path);
    return Convert.ToHexString(md5.ComputeHash(fs));
}

// ---- Server push & deploy (settings + status + install; closes the edit-once loop server-side) --
// "Push server" exports single families into the server working tree, and the unified write-back's
// surgical fan-out patches attribute-level edits into the live D:\service trees -- but no path ever
// installed a WHOLE tree: raw-table edits, cloned rows and anything the fan-out doesn't model stayed
// in scratch forever. deploy-server closes that gap:
//   1. refresh the ENTIRE working tree from SQLite via export-tree (the DB is the post-write-back
//      truth -- verified 2026-09-01: the staging/server-files trees drift, 101 root tables there
//      were stale vs the DB after the 2026-08-24 sweeps);
//   2. for each configured live target, overwrite every XML that ALREADY exists there (never adds
//      or removes files), skipping byte-identical ones, and keep a one-time per-target
//      <dir>.zcode-bak.zip holding each file's pre-tooling content the first time it is replaced.
// Targets are web-configurable (/api/settings); defaults are the three full gamedaemon trees only.

var DeployLogPath = Path.Combine(AppConfig.ServerWorkingTree, "..", "server-deploy-log.json");

List<ServerDeployLogEntry> LoadDeployLog()
{
    try { return System.Text.Json.JsonSerializer.Deserialize<List<ServerDeployLogEntry>>(File.ReadAllText(DeployLogPath), JsonOpts) ?? new(); }
    catch { return new(); }
}

void AppendDeployLog(ServerDeployLogEntry entry)
{
    var log = LoadDeployLog();
    log.Add(entry);
    if (log.Count > 200) log = log.Skip(log.Count - 200).ToList();
    Directory.CreateDirectory(Path.GetDirectoryName(DeployLogPath)!);
    File.WriteAllText(DeployLogPath, System.Text.Json.JsonSerializer.Serialize(log, JsonOpts));
}

List<(string rel, string full)> ServerSourceXmls() =>
    Directory.EnumerateFiles(AppConfig.ServerWorkingTree, "*.xml", SearchOption.AllDirectories)
        .Where(p => !p.Contains(@"\.git\"))
        .Select(p => (rel: Path.GetRelativePath(AppConfig.ServerWorkingTree, p), full: p))
        .OrderBy(t => t.rel, StringComparer.OrdinalIgnoreCase)
        .ToList();

// Per-request hash memoization: the source tree is hashed once and shared across every target.
string HashCached(Dictionary<string, string> cache, string path)
{
    if (cache.TryGetValue(path, out var h)) return h;
    var v = FileHash(path);
    cache[path] = v;
    return v;
}

(int matched, int missing, int differ, List<string> sample) ScanTarget(
    List<(string rel, string full)> source, string targetPath, bool deep, Dictionary<string, string> hashCache)
{
    int matched = 0, missing = 0, differ = 0;
    var sample = new List<string>();
    foreach (var (rel, full) in source)
    {
        var dst = Path.Combine(targetPath, rel);
        if (!File.Exists(dst)) { missing++; continue; }
        matched++;
        var differs = deep
            ? HashCached(hashCache, full) != HashCached(hashCache, dst)
            : new FileInfo(full).Length != new FileInfo(dst).Length; // cheap check; deep=1 MD5-compares
        if (differs) { differ++; if (sample.Count < 10) sample.Add(rel); }
    }
    return (matched, missing, differ, sample);
}

app.MapGet("/api/settings", () => Results.Json(new
{
    ok = true,
    settingsPath = SettingsPath,
    serverWorkingTree = AppConfig.ServerWorkingTree,
    serverDeployTargets = Settings.ServerDeployTargets,
    gameXmlDatPath = Settings.GameXmlDatPath ?? AppConfig.GameXmlDatPath,
    gameXmlDatDefault = AppConfig.GameXmlDatPath,
    gameXmlDatOverride = Settings.GameXmlDatPath,
    gameLocalDatPath = Settings.GameLocalDatPath ?? AppConfig.GameLocalDatPath,
    gameLocalDatDefault = AppConfig.GameLocalDatPath,
    gameLocalDatOverride = Settings.GameLocalDatPath,
}));

app.MapPut("/api/settings", (GuiSettingsData body) =>
{
    var targets = (body.ServerDeployTargets ?? new List<DeployTarget>())
        .Select(t => new DeployTarget { Name = (t.Name ?? "").Trim(), Path = (t.Path ?? "").Trim() })
        .ToList();
    targets.RemoveAll(t => t.Name.Length == 0 && t.Path.Length == 0);
    for (var i = 0; i < targets.Count; i++)
        if (targets[i].Name.Length == 0) targets[i].Name = "target " + (i + 1);
    var noPath = targets.Where(t => t.Path.Length == 0).Select(t => t.Name).ToList();
    if (noPath.Count > 0)
        return Results.Json(new { ok = false, error = "targets with no path: " + string.Join(", ", noPath) });
    var dupes = targets.GroupBy(t => t.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
    if (dupes.Count > 0)
        return Results.Json(new { ok = false, error = "duplicate target names: " + string.Join(", ", dupes) });
    var xmlDat = string.IsNullOrWhiteSpace(body.GameXmlDatPath) ? null : body.GameXmlDatPath.Trim();
    var localDat = string.IsNullOrWhiteSpace(body.GameLocalDatPath) ? null : body.GameLocalDatPath.Trim();
    foreach (var (label, p) in new[] { ("gameXmlDatPath", xmlDat), ("gameLocalDatPath", localDat) })
        if (p != null && !Directory.Exists(Path.GetDirectoryName(p)))
            return Results.Json(new { ok = false, error = $"{label}: directory does not exist: {Path.GetDirectoryName(p)}" });
    Settings.ServerDeployTargets = targets;
    Settings.GameXmlDatPath = xmlDat;
    Settings.GameLocalDatPath = localDat;
    SaveSettings(Settings);
    return Results.Json(new { ok = true });
});

app.MapGet("/api/server-deploy-status", async (bool? deep) =>
{
    if (!Directory.Exists(AppConfig.ServerWorkingTree))
        return Results.Json(new { ok = false, error = $"server working tree missing: {AppConfig.ServerWorkingTree}" });
    var source = await Task.Run(ServerSourceXmls);
    long totalBytes = 0; var newest = DateTime.MinValue;
    foreach (var (_, full) in source)
    {
        var fi = new FileInfo(full);
        totalBytes += fi.Length;
        if (fi.LastWriteTime > newest) newest = fi.LastWriteTime;
    }
    var log = LoadDeployLog();
    var hashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var targets = new List<object>();
    foreach (var t in Settings.ServerDeployTargets)
    {
        if (!Directory.Exists(t.Path))
        {
            targets.Add(new { t.Name, t.Path, exists = false, backupExists = false, lastDeployAt = (string?)null });
            continue;
        }
        var (matched, missing, differ, sample) = await Task.Run(() => ScanTarget(source, t.Path, deep == true, hashCache));
        var last = log.LastOrDefault(e => string.Equals(e.Target, t.Name, StringComparison.OrdinalIgnoreCase));
        targets.Add(new
        {
            t.Name, t.Path, exists = true,
            backupExists = File.Exists(t.Path + ".zcode-bak.zip"),
            lastDeployAt = last?.At,
            lastDeployUpdated = last?.Updated,
            matched, missing, differCount = differ, differSample = sample,
            scan = deep == true ? "md5" : "size",
        });
    }
    return Results.Json(new
    {
        ok = true,
        source = new { path = AppConfig.ServerWorkingTree, fileCount = source.Count, totalBytes, newestWrite = newest.ToString("yyyy-MM-dd HH:mm") },
        targets,
    });
});

app.MapPost("/api/deploy-server", async (string? action, string? target, bool? refresh) =>
{
    if (action == "restore")
    {
        var t = Settings.ServerDeployTargets.FirstOrDefault(x => string.Equals(x.Name, target, StringComparison.OrdinalIgnoreCase));
        if (t == null) return Results.Json(new { ok = false, error = $"unknown target '{target}'" });
        var bak = t.Path + ".zcode-bak.zip";
        if (!File.Exists(bak)) return Results.Json(new { ok = false, error = $"no backup exists for {t.Name}" });
        var restored = 0;
        using (var zip = System.IO.Compression.ZipFile.OpenRead(bak))
            foreach (var entry in zip.Entries)
            {
                var dst = Path.Combine(t.Path, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                entry.ExtractToFile(dst, overwrite: true);
                restored++;
            }
        AppendDeployLog(new ServerDeployLogEntry { At = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Target = t.Name, Restored = restored });
        return Results.Json(new { ok = true, results = new[] { new { name = t.Name, ok = true, restored } } });
    }

    var doRefresh = refresh != false;
    string? refreshOutput = null;
    if (doRefresh)
    {
        if (!Directory.Exists(AppConfig.ServerWorkingTree))
            return Results.Json(new { ok = false, error = $"server working tree missing: {AppConfig.ServerWorkingTree}" });
        var (refreshOk, output) = await RunProcess(AppConfig.XmlLoaderExe,
            new[] { "export-tree", AppConfig.DbPath, AppConfig.ServerSourceRoot, AppConfig.ServerWorkingTree, "server_" });
        refreshOutput = output;
        if (!refreshOk)
            return Results.Json(new { ok = false, stage = "refresh", error = "export-tree failed", output });
    }

    var source = await Task.Run(ServerSourceXmls);
    var hashCache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var results = new List<object>();
    var allOk = true;
    foreach (var t in Settings.ServerDeployTargets)
    {
        try
        {
            if (!Directory.Exists(t.Path))
            {
                allOk = false;
                results.Add(new { t.Name, ok = false, error = "target directory does not exist" });
                continue;
            }
            int updated = 0, unchanged = 0, missing = 0;
            var files = new List<string>();
            System.IO.Compression.ZipArchive? backupZip = null;
            HashSet<string>? backedUp = null;
            try
            {
                foreach (var (rel, full) in source)
                {
                    var dst = Path.Combine(t.Path, rel);
                    if (!File.Exists(dst)) { missing++; continue; }
                    if (HashCached(hashCache, full) == HashCached(hashCache, dst)) { unchanged++; continue; }
                    // First time THIS file gets replaced anywhere, keep its current (pre-tooling)
                    // content in the target's one-time backup zip.
                    backupZip ??= ZipFile.Open(t.Path + ".zcode-bak.zip", ZipArchiveMode.Update);
                    backedUp ??= backupZip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var entryName = rel.Replace('\\', '/');
                    if (!backedUp.Contains(entryName))
                    {
                        var entry = backupZip.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Fastest);
                        using (var entryStream = entry.Open())
                        using (var targetStream = File.OpenRead(dst))
                            targetStream.CopyTo(entryStream);
                        backedUp.Add(entryName);
                    }
                    File.Copy(full, dst, overwrite: true);
                    updated++;
                    if (files.Count < 15) files.Add(rel);
                }
            }
            finally { backupZip?.Dispose(); }
            AppendDeployLog(new ServerDeployLogEntry
            {
                At = DateTime.Now.ToString("yyyy-MM-dd HH:mm"), Target = t.Name, Updated = updated, Unchanged = unchanged, Missing = missing,
            });
            results.Add(new { t.Name, ok = true, updated, unchanged, missing, backup = t.Path + ".zcode-bak.zip", files });
        }
        catch (Exception ex)
        {
            allOk = false;
            results.Add(new { t.Name, ok = false, error = ex.Message });
        }
    }
    return Results.Json(new { ok = allOk, refreshed = doRefresh, refreshOutput, results });
});

// ================================================================================================
// Generic table browser -- covers every table loaded from D:\server-files (702) and the real client's
// own xml.dat/local.dat dump (865), not just the curated items_resolved view above. Same generic
// schema-discovered field-editor pattern as the item editor, just addressed by table name + `_row`
// instead of the items view's (family, id, level).
// ================================================================================================

bool IsKnownPrefix(string table) => table.StartsWith("server_") || table.StartsWith("client_") || table.StartsWith("config_");

(string workingTree, string sourceRoot)? WorkingTreeFor(string table)
{
    if (table.StartsWith("server_")) return (AppConfig.ServerWorkingTree, AppConfig.ServerSourceRoot);
    if (table.StartsWith("client_")) return (Path.Combine(AppConfig.ClientWorkingTree, "tables"), AppConfig.ClientSourceRoot);
    return null; // config_ tables: no working tree wired up yet (see README)
}

// ---- List tables ----
app.MapGet("/api/tables", (string? search) =>
{
    using var conn = OpenDb();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND (name LIKE 'server_%' OR name LIKE 'client_%' OR name LIKE 'config_%' OR name LIKE 'xmldat_%')" +
        (string.IsNullOrWhiteSpace(search) ? "" : " AND name LIKE @q") + " ORDER BY name";
    if (!string.IsNullOrWhiteSpace(search)) cmd.Parameters.AddWithValue("@q", "%" + search + "%");
    var names = new List<string>();
    using (var reader = cmd.ExecuteReader())
        while (reader.Read()) names.Add(reader.GetString(0));

    // The DB now holds ~19k tables; COUNT(*) on every one (full scans on unindexed tables) made
    // this endpoint take minutes. Only compute row counts when the search narrowed the candidate
    // list to something sane; otherwise return rows = -1 ("not counted").
    var results = new List<object>();
    if (names.Count <= 200)
    {
        foreach (var name in names)
        {
            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = $"SELECT COUNT(*) FROM \"{name}\"";
            results.Add(new { name, prefix = name.Split('_')[0], rows = (long)countCmd.ExecuteScalar()! });
        }
    }
    else
    {
        foreach (var name in names)
            results.Add(new { name, prefix = name.Split('_')[0], rows = -1L });
    }
    return Results.Json(results);
});

// ---- Raw (blob) tables: the nested-XML families loaded as single-blob tables (quests,
// contextscript, tutorial/skill-training sequences, summoned-sequence). The dat build re-seeds
// its templates from the REAL files on disk, so saving writes BOTH the DB blob and the source
// file -- otherwise the next rebuild would silently ship the pre-edit content again.
app.MapGet("/api/raw-table/{table}", (string table) =>
{
    if (!table.StartsWith("xmldat_")) return Results.BadRequest(new { error = "raw tables are xmldat_*" });
    using var conn = OpenDb();
    string? src = GetSourcePath(conn, table);
    string? content = null;
    using (var cmd = conn.CreateCommand())
    {
        cmd.CommandText = $"SELECT raw_content FROM \"{table}\" WHERE _row = 1";
        using var r = cmd.ExecuteReader();
        if (r.Read()) content = r.IsDBNull(0) ? null : r.GetString(0);
    }
    return content == null
        ? Results.NotFound(new { error = "not a raw table or empty" })
        : Results.Json(new { table, sourcePath = src, content });
});

app.MapPut("/api/raw-table/{table}", (string table, RawTableEditRequest body) =>
{
    if (!table.StartsWith("xmldat_")) return Results.BadRequest(new { error = "raw tables are xmldat_*" });
    if (body.Content == null) return Results.BadRequest(new { error = "content required" });
    using var conn = OpenDb();
    var src = GetSourcePath(conn, table);
    if (src == null) return Results.NotFound(new { error = "no source_path recorded" });

    using (var tx = conn.BeginTransaction())
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"UPDATE \"{table}\" SET raw_content = @c WHERE _row = 1";
            cmd.Parameters.AddWithValue("@c", body.Content);
            if (cmd.ExecuteNonQuery() != 1)
                return Results.NotFound(new { error = "no blob row" });
        }
        tx.Commit();
    }
    // Write the real file too: utf-8 BOM like the originals, no trailing-newline games.
    // The XML must parse -- refuse to write anything System.Xml would reject at repack time.
    try
    {
        var doc = new System.Xml.XmlDocument();
        doc.LoadXml(body.Content);
    }
    catch (Exception e)
    {
        return Results.BadRequest(new { error = $"not well-formed XML: {e.Message}" });
    }
    System.Text.Encoding? detected = null;
    try
    {
        var probe = File.ReadAllBytes(src);
        if (probe.Length >= 2 && probe[0] == 0xFF && probe[1] == 0xFE) detected = System.Text.Encoding.Unicode;
    }
    catch { }
    File.WriteAllText(src, body.Content, detected ?? new System.Text.UTF8Encoding(true));
    return Results.Json(new { ok = true, sourcePath = src });
});

// ---- Browse a table's rows (compact preview columns, paginated) ----
app.MapGet("/api/tables/{table}/rows", (string table, string? search, int? offset, int? limit) =>
{
    if (!IsKnownPrefix(table)) return Results.NotFound(new { error = "unknown table" });
    using var conn = OpenDb();

    var allCols = GetEditableColumns(conn, table); // excludes _row/_attr_order/_close_space
    if (allCols.Count == 0) return Results.NotFound(new { error = "table not found or has no columns" });
    var previewCols = allCols.Take(6).ToList();
    var searchCols = allCols.Take(15).ToList(); // cap -- some tables have 200+ columns

    var take = Math.Clamp(limit ?? 100, 1, 500);
    var skip = Math.Max(offset ?? 0, 0);
    var hasSearch = !string.IsNullOrWhiteSpace(search);
    var whereClause = hasSearch ? "WHERE " + string.Join(" OR ", searchCols.Select(c => $"\"{c}\" LIKE @q")) : "";

    long total;
    using (var countCmd = conn.CreateCommand())
    {
        countCmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\" {whereClause}";
        if (hasSearch) countCmd.Parameters.AddWithValue("@q", "%" + search + "%");
        total = (long)countCmd.ExecuteScalar()!;
    }

    using var cmd = conn.CreateCommand();
    var selectCols = string.Join(", ", new[] { "_row" }.Concat(previewCols).Select(c => $"\"{c}\""));
    cmd.CommandText = $"SELECT {selectCols} FROM \"{table}\" {whereClause} ORDER BY _row LIMIT @take OFFSET @skip";
    if (hasSearch) cmd.Parameters.AddWithValue("@q", "%" + search + "%");
    cmd.Parameters.AddWithValue("@take", take);
    cmd.Parameters.AddWithValue("@skip", skip);

    var rows = new List<object>();
    using (var reader = cmd.ExecuteReader())
    {
        while (reader.Read())
        {
            var row = new Dictionary<string, object?> { ["_row"] = reader.GetInt64(0) };
            for (int i = 0; i < previewCols.Count; i++)
                row[previewCols[i]] = reader.IsDBNull(i + 1) ? null : reader.GetValue(i + 1);
            rows.Add(row);
        }
    }
    return Results.Json(new { table, total, offset = skip, limit = take, previewCols, rows });
});

// ---- Full row detail ----
app.MapGet("/api/tables/{table}/rows/{row:long}", (string table, long row) =>
{
    if (!IsKnownPrefix(table)) return Results.NotFound(new { error = "unknown table" });
    using var conn = OpenDb();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT * FROM \"{table}\" WHERE _row = @row";
    cmd.Parameters.AddWithValue("@row", row);
    using var reader = cmd.ExecuteReader();
    if (!reader.Read()) return Results.NotFound(new { error = "row not found" });

    var fields = new Dictionary<string, object?>();
    for (int i = 0; i < reader.FieldCount; i++)
    {
        var colName = reader.GetName(i);
        if (colName is "_row" or "_attr_order" or "_close_space") continue;
        fields[colName] = reader.IsDBNull(i) ? null : reader.GetValue(i);
    }
    var schemaTable = ResolveSchemaTableName(table, SchemaGraphInstance);
    var fieldTypes = schemaTable != null ? FieldTypesFor(schemaTable, fields.Keys, SchemaGraphInstance) : new();
    return Results.Json(new { table, row, fields, fieldTypes, schemaTable });
});

// ---- Per-table field types: family name for items (e.g. "weapon" -- already the exact schema name), or a
// real SQLite table name for the generic browser (resolved to a schema name server-side so the frontend
// never needs its own copy of ResolveSchemaTableName's normalization rules).
app.MapGet("/api/field-types/{table}", (string table) =>
{
    var schemaTable = Families.ContainsKey(table) ? table : ResolveSchemaTableName(table, SchemaGraphInstance);
    if (schemaTable == null || !SchemaGraphInstance.Tables.TryGetValue(schemaTable, out var byAttr))
        return Results.Json(new Dictionary<string, object>());
    var result = new Dictionary<string, object>();
    foreach (var (attr, info) in byAttr)
        result[attr] = new { kind = info.Kind, options = info.Options, refTable = info.RefTable };
    return Results.Json(result);
});

// ---- Reference-field autocomplete: given a TableDefs schema table name (e.g. "item", "item-brand"), find
// SQLite tables in this dataset that look like a match (prefix/suffix-stripped, dash/underscore-insensitive)
// and return their "alias" column values -- ref/tref-typed columns store the target row's alias string, not
// a numeric id (confirmed via bns-datafile-builder's own alias-harvest-and-resolve pass in Dump()).
// Deliberately fuzzy and multi-candidate: the "item" schema table alone spans client_weapon/client_accessory/
// client_gem/client_costume/client_grocery, so one alias list per matching table is more useful than a single
// exact hit. Note this is the FORWARD direction (schema name -> SQLite tables) and is a different lookup from
// ResolveSchemaTableName(), which is the best-effort REVERSE mapping (SQLite table -> schema name) used by the
// row-detail endpoints. The two are complementary, not duplicates -- neither subsumes the other.
app.MapGet("/api/ref-options/{refTable}", (string refTable, string? q, int? limit) =>
{
    using var conn = OpenDb();
    var take = Math.Clamp(limit ?? 200, 1, 500);
    var candidateTables = FindCandidateTables(conn, refTable);
    // Distribute the take limit fairly across every candidate table instead of letting the first one consume
    // the whole budget -- otherwise a refTable like "item" (5 candidate tables) could return 200/200 aliases
    // from client_weapon alone, with client_accessory/gem/costume/grocery never represented at all.
    var perCandidateTake = candidateTables.Count > 0 ? Math.Max(1, take / candidateTables.Count) : take;

    var hasSearch = !string.IsNullOrWhiteSpace(q);
    var results = new List<object>();
    foreach (var table in candidateTables)
    {
        var cols = GetEditableColumns(conn, table);
        if (!cols.Contains("alias")) continue;
        // alias + id (+ level for item families) so the UI can show both sides of the reference
        // and the user can find a row by typing either. Matches on alias OR id.
        var hasId = cols.Contains("id");
        var hasLevel = cols.Contains("level");
        var selectList = hasId
            ? (hasLevel ? "alias, id, level" : "alias, id, CAST(NULL AS TEXT) AS level")
            : "alias, CAST(NULL AS TEXT) AS id, CAST(NULL AS TEXT) AS level";
        var whereList = hasSearch
            ? (hasId ? "WHERE (alias LIKE @q OR CAST(id AS TEXT) LIKE @q)" : "WHERE alias LIKE @q")
            : "WHERE alias IS NOT NULL";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT {selectList} FROM \"{table}\" {whereList} ORDER BY alias LIMIT @take";
        if (hasSearch) cmd.Parameters.AddWithValue("@q", "%" + q + "%");
        cmd.Parameters.AddWithValue("@take", perCandidateTake);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0)) continue;
            results.Add(new
            {
                table,
                alias = reader.GetString(0),
                id = reader.IsDBNull(1) ? null : reader.GetValue(1)?.ToString(),
                level = reader.IsDBNull(2) ? null : reader.GetValue(2)?.ToString(),
            });
        }
    }
    return Results.Json(results.Take(take));
});

// ---- Resolve a ref-typed field's current value (an alias string) to the actual table+row it lives in,
// so the frontend can jump straight to it. Reuses the same best-effort candidate-table matching as
// /api/ref-options -- tries each candidate table in score order, returns the first one that actually has
// a row with this alias.
app.MapGet("/api/resolve-ref", (string refTable, string? alias) =>
{
    if (string.IsNullOrWhiteSpace(alias)) return Results.BadRequest(new { error = "alias is required" });
    using var conn = OpenDb();
    foreach (var table in FindCandidateTables(conn, refTable))
    {
        var cols = GetEditableColumns(conn, table);
        if (!cols.Contains("alias")) continue;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT _row FROM \"{table}\" WHERE alias = @a LIMIT 1";
        cmd.Parameters.AddWithValue("@a", alias);
        var result = cmd.ExecuteScalar();
        if (result != null) return Results.Json(new { ok = true, table, row = (long)result });
    }
    return Results.Json(new { ok = false });
});

// ---- Reverse-ref ("Referenced by") lookup: for a row's own alias, find every other real row across the
// dataset whose ref-typed column (per the schema graph's reverseRefs index) points at it. schemaTable is
// the entity-level schema name to look up reverse refs FOR -- pass "item" for any of the 5 item families
// (they all share one id/alias space per the schema -- see findings/table-relationship-graph.md's "item"
// entity-candidate entry), or the row's own resolved schemaTable field otherwise (npc/faction/effect/...).
// Scans EVERY candidate SQLite table a source schema name resolves to (not just the first), with a 5-row
// preview per (table, attr) pair -- this is a UI panel, not an export.
app.MapGet("/api/related", (string schemaTable, string alias) =>
{
    if (string.IsNullOrWhiteSpace(alias)) return Results.BadRequest(new { error = "alias is required" });
    using var conn = OpenDb();
    var results = new List<object>();
    if (!SchemaGraphInstance.ReverseRefs.TryGetValue(schemaTable, out var refs)) return Results.Json(results);

    var candidateCache = new Dictionary<string, List<string>>();
    // Dedup on the resolved (sqliteTable, attr) pair: the same real pair can be reached from multiple raw
    // schema edges (inheritance re-emits a shared field once per subtable), and a schema name can resolve
    // to MULTIPLE real candidate tables (e.g. "weapon" -> server_weapondata_default AND
    // server_weapondata_live) -- querying only the first candidate silently missed _live, the table the
    // Items editor actually writes to.
    var seenPairs = new HashSet<(string table, string attr)>();
    var pairs = new List<(string sourceSchemaTable, string sqliteTable, string attr)>();
    foreach (var r in refs)
    {
        if (!candidateCache.TryGetValue(r.SourceTable, out var candidates))
            candidateCache[r.SourceTable] = candidates = FindCandidateTables(conn, r.SourceTable);
        foreach (var sqliteTable in candidates)
        {
            var cols = GetEditableColumns(conn, sqliteTable);
            if (!cols.Contains(r.Attr)) continue;
            if (!seenPairs.Add((sqliteTable, r.Attr))) continue;
            pairs.Add((r.SourceTable, sqliteTable, r.Attr));
        }
    }

    // Counting each (table, attr) pair with its own `SELECT COUNT(*) ... WHERE attr = @a` means one full
    // table scan PER ATTR (these ref columns are unindexed), and scanning all candidates -- not just the
    // first -- multiplied that badly (585 pairs, but only 73 distinct tables). Batch every attr of one table
    // into a single `SELECT SUM(attr1 = @a), SUM(attr2 = @a), ...` so each table is scanned once, not once
    // per attr. Chunked well under SQLite's result-column limit. Counts land in countByPair; the results are
    // still emitted in the original `pairs` order so the panel's ordering is unchanged.
    var countByPair = new Dictionary<(string table, string attr), long>();
    foreach (var group in pairs.GroupBy(p => p.sqliteTable))
    {
        foreach (var chunk in group.Select(p => p.attr).Chunk(100))
        {
            using var countCmd = conn.CreateCommand();
            var sums = string.Join(", ", chunk.Select(a => $"SUM(\"{a}\" = @a)"));
            countCmd.CommandText = $"SELECT {sums} FROM \"{group.Key}\"";
            countCmd.Parameters.AddWithValue("@a", alias);
            using var reader = countCmd.ExecuteReader();
            if (!reader.Read()) continue;
            for (var i = 0; i < chunk.Length; i++)
                countByPair[(group.Key, chunk[i])] = reader.IsDBNull(i) ? 0 : reader.GetInt64(i);
        }
    }

    foreach (var (sourceSchemaTable, sqliteTable, attr) in pairs)
    {
        var count = countByPair.TryGetValue((sqliteTable, attr), out var c) ? c : 0;
        if (count == 0) continue;

        var cols = GetEditableColumns(conn, sqliteTable);
        var hasAlias = cols.Contains("alias");
        var preview = new List<object>();
        using (var cmd = conn.CreateCommand())
        {
            var selectCols = hasAlias ? "_row, alias" : "_row";
            cmd.CommandText = $"SELECT {selectCols} FROM \"{sqliteTable}\" WHERE \"{attr}\" = @a LIMIT 5";
            cmd.Parameters.AddWithValue("@a", alias);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                preview.Add(new { row = reader.GetInt64(0), alias = hasAlias && !reader.IsDBNull(1) ? reader.GetString(1) : null });
        }
        results.Add(new { sourceSchemaTable, sqliteTable, attr, count, preview });
    }
    return Results.Json(results);
});

// ---- Find the first candidate table (in the same FindCandidateTables order every other ref-typed endpoint
// uses) that actually has an alias column and at least one row, along with a real template row/alias to
// clone from -- used by the "create new referenced row" button so it picks the exact same table jumpToRef
// would land on for an alias in this refTable, instead of independently guessing via /api/ref-options's
// combined, fairly-distributed result list (which no longer reliably starts with a single table's rows).
app.MapGet("/api/ref-template/{refTable}", (string refTable) =>
{
    using var conn = OpenDb();
    foreach (var table in FindCandidateTables(conn, refTable))
    {
        var cols = GetEditableColumns(conn, table);
        if (!cols.Contains("alias")) continue;
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT _row, alias FROM \"{table}\" WHERE alias IS NOT NULL ORDER BY _row LIMIT 1";
        using var reader = cmd.ExecuteReader();
        if (reader.Read())
            return Results.Json(new { ok = true, table, row = reader.GetInt64(0), alias = reader.GetString(1) });
    }
    return Results.Json(new { ok = false });
});

// ---- Update a row's fields generically ----
app.MapPut("/api/tables/{table}/rows/{row:long}", (string table, long row, Dictionary<string, string?> fields) =>
{
    if (!IsKnownPrefix(table)) return Results.NotFound(new { error = "unknown table" });
    using var conn = OpenDb();
    var allowedCols = GetEditableColumns(conn, table);
    if (allowedCols.Count == 0) return Results.NotFound(new { error = "table not found" });

    foreach (var col in fields.Keys)
        if (!allowedCols.Contains(col))
            return Results.BadRequest(new { error = $"unknown column: {col}" });
    if (fields.Count == 0) return Results.Json(new { ok = true });

    using var cmd = conn.CreateCommand();
    var setClauses = new List<string>();
    int p = 0;
    foreach (var (col, val) in fields)
    {
        var pname = $"@p{p++}";
        setClauses.Add($"\"{col}\" = {pname}");
        cmd.Parameters.AddWithValue(pname, (object?)val ?? DBNull.Value);
    }
    cmd.CommandText = $"UPDATE \"{table}\" SET {string.Join(", ", setClauses)} WHERE _row = @row";
    cmd.Parameters.AddWithValue("@row", row);
    var affected = cmd.ExecuteNonQuery();
    return affected == 0 ? Results.NotFound(new { error = "row not found" }) : Results.Json(new { ok = true });
});

// ---- Export a table back into its working tree (server_* -> D:\server-files copy, real gameplay effect;
// client_* -> the client tables-root, staged for the next "Rebuild client files" run) ----
app.MapPost("/api/tables/{table}/export", async (string table) =>
{
    if (!IsKnownPrefix(table)) return Results.NotFound(new { error = "unknown table" });
    var wt = WorkingTreeFor(table);
    if (wt == null) return Results.BadRequest(new { error = "config_ tables don't have a working-tree export path wired up yet" });
    using var conn = OpenDb();
    var (ok, output, exportedTo) = await ExportTable(conn, table, wt.Value.workingTree, wt.Value.sourceRoot);
    var note = table.StartsWith("client_")
        ? "Staged in the client working tree -- run \"Rebuild client files\" to actually produce a fresh datafile.bin/localfile.bin/xml.dat/local.dat including this change."
        : "Written directly to the working copy of D:\\server-files -- this is what GameDaemon.exe etc. read.";
    return Results.Json(new { ok, output, exportedTo, note });
});

// ---- Icon preview: resolve an icon-typed field's stored value (a Texture2D object name, sometimes with a
// trailing ":N") to an actual PNG, extracted on demand from the client's own CookedPC package via UModel's
// headless CLI export -- see AppConfig.IconAtlasPackage's comment and findings/icon-asset-extraction.md for
// how this mapping was found. Best effort: not every icon-typed field's value has been confirmed to live in
// this one atlas package, so a miss returns 404 rather than an error -- the frontend just skips the preview.
// ---- Platform admin (D:\StServers NcPlatform, findings/stservers-capability-catalog.md) --------
// Verified live 2026-09-01: AppGate auth header "NCsoft base64(:appId:secret);client=<ip>",
// password_hash = base64(SHA-256(loginName + ":" + password)), create = POST :6602
// /account/create.json, login = POST :6601 /session/login.json. Reads and the SQL-side writes
// go through the local SQLEXPRESS via the sqlcmd CLI (no client library dependency; same
// shell-out pattern the rest of this app uses for the loader/builder/ruby).

PlatformConfig Pf() => Settings.Platform ?? new PlatformConfig();

(string status, string body) PlatformCall(string method, string baseUrl, string path, string jsonBody, bool admin = false)
{
    try
    {
        var authRaw = admin ? $":{Pf().AdminAppId}:{Pf().AdminAppSecret}" : $":{Pf().AppId}:{Pf().AppSecret}";
        var auth = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(authRaw));
        var req = new HttpRequestMessage(new HttpMethod(method), baseUrl + path);
        req.Headers.TryAddWithoutValidation("Authorization", $"NCsoft {auth};client={Pf().ClientIp}");
        if (jsonBody != null)
        {
            req.Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json");
            req.Content.Headers.ContentType.CharSet = "utf-8";
        }
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        using var resp = client.SendAsync(req).GetAwaiter().GetResult();
        return (((int)resp.StatusCode).ToString(), resp.Content.ReadAsStringAsync().GetAwaiter().GetResult());
    }
    catch (Exception ex) { return ("error", ex.Message); }
}

string PlatformPasswordHash(string loginName, string password) =>
    Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{loginName}:{password}")));

// sqlcmd returns pipe-separated rows; -h -1 drops the header. NULLs arrive as "NULL".
// utf8: for Thai/Chinese text (GoodsDb names). sqlcmd only honors -f 65001 for -o file output --
// piped stdout goes through the console codepage and turns such text into '?' -- so UTF-8
// queries round-trip a temp file instead of reading stdout.
List<string[]> SqlQuery(string database, string sql, bool utf8 = false)
{
    // -Q (command-line query) and -i (input file) are mutually exclusive, so the query rides
    // the command line only in the ASCII path.
    var args = new List<string> { "-S", Pf().SqlInstance, "-d", database };
    if (!utf8) args.AddRange(new[] { "-Q", sql });
    args.AddRange(new[] { "-h", "-1", "-W", "-s", "|" });
    string output;
    if (utf8)
    {
        // Both directions matter: -o output honors -f 65001, and a UTF-8 input file (-i) keeps
        // non-ASCII literals in the query itself (e.g. Thai CharacterName LIKE patterns) intact.
        var tmp = Path.Combine(Path.GetTempPath(), $"bns-gui-sql-{Guid.NewGuid():N}.sql");
        var outp = Path.Combine(Path.GetTempPath(), $"bns-gui-sql-{Guid.NewGuid():N}.txt");
        File.WriteAllText(tmp, sql, new System.Text.UTF8Encoding(true));
        args.AddRange(new[] { "-f", "65001", "-i", tmp, "-o", outp });
        var (ok, _) = RunProcessSync("sqlcmd", args);
        if (!ok) throw new InvalidOperationException("sqlcmd failed for " + database);
        output = File.Exists(outp) ? File.ReadAllText(outp, System.Text.Encoding.UTF8) : "";
        try { File.Delete(tmp); File.Delete(outp); } catch { }
    }
    else
    {
        var (ok, o) = RunProcessSync("sqlcmd", args);
        if (!ok) throw new InvalidOperationException("sqlcmd failed: " + o[..Math.Min(300, o.Length)]);
        output = o;
    }
    var rows = new List<string[]>();
    foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
    {
        var l = line.TrimEnd('\r');
        if (l.Length == 0 || string.IsNullOrWhiteSpace(l.Replace("|", "").Replace("-", ""))) continue;
        rows.Add(l.Split('|'));
    }
    return rows;
}

(int affected, string output) SqlExec(string database, string sql, bool utf8 = false)
{
    // sqlcmd only prints "(N rows affected)" when NOCOUNT is off -- strip ours so the count is
    // visible, and sum across statements (a multi-statement script prints one line per statement).
    sql = System.Text.RegularExpressions.Regex.Replace(sql, @"SET\s+NOCOUNT\s+ON\s*;", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    string output;
    if (utf8)
    {
        // Same console-codepage caveat as SqlQuery: non-ASCII literals must ride in a UTF-8
        // input file (-i) rather than the -Q command line.
        var tmp = Path.Combine(Path.GetTempPath(), $"bns-gui-sql-{Guid.NewGuid():N}.sql");
        File.WriteAllText(tmp, sql, new System.Text.UTF8Encoding(true));
        var (ok, o) = RunProcessSync("sqlcmd", new[] { "-S", Pf().SqlInstance, "-d", database, "-i", tmp, "-f", "65001" });
        try { File.Delete(tmp); } catch { }
        if (!ok) throw new InvalidOperationException("sqlcmd failed: " + o[..Math.Min(300, o.Length)]);
        output = o;
    }
    else
    {
        var (ok, o) = RunProcessSync("sqlcmd", new[] { "-S", Pf().SqlInstance, "-d", database, "-Q", sql });
        if (!ok) throw new InvalidOperationException("sqlcmd failed: " + o[..Math.Min(300, o.Length)]);
        output = o;
    }
    if (System.Text.RegularExpressions.Regex.IsMatch(output, @"Msg \d+, Level 1[6]"))
        throw new InvalidOperationException("sql error: " + output[..Math.Min(400, output.Length)]);
    var total = 0;
    foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(output, @"\((\d+) rows? affected\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        total += int.Parse(m.Groups[1].Value);
    return (total, output);
}

// RunProcess's synchronous twin (sqlcmd is fast; no need to leak async into every caller).
(bool ok, string output) RunProcessSync(string exe, IEnumerable<string> args)
{
    var psi = new ProcessStartInfo
    {
        FileName = exe,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    foreach (var a in args) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEnd();
    p.StandardError.ReadToEnd();
    p.WaitForExit(30000);
    return (p.ExitCode == 0, stdout);
}

bool ValidLoginName(string s) => System.Text.RegularExpressions.Regex.IsMatch(s ?? "", @"^[A-Za-z0-9][A-Za-z0-9@._\-]{2,63}$");

app.MapGet("/api/platform/status", () =>
{
    var sqlOk = false;
    var accountCount = -1;
    try
    {
        accountCount = int.Parse(SqlQuery("PlatformAcctDb", "SET NOCOUNT ON; SELECT COUNT(*) FROM Users")[0][0]);
        sqlOk = true;
    }
    catch { }
    var gate6602 = TcpProbe(new Uri(Pf().AppGateUrl).Host, new Uri(Pf().AppGateUrl).Port);
    var gate6601 = TcpProbe(new Uri(Pf().WebGateUrl).Host, new Uri(Pf().WebGateUrl).Port);
    return Results.Json(new { ok = true, sqlOk, accountCount, appGateUp = gate6602, webGateUp = gate6601 });
});

bool TcpProbe(string host, int port)
{
    try
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        var connect = tcp.BeginConnect(host, port, null, null);
        if (!connect.AsyncWaitHandle.WaitOne(1500)) return false;
        tcp.EndConnect(connect);
        return true;
    }
    catch { return false; }
}

app.MapGet("/api/platform/accounts", (string? search) =>
{
    var q = (search ?? "").Trim();
    if (!System.Text.RegularExpressions.Regex.IsMatch(q, @"^[A-Za-z0-9@._\- %]{0,40}$"))
        return Results.Json(new { ok = false, error = "invalid search" });
    var like = "%" + q.Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]") + "%";
    var rows = SqlQuery("PlatformAcctDb", $"""
SET NOCOUNT ON;
SELECT u.UserId, u.LoginName, u.UserName, u.UserStatus, CONVERT(varchar(19), u.Created, 120),
       (SELECT COUNT(*) FROM PlatformGameDb.dbo.GameAccounts g WHERE g.UserId = u.UserId),
       ISNULL((SELECT SUM(d.Balance) FROM VirtualCurrencyDb.dbo.Deposits d WHERE d.UserId = u.UserId AND d.CurrencyId IN (50, 51)), 0)
FROM Users u
WHERE u.LoginName LIKE '{like}' OR u.UserName LIKE '{like}'
ORDER BY u.Created DESC;
""");
    var accounts = rows.Select(r => new
    {
        userId = r[0].Trim(), loginName = r[1].Trim(), userName = r[2].Trim(),
        userStatus = r[3].Trim(), created = r[4].Trim(), gameAccounts = int.Parse(r[5]),
        ncoin = long.Parse(r[6]),
    }).ToList();
    return Results.Json(new { ok = true, accounts });
});

app.MapGet("/api/platform/account/{userId}", (string userId) =>
{
    if (!Guid.TryParse(userId, out var uid)) return Results.Json(new { ok = false, error = "bad id" });
    var u = SqlQuery("PlatformAcctDb", $"""
SET NOCOUNT ON;
SELECT LoginName, UserName, UserStatus, UserDatacenter, CONVERT(varchar(19), Created, 120),
       LoginNameNorm, IsLoginNameValidated, PasswordUntil
FROM Users WHERE UserId = '{uid}';
""");
    if (u.Count == 0) return Results.Json(new { ok = false, error = "not found" });
    var games = SqlQuery("PlatformGameDb", $"""
SET NOCOUNT ON;
SELECT GameAccountId, AppGroupCode, CONVERT(varchar(19), Created, 120) FROM GameAccounts
WHERE UserId = '{uid}' ORDER BY Created;
""");
    var deposits = SqlQuery("VirtualCurrencyDb", $"""
SET NOCOUNT ON;
SELECT TOP 10 DepositId, CurrencyId, Amount, Balance, CONVERT(varchar(19), Registered, 120), ISNULL(DepositReason, '')
FROM Deposits WHERE UserId = '{uid}' ORDER BY DepositId DESC;
""");
    var deliveries = SqlQuery("DeliveryDb", $"""
SET NOCOUNT ON;
SELECT TOP 10 DeliveryReceptionId, GoodsId, DeliveryRequestQuantity, DeliveryRequestStatus,
       ISNULL(ReceiverCharName, ''), CONVERT(varchar(19), Registered, 120)
FROM DeliveryReception WHERE ReceiverUserId = '{uid}' ORDER BY DeliveryReceptionId DESC;
""");
    var bans = SqlQuery("BanDb", $"""
SET NOCOUNT ON;
SELECT COUNT(*) FROM BannedUsers WHERE UserId = '{uid}';
""");
    return Results.Json(new
    {
        ok = true,
        user = new
        {
            loginName = u[0][0].Trim(), userName = u[0][1].Trim(), userStatus = u[0][2].Trim(),
            datacenter = u[0][3].Trim(), created = u[0][4].Trim(), loginNameNorm = u[0][5].Trim(),
            loginNameValidated = u[0][6].Trim(), passwordUntil = u[0][7].Trim(),
        },
        gameAccounts = games.Select(g => new { gameAccountId = g[0].Trim(), appGroup = g[1].Trim(), created = g[2].Trim() }),
        deposits = deposits.Select(d => new { id = d[0].Trim(), currency = d[1].Trim(), amount = d[2].Trim(), balance = d[3].Trim(), registered = d[4].Trim(), reason = d[5].Trim() }),
        deliveries = deliveries.Select(d => new { id = d[0].Trim(), goodsId = d[1].Trim(), qty = d[2].Trim(), status = d[3].Trim(), charName = d[4].Trim(), registered = d[5].Trim() }),
        banned = bans[0][0].Trim() != "0",
    });
});

app.MapPost("/api/platform/account", (PlatformCreateRequest body) =>
{
    var login = (body.LoginName ?? "").Trim();
    if (!ValidLoginName(login) || !login.Contains('@'))
        return Results.Json(new { ok = false, error = "login name must be an email-style string, e.g. player@example.com" });
    if (string.IsNullOrEmpty(body.Password) || body.Password.Length < 4)
        return Results.Json(new { ok = false, error = "password too short (min 4)" });
    var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["user_name"] = string.IsNullOrWhiteSpace(body.UserName) ? login.Split('@')[0] : body.UserName!.Trim(),
        ["login_name"] = login,
        ["password_hash"] = PlatformPasswordHash(login, body.Password),
    });
    var (status, respBody) = PlatformCall("POST", Pf().AppGateUrl, "/account/create.json", payload);
    return Results.Json(new { ok = status == "200", status, gate = TryJson(respBody) });
});

app.MapPost("/api/platform/verify-password", (PlatformVerifyRequest body) =>
{
    var login = (body.LoginName ?? "").Trim();
    if (!ValidLoginName(login)) return Results.Json(new { ok = false, error = "invalid login name" });
    var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["login_name"] = login,
        ["password_hash"] = PlatformPasswordHash(login, body.Password ?? ""),
    });
    var (status, respBody) = PlatformCall("POST", Pf().WebGateUrl, "/session/login.json", payload);
    return Results.Json(new { ok = status == "200", status, gate = TryJson(respBody) });
});

object? TryJson(string s)
{
    try { return System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(s); }
    catch { return s.Length > 400 ? s[..400] : s; }
}

app.MapPost("/api/platform/grant-currency", (GrantCurrencyRequest body) =>
{
    if (!Guid.TryParse(body.UserId, out var uid)) return Results.Json(new { ok = false, error = "bad user id" });
    if (body.Amount is < 1 or > 1_000_000_000) return Results.Json(new { ok = false, error = "amount out of range" });
    // Currencies registry: 50 = paid NCoin, 51 = free NCoin (findings/platform-tab-2026-09-01.md).
    var currency = body.Currency is 50 or 51 ? body.Currency.Value : 51;
    var reason = string.IsNullOrWhiteSpace(body.Reason) ? "gui grant" : body.Reason!.Trim()[..Math.Min(60, body.Reason.Trim().Length)];

    // The ONLY safe write path is the service itself: AppGate (Config\Web.ini line ~696) maps
    // POST /virtual_currency/<userId>/deposit.json to VirtualCurrency.Deposit. Proven live
    // 2026-09-02: the service owns the Deposits table, keeps ledgers in its grid, and PURGES
    // rows inserted behind its back (a raw 100k grant vanished when the service rewrote the
    // user's ledger). Balance column semantics are remaining-per-deposit (FIFO), so our old
    // running-total chain was also wrong.
    string? previousBalance = null;
    var (balStatus, balBody) = PlatformCall("GET", Pf().AppGateUrl, $"/virtual_currency/{uid}/balance.json?currencyGroupId=71", null);
    if (balStatus == "200")
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(balBody);
            foreach (var e in doc.RootElement.GetProperty("balance_info_list").EnumerateArray())
                if (e.GetProperty("currency_id").GetString() == currency.ToString())
                    previousBalance = e.GetProperty("balance").GetString();
        }
        catch { }
    }
    var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["currency_id"] = currency.ToString(),
        ["amount"] = body.Amount.ToString(),
        ["request_code"] = "2",
        ["request_id"] = Guid.NewGuid().ToString(),
        ["is_refundable"] = "0",
        ["deposit_reason_code"] = "2",
        ["deposit_reason"] = reason,
    });
    var (status, respBody) = PlatformCall("POST", Pf().AppGateUrl, $"/virtual_currency/{uid}/deposit.json", payload);
    return Results.Json(new
    {
        ok = status == "200", currency, status, gate = TryJson(respBody), previousBalance,
        note = "Executed by the running VirtualCurrencySrv via AppGate (POST /virtual_currency/<user>/deposit.json) -- the new balance is live immediately, no service restart needed.",
    });
});

app.MapPost("/api/platform/send-item", (SendItemRequest body) =>
{
    if (!Guid.TryParse(body.UserId, out var uid)) return Results.Json(new { ok = false, error = "bad user id" });
    if (body.GoodsId < 1 || body.Quantity is < 1 or > 999) return Results.Json(new { ok = false, error = "goods id / quantity out of range" });
    var serverId = body.GameServerId ?? 7801;
    // The proper path is the service itself: AppGate POST /delivery/deliver.json -> Delivery.Deliver.
    // Verified live 2026-09-02: the running DeliverySrv processes it synchronously (reception row
    // lands as status 3 with a resolved Deliveries row). Raw DeliveryReception inserts are IGNORED
    // forever (our row 12098 sat at status 1) -- they are not purged, but nothing ever delivers them.
    var fields = new Dictionary<string, string>
    {
        ["request_code"] = "2",
        ["request_key"] = $"gui-deliver-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
        ["goods_id"] = body.GoodsId.ToString(),
        ["quantity"] = body.Quantity.ToString(),
        ["user_id"] = uid.ToString(),
        ["server_id"] = serverId.ToString(),
    };
    if (!string.IsNullOrWhiteSpace(body.CharName)) fields["char_name"] = body.CharName.Trim();
    var payload = System.Text.Json.JsonSerializer.Serialize(fields);
    var (status, respBody) = PlatformCall("POST", Pf().AppGateUrl, "/delivery/deliver.json", payload, admin: true);
    var receptionId = 0L;
    try
    {
        using var doc = System.Text.Json.JsonDocument.Parse(respBody);
        if (doc.RootElement.TryGetProperty("delivery_reception_id", out var v)) long.TryParse(v.GetString(), out receptionId);
    }
    catch { }
    return Results.Json(new
    {
        ok = status == "200", status, gate = TryJson(respBody), deliveryReceptionId = receptionId,
        note = "Delivered by the running DeliverySrv via AppGate POST /delivery/deliver.json -- processed synchronously (reception + Deliveries rows, status 3).",
    });
});

// Passwords live as SRP Salt+Verifier (AuthSrv's custom Srp.cpp construction -- not stock OpenSSL,
// 180 construction variants tried 2026-09-01). Reset therefore REBUILDS the account: create a new
// platform user with the same login name via AppGate (fresh SRP material), relink every UserId-keyed
// row across the platform databases from the old id to the new one, then delete the old user row.
app.MapPost("/api/platform/reset-password", (ResetPasswordRequest body) =>
{
    if (!Guid.TryParse(body.UserId, out var oldUid)) return Results.Json(new { ok = false, error = "bad user id" });
    if (string.IsNullOrEmpty(body.NewPassword) || body.NewPassword.Length < 4)
        return Results.Json(new { ok = false, error = "password too short (min 4)" });
    var u = SqlQuery("PlatformAcctDb", $"SET NOCOUNT ON; SELECT LoginName, UserName FROM Users WHERE UserId='{oldUid}';");
    if (u.Count == 0) return Results.Json(new { ok = false, error = "user not found" });
    var login = u[0][0].Trim();
    var userName = u[0][1].Trim();

    // enumerate every table with a UserId column across the platform databases
    var dbs = SqlQuery("master", "SET NOCOUNT ON; SELECT name FROM sys.databases WHERE name NOT IN ('master','model','msdb','tempdb');")
        .Select(r => r[0].Trim()).ToList();
    var targets = new List<(string db, string table, int rows)>();
    foreach (var db in dbs)
    {
        List<string[]> tabs;
        try { tabs = SqlQuery(db, "SET NOCOUNT ON; SELECT TABLE_SCHEMA+'.'+TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE='BASE TABLE';"); }
        catch { continue; }
        foreach (var t in tabs)
        {
            var table = t[0].Trim();
            var hasCol = false;
            try { hasCol = SqlQuery(db, $"SET NOCOUNT ON; SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='{table.Split('.')[1]}' AND COLUMN_NAME='UserId';")[0][0].Trim() != "0"; }
            catch { }
            if (!hasCol) continue;
            var count = 0;
            try { count = int.Parse(SqlQuery(db, $"SET NOCOUNT ON; SELECT COUNT(*) FROM {table} WHERE UserId='{oldUid}';")[0][0]); }
            catch { continue; }
            if (count > 0) targets.Add((db, table, count));
        }
    }

    if (body.DryRun == true)
        return Results.Json(new { ok = true, dryRun = true, loginName = login, wouldRelink = targets.Select(t => new { db = t.db, table = t.table, rows = t.rows }) });

    var payload = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["user_name"] = userName,
        ["login_name"] = login,
        ["password_hash"] = PlatformPasswordHash(login, body.NewPassword),
    });
    var (status, respBody) = PlatformCall("POST", Pf().AppGateUrl, "/account/create.json", payload);
    if (status != "200") return Results.Json(new { ok = false, error = "recreate via AppGate failed", status, gate = TryJson(respBody) });
    string newUid;
    try { newUid = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(respBody).GetProperty("user_id").GetString()!; }
    catch { return Results.Json(new { ok = false, error = "could not parse new user_id", gate = TryJson(respBody) }); }

    var relinked = new List<object>();
    foreach (var (db, table, rows) in targets)
    {
        if (db == "PlatformAcctDb" && table.EndsWith(".Users")) continue;
        try
        {
            var (aff, _) = SqlExec(db, $"SET NOCOUNT ON; UPDATE {table} SET UserId='{newUid}' WHERE UserId='{oldUid}';");
            relinked.Add(new { db, table = table.Split('.')[1], rows });
        }
        catch (Exception ex) { relinked.Add(new { db, table = table.Split('.')[1], rows, error = ex.Message }); }
    }
    var (del, delOut) = SqlExec("PlatformAcctDb", $"SET NOCOUNT ON; DELETE FROM Users WHERE UserId='{oldUid}';");
    return Results.Json(new { ok = del == 1, newUserId = newUid, relinked, deletedOldUser = del == 1 });
});

// ---- Goods catalogue picker: GoodsDb SKU -> GoodsItems -> GameItems.GameItemKey -> overlay itemdata id.
// GameItemKey decodes to the itemdata id (base64 big-endian int32); the overlay (AppConfig.DbPath)
// then supplies the game-side view -- family-table alias + icon and the client_text display name --
// so the picker can show exactly what the player would see in-game. Catalog is ~1000 rows and
// effectively static; cached for 5 minutes so the live-search dropdown stays snappy.
GoodsCatalogCache? goodsCache = null;

app.MapGet("/api/platform/goods", (string? search) =>
{
    var q = (search ?? "").Trim();
    if (q.Length > 40) return Results.Json(new { ok = false, error = "search too long" });
    try { goodsCache ??= BuildGoodsCatalog(); }
    catch (Exception ex) { return Results.Json(new { ok = false, error = "goods catalog unavailable: " + ex.Message }); }
    if ((DateTime.UtcNow - goodsCache.At).TotalMinutes > 5)
        goodsCache = BuildGoodsCatalog();
    var isNum = long.TryParse(q, out var qn);
    var matches = goodsCache.Goods.Where(g =>
    {
        if (q.Length == 0) return true;
        if (isNum && (g.GoodsId == qn || g.Items.Any(i => i.ItemId == qn || i.GameItemId == qn))) return true;
        if (isNum && g.GoodsId.ToString().StartsWith(q)) return true;
        return g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
            || g.Items.Any(i => i.ZhName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.OverlayName ?? "").Contains(q, StringComparison.OrdinalIgnoreCase)
                || (i.Alias ?? "").Contains(q, StringComparison.OrdinalIgnoreCase));
    }).Take(60).ToList();
    return Results.Json(new
    {
        ok = true, count = matches.Count, cacheAt = goodsCache.At,
        goods = matches.Select(g => new
        {
            goodsId = g.GoodsId, name = g.Name, saleStatus = g.SaleStatus,
            items = g.Items.Select(i => new
            {
                itemId = i.ItemId, gameItemId = i.GameItemId,
                name = i.OverlayName ?? i.ZhName, zhName = i.ZhName, alias = i.Alias,
                icon = i.Icon, quantity = i.Quantity, itemType = i.ItemType, family = i.Family,
            }),
        }),
    });
});

GoodsCatalogCache BuildGoodsCatalog()
{
    var goods = SqlQuery("GoodsDb", """
SET NOCOUNT ON;
SELECT GoodsId, ISNULL(GoodsName,''), ISNULL(GoodsType,-1), ISNULL(SaleStatus,-1) FROM Goods ORDER BY GoodsId;
""", utf8: true);
    var comps = SqlQuery("GoodsDb", """
SET NOCOUNT ON;
SELECT GoodsId, ItemId, ISNULL(ItemQuantity,1), ISNULL(CAST(IsSelectableItem AS int),0) FROM GoodsItems ORDER BY GoodsId, ItemId;
""", utf8: true);
    var keys = SqlQuery("GoodsDb", """
SET NOCOUNT ON;
SELECT ItemId, ISNULL(GameItemKey,'') FROM GameItems;
""", utf8: true);
    var items = SqlQuery("GoodsDb", """
SET NOCOUNT ON;
SELECT ItemId, ISNULL(ItemName,''), ISNULL(ItemType,-1) FROM Items;
""", utf8: true);

    // platform ItemId -> itemdata id. GameItemKey is base64 of a 4-byte big-endian int
    // (verified: 80241 "AAyQcg==" -> 823410 General_Grocery_Coin_0135). Pseudo-items
    // (153 VIP 90 Days, 99999 VIP points) have no GameItems row and stay null.
    var gameIds = new Dictionary<long, long>();
    foreach (var k in keys)
    {
        try
        {
            var b = Convert.FromBase64String(k[1]);
            if (b.Length >= 4)
            {
                var v = (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
                if (v > 0) gameIds[Convert.ToInt64(k[0])] = v;
            }
        }
        catch { }
    }
    var zhNames = items.ToDictionary(r => Convert.ToInt64(r[0]), r => r[1]);
    var itemTypes = items.ToDictionary(r => Convert.ToInt64(r[0]), r => int.Parse(r[2]));

    // Overlay pass: family tables give alias + icon (already in /api/icon's name format),
    // client_text resolves the name2 key ("Item.Name2.<alias>") to the display string.
    var overlay = new Dictionary<long, (string? Name2, string? Alias, string? Icon, string Family)>();
    using (var conn = new SqliteConnection($"Data Source={AppConfig.DbPath}"))
    {
        conn.Open();
        foreach (var (family, table) in new[] { ("grocery", "client_item_grocery"), ("costume", "client_item_costume"), ("accessory", "client_item_accessory"), ("weapon", "client_item_weapon"), ("gem", "client_item_gem") })
            foreach (var chunk in gameIds.Values.Distinct().Select(v => v.ToString()).ToList().Chunk(400))
            {
                using var cmd = conn.CreateCommand();
                var ps = chunk.Select((_, i) => $"@p{i}").ToList();
                cmd.CommandText = $"SELECT id, alias, name2, icon FROM \"{table}\" WHERE id IN ({string.Join(",", ps)})";
                for (var i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue(ps[i], chunk[i]);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = Convert.ToInt64(r.GetValue(0));
                    if (!overlay.ContainsKey(id))
                        overlay[id] = (r.IsDBNull(2) ? null : Convert.ToString(r.GetValue(2)),
                                      r.IsDBNull(1) ? null : Convert.ToString(r.GetValue(1)),
                                      r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3)), family);
                }
            }
        var texts = new Dictionary<string, string>();
        var nameKeys = overlay.Values.Where(o => o.Name2 != null).Select(o => o.Name2!)
            .Concat(overlay.Values.Where(o => o.Alias != null).Select(o => "Item.Name." + o.Alias!)).Distinct().ToList();
        foreach (var chunk in nameKeys.Chunk(400))
        {
            using var cmd = conn.CreateCommand();
            var ps = chunk.Select((_, i) => $"@p{i}").ToList();
            cmd.CommandText = $"SELECT alias, text FROM client_text WHERE alias IN ({string.Join(",", ps)})";
            for (var i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue(ps[i], chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read()) texts[Convert.ToString(r.GetValue(0))!] = Convert.ToString(r.GetValue(1))!;
        }
        // resolve names into a parallel map (tuples are immutable; keep it simple)
        var resolvedNames = new Dictionary<long, string?>();
        foreach (var (id, o) in overlay)
            resolvedNames[id] = (o.Name2 != null && texts.TryGetValue(o.Name2, out var t)) ? t
                : (o.Alias != null && texts.TryGetValue("Item.Name." + o.Alias, out var t2)) ? t2 : null;

        var byGoods = new Dictionary<long, List<GoodsComponent>>();
        foreach (var c in comps)
        {
            var gid = Convert.ToInt64(c[0]);
            var iid = Convert.ToInt64(c[1]);
            long? gameId = gameIds.TryGetValue(iid, out var g) ? g : null;
            (string? Name2, string? Alias, string? Icon, string Family) o = (null, null, null, "");
            if (gameId != null && overlay.TryGetValue(gameId.Value, out var ov)) o = ov;
            string? overlayName = gameId != null && resolvedNames.TryGetValue(gameId.Value, out var on) ? on : null;
            if (!byGoods.TryGetValue(gid, out var list)) byGoods[gid] = list = new List<GoodsComponent>();
            list.Add(new GoodsComponent(iid, gameId,
                zhNames.TryGetValue(iid, out var zh) ? zh : "",
                itemTypes.TryGetValue(iid, out var it) ? it : -1,
                int.Parse(c[2]), c[3] == "1",
                overlayName, o.Alias, o.Icon, o.Family));
        }
        var skus = goods.Select(g => new GoodsSku(Convert.ToInt64(g[0]), g[1], int.Parse(g[2]), int.Parse(g[3]),
            byGoods.TryGetValue(Convert.ToInt64(g[0]), out var items2) ? items2 : new List<GoodsComponent>())).ToList();
        return new GoodsCatalogCache(DateTime.UtcNow, skus);
    }
}

// ---- Arbitrary-item pickers + GoodsDb SKU editor + PostOfficeDB mail sender ----
// Shared family map for overlay (itemdata) lookups; mail attachments only have a known XML
// shape for groceries (GroceryProperty), so the mail endpoint refuses other families.
(string Family, string Table)[] ItemFamilyTables =
{
    ("grocery", "client_item_grocery"), ("costume", "client_item_costume"), ("accessory", "client_item_accessory"),
    ("weapon", "client_item_weapon"), ("gem", "client_item_gem"),
};

string Sq(string s) => (s ?? "").Replace("'", "''");

// GameItemKey encoding, inverse of the BuildGoodsCatalog decode: itemdata id -> 4-byte BE int -> base64.
string EncodeGameItemKey(long id) =>
    Convert.ToBase64String(new byte[] { (byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id });

OverlayItemInfo? OverlayItemById(SqliteConnection conn, long id)
{
    foreach (var (family, table) in ItemFamilyTables)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, alias, name2, icon FROM \"{table}\" WHERE CAST(id AS TEXT) = @id LIMIT 1";
        cmd.Parameters.AddWithValue("@id", id.ToString());
        using var r = cmd.ExecuteReader();
        if (!r.Read()) continue;
        var alias = r.IsDBNull(1) ? null : Convert.ToString(r.GetValue(1));
        var name2 = r.IsDBNull(2) ? null : Convert.ToString(r.GetValue(2));
        var icon = r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3));
        string? name = null;
        if (name2 != null || alias != null)
        {
            using var tc = conn.CreateCommand();
            tc.CommandText = "SELECT text FROM client_text WHERE alias = @a LIMIT 1";
            tc.Parameters.AddWithValue("@a", name2 ?? "Item.Name." + alias);
            name = tc.ExecuteScalar() as string;
        }
        return new OverlayItemInfo(id, name ?? alias ?? id.ToString(), alias, icon, family);
    }
    return null;
}

// Search the overlay's itemdata by id, alias prefix or display-name substring (client_text).
app.MapGet("/api/platform/items", (string? search) =>
{
    var q = (search ?? "").Trim();
    if (q.Length == 0 || q.Length > 40) return Results.Json(new { ok = false, error = "search empty or too long" });
    var like = "%" + Sq(q) + "%";
    var prefix = Sq(q) + "%";
    using var conn = new SqliteConnection($"Data Source={AppConfig.DbPath}");
    conn.Open();
    var found = new Dictionary<long, OverlayItemInfo>();
    foreach (var (family, table) in ItemFamilyTables)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT id, alias, name2, icon FROM \"{table}\" WHERE CAST(id AS TEXT) = @q OR alias LIKE @p LIMIT 30";
        cmd.Parameters.AddWithValue("@q", q);
        cmd.Parameters.AddWithValue("@p", prefix);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var id = Convert.ToInt64(r.GetValue(0));
            if (!found.ContainsKey(id))
                found[id] = new OverlayItemInfo(id, null, r.IsDBNull(1) ? null : Convert.ToString(r.GetValue(1)),
                    r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3)), family);
        }
    }
    // display-name matches: client_text -> "Item.Name2.<alias>" key -> family-table row
    var textHits = new Dictionary<string, string>();
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT alias, text FROM client_text WHERE text LIKE @l AND (alias LIKE 'Item.Name2.%' OR alias LIKE 'Item.Name.%') LIMIT 60";
        cmd.Parameters.AddWithValue("@l", like);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var key = Convert.ToString(r.GetValue(0))!;
            var itemAlias = key.StartsWith("Item.Name2.") ? key["Item.Name2.".Length..] : key["Item.Name.".Length..];
            textHits[itemAlias] = Convert.ToString(r.GetValue(1))!;
        }
    }
    foreach (var chunk in textHits.Keys.ToList().Chunk(200))
        foreach (var (family, table) in ItemFamilyTables)
        {
            using var cmd = conn.CreateCommand();
            var ps = chunk.Select((_, i) => $"@a{i}").ToList();
            cmd.CommandText = $"SELECT id, alias, name2, icon FROM \"{table}\" WHERE alias IN ({string.Join(",", ps)}) LIMIT 40";
            for (var i = 0; i < chunk.Length; i++) cmd.Parameters.AddWithValue(ps[i], chunk[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = Convert.ToInt64(r.GetValue(0));
                if (!found.ContainsKey(id))
                    found[id] = new OverlayItemInfo(id, null, r.IsDBNull(1) ? null : Convert.ToString(r.GetValue(1)),
                        r.IsDBNull(3) ? null : Convert.ToString(r.GetValue(3)), family);
            }
        }
    // fill display names for rows that came from id/alias search
    foreach (var id in found.Keys.Where(k => found[k].Name == null && found[k].Alias != null).ToList())
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT text FROM client_text WHERE alias IN (@a1, @a2) LIMIT 1";
        cmd.Parameters.AddWithValue("@a1", "Item.Name2." + found[id].Alias);
        cmd.Parameters.AddWithValue("@a2", "Item.Name." + found[id].Alias);
        var t = cmd.ExecuteScalar() as string;
        if (t != null) found[id] = found[id] with { Name = t };
    }
    var items = found.Values.OrderBy(i =>
            i.Id.ToString() == q ? 0 : (i.Alias ?? "").StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 1
            : (i.Name ?? "").StartsWith(q, StringComparison.OrdinalIgnoreCase) ? 2 : 3)
        .ThenBy(i => i.Id).Take(40).Select(i => new { i.Id, name = i.Name ?? i.Alias, i.Alias, i.Icon, i.Family })
        .ToList();
    return Results.Json(new { ok = true, count = items.Count, items });
});

// Character picker for mail addressing: LobbyDB.Character by name prefix, PCID, or the
// GameAccountID shown in the account detail card.
app.MapGet("/api/platform/characters", (string? search, string? accountId) =>
{
    var q = (search ?? "").Trim();
    string where;
    if (Guid.TryParse(accountId, out var gid)) where = $"GameAccountID = '{gid}'";
    else if (q.Length == 0) return Results.Json(new { ok = false, error = "nothing to search" });
    else if (long.TryParse(q, out _)) where = $"CAST(PCID AS varchar) = '{Sq(q)}'";
    else where = $"CharacterName LIKE N'{Sq(q)}%'";
    var rows = SqlQuery("LobbyDB", $"""
SET NOCOUNT ON;
SELECT PCID, WorldID, CharacterName, Job, Level, CONVERT(varchar(19), LastPlayEndTime, 120), CAST(GameAccountID AS varchar(36))
FROM [Character] WHERE {where} ORDER BY LastPlayEndTime DESC;
""", utf8: true);
    var chars = rows.Select(r => new
    {
        pcid = r[0].Trim(), worldId = r[1].Trim(), name = r[2].Trim(), job = r[3].Trim(),
        level = r[4].Trim(), lastPlay = r[5].Trim(), gameAccountId = r[6].Trim(),
    }).Take(20).ToList();
    return Results.Json(new { ok = true, count = chars.Count, characters = chars });
});

// Create a GoodsDb SKU that delivers an arbitrary itemdata item: mints a GameItemKey
// (base64 BE int32 of the itemdata id) plus the Items/GameItems/Goods/GoodsItems rows, copying
// the field pattern of live SKU 80162 (app group bnsgrnTH, GoodsType 3, DeliveryType 1, ...).
app.MapPost("/api/platform/goods-sku", (GoodsSkuRequest body) =>
{
    if (body.ItemId is null or < 1 or > 2_100_000_000) return Results.Json(new { ok = false, error = "bad itemdata id" });
    var qty = body.Quantity is >= 1 and <= 1000 ? body.Quantity.Value : 1;
    OverlayItemInfo? info;
    using (var conn = new SqliteConnection($"Data Source={AppConfig.DbPath}"))
    {
        conn.Open();
        info = OverlayItemById(conn, body.ItemId.Value);
    }
    if (info == null) return Results.Json(new { ok = false, error = $"itemdata id {body.ItemId} not found in the overlay" });

    // reuse the platform ItemId if some SKU already bridges to this game id
    var key = EncodeGameItemKey(body.ItemId.Value);
    var existing = SqlQuery("GoodsDb", $"SET NOCOUNT ON; SELECT ItemId FROM GameItems WHERE GameItemKey = '{key}';");
    var reuse = existing.Count > 0 && existing[0].Length > 0 && long.TryParse(existing[0][0], out _);
    long itemId;
    if (reuse) itemId = long.Parse(existing[0][0]);
    else itemId = Math.Max(
        long.Parse(SqlQuery("GoodsDb", "SET NOCOUNT ON; SELECT ISNULL(MAX(ItemId),0) FROM Items WHERE ItemId < 90000;")[0][0]),
        long.Parse(SqlQuery("GoodsDb", "SET NOCOUNT ON; SELECT ISNULL(MAX(ItemId),0) FROM GameItems;")[0][0])) + 1;
    var goodsId = body.GoodsId is >= 1 and < 90000 ? body.GoodsId.Value
        : int.Parse(SqlQuery("GoodsDb", "SET NOCOUNT ON; SELECT ISNULL(MAX(GoodsId),0) + 1 FROM Goods;")[0][0]);
    var name = string.IsNullOrWhiteSpace(body.Name) ? (info.Name ?? info.Alias ?? ("item " + body.ItemId)) : body.Name.Trim();
    var plan = new
    {
        goodsId, itemId, gameItemKey = key, name, quantity = qty,
        itemdataId = body.ItemId, family = info.Family, alias = info.Alias, icon = info.Icon, reusedExistingItem = reuse,
    };
    if (body.DryRun == true) return Results.Json(new { ok = true, dryRun = true, plan });

    // Write through the service: GoodsSrv caches the catalog, so raw GoodsDb inserts are INVISIBLE
    // to the running services (proven live 2026-09-02: delivering raw-created SKU 80405 failed with
    // "Goods not found", while an API-created SKU delivered moments later). Bodies mirror the
    // GoodsSrv console's AddItem(GameItem)/AddGoods XML, snake_cased.
    var now = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz");
    var effTo = "9999-12-31 23:59:59 +09:00";
    var admin = "bns-gui";
    var (itemStatus, itemBody) = ( "200", "{}" );
    if (!reuse)
    {
        var item = new Dictionary<string, object>
        {
            ["item_id"] = itemId.ToString(),
            ["item_name"] = name,
            ["item_app_group_code"] = "bnsgrnTH",
            ["item_type"] = "3",
            ["is_consumable"] = "1",
            ["basic_price"] = "0",
            ["basic_currency_group_id"] = "69",
            ["changer_admin_account"] = admin,
            ["item_description"] = name,
            ["item_displays"] = new List<object> { new Dictionary<string, object>
                { ["language_code"] = "11", ["item_display_name"] = name, ["item_display_description"] = name } },
            ["game_item"] = new Dictionary<string, object> { ["game_item_key"] = key, ["game_item_data"] = "AAAAAAAAAAA=" },
        };
        (itemStatus, itemBody) = PlatformCall("POST", Pf().AppGateUrl, "/goods/add_item.json", System.Text.Json.JsonSerializer.Serialize(item), admin: true);
        if (itemStatus != "200") return Results.Json(new { ok = false, error = "add_item failed", status = itemStatus, gate = TryJson(itemBody), plan });
    }
    var goods = new Dictionary<string, object>
    {
        ["goods_id"] = goodsId.ToString(),
        ["goods_name"] = name,
        ["goods_app_group_code"] = "bnsgrnTH",
        ["goods_type"] = "3",
        ["delivery_type"] = "1",
        ["sale_status"] = "2",
        ["effective_from"] = now,
        ["effective_to"] = effTo,
        ["saleable_quantity"] = "0",
        ["refund_unit_code"] = "1",
        ["is_refundable"] = "0",
        ["is_available_recurring_payment"] = "1",
        ["changer_admin_account"] = admin,
        ["goods_description"] = name,
        ["goods_data"] = "AAAAAAE=",
        ["goods_purchase_type"] = "1",
        ["goods_displays"] = new List<object> { new Dictionary<string, object>
            { ["language_code"] = "11", ["goods_display_name"] = name, ["goods_display_description"] = name } },
        ["goods_basic_prices"] = new List<object> { new Dictionary<string, object>
            { ["currency_group_id"] = "69", ["basic_sale_price"] = "0", ["refund_fee"] = "0" } },
        ["goods_sale_price_policies"] = new List<object> { new Dictionary<string, object>
            { ["currency_group_id"] = "69", ["price_policy_type"] = "1", ["effective_from"] = now, ["effective_to"] = effTo, ["sale_price"] = "0" } },
        ["goods_items"] = new List<object> { new Dictionary<string, object>
            {
                ["item_id"] = itemId.ToString(), ["item_quantity"] = qty.ToString(),
                ["item_expiration_type"] = "0", ["delivery_priority"] = "1",
                ["goods_item_basic_prices"] = new List<object> { new Dictionary<string, object>
                    { ["currency_group_id"] = "69", ["basic_sale_price"] = "0", ["basic_refund_price"] = "0" } },
            } },
    };
    var (goodsStatus, goodsBody) = PlatformCall("POST", Pf().AppGateUrl, "/goods/add_goods.json", System.Text.Json.JsonSerializer.Serialize(goods), admin: true);
    return Results.Json(new
    {
        ok = goodsStatus == "200", plan, item = new { status = itemStatus, gate = TryJson(itemBody) },
        goods = new { status = goodsStatus, gate = TryJson(goodsBody) },
        note = "Created through GoodsSrv (AppGate /goods/add_item.json + add_goods.json) -- live in the running services immediately, and the new GoodsId works in Send item right away.",
    });
});

// In-game mail via PostOfficeDB: Post + AttachedItem rows addressed like the platform's own
// deliveries (system sender svc 2 / WID 10030; recipient = WorldID+PCID+name from LobbyDB).
// The running platform mirrors these into BlGame01.SystemPost (verified: post 34 -> 20, 2026-08).
app.MapPost("/api/platform/mail", (MailSendRequest body) =>
{
    if (body.Pcid < 1) return Results.Json(new { ok = false, error = "bad pcid" });
    var ch = SqlQuery("LobbyDB", $"SET NOCOUNT ON; SELECT PCID, WorldID, CharacterName FROM [Character] WHERE PCID = {body.Pcid};", utf8: true);
    if (ch.Count == 0) return Results.Json(new { ok = false, error = $"character {body.Pcid} not found in LobbyDB.Character" });
    var pcid = long.Parse(ch[0][0]);
    var world = int.Parse(ch[0][1]);
    var charName = ch[0][2].Trim();

    OverlayItemInfo? info = null;
    if (body.ItemId is > 0)
    {
        using (var conn = new SqliteConnection($"Data Source={AppConfig.DbPath}"))
        {
            conn.Open();
            info = OverlayItemById(conn, body.ItemId.Value);
        }
        if (info == null) return Results.Json(new { ok = false, error = $"itemdata id {body.ItemId} not found in the overlay" });
        if (info.Family != "grocery")
            return Results.Json(new { ok = false, error = $"family '{info.Family}' attachments have no known XML shape (only grocery/GroceryProperty is verified) -- refused" });
    }
    var amount = body.Amount is >= 1 and <= 1_000_000 ? body.Amount.Value : 1;
    var money = body.Money is >= 1 and <= 10_000_000_000 ? body.Money.Value : 0;
    if (info == null && money == 0) return Results.Json(new { ok = false, error = "need an item and/or money" });

    var title = string.IsNullOrWhiteSpace(body.Title)
        ? (info != null ? $"ID={body.ItemId};AMOUNT={amount};LV=1" : $"MONEY={money}")
        : body.Title.Trim();
    var seq = SqlQuery("PostOfficeDB", "SET NOCOUNT ON; SELECT ISNULL(MAX(InvoiceID),0) + 1 FROM Post;");
    var invoiceId = long.Parse(seq[0][0]);
    var attachSql = "";
    var itemNo = 1;
    if (info != null)
        attachSql += $"""
INSERT INTO AttachedItem (PostID, ItemNO, ItemType, Category, InstanceID, DataID, Level, Amount, ItemXmlData)
VALUES (@pid, {itemNo++}, 3, 6, NULL, {body.ItemId}, 1, {amount}, N'<GroceryProperty depot="101" pos="1" data-id="{body.ItemId}" level="1" exp="0" sequestration="0" count="{amount}"/>');
""";
    if (money > 0)
        attachSql += $"""
INSERT INTO AttachedItem (PostID, ItemNO, ItemType, Category, InstanceID, DataID, Level, Amount, ItemXmlData)
VALUES (@pid, {itemNo++}, 1, 1, NULL, NULL, NULL, {money}, NULL);
""";
    object BuildMailPlan(long? postId) => new
    {
        postId, invoiceId, recipient = new { pcid, worldId = world, name = charName },
        item = info != null ? new { body.ItemId, name = info.Name, alias = info.Alias, amount } : null,
        money, title, message = (body.Message ?? "").Trim(),
    };
    if (body.DryRun == true) return Results.Json(new { ok = true, dryRun = true, plan = BuildMailPlan(null) });

    // Post.PostID is IDENTITY (the gaps in live ids are deletes); SCOPE_IDENTITY feeds the
    // AttachedItem rows in the same batch.
    var (affected, output) = SqlExec("PostOfficeDB", $"""
SET QUOTED_IDENTIFIER ON; -- AttachedItem.ItemXmlData is an xml column; inserts require this ON
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @pid bigint;
INSERT INTO Post (InvoiceID, PostType, DeliveryReason, PostHint, SenderServiceType, SenderWID,
    SenderPCID, SenderAccountID, SenderWorldName, SenderName, RecipientWID, RecipientPCID, RecipientName,
    PostTitle, PostMessage, PostStatus, RegistrationTime, LastStatusUpdateTime)
VALUES ({invoiceId}, 1, 1, NULL, 2, 10030, NULL, NULL, NULL, NULL, {world}, {pcid}, N'{Sq(charName)}',
    N'{Sq(title)}', N'{Sq((body.Message ?? "").Trim())}', 3, GETDATE(), GETDATE());
SET @pid = SCOPE_IDENTITY();
{attachSql}
SELECT @pid AS PostID;
COMMIT;
""", utf8: true);
    var postId = System.Text.RegularExpressions.Regex.Match(output, @"(\d+)\s*\r?\n\s*\(1 rows? affected\)").Groups[1].Value;
    return Results.Json(new
    {
        ok = affected >= 1 && long.TryParse(postId, out _), plan = BuildMailPlan(long.TryParse(postId, out var p) ? p : null), affected,
        note = "PostOfficeDB row written exactly like the platform's own system mail (status 3, system sender). The platform mirrors these into BlGame01.SystemPost, where the game client's mailbox reads them.",
    });
});

app.MapGet("/api/icon", async (string? name) =>
{
    if (string.IsNullOrWhiteSpace(name)) return Results.NotFound();
    var objectName = name.Split(':')[0];
    if (!System.Text.RegularExpressions.Regex.IsMatch(objectName, @"^[A-Za-z0-9_\-]+$"))
        return Results.BadRequest(new { error = "invalid icon name" });

    Directory.CreateDirectory(AppConfig.IconCacheDir);
    var cachePath = Path.Combine(AppConfig.IconCacheDir, objectName + ".png");
    if (!File.Exists(cachePath))
    {
        var (ok, output) = await RunProcess(AppConfig.UmodelExe, new[]
        {
            "-export", "-png", "-game=bns", $"-path={AppConfig.CookedPcDir}",
            AppConfig.IconAtlasPackage, objectName, "Texture2D", $"-out={AppConfig.IconCacheDir}",
        });
        var producedPath = Path.Combine(AppConfig.IconCacheDir, AppConfig.IconAtlasPackage, "Texture2D", objectName + ".png");
        if (!ok || !File.Exists(producedPath))
            return Results.NotFound(new { error = "icon not found in the known atlas package", output });
        File.Copy(producedPath, cachePath, overwrite: true);
    }
    return Results.File(cachePath, "image/png");
});

app.Run();

record PlatformCreateRequest(string LoginName, string Password, string? UserName);
record PlatformVerifyRequest(string LoginName, string Password);
record GrantCurrencyRequest(string UserId, long Amount, string? Reason, int? Currency);
record SendItemRequest(string UserId, long GoodsId, int Quantity, int? GameServerId, string? CharName);
record ResetPasswordRequest(string UserId, string NewPassword, bool? DryRun);
// GoodsDb snapshot for the send-item picker: SKU -> bundled components, each resolved through
// GameItems.GameItemKey to its overlay (itemdata) entry.
record GoodsCatalogCache(DateTime At, List<GoodsSku> Goods);
record GoodsSku(long GoodsId, string Name, int GoodsType, int SaleStatus, List<GoodsComponent> Items);
record GoodsComponent(long ItemId, long? GameItemId, string ZhName, int ItemType, int Quantity, bool Selectable,
    string? OverlayName, string? Alias, string? Icon, string Family);
record GoodsSkuRequest(long? ItemId, string? Name, int? Quantity, int? GoodsId, bool? DryRun);
record MailSendRequest(long Pcid, long? ItemId, long? Amount, long? Money, string? Title, string? Message, bool? DryRun);
record OverlayItemInfo(long Id, string? Name, string? Alias, string? Icon, string Family);
record FamilyConfig(string ServerTable, string ClientTable, string? ConfigTable);
record DuplicateItemRequest(long TemplateId, long TemplateLevel, long? NewId, long? NewLevel, string? Name, string? Description);
record CloneRowRequest(long TemplateRow, string Alias);
record EditRequest(string KeyJson, Dictionary<string, string?> Edits);
record RawTableEditRequest(string? Content);
record TextEditRequest(string Alias, string? Text);
record ConflictResolveRequest(string EntityType, string KeyJson, string Attr, string Keep);
record ConflictResolveAttrRequest(string EntityType, string Attr, string Keep);
record EditRevertRequest(string EntityType, string KeyJson, string Attr);
record FieldTypeInfo(string Kind, string[]? Options, string? RefTable);
record ReverseRefEntry(string SourceTable, string Attr, int Repeat, bool Required);
record SchemaGraph(Dictionary<string, Dictionary<string, FieldTypeInfo>> Tables, Dictionary<string, List<ReverseRefEntry>> ReverseRefs);
class GuiSettingsData
{
    public List<DeployTarget> ServerDeployTargets { get; set; } = new();
    public string? GameXmlDatPath { get; set; }
    public string? GameLocalDatPath { get; set; }
    public PlatformConfig? Platform { get; set; }
}
// NcPlatform integration (D:\StServers, findings/stservers-capability-catalog.md). All values
// overridable from gui-settings.json; the defaults below are this machine's working layout.
class PlatformConfig
{
    public string AppGateUrl { get; set; } = "http://127.0.0.1:6602";
    public string WebGateUrl { get; set; } = "http://127.0.0.1:6601";
    public string AppId { get; set; } = "206A130F-BF96-667A-4E4B-FE1A62583117";
    public string AppSecret { get; set; } = "kguKYYPqXfL5MVdjzgb/iw==";
    public string ClientIp { get; set; } = "192.168.88.240";
    // The plaync app credential lacks RIGHT_BASIC_SHOP/RIGHT_ADMIN_BILLING, so shop-write routes
    // (/delivery/deliver.json, /goods/add_*.json) use the stock full-rights "admintool" app
    // (AppDb.dbo.Apps/AppPermissions mask 134217727) instead.
    public string AdminAppId { get; set; } = "576C81AA-3D03-3BB4-69E9-9FD0A4B9774B";
    public string AdminAppSecret { get; set; } = "69LRefB9KPWS73q1giMqZA==";
    public string SqlInstance { get; set; } = @"WIN-TCL813L8OKK\SQLEXPRESS";
}
class DeployTarget
{
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
}
class ServerDeployLogEntry
{
    public string At { get; set; } = "";
    public string Target { get; set; } = "";
    public int Updated { get; set; }
    public int Unchanged { get; set; }
    public int Missing { get; set; }
    public int Restored { get; set; }
}
