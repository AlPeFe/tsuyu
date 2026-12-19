import { getCachedState, getServerConfig, syncState } from "../lib/api-client.js";

const ext = typeof browser !== "undefined" ? browser : chrome;
const $ = (id) => document.getElementById(id);
let cache = null;
let srvCfg = { serverUrl: "", apiKey: "" };

function esc(s) {
  return String(s ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
}

function thumbFor(i) {
  if (i.thumbnailPath && srvCfg.serverUrl) {
    const q = srvCfg.apiKey ? `?key=${encodeURIComponent(srvCfg.apiKey)}` : "";
    return `${srvCfg.serverUrl.replace(/\/+$/, "")}/api/thumbnails/${encodeURIComponent(i.id)}${q}`;
  }
  return i.cover || "";
}

function render() {
  if (!cache) return;
  const q = ($("q").value || "").trim().toLowerCase();
  const col = $("col").value;
  const items = (cache.items || []).filter((i) => {
    if (i.trashed) return false;
    if (col === "unsorted" && i.collectionId !== "unsorted") return false;
    if (col === "favorites" && !i.favorite) return false;
    if (col.startsWith("col:") && i.collectionId !== col.slice(4)) return false;
    if (q) {
      const hay = `${i.title} ${i.url} ${i.domain} ${(i.tags || []).map((t) => "#" + t).join(" ")}`.toLowerCase();
      if (!q.split(/\s+/).every((t) => hay.includes(t))) return false;
    }
    return true;
  });

  $("meta").textContent = `${items.length} items · ${cache.repo || "sin conectar"}`;
  $("list").innerHTML = items.length
    ? items.map((i) => {
        const src = thumbFor(i);
        return `<a class="item" href="${esc(i.url)}" target="_blank" rel="noopener">
          ${src ? `<img class="item-thumb" src="${esc(src)}" alt="" loading="lazy" onerror="this.remove()" />` : ""}
          <div class="item-body">
            <div class="item-title">${i.favorite ? "★ " : ""}${esc(i.title)}</div>
            <div class="item-sub"><span>${esc(i.domain)}</span>${(i.tags || []).slice(0, 4).map((t) => `<span>#${esc(t)}</span>`).join("")}</div>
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
  $("col").innerHTML = `<option value="all">Todos</option><option value="unsorted">Sin ordenar</option><option value="favorites">Favoritos</option>` +
    (cache.collections || []).map((c) => `<option value="col:${esc(c.id)}">${esc(c.title)}</option>`).join("");
  $("col").value = prev;
  render();
}

$("q").oninput = render;
$("col").onchange = render;
$("btnOpts").onclick = () => ext.runtime.openOptionsPage();
$("btnSync").onclick = () => { $("meta").textContent = "sincronizando…"; load(true).catch((e) => { $("meta").textContent = `error: ${e.message}`; }); };
load(false);
