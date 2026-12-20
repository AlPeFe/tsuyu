import { getCachedState, getServerConfig, syncState } from "../lib/api-client.js";

const ext = typeof browser !== "undefined" ? browser : chrome;
const $ = (id) => document.getElementById(id);
let cache = null;
let srvCfg = { serverUrl: "", apiKey: "" };

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

function thumbFor(i) {
  const base = (srvCfg.serverUrl || "").replace(/\/+$/, "");
  const q = srvCfg.apiKey ? `?key=${encodeURIComponent(srvCfg.apiKey)}` : "";
  if (i.thumbnailPath && base) return `${base}/api/thumbnails/${encodeURIComponent(i.id)}${q}`;
  if (i.cover && i.cover.startsWith("/") && base) return `${base}${i.cover}${q}`;
  return i.cover || "";
}

function safeHref(raw) {
  const s = String(raw ?? "").trim();
  if (!s) return "#";
  try {
    const u = new URL(s);
    if (u.protocol === "http:" || u.protocol === "https:") return u.toString();
  } catch {}
  return "#";
}

function hrefFor(i) {
  if (i.url) return safeHref(i.url);
  return safeHref((srvCfg.serverUrl || "").replace(/\/+$/, ""));
}

function render() {
  if (!cache) return;
  const q = ($("q").value || "").trim().toLowerCase();
  const col = $("col").value;
  const items = (cache.items || []).filter((i) => {
    if (i.trashed) return false;
    if (col === "favorites" && !i.favorite) return false;
    if (col.startsWith("col:") && i.collectionId !== col.slice(4)) return false;
    if (q) {
      const hay = `${i.title || ""} ${i.url || ""} ${i.domain || ""} ${i.excerpt || ""}`.toLowerCase();
      if (!q.split(/\s+/).every((t) => hay.includes(t))) return false;
    }
    return true;
  });

  const label = cache.storageMode === "local" ? "local" : (cache.repo || "sin conectar");
  $("meta").textContent = `${items.length} elementos · ${label}`;
  $("list").innerHTML = items.length
    ? items.map((i) => {
        const src = thumbFor(i);
        const sub = i.domain || (i.type === "note" ? "nota" : "archivo");
        return `<a class="item" href="${esc(hrefFor(i))}" target="_blank" rel="noopener">
          ${src ? `<img class="item-thumb" src="${esc(src)}" alt="" loading="lazy" onerror="this.remove()" />` : ""}
          <div class="item-body">
            <div class="item-title">${i.favorite ? "★ " : ""}${esc(i.title || "Sin título")}</div>
            <div class="item-sub"><span>${esc(sub)}</span></div>
          </div>
        </a>`;
      }).join("")
    : `<div style="padding:18px;text-align:center;color:var(--muted)">sin resultados</div>`;
}

async function load(force = false) {
  srvCfg = await getServerConfig();
  cache = force ? await syncState() : await getCachedState();
  if (!cache.syncedAt) {
    try { cache = await syncState(); } catch (err) { $("meta").textContent = `error: ${err.message}`; }
  }
  const prev = $("col").value || "all";
  $("col").innerHTML = `<option value="all">Todos</option><option value="favorites">Favoritos</option>` +
    (cache.collections || []).map((c) => `<option value="col:${esc(c.id)}">${esc(c.title)}</option>`).join("");
  $("col").value = prev;
  render();
}

$("q").oninput = render;
$("col").onchange = render;
$("btnOpts").onclick = () => ext.runtime.openOptionsPage();
$("btnSync").onclick = () => { $("meta").textContent = "sincronizando…"; load(true).catch((e) => { $("meta").textContent = `error: ${e.message}`; }); };
load(false);
