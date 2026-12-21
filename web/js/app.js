/**
 * tsuyu Web App — simple static UI backed directly by the .NET 10 server REST API (/api/*).
 * Zero frameworks, zero GitHub PAT in browser storage.
 */

const API_KEY_STORAGE = "tsuyu_api_key_v1";
const STATE_CACHE_KEY = "tsuyu_state_cache_v1";
const UI_PREFS_STORAGE = "tsuyu_ui_prefs_v1";
let isQuickSaving = false;
let busyCount = 0;
let bgPending = 0;
let bgLabel = "";
let eventSource = null;
let inspectorReqSeq = 0;
const busyLabels = [];

function renderBusyUi(lastOk = true) {
  const totalActive = busyCount > 0 || bgPending > 0;
  $("topProgress").classList.toggle("active", totalActive);
  if (busyCount > 0) {
    $("busyText").textContent = busyLabels[busyLabels.length - 1] || "cargando…";
    $("busyBadge").hidden = false;
    setLed("busy");
  } else if (bgPending > 0) {
    $("busyBadge").hidden = true;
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
          const inspEl = $("inspector");
          const isEditingInspector = inspEl && inspEl.contains(document.activeElement) &&
            document.activeElement.matches("input, textarea, select");
          if (state.selected && msg.bookmarkId && state.selected.id === msg.bookmarkId && !isEditingInspector) {
            const exists = state.items.some((x) => x.id === msg.bookmarkId);
            if (!exists) {
              closeInspector();
            } else {
              const fresh = await api(`/api/bookmarks/${encodeURIComponent(msg.bookmarkId)}?includeSnapshot=true`, { silent: true });
              if (state.selected?.id === msg.bookmarkId) {
                state.selected = fresh;
                state.selectedSnapshot = fresh.snapshotMarkdown || null;
                renderInspector();
              }
            }
          }
        } else if (msg.type === "error") {
          toast(`error al guardar: ${msg.message || "inténtalo de nuevo"}`, 4500);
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
  storageMode: "",
  githubDeviceFlowConfigured: false,
  encoderAvailable: false,
  encoderConfigured: false,
  semanticIndexedCount: 0,
  headSha: "",
  config: { ui: { theme: "light", viewMode: "list", sortBy: "created_desc" }, agent: { enabled: true, mode: "encoder" }, extension: {} },
  collections: [],
  filters: [],
  items: [],
  activeView: "all",
  query: "",
  semanticQuery: "",
  semanticRanks: new Map(),
  selected: null,
  selectedSnapshot: null,
};

function isSemanticEnabled() {
  if (!state.encoderAvailable) return false;
  const ag = state.config?.agent || {};
  if (ag.enabled === false) return false;
  const mode = String(ag.mode || "encoder").trim().toLowerCase();
  return !["heuristic", "off", "disabled"].includes(mode);
}
let semanticSearchTimer = null;
let semanticSearchSeq = 0;
let modalLocked = false;
let devicePollTimer = null;

const $ = (id) => document.getElementById(id);

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

function safeHref(raw, { allowRelativeAttachment = false } = {}) {
  const s = String(raw ?? "").trim();
  if (!s) return "";
  if (allowRelativeAttachment && s.startsWith("/api/attachments/")) return s;
  try {
    const u = new URL(s, window.location.origin);
    if (u.protocol === "http:" || u.protocol === "https:") return s;
  } catch {}
  return "";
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

function loadLocalUiPrefs() {
  try {
    const raw = localStorage.getItem(UI_PREFS_STORAGE);
    if (!raw) return {};
    const parsed = JSON.parse(raw);
    if (!parsed || typeof parsed !== "object") return {};
    const out = {};
    if (parsed.theme === "light" || parsed.theme === "dark") out.theme = parsed.theme;
    if (["list", "cards", "headlines", "moodboard"].includes(parsed.viewMode)) out.viewMode = parsed.viewMode;
    if (["created_desc", "created_asc", "title_asc", "title_desc", "domain_asc"].includes(parsed.sortBy)) out.sortBy = parsed.sortBy;
    return out;
  } catch {
    return {};
  }
}

function saveUiPref(patch) {
  const mergedLocal = { ...loadLocalUiPrefs(), ...patch };
  try { localStorage.setItem(UI_PREFS_STORAGE, JSON.stringify(mergedLocal)); } catch {}
  state.config.ui = { ...(state.config.ui || {}), ...mergedLocal };
  applyThemeAndUi();
  if ("sortBy" in patch) renderGrid();
}

function applyStateData(data) {
  state.repo = data.repo || "";
  state.branch = data.branch || "main";
  state.storageMode = data.storageMode || state.storageMode || "github";
  state.headSha = data.headSha || "";
  const incomingCfg = data.config || state.config;
  state.config = {
    ...incomingCfg,
    ui: { ...(incomingCfg.ui || {}), ...loadLocalUiPrefs() },
  };
  state.collections = data.collections || [];
  state.filters = data.filters || [];
  state.items = data.items || [];
  if (state.activeView.startsWith("col:") && !state.collections.some((c) => c.id === state.activeView.slice(4))) {
    state.activeView = "all";
  }
  const isLocal = state.storageMode === "local";
  $("repoHeader").textContent = isLocal ? "almacenamiento local" : `${state.repo} @ ${state.headSha.slice(0, 7)}`;
  $("repoFoot").textContent = isLocal ? "bóveda local" : `${state.repo} (${state.branch})`;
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
    const hResp = await fetch("/api/health", { cache: "no-store" });
    if (hResp.ok) {
      const health = await hResp.json();
      state.storageMode = health.storageMode || "";
      state.githubDeviceFlowConfigured = Boolean(health.githubDeviceFlowConfigured);
      state.encoderAvailable = Boolean(health.encoderAvailable ?? health.encoderConfigured ?? health.semanticSearchEnabled);
      state.encoderConfigured = state.encoderAvailable;
      state.semanticIndexedCount = Number(health.semanticIndexedCount || 0);
      if (!health.configured) {
        setLed("ok");
        $("repoHeader").textContent = "pendiente de configurar";
        openSetupWizard({ firstRun: true });
        return;
      }
    }
    const data = await api(forceRemote ? "/api/sync" : "/api/state", { method: forceRemote ? "POST" : "GET" });
    applyStateData(data);
    try { localStorage.setItem(STATE_CACHE_KEY, JSON.stringify(data)); } catch {}
    if (!eventSource) connectEvents();
    renderBusyUi(true);
  } catch (err) {
    setLed("err");
    $("repoHeader").textContent = `sin conexión (${err.message})`;
  }
}

function filterItems() {
  const tokens = (state.query || "").trim().match(/"[^"]+"|\S+/g) || [];
  const terms = [], types = [], sources = [], fileKinds = [], domains = [], flags = new Set();
  for (const tok of tokens) {
    const raw = tok.replace(/^"|"$/g, "");
    const low = raw.toLowerCase();
    if (low.includes(":")) {
      const [k, ...r] = low.split(":");
      const v = r.join(":");
      if (k === "type") types.push(v);
      else if (k === "source" || k === "src") sources.push(v);
      else if (k === "file" || k === "filekind") fileKinds.push(v);
      else if (k === "domain" || k === "site") domains.push(v);
      else if (k === "is" || k === "has") flags.add(`${k}:${v}`);
      else terms.push(low);
    } else terms.push(low);
  }

  const useSemantic = terms.length > 0
    && state.semanticRanks.size > 0
    && state.semanticQuery === (state.query || "").trim();

  const out = state.items.filter((i) => {
    if (state.activeView === "trash") { if (!i.trashed) return false; }
    else if (i.trashed) return false;

    if (state.activeView === "favorites" && !i.favorite) return false;
    if (state.activeView.startsWith("col:") && i.collectionId !== state.activeView.slice(4)) return false;

    if (types.length && !types.includes((i.type || "link").toLowerCase())) return false;
    if (sources.length && !sources.includes((i.source || "web").toLowerCase())) return false;
    if (fileKinds.length && !fileKinds.includes((i.fileKind || "").toLowerCase())) return false;
    if (domains.length && !domains.some((d) => (i.domain || "").toLowerCase().includes(d))) return false;
    if (flags.has("is:favorite") && !i.favorite) return false;
    if (flags.has("has:note") && !i.hasNote) return false;
    if (flags.has("has:snapshot") && !i.hasSnapshot) return false;

    if (terms.length) {
      const hay = `${i.title} ${i.url} ${i.domain} ${i.excerpt} ${(i.tags || []).join(" ")}`.toLowerCase();
      const lexicalOk = terms.every((t) => hay.includes(t));
      if (!lexicalOk && !(useSemantic && state.semanticRanks.has(i.id))) return false;
    }
    return true;
  });

  if (useSemantic) {
    out.sort((a, b) => {
      const ra = state.semanticRanks.get(a.id)?.score ?? 0;
      const rb = state.semanticRanks.get(b.id)?.score ?? 0;
      if (rb !== ra) return rb - ra;
      return (b.created || "").localeCompare(a.created || "");
    });
    return out;
  }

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
    { id: "all", code: "ALL", label: "Todos", count: active.length, dropCol: "unsorted" },
    { id: "favorites", code: "FAV", label: "Favoritos", count: active.filter((i) => i.favorite).length },
    { id: "trash", code: "DEL", label: "Papelera", count: trashed.length },
  ];

  const hasActiveFilter = Boolean(state.query.trim());
  $("systemNav").innerHTML = sys
    .map(
      (s) => `<button class="nav-btn ${state.activeView === s.id && !(s.id === "all" && hasActiveFilter) ? "active" : ""}" data-view="${s.id}" ${s.dropCol ? `data-drop-col="${s.dropCol}"` : ""}>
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

  $("collectionsNav").innerHTML = ordered.length
    ? ordered
        .map((c) => {
          const cnt = active.filter((i) => i.collectionId === c.id).length;
          const vid = `col:${c.id}`;
          const pillClass = c.pill ? `pill-${esc(c.pill)}` : "pill-teal";
          return `<div class="col-row">
            <button class="nav-btn ${c.nested ? "nested" : ""} ${state.activeView === vid ? "active" : ""}" data-view="${vid}" data-drop-col="${esc(c.id)}">
              <span class="pill ${pillClass}">${esc(c.icon || "ARC")}</span>
              <span class="nav-label">${esc(c.title)}</span>
              <span class="nav-count">${cnt}</span>
            </button>
            <button type="button" class="col-act col-edit" data-edit-col="${esc(c.id)}" title="Editar colección">✎</button>
            <button type="button" class="col-act col-del" data-del-col="${esc(c.id)}" data-del-title="${esc(c.title)}" title="Eliminar colección">×</button>
          </div>`;
        })
        .join("")
    : `<div style="font-size:11.5px;color:var(--muted);padding:4px 8px">sin colecciones</div>`;

  const filterPillFor = (f) => {
    const q = (f.query || "").toLowerCase();
    const tag = (f.tag || "").toUpperCase();
    if (q.includes("type:video") || tag === "VID") return "pill-coral";
    if (q.includes("type:article") || tag === "ART") return "pill-sky";
    if (q.includes("type:note") || tag === "NOT") return "pill-amber";
    if (q.includes("type:image") || tag === "IMG") return "pill-violet";
    if (q.includes("type:document") || tag === "DOC") return "pill-teal";
    return "pill-lime";
  };

  const visibleFilters = (state.filters || []).filter(
    (f) => !/\b(is:untagged|has:highlights|tag:)\b/i.test(f.query || "")
  );
  if (!visibleFilters.some((f) => (f.query || "").trim().toLowerCase() === "type:note")) {
    visibleFilters.push({ id: "flt-notes", name: "Notas", query: "type:note", tag: "NOT" });
  }
  if ($("filtersSection")) $("filtersSection").hidden = visibleFilters.length === 0;
  $("filtersNav").innerHTML = visibleFilters
    .map(
      (f) => `<button class="nav-btn ${state.query.trim() === (f.query || "").trim() ? "active" : ""}" data-fq="${esc(f.query)}">
        <span class="pill ${filterPillFor(f)}">${esc(f.tag || "FLT")}</span>
        <span class="nav-label">${esc(f.name)}</span>
      </button>`
    )
    .join("");

  if ($("quickCol")) {
    $("quickCol").hidden = state.collections.length === 0;
    $("quickCol").innerHTML =
      `<option value="unsorted">Colección: Automática</option>` +
      state.collections.map((c) => `<option value="${esc(c.id)}">Colección: ${esc(c.title)}</option>`).join("");
  }
}

function viewHeading() {
  const map = { all: "TODOS", favorites: "FAVORITOS", trash: "PAPELERA" };
  if (map[state.activeView]) return map[state.activeView];
  if (state.activeView.startsWith("col:")) {
    const col = state.collections.find((c) => c.id === state.activeView.slice(4));
    return (col?.title || "COLECCIÓN").toUpperCase();
  }
  return "MARCADORES";
}

function attachmentUrlWithKey(rawUrl) {
  if (!rawUrl) return "";
  if (rawUrl.startsWith("/api/attachments/") && !rawUrl.includes("?key=")) {
    const key = getApiKey();
    if (key) return `${rawUrl}?key=${encodeURIComponent(key)}`;
  }
  return rawUrl;
}

function thumbUrlFor(item) {
  if (item.thumbnailPath) {
    const key = getApiKey();
    const q = key ? `?key=${encodeURIComponent(key)}` : "";
    return `/api/thumbnails/${encodeURIComponent(item.id)}${q}`;
  }
  return attachmentUrlWithKey(item.cover || "");
}

function renderNoteMediaHtml(text) {
  if (!text) return "";
  const parts = [];
  const imgRe = /!\[([^\]]*)\]\(([^)\s]+)\)/g;
  let m;
  while ((m = imgRe.exec(text)) !== null) {
    const alt = m[1] || "imagen";
    const safeRaw = safeHref(m[2], { allowRelativeAttachment: true });
    if (!safeRaw) continue;
    const href = attachmentUrlWithKey(safeRaw);
    parts.push(`<a class="note-att-img" href="${esc(href)}" target="_blank" rel="noopener noreferrer" title="${esc(alt)}"><img src="${esc(href)}" alt="${esc(alt)}" loading="lazy" /></a>`);
  }
  const fileRe = /(?<!!)\[([^\]]+)\]\((\/api\/attachments\/[^)\s]+)\)/g;
  while ((m = fileRe.exec(text)) !== null) {
    const name = m[1];
    const href = attachmentUrlWithKey(m[2]);
    parts.push(`<a class="note-att-file" href="${esc(href)}" target="_blank" rel="noopener noreferrer" title="${esc(name)}">📎 ${esc(name)} ↗</a>`);
  }
  return parts.join("");
}

function refreshNotePreview(textarea, previewEl) {
  if (!previewEl) return;
  const html = renderNoteMediaHtml(textarea?.value || "");
  previewEl.innerHTML = html;
  previewEl.hidden = !html;
}

function insertAtCursor(textarea, snippet) {
  const start = textarea.selectionStart ?? textarea.value.length;
  const end = textarea.selectionEnd ?? textarea.value.length;
  const before = textarea.value.slice(0, start);
  const after = textarea.value.slice(end);
  const lead = before.length > 0 && !before.endsWith("\n") ? "\n" : "";
  const trail = after.length > 0 && !after.startsWith("\n") ? "\n" : "";
  textarea.value = `${before}${lead}${snippet}${trail}${after}`;
  const pos = start + lead.length + snippet.length + trail.length;
  textarea.selectionStart = textarea.selectionEnd = pos;
  textarea.focus();
}

function readFileAsDataUrl(file) {
  return new Promise((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result || ""));
    reader.onerror = () => reject(new Error("No se pudo leer el archivo"));
    reader.readAsDataURL(file);
  });
}

async function uploadNoteFiles(files, textarea, previewEl) {
  const list = Array.from(files || []).filter((f) => f && f.size > 0);
  if (!list.length) return;
  for (const file of list) {
    if (file.size > 8 * 1024 * 1024) {
      toast(`${file.name || "archivo"} supera 8 MB`);
      continue;
    }
    try {
      const dataBase64 = await readFileAsDataUrl(file);
      const res = await api("/api/attachments", {
        method: "POST",
        label: "adjuntando…",
        body: {
          filename: file.name || "",
          contentType: file.type || "",
          dataBase64,
        },
      });
      const safeLabel = (res.filename || "adjunto").replace(/[\[\]()]/g, "");
      const md = res.isImage ? `![${safeLabel}](${res.url})` : `[${safeLabel}](${res.url})`;
      insertAtCursor(textarea, md);
      refreshNotePreview(textarea, previewEl);
      toast(res.isImage ? "imagen pegada" : "archivo adjuntado");
    } catch (err) {
      toast(`error: ${err.message}`);
    }
  }
}

function bindNoteMediaEditor(textarea, previewEl, attachBtn, fileInput) {
  if (!textarea) return;
  refreshNotePreview(textarea, previewEl);
  textarea.addEventListener("input", () => refreshNotePreview(textarea, previewEl));
  textarea.addEventListener("paste", (e) => {
    const items = Array.from(e.clipboardData?.items || []);
    const files = items
      .filter((it) => it.kind === "file")
      .map((it) => it.getAsFile())
      .filter(Boolean);
    if (!files.length) return;
    e.preventDefault();
    uploadNoteFiles(files, textarea, previewEl);
  });
  textarea.addEventListener("dragover", (e) => {
    if (Array.from(e.dataTransfer?.types || []).includes("Files")) {
      e.preventDefault();
      textarea.classList.add("drop-active");
    }
  });
  textarea.addEventListener("dragleave", () => textarea.classList.remove("drop-active"));
  textarea.addEventListener("drop", (e) => {
    textarea.classList.remove("drop-active");
    const files = e.dataTransfer?.files;
    if (files && files.length) {
      e.preventDefault();
      uploadNoteFiles(files, textarea, previewEl);
    }
  });
  if (attachBtn && fileInput) {
    attachBtn.onclick = () => fileInput.click();
    fileInput.onchange = () => {
      if (fileInput.files?.length) uploadNoteFiles(fileInput.files, textarea, previewEl);
      fileInput.value = "";
    };
  }
}

function renderThumbHtml(item) {
  const src = thumbUrlFor(item);
  const shortDom = item.type === "note" ? "NOTA" : (item.domain || "web").split(".")[0].slice(0, 8);
  const fallback = `<div class="bm-thumb-fallback">${item.favicon ? `<img src="${esc(item.favicon)}" alt="" onerror="this.remove()" />` : ""}<span>${esc(shortDom)}</span></div>`;
  if (!src) return `<div class="bm-thumb">${fallback}</div>`;
  return `<div class="bm-thumb">${fallback}<img class="bm-cover" src="${esc(src)}" alt="" loading="lazy" onerror="this.remove()" /></div>`;
}

function renderGrid() {
  const list = filterItems();
  $("viewTitle").textContent = viewHeading();
  $("viewCount").textContent = String(list.length);
  const colMap = new Map(state.collections.map((c) => [c.id, c]));

  if (!list.length) {
    const emptyMsg = state.activeView === "trash"
      ? "La papelera está vacía."
      : state.activeView.startsWith("col:")
        ? "Sin elementos en esta colección. Puedes mover elementos aquí desde el detalle o arrastrándolos a la colección."
        : "Sin elementos en esta vista. Pulsa <strong>+ Añadir</strong> (o la tecla <strong>n</strong>) para guardar una URL o nota.";
    $("bmGrid").innerHTML = `<div class="empty" style="grid-column:1/-1">${emptyMsg}</div>`;
    return;
  }

  $("bmGrid").innerHTML = list
    .map((item) => {
      const col = colMap.get(item.collectionId);
      const sel = state.selected?.id === item.id;
      return `<article class="bm-card ${sel ? "selected" : ""}" data-id="${esc(item.id)}" draggable="${item.trashed ? "false" : "true"}">
        ${renderThumbHtml(item)}
        <div class="bm-body">
          <div class="bm-title-row">
            ${item.favicon ? `<img class="bm-favicon" src="${esc(item.favicon)}" alt="" onerror="this.remove()" />` : ""}
            <div class="bm-title">${item.favorite ? "★ " : ""}${esc(item.title)}</div>
          </div>
          ${item.excerpt ? `<div class="bm-excerpt">${esc(item.excerpt)}</div>` : ""}
          <div class="bm-meta">
            ${col ? `<span class="pill pill-${esc(col.pill || "teal")}">${esc(col.icon || col.id)}</span>` : ""}
            ${state.semanticQuery === (state.query || "").trim() && state.semanticRanks.get(item.id)?.lexicalScore === 0 ? `<span class="pill pill-amber" title="Coincidencia semántica">≈ sem</span>` : ""}
            ${item.domain ? `<span class="bm-domain">${esc(item.domain)}</span>` : ""}
            <span>${esc((item.created || "").slice(0, 10))}</span>
            ${safeHref(item.url) ? `<a href="${esc(safeHref(item.url))}" target="_blank" rel="noopener noreferrer" style="margin-left:auto" onclick="event.stopPropagation()">abrir ↗</a>` : ""}
          </div>
        </div>
      </article>`;
    })
    .join("");
}

async function openInspector(id) {
  const reqId = ++inspectorReqSeq;
  const preview = state.items.find((x) => x.id === id);
  $("workspace").classList.add("inspector-open");
  if (preview) {
    $("inspector").innerHTML = `
      <div class="modal-hdr"><h2>detalle</h2><button id="btnCloseInsp" class="key key-sm">x</button></div>
      <div style="display:flex;align-items:center;gap:8px;padding:12px 0;color:var(--muted);font-size:12px">
        <span class="spinner"></span> cargando detalle…
      </div>`;
    $("btnCloseInsp").onclick = closeInspector;
  }
  try {
    const bm = await api(`/api/bookmarks/${encodeURIComponent(id)}?includeSnapshot=true`, { label: "cargando…" });
    if (reqId !== inspectorReqSeq) return;
    if (preview && typeof preview.trashed === "boolean") bm.trashed = preview.trashed;
    state.selected = bm;
    state.selectedSnapshot = bm.snapshotMarkdown || null;
    renderInspector();
    renderGrid();
  } catch (err) {
    if (reqId === inspectorReqSeq) toast(`error: ${err.message}`);
  }
}

function closeInspector() {
  inspectorReqSeq++;
  state.selected = null;
  state.selectedSnapshot = null;
  $("workspace").classList.remove("inspector-open");
  renderGrid();
}

function renderInspector() {
  const bm = state.selected;
  if (!bm) return;
  const colOpts = `<option value="unsorted" ${!state.collections.some((c) => c.id === bm.collectionId) ? "selected" : ""}>Sin colección</option>` +
    state.collections.map((c) => `<option value="${esc(c.id)}" ${bm.collectionId === c.id ? "selected" : ""}>${esc(c.title)}</option>`).join("");
  const types = ["link", "article", "video", "image", "document", "audio", "note", "file"];
  const thumbSrc = thumbUrlFor(bm);
  const extractedEntries = bm.agent?.extracted && typeof bm.agent.extracted === "object"
    ? Object.entries(bm.agent.extracted).filter(([k, v]) => k.toLowerCase() !== "hashtags" && v !== null && v !== "" && (!Array.isArray(v) || v.length > 0))
    : [];
  const extractedHtml = extractedEntries.length
    ? `<div class="field"><label>datos extraídos${bm.agent?.contentKind ? ` · ${esc(bm.agent.contentKind)}` : ""}</label><div class="extracted-box">${extractedEntries.map(([k, v]) => `<div class="extracted-row"><span class="extracted-key">${esc(k)}</span><span>${esc(Array.isArray(v) ? v.join(", ") : String(v))}</span></div>`).join("")}</div></div>`
    : "";

  if (bm.trashed) {
    $("inspector").innerHTML = `
      <div class="modal-hdr">
        <div style="display:flex;align-items:center;gap:6px;min-width:0">
          <h2>detalle</h2>
          ${bm.source ? `<span class="pill">${esc(bm.source)}</span>` : ""}
        </div>
        <button id="btnCloseInsp" class="key key-sm">x</button>
      </div>
      <div class="trash-banner">
        <div class="trash-banner-title">En la papelera</div>
        <div class="trash-banner-actions">
          <button id="btnRestore" class="key key-sm">restaurar</button>
          <button id="btnDelPerm" class="key key-sm key-danger">borrar definitivo</button>
        </div>
      </div>
      ${thumbSrc ? `<div class="insp-thumb-wrap"><img src="${esc(thumbSrc)}" alt="" onerror="this.parentElement.remove()" /></div>` : ""}
      <div class="insp-readonly-title">${esc(bm.title || "Sin título")}</div>
      ${safeHref(bm.url) ? `<div class="insp-readonly-url"><a href="${esc(safeHref(bm.url))}" target="_blank" rel="noopener noreferrer">${esc(bm.url)} ↗</a></div>` : (bm.url ? `<div class="insp-readonly-url">${esc(bm.url)}</div>` : "")}
      ${bm.excerpt ? `<div class="field"><label>extracto</label><div class="insp-readonly-text">${esc(bm.excerpt)}</div></div>` : ""}
      ${bm.note ? `<div class="field"><label>nota</label><div class="insp-readonly-text">${esc(bm.note)}</div>${(() => { const mh = renderNoteMediaHtml(bm.note); return mh ? `<div class="note-attachments">${mh}</div>` : ""; })()}</div>` : ""}
      ${state.selectedSnapshot ? `<div class="field"><label>copia markdown</label><div class="snapshot-box">${esc(state.selectedSnapshot)}</div></div>` : ""}
    `;
  } else {
    $("inspector").innerHTML = `
      <div class="modal-hdr">
        <div style="display:flex;align-items:center;gap:6px;min-width:0">
          <h2>detalle</h2>
          ${bm.source ? `<span class="pill">${esc(bm.source)}</span>` : ""}
        </div>
        <div style="display:flex;gap:6px;flex-shrink:0">
          <button id="btnTrash" class="key key-sm key-danger" title="Mover a papelera">borrar</button>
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
      ${extractedHtml}
      <div class="field"><label>extracto</label><textarea id="iExcerpt" class="textarea" style="min-height:54px">${esc(bm.excerpt || "")}</textarea></div>
      <div class="field">
        <div class="note-label-row">
          <label>nota markdown</label>
          <button id="btnInspAttach" type="button" class="key note-attach-btn" title="Adjuntar imagen o archivo">📎 adjuntar</button>
          <input id="iAttachFile" type="file" multiple accept="image/*,.pdf,.txt,.md,.csv,.json,.zip" hidden />
        </div>
        <textarea id="iNote" class="textarea" placeholder="escribe o pega imágenes (Ctrl+V) / arrastra archivos…">${esc(bm.note || "")}</textarea>
        <div id="iNotePreview" class="note-attachments" hidden></div>
      </div>
      <label class="check-label"><input id="iFav" type="checkbox" ${bm.favorite ? "checked" : ""} /> favorito</label>
      <div class="row">
        ${state.collections.length ? `<button id="btnInspAuto" class="key key-sm">auto-clasificar</button>` : ""}
        <button id="btnInspSave" class="key key-sm key-accent">guardar</button>
      </div>
      ${state.selectedSnapshot ? `<div class="field"><label>copia markdown</label><div class="snapshot-box">${esc(state.selectedSnapshot)}</div></div>` : ""}
    `;
  }

  $("btnCloseInsp").onclick = closeInspector;
  bindNoteMediaEditor($("iNote"), $("iNotePreview"), $("btnInspAttach"), $("iAttachFile"));

  if ($("btnInspAuto")) $("btnInspAuto").onclick = () => withButtonBusy($("btnInspAuto"), "clasificando…", async () => {
    const sugg = await api("/api/agent/organize", {
      method: "POST",
      label: "clasificando…",
      body: {
        url: $("iUrl").value,
        title: $("iTitle").value,
        excerpt: $("iExcerpt").value,
        note: $("iNote").value,
      },
    });
    if (sugg.collectionId && state.collections.some((c) => c.id === sugg.collectionId)) {
      $("iCol").value = sugg.collectionId;
    }
    if (sugg.type) $("iType").value = sugg.type;
    const col = state.collections.find((c) => c.id === sugg.collectionId);
    toast(col ? `sugerido: ${col.title}` : "sin colección sugerida");
  });

  if ($("btnInspSave")) $("btnInspSave").onclick = () => withButtonBusy($("btnInspSave"), "guardando…", async () => {
    const payload = {
      title: $("iTitle").value,
      url: $("iUrl").value,
      collectionId: $("iCol").value,
      type: $("iType").value,
      excerpt: $("iExcerpt").value,
      note: $("iNote").value,
      favorite: $("iFav").checked,
      async: true,
    };
    const res = await api(`/api/bookmarks/${encodeURIComponent(bm.id)}`, { method: "PUT", body: payload, label: "guardando…" });
    state.selected = res.bookmark;
    upsertBookmarkInUi(res.bookmark, res.commit?.commitSha);
    toast("guardado");
    renderInspector();
  });

  if ($("btnTrash")) $("btnTrash").onclick = () => withButtonBusy($("btnTrash"), "moviendo…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}?async=true`, { method: "DELETE", label: "eliminando…" });
    state.items = state.items.map((x) => (x.id === bm.id ? { ...x, trashed: true } : x));
    closeInspector();
    renderAll();
    toast("movido a papelera");
  });
  if ($("btnRestore")) $("btnRestore").onclick = () => withButtonBusy($("btnRestore"), "restaurando…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}`, { method: "PUT", body: { trashed: false, async: true }, label: "restaurando…" });
    state.items = state.items.map((x) => (x.id === bm.id ? { ...x, trashed: false } : x));
    closeInspector();
    renderAll();
    toast("restaurado");
  });
  if ($("btnDelPerm")) $("btnDelPerm").onclick = () => withButtonBusy($("btnDelPerm"), "borrando…", async () => {
    await api(`/api/bookmarks/${encodeURIComponent(bm.id)}?permanent=true&async=true`, { method: "DELETE", label: "borrando…" });
    state.items = state.items.filter((x) => x.id !== bm.id);
    closeInspector();
    renderAll();
    toast("borrado");
  });
}

