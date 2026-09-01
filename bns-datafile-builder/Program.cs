// bns-datafile-builder: builds datafile.bin/localfile.bin from nothing but a TableDefs schema folder and a
// directory of XML files (in the same "tables/<name>.xml" shape bnsxml.exe dump/compile use) -- no
// pre-existing .bin required at all. Reuses BnsBinTool.Core's own (vendored) Table/Record/NameTable/writer
// classes directly rather than re-implementing the binary format by hand, specifically BECAUSE hand
// re-implementing invites exactly the kind of silent, hard-to-notice mistake a from-scratch tool most needs
// to avoid -- see findings/bin-dat-container-formats.md for the full format writeup this is built from.
//
// Usage:
//   bns-datafile-builder list <bin-path>
//     Lists every table's Type/Name/RecordCount/IsCompressed in an existing .bin -- diagnostic only, and
//     the one-time way this project determined which tables live in localfile.bin vs datafile.bin (that
//     split is NOT recorded anywhere in the TableDefs schema itself -- confirmed by reading
//     DatafileDefinition.cs, which loads every *.json in one flat, undifferentiated list).
//
//   bns-datafile-builder build <tables-root> <defs-path> <client-version> <localfile-manifest> <out-datafile.bin> <out-localfile.bin>
//     Builds both containers from scratch.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using BnsBinTool.Core;
using BnsBinTool.Core.DataStructs;
using BnsBinTool.Core.Definitions;
using BnsBinTool.Core.Helpers;
using BnsBinTool.Core.Models;
using BnsBinTool.Core.Serialization;
using Newtonsoft.Json.Linq;

// Mirrors RecordBuilder's own private string-interning pattern (StringBuilder + offset dictionary, only
// materialized into a byte[] once at the end) -- used for pass 1 only, since RecordBuilder itself can't be
// used there (it would throw on ref/tref/icon-typed fields before all tables' aliases are known).
class StringInterner
{
    private readonly StringBuilder _sb = new StringBuilder(0x2000);
    private readonly Dictionary<string, int> _offsets = new Dictionary<string, int>(0x2000);

    public StringInterner()
    {
        _sb.Append('\0');
        _offsets[""] = 0;
    }

    public int Intern(string value)
    {
        if (_offsets.TryGetValue(value, out var offset)) return offset;
        offset = _sb.Length * 2;
        _sb.Append(value);
        _sb.Append('\0');
        _offsets[value] = offset;
        return offset;
    }

    public byte[] ToStringLookupData() => Encoding.Unicode.GetBytes(_sb.ToString());
}

class Program
{
    static int UnresolvedRefCount = 0;

    static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "verify-compressed")
        {
            if (args.Length < 2)
            {
                Console.WriteLine("Usage: bns-datafile-builder verify-compressed <bin-path>");
                return 1;
            }
            BnsBinTool.Core.Serialization.RecordCompressedReader.DebugLogBlocks = true;
            Datafile.ReadFromFile(args[1], lazy: false);
            return 0;
        }

