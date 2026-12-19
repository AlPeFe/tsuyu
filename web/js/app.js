/**
 * tsuyu Web App — simple static UI backed directly by the .NET 10 server REST API (/api/*).
 * Zero frameworks, zero GitHub PAT in browser storage.
 */

const API_KEY_STORAGE = "tsuyu_api_key_v1";
const STATE_CACHE_KEY = "tsuyu_state_cache_v1";
let isQuickSaving = false;
let busyCount = 0;
let bgPending = 0;
let bgLabel = "";
let eventSource = null;
const busyLabels = [];

function renderBusyUi(lastOk = true) {
  const totalActive = busyCount > 0 || bgPending > 0;
  $("topProgress").classList.toggle("active", totalActive);
  if (busyCount > 0) {
    $("busyText").textContent = busyLabels[busyLabels.length - 1] || "trabajando…";
    $("busyBadge").hidden = false;
    setLed("busy");
  } else if (bgPending > 0) {
    const suffix = bgLabel ? `: ${bgLabel}` : "";
    $("busyText").textContent = `2º plano (${bgPending})${suffix}`;
    $("busyBadge").hidden = false;
    setLed("busy");
  } else {
    $("busyBadge").hidden = true;
    setLed(lastOk ? "ok" : "err");
  }
}

function startBusy(label = "trabajando…") {
  busyCount++;
  busyLabels.push(label);
  renderBusyUi(true);
}

function endBusy(ok = true) {
  busyCount = Math.max(0, busyCount - 1);
  busyLabels.pop();
  renderBusyUi(ok);
}

function connectEvents() {
  if (eventSource) { try { eventSource.close(); } catch {} eventSource = null; }
  const key = getApiKey();
  const url = key ? `/api/events?key=${encodeURIComponent(key)}` : "/api/events";
  try {
    eventSource = new EventSource(url);
    eventSource.onmessage = async (ev) => {
      try {
        const msg = JSON.parse(ev.data);
        if (msg.type === "queue") {
          bgPending = Number(msg.pending || 0);
          bgLabel = msg.label || "";
          renderBusyUi(true);
        } else if (msg.type === "state_updated") {
          const data = await api("/api/state", { silent: true });
          applyStateData(data);
          try { localStorage.setItem(STATE_CACHE_KEY, JSON.stringify(data)); } catch {}
          if (state.selected && msg.bookmarkId && state.selected.id === msg.bookmarkId) {
            const fresh = await api(`/api/bookmarks/${encodeURIComponent(msg.bookmarkId)}?includeSnapshot=true`, { silent: true });
            state.selected = fresh;
            state.selectedSnapshot = fresh.snapshotMarkdown || null;
            renderInspector();
          }
        } else if (msg.type === "error") {
          toast(`sync en 2º plano: ${msg.message || "error"}`, 4500);
        }
      } catch {}
    };
  } catch {}
}

async function withButtonBusy(btn, busyText, fn) {
  if (!btn || btn.disabled) return;
  const orig = btn.innerHTML;
  btn.disabled = true;
  btn.innerHTML = `<span class="spinner"></span> ${esc(busyText)}`;
  try {
    return await fn();
  } catch (err) {
    toast(`error: ${err.message}`);
  } finally {
    btn.disabled = false;
    btn.innerHTML = orig;
  }
}

const state = {
  repo: "",
  branch: "main",
  headSha: "",
  config: { ui: { theme: "light", viewMode: "list", sortBy: "created_desc" }, agent: { mode: "hybrid", llm: {} }, extension: {} },
  collections: [],
  filters: [],
  items: [],
  activeView: "all",
  activeTag: null,
  query: "",
  selected: null,
  selectedSnapshot: null,
  bulkMode: false,
  bulkIds: new Set(),
  encoderConfigured: false,
};

const $ = (id) => document.getElementById(id);

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

function toast(msg, ms = 3000) {
  const el = $("toast");
  el.textContent = msg;
  el.classList.add("show");
  clearTimeout(toast._t);
  toast._t = setTimeout(() => el.classList.remove("show"), ms);
}

function getApiKey() {
  return localStorage.getItem(API_KEY_STORAGE) || "";
}

function setApiKey(k) {
  if (!k) localStorage.removeItem(API_KEY_STORAGE);
  else localStorage.setItem(API_KEY_STORAGE, k.trim());
}

function setLed(mode) {
  const led = $("led");
  led.className = `led ${mode === "err" ? "err" : mode === "busy" ? "busy" : ""}`;
}

async function api(path, { method = "GET", body = null, label = null, silent = false } = {}) {
  const headers = {};
  const key = getApiKey();
  if (key) headers.Authorization = `Bearer ${key}`;
  if (body !== null) headers["Content-Type"] = "application/json";

  const opLabel = label || (method === "GET" ? "cargando…" : "guardando…");
  if (!silent) startBusy(opLabel);
  let ok = false;
  try {
    const resp = await fetch(path, {
      method,
      headers,
      body: body !== null ? JSON.stringify(body) : undefined,
      cache: "no-store",
    });

    if (resp.status === 401) {
      openApiKeyModal("El servidor requiere TSUYU_API_KEY.");
      throw new Error("No autorizado (401)");
    }

    const text = await resp.text();
    let data = null;
    try { data = text ? JSON.parse(text) : null; } catch { data = text; }
    if (!resp.ok) throw new Error((data && data.error) || text || `HTTP ${resp.status}`);
    ok = true;
    return data;
  } finally {
    if (!silent) endBusy(ok);
  }
}

function applyThemeAndUi() {
  const ui = state.config.ui || {};
  const theme = ui.theme === "dark" ? "dark" : "light";
  document.documentElement.dataset.theme = theme;
  document.documentElement.style.colorScheme = theme;
  const themeColor = theme === "dark" ? "#141513" : "#d9dad3";
  for (const m of document.querySelectorAll('meta[name="theme-color"]')) {
    m.setAttribute("content", themeColor);
  }
  $("btnTheme").textContent = theme === "dark" ? "dark" : "putty";
  $("sortSelect").value = ui.sortBy || "created_desc";
  $("viewSelect").value = ui.viewMode || "list";
  $("bmGrid").className = `bm-grid mode-${ui.viewMode || "list"}`;
}

async function saveUiPref(patch) {
  state.config.ui = { ...(state.config.ui || {}), ...patch };
  applyThemeAndUi();
  try {
    await api("/api/config?async=true", { method: "PUT", body: state.config, silent: true });
  } catch (err) {
    toast(`error: ${err.message}`);
  }
}

