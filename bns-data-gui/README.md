# bns-data-gui

A local web app for browsing and editing BnS data, built on top of the already-validated
`bns-xml-loader`/`bns-datafile-builder`/`bnsdat-cli` pipeline (`findings/client-server-data-mapping.md`,
`findings/bin-dat-container-formats.md`).

**Reworked 2026-08-24 around the unified overlay** (`findings/unified-overlay.md`): the primary editing
surface is now the *edit-once* model the overlay exists for. You edit an attribute in one place
(`unified_attr`), click **Write back**, and `scripts/unified-overlay/writeback-targeted.rb` pushes the
new value into **every client and server copy** of that attribute — including the mixed-mode quest/
mission XML files and the zone name-derived tables — in seconds. The old `items_resolved`-based
endpoints (which wrote the client and server tables separately, i.e. the edit-twice trap) were removed.

`Program.cs.v1-backup` is the pre-rework source, kept for reference.

## The UI

Single-page app (vanilla JS, no build step — `wwwroot/index.html` + `app.js` + `styles.css`), dark
theme, hash-routed:

- **Dashboard** (`#/dashboard`) — totals across all 53 families, pending-edit and conflict counts,
  recent edit history, top conflicts.
- **Data** (`#/data/{family}`) — every family from `unified_entity_type` (weapon, accessory, gem,
  costume, grocery, npc, quest, mission, zone, skill3, env, …) with live search, resolved display
  names (`name2` → `client_text`), icon previews, and per-row badges (edited / conflicts /
  present-on). Click a row to open the editor drawer.
- **Search syntax** — plain words fuzzy-match **name / alias / id** (multiple words AND-combine).
  Attribute filters match on `unified_attr`, i.e. against **whichever side owns the value** (client
  or server copy): `price:2500` (or `price=2500`, case-insensitive exact), `name2~dragon`
  (contains), `grade!=Normal`, and numeric comparisons `attack-power-equip-min>=10`, `max-hp<50`.
  Space-separate tokens to AND them: `price:5 attack-power-equip-min>=2`. While you type a
  token, the search box autocompletes the family's real attribute names (prefix matches first,
  with per-attribute entity counts) — ↑/↓ + Enter/Tab or click completes it as `attr:` ready
  for the value. A typo'd attribute name still gets a "did you mean" error as a fallback.
- **Entity drawer** — attributes grouped into *Shared (client + server)*, *Client-only (display)* and
  *Server-only (gameplay)*; enum fields render as dropdowns, ref fields get alias autocomplete
  (see "Field types" below), edited values show as pending with a revert button. Conflict rows get
  **Keep server** / **Keep client** buttons that queue the chosen value as a normal pending edit.
- **Conflicts** (`#/conflicts`) — triage view over `unified_conflict`: summary per family/attribute,
  drill-down with both sample values, keep-server/keep-client resolution. Resolved conflicts
  disappear from triage (`resolution IS NULL` filter everywhere) until the next bootstrap
  re-compares the actual tables. The drill-down has "keep server/client for ALL" buttons per
  family+attribute (confirmed bulk decisions -- npc run-speed/walk-speed/radius went this way).
  A banner offers a one-click bulk resolve for conflicts whose
  ONLY difference is letter case (server casing wins) — 68k of the original 82k were exactly that
  (gem `Normal-Box-Grade1` vs `normal-box-grade1`, ...); staging + write-back of that batch runs
  in ~2 minutes via the set-based write-back.
- **History** (`#/history`) — `unified_edit_log` (populated by the `trg_unified_attr_log` trigger):
  every value change with old/new and timestamp.
- **Raw tables** (`#/raw`) — the v1 generic browser/editor over **all** loaded tables (all 702 real
  `D:\server-files` tables + the real client's own `xml.dat`/`local.dat` dump, ~19k tables incl.
  subtables). Powerful but **bypasses the overlay**: a raw-table `PUT` writes the SQLite table
  directly, the overlay never learns about it, and the next overlay write-back of that attribute
  will overwrite it. Prefer the Data view for anything the overlay covers.

