/**
 * API client for Firefox Extension -> tsuyu server (.NET 10, local or GitHub backend).
 */

const ext = typeof browser !== "undefined" ? browser : chrome;

const TRACKING_PARAMS = new Set([
  "utm_source",
  "utm_medium",
  "utm_campaign",
  "utm_term",
  "utm_content",
  "fbclid",
  "gclid",
  "ref",
]);

export function normalizeUrl(raw) {
  const url = (raw || "").trim();
  if (!url) return "";
  try {
    const u = new URL(url);
    if (u.pathname.length > 1 && u.pathname.endsWith("/")) u.pathname = u.pathname.slice(0, -1);
    for (const key of [...u.searchParams.keys()]) {
      if (TRACKING_PARAMS.has(key.toLowerCase())) u.searchParams.delete(key);
    }
    if (u.hash === "#") u.hash = "";
    return u.toString();
  } catch {
    return url;
  }
}

export function findExistingItem(items, url) {
  const norm = normalizeUrl(url);
  if (!norm) return null;
  return (items || []).find((i) => !i.trashed && i.url && normalizeUrl(i.url) === norm) || null;
}

export async function getServerConfig() {
  const res = await ext.storage.local.get(["tsuyu_server"]);
  return res.tsuyu_server || { serverUrl: "", apiKey: "" };
}

export async function setServerConfig({ serverUrl, apiKey }) {
  const cleanUrl = (serverUrl || "").trim().replace(/\/+$/, "");
  await ext.storage.local.set({ tsuyu_server: { serverUrl: cleanUrl, apiKey: (apiKey || "").trim() } });
}

export async function getCachedState() {
  const res = await ext.storage.local.get(["tsuyu_cache"]);
  return res.tsuyu_cache || {
    repo: "",
    storageMode: "",
    headSha: "",
    syncedAt: null,
    config: {},
    collections: [],
    items: [],
  };
}

export async function setCachedState(cache) {
  await ext.storage.local.set({ tsuyu_cache: cache });
}

export async function serverRequest(path, { method = "GET", body = null, override = null } = {}) {
  const cfg = override || (await getServerConfig());
  if (!cfg.serverUrl) {
    throw new Error("Configura la URL de tu servidor tsuyu en Opciones (ej. https://tsuyu.alpefe.me).");
  }
  const base = cfg.serverUrl.replace(/\/+$/, "");
  const headers = {};
  if (cfg.apiKey) headers.Authorization = `Bearer ${cfg.apiKey}`;
  if (body !== null) headers["Content-Type"] = "application/json";

  const resp = await fetch(`${base}${path}`, {
    method,
    headers,
    body: body !== null ? JSON.stringify(body) : undefined,
    cache: "no-store",
  });
  const text = await resp.text();
  let data = null;
  try { data = text ? JSON.parse(text) : null; } catch { data = text; }
  if (!resp.ok) throw new Error((data && data.error) || text || `HTTP ${resp.status}`);
  return data;
}

export async function checkHealth(override = null) {
  return serverRequest("/api/health", { override });
}

export async function syncState(override = null) {
  const data = await serverRequest("/api/state", { override });
  const cache = {
    repo: data.repo || "",
    storageMode: data.storageMode || "",
    branch: data.branch || "main",
    headSha: data.headSha || "",
    syncedAt: new Date().toISOString(),
    config: data.config || {},
    collections: data.collections || [],
    items: data.items || [],
  };
  await setCachedState(cache);
  return cache;
}

/**
 * Saves a link or standalone note using fast async write-behind mode by default.
 * Does NOT overwrite `itemSource` so the backend accurately detects YouTube/TikTok/IG/X/Reddit/GitHub.
 */
export async function saveBookmark(payload) {
  const body = {
    async: true,
    ...payload,
  };
  const res = await serverRequest("/api/bookmarks", {
    method: "POST",
    body,
  });
  if (res?.bookmark) {
    try {
      const cache = await getCachedState();
      const bm = res.bookmark;
      const items = Array.isArray(cache.items) ? [...cache.items] : [];
      const idx = items.findIndex((i) => i.id === bm.id);
      if (idx >= 0) items[idx] = { ...items[idx], ...bm };
      else items.unshift(bm);
      await setCachedState({ ...cache, items });
    } catch {}
  }
  syncState().catch(() => {});
  return res;
}

export async function uploadAttachment(dataBase64, filename = "captura.png", contentType = "image/png") {
  return serverRequest("/api/attachments", {
    method: "POST",
    body: { dataBase64, filename, contentType },
  });
}

export async function organizeDraft(draft) {
  return serverRequest("/api/agent/organize", { method: "POST", body: draft });
}

export async function updateRemoteConfig(config) {
  return serverRequest("/api/config", { method: "PUT", body: config });
}

export function formatSaveAck(res) {
  const sha = res?.commit?.commitSha;
  if (sha) return `guardado (${String(sha).slice(0, 7)})`;
  if (res?.queued) return "guardado (sincronizando en 2.º plano)";
  return "guardado";
}

/**
 * Captures the active Firefox tab viewport and downscales it to a compact 360x225 JPEG data URL (~10-15 KB).
 */
export async function captureTabThumbnail(windowId, width = 360, height = 225) {
  try {
    const rawDataUrl = await ext.tabs.captureVisibleTab(windowId, { format: "jpeg", quality: 75 });
    if (!rawDataUrl) return null;
    const blob = await (await fetch(rawDataUrl)).blob();
    const bitmap = await createImageBitmap(blob);
    const canvas = typeof OffscreenCanvas !== "undefined"
      ? new OffscreenCanvas(width, height)
      : Object.assign(document.createElement("canvas"), { width, height });
    const ctx = canvas.getContext("2d");
    const scale = Math.max(width / bitmap.width, height / bitmap.height);
    const sw = width / scale;
    const sh = height / scale;
    const sx = (bitmap.width - sw) / 2;
    ctx.drawImage(bitmap, sx, 0, sw, sh, 0, 0, width, height);
    bitmap.close?.();

    if (canvas.convertToBlob) {
      const outBlob = await canvas.convertToBlob({ type: "image/jpeg", quality: 0.72 });
      const buf = new Uint8Array(await outBlob.arrayBuffer());
      let bin = "";
      for (let i = 0; i < buf.length; i++) bin += String.fromCharCode(buf[i]);
      return `data:image/jpeg;base64,${btoa(bin)}`;
    }
    return canvas.toDataURL("image/jpeg", 0.72);
  } catch {
    return null;
  }
}