function applyStateData(data) {
  state.repo = data.repo || "";
  state.branch = data.branch || "main";
  state.headSha = data.headSha || "";
  state.config = data.config || state.config;
  state.collections = data.collections || [];
  state.filters = data.filters || [];
  state.items = data.items || [];
  $("repoHeader").textContent = `${state.repo} @ ${state.headSha.slice(0, 7)}`;
  $("repoFoot").textContent = `${state.repo} (${state.branch})`;
  applyThemeAndUi();
  renderAll();
}

function hydrateCachedState() {
  try {
    const raw = localStorage.getItem(STATE_CACHE_KEY);
    if (!raw) return;
    const data = JSON.parse(raw);
    if (data && Array.isArray(data.items)) applyStateData(data);
  } catch {}
}

function upsertBookmarkInUi(bm, headSha) {
  if (!bm || !bm.id) return;
  const entry = {
    id: bm.id,
    url: bm.url || "",
    urlHash: bm.urlHash || "",
    domain: bm.domain || "",
    title: bm.title || bm.url || "Sin título",
    excerpt: (bm.excerpt || "").slice(0, 280),
    collectionId: bm.collectionId || "unsorted",
    tags: bm.tags || [],
    type: bm.type || "link",
    source: bm.source || "web",
    fileKind: bm.fileKind || null,
    cover: bm.cover || "",
    thumbnailPath: bm.thumbnailPath || null,
    favicon: bm.favicon || "",
    favorite: Boolean(bm.favorite),
    trashed: Boolean(bm.trashed),
    broken: Boolean(bm.broken),
    highlightCount: (bm.highlights || []).length,
    firstHighlight: (bm.highlights || [])[0]?.text?.slice(0, 140) || null,
    hasNote: Boolean((bm.note || "").trim()),
    hasSnapshot: Boolean(bm.snapshotPath),
    created: bm.created || new Date().toISOString(),
    updated: bm.updated || new Date().toISOString(),
  };
  const rest = state.items.filter((x) => x.id !== entry.id);
  state.items = [entry, ...rest];
  if (headSha) {
    state.headSha = headSha;
    $("repoHeader").textContent = `${state.repo} @ ${state.headSha.slice(0, 7)}`;
  }
  try {
    localStorage.setItem(STATE_CACHE_KEY, JSON.stringify({
      repo: state.repo, branch: state.branch, headSha: state.headSha,
      config: state.config, collections: state.collections, filters: state.filters, items: state.items,
    }));
  } catch {}
  renderAll();
}

async function syncState(forceRemote = false) {
  setLed("busy");
  try {
    const data = await api(forceRemote ? "/api/sync" : "/api/state", { method: forceRemote ? "POST" : "GET" });
    applyStateData(data);
    try { localStorage.setItem(STATE_CACHE_KEY, JSON.stringify(data)); } catch {}
    fetch("/api/health", { cache: "no-store" })
      .then((r) => (r.ok ? r.json() : null))
      .then((h) => { if (h) state.encoderConfigured = Boolean(h.encoderConfigured); })
      .catch(() => {});
    if (!eventSource) connectEvents();
    renderBusyUi(true);
  } catch (err) {
    setLed("err");
    $("repoHeader").textContent = `sin conexión (${err.message})`;
  }
}

function filterItems() {
  const tokens = (state.query || "").trim().match(/"[^"]+"|\S+/g) || [];
  const terms = [], tags = [], types = [], sources = [], fileKinds = [], domains = [], flags = new Set();
  for (const tok of tokens) {
    const raw = tok.replace(/^"|"$/g, "");
    const low = raw.toLowerCase();
    if (raw.startsWith("#") && raw.length > 1) tags.push(low.slice(1));
    else if (low.includes(":")) {
      const [k, ...r] = low.split(":");
      const v = r.join(":");
      if (k === "tag") tags.push(v);
      else if (k === "type") types.push(v);
      else if (k === "source" || k === "src") sources.push(v);
      else if (k === "file" || k === "filekind") fileKinds.push(v);
      else if (k === "domain" || k === "site") domains.push(v);
      else if (k === "is" || k === "has") flags.add(`${k}:${v}`);
      else terms.push(low);
    } else terms.push(low);
  }
  if (state.activeTag) tags.push(state.activeTag.toLowerCase());

  const out = state.items.filter((i) => {
    if (state.activeView === "trash") { if (!i.trashed) return false; }
    else if (i.trashed) return false;

    if (state.activeView === "unsorted" && i.collectionId !== "unsorted") return false;
    if (state.activeView === "favorites" && !i.favorite) return false;
    if (state.activeView === "highlights" && (i.highlightCount || 0) <= 0) return false;
    if (state.activeView.startsWith("col:") && i.collectionId !== state.activeView.slice(4)) return false;

    const itags = (i.tags || []).map((t) => t.toLowerCase());
    if (tags.length && !tags.every((t) => itags.includes(t))) return false;
    if (types.length && !types.includes((i.type || "link").toLowerCase())) return false;
    if (sources.length && !sources.includes((i.source || "web").toLowerCase())) return false;
    if (fileKinds.length && !fileKinds.includes((i.fileKind || "").toLowerCase())) return false;
    if (domains.length && !domains.some((d) => (i.domain || "").toLowerCase().includes(d))) return false;
    if (flags.has("is:favorite") && !i.favorite) return false;
    if (flags.has("is:untagged") && itags.length > 0) return false;
    if (flags.has("has:highlights") && (i.highlightCount || 0) <= 0) return false;
    if (flags.has("has:note") && !i.hasNote) return false;
    if (flags.has("has:snapshot") && !i.hasSnapshot) return false;

    if (terms.length) {
      const hay = `${i.title} ${i.url} ${i.domain} ${i.excerpt} ${itags.join(" ")}`.toLowerCase();
      if (!terms.every((t) => hay.includes(t))) return false;
    }
    return true;
  });

  const sortBy = state.config.ui?.sortBy || "created_desc";
  const sorters = {
    created_desc: (a, b) => (b.created || "").localeCompare(a.created || ""),
    created_asc: (a, b) => (a.created || "").localeCompare(b.created || ""),
    title_asc: (a, b) => (a.title || "").localeCompare(b.title || "", undefined, { sensitivity: "base" }),
    title_desc: (a, b) => (b.title || "").localeCompare(a.title || "", undefined, { sensitivity: "base" }),
    domain_asc: (a, b) => (a.domain || "").localeCompare(b.domain || "", undefined, { sensitivity: "base" }),
  };
  out.sort(sorters[sortBy] || sorters.created_desc);
  return out;
}

function renderAll() {
  renderSidebar();
  renderGrid();
}