Topbar actions:

- **Write back** — runs `writeback-targeted.rb` (see below). The badge shows pending-edit count.
- **Push server** — legacy per-family export into the working copy of `D:\server-files`
  (`scratch/gui-workingtree/server-files`, never the real tree).
- **Rebuild client files** — legacy full client rebuild: exports the whole client table tree, builds
  fresh `datafile.bin`/`localfile.bin`, repacks them into a real deployable `xml.dat`/`local.dat`
  pair (byte-identical round-trip verified). Slow; only needed for changes the overlay can't express.

## The edit cycle (how to actually change a value)

1. Browse Data → family → search → click a row.
2. Edit fields in the drawer (or display Name/Description, which write through to `client_text`).
   Saving stages the edit in `unified_attr` (`edited=1`) — nothing on disk has changed yet.
3. Click **Write back**. The Ruby script (needs `C:\Ruby26-x64\bin\ruby.exe`) pushes every pending
   `unified_attr` value into its owning tables — e.g. `weapon/price` lands in `server_weapondata_live`,
   `server_weapondata_default` **and** `client_item_weapon` in one run — then clears the pending flags.
   Quest/mission edits are delegated to `writeback-quest.rb` (surgical attribute edits inside the raw
   quest XML, byte-exact); zone name-derived tables are handled by their own generator. Typical run:
   seconds (vs a 10-minute full rebuild).
4. Mistake? **Revert** in the drawer (restores the last value from `unified_edit_log`) and write back
   again — verified end-to-end to restore files byte-identically (git-clean + md5).

## One-time setup

```bash
export DOTNET_ROOT="C:/RE/dotnet10sdk"; export PATH="/c/RE/dotnet10sdk:$PATH"

# 1. Build the tools this app shells out to
cd scripts/bns-xml-loader && dotnet build -c Release && cd ../..
cd scripts/bns-datafile-builder && dotnet build -c Release && cd ../..
cd scripts/bnsdat-cli && dotnet build -c Release && cd ../..

# 2. Unpack the REAL installed client's own xml.dat/local.dat (not kfc_extracted) into
#    scratch/gui-workingtree/dat-template/. Everything except datafile.bin/localfile.bin themselves
#    (the loose sibling files) is reused as-is on every "Rebuild client files" run.
bnsdatcli=scripts/bnsdat-cli/bin/Release/net10.0/bnsdat-cli.exe
client="D:\ClientFiles\Client\Blade & Soul Rebellion 1.8.1 - Stable\Game\contents\Local\GARENA"
mkdir -p scratch/gui-workingtree/dat-template
cp "$client/data/xml.dat" scratch/gui-workingtree/dat-template/
cp "$client/THAI/data/local.dat" scratch/gui-workingtree/dat-template/
"$bnsdatcli" unpack scratch/gui-workingtree/dat-template/xml.dat
"$bnsdatcli" unpack scratch/gui-workingtree/dat-template/local.dat
rm scratch/gui-workingtree/dat-template/xml.dat scratch/gui-workingtree/dat-template/local.dat

# 3. Dump the real client's own datafile.bin/localfile.bin into readable XML (our builder, not the
#    community bnsxml.exe -- same result minus its separate alias-resolver crash:
#    findings/real-client-data-verification.md).
builder=scripts/bns-datafile-builder/bin/Release/net6.0/bns-datafile-builder.exe
DOTNET_ROLL_FORWARD=LatestMajor "$builder" dump \
  scratch/gui-workingtree/dat-template/xml.dat.files/datafile.bin \
  scratch/gui-workingtree/dat-template/local.dat.files/localfile.bin \
  "scratch/defs-extract/TableDefs_0.0.210.6668_x86 GARENA" \
  scratch/real-client-dump

# 3.5. Field-type metadata (enum options / reference targets) for dropdowns + autocomplete.
DOTNET_ROLL_FORWARD=LatestMajor "$builder" dump-schema-graph \
  "scratch/defs-extract/TableDefs_0.0.210.6668_x86 GARENA" scratch/schema-graph.json

# 4. Load the SQLite dataset (gitignored; ~2.5 GB, ~19k tables) -- server tables, all client
#    tables, the config.dat accessory table:
EXE=scripts/bns-xml-loader/bin/Release/net10.0/bns-xml-loader.exe
DB=scratch/bns-data.sqlite
"$EXE" "$DB" server D:/server-files
"$EXE" "$DB" client scratch/real-client-dump/tables --recursive
"$EXE" "$DB" config "scratch/configdat/config.dat.files/accessorydata_default.xml"

# 5. Bootstrap the unified overlay (unified_entity_type / unified_entity / unified_attr / conflicts)
#    for all ~53 families -- per-family transactional, safe to re-run for individual families:
bash scripts/unified-overlay/run-bootstrap.sh

# 6. Seed the working trees (one-time; MSYS_NO_PATHCONV=1 so robocopy /MIR isn't path-mangled)
MSYS_NO_PATHCONV=1 robocopy "D:\server-files" "scratch\gui-workingtree\server-files" /MIR /NFL /NDL /NJH /NP
MSYS_NO_PATHCONV=1 robocopy "scratch\real-client-dump\tables" "scratch\gui-workingtree\client-tablesroot\tables" /MIR /NFL /NDL /NJH /NP
```