function openModal(html, { locked = false } = {}) {
  if (devicePollTimer) { clearInterval(devicePollTimer); devicePollTimer = null; }
  modalLocked = locked;
  $("modalBox").innerHTML = html;
  $("modalBackdrop").classList.add("open");
}

function closeModal(force = false) {
  if (modalLocked && !force) return;
  if (devicePollTimer) { clearInterval(devicePollTimer); devicePollTimer = null; }
  modalLocked = false;
  $("modalBackdrop").classList.remove("open");
}

function generateRandomKey() {
  const bytes = new Uint8Array(24);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, (b) => b.toString(16).padStart(2, "0")).join("");
}

function openSetupWizard({ firstRun = false } = {}) {
  const closeBtn = firstRun ? "" : `<button id="mX" class="key key-sm">x</button>`;
  let wizEnableEncoder = firstRun ? state.encoderAvailable : isSemanticEnabled();

  function renderEncoderOptionBox() {
    if (!state.encoderAvailable) return "";
    return `
      <label class="setup-ai-box">
        <input id="wizEnableEncoder" type="checkbox" ${wizEnableEncoder ? "checked" : ""} />
        <div class="setup-ai-copy">
          <div class="setup-ai-title">
            <span>Clasificación automática y búsqueda semántica en CPU</span>
            <span class="pill pill-amber">44 MB · ES/EN/ZH/JA</span>
          </div>
          <div class="setup-ai-desc">
            100% local, sin GPU ni Ollama. Si lo activas, descarga el modelo verificado (SHA-256) desde GitHub Releases y se duerme en ~16 MiB tras 5 min; si lo desactivas, solo usa reglas locales (~5 MB en reposo). Puedes cambiarlo en Ajustes cuando quieras.
          </div>
        </div>
      </label>
    `;
  }

  function bindEncoderToggle() {
    const el = $("wizEnableEncoder");
    if (el) el.onchange = () => { wizEnableEncoder = el.checked; };
  }

  function renderChoice() {
    openModal(`
      <div class="modal-hdr">
        <h2>${firstRun ? "bienvenido a tsuyu" : "almacenamiento"}</h2>
        ${closeBtn}
      </div>
      <div style="font-size:12.5px;color:var(--ink-soft)">
        Elige dónde quieres guardar tus marcadores, notas e imágenes. Puedes cambiarlo más adelante.
      </div>
      <div class="setup-grid">
        <button id="wizChooseLocal" type="button" class="setup-choice">
          <div class="setup-choice-title"><span class="pill pill-teal">LOC</span> Guardar en local</div>
          <div class="setup-choice-desc">Sin cuenta de GitHub. Todo se guarda en el disco local del servidor de forma instantánea y privada.</div>
        </button>
        <button id="wizChooseGh" type="button" class="setup-choice">
          <div class="setup-choice-title"><span class="pill pill-sky">GIT</span> Conectar con GitHub</div>
          <div class="setup-choice-desc">Sincroniza con un repositorio <strong>privado</strong> en tu cuenta de GitHub con historial completo.</div>
        </button>
      </div>
      ${firstRun ? renderEncoderOptionBox() : ""}
    `, { locked: firstRun });
    if ($("mX")) $("mX").onclick = () => closeModal(true);
    bindEncoderToggle();
    $("wizChooseLocal").onclick = renderLocal;
    $("wizChooseGh").onclick = () => renderGitHubAuth("device");
  }

  function renderLocal() {
    openModal(`
      <div class="modal-hdr">
        <h2>almacenamiento local</h2>
        ${closeBtn}
      </div>
      <div class="setup-notice">
        Tus marcadores, notas e imágenes se guardarán directamente en el volumen persistente local del servidor (sin necesidad de GitHub).
      </div>
      ${firstRun ? renderEncoderOptionBox() : ""}
      <div class="field">
        <label>clave de acceso (opcional — déjalo vacío si solo accedes en red local)</label>
        <div class="row">
          <input id="wizLocalKey" class="input" type="text" placeholder="sin clave (acceso directo en LAN)" value="${esc(getApiKey())}" />
          <button id="wizGenKey" type="button" class="key key-sm" style="flex:0 0 auto">generar</button>
        </div>
      </div>
      <div class="row-between">
        <button id="wizBack" type="button" class="key key-sm">← volver</button>
        <button id="wizSaveLocal" type="button" class="key key-accent">empezar en local</button>
      </div>
    `, { locked: firstRun });
    if ($("mX")) $("mX").onclick = () => closeModal(true);
    bindEncoderToggle();
    $("wizBack").onclick = renderChoice;
    $("wizGenKey").onclick = () => { $("wizLocalKey").value = generateRandomKey(); };
    $("wizSaveLocal").onclick = () => withButtonBusy($("wizSaveLocal"), "preparando…", async () => {
      const apiKey = $("wizLocalKey").value.trim();
      const body = { apiKey };
      if (firstRun && state.encoderAvailable) body.enableEncoder = wizEnableEncoder;
      await api("/api/setup/local", { method: "POST", body, label: "configurando…" });
      setApiKey(apiKey);
      try { localStorage.removeItem(STATE_CACHE_KEY); } catch {}
      closeModal(true);
      connectEvents();
      await syncState(false);
      toast(body.enableEncoder ? "bóveda lista · descargando modelo CPU en segundo plano" : "almacenamiento local listo");
    });
  }

  function renderGitHubAuth(tab = "device") {
    const hasServerClientId = state.githubDeviceFlowConfigured;
    openModal(`
      <div class="modal-hdr">
        <h2>conectar con github</h2>
        ${closeBtn}
      </div>
      <div class="setup-tabs">
        <button id="tabGhDevice" type="button" class="key key-sm ${tab === "device" ? "active" : ""}">conectar con github</button>
        <button id="tabGhPat" type="button" class="key key-sm ${tab === "pat" ? "active" : ""}">token personal</button>
      </div>
      ${tab === "device" ? `
        ${hasServerClientId ? "" : `
          <div class="field">
            <label>client id de tu github oauth app (con device flow activado)</label>
            <input id="wizGhClientId" class="input" placeholder="Ov23li…" />
            <div style="font-size:11px;color:var(--muted)">
              Crea una OAuth App en <a href="https://github.com/settings/developers" target="_blank" rel="noopener">GitHub Developer Settings ↗</a>, activa <strong>Enable Device Flow</strong> y pega aquí su Client ID (público, sin secreto).
            </div>
          </div>
        `}
        <div id="wizDeviceArea">
          <div class="setup-notice">
            Te daremos un código de un solo uso para autorizar Tsuyu directamente en <strong>github.com/login/device</strong>, sin configurar callbacks ni editar archivos <code>.env</code>.
          </div>
        </div>
        <div class="row-between">
          <button id="wizBack" type="button" class="key key-sm">← volver</button>
          <button id="wizStartDevice" type="button" class="key key-accent">obtener código de github</button>
        </div>
      ` : `
        <div class="field">
          <label>token personal de github (pat)</label>
          <input id="wizGhToken" class="input" type="password" placeholder="ghp_… o github_pat_…" />
          <div style="font-size:11px;color:var(--muted)">
            Puedes crear un <a href="https://github.com/settings/tokens/new?scopes=repo&description=tsuyu" target="_blank" rel="noopener">token clásico (scope repo) ↗</a> o un <a href="https://github.com/settings/personal-access-tokens/new" target="_blank" rel="noopener">Fine-Grained PAT ↗</a> con permiso <em>Contents: Read & Write</em>.
          </div>
        </div>
        <div class="row-between">
          <button id="wizBack" type="button" class="key key-sm">← volver</button>
          <button id="wizVerifyPat" type="button" class="key key-accent">continuar →</button>
        </div>
      `}
    `, { locked: firstRun });

    if ($("mX")) $("mX").onclick = () => closeModal(true);
    $("wizBack").onclick = renderChoice;
    $("tabGhDevice").onclick = () => renderGitHubAuth("device");
    $("tabGhPat").onclick = () => renderGitHubAuth("pat");

    if ($("wizStartDevice")) {
      $("wizStartDevice").onclick = () => withButtonBusy($("wizStartDevice"), "conectando…", async () => {
        const clientId = $("wizGhClientId")?.value.trim() || undefined;
        const start = await api("/api/setup/github/device/start", {
          method: "POST",
          body: { clientId },
          label: "conectando…",
        });
        $("wizStartDevice").hidden = true;
        $("wizDeviceArea").innerHTML = `
          <div class="device-code-box">
            <div style="font-size:12px;color:var(--muted)">Introduce este código en GitHub para autorizar Tsuyu:</div>
            <div class="device-code">${esc(start.userCode)}</div>
            <div class="row-between" style="justify-content:center">
              <button id="wizCopyCode" type="button" class="key key-sm">copiar código</button>
              <a class="key key-accent key-sm" href="${esc(start.verificationUri)}" target="_blank" rel="noopener">abrir github ↗</a>
            </div>
            <div id="wizPollStatus" style="font-size:11.5px;color:var(--muted);display:flex;align-items:center;gap:6px">
              <span class="spinner"></span> esperando autorización en GitHub…
            </div>
          </div>
        `;
        $("wizCopyCode").onclick = () => {
          navigator.clipboard?.writeText(start.userCode).catch(() => {});
          toast("código copiado");
        };
        const intervalMs = Math.max(5, Number(start.interval || 5)) * 1000;
        devicePollTimer = setInterval(async () => {
          try {
            const p = await api("/api/setup/github/device/poll", {
              method: "POST",
              body: { clientId, deviceCode: start.deviceCode },
              silent: true,
            });
            if (p.status === "authorized") {
              clearInterval(devicePollTimer);
              devicePollTimer = null;
              renderGitHubRepoStep(p);
            } else if (p.status === "error") {
              clearInterval(devicePollTimer);
              devicePollTimer = null;
              if ($("wizPollStatus")) $("wizPollStatus").textContent = `error: ${p.error}`;
              $("wizStartDevice").hidden = false;
            }
          } catch {}
        }, intervalMs);
      });
    }

    if ($("wizVerifyPat")) {
      $("wizVerifyPat").onclick = () => withButtonBusy($("wizVerifyPat"), "verificando…", async () => {
        const token = $("wizGhToken").value.trim();
        if (!token) { toast("pega tu token de GitHub"); return; }
        const info = await api("/api/setup/github/verify-token", {
          method: "POST",
          body: { token },
          label: "verificando…",
        });
        renderGitHubRepoStep(info);
      });
    }
  }

  function renderGitHubRepoStep(authInfo) {
    const existingList = authInfo.privateRepos || [];
    const defaultRepo = authInfo.suggestedRepo || `${authInfo.login}/tsuyu-vault`;
    openModal(`
      <div class="modal-hdr">
        <h2>configurar bóveda privada</h2>
        ${closeBtn}
      </div>
      <div style="font-size:12.5px;color:var(--ink-soft)">
        Conectado como <strong>@${esc(authInfo.login)}</strong>
      </div>
      ${existingList.length ? `
        <div class="field">
          <label>usar un repositorio privado existente (opcional)</label>
          <select id="wizExistingRepo" class="select">
            <option value="">— crear repositorio nuevo —</option>
            ${existingList.map((r) => `<option value="${esc(r.fullName)}">${esc(r.fullName)}</option>`).join("")}
          </select>
        </div>
      ` : ""}
      <div class="field">
        <label>repositorio privado de datos</label>
        <input id="wizRepoName" class="input" value="${esc(defaultRepo)}" placeholder="${esc(defaultRepo)}" />
      </div>
      <div id="wizRepoNotice" class="setup-notice">
        <strong>Aviso:</strong> Si <code>${esc(defaultRepo)}</code> no existe, Tsuyu creará un repositorio <strong>privado</strong> nuevo en tu cuenta de GitHub e inicializará las carpetas de la aplicación. Nunca se usarán repositorios públicos.
      </div>
      <label class="check-label">
        <input id="wizConfirmCreate" type="checkbox" checked />
        Confirmo crear o usar este repositorio privado en mi cuenta de GitHub
      </label>
      ${firstRun ? renderEncoderOptionBox() : ""}
      <div class="field">
        <label>clave de acceso a la app (opcional — déjalo vacío si solo accedes en red local)</label>
        <div class="row">
          <input id="wizGhApiKey" class="input" type="text" placeholder="sin clave (acceso directo en LAN)" value="${esc(getApiKey())}" />
          <button id="wizGenGhKey" type="button" class="key key-sm" style="flex:0 0 auto">generar</button>
        </div>
      </div>
      <div class="row-between">
        <button id="wizBackGh" type="button" class="key key-sm">← volver</button>
        <button id="wizFinishGh" type="button" class="key key-accent">crear y conectar</button>
      </div>
    `, { locked: firstRun });

    if ($("mX")) $("mX").onclick = () => closeModal(true);
    bindEncoderToggle();
    $("wizBackGh").onclick = () => renderGitHubAuth("device");
    $("wizGenGhKey").onclick = () => { $("wizGhApiKey").value = generateRandomKey(); };
    if ($("wizExistingRepo")) {
      $("wizExistingRepo").onchange = () => {
        const v = $("wizExistingRepo").value;
        $("wizRepoName").value = v || defaultRepo;
        updateNotice();
      };
    }
    const updateNotice = () => {
      const target = ($("wizRepoName").value || defaultRepo).trim();
      const exists = existingList.some((r) => r.fullName.toLowerCase() === target.toLowerCase());
      $("wizRepoNotice").innerHTML = exists
        ? `<strong>Repositorio existente:</strong> Tsuyu se conectará a tu repositorio privado <code>${esc(target)}</code> e inicializará los archivos que falten.`
        : `<strong>Aviso:</strong> Si <code>${esc(target)}</code> no existe, Tsuyu creará un repositorio <strong>privado</strong> nuevo en tu cuenta de GitHub e inicializará las carpetas de la aplicación.`;
    };
    $("wizRepoName").oninput = updateNotice;
    updateNotice();

    $("wizFinishGh").onclick = () => withButtonBusy($("wizFinishGh"), "conectando…", async () => {
      if (!$("wizConfirmCreate").checked) {
        toast("marca la casilla de confirmación primero");
        return;
      }
      const repo = $("wizRepoName").value.trim();
      if (!repo) { toast("indica un nombre de repositorio"); return; }
      const apiKey = $("wizGhApiKey").value.trim();
      const ghBody = {
        sessionId: authInfo.sessionId,
        repo,
        createIfMissing: true,
        apiKey,
      };
      if (firstRun && state.encoderAvailable) ghBody.enableEncoder = wizEnableEncoder;
      const res = await api("/api/setup/github/complete", {
        method: "POST",
        label: "inicializando…",
        body: ghBody,
      });
      setApiKey(apiKey);
      try { localStorage.removeItem(STATE_CACHE_KEY); } catch {}
      closeModal(true);
      connectEvents();
      await syncState(false);
      toast(res.created ? `repositorio privado ${res.repo} creado` : `conectado a ${res.repo}`);
    });
  }

  renderChoice();
}

