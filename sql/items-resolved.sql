-- Builds items_resolved: one row per item, across every item family, with real display names.
-- Join algorithm (see findings/client-server-data-mapping.md "Practical algorithm"):
--   1. Start from the server's *_live table (or the only variant, for families with no _live/_default
--      split) -- this is the authoritative "what actually works on this deployment" ID list.
--   2. Join to the client's fuller item table (config.dat's copy preferred where one exists and matches
--      the server exactly, e.g. accessory) to pick up name2/description2 (display-name pointers the
--      server's own copy strips out).
--   3. Resolve name2/description2 against client_text (the dumped localfile.bin) to get the real,
--      human-readable name/description.
--
-- IMPORTANT: `id` alone is NOT a unique key in these item tables -- items have multiple "level"
-- (enchant/upgrade-stage) rows sharing one base id, each with its own alias/name2 (e.g. id=80561 has
-- 10 rows, level 1-10, aliases Event_Accessory_Belt_0001_101..110). Every join below is on (id, level)
-- together; joining on id alone silently fans out into a cross product of every level combination on
-- both sides (caught and fixed during this project's first run -- see items-resolved's row counts in
-- findings/client-server-data-mapping.md for the before/after).
--
-- Run with: bns-xml-loader script <db> scripts/sql/items-resolved.sql

CREATE INDEX IF NOT EXISTS idx_client_text_alias ON client_text(alias);

DROP TABLE IF EXISTS items_resolved;

-- `icon` is added here (2026-08-23) purely for display in bns-data-gui's list views -- it's a client-only
-- column (never exists on the server *_live tables, which strip cosmetic-only fields the same way they
-- strip name2/description2), so it has to come from the same client/config join already used for
-- name/description, not from `s`. This is *why* the Items tab never showed any icons before this fix: the
-- item detail endpoint only ever read from the server table's own columns.
CREATE TABLE items_resolved AS
SELECT 'weapon' AS item_family, s.id AS id, s.level AS level, s.alias AS alias,
       c.price AS price, c."item-grade" AS item_grade,
       tn.text AS name, td.text AS description, c.icon AS icon
FROM server_weapondata_live s
LEFT JOIN client_weapon c ON c.id = s.id AND c.level = s.level
LEFT JOIN client_text tn ON tn.alias = c.name2
LEFT JOIN client_text td ON td.alias = c.description2

UNION ALL

SELECT 'accessory', s.id, s.level, s.alias,
       COALESCE(cc.price, c.price), COALESCE(cc."item-grade", c."item-grade"),
       tn.text, td.text, COALESCE(cc.icon, c.icon)
FROM server_accessorydata_live s
LEFT JOIN config_accessorydata_default cc ON cc.id = s.id AND cc.level = s.level
LEFT JOIN client_accessory c ON c.id = s.id AND c.level = s.level
LEFT JOIN client_text tn ON tn.alias = COALESCE(cc.name2, c.name2)
LEFT JOIN client_text td ON td.alias = COALESCE(cc.description2, c.description2)

UNION ALL

SELECT 'gem', s.id, s.level, s.alias, c.price, c."item-grade", tn.text, td.text, c.icon
FROM server_gemdata_default s
LEFT JOIN client_gem c ON c.id = s.id AND c.level = s.level
LEFT JOIN client_text tn ON tn.alias = c.name2
LEFT JOIN client_text td ON td.alias = c.description2

UNION ALL

SELECT 'costume', s.id, s.level, s.alias, c.price, c."item-grade", tn.text, td.text, c.icon
FROM server_costumedata_live s
LEFT JOIN client_costume c ON c.id = s.id AND c.level = s.level
LEFT JOIN client_text tn ON tn.alias = c.name2
LEFT JOIN client_text td ON td.alias = c.description2

UNION ALL

SELECT 'grocery', s.id, s.level, s.alias, c.price, c."item-grade", tn.text, td.text, c.icon
FROM server_grocerydata_live s
LEFT JOIN client_grocery c ON c.id = s.id AND c.level = s.level
LEFT JOIN client_text tn ON tn.alias = c.name2
LEFT JOIN client_text td ON td.alias = c.description2
;

CREATE INDEX idx_items_resolved_id ON items_resolved(item_family, id, level);