All client-side data is sourced from the **real, currently-installed client's own** `xml.dat`/
`local.dat`/`config.dat` (`D:\ClientFiles\Client\Blade & Soul Rebellion 1.8.1 - Stable\...`), never the
third-party `kfc_extracted` archive — per explicit priority: real server/client data first, reference
archives a distant second. Both working trees are one-time-seeded copies; this tool can never
overwrite the real reference data under `D:\server-files`, the real client install, or
`D:\Random_maybe_useful\kfc_extracted`.

## Running

```bash
export DOTNET_ROOT="C:/RE/dotnet10sdk"; export PATH="/c/RE/dotnet10sdk:$PATH"
cd scripts/bns-data-gui && dotnet run
```

Open `http://localhost:5212` (port from `launchSettings.json`; override with `--urls`).

## Field types: dropdowns and reference autocomplete

The entity drawer and the raw-table editor render a plain text `<input>` only when the schema says
nothing more about a field. When it does:

- **Enum-typed fields** (`seq`/`seq16`/`prop_seq`/`prop_field` in the TableDefs schema, e.g.
  `weapon-type`, `equip-type`, `ability`) render a `<select>` with the literal option list. If the
  row's current value isn't in the list it's inserted as an extra selected option rather than
  silently discarded.
- **Reference-typed fields** (`ref`/`tref` with a resolvable target table, e.g. `brand` &rarr;
  `item-brand`) render a text `<input>` with `<datalist>` autocomplete from
  `GET /api/ref-options/{refTable}` — still free text (the field stores an alias string, not a
  numeric id).
- **Icon-typed fields** store a literal icon-asset name and render a small live preview via
  `GET /api/icon?name=...` — shells out to `umodel_64.exe` against the one shared icon-atlas package
  most item-slot icons live in (`findings/icon-asset-extraction.md`), caches PNGs under
  `scratch/gui-workingtree/icon-cache/`, returns 404 (no broken-image icon) on a miss.

The metadata comes from `bns-datafile-builder dump-schema-graph` (setup step 3.5): a table-scoped
schema where every attribute is resolved within its own table (fixing a real 7-name ref-collision
measured in `findings/table-relationship-graph.md`), plus `reverseRefs` — an inverted index of every
ref/tref/icon edge powering the "Referenced by" panel (`GET /api/related`). A schema table can span
several SQLite tables (`item` spans the 5 item families), so ref endpoints fuzzy-match schema names
against real table names.

## Creating brand-new items