function openApiKeyModal(notice = "") {
  openModal(`
    <div class="modal-hdr"><h2>clave api del servidor</h2><button id="mX" class="key key-sm">x</button></div>
    ${notice ? `<div style="font-size:12px;color:var(--danger)">${esc(notice)}</div>` : ""}
    <div class="field">
      <label>Clave API</label>
      <input id="kVal" class="input" type="password" value="${esc(getApiKey())}" placeholder="deja vacío si no hay clave configurada" />
    </div>
    <div class="row-end">
      <button id="mSave" class="key key-accent">guardar y conectar</button>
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
    if ($("quickCol")) $("quickCol").value = "unsorted";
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

  const chosenCol = $("quickCol")?.value || "unsorted";

  isQuickSaving = true;
  btn.disabled = true;
  btn.innerHTML = `<span class="spinner"></span> guardando…`;
  input.disabled = true;
  try {
    const res = await api("/api/bookmarks", {
      method: "POST",
      label: "guardando…",
      body: {
        url,
        title: isPureNote ? (leftover.length > 72 ? leftover.slice(0, 72) + "…" : leftover) : (leftover || undefined),
        note: leftover,
        type: isPureNote ? "note" : undefined,
        collectionId: chosenCol,
        autoOrganize: chosenCol === "unsorted",
        fetchMetadata: !isPureNote,
        saveSnapshot: !isPureNote,
        async: true,
        source: "quick-add",
      },
    });
    input.value = "";
    if ($("quickCol")) $("quickCol").value = "unsorted";
    closePopovers();
    const bm = res.bookmark || {};
    upsertBookmarkInUi(bm, res.commit?.commitSha);
    toast(res.updated ? "actualizado" : "añadido");
  } catch (err) {
    toast(`error: ${err.message}`);
  } finally {
    isQuickSaving = false;
    btn.disabled = false;
    btn.textContent = "guardar";
    input.disabled = false;
  }
}

function openAddModal(prefill = null) {
  const data = prefill && typeof prefill === "object" && !("target" in prefill) ? prefill : {};
  const isShare = Boolean(data.fromShare);
  const isNoteMode = data.mode === "note";
  const hasCols = state.collections.length > 0;
  const colOpts = `<option value="unsorted" selected>Automático</option>` +
    state.collections.map((c) => `<option value="${esc(c.id)}">${esc(c.title)}</option>`).join("");
  const hasAdvanced = Boolean(data.title || data.excerpt);
  openModal(`
    <div class="modal-hdr"><h2>${isShare ? "guardar compartido" : isNoteMode ? "nueva nota" : "nuevo marcador o nota"}</h2><button id="mX" class="key key-sm">x</button></div>
    ${isNoteMode ? "" : `<div class="field">
      <label>url (déjalo vacío para guardar una nota)</label>
      <div class="row"><input id="aUrl" class="input" value="${esc(data.url || "")}" placeholder="https://…" autofocus /><button id="aFetch" class="key key-sm" style="flex:0 0 auto">leer</button></div>
    </div>`}
    ${isNoteMode ? `<div class="field"><label>título (opcional)</label><input id="aTitle" class="input" value="${esc(data.title || "")}" placeholder="título de la nota…" /></div>` : ""}
    <div class="field">
      <div class="note-label-row">
        <label>${isNoteMode ? "nota" : "nota / comentario rápido"}</label>
        <button id="btnModalAttach" type="button" class="key note-attach-btn" title="Adjuntar imagen o archivo">📎 adjuntar</button>
        <input id="aAttachFile" type="file" multiple accept="image/*,.pdf,.txt,.md,.csv,.json,.zip" hidden />
      </div>
      <textarea id="aNote" class="textarea" style="min-height:${isNoteMode ? "120px" : "64px"}" placeholder="${isNoteMode ? "escribe tu nota o pega imágenes (Ctrl+V) / arrastra archivos…" : "escribe una nota o pega imágenes (Ctrl+V)…"}" ${isNoteMode ? "autofocus" : ""}>${esc(data.note || "")}</textarea>
      <div id="aNotePreview" class="note-attachments" hidden></div>
    </div>
    ${hasCols ? `<div class="field"><label>colección</label><select id="aCol" class="select">${colOpts}</select></div>` : ""}
    ${isNoteMode ? "" : `<details class="details-box" ${hasAdvanced ? "open" : ""}>
      <summary>más opciones (título, extracto, copia markdown)</summary>
      <div class="field"><label>título</label><input id="aTitle" class="input" value="${esc(data.title || "")}" placeholder="se detecta automáticamente si lo dejas vacío" /></div>
      <div class="field" style="margin-top:8px"><label>extracto</label><textarea id="aExcerpt" class="textarea" style="min-height:48px">${esc(data.excerpt || "")}</textarea></div>
      <div class="row" style="margin-top:8px">
        ${hasCols ? `<label class="check-label"><input id="aAuto" type="checkbox" checked /> clasificar automáticamente</label>` : ""}
        <label class="check-label"><input id="aSnap" type="checkbox" ${data.url ? "checked" : ""} /> copia markdown</label>
      </div>
    </details>`}
    <div class="row-end">
      <button id="aSave" class="key key-accent">guardar</button>
    </div>
  `);
  $("mX").onclick = closeModal;
  bindNoteMediaEditor($("aNote"), $("aNotePreview"), $("btnModalAttach"), $("aAttachFile"));
  if ($("aFetch")) $("aFetch").onclick = () => withButtonBusy($("aFetch"), "leyendo…", async () => {
    const url = $("aUrl").value.trim();
    if (!url) { toast("introduce una url para leer metadatos"); return; }
    const meta = await api("/api/fetch-metadata", { method: "POST", body: { url, snapshot: false }, label: "leyendo…" });
    if ($("aTitle") && !$("aTitle").value) $("aTitle").value = meta.title || "";
    if ($("aExcerpt") && !$("aExcerpt").value) $("aExcerpt").value = meta.excerpt || "";
    toast("metadatos leídos");
  });
  $("aSave").onclick = () => withButtonBusy($("aSave"), "guardando…", async () => {
    const url = ($("aUrl")?.value || "").trim();
    const title = ($("aTitle")?.value || "").trim();
    const excerpt = ($("aExcerpt")?.value || "").trim();
    const note = ($("aNote")?.value || "").trim();
    if (!url && !title && !note) {
      toast("introduce una url o una nota");
      return;
    }
    const isPureNote = !url;
    const chosenCol = $("aCol")?.value || "unsorted";
    const autoCheck = $("aAuto") ? $("aAuto").checked : true;
    const res = await api("/api/bookmarks", {
      method: "POST",
      label: "guardando…",
      body: {
        url,
        title: title || undefined,
        excerpt: excerpt || undefined,
        note,
        collectionId: chosenCol,
        type: isPureNote ? "note" : undefined,
        autoOrganize: chosenCol === "unsorted" && autoCheck,
        saveSnapshot: isPureNote ? false : Boolean($("aSnap")?.checked),
        fetchMetadata: !isPureNote,
        async: true,
        source: data.source || "web",
      },
    });
    upsertBookmarkInUi(res.bookmark, res.commit?.commitSha);
    toast(res.updated ? "actualizado" : "añadido");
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
    <div class="field"><label>descripción (guía la clasificación en CPU)</label><input id="cDesc" class="input" placeholder="Cocina, platos, ingredientes, cenas…" /></div>
    <div class="row-end"><button id="cSave" class="key key-accent">crear</button></div>
  `);
  $("mX").onclick = closeModal;
  $("cSave").onclick = () => withButtonBusy($("cSave"), "creando…", async () => {
    const title = $("cTitle").value.trim();
    if (!title) return;
    const id = title.toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-|-$/g, "");
    await api("/api/collections", {
      method: "POST",
      label: "guardando…",
      body: { id, title, icon: $("cIcon").value.trim().toUpperCase() || "ARC", pill: $("cPill").value, description: $("cDesc").value.trim(), async: true },
    });
    toast(`colección "${title}" creada`);
    closeModal();
    await syncState();
  });
}