function renderSidebar() {
  const active = state.items.filter((i) => !i.trashed);
  const trashed = state.items.filter((i) => i.trashed);

  const sys = [
    { id: "all", code: "ALL", label: "Todos", count: active.length },
    { id: "unsorted", code: "INB", label: "Sin ordenar", count: active.filter((i) => i.collectionId === "unsorted").length },
    { id: "favorites", code: "FAV", label: "Favoritos", count: active.filter((i) => i.favorite).length },
    { id: "highlights", code: "HL", label: "Destacados", count: active.filter((i) => (i.highlightCount || 0) > 0).length },
    { id: "trash", code: "DEL", label: "Papelera", count: trashed.length },
  ];

  $("systemNav").innerHTML = sys
    .map(
      (s) => `<button class="nav-btn ${state.activeView === s.id && !state.activeTag ? "active" : ""}" data-view="${s.id}">
        <span class="pill">${s.code}</span>
        <span class="nav-label">${esc(s.label)}</span>
        <span class="nav-count">${s.count}</span>
      </button>`
    )
    .join("");

  const parents = state.collections.filter((c) => !c.parentId);
  const children = new Map();
  for (const c of state.collections) {
    if (c.parentId) {
      if (!children.has(c.parentId)) children.set(c.parentId, []);
      children.get(c.parentId).push(c);
    }
  }
  const ordered = [];
  for (const p of parents) {
    ordered.push({ ...p, nested: false });
    for (const ch of children.get(p.id) || []) ordered.push({ ...ch, nested: true });
  }
  const seen = new Set(ordered.map((x) => x.id));
  for (const c of state.collections) if (!seen.has(c.id)) ordered.push({ ...c, nested: false });

  $("collectionsNav").innerHTML = ordered
    .map((c) => {
      const cnt = active.filter((i) => i.collectionId === c.id).length;
      const vid = `col:${c.id}`;
      const pillClass = c.pill ? `pill-${esc(c.pill)}` : "pill-teal";
      return `<button class="nav-btn ${c.nested ? "nested" : ""} ${state.activeView === vid ? "active" : ""}" data-view="${vid}">
        <span class="pill ${pillClass}">${esc(c.icon || "ARC")}</span>
        <span class="nav-label">${esc(c.title)}</span>
        <span class="nav-count">${cnt}</span>
      </button>`;
    })
    .join("");

  $("filtersNav").innerHTML = state.filters
    .map(
      (f) => `<button class="nav-btn" data-fq="${esc(f.query)}">
        <span class="pill">${esc(f.tag || "FLT")}</span>
        <span class="nav-label">${esc(f.name)}</span>
      </button>`
    )
    .join("");

  const tagCounts = new Map();
  for (const i of active) for (const t of i.tags || []) tagCounts.set(t, (tagCounts.get(t) || 0) + 1);
  const sortedTags = Array.from(tagCounts.entries()).sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]));
  $("tagsNav").innerHTML = sortedTags.length
    ? sortedTags.map(([t, n]) => `<button class="tag-chip ${state.activeTag === t ? "active" : ""}" data-tag="${esc(t)}">#${esc(t)} (${n})</button>`).join("")
    : `<span style="font-size:11.5px;color:var(--muted)">sin etiquetas</span>`;

  $("bulkCol").innerHTML =
    `<option value="unsorted">Sin ordenar</option>` +
    state.collections.map((c) => `<option value="${esc(c.id)}">${esc(c.title)}</option>`).join("");
}

function viewHeading() {
  if (state.activeTag) return `#${state.activeTag.toUpperCase()}`;
  const map = { all: "TODOS", unsorted: "SIN ORDENAR", favorites: "FAVORITOS", highlights: "DESTACADOS", trash: "PAPELERA" };
  if (map[state.activeView]) return map[state.activeView];
  if (state.activeView.startsWith("col:")) {
    const col = state.collections.find((c) => c.id === state.activeView.slice(4));
    return (col?.title || "COLECCIÓN").toUpperCase();
  }
  return "MARCADORES";
}

function thumbUrlFor(item) {
  if (item.thumbnailPath) {
    const key = getApiKey();
    const q = key ? `?key=${encodeURIComponent(key)}` : "";
    return `/api/thumbnails/${encodeURIComponent(item.id)}${q}`;
  }
  return item.cover || "";
}

function renderThumbHtml(item) {
  const src = thumbUrlFor(item);
  const shortDom = (item.domain || "web").split(".")[0].slice(0, 8);
  const fallback = `<div class="bm-thumb-fallback">${item.favicon ? `<img src="${esc(item.favicon)}" alt="" onerror="this.remove()" />` : ""}<span>${esc(shortDom)}</span></div>`;
  if (!src) return `<div class="bm-thumb">${fallback}</div>`;
  return `<div class="bm-thumb"><img class="bm-cover" src="${esc(src)}" alt="" loading="lazy" onerror="this.parentElement.innerHTML='${fallback.replace(/'/g, "\\'")}'" /></div>`;
}

function renderGrid() {
  const list = filterItems();
  $("viewTitle").textContent = viewHeading();
  $("viewCount").textContent = String(list.length);
  const colMap = new Map(state.collections.map((c) => [c.id, c]));

  if (!list.length) {
    $("bmGrid").innerHTML = `<div class="empty" style="grid-column:1/-1">Sin elementos en esta vista. Pulsa <strong>+ Añadir</strong> (o la tecla <strong>n</strong>) para guardar una URL o nota.</div>`;
    return;
  }

  $("bmGrid").innerHTML = list
    .map((item) => {
      const col = colMap.get(item.collectionId);
      const sel = state.bulkMode ? state.bulkIds.has(item.id) : state.selected?.id === item.id;
      return `<article class="bm-card ${sel ? "selected" : ""}" data-id="${esc(item.id)}">
        ${renderThumbHtml(item)}
        <div class="bm-body">
          <div class="bm-title-row">
            ${state.bulkMode ? `<input type="checkbox" ${state.bulkIds.has(item.id) ? "checked" : ""} />` : ""}
            ${item.favicon ? `<img class="bm-favicon" src="${esc(item.favicon)}" alt="" onerror="this.remove()" />` : ""}
            <div class="bm-title">${item.favorite ? "★ " : ""}${esc(item.title)}</div>
          </div>
          ${item.firstHighlight ? `<div class="bm-hl-snippet">${esc(item.firstHighlight)}</div>` : ""}
          ${item.excerpt ? `<div class="bm-excerpt">${esc(item.excerpt)}</div>` : ""}
          ${(item.tags || []).length ? `<div class="bm-tags">${item.tags.slice(0, 5).map((t) => `<span class="tag-badge">#${esc(t)}</span>`).join("")}</div>` : ""}
          <div class="bm-meta">
            ${col ? `<span class="pill pill-${esc(col.pill || "teal")}">${esc(col.icon || col.id)}</span>` : `<span class="pill">INB</span>`}
            <span>${esc(item.domain)}</span>
            ${item.highlightCount ? `<span>hl:${item.highlightCount}</span>` : ""}
            ${item.hasSnapshot ? `<span>md</span>` : ""}
            <span>${esc((item.created || "").slice(0, 10))}</span>
            ${item.url ? `<a href="${esc(item.url)}" target="_blank" rel="noopener" style="margin-left:auto" onclick="event.stopPropagation()">abrir ↗</a>` : ""}
          </div>
        </div>
      </article>`;
    })
    .join("");
}