The drawer's **"Duplicate as new item…"** action prompts for a display name/description, then clones
the viewed item's entire row (server + client + fresh `client_text` entries) into a brand-new id
(`MAX(id)+1` unless overridden). The clone is schema-valid by construction — every field the original
had, copied verbatim, including internal metadata (`_attr_order`) that a hand-built blank-form row
would risk getting wrong (`findings/new-item-creation.md`: a row with no `_attr_order` silently
exports as an empty, all-fields-discarded record). Note this is a *raw-table* clone (legacy path) —
it does not stage through the overlay; write-back of that item's attributes works normally afterward.

## API surface

Unified overlay (primary):
- `GET /api/overview` — all families with entity/pending/conflict counts (sidebar + dashboard)
- `GET /api/entities?type=&search=&present=&offset=&limit=` — family browse with resolved names,
  icons, pending/conflict badges. `search` accepts plain terms (fuzzy name/alias/id) plus
  `attr<op>value` filters (`:`/`=` exact, `~` contains, `!=`, `>` `>=` `<` `<=` numeric) —
  see "Search syntax" above; unknown attrs get a 400 with suggestions
- `GET /api/entity?type=&key=` — one entity: grouped attrs, field types, owner tables, conflicts
- `PUT /api/entity/{type}` — stage edits; body `{"keyJson": "{\"id\":\"1000\",\"level\":\"1\"}",
  "edits": {"price": "2500"}}` (camelCase — minimal-API JSON binding is case-sensitive)
- `PUT /api/text` — edit a `client_text` display string by alias
- `POST /api/writeback` — run `writeback-targeted.rb`; returns pending count and script output
- `GET /api/conflict-summary`, `GET /api/conflicts?type=&attr=&offset=&limit=` — triage views
- `POST /api/conflict-resolve` — body `{"entityType","keyJson","attr","keep":"server"|"client"}`
- `GET /api/edithistory?limit=` — audit log
- `POST /api/edit-revert` — restore last value from the log (404 "no history" for attrs that never
  existed before your edit — there is nothing to revert *to*)

Item pipelines (kept from v1):
- `POST /api/items/{family}/duplicate` — clone-as-new-item (see above)
- `POST /api/save-server/{family}` — export one item family's server table to the working tree
- `POST /api/build-client` — full client rebuild (see topbar actions)

Generic raw tables (any loaded table; bypass the overlay — see the caveat above):
- `GET /api/tables?search=` — table names (skips COUNT(*) over huge result sets)
- `GET /api/tables/{table}/rows?search=&offset=&limit=`, `GET`/`PUT /api/tables/{table}/rows/{row}`
- `POST /api/tables/{table}/clone-row`, `POST /api/tables/{table}/export`
- `GET /api/field-types/{table}`, `GET /api/ref-options/{refTable}?q=&limit=`,
  `GET /api/resolve-ref?refTable=&alias=`, `GET /api/related?schemaTable=&alias=`,
  `GET /api/ref-template/{refTable}`, `GET /api/icon?name=`

## Notes

- `bns-datafile-builder` targets `net6.0` but only the .NET 10 runtime is installed here — launched
  with `DOTNET_ROLL_FORWARD=LatestMajor`.
- Every `PUT` endpoint validates submitted field names against the real table's `PRAGMA table_info`
  (or the known overlay attr set) before building SQL — identifiers can't be parameterized.
- `_row`/`_attr_order`/`_close_space` (loader round-trip metadata) are never exposed as editable.
- **Export preserves subdirectory structure** — export paths are computed relative to the known
  source root and re-joined onto the working tree; exporting by basename alone would silently target
  the wrong flat path for every nested table (`item\weapon.xml`, …).
- JSON request bodies must use camelCase keys (`keyJson`, `entityType`) — ASP.NET minimal-API binding
  with `PropertyName`-case records is case-sensitive by default and a snake_case body binds to null
  without erroring, which then surfaces as a confusing 500 from the SQLite layer.