if (args.Length >= 1 && args[0] == "inspect-record")
{
    // Dump one record's raw bytes from a compressed table via the vendored reader.
    // Usage: inspect-record <bin-path> <type> <record-index>
    if (args.Length < 4) { Console.WriteLine("Usage: bns-datafile-builder inspect-record <bin-path> <type> <record-index>"); return 1; }
    var df = Datafile.ReadFromFile(args[1], lazy: false);
    var table = df.Tables.FirstOrDefault(t => t.Type == int.Parse(args[2]));
    if (table == null) { Console.WriteLine("no such table"); return 1; }
    var idx = int.Parse(args[3]);
    if (idx >= table.Records.Count) { Console.WriteLine($"index out of range ({table.Records.Count} records)"); return 1; }
    var r = table.Records[idx];
    static string Hex(byte[] b, int n) => Convert.ToHexString(b, 0, Math.Min(n, b?.Length ?? 0));
    Console.WriteLine($"table {table.Type}: records={table.Records.Count} record[{idx}] DataSize={r.Data.Length} LookupSize={r.StringLookup?.Data?.Length ?? -1}");
    Console.WriteLine($"data[0..48]:  {Hex(r.Data, 48)}");
    Console.WriteLine($"lookup[0..96]: {Hex(r.StringLookup?.Data, 96)}");
    return 0;
}

        if (args.Length >= 1 && args[0] == "list")
        {
            if (args.Length < 2) { Console.WriteLine("Usage: bns-datafile-builder list <bin-path>"); return 1; }
            return ListTables(args[1]);
        }

        if (args.Length >= 1 && args[0] == "lookup")
        {
            if (args.Length < 4)
            {
                Console.WriteLine("Usage: bns-datafile-builder lookup <datafile.bin> <localfile.bin> <alias-query>");
                return 1;
            }
            return Lookup(args[1], args[2], args[3]);
        }

        if (args.Length >= 1 && args[0] == "dump")
        {
            if (args.Length < 5)
            {
                Console.WriteLine("Usage: bns-datafile-builder dump <datafile.bin> <localfile.bin> <defs-path> <output-dir>");
                return 1;
            }
            return Dump(args[1], args[2], args[3], args[4]);
        }

        if (args.Length >= 1 && args[0] == "dump-field-types")
        {
            if (args.Length < 3)
            {
                Console.WriteLine("Usage: bns-datafile-builder dump-field-types <defs-path> <output-json-path>");
                return 1;
            }
            return DumpFieldTypes(args[1], args[2]);
        }

        if (args.Length >= 1 && args[0] == "dump-schema-graph")
        {
            if (args.Length < 3)
            {
                Console.WriteLine("Usage: bns-datafile-builder dump-schema-graph <defs-path> <output-json-path>");
                return 1;
            }
            return DumpSchemaGraph(args[1], args[2]);
        }

        if (args.Length >= 1 && args[0] == "build")
        {
            if (args.Length < 7)
            {
                Console.WriteLine("Usage: bns-datafile-builder build <tables-root> <defs-path> <client-version> <localfile-manifest> <out-datafile.bin> <out-localfile.bin> [alias-extra-root] [compressed-types-manifest] [alias-local-dat-root] [alias-server-root]");
                return 1;
            }
            return Build(args[1], args[2], args[3], args[4], args[5], args[6],
                args.Length > 7 ? args[7] : null,
                args.Length > 8 ? args[8] : null,
                args.Length > 9 ? args[9] : null,
                args.Length > 10 ? args[10] : null);
        }

        Console.WriteLine("Usage:");
        Console.WriteLine("  bns-datafile-builder list <bin-path>");
        Console.WriteLine("  bns-datafile-builder dump-schema-graph <defs-path> <output-json-path>");
        Console.WriteLine("  bns-datafile-builder build <tables-root> <defs-path> <client-version> <localfile-manifest> <out-datafile.bin> <out-localfile.bin>");
        return 1;
    }

    static int ListTables(string binPath)
    {
        var datafile = Datafile.ReadFromFile(binPath, lazy: false);
        Console.WriteLine($"{"Type",-6} {"MajorVer",-8} {"MinorVer",-8} {"Records",-8} {"Compressed",-10} {"LookupBytes",-12} {"Padding",-8}");
        foreach (var table in datafile.Tables.OrderBy(t => t.Type))
        {
            var lookupLen = table.Records.Count > 0 ? table.Records[0].StringLookup?.Data?.Length ?? -1 : -1;
            var paddingLen = table.Padding?.Length ?? -1;
            Console.WriteLine($"{table.Type,-6} {table.MajorVersion,-8} {table.MinorVersion,-8} {table.Records.Count,-8} {table.IsCompressed,-10} {lookupLen,-12} {paddingLen,-8} ElementCount={table.ElementCount}");
        }
        Console.WriteLine($"Total: {datafile.Tables.Count} tables");
        return 0;
    }

    // Per-file (datafile vs localfile) alias state, built once and shared between both containers exactly
    // like a real client build does (confirmed 2026-08-22: a real datafile.bin/localfile.bin pair carries
    // numerically identical AliasCount/AliasMapSize, i.e. the full combined alias map, not a per-file
    // subset).
    static int Build(string tablesRoot, string defsPath, string clientVersionStr, string localfileManifestPath, string outDatafilePath, string outLocalfilePath, string aliasExtraRoot, string compressedTypesManifestPath, string aliasLocalDatRoot, string aliasServerRoot = null)
    {
        tablesRoot = Path.GetFullPath(tablesRoot);
        if (aliasExtraRoot != null) aliasExtraRoot = Path.GetFullPath(aliasExtraRoot);
        if (aliasLocalDatRoot != null) aliasLocalDatRoot = Path.GetFullPath(aliasLocalDatRoot);
        var defs = DatafileDefinition.Load(defsPath);

        // Which table Types the real client stores zlib-compressed (see RecordCompressedWriter) --
        // confirmed 2026-08-22 via `list` against the real datafile.bin/localfile.bin that this is a
        // per-table author choice, not derivable from the TableDefs schema at all (matches this project's
        // earlier finding that the datafile/localfile split itself isn't in the schema either). Writing
        // every table uncompressed built and read fine with this project's own tools, but bloated
        // localfile.bin's "text" table alone from a real ~10 MiB to ~90+ MiB uncompressed -- a real,
        // structural deviation from the reference file worth closing now that a known-good comparison file
        // is available, not just a size curiosity.
        var compressedTypes = new HashSet<int>(
            compressedTypesManifestPath != null && File.Exists(compressedTypesManifestPath)
                ? File.ReadAllLines(compressedTypesManifestPath)
                    .Select(l => l.Trim())
                    .Where(l => l.Length > 0 && !l.StartsWith("#"))
                    .Select(int.Parse)
                : Enumerable.Empty<int>());

        // TableHeader.ElementCount (1 byte, the very first field of every on-disk table) is never used by
        // this tool's own reading code except for a 64-bit-specific check, so a wrong value here was
        // invisible to every dump/list/round-trip verification done so far -- confirmed 2026-08-22 that the
        // real client's own datafile.bin/localfile.bin has this set to 1 or 2 per table (never 0, which is
        // what every table got here before this fix, since nothing ever set it). Loaded from a manifest
        // built directly off the real reference files (`list`'s own ElementCount column) rather than
        // guessed, since no rule relating it to the TableDefs schema was found.
        var elementCountManifestPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "element-count-types.txt");
        var elementCounts = new Dictionary<int, byte>();
        if (File.Exists(elementCountManifestPath))
        {
            foreach (var line in File.ReadAllLines(elementCountManifestPath))
            {
                var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2 && int.TryParse(parts[0], out var t) && byte.TryParse(parts[1], out var ec))
                    elementCounts[t] = ec;
            }
        }
        Console.WriteLine($"Loaded {elementCounts.Count} ElementCount overrides from {elementCountManifestPath}");

        var localfileNames = new HashSet<string>(
            File.Exists(localfileManifestPath)
                ? File.ReadAllLines(localfileManifestPath).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#"))
                : Enumerable.Empty<string>(),
            StringComparer.OrdinalIgnoreCase);

        Console.WriteLine($"Loaded {defs.TableDefinitions.Count} table definitions from {defsPath}");

        // PASS 1: build every table's records with ref/tref/icon-typed fields left at their zeroed default,
        // purely to harvest each record's own (Ref, Alias) pair via the SAME RecordId/RecordVariationId/
        // StringLookup mechanism BnsBinTool.Core itself uses (Record.RecordId/.RecordVariationId,
        // StringLookup.GetString) -- not a guess at which XML attribute happens to hold the alias, the
        // real thing, just built before any OTHER table's aliases are known so ref-typed lookups can't
        // resolve yet (this is the real chicken-and-egg a from-scratch build has to solve that "compile"
        // never does, since compile always starts from a file where every alias already resolved once).
        var resolvedAliases = new ResolvedAliases();
        foreach (var tableDef in defs.TableDefinitions)
        {
            resolvedAliases.ByRef[tableDef.Type] = new Dictionary<Ref, string>();
            resolvedAliases.ByAlias[tableDef.Type] = new Dictionary<string, Ref>(StringComparer.OrdinalIgnoreCase);
        }

        // Harvests (Ref, Alias) pairs from every table found under `root` into resolvedAliases. Run once
        // for the main tablesRoot, and again (if given) for aliasExtraRoot -- a from-scratch datafile.bin
        // build needs aliases from tables that don't live in datafile.bin/localfile.bin AT ALL (confirmed
        // 2026-08-22: a real client's own datafile.bin has a ref-typed field pointing at a "quest" alias,
        // e.g. "q_sub_1055" -- but "quest" itself only exists as loose XML inside xml.dat, never as one of
        // datafile.bin's own 272 tables). Building a correct datafile.bin therefore requires the SAME
        // alias universe the real build process had, not just the tables that end up written into it.
        int HarvestAliases(string root)
        {
            int count = 0;
            foreach (var tableDef in defs.TableDefinitions)
            {
                var filesFound = GetTableFiles(root, tableDef).ToList();
                if (filesFound.Count == 0) continue;

                if (tableDef.IsEmpty)
                {
                    // TableDefinition.LoadFrom (vendored, unmodified) hardcodes matching the per-record
                    // element name against the literal string "record" -- confirmed 2026-08-22 that
                    // "quest" (and presumably its xml.dat siblings: tutorialskillsequence, summoned-
                    // sequence, skill-training-sequence, contextscript, surveyquestions) instead names its
                    // own per-record element after the table itself (e.g. <quest .../> not <record .../>),
                    // so LoadFrom's schema parser silently treats the whole table as empty and never loads
                    // its attributes at all. These tables are only ever needed here as alias-resolution
                    // TARGETS (nothing in this tool writes them into an output container), so rather than
                    // patch the vendored parser, fall back to reading "id"/"alias" directly off whatever
                    // the real per-record element turns out to be, with no schema involved.
                    count += HarvestAliasesGeneric(filesFound, resolvedAliases.ByRef[tableDef.Type], resolvedAliases.ByAlias[tableDef.Type]);
                    continue;
                }

                var aliasAttrDef = tableDef["alias"];
                var byRef = resolvedAliases.ByRef[tableDef.Type];
                var byAlias = resolvedAliases.ByAlias[tableDef.Type];

                // One shared StringLookup per TABLE (not per file) -- a table split across multiple
                // subtable files (e.g. item's weapon.xml/gem.xml/accessory.xml) still has exactly one
                // string blob on disk, shared by every record regardless of which file it came from.
                // Strings are interned via a StringBuilder + offset dictionary and only flushed into
                // stringLookup.Data once, AFTER every record for this table is collected -- mirrors
                // RecordBuilder.SetString/FinalizeTable exactly; appending directly into a growing byte[]
                // per string (an earlier version of this code did that) is O(n^2) and made a ~40k-record
                // table take minutes instead of seconds.
                var stringLookup = new StringLookup { IsPerTable = true };
                var strings = new StringInterner();
                var pass1Records = new List<Record>();
                foreach (var (subtableName, path) in filesFound)
                {
                    foreach (var record in ReadRecordsFromFile(path, tableDef, subtableName, recordBuilder: null, stringLookup, strings))
                        pass1Records.Add(record);
                }
                stringLookup.Data = strings.ToStringLookupData();

                foreach (var record in pass1Records)
                {
                    count++;
                    if (aliasAttrDef == null) continue;
                    var alias = record.StringLookup.GetString(record.Get<int>(aliasAttrDef.Offset));
                    // Matches DatafileAliasResolver.Resolve exactly: only a real null is skipped -- an
                    // empty string ("") IS a legitimate, harvestable alias for some tables (e.g. a real
                    // icontexture record with alias=="" showed up in practice), and filtering it out here
                    // (an earlier version of this code used IsNullOrEmpty) silently broke every OTHER
                    // record's icon-typed field that legitimately points at it.
                    if (alias == null) continue;
                    var @ref = new Ref(record.RecordId, record.RecordVariationId);
                    byRef[@ref] = alias;
                    // First occurrence of a duplicated alias WINS -- the official compiler keeps the
                    // FIRST (verified: zoneenv2 1101_foot_1 exists as auto-id 12 (rich) and 8249 (bare);
                    // the working bin alias trie resolves to 12). Last-write-wins picked the bare dupe.
                    if (!byAlias.ContainsKey(alias)) byAlias[alias] = @ref;
                }
            }
            return count;
        }

        // For aliasExtraRoot specifically: rather than assume xml.dat's auxiliary files follow the same
        // "tables/<schema-name>.xml" layout the main container does, read each file's own root <table
        // type="..."> attribute to identify which TableDefinition it is -- confirmed 2026-08-22 this is
        // necessary, not just belt-and-suspenders: the file "effectgroupdata_swordmaster.xml" declares
        // type="effect-group", but the schema's own table name is "effect-group" (a completely different
        // string than the filename), so GetTableFiles' path-guessing approach could never have found it.
        // Reads "id"/"alias" as plain strings (no RecordBuilder/offsets) for the same reason
        // HarvestAliasesGeneric does: these tables are only ever alias-resolution targets here, never
        // written to an output container, so a simple non-composite-key assumption is good enough.
        // NOTE (2026-08-22, later same day): this generic id-attribute scan only actually works for "quest"
        // -- confirmed by finding BnsBinTool.Core.Helpers.XmlRecordsHelper.LoadAliasesToRebuilder, a vendored
        // reference implementation of exactly this alias-harvesting problem that had been sitting unused in
        // this same library the whole time. It reveals that summoned-sequence/skill-training-sequence/
        // tutorialskillsequence/contextscript (used by e.g. skill-by-equipment's context-script-1/-2 ref
        // fields, and by survey's survey-question ref field) have NO "id" attribute in their XML at all --
        // the id is purely positional, a sequential counter over file-enumeration order, incremented for
        // EVERY record regardless of whether it even has an alias. The generic scan below silently
        // harvested zero aliases for all four (idStr always null -> continue), which is why those fields
        // were reported unresolved and left at default in every build so far, and (for survey-question,
        // since "survey" is one of local.dat's own 4 tables) directly affected local.dat's own delivered
        // content. Fixed by reproducing the reference's exact patterns/element-names/sequential-counting
        // scheme below instead of leaning on the generic id-attribute assumption for these five.
        int HarvestAliasesFromExtraRoot(string root)
        {
            // Accept either a tables-root (has "tables") or a raw loose-file root (xml.dat.files:
            // quest/questdata.*.xml, zone/<id>/zonepathwaydata.*.xml at its own level).
            var tablesDir = Path.Combine(root, "tables");
            var scanDir = Directory.Exists(tablesDir) ? tablesDir : root;
            if (!Directory.Exists(scanDir)) return 0;

            int count = 0;
            foreach (var path in Directory.GetFiles(scanDir, "*.xml", SearchOption.AllDirectories))
            {
                string typeAttr = null;
                try
                {
                    using var peek = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
                    while (peek.Read())
                    {
                        if (peek.NodeType == XmlNodeType.Element) { typeAttr = peek.GetAttribute("type"); break; }
                    }
                }
                catch (Exception e)
                {
                    Console.WriteLine($"WARN: extra-root harvest skipping unreadable file {path}: {e.Message}");
                    continue;
                }
                if (typeAttr == null || !defs.TryGetValue(typeAttr, out var tableDef)) continue;

                try
                {
                    using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
                    while (reader.Read())
                    {
                        if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1) continue;
                        count++;
                        var idStr = reader.GetAttribute("id");
                        var alias = reader.GetAttribute("alias");
                        if (idStr == null || alias == null || !int.TryParse(idStr, out var id)) continue;
                        var @ref = new Ref(id, 0);
                        resolvedAliases.ByRef[tableDef.Type][@ref] = alias;
                        if (!resolvedAliases.ByAlias[tableDef.Type].ContainsKey(alias)) resolvedAliases.ByAlias[tableDef.Type][alias] = @ref;
                    }
                }
                catch (Exception e)
                {
                    Console.WriteLine($"WARN: extra-root harvest failed mid-file {path}: {e.Message}");
                }
            }
            return count;
        }

        // Sequential-autoId harvest for the AutoKey tables the generic id-attribute scan above can never
        // resolve, exactly mirroring XmlRecordsHelper.LoadAliasesToRebuilder's own file-enumeration order.
        int HarvestSequentialAliases(string searchDir, string filePattern, string elementName, string schemaName)
        {
            if (!Directory.Exists(searchDir) || !defs.TryGetValue(schemaName, out var tableDef)) return 0;

            var byRef = resolvedAliases.ByRef[tableDef.Type];
            var byAlias = resolvedAliases.ByAlias[tableDef.Type];
            var autoId = 1;
            int count = 0;
            foreach (var path in Directory.GetFiles(searchDir, filePattern, SearchOption.AllDirectories).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.Name != elementName) continue;
                    var alias = reader.GetAttribute("alias");
                    if (alias != null)
                    {
                        var @ref = new Ref(autoId, 0);
                        byRef[@ref] = alias;
                        if (!byAlias.ContainsKey(alias)) byAlias[alias] = @ref;
                        count++;
                    }
                    autoId++;
                }
            }
            return count;
        }

        int pass1Count = HarvestAliases(tablesRoot);
        // Dungeon alias merge: the CLIENT's own dungeon.xml ships corrupted record aliases
        // ("ngeon_..." -- first chars eaten, verified in the shipped bin itself), while the OFFICIAL
        // trie carries the proper "Dungeon_..." aliases and the shipped game resolves instances
        // through those. Our interdungeonlist/zones reference the proper form (keep-server fixes),
        // so the trie must know BOTH. The server tree's dungeondata.xml holds the proper aliases
        // with the same record ids -- merge just that table, not the whole server tree (which would
        // flood the trie with server-side alias sets the official one never had).
        if (aliasServerRoot != null && defs.TryGetValue("dungeon", out var dungeonDef))
        {
            var serverDungeon = Path.Combine(aliasServerRoot, "dungeondata.xml");
            if (File.Exists(serverDungeon))
            {
                var byAlias = resolvedAliases.ByAlias[dungeonDef.Type];
                var byRef = resolvedAliases.ByRef[dungeonDef.Type];
                int merged = 0;
                using var reader = XmlReader.Create(serverDungeon, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.Name != "record") continue;
                    var idStr = reader.GetAttribute("id");
                    var alias = reader.GetAttribute("alias");
                    if (idStr == null || alias == null || !int.TryParse(idStr, out var id)) continue;
                    if (byAlias.ContainsKey(alias)) continue; // client copy wins where both exist
                    var @ref = new Ref(id, 0);
                    byAlias[alias] = @ref;
                    byRef[@ref] = alias;
                    merged++;
                }
                Console.WriteLine($"Dungeon alias merge from {serverDungeon}: +{merged} proper-case aliases");
            }
        }
        if (aliasExtraRoot != null)
        {
            // The extra root may be a tables-root (has a "tables" dir) or the raw xml.dat.files tree
            // (loose files at the root: skill3_contextscriptdata_*.xml etc.) -- pass BOTH to the
            // sequential harvests; each takes whichever exists. Pointing only at <root>\tables silently
            // harvested NOTHING for a raw xml.dat.files root (found via trie diff vs the real client).
            var aliasExtraTablesDir = Path.Combine(aliasExtraRoot, "tables");
            pass1Count += HarvestAliasesFromExtraRoot(aliasExtraRoot);
            var seqRoots = new[] { aliasExtraTablesDir, aliasExtraRoot };
            foreach (var sr in seqRoots.Where(Directory.Exists))
            {
                pass1Count += HarvestSequentialAliases(sr, "tutorialskillsequencedata*.xml", "tutorialSkillSequence", "tutorialskillsequence");
                pass1Count += HarvestSequentialAliases(sr, "summonedsequencedata*.xml", "summoned-sequence", "summoned-sequence");
                pass1Count += HarvestSequentialAliases(sr, "skilltrainingsequencedata*.xml", "skill-training-sequence", "skill-training-sequence");
                pass1Count += HarvestSequentialAliases(sr, "skill3_contextscriptdata*.xml", "contextscript", "contextscript");
            }
        }
        if (aliasLocalDatRoot != null)
            pass1Count += HarvestSequentialAliases(aliasLocalDatRoot, "surveyquestions.x16", "surveyQuestion", "surveyquestions");

        // Observed alias->id overrides (trie-overrides.txt, generated from the real client bin's
        // own trie). Needed where no rule recovers the official numbering from the split source
        // files: contextscript's official trie carries exactly 50 item-script aliases at ids
        // 13..55 -- numbering inherited from NCSoft's pre-split source order -- while sequential
        // harvest over the community's alphabetical per-class files numbers them 167+.
        // skill-by-equipment.context-script / soulmask.context-script reference these ids and
        // the working client carries exactly these values, so they win over any harvest.
        var trieOverridesPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "trie-overrides.txt");
        if (File.Exists(trieOverridesPath))
        {
            int applied = 0;
            foreach (var line in File.ReadAllLines(trieOverridesPath))
            {
                var parts = line.Trim().Split(' ', 2);
                if (parts.Length != 2 || !int.TryParse(parts[1], out var overrideId)) continue;
                var colon = parts[0].IndexOf(':');
                if (colon <= 0) continue;
                var tableName = parts[0][..colon];
                var alias = parts[0][(colon + 1)..];
                var tableDef = defs.TableDefinitions.FirstOrDefault(t => string.Equals(t.OriginalName, tableName, StringComparison.OrdinalIgnoreCase));
                if (tableDef == null) continue;
                var @ref = new Ref(overrideId, 0);
                resolvedAliases.ByAlias[tableDef.Type][alias] = @ref;
                resolvedAliases.ByRef[tableDef.Type][@ref] = alias;
                applied++;
            }
            Console.WriteLine($"Trie overrides: {applied} applied from {trieOverridesPath}");
        }

        int totalAliases = resolvedAliases.ByAlias.Values.Sum(d => d.Count);
        Console.WriteLine($"Pass 1: harvested aliases from {pass1Count} records across {defs.TableDefinitions.Count} table definitions ({totalAliases} total aliases)");

        // PASS 2: build the real tables, now with every table's aliases known, so ref/tref/icon-typed
        // fields resolve correctly regardless of which table they point into or processing order.
        var dataTables = new List<Table>();
        var localTables = new List<Table>();
        int pass2Count = 0;

        foreach (var tableDef in defs.TableDefinitions)
        {
            if (tableDef.IsEmpty) continue;

            var files = GetTableFiles(tablesRoot, tableDef).ToList();
            // A table with a real file present but zero <record>s in it (e.g. titledata.xml, confirmed
            // genuinely empty in a real client build) still belongs in the output. A table with NO file at
            // all under tablesRoot doesn't belong in THIS container -- confirmed 2026-08-22: "quest" is a
            // real TableDefinition (needed so datafile.bin's own ref-typed fields can resolve quest aliases
            // via aliasExtraRoot) but only exists as loose XML inside xml.dat, never as one of
            // datafile.bin's own 272 tables; without this check it would show up as a spurious 273rd table
            // with zero records.
            if (files.Count == 0) continue;

            var isCompressed = compressedTypes.Contains(tableDef.Type);
            var elementCount = elementCounts.TryGetValue(tableDef.Type, out var ec) ? ec : (byte)1;
            var table = new Table { Type = tableDef.Type, MajorVersion = tableDef.MajorVersion, MinorVersion = tableDef.MinorVersion, IsCompressed = isCompressed, ElementCount = elementCount };

            var recordBuilder = new RecordBuilder(defs, resolvedAliases);
            recordBuilder.InitializeTable(isCompressed: isCompressed,
                stringAttrs: tableDef.ExpandedAttributes.Where(a => a.Type == BnsBinTool.Core.Definitions.AttributeType.TString || a.Type == BnsBinTool.Core.Definitions.AttributeType.TNative).ToList());

            foreach (var (subtableName, path) in files)
            {
                foreach (var record in ReadRecordsFromFile(path, tableDef, subtableName, recordBuilder, recordBuilder.StringLookup, strings: null))
                {
                    table.Records.Add(record);
                    pass2Count++;
                }
            }

            recordBuilder.FinalizeTable();

            // AutoKey tables (ElementCount==1) declare one MORE entry than they physically carry
            // -- 80/80 such keyed records in the real client bins (2026-09-01 survey; bnsre's
            // engine RE: the entry walk "never size-advances the last entry"). Associative
            // tables (ElementCount==2) declare the honest count (164/165 at exactly N).
            if (elementCount == 1 && table.Records.Count > 0)
                table.RecordCountOffset = 1;

            // The shared per-table string blob always reserves a leading "\0" placeholder at offset 0 (see
            // RecordBuilder.InitializeTable) so any TString field left at its raw zeroed default (an
            // attribute omitted from the source XML, with no schema default, never touching SetString at
            // all) still safely resolves to "". Confirmed 2026-08-22 the real client's own localfile.bin
            // has NO such placeholder for petition-faq-list specifically (124 strings, not 125) -- every
            // TString field on every one of its 62 records is genuinely populated, so nothing ever needed
            // offset 0 to mean "". Only strip the placeholder (and shift every recorded string offset down
            // by 2 to match) when a scan confirms that's true for THIS table -- unsafe to do unconditionally,
            // since a table where some field genuinely relies on the offset-0-means-empty fallback would
            // silently point at the wrong string instead. Scoped to tables without subtables for now (only
            // ones confirmed to need this); a real multi-subtable equivalent would need to track each
            // record's own subtable-specific attribute set, which isn't retained after Pass 2 builds it.
            if (!isCompressed && tableDef.Subtables.Count == 0 && table.Records.Count > 0)
            {
                var stringAttrs = tableDef.ExpandedAttributes.Where(a => a.Type == BnsBinTool.Core.Definitions.AttributeType.TString).ToList();
                var lookup = table.Records[0].StringLookup;
                if (stringAttrs.Count > 0 && lookup?.Data != null && lookup.Data.Length >= 2)
                {
                    var offsetZeroUsed = table.Records.Any(r => stringAttrs.Any(a => r.Get<int>(a.Offset) == 0));
                    if (!offsetZeroUsed)
                    {
                        lookup.Data = lookup.Data[2..];
                        foreach (var r in table.Records)
                            foreach (var a in stringAttrs)
                                r.Set(a.Offset, r.Get<int>(a.Offset) - 2);
                    }
                }
            }

            (localfileNames.Contains(tableDef.OriginalName) ? localTables : dataTables).Add(table);
        }
        Console.WriteLine($"Pass 2: built {pass2Count} records across {dataTables.Count + localTables.Count} tables ({dataTables.Count} datafile, {localTables.Count} localfile)");

        // Shared alias/name table (trie), built exactly like BnsBinTool.Xml's own DatafileTransformer does
        // for its (non-default, opt-in) "transform" verb -- "compile" itself, the verb this project
        // otherwise relies on, never rebuilds this at all; it just carries forward whatever was already on
        // disk. A from-scratch build has no on-disk copy to carry forward, so this step is not optional.
        var nameTable = new BnsBinTool.Core.Models.NameTable();
        var rebuilder = nameTable.BeginRebuilding();
        foreach (var tableDef in defs.TableDefinitions)
        {
            if (!resolvedAliases.ByAlias.TryGetValue(tableDef.Type, out var byAlias)) continue;
            var prefix = tableDef.OriginalName.ToLowerInvariant() + ":";
            foreach (var (alias, @ref) in byAlias)
                rebuilder.AddAliasManually(prefix + alias.ToLowerInvariant(), @ref);
        }
        rebuilder.EndRebuilding();
        Console.WriteLine($"Built alias/name table: {nameTable.Entries.Count} entries");

        // MaxBufferSize is written verbatim (DatafileWriter never backpatches it, unlike AliasMapSize,
        // which IS backpatched after the real NameTable is serialized) -- every real file examined had
        // MaxBufferSize == AliasMapSize exactly, so measure the NameTable's real serialized size up front
        // and use that for both, rather than guess.
        int nameTableSize;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            new NameTableWriter().WriteTo(w, nameTable, is64Bit: false);
            nameTableSize = (int)ms.Length;
        }

        WriteDatafile(outDatafilePath, dataTables, nameTable, nameTableSize, clientVersionStr);
        WriteDatafile(outLocalfilePath, localTables, nameTable, nameTableSize, clientVersionStr);

        Console.WriteLine($"Wrote {outDatafilePath} ({dataTables.Count} tables)");
        Console.WriteLine($"Wrote {outLocalfilePath} ({localTables.Count} tables)");
        if (UnresolvedRefCount > 0)
            Console.WriteLine($"WARNING: {UnresolvedRefCount} ref/tref/icon-typed fields could not be resolved and were left at their default value (see WARN lines above, capped at 20)");
        return 0;
    }

    static void WriteDatafile(string path, List<Table> tables, BnsBinTool.Core.Models.NameTable nameTable, int nameTableSize, string clientVersionStr)
    {
        var datafile = new Datafile { Is64Bit = false };
        datafile.Magic = "TADBOSLB";
        datafile.DatafileVersion = 5;
        var parts = clientVersionStr.Split('.').Select(ushort.Parse).ToArray();
        for (int i = 0; i < 4; i++) datafile.ClientVersion[i] = i < parts.Length ? parts[i] : (ushort)0;
        // The official build stamp: every real client bin carries this exact timestamp constant
        // (0x597b2c27, 2017-08-08) in the header's f8 slot. Pinning it (instead of UtcNow) makes
        // successive builds of the same inputs byte-identical -- reproducible dats, and the GUI's
        // "installed in game" content-compare stays stable across rebuilds.
        datafile.CreatedAt = DateTimeOffset.FromUnixTimeSeconds(0x597b2c27).UtcDateTime;
        datafile.Reserved = new byte[58];
        datafile.MaxBufferSize = nameTableSize;
        datafile.AliasMapSize = nameTableSize;
        datafile.NameTable = nameTable;
        datafile.TotalTableSize = tables.Sum(t => (long)t.ToArray(false).Length);
        foreach (var t in tables) datafile.Tables.Add(t);

        datafile.WriteToFile(path);
    }

    // (subtableName, filePath) pairs for one table -- mirrors XmlToDatafileConverter.GetPathsForTable
    // exactly (same "tables/<name>.xml" / "tables/<name>/base_<name>.xml" / "tables/<name>/<sub>.xml"
    // layout bnsxml.exe dump/compile already use), so this builder consumes the identical directory shape.
    // Schema-free alias harvesting for tables TableDefinition.LoadFrom mis-detects as empty (see caller).
    // No RecordId/RecordVariationId encoding involved -- just reads "id" and "alias" as plain XML
    // attribute strings, assumes a simple (non-composite) id-only key, and registers Ref(id, 0). That
    // matches every affected table found so far (quest, and its xml.dat siblings use the same shape);
    // if a genuinely composite-keyed table ever needed this path it would need a real fix, not this one.
    static int HarvestAliasesGeneric(List<(string subtableName, string path)> files, Dictionary<Ref, string> byRef, Dictionary<string, Ref> byAlias)
    {
        int count = 0;
        foreach (var (_, path) in files)
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1) continue;
                count++;
                var idStr = reader.GetAttribute("id");
                var alias = reader.GetAttribute("alias");
                if (idStr == null || alias == null || !int.TryParse(idStr, out var id)) continue;
                var @ref = new Ref(id, 0);
                byRef[@ref] = alias;
                if (!byAlias.ContainsKey(alias)) byAlias[alias] = @ref;
            }
        }
        return count;
    }

    static IEnumerable<(string subtableName, string path)> GetTableFiles(string tablesRoot, TableDefinition tableDef)
    {
        var candidates = new List<(string, string)> { (null, $"{tablesRoot}\\tables\\{tableDef.Name}.xml") };
        candidates.Add((null, $"{tablesRoot}\\tables\\{tableDef.Name}\\base_{tableDef.Name}.xml"));
        foreach (var sub in tableDef.Subtables)
            candidates.Add((sub.Name, $"{tablesRoot}\\tables\\{tableDef.Name}\\{sub.Name}.xml"));

        bool anyMatched = false;
        foreach (var (name, path) in candidates)
        {
            if (File.Exists(path))
            {
                anyMatched = true;
                yield return (name, path);
            }
        }

        // Fallback for tables split one-file-per-record rather than one-file-per-subtable (confirmed
        // 2026-08-22: "quest" has no subtable dispatch at all, just one questdata.<id>.xml per quest,
        // inside xml.dat -- none of the 3 shapes above match that at all, and GetTableFiles used to just
        // silently return nothing for it, which meant its aliases were never harvested).
        if (!anyMatched)
        {
            var dir = $"{tablesRoot}\\tables\\{tableDef.Name}";
            if (Directory.Exists(dir))
                foreach (var path in Directory.GetFiles(dir, "*.xml").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    yield return (null, path);
        }

        // Fallback for the LOOSE xml.dat tables (confirmed 2026-08-24 by diffing our built alias trie
        // against the real client's: quest, contextscript, tutorialskillsequence, skill-training-sequence,
        // zonepathway, summoned-sequence live as loose files under xml.dat.files with "Xdata" file stems
        // -- quest/questdata.<id>.xml, skill3_contextscriptdata_<class>.xml, zone/<id>/zonepathwaydata.<id>.xml
        // -- and none of the shapes above match any root that isn't a "tables-root"). The real compiler's
        // trie includes their aliases; missing them broke engine alias resolution in-game.
        if (!anyMatched)
        {
            var stem = tableDef.Name.Replace("-", "");
            foreach (var path in LooseFilesFor(tablesRoot, stem))
                yield return (null, path);
        }
    }

    // All *.xml under root (one scan, cached per root) whose file stem is <norm>data with optional
    // single leading qualifier segment (skill3_contextscriptdata_*) and optional trailing id
    // (questdata.947, zonepathwaydata.3045). Anchored so a def like "skill3" cannot match every
    // skill3_* file: it would need a literal "skill3data" stem.
    static readonly Dictionary<string, string[]> _looseCache = new();
    static IEnumerable<string> LooseFilesFor(string root, string norm)
    {
        if (!_looseCache.TryGetValue(root, out var files))
        {
            files = Directory.Exists(root)
                ? Directory.GetFiles(root, "*.xml", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray()
                : Array.Empty<string>();
            _looseCache[root] = files;
        }
        var want = norm + "data";
        foreach (var f in files)
        {
            var stem = Path.GetFileNameWithoutExtension(f); // e.g. skill3_contextscriptdata_assassin, questdata.947
            var parts = stem.Split('.');
            var head = parts[0];
            var ok = head == want
                     || head.StartsWith(want + "_")
                     || (head.EndsWith("_" + want) && head.Count(c => c == '_') <= 1) // skill3_contextscriptdata
                     || (parts.Length == 2 && parts[0] == want && int.TryParse(parts[1], out _)); // questdata.947
            if (ok) yield return f;
        }
    }

    // recordBuilder is null for pass 1 (build fields field-by-field ourselves, skipping ref/tref/icon
    // entirely) or the table's already-initialized RecordBuilder for pass 2 (aliases fully known by then).
    // stringLookup must be the SAME object across every file belonging to one table (one shared per-table
    // string blob on disk, even when a table is split across several subtable files) -- callers create it
    // once per table, not per file, and for pass 2 it must be recordBuilder.StringLookup specifically
    // (InitializeTable creates that internally; using any other object would leave records pointing at
    // string offsets nothing ever populated).
    static IEnumerable<Record> ReadRecordsFromFile(string path, TableDefinition tableDef, string subtableName, RecordBuilder recordBuilder, StringLookup stringLookup, StringInterner strings)
    {
        using var reader = XmlReader.Create(OpenXmlTextProtected(path), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, CheckCharacters = false });
        if (!reader.Read() || reader.NodeType != XmlNodeType.XmlDeclaration) ThrowHelper.ThrowException($"Failed to read xml declaration: {path}");
        while (!(reader.NodeType == XmlNodeType.Element && reader.Name == "table"))
        {
            if (!reader.Read()) ThrowHelper.ThrowException($"Failed to find <table>: {path}");
        }

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element) continue;

            var typeAttr = reader.GetAttribute("type");
            var def = (subtableName == null && typeAttr == null) ? (ITableDefinition)tableDef
                : tableDef.SubtableByName(typeAttr ?? subtableName);
            if (def == null) def = tableDef;

            Record record;
            if (recordBuilder != null)
            {
                record = def.CreateDefaultRecord(stringLookup, out var defaultStringAttrs);
                recordBuilder.InitializeRecord();
                // For compressed tables, InitializeRecord() just replaced recordBuilder.StringLookup with a
                // fresh per-record object (RecordBuilder.cs: "Per record" branch) -- but `record` above was
                // already stamped with whatever `stringLookup` this method was CALLED with (captured once,
                // before this file's record loop even started). Left alone, every compressed record would
                // end up sharing that one stale, never-populated StringLookup instead of its own -- confirmed
                // by tracing RecordBuilder.FinalizeRecord(), which writes into recordBuilder.StringLookup.Data,
                // not record.StringLookup.Data. Re-point record.StringLookup at the current (correct) one; a
                // no-op for uncompressed tables, where InitializeRecord() doesn't touch StringLookup at all.
                record.StringLookup = recordBuilder.StringLookup;
                recordBuilder.SetCurrentRecord(record);
                if (defaultStringAttrs != null) recordBuilder.SetDefaultStrings(record, defaultStringAttrs);
            }
            else
            {
                record = def.CreateDefaultRecord(stringLookup, out _);
            }

            if (reader.MoveToFirstAttribute())
            {
                do
                {
                    if (reader.Name == "type") continue;
                    var attrDef = def.ExpandedAttributeByName(reader.Name);
                    if (attrDef == null) continue;

                    if (recordBuilder == null && attrDef.Type is BnsBinTool.Core.Definitions.AttributeType.TRef
                        or BnsBinTool.Core.Definitions.AttributeType.TTRef
                        or BnsBinTool.Core.Definitions.AttributeType.TIcon)
                        continue; // pass 1: leave default, harvested separately once all aliases are known

                    if (recordBuilder != null)
                    {
                        try
                        {
                            recordBuilder.SetAttribute(record, attrDef, reader.Value);
                        }
                        catch (BnsBinTool.Core.Exceptions.BnsInvalidReferenceException)
                        {
                            // A ref/tref/icon-typed field pointing at an alias this build genuinely
                            // couldn't resolve -- confirmed 2026-08-22 this happens for AutoKey tables
                            // like "effect-group" (sequential auto-assigned ids with no explicit "id"
                            // attribute at all in the XML; correctly replicating that numbering would mean
                            // reproducing the exact original file/record order, which isn't known and
                            // would be worse to guess at wrong than to just flag and skip). Left at
                            // whatever default the record template already had for this field -- logged
                            // so it's visible, not silently swallowed, but doesn't abort the whole build.
                            UnresolvedRefCount++;
                            if (Environment.GetEnvironmentVariable("LOG_ALL_UNRESOLVED") != null || UnresolvedRefCount <= 20)
                                Console.WriteLine($"WARN: unresolved {attrDef.Type} reference '{reader.Value}' on {tableDef.Name}.{attrDef.Name} (record id={record.RecordId}) -- left at default");
                        }
                    }
                    else
                        SetNonRefAttribute(record, attrDef, reader.Value, strings);
                } while (reader.MoveToNextAttribute());
            }

            recordBuilder?.FinalizeRecord();
            yield return record;
        }
    }

    // XML 1.0 attribute-value normalization silently folds literal \r/\n/\t inside ATTRIBUTE
    // values into spaces, but real client data carries them: text.xml localization values end
    // in CRLF runs and petition-faq help bodies are "title\0\nbody" (both verified byte-level
    // against the real localfile.bin 2026-09-01 -- losing them corrupted every help text and
    // 7 localization values). Character REFERENCES are exempt from normalization, so protect
    // the literal control bytes with entities before the parser ever sees the text. Only bytes
    // inside quoted attribute values are rewritten; two passes so clean files allocate nothing.
    static TextReader OpenXmlTextProtected(string path)
    {
        string txt;
        using (var sr = new StreamReader(path, detectEncodingFromByteOrderMarks: true))
            txt = sr.ReadToEnd();

        bool AttrStart(int i, char c) => (c == '"' || c == '\'') && i > 0 && txt[i - 1] == '=';

        bool inAttr = false, hit = false;
        char quote = '"';
        for (int i = 0; i < txt.Length && !hit; i++)
        {
            char c = txt[i];
            if (!inAttr)
                (inAttr, quote) = AttrStart(i, c) ? (true, c) : (inAttr, quote);
            else if (c == quote || c == '<') // '<' can't occur inside a well-formed attr value; safety valve
                inAttr = false;
            else if (c == '\r' || c == '\n' || c == '\t')
                hit = true;
        }
        if (!hit)
            return new StringReader(txt);

        var sb = new StringBuilder(txt.Length + 64);
        inAttr = false;
        for (int i = 0; i < txt.Length; i++)
        {
            char c = txt[i];
            if (!inAttr)
            {
                if (AttrStart(i, c)) { inAttr = true; quote = c; }
                sb.Append(c);
            }
            else if (c == quote || c == '<') { inAttr = false; sb.Append(c); }
            else if (c == '\r') sb.Append("&#13;");
            else if (c == '\n') sb.Append("&#10;");
            else if (c == '\t') sb.Append("&#9;");
            else sb.Append(c);
        }
        return new StringReader(sb.ToString());
    }

    // Pass-1-only: a trimmed-down RecordBuilder.SetAttribute that never touches ref/tref/icon fields
    // (those are filtered out by the caller already) and interns strings via StringInterner instead of
    // StringLookup directly, mirroring RecordBuilder's own non-compressed (IsPerTable) string handling.
    static void SetNonRefAttribute(Record record, AttributeDefinition attrDef, string value, StringInterner strings)
    {
        switch (attrDef.Type)
        {
            case BnsBinTool.Core.Definitions.AttributeType.TInt8: record.Set(attrDef.Offset, value != null ? sbyte.Parse(value) : attrDef.AttributeDefaultValues.DByte); break;
            case BnsBinTool.Core.Definitions.AttributeType.TDistance:
            case BnsBinTool.Core.Definitions.AttributeType.TSub:
            case BnsBinTool.Core.Definitions.AttributeType.TInt16: record.Set(attrDef.Offset, value != null ? short.Parse(value) : attrDef.AttributeDefaultValues.DShort); break;
            case BnsBinTool.Core.Definitions.AttributeType.TMsec:
            case BnsBinTool.Core.Definitions.AttributeType.TInt32: record.Set(attrDef.Offset, value != null ? int.Parse(value) : attrDef.AttributeDefaultValues.DInt); break;
            case BnsBinTool.Core.Definitions.AttributeType.TTime64:
            case BnsBinTool.Core.Definitions.AttributeType.TInt64: record.Set(attrDef.Offset, value != null ? long.Parse(value) : attrDef.AttributeDefaultValues.DLong); break;
            case BnsBinTool.Core.Definitions.AttributeType.TBool:
                record.Data[attrDef.Offset] = (value == null ? attrDef.AttributeDefaultValues.DBool : Constants.PositiveXmlValues.Contains(value)) ? (byte)1 : (byte)0;
                break;
            case BnsBinTool.Core.Definitions.AttributeType.TString:
            {
                value ??= attrDef.AttributeDefaultValues.DString ?? "";
                record.Set(attrDef.Offset, strings.Intern(value));
                break;
            }
            case BnsBinTool.Core.Definitions.AttributeType.TSeq:
            case BnsBinTool.Core.Definitions.AttributeType.TProp_seq:
                record.Set(attrDef.Offset, (sbyte)(value != null ? attrDef.Sequence.IndexOf(value) : 0));
                break;
            case BnsBinTool.Core.Definitions.AttributeType.TSeq16:
            case BnsBinTool.Core.Definitions.AttributeType.TProp_field:
                record.Set(attrDef.Offset, (short)(value != null ? attrDef.Sequence.IndexOf(value) : 0));
                break;
            // Everything else (float, vector, box, icolor, native, script_obj, ...) doesn't affect
            // RecordId/RecordVariationId/alias, which is all pass 1 needs -- left at default.
        }
    }

    // bnsxml.exe's own "dump" crashes ("Failed to read alias (This usually means ur using wrong table
    // definition)") on the client's own extracted datafile.bin/localfile.bin pair, even though this
    // project's own `list` command (Datafile.ReadFromFile) reads it fine -- confirmed 2026-08-22 the two
    // pairs have identical table Types/MajorVersion/MinorVersion everywhere, just different per-table
    // record counts, so it's a real (if oddly narrow) bug/incompatibility in bnsxml.exe's own alias
    // resolver, not a schema mismatch. Reimplemented dump here directly on top of the already-proven
    // Datafile.ReadFromFile path, so this project isn't blocked on a third-party tool that can't read the
    // exact files it needs to re-source client_*/server_* data from.
    static int Dump(string datafilePath, string localfilePath, string defsPath, string outputDir)
    {
        var defs = DatafileDefinition.Load(defsPath);
        var datafile = Datafile.ReadFromFile(datafilePath, lazy: false);
        var localfile = Datafile.ReadFromFile(localfilePath, lazy: false);
        var allTables = datafile.Tables.Concat(localfile.Tables).ToList();

        // Pass 1: reverse alias harvest (Ref -> alias string) per table Type, straight off each table's own
        // loaded records -- mirrors the forward harvest in Build(), just in the opposite direction and
        // without needing any external xml.dat/local.dat root, since every table here is already loaded.
        var byRefPerType = new Dictionary<int, Dictionary<Ref, string>>();
        foreach (var t in allTables)
        {
            if (!defs.TryGetValue(t.Type, out var tableDef)) continue;
            var aliasAttr = tableDef["alias"];
            if (aliasAttr == null) continue;

            var map = new Dictionary<Ref, string>();
            foreach (var record in t.Records)
            {
                var alias = record.StringLookup.GetString(record.Get<int>(aliasAttr.Offset));
                if (alias == null) continue;
                map[new Ref(record.RecordId, record.RecordVariationId)] = alias;
            }
            byRefPerType[tableDef.Type] = map;
        }

        int tablesWritten = 0, skippedUnknownType = 0;
        foreach (var t in allTables)
        {
            if (!defs.TryGetValue(t.Type, out var tableDef)) { skippedUnknownType++; continue; }
            WriteTableXml(outputDir, tableDef, t, defs, byRefPerType);
            tablesWritten++;
        }

        Console.WriteLine($"Dumped {tablesWritten} tables to {outputDir} ({skippedUnknownType} tables skipped: no matching definition)");
        return 0;
    }

    // Flattens every attribute across every table + subtable into a single by-name lookup of "what kind of
    // GUI control should edit this field" -- enum-typed (seq/seq16/prop_seq/prop_field) attributes carry their
    // literal option list, ref/tref/icon-typed attributes carry the referenced table's Name (resolved from its
    // numeric Type via the same TryGetValue(int) used by Dump()'s alias harvest). Keyed by attribute name only
    // (not table-scoped) since bns-data-gui's SQLite table names (server_weapondata_live, client_weapon, ...)
    // don't map cleanly back onto TableDefs schema/subtable names -- attribute names are consistent enough
    // across the schema in practice that this is a reasonable, pragmatic trade-off, EXCEPT for a handful of
    // very generic names ("id", "level", "alias", ...) that are reused across hundreds of unrelated tables --
    // confirmed live (bns-data-gui's own "id" columns briefly rendered as a 4-option dropdown because some
    // unrelated small lookup table elsewhere in the schema happens to have its own, differently-typed "id"
    // attribute). Guarded below by requiring every occurrence of a name across the ENTIRE schema to agree on
    // the exact same signature (kind + options/refTable) -- including plain scalar occurrences, which count
    // as their own "not annotatable" signature -- and dropping the name entirely on any disagreement, rather
    // than silently picking one and risking a wrong control on an unrelated table.
    static int DumpFieldTypes(string defsPath, string outputJsonPath)
    {
        var defs = DatafileDefinition.Load(defsPath);
        var payload = new Dictionary<string, Dictionary<string, (string kind, List<string> seq, string refTable)>>();
        var sigCounts = new Dictionary<string, Dictionary<string, int>>();

        void Consider(AttributeDefinition a)
        {
            string kind = a.Type switch
            {
                AttributeType.TSeq or AttributeType.TSeq16 or AttributeType.TProp_seq or AttributeType.TProp_field => "enum",
                AttributeType.TRef or AttributeType.TTRef => "ref",
                AttributeType.TIcon => "icon",
                _ => null
            };

            string sig;
            if (kind == null)
            {
                sig = "plain"; // scalar/other -- still recorded, so a name's per-signature occurrence counts
                                // reflect how often it's plain vs. typed elsewhere in the schema
            }
            else
            {
                string refTable = null;
                if ((kind == "ref" || kind == "icon") && a.ReferedTable != 0 && defs.TryGetValue((int)a.ReferedTable, out var target))
                    refTable = target.Name;
                sig = kind == "enum" ? "enum:" + string.Join("|", a.Sequence) : kind + (refTable != null ? ":" + refTable : "");
                if (!payload.TryGetValue(a.Name, out var byName)) payload[a.Name] = byName = new Dictionary<string, (string, List<string>, string)>();
                byName[sig] = (kind, a.Sequence, refTable);
            }

            if (!sigCounts.TryGetValue(a.Name, out var counts)) sigCounts[a.Name] = counts = new Dictionary<string, int>();
            counts[sig] = counts.GetValueOrDefault(sig) + 1;
        }

        foreach (var tableDef in defs.TableDefinitions)
        {
            foreach (var a in tableDef.ExpandedAttributes) Consider(a);
            foreach (var sub in tableDef.Subtables)
                foreach (var a in sub.ExpandedAttributes) Consider(a);
        }

        var jobj = new JObject();
        int droppedPlainMajority = 0;
        foreach (var kv in sigCounts.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            // Majority vote by occurrence count: a name that's mostly plain with one stray typed outlier
            // elsewhere in the schema should still be dropped as plain, but a name that's mostly typed with
            // one stray plain outlier (e.g. "icon": 20 icon vs. 1 plain) should keep its majority typing --
            // taking the winning signature outright (rather than dropping on ANY disagreement) fixes that.
            var winner = kv.Value.OrderByDescending(s => s.Value).First().Key;
            if (winner == "plain") { droppedPlainMajority++; continue; }
            var (kind, seq, refTable) = payload[kv.Key][winner];
            var entry = new JObject { ["kind"] = kind };
            if (seq.Count > 0) entry["options"] = new JArray(seq);
            if (refTable != null) entry["refTable"] = refTable;
            jobj[kv.Key] = entry;
        }
        Console.WriteLine($"Dropped {droppedPlainMajority} attribute names whose majority typing across the schema is plain text.");

        File.WriteAllText(outputJsonPath, jobj.ToString(Newtonsoft.Json.Formatting.Indented));
        Console.WriteLine($"Wrote {jobj.Count} field-type entries to {outputJsonPath}");
        return 0;
    }

    // Table-scoped companion to DumpFieldTypes: that one flattens every attribute across all 287 schema
    // files into one by-name lookup (majority-vote typing when a name means different things on different
    // tables), which is ambiguous by construction -- findings/table-relationship-graph.md measured 7 real
    // name collisions this causes for ref-typed fields alone. This walks the exact same schema but keeps
    // each table's own attributes under that table's own name, and also inverts every ref/tref/icon edge
    // into a reverse index (schema table -> every {sourceTable, attr} that references it), which doesn't
    // exist anywhere in this project yet and is what a "Referenced by" panel needs.
    static int DumpSchemaGraph(string defsPath, string outputJsonPath)
    {
        var defs = DatafileDefinition.Load(defsPath);
        var tables = new JObject();
        var reverseRefs = new Dictionary<string, List<(string sourceTable, string attr, int repeat, bool required)>>();
        int collisionsSkipped = 0;

        JObject BuildTableObj(string tableName, IEnumerable<AttributeDefinition> attrs)
        {
            var tableObj = new JObject();
            foreach (var a in attrs)
            {
                string kind = a.Type switch
                {
                    AttributeType.TSeq or AttributeType.TSeq16 or AttributeType.TProp_seq or AttributeType.TProp_field => "enum",
                    AttributeType.TRef or AttributeType.TTRef => "ref",
                    AttributeType.TIcon => "icon",
                    _ => null
                };
                if (kind == null) continue;

                var entry = new JObject { ["kind"] = kind };
                if (kind == "enum" && a.Sequence.Count > 0) entry["options"] = new JArray(a.Sequence);
                string refTable = null;
                if ((kind == "ref" || kind == "icon") && a.ReferedTable != 0 && defs.TryGetValue((int)a.ReferedTable, out var target))
                    refTable = target.Name;
                if (refTable != null) entry["refTable"] = refTable;
                if (a.Repeat > 1) entry["repeat"] = a.Repeat;
                if (a.IsRequired) entry["required"] = true;
                tableObj[a.Name] = entry;

                if (refTable != null)
                {
                    if (!reverseRefs.TryGetValue(refTable, out var list)) reverseRefs[refTable] = list = new();
                    list.Add((tableName, a.Name, a.Repeat, a.IsRequired));
                }
            }
            return tableObj;
        }

        // Pass 1: every BASE table first, unconditionally -- base table names are the ones Task 2 onward
        // look up directly (Families dict keys, npc/faction/effect entity names), so they must never be
        // silently overwritten by an unrelated subtable that happens to share the same name. Confirmed via
        // task review that base table names are unique among themselves (287 distinct schema files).
        foreach (var tableDef in defs.TableDefinitions)
            tables[tableDef.Name] = BuildTableObj(tableDef.Name, tableDef.ExpandedAttributes);

        // Pass 2: every SUBTABLE, but only if its name doesn't already exist -- confirmed via task review
        // that subtable names are only guaranteed unique WITHIN their own parent table, not globally: 29
        // subtable names recur across different parents, and 19 collide with a real base table's own name
        // (5 of which -- faction, faction-level, craft, social, emoticon -- were actually being destroyed by
        // iteration order before this fix). Skipping (not overwriting) an already-claimed name, and
        // counting/logging every skip, mirrors DumpFieldTypes's own existing "count and log what's dropped"
        // precedent for its by-name attribute collisions.
        foreach (var tableDef in defs.TableDefinitions)
        {
            foreach (var sub in tableDef.Subtables)
            {
                if (tables.ContainsKey(sub.Name)) { collisionsSkipped++; continue; }
                tables[sub.Name] = BuildTableObj(sub.Name, sub.ExpandedAttributes);
            }
        }

        var reverseObj = new JObject();
        foreach (var kv in reverseRefs.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var arr = new JArray();
            foreach (var r in kv.Value)
                arr.Add(new JObject { ["sourceTable"] = r.sourceTable, ["attr"] = r.attr, ["repeat"] = r.repeat, ["required"] = r.required });
            reverseObj[kv.Key] = arr;
        }

        var root = new JObject { ["tables"] = tables, ["reverseRefs"] = reverseObj };
        File.WriteAllText(outputJsonPath, root.ToString(Newtonsoft.Json.Formatting.Indented));
        Console.WriteLine($"Wrote schema graph: {tables.Count} tables, {reverseRefs.Count} tables with inbound refs. Skipped {collisionsSkipped} subtable name collisions (kept the first table/subtable to claim each name).");
        return 0;
    }

    static void WriteTableXml(string outputDir, TableDefinition tableDef, Table table, DatafileDefinition defs, Dictionary<int, Dictionary<Ref, string>> byRefPerType)
    {
        // Map each record's own SubclassType (baked into its binary header, Record.SubclassType) to the
        // ITableDefinition whose ExpandedAttributes actually describe it -- -1 is the base table itself,
        // anything else must match one of its Subtables by SubclassType. This is the read-side mirror of
        // ReadRecordsFromFile's XML "type=" attribute dispatch, except SubclassType is already on the
        // record, so no attribute needs to be read to know which shape applies.
        var bySubclass = new Dictionary<short, ITableDefinition> { [-1] = tableDef };
        foreach (var sub in tableDef.Subtables) bySubclass[sub.SubclassType] = sub;

        var groups = new Dictionary<short, List<Record>>();
        foreach (var record in table.Records)
        {
            if (!groups.TryGetValue(record.SubclassType, out var list)) groups[record.SubclassType] = list = new List<Record>();
            list.Add(record);
        }

        var tablesDir = Path.Combine(outputDir, "tables");
        if (tableDef.Subtables.Count == 0)
        {
            var path = Path.Combine(tablesDir, tableDef.Name + ".xml");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteRecordsFile(path, tableDef, groups.Values.SelectMany(x => x), defs, byRefPerType);
            return;
        }

        var subDir = Path.Combine(tablesDir, tableDef.Name);
        Directory.CreateDirectory(subDir);

        // A table with subtables defined but genuinely zero records (confirmed 2026-08-22: "skill",
        // "contents-guide", "game-tip" are all zero-record in the real client's own datafile.bin, matching
        // its own `list` output exactly) would otherwise never enter the loop below at all -- no group ever
        // gets populated from an empty table.Records -- so no file, not even an empty one, ever gets
        // written. That silently excludes the table from Build()'s Pass 2 (which requires files.Count > 0
        // to include a table), when it should instead be included as genuinely empty, the same way a
        // subtable-less empty table already is via WriteRecordsFile with a zero-length record list above.
        if (groups.Count == 0)
        {
            WriteRecordsFile(Path.Combine(subDir, $"base_{tableDef.Name}.xml"), tableDef, Enumerable.Empty<Record>(), defs, byRefPerType);
            return;
        }

        foreach (var (subclass, records) in groups)
        {
            if (!bySubclass.TryGetValue(subclass, out var def))
            {
                Console.WriteLine($"WARN: {tableDef.Name} has {records.Count} record(s) with unrecognized SubclassType {subclass} -- skipped");
                continue;
            }
            var fileName = subclass == -1 ? $"base_{tableDef.Name}.xml" : $"{((SubtableDefinition)def).Name}.xml";
            WriteRecordsFile(Path.Combine(subDir, fileName), def, records, defs, byRefPerType);
        }
    }

    static void WriteRecordsFile(string path, ITableDefinition def, IEnumerable<Record> records, DatafileDefinition defs, Dictionary<int, Dictionary<Ref, string>> byRefPerType)
    {
        using var writer = new StreamWriter(path, false, Encoding.Unicode);
        writer.Write("<?xml version=\"1.0\" encoding=\"utf-16\"?>\r\n<table>\r\n");
        foreach (var record in records)
        {
            writer.Write("    <record");
            foreach (var attrDef in def.ExpandedAttributes)
            {
                var value = FormatAttributeValue(record, attrDef, defs, byRefPerType);
                if (value == null) continue;
                writer.Write($" {attrDef.Name}=\"{XmlEscape(value)}\"");
            }
            writer.Write(" />\r\n");
        }
        writer.Write("</table>");
    }

    static string XmlEscape(string s) => s
        .Replace("&", "&amp;")
        .Replace("<", "&lt;")
        .Replace(">", "&gt;")
        .Replace("\"", "&quot;");

    // Returns null when the field is at its schema default (so it's omitted from output, matching how a
    // missing XML attribute is treated as "use default" everywhere in ReadRecordsFromFile/RecordBuilder).
    static string FormatAttributeValue(Record record, AttributeDefinition attrDef, DatafileDefinition defs, Dictionary<int, Dictionary<Ref, string>> byRefPerType)
    {
        var d = attrDef.AttributeDefaultValues;
        switch (attrDef.Type)
        {
            case BnsBinTool.Core.Definitions.AttributeType.TInt8:
            {
                var v = record.Get<sbyte>(attrDef.Offset);
                return v == d.DByte ? null : v.ToString();
            }
            case BnsBinTool.Core.Definitions.AttributeType.TDistance:
            case BnsBinTool.Core.Definitions.AttributeType.TSub:
            case BnsBinTool.Core.Definitions.AttributeType.TAngle:
            case BnsBinTool.Core.Definitions.AttributeType.TInt16:
            {
                var v = record.Get<short>(attrDef.Offset);
                return v == d.DShort ? null : v.ToString();
            }
            case BnsBinTool.Core.Definitions.AttributeType.TMsec:
            case BnsBinTool.Core.Definitions.AttributeType.TInt32:
            {
                var v = record.Get<int>(attrDef.Offset);
                return v == d.DInt ? null : v.ToString();
            }
            case BnsBinTool.Core.Definitions.AttributeType.TTime64:
            case BnsBinTool.Core.Definitions.AttributeType.TInt64:
            {
                var v = record.Get<long>(attrDef.Offset);
                return v == d.DLong ? null : v.ToString();
            }
            case BnsBinTool.Core.Definitions.AttributeType.TFloat32:
            {
                var v = record.Get<float>(attrDef.Offset);
                return v == d.DFloat ? null : v.ToString(CultureInfo.InvariantCulture);
            }
            case BnsBinTool.Core.Definitions.AttributeType.TBool:
                return (record.Data[attrDef.Offset] != 0) == d.DBool ? null : (record.Data[attrDef.Offset] != 0 ? "y" : "n");
            case BnsBinTool.Core.Definitions.AttributeType.TString:
            {
                var v = record.StringLookup.GetString(record.Get<int>(attrDef.Offset));
                return v == d.DString ? null : v;
            }
            case BnsBinTool.Core.Definitions.AttributeType.TSeq:
            case BnsBinTool.Core.Definitions.AttributeType.TProp_seq:
            {
                var idx = record.Get<sbyte>(attrDef.Offset);
                if (idx < 0 || idx >= attrDef.Sequence.Count) return null;
                var v = attrDef.Sequence[idx];
                return v == d.DSeq ? null : v;
            }
            case BnsBinTool.Core.Definitions.AttributeType.TSeq16:
            case BnsBinTool.Core.Definitions.AttributeType.TProp_field:
            {
                var idx = record.Get<short>(attrDef.Offset);
                if (idx < 0 || idx >= attrDef.Sequence.Count) return null;
                var v = attrDef.Sequence[idx];
                return v == d.DSeq ? null : v;
            }
            case BnsBinTool.Core.Definitions.AttributeType.TRef:
            {
                var r = record.Get<Ref>(attrDef.Offset);
                if (r.Equals(d.DRef)) return null;
                if (byRefPerType.TryGetValue(attrDef.ReferedTable, out var map) && map.TryGetValue(r, out var alias))
                    return alias;
                return $"{r.Id}:{r.Variant}";
            }
            case BnsBinTool.Core.Definitions.AttributeType.TTRef:
            {
                var tr = record.Get<TRef>(attrDef.Offset);
                var trDefault = d.DTRef;
                if (tr.Table == trDefault.Table && tr.Id == trDefault.Id && tr.Variant == trDefault.Variant) return null;
                // Table=0 (or any other number matching no real schema table) shows up on some records in
                // the real client's own datafile.bin with nonzero Id/Variant -- not the all-zero default,
                // but also not a resolvable reference. Confirmed 2026-08-22: emitting a "0:id:variant"
                // fallback here produced a string this same builder's own SetTRef can't parse back
                // (`_definitions["0"]` throws, since "0" is never a valid table name), crashing the very
                // next build. Omitting the attribute is the only round-trippable choice for a reference
                // this tool has no way to make sense of.
                if (!defs.TryGetValue(tr.Table, out var targetDef)) return null;
                var r = new Ref(tr.Id, tr.Variant);
                if (byRefPerType.TryGetValue(tr.Table, out var map) && map.TryGetValue(r, out var alias))
                    return $"{targetDef.OriginalName}:{alias}";
                return $"{targetDef.OriginalName}:{tr.Id}:{tr.Variant}";
            }
            case BnsBinTool.Core.Definitions.AttributeType.TIcon:
            {
                var ic = record.Get<IconRef>(attrDef.Offset);
                var icDefault = d.DIconRef;
                if (ic.IconTextureRecordId == icDefault.IconTextureRecordId && ic.IconTextureVariantId == icDefault.IconTextureVariantId && ic._unk_i32_0 == icDefault._unk_i32_0) return null;
                var r = new Ref(ic.IconTextureRecordId, ic.IconTextureVariantId);
                var aliasOrNum = byRefPerType.TryGetValue(defs.IconTextureTableId, out var map2) && map2.TryGetValue(r, out var alias2)
                    ? alias2
                    : $"{r.Id}:{r.Variant}";
                return $"{aliasOrNum}:{ic._unk_i32_0}";
            }
            case BnsBinTool.Core.Definitions.AttributeType.TVector32:
            {
                var v = record.Get<Vector32>(attrDef.Offset);
                return v.Equals(d.DVector32) ? null : $"{v.X},{v.Y},{v.Z}";
            }
            case BnsBinTool.Core.Definitions.AttributeType.TVelocity:
            {
                var v = record.Get<ushort>(attrDef.Offset);
                return v == d.DVelocity ? null : v.ToString();
            }
            case BnsBinTool.Core.Definitions.AttributeType.TIColor:
            {
                var v = record.Get<IColor>(attrDef.Offset);
                return v.Equals(d.DIColor) ? null : $"{v.R},{v.G},{v.B}";
            }
            case BnsBinTool.Core.Definitions.AttributeType.TBox:
            {
                var v = record.Get<Box>(attrDef.Offset);
                return v.Equals(d.DBox) ? null : $"{v.X1},{v.Y1},{v.Z1},{v.X2},{v.Y2},{v.Z2}";
            }
            case BnsBinTool.Core.Definitions.AttributeType.TNative:
            {
                var n = record.Get<Native>(attrDef.Offset);
                if (n.StringSize == 0) return null;
                return record.StringLookup.Data.GetNStringUTF16(n.Offset);
            }
            case BnsBinTool.Core.Definitions.AttributeType.TScript_obj:
                return null;
            default:
                return null;
        }
    }

    // Diagnostic: walk the alias/name-table trie exactly the way NameTable.Rebuilder built it, to test
    // whether a "prefix:alias" string actually resolves -- something never previously tested directly (only
    // the trie's header-reported size/count had been checked). Mirrors Rebuilder.Add's own matching rule: a
    // node's children are keyed by variable-length string segments (post-Optimize merging), so at each
    // level we must find whichever child string is a PREFIX of the remaining query, not assume fixed
    // per-separator chunks.
    static int Lookup(string datafilePath, string localfilePath, string query)
    {
        var datafile = Datafile.ReadFromFile(datafilePath, lazy: false);
        var nameTable = datafile.NameTable;
        if (nameTable == null)
        {
            Console.WriteLine("datafile.bin has no NameTable loaded (unexpected).");
            return 1;
        }

        Console.WriteLine($"NameTable: {nameTable.Entries.Count} entries, root Begin={nameTable.RootEntry.Begin} End={nameTable.RootEntry.End}");

        var remaining = query.ToLowerInvariant();
        uint begin = nameTable.RootEntry.Begin;
        uint end = nameTable.RootEntry.End;
        var path = new List<string>();

        while (true)
        {
            if ((begin & 1) == 1)
            {
                if (remaining.Length > 0)
                {
                    Console.WriteLine($"NOT FOUND: hit a value node with unconsumed remainder '{remaining}' (path so far: {string.Join("", path)})");
                    return 1;
                }
                var v = (begin | ((ulong)end << 32)) >> 1;
                var r = Ref.From(v);
                Console.WriteLine($"FOUND: {query} -> Ref(Id={r.Id}, Variant={r.Variant})  [path: {string.Join("", path)}]");
                return 0;
            }

            var childStart = (int)(begin >> 1);
            var childEnd = (int)end;
            if (childStart < 0 || childEnd >= nameTable.Entries.Count || childStart > childEnd)
            {
                Console.WriteLine($"NOT FOUND: invalid child range [{childStart}..{childEnd}] (table has {nameTable.Entries.Count} entries) at path '{string.Join("", path)}'");
                return 1;
            }

            NameTableEntry match = null;
            for (var i = childStart; i <= childEnd; i++)
            {
                var e = nameTable.Entries[i];
                if (!string.IsNullOrEmpty(e.String) && remaining.StartsWith(e.String, StringComparison.Ordinal))
                {
                    match = e;
                    break;
                }
            }

            if (match == null)
            {
                Console.WriteLine($"NOT FOUND: no child of {childEnd - childStart + 1} matches remaining '{remaining}' at path '{string.Join("", path)}'");
                Console.WriteLine("Candidates at this level: " + string.Join(", ", Enumerable.Range(childStart, childEnd - childStart + 1).Take(20).Select(i => $"'{nameTable.Entries[i].String}'")));
                return 1;
            }

            path.Add(match.String);
            remaining = remaining[match.String.Length..];
            begin = match.Begin;
            end = match.End;
        }
    }
}
