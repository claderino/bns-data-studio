/* BnS Data Studio — unified overlay frontend (vanilla JS SPA) */
"use strict";

const API = {
  async get(path) {
    const r = await fetch(path);
    if (!r.ok) throw new Error((await r.json().catch(() => ({}))).error || r.statusText);
    return r.json();
  },
  async send(method, path, body) {
    const r = await fetch(path, {
      method, headers: { "Content-Type": "application/json" },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    const data = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(data.error || r.statusText);
    return data;
  },
};

const state = {
  overview: null,          // /api/overview result
  family: null,            // selected entity_type
  search: "",
  presentFilter: "",
  page: 0,
  entities: null,          // current list result
  entity: null,            // current detail (drawer)
  edits: {},               // staged edits in the drawer: attr -> value
  view: "dashboard",
  conflictFilter: null,    // {type, attr}
};

const FAMILY_GROUPS = [
  ["Items", ["weapon", "accessory", "gem", "costume", "grocery"]],
  ["Combat & Skills", ["skill3", "pcskill3", "stance", "skilldashattribute3", "skillresultcontroll3", "skilltargetfilter3", "skillattributerule", "soulmask"]],
  ["Quests", ["quest", "quest_mission", "questreward"]],
  ["Creatures", ["npc", "bossnpc", "summoned", "summonedpreset"]],
  ["Zones & World", ["zone", "zone-area", "zone-basecamp", "zone-campfire", "zoneenv2spawn", "zoneconvoy", "fielditem", "teleport", "dungeon", "cave", "cave2", "campfire"]],
  ["Economy", ["store", "store2", "itemexchange", "itemgrowth", "itemtransformrecipe", "itemusablerelation", "randomstore", "reward", "rankingreward", "rankingrewardgroup"]],
  ["Progression", ["achievement", "pc", "level", "partymatch", "faction", "gradebenefits"]],
  ["Other", []], // filled dynamically with the rest
];

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
const $ = (sel) => document.querySelector(sel);

function toast(title, body = "", kind = "ok", ms = 4200) {
  const el = document.createElement("div");
  el.className = `toast ${kind}`;
  el.innerHTML = `<div class="t-title">${esc(title)}</div>${body ? `<div class="t-body">${esc(body)}</div>` : ""}`;
  $("#toasts").appendChild(el);
  setTimeout(() => el.remove(), ms);
}

/* ---------------- routing ---------------- */
function nav(view, arg) { location.hash = arg ? `#/${view}/${encodeURIComponent(arg)}` : `#/${view}`; }

async function route() {
  const parts = location.hash.replace(/^#\//, "").split("/").map(decodeURIComponent);
  const view = parts[0] || "dashboard";
  state.view = view;
  document.querySelectorAll(".topnav a").forEach((a) => a.classList.toggle("active", a.dataset.nav === view));
  if (view === "data") {
    if (parts[1] && parts[1] !== state.family) { state.family = parts[1]; state.page = 0; state.entities = null; }
    if (!state.family && state.overview?.families?.length) { state.family = state.overview.families[0].entity_type; }
    await renderDataView();
  } else if (view === "conflicts") { await renderConflictsView(); }
  else if (view === "history") { await renderHistoryView(); }
  else if (view === "tables") { renderTablesView(); }
  else if (view === "platform") { await renderPlatformView(); }
  else { await renderDashboardView(); }
}
window.addEventListener("hashchange", route);

/* ---------------- overview / sidebar ---------------- */
async function refreshOverview() {
  state.overview = await API.get("/api/overview");
  renderSidebar();
  const pending = state.overview.totalPending;
  $("#wb-pending-count").textContent = pending;
  $("#wb-pending-count").hidden = pending === 0;
  $("#wb-pending-dot").hidden = pending === 0;
  const cf = state.overview.totalConflicts;
  const cb = $("#nav-conflicts-badge");
  cb.textContent = cf > 999 ? "999+" : cf;
  cb.hidden = cf === 0;
}

function renderSidebar() {
  const fams = state.overview?.families || [];
  const q = ($("#family-filter")?.value || "").toLowerCase();
  const byName = Object.fromEntries(fams.map((f) => [f.entity_type, f]));
  const listed = new Set();
  let html = "";
  for (const [group, names] of FAMILY_GROUPS) {
    const members = [];
    for (const n of names) if (byName[n]) { members.push(byName[n]); listed.add(n); }
    const extras = group === "Other" ? fams.filter((f) => !listed.has(f.entity_type)) : [];
    const all = [...members, ...extras].filter((f) => !q || f.entity_type.includes(q));
    if (!all.length) continue;
    html += `<div class="family-group">${esc(group)}</div>`;
    for (const f of all) {
      const active = state.family === f.entity_type && state.view === "data" ? " active" : "";
      html += `<div class="family-item${active}" onclick="nav('data','${esc(f.entity_type)}')">
        <span>${esc(f.entity_type)}</span>
        <span><span class="cnt">${f.entities.toLocaleString()}</span>${f.pending ? `<span class="pend">${f.pending}</span>` : ""}</span>
      </div>`;
    }
  }
  $("#family-list").innerHTML = html || `<div class="empty" style="padding:20px">no match</div>`;
}

/* ---------------- dashboard ---------------- */
async function renderDashboardView() {
  const o = state.overview || (await refreshOverview(), state.overview);
  const hist = await API.get("/api/edithistory?limit=8");
  const topConf = (await API.get("/api/conflict-summary")).slice(0, 6);
  const bs = await API.get("/api/client-build-status").catch(() => null);
  const sd = await API.get("/api/server-deploy-status").catch(() => null);
  $("#main").innerHTML = `
    <h2 style="margin:0 0 18px">Dashboard</h2>
    <div class="stat-grid">
      <div class="stat-card"><div class="val">${o.families.length}</div><div class="lbl">Entity families</div></div>
      <div class="stat-card"><div class="val">${o.totalEntities.toLocaleString()}</div><div class="lbl">Joined entities</div></div>
      <div class="stat-card"><div class="val" style="color:${o.totalPending ? "var(--amber)" : "var(--green)"}">${o.totalPending.toLocaleString()}</div><div class="lbl">Pending edits</div></div>
      <div class="stat-card"><div class="val" style="color:var(--amber)">${o.totalConflicts.toLocaleString()}</div><div class="lbl">Client / server conflicts</div></div>
    </div>
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:16px">
      <div class="card">
        <div class="card-head">Recent edits
          <button class="btn btn-sm" onclick="nav('history')">View all</button></div>
        <table class="grid"><tbody>
          ${hist.length ? hist.map((h) => `<tr onclick="openEntity('${esc(h.entity_type)}','${esc(h.key_json)}')">
            <td class="dim" style="width:110px">${esc(h.entity_type)}</td>
            <td class="mono truncate">${esc(h.attr)}</td>
            <td class="mono truncate dim">${esc(h.old_value ?? "")} → ${esc(h.new_value ?? "")}</td>
            <td class="faint" style="width:80px">${esc(h.at)}</td></tr>`).join("")
          : `<tr><td class="empty">No edits yet — open the Data tab and fix something.</td></tr>`}
        </tbody></table>
      </div>
      <div class="card">
        <div class="card-head">Top conflict attributes
          <button class="btn btn-sm" onclick="nav('conflicts')">Triage</button></div>
        <table class="grid"><tbody>
          ${topConf.map((c) => `<tr onclick="conflictDrill('${esc(c.entity_type)}','${esc(c.attr)}')">
            <td class="dim" style="width:110px">${esc(c.entity_type)}</td>
            <td class="mono truncate">${esc(c.attr)}</td>
            <td style="text-align:right"><span class="badge badge-warn">${c.conflicts.toLocaleString()}</span></td></tr>`).join("")
          || `<tr><td class="empty">No conflicts.</td></tr>`}
        </tbody></table>
      </div>
    </div>
    ${bs ? `
    <div class="card" style="margin-top:16px">
      <div class="card-head">Client build &amp; deploy
        <span>
          <button class="btn btn-sm" onclick="rebuildClient()">Rebuild</button>
          <button class="btn btn-sm btn-primary" onclick="deployClient()">Deploy to game</button>
          ${bs.items.some((i) => i.backupExists) ? `<button class="btn btn-sm" onclick="restoreClientBackup()" title="Put the pre-tooling originals back">Restore backup</button>` : ""}
        </span>
      </div>
      <table class="grid"><tbody>
        ${bs.items.map((i) => `<tr>
          <td class="mono" style="width:90px">${esc(i.name)}</td>
          <td>${i.builtSize ? `${(i.builtSize / 1048576).toFixed(1)} MB · built ${esc(i.builtAt)}` : `<span class="empty">not built yet</span>`}</td>
          <td style="text-align:right">${i.installed
            ? `<span class="badge badge-ok">installed in game</span>`
            : `<span class="badge badge-warn">game folder has a different copy</span>`}</td>
        </tr>`).join("")}
      </tbody></table>
      <div class="faint" style="padding:8px 12px">Deploy installs dat-template's xml.dat + local.dat into the game folder; the first deploy keeps a .zcode-bak of whatever was there.</div>
    </div>` : ""}
    ${sd && sd.ok ? `
    <div class="card" style="margin-top:16px">
      <div class="card-head">Server push &amp; deploy
        <span>
          <button class="btn btn-sm" onclick="openDeploySettings()" title="Configure deploy target paths">⚙ Targets</button>
          <button class="btn btn-sm btn-primary" onclick="deployServer()" title="Refresh the server working tree from the database, then sync every live tree">Export &amp; deploy</button>
        </span>
      </div>
      <table class="grid"><tbody>
        ${sd.targets.map((t) => `<tr>
          <td class="mono" style="width:120px">${esc(t.name)}</td>
          <td class="mono truncate dim" title="${esc(t.path)}">${esc(t.path)}</td>
          <td class="faint" style="width:150px">${t.lastDeployAt ? `deployed ${esc(t.lastDeployAt)} (${(t.lastDeployUpdated ?? 0).toLocaleString()} files)` : "never deployed"}</td>
          <td style="text-align:right;width:150px">${
            !t.exists ? `<span class="badge badge-warn">missing</span>` :
            t.differCount ? `<span class="badge badge-warn" title="${esc((t.differSample || []).join("\n"))}">${t.differCount.toLocaleString()} differ (${esc(t.scan)})</span>` :
            `<span class="badge badge-ok" title="by ${esc(t.scan)} compare">in sync</span>`
          }</td>
          <td style="text-align:right;width:80px">${t.backupExists ? `<button class="btn btn-sm" onclick="restoreServerTarget('${esc(t.name)}')" title="Restore this tree's pre-tooling backup">Restore</button>` : ""}</td>
        </tr>`).join("")}
      </tbody></table>
      <div class="faint" style="padding:8px 12px">Export &amp; deploy refreshes the working tree (${(sd.source.fileCount || 0).toLocaleString()} XMLs) from the database, then overwrites matching files in every live tree (never adds/removes). Projection daemons keep their column subsets via the write-back fan-out. Restart the daemons to pick up changes.</div>
    </div>` : ""}`;
}

/* ---------------- data browser ---------------- */
let dataShellFamily = null; // family the current toolbar shell was built for
let entityReqSeq = 0;       // monotonic: stale fetches resolving late are dropped

async function renderDataView() {
  if (!state.family) {
    dataShellFamily = null;
    $("#main").innerHTML = `<div class="empty"><div class="big">🗂️</div>Pick a family from the sidebar.</div>`;
    return;
  }
  // The toolbar (search input included) is built once per family and never re-rendered while
  // typing -- re-rendering it destroyed the input mid-keystroke and stole focus. Only the
  // count, rows and pager below update (renderEntityRows).
  if (dataShellFamily !== state.family) {
    dataShellFamily = state.family;
    $("#main").innerHTML = `
    <div class="toolbar">
      <h2>${esc(state.family)} <span class="faint" style="font-size:13px;font-weight:400" id="entity-count">&nbsp;</span></h2>
      <div class="search-wrap">
        <input type="search" id="entity-search" placeholder="Search name / alias / id, or attr filters like price:2500 (press /)" value="${esc(state.search)}"
          oninput="onSearchInput(this)" onkeydown="onSearchKey(event)" onblur="attrSuggestBlur()">
        <div id="attr-suggest" class="attr-suggest" hidden></div>
      </div>
      <select onchange="state.presentFilter=this.value;state.page=0;renderEntityRows()">
        <option value="">Both sides</option>
        <option value="both" ${state.presentFilter === "both" ? "selected" : ""}>Present on both</option>
        <option value="server" ${state.presentFilter === "server" ? "selected" : ""}>Server only</option>
      </select>
    </div>
    <div class="search-hint">attr filters: <span class="mono">price:2500</span> &middot; <span class="mono">attack-power&gt;=10</span> &middot; <span class="mono">name2~dragon</span> &middot; <span class="mono">max-hp&lt;50</span> &middot; <span class="mono">grade!=Normal</span> &nbsp;&mdash;&nbsp; space = AND, matches client or server value</div>
    <div class="card">
      <div style="max-height:calc(100vh - 210px);overflow:auto">
      <table class="grid">
        <thead><tr><th class="icon-cell"></th><th>Name</th><th>Alias</th><th>Key</th><th>Status</th></tr></thead>
        <tbody id="entity-rows"><tr><td colspan="5" class="empty">Loading…</td></tr></tbody>
      </table></div>
    </div>
    <div class="pager" id="entity-pager"></div>`;
  }
  renderEntityRows();
  renderSidebar();
}

async function renderEntityRows() {
  const seq = ++entityReqSeq;
  const limit = 100;
  const params = new URLSearchParams({ type: state.family, offset: state.page * limit, limit });
  if (state.search) params.set("search", state.search);
  if (state.presentFilter) params.set("present", state.presentFilter);
  let data;
  try {
    data = await API.get(`/api/entities?${params}`);
  } catch (err) {
    data = { total: 0, entities: [] };
    toast("Search error", err.message, "err");
  }
  if (seq !== entityReqSeq || dataShellFamily !== state.family) return; // superseded by a newer request
  state.entities = data;
  const rows = data.entities;
  const pages = Math.ceil(data.total / limit);
  const f = state.overview?.families.find((x) => x.entity_type === state.family);
  const count = document.getElementById("entity-count");
  if (count) count.textContent = `${data.total.toLocaleString()} entities · key: ${f?.key_cols || ""}`;
  const tb = document.getElementById("entity-rows");
  if (tb) tb.innerHTML = rows.map((e) => `<tr onclick="openEntity('${esc(state.family)}','${esc(e.key_json)}')">
    <td class="icon-cell">${e.icon
      ? `<img loading="lazy" src="/api/icon?name=${encodeURIComponent(e.icon)}" onerror="this.outerHTML='<div class=&quot;icon-ph&quot;>📦</div>'">`
      : `<div class="icon-ph">${familyEmoji(state.family)}</div>`}</td>
    <td class="truncate">${esc(e.name) || `<span class="faint">—</span>`}</td>
    <td class="mono truncate dim">${esc(e.alias || "")}</td>
    <td class="mono truncate faint">${esc(prettyKey(e.key_json))}</td>
    <td>${e.pending ? `<span class="badge badge-warn">edited</span> ` : ""}${e.conflicts ? `<span class="badge badge-red">${e.conflicts} conflict${e.conflicts > 1 ? "s" : ""}</span>` : ""}${e.present_on === "both" ? `<span class="badge badge-dim">both</span>` : `<span class="badge badge-dim">server</span>`}</td>
  </tr>`).join("") || `<tr><td colspan="5" class="empty">No entities match.</td></tr>`;
  const pager = document.getElementById("entity-pager");
  if (pager) pager.innerHTML = `
    <button class="btn btn-sm" ${state.page === 0 ? "disabled" : ""} onclick="state.page--;renderEntityRows()">‹ Prev</button>
    <span>page ${state.page + 1} / ${Math.max(pages, 1)} · ${data.total.toLocaleString()} rows</span>
    <button class="btn btn-sm" ${state.page + 1 >= pages ? "disabled" : ""} onclick="state.page++;renderEntityRows()">Next ›</button>`;
}
let searchTimer;
function debouncedSearch(v) { clearTimeout(searchTimer); searchTimer = setTimeout(() => { state.search = v; state.page = 0; renderEntityRows(); }, 300); }

/* -------- attribute-name autocomplete in the search box --------
   Suggests the family's real attribute names for the token under the caret (only while the token
   has no filter operator yet). Completing inserts "attr:" and leaves the caret ready for the value. */
let sugTimer = null, sugItems = [], sugIndex = -1;
function tokenUnderCaret(el) {
  const c = el.selectionStart ?? el.value.length;
  const start = el.value.lastIndexOf(" ", c - 1) + 1;
  return { start, text: el.value.slice(start, c), end: c };
}
function onSearchInput(el) {
  debouncedSearch(el.value);
  scheduleSuggestions(el);
}
function scheduleSuggestions(el) {
  clearTimeout(sugTimer);
  const { text } = tokenUnderCaret(el);
  if (!text || /[:=~<>!]/.test(text)) { hideAttrSuggest(); return; }
  sugTimer = setTimeout(async () => {
    try {
      const d = await API.get(`/api/entity-attrs?type=${encodeURIComponent(state.family)}&q=${encodeURIComponent(text)}`);
      if (d.attrs.length === 0) { hideAttrSuggest(); return; }
      sugItems = d.attrs; sugIndex = -1;
      const box = document.getElementById("attr-suggest");
      if (!box) return;
      box.innerHTML = sugItems.map((a, i) =>
        `<div class="sug-item" onmousedown="event.preventDefault();pickSuggestion(${i})"><span class="mono">${esc(a.attr)}</span><span class="faint">${a.entities.toLocaleString()} entities</span></div>`).join("");
      box.hidden = false;
    } catch { hideAttrSuggest(); }
  }, 140);
}
function pickSuggestion(i) {
  const el = document.getElementById("entity-search");
  const a = sugItems[i];
  if (!el || !a) return;
  const { start, end } = tokenUnderCaret(el);
  el.value = el.value.slice(0, start) + a.attr + ":" + el.value.slice(end);
  el.focus();
  const pos = start + a.attr.length + 1;
  el.setSelectionRange(pos, pos);
  clearTimeout(searchTimer); // nothing searchable yet -- the value comes next
  hideAttrSuggest();
}
function onSearchKey(e) {
  const box = document.getElementById("attr-suggest");
  if (!box || box.hidden || !sugItems.length) return;
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    e.preventDefault();
    sugIndex = e.key === "ArrowDown" ? Math.min(sugIndex + 1, sugItems.length - 1) : Math.max(sugIndex - 1, 0);
    [...box.children].forEach((c, i) => c.classList.toggle("sel", i === sugIndex));
    box.children[sugIndex]?.scrollIntoView({ block: "nearest" });
  } else if ((e.key === "Enter" || e.key === "Tab") && sugIndex >= 0) {
    e.preventDefault();
    pickSuggestion(sugIndex);
  } else if (e.key === "Escape") {
    e.stopPropagation(); // the document-level Escape closes the drawer; here it just closes this dropdown
    hideAttrSuggest();
  }
}
function attrSuggestBlur() { setTimeout(hideAttrSuggest, 150); } // delay so item mousedown/click still lands
function hideAttrSuggest() {
  const b = document.getElementById("attr-suggest");
  if (b) { b.hidden = true; b.innerHTML = ""; }
  sugItems = []; sugIndex = -1;
}

document.addEventListener("keydown", (e) => {
  if (e.key === "/" && !["INPUT", "SELECT", "TEXTAREA"].includes(document.activeElement.tagName)) {
    e.preventDefault();
    const s = $("#entity-search"); if (s) s.focus();
  }
  if (e.key === "Escape") closeDrawer();
});

const prettyKey = (kj) => kj.replace(/[{}"]/g, "").replace(/,/g, " · ");
const familyEmoji = (t) => ({ weapon: "⚔️", accessory: "💠", gem: "💎", costume: "👕", grocery: "🧪", quest: "📜", quest_mission: "🎯", npc: "👤", zone: "🗺️" }[t] || "📦");

/* ---------------- entity drawer ---------------- */
async function openEntity(type, key) {
  closeDrawer();
  const overlay = document.createElement("div");
  overlay.className = "drawer-overlay"; overlay.id = "drawer-overlay";
  overlay.onclick = closeDrawer;
  document.body.appendChild(overlay);
  const drawer = document.createElement("div");
  drawer.className = "drawer"; drawer.id = "drawer";
  drawer.innerHTML = `<div class="loading-block"><div class="skeleton"></div><div class="skeleton" style="width:70%"></div><div class="skeleton" style="width:40%"></div></div>`;
  document.body.appendChild(drawer);
  try {
    state.entity = await API.get(`/api/entity?type=${encodeURIComponent(type)}&key=${encodeURIComponent(key)}`);
    state.edits = {};
    renderDrawer();
  } catch (e) { drawer.innerHTML = `<div class="empty">⚠️ ${esc(e.message)}</div>`; }
}

function renderDrawer() {
  const e = state.entity;
  const groups = [["both", "Shared attributes (client + server)"], ["client", "Client-only (display)"], ["server", "Server-only (gameplay)"]];
  const icon = e.attrs.find((a) => a.attr === "icon")?.value;
  const drawer = $("#drawer");
  drawer.innerHTML = `
    <div class="drawer-head">
      ${icon ? `<img class="entity-icon" src="/api/icon?name=${encodeURIComponent(icon)}" onerror="this.style.display='none'">` : ""}
      <div class="drawer-title">
        <h3>${esc(e.name || e.alias || prettyKey(e.key_json))}</h3>
        <div class="sub">
          <span class="badge badge-purple">${esc(e.entity_type)}</span>
          <span class="mono">${esc(prettyKey(e.key_json))}</span>
          ${e.alias ? ` · <span class="mono">${esc(e.alias)}</span>` : ""}
          · ${e.present_on === "both" ? "on both sides" : "server-side only"}
        </div>
        ${e.nameAlias ? `<div class="sub" style="margin-top:6px;display:flex;gap:8px;align-items:center">
          <span>name:</span><input id="txt-name" value="${esc(e.name || "")}" style="flex:1" placeholder="${esc(e.nameAlias)}">
          ${e.nameOwnKey === false ? `<span class="badge badge-warn" title="The client shows this item the text from ${esc(e.nameAlias)} because it has no key of its own (Item.Name2.${esc(e.alias || "")}). Saving a new name creates that own key, renaming only this item.">inherited</span>` : ""}
        </div>` : ""}
        ${e.descAlias ? `<div class="sub" style="margin-top:4px;display:flex;gap:8px;align-items:center">
          <span>desc:</span><input id="txt-desc" value="${esc(e.description || "")}" style="flex:1" placeholder="${esc(e.descAlias)}">
          ${e.descOwnKey === false ? `<span class="badge badge-warn" title="Description inherited from ${esc(e.descAlias)} -- saving creates this item's own key.">inherited</span>` : ""}
        </div>` : ""}
      </div>
      <button class="btn btn-ghost" onclick="closeDrawer()" style="font-size:18px">✕</button>
    </div>
    <div class="drawer-body">
      ${groups.map(([owner, label]) => {
        const attrs = e.attrs.filter((a) => a.owner === owner);
        if (!attrs.length) return "";
        return `<div class="attr-group">${esc(label)}<span class="badge badge-dim">${attrs.length}</span></div>` +
          attrs.map((a) => {
            const staged = state.edits[a.attr] !== undefined;
            const ft = e.fieldTypes[a.attr] || {};
            const input = ft.options
              ? `<select onchange="stageEdit('${esc(a.attr)}', this.value)" ${staged ? "" : "onfocus=\"this.dataset.orig=this.value\""}>
                   <option value=""></option>
                   ${ft.options.map((o) => `<option value="${esc(o)}" ${a.value === o ? "selected" : ""}>${esc(o)}</option>`).join("")}
                 </select>`
              : ft.refTable
                ? `<span class="ref-wrap"><input value="${esc(staged ? state.edits[a.attr] : a.value ?? "")}"
                     data-attr="${esc(a.attr)}" data-reftable="${esc(ft.refTable)}"
                     oninput="onRefInput(this)" onkeydown="onRefKey(event)" onblur="refSuggestBlur()">
                   <div class="attr-suggest" hidden></div></span>`
                : `<input value="${esc(staged ? state.edits[a.attr] : a.value ?? "")}" oninput="stageEdit('${esc(a.attr)}', this.value)">`;
            return `<div class="attr-row ${staged ? "changed" : ""}">
              <div class="attr-name">${esc(a.attr)}${a.edited ? ` <span class="badge badge-warn">edited</span>` : ""}${ft.kind === "icon" ? ` <span class="badge badge-dim">icon</span>` : ""}</div>
              <div>${input}
                ${a.server_value !== null && a.client_value !== null && a.server_value !== a.client_value
                  ? `<div class="attr-conflict">⚔ server: <span class="val-server val-box">${esc(a.server_value)}</span> client: <span class="val-client val-box">${esc(a.client_value)}</span>
                       <button class="btn btn-sm" onclick="resolveOne('${esc(e.entity_type)}','${esc(e.key_json)}','${esc(a.attr)}','server')">keep server</button>
                       <button class="btn btn-sm" onclick="resolveOne('${esc(e.entity_type)}','${esc(e.key_json)}','${esc(a.attr)}','client')">keep client</button></div>`
                  : ""}
              </div>
              <div>${a.edited ? `<button class="btn btn-sm btn-ghost" title="Revert to previous value" onclick="revertEdit('${esc(e.entity_type)}','${esc(e.key_json)}','${esc(a.attr)}')">↩</button>` : ""}</div>
            </div>`;
          }).join("");
      }).join("") || `<div class="empty">No attributes materialized for this entity.</div>`}
    </div>
    <div class="drawer-foot">
      <span class="dim" style="flex:1;font-size:12px" id="drawer-hint">${Object.keys(state.edits).length} staged edit(s) — one save reaches both sides.</span>
      <button class="btn" onclick="openEntity('${esc(e.entity_type)}','${esc(e.key_json)}')" ${Object.keys(state.edits).length ? "" : "disabled"}>Reset</button>
      <button class="btn btn-primary" onclick="saveEdits()" ${Object.keys(state.edits).length ? "" : "disabled"}>Save ${Object.keys(state.edits).length || ""}</button>
    </div>`;
}

function stageEdit(attr, value) {
  const a = state.entity.attrs.find((x) => x.attr === attr);
  const orig = a ? (a.value ?? "") : "";
  if (value === orig) delete state.edits[attr]; else state.edits[attr] = value;
  // live-update the row class without rerendering (keeps focus)
  const rows = $("#drawer").querySelectorAll(".attr-row");
  rows.forEach((r) => {
    if (r.querySelector(".attr-name")?.textContent.startsWith(attr)) r.classList.toggle("changed", state.edits[attr] !== undefined);
  });
  $("#drawer-hint").textContent = `${Object.keys(state.edits).length} staged edit(s) — one save reaches both sides.`;
  const saveBtn = $("#drawer").querySelector(".drawer-foot .btn-primary");
  saveBtn.disabled = Object.keys(state.edits).length === 0;
  saveBtn.textContent = `Save ${Object.keys(state.edits).length || ""}`.trim();
}

/* -------- ref-field autocomplete (drawer) --------
   Ref-typed fields get a live dropdown of the target table's rows, showing BOTH the alias and
   the id/level so you can find a row by either. Completion is prefix-aware: a value like
   "item:General_Grocery_Key_1013" keeps its "item:" prefix and completes after the last ':'. */
let refSugTimer = null;
const refSug = { input: null, box: null, items: [], idx: -1 };
function refToken(el) {
  const v = el.value;
  const c = el.selectionStart ?? v.length;
  const cut = v.lastIndexOf(":", c - 1) + 1;
  return { prefix: v.slice(0, cut), text: v.slice(cut, c), end: c };
}
function onRefInput(el) {
  stageEdit(el.dataset.attr, el.value);
  clearTimeout(refSugTimer);
  const { text } = refToken(el);
  if (!text.trim()) { hideRefSuggest(); return; }
  refSugTimer = setTimeout(async () => {
    try {
      const d = await API.get(`/api/ref-options/${encodeURIComponent(el.dataset.reftable)}?q=${encodeURIComponent(text)}&limit=25`);
      if (!d.length || document.activeElement !== el) { hideRefSuggest(); return; }
      refSug.input = el;
      refSug.box = el.parentElement.querySelector(".attr-suggest");
      refSug.items = d;
      refSug.idx = -1;
      refSug.box.innerHTML = d.map((o, i) =>
        `<div class="sug-item" onmousedown="event.preventDefault();pickRefSuggestion(${i})">
           <span class="mono truncate">${esc(o.alias)}</span>
           <span class="faint" style="white-space:nowrap">${esc(o.id ?? "—")}${o.level != null ? ` · lv${esc(o.level)}` : ""}<span class="dim"> ${esc((o.table || "").replace(/^client_|^server_/, ""))}</span></span>
         </div>`).join("");
      refSug.box.hidden = false;
    } catch { hideRefSuggest(); }
  }, 140);
}
function pickRefSuggestion(i) {
  const el = refSug.input, o = refSug.items[i];
  if (!el || !o) return;
  const { prefix, end } = refToken(el);
  el.value = prefix + o.alias + el.value.slice(end);
  el.focus();
  const pos = (prefix + o.alias).length;
  el.setSelectionRange(pos, pos);
  stageEdit(el.dataset.attr, el.value);
  hideRefSuggest();
}
function onRefKey(e) {
  const box = refSug.box;
  if (!box || box.hidden || !refSug.items.length) return;
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    e.preventDefault();
    refSug.idx = e.key === "ArrowDown" ? Math.min(refSug.idx + 1, refSug.items.length - 1) : Math.max(refSug.idx - 1, 0);
    [...box.children].forEach((c, i) => c.classList.toggle("sel", i === refSug.idx));
    box.children[refSug.idx]?.scrollIntoView({ block: "nearest" });
  } else if ((e.key === "Enter" || e.key === "Tab") && refSug.idx >= 0) {
    e.preventDefault();
    pickRefSuggestion(refSug.idx);
  } else if (e.key === "Escape") {
    e.stopPropagation();
    hideRefSuggest();
  }
}
function refSuggestBlur() { setTimeout(hideRefSuggest, 150); }
function hideRefSuggest() {
  if (refSug.box) { refSug.box.hidden = true; refSug.box.innerHTML = ""; }
  refSug.items = []; refSug.idx = -1; refSug.box = null; refSug.input = null;
}

async function saveEdits() {
  const e = state.entity;
  const edits = { ...state.edits };
  try {
    const nameEl = $("#txt-name"), descEl = $("#txt-desc");
    // Client resolves item text KEY-FIRST (Item.Name2.<alias>); the ref is only the fallback.
    // When the current ref isn't the item's own key, write the new text to the OWN key and
    // repoint the ref -- editing the inherited row would rename every item sharing it.
    if (nameEl && e.nameAlias && nameEl.value !== (e.name || "")) {
      const ownKey = e.alias ? "Item.Name2." + e.alias : e.nameAlias;
      await API.send("PUT", "/api/text-upsert", { alias: ownKey, text: nameEl.value });
      if (ownKey !== e.nameAlias) edits["name2"] = ownKey;
    }
    if (descEl && e.descAlias && descEl.value !== (e.description || "")) {
      const ownKey = e.alias ? "Item.Desc2." + e.alias : e.descAlias;
      await API.send("PUT", "/api/text-upsert", { alias: ownKey, text: descEl.value });
      if (ownKey !== e.descAlias) edits["description2"] = ownKey;
    }
    const res = await API.send("PUT", `/api/entity/${encodeURIComponent(e.entity_type)}`, { keyJson: e.key_json, edits });
    toast("Saved", `${res.applied} attribute edit(s) queued. ${res.pending} pending — run Write back to apply to the files.`);
    await refreshOverview();
    await openEntity(e.entity_type, e.key_json);
    if (state.view === "data") renderDataView();
  } catch (err) { toast("Save failed", err.message, "err"); }
}

async function revertEdit(type, key, attr) {
  try {
    const res = await API.send("POST", "/api/edit-revert", { entityType: type, keyJson: key, attr });
    toast("Reverted", `${attr} → ${res.revertedTo ?? "(empty)"} (queued as edit)`);
    await refreshOverview(); await openEntity(type, key);
  } catch (err) { toast("Revert failed", err.message, "err"); }
}

async function resolveOne(type, key, attr, keep) {
  try {
    await API.send("POST", "/api/conflict-resolve", { entityType: type, keyJson: key, attr, keep });
    toast(`Kept ${keep}`, `${attr} queued with the ${keep} value — write back applies it everywhere.`);
    await refreshOverview(); await openEntity(type, key);
  } catch (err) { toast("Resolve failed", err.message, "err"); }
}

function closeDrawer() { $("#drawer")?.remove(); $("#drawer-overlay")?.remove(); }

/* ---------------- conflicts ---------------- */
async function renderConflictsView() {
  const main = $("#main");
  if (state.conflictFilter) {
    const { type, attr } = state.conflictFilter;
    const rows = await API.get(`/api/conflicts?type=${encodeURIComponent(type)}&attr=${encodeURIComponent(attr)}&limit=300`);
    main.innerHTML = `
      <div class="toolbar">
        <h2>${esc(type)} · <span class="mono">${esc(attr)}</span> <span class="faint" style="font-size:13px;font-weight:400">${rows.total.toLocaleString()} conflicts</span></h2>
        <button class="btn" onclick="resolveAttrAll('${esc(type)}','${esc(attr)}','server',${rows.total})">Keep server for all ${rows.total.toLocaleString()}</button>
        <button class="btn" onclick="resolveAttrAll('${esc(type)}','${esc(attr)}','client',${rows.total})">Keep client for all</button>
        <button class="btn" onclick="state.conflictFilter=null;renderConflictsView()">‹ All attributes</button>
      </div>
      <div class="card"><div style="max-height:calc(100vh - 190px);overflow:auto">
      <table class="grid">
        <thead><tr><th>Entity</th><th>Server</th><th>Client</th><th></th></tr></thead>
        <tbody>${rows.conflicts.map((c) => `<tr>
          <td class="mono truncate dim">${esc(c.alias || prettyKey(c.key_json))}</td>
          <td><span class="val-server val-box">${esc(c.server_value)}</span></td>
          <td><span class="val-client val-box">${esc(c.client_value)}</span></td>
          <td style="white-space:nowrap">
            <button class="btn btn-sm" onclick="resolveOne('${esc(c.entity_type)}','${esc(c.key_json)}','${esc(c.attr)}','server')">keep server</button>
            <button class="btn btn-sm" onclick="resolveOne('${esc(c.entity_type)}','${esc(c.key_json)}','${esc(c.attr)}','client')">keep client</button>
          </td></tr>`).join("")}
        </tbody></table></div></div>
      <div class="dim" style="padding:10px">Showing ${Math.min(rows.total, 300)} of ${rows.total.toLocaleString()}.</div>`;
    return;
  }
  const summary = await API.get("/api/conflict-summary");
  const caseOnly = await API.get("/api/conflict-case-count");
  main.innerHTML = `
    <h2 style="margin:0 0 6px">Conflict triage</h2>
    <p class="dim" style="margin:0 0 16px">Attributes where the client and server snapshots disagree. “Keep” queues the chosen value as an edit — write back applies it to both sides.</p>
    ${caseOnly.count > 0 ? `
    <div class="card" style="display:flex;align-items:center;gap:14px;margin-bottom:16px;padding:12px 16px">
      <div style="flex:1">
        <b>${caseOnly.count.toLocaleString()} conflicts differ only by letter case</b>
        <span class="dim"> (e.g. <span class="mono">Normal-Box-Grade1</span> vs <span class="mono">normal-box-grade1</span>) — cosmetic alias drift.</span>
      </div>
      <button class="btn" onclick="resolveCaseOnly()">Keep server casing for all</button>
    </div>` : ""}
    <div class="card"><div style="max-height:calc(100vh - 220px);overflow:auto">
    <table class="grid">
      <thead><tr><th>Family</th><th>Attribute</th><th>Conflicts</th><th>Server sample</th><th>Client sample</th></tr></thead>
      <tbody>${summary.map((c) => `<tr onclick="conflictDrill('${esc(c.entity_type)}','${esc(c.attr)}')">
        <td class="dim">${esc(c.entity_type)}</td>
        <td class="mono">${esc(c.attr)}</td>
        <td><span class="badge badge-warn">${c.conflicts.toLocaleString()}</span></td>
        <td class="mono truncate"><span class="val-server val-box">${esc(c.sample_server ?? "")}</span></td>
        <td class="mono truncate"><span class="val-client val-box">${esc(c.sample_client ?? "")}</span></td>
      </tr>`).join("")}</tbody>
    </table></div></div>`;
}
async function resolveCaseOnly() {
  try {
    const r = await API.send("POST", "/api/conflict-resolve-case");
    toast("Case-only conflicts resolved", `${r.staged.toLocaleString()} server values queued as edits. Run write-back to apply them to both sides.`);
    await refreshOverview();
    await renderConflictsView();
  } catch (e) { toast("Resolve failed", e.message, "err"); }
}
function conflictDrill(type, attr) { state.conflictFilter = { type, attr }; nav("conflicts"); }
async function resolveAttrAll(type, attr, keep, total) {
  if (!confirm(`Keep ${keep} value for all ${total.toLocaleString()} ${type}/${attr} conflicts? They'll be queued as edits (write-back applies them).`)) return;
  try {
    const r = await API.send("POST", "/api/conflict-resolve-attr", { entityType: type, attr, keep });
    toast(`Kept ${keep} for ${type}/${attr}`, `${r.staged.toLocaleString()} values queued as edits. Run write-back to apply them.`);
    await refreshOverview();
    await renderConflictsView();
  } catch (e) { toast("Resolve failed", e.message, "err"); }
}

/* ---------------- history ---------------- */
async function renderHistoryView() {
  const rows = await API.get("/api/edithistory?limit=200");
  $("#main").innerHTML = `
    <h2 style="margin:0 0 16px">Edit history</h2>
    <div class="card"><div style="max-height:calc(100vh - 190px);overflow:auto">
    <table class="grid">
      <thead><tr><th>When</th><th>Family</th><th>Entity</th><th>Attribute</th><th>Old</th><th>New</th></tr></thead>
      <tbody>${rows.map((h) => `<tr onclick="openEntity('${esc(h.entity_type)}','${esc(h.key_json)}')">
        <td class="faint mono" style="width:130px">${esc(h.at)}</td>
        <td class="dim">${esc(h.entity_type)}</td>
        <td class="mono truncate faint">${esc(prettyKey(h.key_json))}</td>
        <td class="mono truncate">${esc(h.attr)}</td>
        <td class="mono truncate dim">${esc(h.old_value ?? "")}</td>
        <td class="mono truncate">${esc(h.new_value ?? "")}</td>
      </tr>`).join("") || `<tr><td colspan="6" class="empty">Nothing yet.</td></tr>`}</tbody>
    </table></div></div>`;
}

/* ---------------- actions ---------------- */
async function runWriteback() {
  const btn = $("#btn-writeback");
  btn.disabled = true; btn.textContent = "Writing back…";
  try {
    const res = await API.send("POST", "/api/writeback");
    if (res.ok) toast("Write-back complete", `${res.pending} edit(s) still pending.\n${res.output.split("\n").slice(0, 12).join("\n")}`);
    else toast("Write-back FAILED", res.output.slice(0, 600), "err", 10000);
    await refreshOverview();
    if (state.view === "data") renderDataView();
    if (state.view === "history") renderHistoryView();
  } catch (e) { toast("Write-back failed", e.message, "err"); }
  btn.disabled = false;
  btn.innerHTML = `<span class="pulse" id="wb-pending-dot" hidden></span> Write back <span class="badge badge-inbtn" id="wb-pending-count" hidden>0</span>`;
  refreshOverview();
}

async function pushServer() {
  toast("Pushing server files…", "", "warn", 1500);
  const fams = ["weapon", "accessory", "gem", "costume", "grocery"];
  const outs = [];
  for (const f of fams) {
    try { const r = await API.send("POST", `/api/save-server/${f}`); outs.push(`${f}: ${r.ok ? "ok" : "FAILED"}`); }
    catch (e) { outs.push(`${f}: ${e.message}`); }
  }
  toast("Push server", outs.join("\n"), outs.every((o) => o.includes("ok")) ? "ok" : "err", 8000);
}

async function rebuildClient() {
  toast("Rebuilding client…", "export → build → repack; this takes a while", "warn", 2500);
  try {
    const r = await API.send("POST", "/api/build-client");
    toast(r.ok ? "Client rebuilt" : `Rebuild failed at: ${r.stage}`, (r.xmlRepackOutput || r.buildOutput || r.output || "").slice(0, 500), r.ok ? "ok" : "err", 9000);
    if (state.view === "dashboard") renderDashboardView();
  } catch (e) { toast("Rebuild failed", e.message, "err"); }
}

async function deployClient() {
  toast("Deploying to game…", "installing xml.dat + local.dat into the client folder", "warn", 2000);
  try {
    const r = await API.send("POST", "/api/deploy-client");
    const lines = (r.results || []).map((x) => `${x.name}: ${x.ok ? (x.detail || "ok") : (x.error || "failed")}`).join("\n");
    toast(r.ok ? "Deployed to game" : "Deploy failed", lines, r.ok ? "ok" : "err", 8000);
    if (state.view === "dashboard") renderDashboardView();
  } catch (e) { toast("Deploy failed", e.message, "err"); }
}

async function restoreClientBackup() {
  if (!confirm("Restore the game folder's xml.dat/local.dat from the .zcode-bak backups (the files that were installed before this tool first deployed)?")) return;
  try {
    const r = await API.send("POST", "/api/deploy-client?action=restore");
    const lines = (r.results || []).map((x) => `${x.name}: ${x.ok ? (x.detail || "ok") : (x.error || "failed")}`).join("\n");
    toast("Backup restored", lines, r.ok ? "ok" : "err", 8000);
    if (state.view === "dashboard") renderDashboardView();
  } catch (e) { toast("Restore failed", e.message, "err"); }
}

/* ---------------- server deploy (edit-once loop, live D:\service trees) ---------------- */
async function deployServer() {
  if (!confirm("Deploy the server tree into every configured live target?\n\nRefreshes the working tree from the database first, then overwrites matching XMLs in each live tree (a one-time .zcode-bak.zip keeps each file's pre-tooling content). Restart the daemons afterwards so they pick up the changes.")) return;
  toast("Deploying server…", "export-tree refresh, then syncing live trees — the first deploy hashes ~500 MB per tree and can take several minutes", "warn", 6000);
  try {
    const r = await API.send("POST", "/api/deploy-server");
    const lines = (r.results || []).map((x) => `${x.name}: ${x.ok ? `${(x.updated || 0).toLocaleString()} updated, ${(x.unchanged || 0).toLocaleString()} already in sync${x.missing ? `, ${x.missing.toLocaleString()} not present there` : ""}` : (x.error || "failed")}`).join("\n");
    toast(r.ok ? "Server deployed" : "Deploy failed", lines, r.ok ? "ok" : "err", 12000);
    if (state.view === "dashboard") renderDashboardView();
  } catch (e) { toast("Deploy failed", e.message, "err"); }
}

async function restoreServerTarget(name) {
  if (!confirm(`Restore "${name}" from its .zcode-bak.zip?\n\nPuts back the pre-tooling content of every file this tool replaced in that tree (does not remove files added since).`)) return;
  try {
    const r = await API.send("POST", `/api/deploy-server?action=restore&target=${encodeURIComponent(name)}`);
    const lines = (r.results || []).map((x) => `${x.name}: ${x.ok ? `${(x.restored || 0).toLocaleString()} files restored` : (x.error || "failed")}`).join("\n");
    toast(r.ok ? "Backup restored" : "Restore failed", lines, r.ok ? "ok" : "err", 8000);
    if (state.view === "dashboard") renderDashboardView();
  } catch (e) { toast("Restore failed", e.message, "err"); }
}

async function openDeploySettings() {
  const s = await API.get("/api/settings");
  const rows = (s.serverDeployTargets || []).map((t) => `
    <div class="ds-row" style="display:flex;gap:6px;margin:4px 0">
      <input class="ds-name" value="${esc(t.name || "")}" style="width:150px" placeholder="name">
      <input class="ds-path" value="${esc(t.path || "")}" style="flex:1" placeholder="D:\\service\\DaemonName\\data\\GameData_GARENA.zip">
      <button class="btn btn-sm" onclick="this.parentNode.remove()" title="Remove this target">✕</button>
    </div>`).join("");
  const ov = document.createElement("div");
  ov.id = "deploy-settings-overlay";
  ov.style.cssText = "position:fixed;inset:0;background:rgba(0,0,0,.55);z-index:200;display:flex;align-items:center;justify-content:center";
  ov.addEventListener("click", (e) => { if (e.target === ov) ov.remove(); });
  ov.innerHTML = `
    <div class="card" style="width:680px;max-height:82vh;overflow:auto;padding:16px" onclick="event.stopPropagation()">
      <div class="card-head">Deploy targets</div>
      <div class="sub" style="margin-bottom:8px">Live server trees that "Export &amp; deploy" syncs into (full-file overwrite of XMLs that already exist there). Defaults are the three gamedaemon trees — projection daemons (achievement, duelbot, arenalobby, craft, market, ranking) carry column subsets and are served by the write-back fan-out, so adding them here is usually wrong.</div>
      <div id="ds-rows">${rows}</div>
      <button class="btn btn-sm" onclick="addDeployTargetRow()">+ add target</button>
      <div class="card-head" style="margin-top:16px">Game install (client deploy)</div>
      <div style="display:flex;gap:6px;margin:4px 0;align-items:center"><span class="mono" style="width:90px">xml.dat</span><input id="ds-xmldat" value="${esc(s.gameXmlDatOverride || "")}" style="flex:1" placeholder="${esc(s.gameXmlDatDefault || "")}"></div>
      <div style="display:flex;gap:6px;margin:4px 0;align-items:center"><span class="mono" style="width:90px">local.dat</span><input id="ds-localdat" value="${esc(s.gameLocalDatOverride || "")}" style="flex:1" placeholder="${esc(s.gameLocalDatDefault || "")}"></div>
      <div class="faint" style="margin:4px 0 0">Leave blank to use the default (shown as placeholder). Stored in <span class="mono">${esc(s.settingsPath)}</span></div>
      <div style="display:flex;gap:8px;justify-content:flex-end;margin-top:14px">
        <button class="btn" onclick="document.getElementById('deploy-settings-overlay').remove()">Cancel</button>
        <button class="btn btn-primary" onclick="saveDeploySettings()">Save</button>
      </div>
    </div>`;
  document.body.appendChild(ov);
}

function addDeployTargetRow() {
  const div = document.createElement("div");
  div.className = "ds-row";
  div.style.cssText = "display:flex;gap:6px;margin:4px 0";
  div.innerHTML = `
    <input class="ds-name" value="" style="width:150px" placeholder="name">
    <input class="ds-path" value="" style="flex:1" placeholder="D:\\service\\DaemonName\\data\\GameData_GARENA.zip">
    <button class="btn btn-sm" onclick="this.parentNode.remove()" title="Remove this target">✕</button>`;
  document.getElementById("ds-rows").appendChild(div);
}

async function saveDeploySettings() {
  const targets = [...document.querySelectorAll("#ds-rows .ds-row")].map((r) => ({
    name: r.querySelector(".ds-name").value.trim(),
    path: r.querySelector(".ds-path").value.trim(),
  })).filter((t) => t.name || t.path);
  const body = {
    serverDeployTargets: targets,
    gameXmlDatPath: document.getElementById("ds-xmldat").value.trim() || null,
    gameLocalDatPath: document.getElementById("ds-localdat").value.trim() || null,
  };
  try {
    const r = await API.send("PUT", "/api/settings", body);
    if (!r.ok) { toast("Settings not saved", r.error || "invalid input", "err"); return; }
    document.getElementById("deploy-settings-overlay")?.remove();
    toast("Settings saved", `${body.serverDeployTargets.length} server target(s)`, "ok");
    if (state.view === "dashboard") renderDashboardView();
  } catch (e) { toast("Save failed", e.message, "err"); }
}

/* ---------------- platform admin (D:\StServers NcPlatform) ---------------- */
let platformAccount = null; // selected account detail

async function renderPlatformView() {
  $("#main").innerHTML = `
    <div class="toolbar"><h2>Platform admin</h2>
      <span id="pf-status" class="faint">checking…</span></div>
    <div class="card" style="margin-bottom:16px">
      <div class="card-head">Accounts
        <span class="search-wrap"><input type="search" id="pf-search" placeholder="Search login / username…" style="width:260px"
          onkeydown="if(event.key==='Enter')platformSearch()"></span>
        <button class="btn btn-sm" onclick="platformSearch()">Search</button>
      </div>
      <div id="pf-results"></div>
    </div>
    <div style="display:grid;grid-template-columns:1fr 1fr;gap:16px">
      <div class="card"><div class="card-head">Create account</div>
        <div id="pf-create"></div></div>
      <div class="card"><div class="card-head">Verify password</div>
        <div id="pf-verify"></div></div>
      <div class="card"><div class="card-head">Grant NCoin (VirtualCurrencyDb)</div>
        <div id="pf-grant"></div></div>
      <div class="card"><div class="card-head">Send item (DeliveryDb) — experimental</div>
        <div id="pf-item"></div></div>
      <div class="card"><div class="card-head">Goods editor (GoodsDb)</div>
        <div id="pf-sku"></div></div>
      <div class="card"><div class="card-head">In-game mail (PostOfficeDB)</div>
        <div id="pf-mail"></div></div>
    </div>
    <div class="card" style="margin-top:16px"><div class="card-head">Reset password (rebuild + relink)</div>
      <div id="pf-reset"></div></div>`;
  platformRenderForms();
  const st = await API.get("/api/platform/status").catch(() => null);
  if (st)
    $("#pf-status").innerHTML =
      `SQL ${st.sqlOk ? '<span class="badge badge-ok">ok</span>' : '<span class="badge badge-warn">down</span>'}` +
      ` · AppGate ${st.appGateUp ? '<span class="badge badge-ok">up</span>' : '<span class="badge badge-warn">down</span>'}` +
      ` · WebGate ${st.webGateUp ? '<span class="badge badge-ok">up</span>' : '<span class="badge badge-warn">down</span>'}` +
      ` · <span class="mono">${(st.accountCount ?? 0).toLocaleString()}</span> accounts`;
}

function platformRenderForms() {
  const sel = platformAccount;
  $("#pf-create").innerHTML = formRows([
    ["Login (email-style)", "pc-login", "player@example.com"],
    ["Password", "pc-pass", ""],
    ["Username (optional)", "pc-user", ""],
  ]) + `<button class="btn btn-sm btn-primary" onclick="platformCreate()">Create via AppGate</button>
        <div class="faint" style="margin-top:6px">POST :6602 /account/create.json — password stored as SRP by AuthSrv.</div>`;
  $("#pf-verify").innerHTML = formRows([
    ["Login", "pv-login", sel ? sel.user.loginName : "player@example.com"],
    ["Password", "pv-pass", ""],
  ]) + `<button class="btn btn-sm" onclick="platformVerify()">Verify (WebGate login)</button>
        <div class="faint" style="margin-top:6px">POST :6601 /session/login.json — proves the credentials work end-to-end.</div>`;
  $("#pf-grant").innerHTML = (sel ? `<div class="sub" style="margin-bottom:6px">target: <b>${esc(sel.user.loginName)}</b> (balance ${sel.deposits[0]?.balance ?? 0})</div>` : `<div class="empty">select an account above</div>`) +
    `<div style="display:flex;gap:8px;align-items:center;margin:4px 0">
       <span class="mono" style="width:150px">Amount</span>
       <input id="pg-amount" value="1000" style="flex:1">
     </div>
     <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
       <span class="mono" style="width:150px">Currency</span>
       <select id="pg-currency" style="flex:1">
         <option value="51" selected>51 — free NCoin (무료 신석, event/granted)</option>
         <option value="50">50 — paid NCoin (유료 신석, purchased)</option>
       </select>
     </div>
     <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
       <span class="mono" style="width:150px">Reason</span>
       <input id="pg-reason" value="gui grant" style="flex:1">
     </div>` +
    `<button class="btn btn-sm ${sel ? "btn-primary" : ""}" onclick="platformGrant()" ${sel ? "" : "disabled"}>Grant via VirtualCurrencySrv</button>
     <div class="faint" style="margin-top:6px">Calls AppGate <span class="mono">POST /virtual_currency/&lt;user&gt;/deposit.json</span> — executed by the running service, so the balance is live immediately. (Direct Deposits inserts are unsafe: the service rewrites ledgers and purges foreign rows.)</div>`;
  $("#pf-item").innerHTML = (sel ? `<div class="sub" style="margin-bottom:6px">receiver: <b>${esc(sel.user.loginName)}</b></div>` : `<div class="empty">select an account above</div>`) +
    `<div class="sub" style="margin:2px 0 4px">Goods catalogue <span class="faint">(GoodsDb SKU → itemdata via GameItemKey)</span></div>
     <div id="pf-goods-wrap" style="position:relative;margin-bottom:6px">
       <div style="display:flex;gap:8px">
         <input id="pi-search" placeholder="Type to search goods — name, alias or id…" style="flex:1" autocomplete="off"
           oninput="pfGoodsDebounce()" onkeydown="pfGoodsKey(event)">
         <button class="btn btn-sm" onclick="platformGoodsSearch()" title="Run the search (empty input lists the first 60)">Search</button>
       </div>
       <div id="pf-goods-results" class="pf-dropdown" style="display:none"></div>
       <div id="pf-goods-picked" class="faint" style="margin-top:4px;font-size:12px"></div>
     </div>` +
    formRows([["GoodsId", "pi-goods", "80162"], ["Quantity", "pi-qty", "1"], ["GameServerId", "pi-srv", "7801"], ["Char name (optional)", "pi-char", ""]]) +
    `<button class="btn btn-sm" onclick="platformSendItem()" ${sel ? "" : "disabled"}>Deliver item</button>
     <div class="faint" style="margin-top:6px">GoodsId must be a GoodsDb shop SKU (use the catalogue above). Delivered synchronously by the running DeliverySrv via AppGate <span class="mono">/delivery/deliver.json</span> — the item lands in the recipient's in-game mail.</div>`;
  $("#pf-reset").innerHTML = (sel
    ? `<div class="sub">Rebuilds <b>${esc(sel.user.loginName)}</b> with a new password via AppGate, relinks every UserId-keyed row across the platform DBs, deletes the old row.</div>`
    : `<div class="empty">select an account above</div>`) +
    formRows([["New password", "pr-pass", ""]]) +
    `<button class="btn btn-sm" onclick="platformReset(true)" ${sel ? "" : "disabled"}>Show plan</button>
     <button class="btn btn-sm btn-primary" onclick="platformReset(false)" ${sel ? "" : "disabled"}>Reset now</button>
     <div class="faint" style="margin-top:6px">SRP verifiers are AuthSrv-internal (custom construction) — SQL cannot rewrite them directly, so the account is rebuilt and relinked instead.</div>`;
  $("#pf-sku").innerHTML = `
    <div class="sub" style="margin:2px 0 4px">Create a SKU for any itemdata item — mints the GameItemKey</div>
    <div style="position:relative;margin-bottom:6px">
      <input id="sku-isearch" placeholder="Type to search itemdata — name, alias or id…" style="width:100%" autocomplete="off"
        oninput="pfItemDebounce('sku')" onkeydown="pfItemKey(event,'sku')">
      <div id="sku-idrop" class="pf-dropdown" style="display:none"></div>
    </div>
    <div id="sku-picked" class="faint" style="margin:4px 0;font-size:12px">no item selected</div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">SKU name</span>
      <input id="sku-name" style="flex:1" placeholder="(defaults to the item name)">
    </div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">Quantity per SKU</span>
      <input id="sku-qty" value="1" style="flex:1">
    </div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">GoodsId (optional)</span>
      <input id="sku-gid" value="" style="flex:1" placeholder="auto = max + 1">
    </div>
    <button class="btn btn-sm" onclick="platformSku(true)">Preview</button>
    <button class="btn btn-sm btn-primary" onclick="platformSku(false)">Create SKU</button>
    <div class="faint" style="margin-top:6px">Creates the SKU through GoodsSrv (AppGate <span class="mono">/goods/add_item.json</span> + <span class="mono">add_goods.json</span>) — the GameItemKey (base64 big-endian itemdata id) is minted for you, and the new GoodsId works in Send item immediately.</div>`;
  $("#pf-mail").innerHTML = `
    <div class="sub" style="margin:2px 0 4px">Recipient character (LobbyDB.Character)</div>
    <div style="display:flex;gap:8px;margin-bottom:6px">
      <input id="ml-csearch" placeholder="Character name…" style="flex:1" onkeydown="if(event.key==='Enter')platformCharSearch()">
      <button class="btn btn-sm" onclick="platformCharSearch()">Find</button>
    </div>
    <div id="ml-cresults" style="max-height:110px;overflow:auto;margin-bottom:6px"></div>
    <div id="ml-cpicked" class="faint" style="margin:4px 0;font-size:12px">no recipient selected</div>
    <div class="sub" style="margin:2px 0 4px">Attachment (grocery items +/or gold)</div>
    <div style="position:relative;margin-bottom:6px">
      <input id="ml-isearch" placeholder="Type to search an item — name, alias or id…" style="width:100%" autocomplete="off"
        oninput="pfItemDebounce('ml')" onkeydown="pfItemKey(event,'ml')">
      <div id="ml-idrop" class="pf-dropdown" style="display:none"></div>
    </div>
    <div id="ml-ipicked" class="faint" style="margin:4px 0;font-size:12px">no item — money-only mail is fine</div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">Item amount</span>
      <input id="ml-amount" value="1" style="flex:1">
    </div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">Gold (optional)</span>
      <input id="ml-money" value="" style="flex:1" placeholder="0">
    </div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">Title (optional)</span>
      <input id="ml-title" value="" style="flex:1" placeholder="auto: ID=…;AMOUNT=…;LV=1">
    </div>
    <div style="display:flex;gap:8px;align-items:center;margin:4px 0">
      <span class="mono" style="width:150px">Message</span>
      <input id="ml-msg" value="" style="flex:1" placeholder="(optional)">
    </div>
    <button class="btn btn-sm" onclick="platformMail(true)">Preview</button>
    <button class="btn btn-sm btn-primary" onclick="platformMail(false)">Send mail</button>
    <div class="faint" style="margin-top:6px">Writes PostOfficeDB.Post + AttachedItem exactly like the platform's own system mail; the platform mirrors it into the game mailbox (BlGame01.SystemPost).</div>`;
  if (sel?.gameAccounts?.length) platformCharSearch(sel.gameAccounts[0].gameAccountId);
}

function formRows(rows) {
  return rows.map(([label, id, ph]) =>
    `<div style="display:flex;gap:8px;align-items:center;margin:4px 0">
       <span class="mono" style="width:150px">${label}</span>
       <input id="${id}" value="${esc(ph)}" style="flex:1" ${ph === "" ? 'type="password"' : ""}>
     </div>`).join("");
}
const pfVal = (id) => document.getElementById(id)?.value.trim();

async function platformSearch() {
  const q = pfVal("pf-search") || "";
  const r = await API.get(`/api/platform/accounts?search=${encodeURIComponent(q)}`).catch((e) => null);
  if (!r || !r.ok) { $("#pf-results").innerHTML = `<div class="empty">${esc(r?.error || "search failed")}</div>`; return; }
  $("#pf-results").innerHTML = r.accounts.length
    ? `<table class="grid"><thead><tr><th>Login</th><th>Username</th><th>Status</th><th>Created</th><th>Game accounts</th><th>NCoin</th><th></th></tr></thead><tbody>` +
      r.accounts.map((a) => `<tr>
        <td class="mono">${esc(a.loginName)}</td><td>${esc(a.userName)}</td>
        <td>${a.userStatus === "1" ? '<span class="badge badge-ok">active</span>' : `<span class="badge badge-warn">${esc(a.userStatus)}</span>`}</td>
        <td class="faint">${esc(a.created)}</td><td style="text-align:right">${a.gameAccounts}</td>
        <td class="mono" style="text-align:right">${Number(a.ncoin).toLocaleString()}</td>
        <td><button class="btn btn-sm" onclick="platformSelect('${a.userId}')">select</button></td>
      </tr>`).join("") + "</tbody></table>"
    : `<div class="empty">no accounts match</div>`;
}

async function platformSelect(userId) {
  const r = await API.get(`/api/platform/account/${userId}`).catch(() => null);
  if (!r || !r.ok) { toast("Load failed", r?.error || "", "err"); return; }
  platformAccount = { ...r, userId };
  const u = r.user;
  const games = r.gameAccounts.map((g) => `<span class="badge badge-dim">${esc(g.gameAccountId)} · ${esc(g.appGroup)}</span>`).join(" ") || '<span class="faint">none</span>';
  const deps = r.deposits.length
    ? `<table class="grid"><tbody>${r.deposits.map((d) => `<tr><td class="mono">#${esc(d.id)}</td><td>amt ${esc(d.amount)}</td><td>bal ${esc(d.balance)}</td><td class="faint">${esc(d.registered)}</td><td>${esc(d.reason)}</td></tr>`).join("")}</tbody></table>`
    : '<span class="faint">no deposits</span>';
  const dels = r.deliveries.length
    ? `<table class="grid"><tbody>${r.deliveries.map((d) => `<tr><td class="mono">#${esc(d.id)}</td><td>goods ${esc(d.goodsId)} ×${esc(d.qty)}</td><td>status ${esc(d.status)}</td><td>${esc(d.charName)}</td><td class="faint">${esc(d.registered)}</td></tr>`).join("")}</tbody></table>`
    : '<span class="faint">no deliveries</span>';
  $("#pf-results").insertAdjacentHTML("beforebegin", `
    <div class="card" style="margin-bottom:12px;border-left:3px solid var(--purple, #8b5cf6)">
      <div class="card-head">${esc(u.loginName)} ${r.banned ? '<span class="badge badge-warn">BANNED</span>' : ""}
        <button class="btn btn-sm btn-ghost" onclick="this.closest('.card').remove();platformAccount=null;platformRenderForms()">✕</button></div>
      <div class="sub">UserId <span class="mono">${esc(userId)}</span> · status ${esc(u.userStatus)} · created ${esc(u.created)}</div>
      <div class="sub" style="margin:6px 0">Game accounts: ${games}</div>
      <details><summary class="sub">Deposits (last 10)</summary>${deps}</details>
      <details><summary class="sub">Item deliveries (last 10)</summary>${dels}</details>
    </div>`);
  platformRenderForms();
}

async function platformCreate() {
  const r = await API.send("POST", "/api/platform/account", {
    loginName: pfVal("pc-login"), password: document.getElementById("pc-pass").value, userName: pfVal("pc-user") || null,
  }).catch((e) => ({ ok: false, error: e.message }));
  toast(r.ok ? "Account created" : "Create failed", r.ok ? JSON.stringify(r.gate) : (r.error + " " + JSON.stringify(r.gate || "")), r.ok ? "ok" : "err", 8000);
  if (r.ok) platformSearch();
}

async function platformVerify() {
  const r = await API.send("POST", "/api/platform/verify-password", {
    loginName: pfVal("pv-login"), password: document.getElementById("pv-pass").value,
  }).catch((e) => ({ ok: false, error: e.message }));
  toast(r.ok ? "Login OK" : "Login failed", JSON.stringify(r.gate ?? r.error ?? ""), r.ok ? "ok" : "err", 8000);
}

async function platformGrant() {
  if (!platformAccount) return;
  const r = await API.send("POST", "/api/platform/grant-currency", {
    userId: platformAccount.userId,
    amount: Number(pfVal("pg-amount")), reason: pfVal("pg-reason"),
    currency: Number(document.getElementById("pg-currency")?.value || 51),
  }).catch((e) => ({ ok: false, error: e.message }));
  const g = r.gate || {};
  toast(r.ok ? "Deposit executed" : "Grant failed",
    r.ok ? `currency ${r.currency}: ${r.previousBalance ?? "?"} → ${g.balance ?? "?"} (deposit #${g.deposit_id ?? "?"}, via VirtualCurrencySrv)` : (r.error || `status ${r.status}: ${JSON.stringify(g)}`),
    r.ok ? "ok" : "err", 9000);
}

async function platformSendItem() {
  if (!platformAccount) return;
  if (!confirm("Deliver this goods item to the account via DeliverySrv?")) return;
  const r = await API.send("POST", "/api/platform/send-item", {
    userId: platformAccount.userId,
    goodsId: Number(pfVal("pi-goods")), quantity: Number(pfVal("pi-qty")),
    gameServerId: Number(pfVal("pi-srv")), charName: pfVal("pi-char") || null,
  }).catch((e) => ({ ok: false, error: e.message }));
  toast(r.ok ? `Delivery #${r.deliveryReceptionId} queued` : "Send failed", r.note || r.error || "", r.ok ? "ok" : "err", 10000);
}

let pfGoods = [];
let pfGoodsIdx = -1;
let pfGoodsTimer = null;
let pfGoodsReq = 0;

// debounce keystrokes into one API call; empty input closes the dropdown
function pfGoodsDebounce() {
  clearTimeout(pfGoodsTimer);
  const q = pfVal("pi-search") || "";
  if (!q.trim()) { pfGoodsClose(); return; }
  pfGoodsTimer = setTimeout(platformGoodsSearch, 250);
}

async function platformGoodsSearch() {
  const q = pfVal("pi-search") || "";
  const box = $("#pf-goods-results");
  if (!box) return;
  box.style.display = "block";
  box.innerHTML = `<div class="empty" style="padding:8px">searching…</div>`;
  const reqId = ++pfGoodsReq;
  const r = await API.get(`/api/platform/goods?search=${encodeURIComponent(q)}`).catch((e) => null);
  if (reqId !== pfGoodsReq) return; // a newer keystroke already answered
  if (!r || !r.ok) { box.innerHTML = `<div class="empty" style="padding:8px">${esc(r?.error || "search failed")}</div>`; return; }
  pfGoods = r.goods;
  pfGoodsIdx = -1;
  box.innerHTML = r.goods.length
    ? r.goods.map((g, i) => {
      const icons = g.items.slice(0, 5).map((it) => it.icon
        ? `<img class="entity-icon" style="width:28px;height:28px;flex:none" loading="lazy" src="/api/icon?name=${encodeURIComponent(it.icon)}" onerror="this.style.visibility='hidden'">`
        : `<div class="entity-icon" style="width:28px;height:28px;flex:none" title="${it.zhName || "platform item " + it.itemId}"></div>`).join("");
      const main = g.items[0];
      const sub = [
        main && main.gameItemId ? `itemdata ${main.gameItemId}` : null,
        main && main.alias ? main.alias : null,
        g.items.length > 1 ? `${g.items.length}-item bundle` : null,
        main && main.quantity > 1 ? `×${main.quantity}` : null,
      ].filter(Boolean).map(esc).join(" · ");
      return `<div class="goods-row" id="pgr-${g.goodsId}" data-i="${i}" onclick="platformPickGoods(${g.goodsId})" title="${esc(g.name)}">
        <div style="display:flex;gap:2px">${icons}</div>
        <div style="flex:1;min-width:0">
          <div style="white-space:nowrap;overflow:hidden;text-overflow:ellipsis"><b>${esc(main?.name || g.name)}</b> <span class="faint">#${g.goodsId}</span></div>
          <div class="faint" style="font-size:11px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis">${sub}</div>
        </div>
        <button class="btn btn-sm" onclick="event.stopPropagation();platformPickGoods(${g.goodsId})">Use</button>
      </div>`;
    }).join("")
    : `<div class="empty" style="padding:8px">no goods match</div>`;
}

// keyboard nav while the dropdown is open: arrows move, Enter picks, Esc closes
function pfGoodsKey(e) {
  const box = $("#pf-goods-results");
  const open = box && box.style.display !== "none";
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    e.preventDefault();
    if (!open) { platformGoodsSearch(); return; }
    if (!pfGoods.length) return;
    pfGoodsIdx = (pfGoodsIdx + (e.key === "ArrowDown" ? 1 : -1) + pfGoods.length) % pfGoods.length;
    pfGoodsPaint();
  } else if (e.key === "Enter") {
    if (open && pfGoodsIdx >= 0 && pfGoods[pfGoodsIdx]) { e.preventDefault(); platformPickGoods(pfGoods[pfGoodsIdx].goodsId); }
  } else if (e.key === "Escape") {
    pfGoodsClose();
  }
}

function pfGoodsPaint() {
  document.querySelectorAll("#pf-goods-results .goods-row").forEach((el) =>
    el.classList.toggle("pf-active", Number(el.dataset.i) === pfGoodsIdx));
  const active = document.querySelector(`#pf-goods-results .goods-row[data-i="${pfGoodsIdx}"]`);
  if (active) active.scrollIntoView({ block: "nearest" });
}

function pfGoodsClose() {
  const box = $("#pf-goods-results");
  if (box) box.style.display = "none";
  pfGoodsIdx = -1;
}

function platformPickGoods(id) {
  const g = pfGoods.find((x) => x.goodsId === id);
  if (!g) return;
  const inp = document.getElementById("pi-goods");
  if (inp) inp.value = String(id);
  const main = g.items[0];
  const chip = $("#pf-goods-picked");
  if (chip) {
    const label = `${esc(main?.name || g.name)} <span class="mono">#${g.goodsId}</span>${g.items.length > 1 ? ` · ${g.items.length}-item bundle` : ""}`;
    chip.innerHTML = (main?.icon
      ? `<img class="entity-icon" style="width:18px;height:18px;vertical-align:-4px" loading="lazy" src="/api/icon?name=${encodeURIComponent(main.icon)}" onerror="this.style.display='none'"> `
      : "") + label;
  }
  pfGoodsClose();
}

// close the dropdown when clicking anywhere outside it
document.addEventListener("click", (e) => {
  const wrap = document.getElementById("pf-goods-wrap");
  if (wrap && !wrap.contains(e.target)) pfGoodsClose();
  ["sku", "ml"].forEach((s) => {
    const inp = document.getElementById(`${s}-isearch`);
    const drop = document.getElementById(`${s}-idrop`);
    if (drop && drop.style.display !== "none" && inp && !inp.contains(e.target) && !drop.contains(e.target)) pfItemClose();
  });
});

/* ---- itemdata item dropdown (shared by Goods editor + mail) ---- */
let pfItems = [];
let pfItemsIdx = -1;
let pfItemsTimer = null;
let pfItemsReq = 0;
let pfItemsScope = "sku";

function pfItemDebounce(scope) {
  clearTimeout(pfItemsTimer);
  pfItemsScope = scope;
  const q = pfVal(`${scope}-isearch`) || "";
  if (!q.trim()) { pfItemClose(); return; }
  pfItemsTimer = setTimeout(platformItemSearch, 250);
}

async function platformItemSearch() {
  const scope = pfItemsScope;
  const q = pfVal(`${scope}-isearch`) || "";
  const box = $(`#${scope}-idrop`);
  if (!box) return;
  box.style.display = "block";
  box.innerHTML = `<div class="empty" style="padding:8px">searching…</div>`;
  const reqId = ++pfItemsReq;
  const r = await API.get(`/api/platform/items?search=${encodeURIComponent(q)}`).catch((e) => null);
  if (reqId !== pfItemsReq) return;
  if (!r || !r.ok) { box.innerHTML = `<div class="empty" style="padding:8px">${esc(r?.error || "search failed")}</div>`; return; }
  pfItems = r.items;
  pfItemsIdx = -1;
  box.innerHTML = r.items.length
    ? r.items.map((it, i) => `<div class="goods-row" data-i="${i}" onclick="pfItemPick(${i})" title="${esc(it.name || "")} (${esc(it.family)})">
        ${it.icon ? `<img class="entity-icon" style="width:28px;height:28px;flex:none" loading="lazy" src="/api/icon?name=${encodeURIComponent(it.icon)}" onerror="this.style.visibility='hidden'">` : ""}
        <div style="flex:1;min-width:0">
          <div style="white-space:nowrap;overflow:hidden;text-overflow:ellipsis"><b>${esc(it.name || it.alias)}</b> <span class="faint mono">${it.id}</span></div>
          <div class="faint" style="font-size:11px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis">${esc(it.alias || "")} · ${esc(it.family)}</div>
        </div>
      </div>`).join("")
    : `<div class="empty" style="padding:8px">no items match</div>`;
}

function pfItemKey(e, scope) {
  pfItemsScope = scope;
  const box = $(`#${scope}-idrop`);
  const open = box && box.style.display !== "none";
  if (e.key === "ArrowDown" || e.key === "ArrowUp") {
    e.preventDefault();
    if (!open) { platformItemSearch(); return; }
    if (!pfItems.length) return;
    pfItemsIdx = (pfItemsIdx + (e.key === "ArrowDown" ? 1 : -1) + pfItems.length) % pfItems.length;
    document.querySelectorAll(`#${scope}-idrop .goods-row`).forEach((el) =>
      el.classList.toggle("pf-active", Number(el.dataset.i) === pfItemsIdx));
    const active = document.querySelector(`#${scope}-idrop .goods-row[data-i="${pfItemsIdx}"]`);
    if (active) active.scrollIntoView({ block: "nearest" });
  } else if (e.key === "Enter") {
    if (open && pfItemsIdx >= 0 && pfItems[pfItemsIdx]) { e.preventDefault(); pfItemPick(pfItemsIdx); }
  } else if (e.key === "Escape") {
    pfItemClose();
  }
}

function pfItemClose() {
  ["sku", "ml"].forEach((s) => {
    const box = $(`#${s}-idrop`);
    if (box) box.style.display = "none";
  });
  pfItemsIdx = -1;
}

function pfItemPick(i) {
  const it = pfItems[i];
  if (!it) return;
  const chip = (sel) =>
    (it.icon ? `<img class="entity-icon" style="width:18px;height:18px;vertical-align:-4px" loading="lazy" src="/api/icon?name=${encodeURIComponent(it.icon)}" onerror="this.style.display='none'"> ` : "") + sel;
  if (pfItemsScope === "sku") {
    $("#sku-picked").innerHTML = chip(`<b>${esc(it.name || it.alias)}</b> <span class="mono">${it.id}</span> · ${esc(it.alias || "")} · ${esc(it.family)}`);
    const nameInp = document.getElementById("sku-name");
    if (nameInp && !nameInp.value.trim()) nameInp.value = it.name || it.alias || String(it.id);
    window._pfSkuItem = it;
  } else {
    $("#ml-ipicked").innerHTML = chip(`<b>${esc(it.name || it.alias)}</b> <span class="mono">${it.id}</span> · ${esc(it.family)}`);
    window._pfMailItem = it;
  }
  pfItemClose();
}

/* ---- mail recipient picker ---- */
async function platformCharSearch(accountId) {
  const q = accountId ? "" : (pfVal("ml-csearch") || "");
  if (!accountId && !q.trim()) return;
  $("#ml-cresults").innerHTML = `<div class="empty">searching…</div>`;
  const url = accountId
    ? `/api/platform/characters?accountId=${encodeURIComponent(accountId)}`
    : `/api/platform/characters?search=${encodeURIComponent(q)}`;
  const r = await API.get(url).catch(() => null);
  if (!r || !r.ok) { $("#ml-cresults").innerHTML = `<div class="empty">${esc(r?.error || "search failed")}</div>`; return; }
  window._pfChars = r.characters;
  $("#ml-cresults").innerHTML = r.characters.length
    ? r.characters.map((c, i) => `<div class="goods-row" style="display:flex;gap:8px;padding:3px 2px;border-bottom:1px solid rgba(128,128,128,.2)" onclick="platformCharPick(${i})">
        <div style="flex:1"><b>${esc(c.name)}</b> <span class="faint">world ${esc(c.worldId)} · lv ${esc(c.level)} · pcid ${esc(c.pcid)}</span></div>
        <span class="faint" style="font-size:11px;align-self:center">${esc(c.lastPlay || "")}</span>
      </div>`).join("")
    : `<div class="empty">no characters${accountId ? " on this account" : ""}</div>`;
}

function platformCharPick(i) {
  const c = (window._pfChars || [])[i];
  if (!c) return;
  window._pfMailChar = c;
  $("#ml-cpicked").innerHTML = `<b>${esc(c.name)}</b> · pcid ${esc(c.pcid)} · world ${esc(c.worldId)} · lv ${esc(c.level)}`;
}

/* ---- actions ---- */
async function platformSku(dryRun) {
  const it = window._pfSkuItem;
  if (!it) { toast("No item", "search and pick an itemdata item first", "warn"); return; }
  if (!dryRun && !confirm(`Create a GoodsDb SKU for "${it.name || it.alias}" (${it.id})?`)) return;
  const r = await API.send("POST", "/api/platform/goods-sku", {
    itemId: Number(it.id), name: pfVal("sku-name") || null, quantity: Number(pfVal("sku-qty")) || 1,
    goodsId: Number(pfVal("sku-gid")) || null, dryRun,
  }).catch((e) => ({ ok: false, error: e.message }));
  if (r.dryRun) {
    toast("SKU plan", `goodsId ${r.plan.goodsId} · platform item ${r.plan.itemId} · key ${r.plan.gameItemKey}\n${r.plan.name} ×${r.plan.quantity}${r.plan.reusedExistingItem ? " (reuses an existing platform item)" : ""}`, "warn", 9000);
    return;
  }
  toast(r.ok ? `SKU ${r.plan.goodsId} created` : "SKU failed",
    r.ok ? `type GoodsId ${r.plan.goodsId} into Send item — it works immediately (created through GoodsSrv). Appears in the picker once the catalog cache refreshes (≤5 min).` : (JSON.stringify(r.item?.gate || r.goods?.gate || r.error || "")),
    r.ok ? "ok" : "err", 10000);
}

async function platformMail(dryRun) {
  const c = window._pfMailChar;
  if (!c) { toast("No recipient", "find and select a character first", "warn"); return; }
  const it = window._pfMailItem;
  const money = Number(pfVal("ml-money")) || 0;
  if (!it && !money) { toast("Empty mail", "pick an item or set gold", "warn"); return; }
  if (!dryRun && !confirm(`Send mail to ${c.name} (${it ? `${it.name || it.alias} ×${pfVal("ml-amount") || 1}` : "no item"}${money ? `, ${money.toLocaleString()} gold` : ""})?`)) return;
  const r = await API.send("POST", "/api/platform/mail", {
    pcid: Number(c.pcid), itemId: it ? Number(it.id) : null, amount: Number(pfVal("ml-amount")) || 1,
    money: money || null, title: pfVal("ml-title") || null, message: pfVal("ml-msg") || null, dryRun,
  }).catch((e) => ({ ok: false, error: e.message }));
  if (r.dryRun) {
    const p = r.plan;
    toast("Mail plan", `post ${p.postId} → ${p.recipient.name} (world ${p.recipient.worldId}, pcid ${p.recipient.pcid})\n${p.item ? `${p.item.name} ×${p.item.amount}` : ""}${p.money ? `${p.item ? " + " : ""}${Number(p.money).toLocaleString()} gold` : ""}\ntitle: ${p.title}`, "warn", 10000);
    return;
  }
  toast(r.ok ? `Mail ${r.plan.postId} queued` : "Mail failed", r.ok ? r.note : (r.error || ""), r.ok ? "ok" : "err", 10000);
}

async function platformReset(dryRun) {
  if (!platformAccount) return;
  const uid = platformAccount.userId;
  if (!dryRun && !confirm("Rebuild this account with the new password and relink every UserId-keyed row?")) return;
  const r = await API.send("POST", "/api/platform/reset-password", {
    userId: uid, newPassword: document.getElementById("pr-pass").value, dryRun: dryRun === true,
  }).catch((e) => ({ ok: false, error: e.message }));
  if (r.dryRun) {
    const rows = (r.wouldRelink || []).map((t) => `${t.db}.${t.table}: ${t.rows}`).join("\n");
    toast("Reset plan", `${r.loginName}\n${rows || "(no linked rows)"}`, "warn", 12000);
    return;
  }
  const lines = (r.relinked || []).map((t) => `${t.db}.${t.table}: ${t.rows}${t.error ? " ERROR " + t.error : ""}`).join("\n");
  toast(r.ok ? "Password reset" : "Reset failed", `new user ${r.newUserId || "?"}\n${lines}`, r.ok ? "ok" : "err", 12000);
  if (r.ok) { platformAccount = null; platformSearch(); platformRenderForms(); }
}

/* ---------------- raw tables (compact generic browser) ---------------- */
function renderTablesView() {
  $("#main").innerHTML = `
    <div class="toolbar"><h2>Raw tables</h2>
      <input type="search" id="tbl-search" placeholder="Search 19k tables…" oninput="debounceTables(this.value)"></div>
    <div class="card"><div id="tbl-list" class="loading-block"><div class="skeleton"></div><div class="skeleton" style="width:60%"></div></div></div>`;
  debounceTables("");
}
let tblTimer;
function debounceTables(q) { clearTimeout(tblTimer); tblTimer = setTimeout(() => loadTables(q), 300); }
async function loadTables(q) {
  const tables = await API.get(`/api/tables?search=${encodeURIComponent(q)}`);
  const el = $("#tbl-list");
  if (!el) return;
  el.className = "";
  el.innerHTML = `<table class="grid"><tbody>
    ${tables.slice(0, 300).map((t) => `<tr onclick="openRawTable('${esc(typeof t === "string" ? t : t.table || t.name)}')">
      <td class="mono">${esc(typeof t === "string" ? t : t.table || t.name)}</td></tr>`).join("")}
  </tbody></table>
  ${tables.length > 300 ? `<div class="dim" style="padding:10px">…${tables.length - 300} more, keep typing to narrow down.</div>` : ""}`;
}
async function openRawTable(table) {
  // Raw (blob) tables: xmldat_* nested-XML families -- show the XML itself, editable.
  if (table.startsWith("xmldat_")) return openRawBlobTable(table);
  const rows = await API.get(`/api/tables/${encodeURIComponent(table)}/rows?limit=100`);
  const cols = rows.previewCols || [];
  const html = `
    <div class="toolbar"><h2 class="mono">${esc(table)}</h2>
      <button class="btn" onclick="renderTablesView()">‹ back</button>
      <button class="btn" onclick="exportRawTable('${esc(table)}')">Export to working tree</button></div>
    <div class="card"><div style="max-height:calc(100vh - 190px);overflow:auto">
    <table class="grid">
      <thead><tr>${(cols.length ? cols : Object.keys(rows.rows?.[0] || { row: "" })).map((c) => `<th>${esc(c)}</th>`).join("")}</tr></thead>
      <tbody>${(rows.rows || []).map((r) => `<tr onclick='alert(JSON.stringify(${JSON.stringify(r).replace(/'/g, "&#39;")}))'>
        ${Object.entries(r).map(([k, v]) => `<td class="mono truncate">${esc(v ?? "")}</td>`).join("")}</tr>`).join("")}
      </tbody></table></div></div>`;
  $("#main").innerHTML = html;
}
async function exportRawTable(table) {
  try {
    const r = await API.send("POST", `/api/tables/${encodeURIComponent(table)}/export`);
    toast(r.ok ? "Exported" : "Export failed", `${r.exportedTo || ""}\n${r.note || r.output || ""}`, r.ok ? "ok" : "err", 7000);
  } catch (e) { toast("Export failed", e.message, "err"); }
}