async function openInspector(id) {
  const preview = state.items.find((x) => x.id === id);
  $("workspace").classList.add("inspector-open");
  if (preview) {
    $("inspector").innerHTML = `
      <div class="modal-hdr"><h2>detalle</h2><button id="btnCloseInsp" class="key key-sm">x</button></div>
      <div style="display:flex;align-items:center;gap:8px;padding:12px 0;color:var(--muted);font-size:12px">
        <span class="spinner"></span> cargando detalle de <strong>${esc(preview.title)}</strong>…
      </div>`;
    $("btnCloseInsp").onclick = closeInspector;
  }
  try {
    const bm = await api(`/api/bookmarks/${encodeURIComponent(id)}?includeSnapshot=true`, { label: "cargando detalle…" });
    state.selected = bm;
    state.selectedSnapshot = bm.snapshotMarkdown || null;
    renderInspector();
    renderGrid();
  } catch (err) {
    toast(`error: ${err.message}`);
  }
}

function closeInspector() {
  state.selected = null;
  state.selectedSnapshot = null;
  $("workspace").classList.remove("inspector-open");
  renderGrid();
}

function renderInspector() {
  const bm = state.selected;
  if (!bm) return;
  const colOpts = `<option value="unsorted" ${bm.collectionId === "unsorted" ? "selected" : ""}>Sin ordenar</option>` +
    state.collections.map((c) => `<option value="${esc(c.id)}" ${bm.collectionId === c.id ? "selected" : ""}>${esc(c.title)}</option>`).join("");
  const types = ["link", "article", "video", "image", "document", "audio", "note", "file"];
  const thumbSrc = thumbUrlFor(bm);
  const extractedEntries = bm.agent?.extracted && typeof bm.agent.extracted === "object"
    ? Object.entries(bm.agent.extracted).filter(([, v]) => v !== null && v !== "" && (!Array.isArray(v) || v.length > 0))
    : [];
  const extractedHtml = extractedEntries.length
    ? `<div class="field"><label>datos extraídos${bm.agent?.contentKind ? ` · ${esc(bm.agent.contentKind)}` : ""}</label><div class="extracted-box">${extractedEntries.map(([k, v]) => `<div class="extracted-row"><span class="extracted-key">${esc(k)}</span><span>${esc(Array.isArray(v) ? v.join(", ") : String(v))}</span></div>`).join("")}</div></div>`
    : "";

  $("inspector").innerHTML = `
    <div class="modal-hdr">
      <div style="display:flex;align-items:center;gap:6px">
        <h2>detalle</h2>
        ${bm.source ? `<span class="pill">${esc(bm.source)}</span>` : ""}
      </div>
      <div style="display:flex;gap:6px">
        ${bm.url ? `<button id="btnRecapture" class="key key-sm" title="Capturar mini vista previa">captura</button>` : ""}
        ${state.repo ? `<a class="key key-sm" href="https://github.com/${esc(state.repo)}/blob/${esc(state.branch)}/bookmarks/items/${esc(bm.id)}.json" target="_blank" rel="noopener">github ↗</a>` : ""}
        <button id="btnCloseInsp" class="key key-sm">x</button>
      </div>
    </div>
    ${thumbSrc ? `<div class="insp-thumb-wrap"><img src="${esc(thumbSrc)}" alt="" onerror="this.parentElement.remove()" /></div>` : ""}
    <div class="field"><label>título</label><input id="iTitle" class="input" value="${esc(bm.title)}" /></div>
    <div class="field"><label>url</label><input id="iUrl" class="input" value="${esc(bm.url)}" /></div>
    <div class="row">
      <div class="field"><label>colección</label><select id="iCol" class="select">${colOpts}</select></div>
      <div class="field"><label>tipo</label><select id="iType" class="select">${types.map((t) => `<option value="${t}" ${bm.type === t ? "selected" : ""}>${t}</option>`).join("")}</select></div>
    </div>
    <div class="field"><label>etiquetas</label><input id="iTags" class="input" value="${esc((bm.tags || []).join(", "))}" /></div>
    ${extractedHtml}
    <div class="field"><label>extracto</label><textarea id="iExcerpt" class="textarea" style="min-height:54px">${esc(bm.excerpt || "")}</textarea></div>
    <div class="field"><label>nota markdown</label><textarea id="iNote" class="textarea">${esc(bm.note || "")}</textarea></div>
    <label style="display:flex;align-items:center;gap:6px"><input id="iFav" type="checkbox" ${bm.favorite ? "checked" : ""} /> favorito</label>
    <div class="row">
      <button id="btnInspAuto" class="key key-sm">clasificar (onnx)</button>
      <button id="btnInspSave" class="key key-sm key-accent">guardar</button>
    </div>
    <div class="field">
      <label>destacados (${(bm.highlights || []).length})</label>
      ${(bm.highlights || []).map((h) => `<div class="hl-card"><div>"${esc(h.text)}"</div><button class="key key-sm" style="align-self:flex-end" data-del-hl="${esc(h.id)}">quitar</button></div>`).join("") || `<span style="font-size:11.5px;color:var(--muted)">sin destacados</span>`}
      <div class="row" style="margin-top:4px">
        <input id="iNewHl" class="input" placeholder="añadir texto destacado…" />
        <button id="btnAddHl" class="key key-sm" style="flex:0">+</button>
      </div>
    </div>
    ${state.selectedSnapshot ? `<div class="field"><label>copia markdown</label><div class="snapshot-box">${esc(state.selectedSnapshot)}</div></div>` : ""}
    <div class="row">
      ${bm.trashed
        ? `<button id="btnRestore" class="key key-sm">restaurar</button><button id="btnDelPerm" class="key key-sm key-danger">borrar definitivo</button>`
        : `<button id="btnTrash" class="key key-sm key-danger">mover a papelera</button>`}
    </div>
  `;

  $("btnCloseInsp").onclick = closeInspector;

  if ($("btnRecapture")) $("btnRecapture").onclick = () => withButtonBusy($("btnRecapture"), "capturando…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}/thumbnail`, { method: "POST", body: {}, label: "capturando miniatura…" });
    toast("mini captura actualizada en GitHub");
    await syncState();
    openInspector(bm.id);
  });

  $("btnInspAuto").onclick = () => withButtonBusy($("btnInspAuto"), "clasificando…", async () => {
    const sugg = await api("/api/agent/organize", {
      method: "POST",
      label: "clasificando con ONNX…",
      body: {
        url: $("iUrl").value,
        title: $("iTitle").value,
        excerpt: $("iExcerpt").value,
        note: $("iNote").value,
        tags: $("iTags").value.split(",").map((s) => s.trim()).filter(Boolean),
      },
    });
    $("iCol").value = sugg.collectionId;
    $("iTags").value = (sugg.tags || []).join(", ");
    $("iType").value = sugg.type;
    toast(`clasificado (${sugg.engine}): ${sugg.collectionId}`);
  });

  $("btnInspSave").onclick = () => withButtonBusy($("btnInspSave"), "guardando…", async () => {
    const payload = {
      title: $("iTitle").value,
      url: $("iUrl").value,
      collectionId: $("iCol").value,
      type: $("iType").value,
      tags: $("iTags").value.split(",").map((s) => s.trim()).filter(Boolean),
      excerpt: $("iExcerpt").value,
      note: $("iNote").value,
      favorite: $("iFav").checked,
      highlights: bm.highlights || [],
      async: true,
    };
    const res = await api(`/api/bookmarks/${encodeURIComponent(bm.id)}`, { method: "PUT", body: payload, label: "guardando…" });
    state.selected = res.bookmark;
    upsertBookmarkInUi(res.bookmark, res.commit?.commitSha);
    toast("guardado (sincronizando en 2º plano)");
    renderInspector();
  });

  $("btnAddHl").onclick = () => withButtonBusy($("btnAddHl"), "…", async () => {
    const text = $("iNewHl").value.trim();
    if (!text) return;
    bm.highlights = [...(bm.highlights || []), { id: `hl_${Date.now()}`, text, note: "", color: "#f4d35e", created: new Date().toISOString() }];
    const res = await api(`/api/bookmarks/${encodeURIComponent(bm.id)}`, { method: "PUT", body: { highlights: bm.highlights, async: true }, label: "guardando destacado…" });
    state.selected = res.bookmark;
    upsertBookmarkInUi(res.bookmark, res.commit?.commitSha);
    renderInspector();
  });

  for (const b of $("inspector").querySelectorAll("[data-del-hl]")) {
    b.onclick = () => withButtonBusy(b, "…", async () => {
      bm.highlights = (bm.highlights || []).filter((h) => h.id !== b.dataset.delHl);
      const res = await api(`/api/bookmarks/${encodeURIComponent(bm.id)}`, { method: "PUT", body: { highlights: bm.highlights, async: true }, label: "actualizando…" });
      state.selected = res.bookmark;
      upsertBookmarkInUi(res.bookmark, res.commit?.commitSha);
      renderInspector();
    });
  }

  if ($("btnTrash")) $("btnTrash").onclick = () => withButtonBusy($("btnTrash"), "moviendo…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}?async=true`, { method: "DELETE", label: "moviendo a papelera…" });
    closeInspector();
    await syncState();
    toast("movido a papelera");
  });
  if ($("btnRestore")) $("btnRestore").onclick = () => withButtonBusy($("btnRestore"), "restaurando…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}`, { method: "PUT", body: { trashed: false, async: true }, label: "restaurando…" });
    await syncState();
    openInspector(bm.id);
    toast("restaurado");
  });
  if ($("btnDelPerm")) $("btnDelPerm").onclick = () => withButtonBusy($("btnDelPerm"), "borrando…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}?permanent=true&async=true`, { method: "DELETE", label: "borrando…" });
    closeInspector();
    await syncState();
    toast("borrado");
  });
}

