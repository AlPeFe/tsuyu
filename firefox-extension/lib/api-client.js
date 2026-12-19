/**
 * Thin DNS API client for Firefox Extension -> Docker tsuyu server (e.g. https://tsuyu.alpefe.me).
 */

const ext = typeof browser !== "undefined" ? browser : chrome;

export function normalizeUrl(raw) {
  let url = (raw || "").trim();
  if (!url) return "";
  try {
    const u = new URL(url);
    if (u.pathname.length > 1 && u.pathname.endsWith("/")) u.pathname = u.pathname.slice(0, -1);
    return u.toString();
  } catch {
    return url;
  }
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
  return res.tsuyu_cache || { repo: "", headSha: "", syncedAt: null, config: {}, collections: [], items: [] };
}

export async function setCachedState(cache) {
  await ext.storage.local.set({ tsuyu_cache: cache });
}

export async function serverRequest(path, { method = "GET", body = null, override = null } = {}) {
  const cfg = override || (await getServerConfig());
  if (!cfg.serverUrl) {
    throw new Error("Configura la URL DNS de tu servidor tsuyu en Opciones (ej. https://tsuyu.alpefe.me).");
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

export async function saveBookmark(payload) {
  const res = await serverRequest("/api/bookmarks", {
    method: "POST",
    body: { ...payload, source: "firefox" },
  });
  // Refresh local cache in background
  syncState().catch(() => {});
  return res;
}

export async function organizeDraft(draft) {
  return serverRequest("/api/agent/organize", { method: "POST", body: draft });
}

export async function updateRemoteConfig(config) {
  return serverRequest("/api/config", { method: "PUT", body: config });
}

export async function getThumbnailUrl(item) {
  const srv = await getServerConfig();
  if (item.thumbnailPath && srv.serverUrl) {
    const base = srv.serverUrl.replace(/\/+$/, "");
    const q = srv.apiKey ? `?key=${encodeURIComponent(srv.apiKey)}` : "";
    return `${base}/api/thumbnails/${encodeURIComponent(item.id)}${q}`;
  }
  return item.cover || "";
}

/**
 * Captures the active Firefox tab viewport and downscales it to a compact 360x225 JPEG data URL (~10-15 KB)
 * so every saved bookmark gets an exact real mini-screenshot (even on logged-in sites).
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
    // Center-top crop preserving aspect ratio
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