/* ---------------- raw blob tables (xmldat_*) ---------------- */
async function openRawBlobTable(table) {
  $("#main").innerHTML = `<div class="loading-block"><div class="skeleton"></div><div class="skeleton" style="width:70%"></div></div>`;
  let d;
  try { d = await API.get(`/api/raw-table/${encodeURIComponent(table)}`); }
  catch (e) { $("#main").innerHTML = `<div class="empty">⚠️ ${esc(e.message)}</div>`; return; }
  $("#main").innerHTML = `
    <div class="toolbar"><h2 class="mono">${esc(table)}</h2>
      <button class="btn" onclick="renderTablesView()">‹ back</button>
      <button class="btn" onclick="saveRawBlob('${esc(table)}')">Save (DB + source file)</button></div>
    <div class="dim" style="padding:0 2px 8px;font-size:12px">nested XML — editing writes the blob AND ${esc(d.sourcePath || "?")}; the next client rebuild ships it.</div>
    <div class="card" style="padding:0">
      <textarea id="raw-xml" spellcheck="false" style="width:100%;height:calc(100vh - 210px);background:var(--bg);color:var(--text);border:0;padding:12px;font-family:Consolas,monospace;font-size:12px;resize:none;outline:none">${esc(d.content)}</textarea>
    </div>`;
}
async function saveRawBlob(table) {
  const content = $("#raw-xml")?.value;
  if (content === undefined) return;
  try {
    const r = await API.send("PUT", `/api/raw-table/${encodeURIComponent(table)}`, { content });
    toast("Saved", r.sourcePath || table);
  } catch (e) { toast("Save failed", e.message, "err", 8000); }
}

/* ---------------- boot ---------------- */
(async function boot() {
  await refreshOverview();
  if (!location.hash) location.hash = "#/dashboard";
  await route();
})();