function openModal(html) {
  $("modalBox").innerHTML = html;
  $("modalBackdrop").classList.add("open");
}

function closeModal() {
  $("modalBackdrop").classList.remove("open");
}

function openApiKeyModal(notice = "") {
  openModal(`
    <div class="modal-hdr"><h2>clave api del servidor</h2><button id="mX" class="key key-sm">x</button></div>
    ${notice ? `<div style="font-size:12px;color:var(--danger)">${esc(notice)}</div>` : ""}
    <div class="field">
      <label>TSUYU_API_KEY (si el contenedor Docker usa autenticación)</label>
      <input id="kVal" class="input" type="password" value="${esc(getApiKey())}" placeholder="deja vacío si no hay clave configurada" />
    </div>
    <div class="row" style="justify-content:flex-end">
      <button id="mSave" class="key key-accent" style="flex:0">guardar y conectar</button>
    </div>
  `);
  $("mX").onclick = closeModal;
  $("mSave").onclick = async () => {
    setApiKey($("kVal").value);
    closeModal();
    connectEvents();
    await syncState();
    flushPendingShare();
  };
}

function trimTrailingUrlPunct(raw) {
  let s = raw.trim();
  while (s.length > 0) {
    const last = s[s.length - 1];
    if (".,;:!?\"']}".includes(last)) {
      s = s.slice(0, -1);
      continue;
    }
    if (last === ")") {
      const opens = (s.match(/\(/g) || []).length;
      const closes = (s.match(/\)/g) || []).length;
      if (closes > opens) {
        s = s.slice(0, -1);
        continue;
      }
    }
    break;
  }
  return s;
}