function openEditColModal(col) {
  if (!col) return;
  const pills = ["teal", "violet", "sky", "amber", "coral", "lime"];
  openModal(`
    <div class="modal-hdr"><h2>editar colección</h2><button id="mX" class="key key-sm">x</button></div>
    <div class="row">
      <div class="field" style="flex:0 0 84px"><label>código</label><input id="ecIcon" class="input" value="${esc(col.icon || "ARC")}" maxlength="4" /></div>
      <div class="field"><label>nombre</label><input id="ecTitle" class="input" value="${esc(col.title || "")}" /></div>
    </div>
    <div class="field"><label>pill de color</label><select id="ecPill" class="select">${pills.map((p) => `<option value="${p}" ${(col.pill || "teal") === p ? "selected" : ""}>${p}</option>`).join("")}</select></div>
    <div class="field"><label>descripción (guía la clasificación en CPU)</label><input id="ecDesc" class="input" value="${esc(col.description || "")}" placeholder="Palabras clave o temas de esta colección…" /></div>
    <div class="row-end"><button id="ecSave" class="key key-accent">guardar</button></div>
  `);
  $("mX").onclick = closeModal;
  $("ecSave").onclick = () => withButtonBusy($("ecSave"), "guardando…", async () => {
    const title = $("ecTitle").value.trim();
    if (!title) { toast("el nombre no puede estar vacío"); return; }
    const payload = {
      title,
      icon: $("ecIcon").value.trim().toUpperCase() || "ARC",
      pill: $("ecPill").value,
      description: $("ecDesc").value.trim(),
      async: true,
    };
    const res = await api(`/api/collections/${encodeURIComponent(col.id)}`, {
      method: "PUT",
      label: "guardando…",
      body: payload,
    });
    const updated = res?.collection || { ...col, ...payload };
    state.collections = state.collections.map((c) => (c.id === col.id ? { ...c, ...updated } : c));
    renderAll();
    toast(`colección "${title}" actualizada`);
    closeModal();
  });
}

