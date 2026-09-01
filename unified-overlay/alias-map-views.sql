-- Alias->id maps for distributed tables, used by writeback-targeted.rb ref translation
-- (stance effect refs live across ~115 server_effectdata_* tables; fielditem filter refs
-- across the client_filter_* family). Regenerate when the source tables are re-imported.
DROP VIEW IF EXISTS v_effect_alias;
CREATE VIEW v_effect_alias AS
SELECT id, alias FROM "server_effectdata_assassin"
UNION ALL
SELECT id, alias FROM "server_effectdata_blademaster"
UNION ALL
SELECT id, alias FROM "server_effectdata_common"
UNION ALL
SELECT id, alias FROM "server_effectdata_destroyer"
UNION ALL
SELECT id, alias FROM "server_effectdata_forcemaster"
UNION ALL
SELECT id, alias FROM "server_effectdata_gadget"
UNION ALL
SELECT id, alias FROM "server_effectdata_item"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_as"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_bm"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_de"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_fm"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_kf"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_sf"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_su"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_sw"
UNION ALL
SELECT id, alias FROM "server_effectdata_itemskill_wl"
UNION ALL
SELECT id, alias FROM "server_effectdata_kungfufighter"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_beopgiplant"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_buyudong"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_cheonsangbunji"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_eastchunggakjibua"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_eastchunggakjibub"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_event"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_heasangmudom"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_heukryonggyo"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_hookcanyon"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_islandofoutlaws"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_jukpaewangraid"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_labyrinth"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_palaceofsnow"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_raid"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_secrethall"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_soulnpc"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_southchunggakjibu"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_templeofstorm"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_treevill"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_vortextemple"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_wavesofnightmare"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_windplainofnight"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc2_yeticave"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_assassin"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_blademaster"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_common"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_destroyer"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_forcemaster"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_kungfufighter"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_shooter"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_summoner"
UNION ALL
SELECT id, alias FROM "server_effectdata_npc_warlock"
UNION ALL
SELECT id, alias FROM "server_effectdata_quest"
UNION ALL
SELECT id, alias FROM "server_effectdata_soulfighter"
UNION ALL
SELECT id, alias FROM "server_effectdata_stat"
UNION ALL
SELECT id, alias FROM "server_effectdata_summoner"
UNION ALL
SELECT id, alias FROM "server_effectdata_swordmaster"
UNION ALL
SELECT id, alias FROM "server_effectdata_warlock";
DROP VIEW IF EXISTS v_filter_alias;
CREATE VIEW v_filter_alias AS
SELECT id, alias FROM "client_filter_active_faction"
UNION ALL
SELECT id, alias FROM "client_filter_effect_attribute"
UNION ALL
SELECT id, alias FROM "client_filter_effect_flag"
UNION ALL
SELECT id, alias FROM "client_filter_job"
UNION ALL
SELECT id, alias FROM "client_filter_npc"
UNION ALL
SELECT id, alias FROM "client_filter_party_member"
UNION ALL
SELECT id, alias FROM "client_filter_pc"
UNION ALL
SELECT id, alias FROM "client_filter_prop_flag"
UNION ALL
SELECT id, alias FROM "client_filter_prop_percent"
UNION ALL
SELECT id, alias FROM "client_filter_prop"
UNION ALL
SELECT id, alias FROM "client_filter_race"
UNION ALL
SELECT id, alias FROM "client_filter_sex"
UNION ALL
SELECT id, alias FROM "client_filter_stance"
UNION ALL
SELECT id, alias FROM "client_filter_summoned"
UNION ALL
SELECT id, alias FROM "client_filter_weapon_type";
