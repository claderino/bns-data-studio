-- Convenience views over the unified overlay. Run after any bootstrap:
--   bns-xml-loader script <db> scripts/unified-overlay/overlay-views.sql
CREATE VIEW IF NOT EXISTS v_conflict_summary AS
SELECT entity_type, attr, count(*) AS conflicts,
       min(server_value) AS sample_server, min(client_value) AS sample_client
FROM unified_conflict WHERE resolution IS NULL GROUP BY entity_type, attr;