function openConfigModal() {
  const c = state.config;
  const encEnabled = isSemanticEnabled();
  const storageSummary = state.storageMode === "local"
    ? `<span class="pill pill-teal">LOCAL</span> <span>carpeta local del servidor</span>`
    : `<span class="pill pill-sky">GITHUB</span> <span>${esc(state.repo || "sin configurar")}</span>`;
  const encoderStatusBadge = !state.encoderAvailable
    ? `<span class="pill">NO DISPONIBLE</span> <span>sidecar tsuyu-encoder no conectado</span>`
    : encEnabled
      ? `<span class="pill pill-teal">ACTIVO</span> <span>${state.semanticIndexedCount} indexados · 44 MB CPU</span>`
      : `<span class="pill pill-amber">DESACTIVADO</span> <span>solo reglas locales (~5 MB en reposo)</span>`;
  openModal(`
    <div class="modal-hdr"><h2>configuración</h2><button id="mX" class="key key-sm">x</button></div>
    <div class="field">
      <label>tema</label>
      <select id="cfgTheme" class="select">
        <option value="light" ${c.ui?.theme !== "dark" ? "selected" : ""}>putty (claro)</option>
        <option value="dark" ${c.ui?.theme === "dark" ? "selected" : ""}>charcoal (oscuro)</option>
      </select>
    </div>

    <div class="config-section">
      <h3>clasificación y búsqueda semántica (cpu)</h3>
      <div class="row-between">
        <div id="cfgEncStatus" style="display:flex;align-items:center;gap:8px;font-size:12px;min-width:0;overflow-wrap:anywhere">${encoderStatusBadge}</div>
        ${state.encoderAvailable ? `<button id="cfgReindex" type="button" class="key key-sm" ${encEnabled ? "" : "disabled"}>reindexar</button>` : ""}
      </div>
      ${state.encoderAvailable ? `
        <label class="setup-ai-box" style="margin-top:2px">
          <input id="cfgEncoderToggle" type="checkbox" ${encEnabled ? "checked" : ""} />
          <div class="setup-ai-copy">
            <div class="setup-ai-title"><span>Activar encoder semántico local (ES/EN/ZH/JA)</span></div>
            <div class="setup-ai-desc">Clasifica marcadores automáticamente por significado y activa la búsqueda semántica en CPU. Al activarlo por primera vez descarga el modelo (~44 MB) verificado con SHA-256 desde GitHub Releases y se descarga de RAM tras 5 min sin uso.</div>
          </div>
        </label>
      ` : `<div style="font-size:11.5px;color:var(--muted)">Arranca con <code>docker compose up -d</code> o define <code>TSUYU_ENCODER_URL</code> para activar el encoder local en CPU.</div>`}
    </div>

    <div class="row-end"><button id="cfgSave" class="key key-accent key-sm">guardar ajustes</button></div>

    <div class="config-section">
      <h3>almacenamiento</h3>
      <div class="row-between">
        <div style="display:flex;align-items:center;gap:8px;font-size:12px;min-width:0;overflow-wrap:anywhere">${storageSummary}</div>
        <button id="cfgStorage" type="button" class="key key-sm">cambiar…</button>
      </div>
    </div>

    <div class="config-section">
      <h3>importar</h3>
      <div class="field">
        <label>favoritos navegador (.html), instagram/tiktok/x (.json/.js/.txt), notas (.md) o raindrop (.csv)</label>
        <input id="impF" type="file" accept=".html,.htm,.json,.js,.csv,.txt,.md" class="input" />
      </div>
      <div class="row-between">
        <label class="check-label"><input id="impAuto" type="checkbox" checked /> clasificar automáticamente al importar</label>
        <button id="impGo" class="key key-accent key-sm">importar</button>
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
  if ($("cfgStorage")) $("cfgStorage").onclick = () => openSetupWizard({ firstRun: false });
  if ($("cfgEncoderToggle") && $("cfgReindex")) {
    $("cfgEncoderToggle").onchange = () => {
      $("cfgReindex").disabled = !$("cfgEncoderToggle").checked;
    };
  }
  if ($("cfgReindex")) {
    $("cfgReindex").onclick = () => withButtonBusy($("cfgReindex"), "indexando…", async () => {
      const res = await api("/api/search/reindex", { method: "POST", label: "indexando…" });
      state.semanticIndexedCount = Number(res.totalIndexed || 0);
      if ($("cfgEncStatus")) {
        $("cfgEncStatus").innerHTML = `<span class="pill pill-teal">ACTIVO</span> <span>${state.semanticIndexedCount} indexados · 44 MB CPU</span>`;
      }
      toast(`índice semántico actualizado (${res.totalIndexed}/${res.totalActive})`);
    });
  }
  $("cfgSave").onclick = () => withButtonBusy($("cfgSave"), "guardando…", async () => {
    const wasEnabled = isSemanticEnabled();
    const prevMode = String(state.config?.agent?.mode || "encoder").toLowerCase();
    saveUiPref({ theme: $("cfgTheme").value });
    let serverChanged = false;
    if ($("cfgEncoderToggle")) {
      const wantEnc = $("cfgEncoderToggle").checked;
      const nextMode = wantEnc ? "encoder" : "heuristic";
      if (nextMode !== prevMode || state.config?.agent?.enabled === false) {
        serverChanged = true;
      }
      state.config.agent = { ...(state.config.agent || {}), enabled: true, mode: nextMode };
      if (!wantEnc) {
        state.semanticQuery = "";
        state.semanticRanks = new Map();
      }
    }
    if (serverChanged) {
      await api("/api/config?async=true", { method: "PUT", body: state.config, label: "guardando…" });
    }
    applyThemeAndUi();
    renderGrid();
    const nowEnabled = isSemanticEnabled();
    toast(!wasEnabled && nowEnabled ? "encoder activado · preparando modelo en segundo plano" : "configuración guardada");
    closeModal();
  });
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
      toast(`importados ${res.imported} elementos`);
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

async function moveBookmarkToCollection(bmId, targetColId) {
  const item = state.items.find((x) => x.id === bmId);
  if (!item || item.collectionId === targetColId) return;
  try {
    const res = await api(`/api/bookmarks/${encodeURIComponent(bmId)}`, {
      method: "PUT",
      label: "moviendo…",
      body: { collectionId: targetColId, async: true },
    });
    if (res?.bookmark) {
      upsertBookmarkInUi(res.bookmark);
      if (state.selected?.id === bmId) {
        state.selected = res.bookmark;
        renderInspector();
      }
    }
    const col = state.collections.find((c) => c.id === targetColId);
    toast(col ? `movido a ${col.title}` : "quitado de la colección");
  } catch (err) {
    toast(`error: ${err.message}`);
  }
}

function closeMobileSidebar() {
  $("sidebar")?.classList.remove("mobile-open");
  $("sidebarBackdrop")?.classList.remove("open");
}

function switchView(viewId) {
  state.activeView = viewId;
  state.query = "";
  state.semanticQuery = "";
  state.semanticRanks = new Map();
  if ($("searchInput")) $("searchInput").value = "";
  closeMobileSidebar();
  if (state.selected && !filterItems().some((x) => x.id === state.selected.id)) {
    closeInspector();
  }
  renderAll();
}

function bindEvents() {
  if ($("btnMenu")) $("btnMenu").onclick = () => {
    $("sidebar")?.classList.toggle("mobile-open");
    $("sidebarBackdrop")?.classList.toggle("open");
  };
  if ($("sidebarBackdrop")) $("sidebarBackdrop").onclick = closeMobileSidebar;

  $("systemNav").onclick = (e) => { const b = e.target.closest("[data-view]"); if (b) switchView(b.dataset.view); };
  $("collectionsNav").onclick = async (e) => {
    const editBtn = e.target.closest("[data-edit-col]");
    if (editBtn) {
      e.stopPropagation();
      const col = state.collections.find((c) => c.id === editBtn.dataset.editCol);
      if (col) openEditColModal(col);
      return;
    }
    const delBtn = e.target.closest("[data-del-col]");
    if (delBtn) {
      e.stopPropagation();
      const colId = delBtn.dataset.delCol;
      const colTitle = delBtn.dataset.delTitle || colId;
      if (!confirm(`¿Eliminar la colección "${colTitle}"? Los elementos seguirán en Todos.`)) return;
      try {
        await api(`/api/collections/${encodeURIComponent(colId)}?async=true`, { method: "DELETE", label: "eliminando…" });
        state.collections = state.collections.filter((c) => c.id !== colId && c.parentId !== colId);
        state.items = state.items.map((x) => (x.collectionId === colId ? { ...x, collectionId: "unsorted" } : x));
        if (state.activeView === `col:${colId}`) state.activeView = "all";
        renderAll();
        toast(`colección "${colTitle}" eliminada`);
      } catch (err) {
        toast(`error: ${err.message}`);
      }
      return;
    }
    const b = e.target.closest("[data-view]");
    if (b) switchView(b.dataset.view);
  };
  $("filtersNav").onclick = (e) => {
    const b = e.target.closest("[data-fq]");
    if (!b) return;
    const fq = b.dataset.fq;
    state.query = state.query.trim() === fq.trim() ? "" : fq;
    $("searchInput").value = state.query;
    state.activeView = "all";
    closeMobileSidebar();
    renderAll();
  };
  $("searchInput").oninput = (e) => {
    state.query = e.target.value;
    const trimmed = state.query.trim();
    clearTimeout(semanticSearchTimer);
    if (!trimmed || trimmed.length < 3 || !isSemanticEnabled()) {
      state.semanticQuery = "";
      state.semanticRanks = new Map();
      renderSidebar();
      renderGrid();
      return;
    }
    renderSidebar();
    renderGrid();
    // Debounced hybrid semantic search (runs in ~35 ms on CPU without blocking typing)
    const seq = ++semanticSearchSeq;
    semanticSearchTimer = setTimeout(async () => {
      try {
        const res = await api(`/api/search?q=${encodeURIComponent(trimmed)}&limit=50`, { silent: true });
        if (seq !== semanticSearchSeq || state.query.trim() !== trimmed) return;
        const nextMap = new Map();
        for (const m of (res.matches || [])) {
          if (m && m.id) nextMap.set(m.id, m);
        }
        state.semanticQuery = trimmed;
        state.semanticRanks = nextMap;
        renderGrid();
      } catch {}
    }, 180);
  };
  $("sortSelect").onchange = (e) => saveUiPref({ sortBy: e.target.value });
  $("viewSelect").onchange = (e) => saveUiPref({ viewMode: e.target.value });
  $("btnTheme").onclick = () => saveUiPref({ theme: state.config.ui?.theme === "dark" ? "light" : "dark" });

  // Drag-and-drop bookmark cards onto collections in the sidebar to move between collections
  $("bmGrid").addEventListener("dragstart", (e) => {
    const card = e.target.closest(".bm-card");
    if (!card || card.getAttribute("draggable") !== "true") return;
    e.dataTransfer.setData("text/plain", card.dataset.id || "");
    e.dataTransfer.effectAllowed = "move";
  });

  const sidebarScroll = document.querySelector(".sidebar-scroll");
  if (sidebarScroll) {
    sidebarScroll.addEventListener("dragover", (e) => {
      const target = e.target.closest("[data-drop-col]");
      if (!target) return;
      e.preventDefault();
      e.dataTransfer.dropEffect = "move";
      target.classList.add("drag-over");
    });
    sidebarScroll.addEventListener("dragleave", (e) => {
      const target = e.target.closest("[data-drop-col]");
      if (target) target.classList.remove("drag-over");
    });
    sidebarScroll.addEventListener("drop", async (e) => {
      const target = e.target.closest("[data-drop-col]");
      if (!target) return;
      e.preventDefault();
      target.classList.remove("drag-over");
      const bmId = e.dataTransfer.getData("text/plain");
      if (bmId) await moveBookmarkToCollection(bmId, target.dataset.dropCol);
    });
  }

  $("bmGrid").onclick = (e) => {
    const card = e.target.closest(".bm-card");
    if (!card) return;
    openInspector(card.dataset.id);
  };

  if ($("btnNewNote")) $("btnNewNote").onclick = () => { closePopovers(); openAddModal({ mode: "note", url: "", note: "" }); };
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
    else if (mode === "note") openAddModal({ mode: "note", url: "", note: "" });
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

if ("serviceWorker" in navigator) {
  window.addEventListener("load", () => {
    navigator.serviceWorker.register("/sw.js").catch(() => {});
  });
}