function extractSharedPayload(search = window.location.search) {
  const params = new URLSearchParams(search);
  if (params.get("share") !== "1") return null;

  const rawTitle = (params.get("title") || "").trim();
  const rawText = (params.get("text") || "").trim();
  const rawUrl = (params.get("url") || "").trim();

  const urlRe = /https?:\/\/[^\s<>"]+/i;
  let extractedUrl = "";
  let remainingText = "";

  const urlMatch = rawUrl.match(urlRe);
  if (urlMatch) {
    extractedUrl = trimTrailingUrlPunct(urlMatch[0]);
    const leftoverUrlText = rawUrl.replace(urlMatch[0], " ").replace(/\s+/g, " ").trim();
    remainingText = [rawText, leftoverUrlText].filter(Boolean).join("\n").trim();
  } else if (rawText) {
    const textMatch = rawText.match(urlRe);
    if (textMatch) {
      extractedUrl = trimTrailingUrlPunct(textMatch[0]);
      const tail = textMatch[0].slice(extractedUrl.length);
      const before = rawText.slice(0, textMatch.index);
      const after = tail + rawText.slice(textMatch.index + textMatch[0].length);
      remainingText = `${before} ${after}`.replace(/\s+/g, " ").trim();
    } else {
      remainingText = rawText;
    }
  }

  return {
    url: extractedUrl,
    title: rawTitle,
    excerpt: extractedUrl ? remainingText : "",
    note: remainingText,
    source: "mobile-share",
    fromShare: true,
  };
}

function closePopovers() {
  $("addPopover").hidden = true;
  $("addMenu").hidden = true;
  $("exportMenu").hidden = true;
}

function openQuickPopover() {
  const wasHidden = $("addPopover").hidden;
  closePopovers();
  if (wasHidden) {
    $("addPopover").hidden = false;
    $("quickInput").focus();
    $("quickInput").select();
  }
}

async function exportBookmarks(fmt) {
  const headers = getApiKey() ? { Authorization: `Bearer ${getApiKey()}` } : {};
  const resp = await fetch(`/api/bookmarks/export?format=${fmt}`, { headers });
  const blob = await resp.blob();
  const a = document.createElement("a");
  a.href = URL.createObjectURL(blob);
  a.download = `tsuyu-export.${fmt === "markdown" ? "md" : fmt}`;
  a.click();
}

async function quickSaveFromBar() {
  if (isQuickSaving) return;
  const input = $("quickInput");
  const btn = $("btnQuickSave");
  const raw = (input.value || "").trim();
  if (!raw) { input.focus(); return; }

  const urlMatch = raw.match(/https?:\/\/[^\s<>"]+/i);
  const url = urlMatch ? trimTrailingUrlPunct(urlMatch[0]) : "";
  const leftover = urlMatch
    ? raw.replace(urlMatch[0], " ").replace(/\s+/g, " ").trim()
    : raw;
  const isPureNote = !url;

  isQuickSaving = true;
  btn.disabled = true;
  btn.innerHTML = `<span class="spinner"></span> guardando…`;
  input.disabled = true;
  if ($("quickStatus")) $("quickStatus").innerHTML = `<span class="spinner"></span> ${isPureNote ? "clasificando nota (ONNX)…" : "leyendo enlace y clasificando (ONNX)…"}`;
  try {
    const res = await api("/api/bookmarks", {
      method: "POST",
      label: "añadiendo…",
      body: {
        url,
        title: isPureNote ? (leftover.length > 72 ? leftover.slice(0, 72) + "…" : leftover) : (leftover || undefined),
        note: leftover,
        type: isPureNote ? "note" : undefined,
        collectionId: state.activeView.startsWith("col:") ? state.activeView.slice(4) : "unsorted",
        autoOrganize: true,
        fetchMetadata: !isPureNote,
        saveSnapshot: !isPureNote,
        async: true,
        source: "quick-add",
      },
    });
    input.value = "";
    closePopovers();
    const bm = res.bookmark || {};
    upsertBookmarkInUi(bm, res.commit?.commitSha);
    toast(res.queued ? "añadido · clasificando y sincronizando en 2º plano" : `guardado en ${bm.collectionId || "unsorted"}`);
  } catch (err) {
    toast(`error: ${err.message}`);
  } finally {
    isQuickSaving = false;
    btn.disabled = false;
    btn.textContent = "guardar";
    input.disabled = false;
    if ($("quickStatus")) $("quickStatus").textContent = "clasificación automática ONNX";
  }
}

function openAddModal(prefill = null) {
  const data = prefill && typeof prefill === "object" && !("target" in prefill) ? prefill : {};
  const isShare = Boolean(data.fromShare);
  const defaultCol = state.activeView.startsWith("col:") ? state.activeView.slice(4) : "unsorted";
  const colOpts = `<option value="unsorted" ${defaultCol === "unsorted" ? "selected" : ""}>Automático (ONNX)</option>` +
    state.collections.map((c) => `<option value="${esc(c.id)}" ${defaultCol === c.id ? "selected" : ""}>${esc(c.title)}</option>`).join("");
  const hasAdvanced = Boolean(data.title || data.excerpt);
  openModal(`
    <div class="modal-hdr"><h2>${isShare ? "guardar compartido" : "nuevo marcador o nota"}</h2><button id="mX" class="key key-sm">x</button></div>
    <div class="field">
      <label>url (déjalo vacío para guardar una nota)</label>
      <div class="row"><input id="aUrl" class="input" value="${esc(data.url || "")}" placeholder="https://…" autofocus /><button id="aFetch" class="key key-sm" style="flex:0">leer</button></div>
    </div>
    <div class="field"><label>nota / comentario rápido</label><textarea id="aNote" class="textarea" style="min-height:64px" placeholder="escribe una nota o contexto opcional…">${esc(data.note || "")}</textarea></div>
    <details class="details-box" ${hasAdvanced ? "open" : ""}>
      <summary>más opciones (título, colección, etiquetas, copia markdown)</summary>
      <div class="field"><label>título</label><input id="aTitle" class="input" value="${esc(data.title || "")}" placeholder="se detecta automáticamente si lo dejas vacío" /></div>
      <div class="row" style="margin-top:8px">
        <div class="field"><label>colección</label><select id="aCol" class="select">${colOpts}</select></div>
        <div class="field"><label>etiquetas</label><input id="aTags" class="input" placeholder="se añaden automáticamente con ONNX" /></div>
      </div>
      <div class="field" style="margin-top:8px"><label>extracto</label><textarea id="aExcerpt" class="textarea" style="min-height:48px">${esc(data.excerpt || "")}</textarea></div>
      <div class="row" style="margin-top:8px">
        <label><input id="aAuto" type="checkbox" checked /> clasificar y etiquetar (ONNX)</label>
        <label><input id="aSnap" type="checkbox" ${data.url ? "checked" : ""} /> copia markdown</label>
      </div>
    </details>
    <div class="row" style="justify-content:flex-end">
      <button id="aSave" class="key key-accent" style="flex:0">guardar</button>
    </div>
  `);
  $("mX").onclick = closeModal;
  $("aFetch").onclick = () => withButtonBusy($("aFetch"), "leyendo…", async () => {
    const url = $("aUrl").value.trim();
    if (!url) { toast("introduce una url para leer metadatos"); return; }
    const meta = await api("/api/fetch-metadata", { method: "POST", body: { url, snapshot: false }, label: "leyendo metadatos…" });
    if (!$("aTitle").value) $("aTitle").value = meta.title || "";
    if (!$("aExcerpt").value) $("aExcerpt").value = meta.excerpt || "";
    if (!$("aTags").value && Array.isArray(meta.suggestedTags) && meta.suggestedTags.length) {
      $("aTags").value = meta.suggestedTags.join(", ");
    }
    toast("metadatos leídos");
  });
  $("aSave").onclick = () => withButtonBusy($("aSave"), "guardando…", async () => {
    const url = $("aUrl").value.trim();
    const title = $("aTitle").value.trim();
    const excerpt = $("aExcerpt").value.trim();
    const note = $("aNote").value.trim();
    if (!url && !title && !note) {
      toast("introduce una url o una nota");
      return;
    }
    const isPureNote = !url;
    const res = await api("/api/bookmarks", {
      method: "POST",
      label: "añadiendo…",
      body: {
        url,
        title: title || undefined,
        excerpt: excerpt || undefined,
        note,
        collectionId: $("aCol").value,
        tags: $("aTags").value.split(",").map((s) => s.trim()).filter(Boolean),
        type: isPureNote ? "note" : undefined,
        autoOrganize: $("aAuto").checked,
        saveSnapshot: isPureNote ? false : $("aSnap").checked,
        fetchMetadata: !isPureNote,
        async: true,
        source: data.source || "web",
      },
    });
    upsertBookmarkInUi(res.bookmark, res.commit?.commitSha);
    toast(res.queued ? "añadido · clasificando y sincronizando en 2º plano" : `guardado en ${res.bookmark?.collectionId || "unsorted"}`);
    closeModal();
  });
}

function openNewColModal() {
  const pills = ["teal", "violet", "sky", "amber", "coral", "lime"];
  openModal(`
    <div class="modal-hdr"><h2>nueva colección</h2><button id="mX" class="key key-sm">x</button></div>
    <div class="row">
      <div class="field" style="flex:0 0 84px"><label>código</label><input id="cIcon" class="input" value="ARC" maxlength="4" /></div>
      <div class="field"><label>nombre</label><input id="cTitle" class="input" placeholder="Recetas" /></div>
    </div>
    <div class="field"><label>pill de color</label><select id="cPill" class="select">${pills.map((p) => `<option value="${p}">${p}</option>`).join("")}</select></div>
    <div class="field"><label>descripción (ayuda al clasificador ONNX)</label><input id="cDesc" class="input" placeholder="Cocina, platos, ingredientes, cenas…" /></div>
    <div class="row" style="justify-content:flex-end"><button id="cSave" class="key key-accent" style="flex:0">crear</button></div>
  `);
  $("mX").onclick = closeModal;
  $("cSave").onclick = () => withButtonBusy($("cSave"), "creando…", async () => {
    const title = $("cTitle").value.trim();
    if (!title) return;
    const id = title.toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-|-$/g, "");
    await api("/api/collections", {
      method: "POST",
      label: "creando colección…",
      body: { id, title, icon: $("cIcon").value.trim().toUpperCase() || "ARC", pill: $("cPill").value, description: $("cDesc").value.trim(), async: true },
    });
    toast(`colección "${title}" creada`);
    closeModal();
    await syncState();
  });
}

function openConfigModal() {
  const c = state.config;
  const encoderPill = state.encoderConfigured
    ? `<span class="pill pill-teal">ONNX activo (gliner2-rs)</span>`
    : `<span class="pill">heurístico local</span>`;
  openModal(`
    <div class="modal-hdr"><h2>configuración</h2><button id="mX" class="key key-sm">x</button></div>
    <div class="row">
      <div class="field"><label>tema</label><select id="cfgTheme" class="select"><option value="light" ${c.ui?.theme !== "dark" ? "selected" : ""}>putty (claro)</option><option value="dark" ${c.ui?.theme === "dark" ? "selected" : ""}>charcoal (oscuro)</option></select></div>
      <div class="field"><label>dns público (extensión / móvil)</label><input id="cfgDns" class="input" value="${esc(c.extension?.serverUrl || location.origin)}" /></div>
    </div>
    <div class="row" style="justify-content:flex-end"><button id="cfgSave" class="key key-accent key-sm" style="flex:0">guardar ajustes</button></div>

    <div class="config-section">
      <h3>clasificación automática</h3>
      <div class="row" style="align-items:center;justify-content:space-between">
        <div>${encoderPill}</div>
        <button id="cfgTriage" class="key key-sm" style="flex:0">re-clasificar sin ordenar</button>
      </div>
      <div id="cfgTriageOut" style="font-size:12px;color:var(--muted)"></div>
    </div>

    <div class="config-section">
      <h3>importar</h3>
      <div class="field">
        <label>favoritos navegador (.html), instagram/tiktok/x (.json/.js/.txt), notas (.md) o raindrop (.csv)</label>
        <input id="impF" type="file" accept=".html,.htm,.json,.js,.csv,.txt,.md" class="input" />
      </div>
      <div class="row" style="align-items:center;justify-content:space-between">
        <label style="font-size:12px"><input id="impAuto" type="checkbox" checked /> clasificar con ONNX al importar</label>
        <button id="impGo" class="key key-accent key-sm" style="flex:0">importar</button>
      </div>
    </div>

    <div class="config-section">
      <h3>exportar</h3>
      <div class="row">
        <button class="key key-sm" data-exp="json">json</button>
        <button class="key key-sm" data-exp="html">html</button>
        <button class="key key-sm" data-exp="markdown">markdown</button>
      </div>
    </div>
  `);
  $("mX").onclick = closeModal;
  $("cfgSave").onclick = () => withButtonBusy($("cfgSave"), "guardando…", async () => {
    state.config.ui = { ...(state.config.ui || {}), theme: $("cfgTheme").value };
    state.config.extension = { ...(state.config.extension || {}), serverUrl: $("cfgDns").value.trim() };
    await api("/api/config?async=true", { method: "PUT", body: state.config, label: "guardando configuración…" });
    applyThemeAndUi();
    toast("configuración guardada");
    closeModal();
  });
  $("cfgTriage").onclick = async () => {
    $("cfgTriage").disabled = true;
    $("cfgTriageOut").textContent = "clasificando elementos sin ordenar con ONNX…";
    try {
      const r = await api("/api/agent/triage", { method: "POST", body: { dryRun: false } });
      $("cfgTriageOut").textContent = `analizados: ${r.scanned} · clasificados: ${r.changed}`;
      await syncState();
    } catch (err) {
      $("cfgTriageOut").textContent = `error: ${err.message}`;
    } finally {
      $("cfgTriage").disabled = false;
    }
  };
  $("impGo").onclick = async () => {
    const f = $("impF").files?.[0];
    if (!f) { toast("selecciona un archivo primero"); return; }
    $("impGo").disabled = true;
    try {
      const content = await f.text();
      const res = await api("/api/bookmarks/import", {
        method: "POST",
        body: { filename: f.name, content, autoOrganize: $("impAuto").checked },
      });
      toast(`importados ${res.imported} elementos (${res.format || "ok"})`);
      closeModal();
      await syncState();
    } catch (err) {
      toast(`error: ${err.message}`);
      $("impGo").disabled = false;
    }
  };
  for (const b of $("modalBox").querySelectorAll("[data-exp]")) {
    b.onclick = () => exportBookmarks(b.dataset.exp);
  }
}

function startClock() {
  const fmt = new Intl.DateTimeFormat("es-ES", { timeZone: "Europe/Madrid", hour: "2-digit", minute: "2-digit", hour12: false });
  const tick = () => { $("clockMadrid").textContent = `${fmt.format(new Date())} MAD`; };
  tick();
  setInterval(tick, 30000);
}

function bindEvents() {
  $("systemNav").onclick = (e) => { const b = e.target.closest("[data-view]"); if (b) { state.activeView = b.dataset.view; state.activeTag = null; renderAll(); } };
  $("collectionsNav").onclick = (e) => { const b = e.target.closest("[data-view]"); if (b) { state.activeView = b.dataset.view; state.activeTag = null; renderAll(); } };
  $("filtersNav").onclick = (e) => { const b = e.target.closest("[data-fq]"); if (b) { state.query = b.dataset.fq; $("searchInput").value = state.query; state.activeView = "all"; state.activeTag = null; renderAll(); } };
  $("tagsNav").onclick = (e) => { const b = e.target.closest("[data-tag]"); if (b) { state.activeTag = state.activeTag === b.dataset.tag ? null : b.dataset.tag; renderAll(); } };
  $("searchInput").oninput = (e) => { state.query = e.target.value; renderGrid(); };
  $("sortSelect").onchange = (e) => saveUiPref({ sortBy: e.target.value });
  $("viewSelect").onchange = (e) => saveUiPref({ viewMode: e.target.value });
  $("btnTheme").onclick = () => saveUiPref({ theme: state.config.ui?.theme === "dark" ? "light" : "dark" });

  $("bmGrid").onclick = (e) => {
    const card = e.target.closest(".bm-card");
    if (!card) return;
    const id = card.dataset.id;
    if (state.bulkMode) {
      if (state.bulkIds.has(id)) state.bulkIds.delete(id); else state.bulkIds.add(id);
      $("bulkCount").textContent = `${state.bulkIds.size} sel.`;
      renderGrid();
      return;
    }
    openInspector(id);
  };

  if ($("btnBulkToggle")) $("btnBulkToggle").onclick = () => { state.bulkMode = !state.bulkMode; state.bulkIds.clear(); $("bulkBar").classList.toggle("visible", state.bulkMode); renderGrid(); };
  $("btnBulkCancel").onclick = () => { state.bulkMode = false; state.bulkIds.clear(); $("bulkBar").classList.remove("visible"); renderGrid(); };
  $("btnBulkMove").onclick = async () => { await api("/api/bookmarks/bulk", { method: "POST", body: { ids: [...state.bulkIds], action: "move", collectionId: $("bulkCol").value } }); $("btnBulkCancel").click(); await syncState(); };
  $("btnBulkTag").onclick = async () => { const raw = prompt("Etiquetas (coma):"); if (!raw) return; await api("/api/bookmarks/bulk", { method: "POST", body: { ids: [...state.bulkIds], action: "addTags", tags: raw.split(",").map((s) => s.trim()) } }); $("btnBulkCancel").click(); await syncState(); };
  $("btnBulkTrash").onclick = async () => { await api("/api/bookmarks/bulk", { method: "POST", body: { ids: [...state.bulkIds], action: "trash" } }); $("btnBulkCancel").click(); await syncState(); };

  $("btnAdd").onclick = (e) => { e.stopPropagation(); openQuickPopover(); };
  $("btnAddMenu").onclick = (e) => {
    e.stopPropagation();
    const wasHidden = $("addMenu").hidden;
    closePopovers();
    $("addMenu").hidden = !wasHidden;
  };
  $("addMenu").onclick = (e) => {
    const btn = e.target.closest("[data-add-mode]");
    if (!btn) return;
    closePopovers();
    const mode = btn.dataset.addMode;
    if (mode === "url") openQuickPopover();
    else if (mode === "note") openAddModal({ url: "", note: "" });
    else openAddModal();
  };
  $("btnQuickSave").onclick = quickSaveFromBar;
  $("quickInput").addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); quickSaveFromBar(); }
    else if (e.key === "Escape") closePopovers();
  });
  $("btnAddMore").onclick = () => {
    const val = ($("quickInput").value || "").trim();
    closePopovers();
    const m = val.match(/https?:\/\/[^\s<>"]+/i);
    openAddModal(m ? { url: trimTrailingUrlPunct(m[0]), note: val.replace(m[0], "").trim() } : (val ? { note: val } : null));
  };
  $("btnExportMenu").onclick = (e) => {
    e.stopPropagation();
    const wasHidden = $("exportMenu").hidden;
    closePopovers();
    $("exportMenu").hidden = !wasHidden;
  };
  $("exportMenu").onclick = (e) => {
    const btn = e.target.closest("[data-quick-exp]");
    if (!btn) return;
    closePopovers();
    exportBookmarks(btn.dataset.quickExp);
  };
  document.addEventListener("click", (e) => {
    if (!e.target.closest("#addSplit") && !e.target.closest(".export-wrap")) closePopovers();
  });
  $("btnNewCol").onclick = openNewColModal;
  $("btnConfig").onclick = openConfigModal;
  $("btnSync").onclick = () => withButtonBusy($("btnSync"), "sync…", () => syncState(true));
  $("btnApiKey").onclick = () => openApiKeyModal();
  $("modalBackdrop").onclick = (e) => { if (e.target === $("modalBackdrop")) closeModal(); };

  document.addEventListener("keydown", (e) => {
    if (e.target.matches("input, textarea, select")) { if (e.key === "Escape") { e.target.blur(); closePopovers(); } return; }
    if (e.key === "/") { e.preventDefault(); $("searchInput").focus(); }
    else if (e.key === "n") { e.preventDefault(); openQuickPopover(); }
    else if (e.key === "r") { e.preventDefault(); syncState(); }
    else if (e.key === "Escape") { closePopovers(); closeModal(); closeInspector(); }
  });
}

let pendingShare = extractSharedPayload();
if (pendingShare) {
  window.history.replaceState(null, "", window.location.pathname + window.location.hash);
}

function flushPendingShare() {
  if (pendingShare && !$("modalBackdrop").classList.contains("open")) {
    const payload = pendingShare;
    pendingShare = null;
    openAddModal(payload);
  }
}

startClock();
bindEvents();
hydrateCachedState();
syncState(false).finally(flushPendingShare);
