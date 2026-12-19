import { captureTabThumbnail, getCachedState, getServerConfig, normalizeUrl, organizeDraft, saveBookmark, syncState } from "../lib/api-client.js";

const ext = typeof browser !== "undefined" ? browser : chrome;
const $ = (id) => document.getElementById(id);

let pageMeta = {};
let capturedThumb = null;

async function init() {
  $("btnOpts").onclick = $("btnGoOpts").onclick = () => ext.runtime.openOptionsPage();
  $("btnSide").onclick = () => ext.sidebarAction?.toggle?.();

  const srv = await getServerConfig();
  if (!srv.serverUrl) {
    $("setupBox").style.display = "block";
    $("mainForm").style.display = "none";
    $("hostPill").textContent = "OFF";
    return;
  }

  try { $("hostPill").textContent = new URL(srv.serverUrl).host; } catch { $("hostPill").textContent = "DNS"; }

  let cache = await getCachedState();
  if (!cache.syncedAt) {
    $("pMsg").textContent = "sincronizando…";
    try { cache = await syncState(); $("pMsg").textContent = ""; }
    catch (err) { $("pMsg").textContent = `error: ${err.message}`; }
  }

  $("pCol").innerHTML = `<option value="unsorted">Sin ordenar</option>` +
    (cache.collections || []).map((c) => `<option value="${c.id}">${c.title}</option>`).join("");

  const [tab] = await ext.tabs.query({ active: true, currentWindow: true });
  pageMeta = { url: tab?.url || "", title: tab?.title || "", excerpt: "", cover: "", favicon: "" };
  try {
    const m = await ext.tabs.sendMessage(tab.id, { type: "TSUYU_EXTRACT_META" });
    if (m) pageMeta = { ...pageMeta, ...m };
  } catch {}

  capturedThumb = await captureTabThumbnail(tab.windowId);
  if (capturedThumb) {
    $("pThumb").src = capturedThumb;
    $("thumbWrap").style.display = "block";
  } else if (pageMeta.cover) {
    $("pThumb").src = pageMeta.cover;
    $("thumbWrap").style.display = "block";
  }

  $("pUrl").value = pageMeta.url;
  $("pTitle").value = pageMeta.title;

  const norm = normalizeUrl(pageMeta.url);
  const existing = (cache.items || []).find((i) => !i.trashed && normalizeUrl(i.url) === norm);
  if (existing) {
    $("savedBar").style.display = "block";
    $("pTitle").value = existing.title || pageMeta.title;
    $("pCol").value = existing.collectionId || "unsorted";
    $("pTags").value = (existing.tags || []).join(", ");
    $("pFav").checked = Boolean(existing.favorite);
  }

  $("btnApp").onclick = () => ext.tabs.create({ url: srv.serverUrl });

  $("btnAuto").onclick = async () => {
    $("pMsg").textContent = "agente clasificando…";
    try {
      const sugg = await organizeDraft({
        url: $("pUrl").value,
        title: $("pTitle").value,
        excerpt: pageMeta.excerpt || "",
        note: $("pNote").value,
        tags: $("pTags").value.split(",").map((s) => s.trim()).filter(Boolean),
      });
      $("pCol").value = sugg.collectionId;
      $("pTags").value = (sugg.tags || []).join(", ");
      $("pMsg").textContent = `sugerido (${sugg.engine}): ${sugg.collectionId}`;
    } catch (err) {
      $("pMsg").textContent = `error: ${err.message}`;
    }
  };

  $("btnSave").onclick = async () => {
    $("btnSave").disabled = true;
    $("pMsg").textContent = "guardando en servidor…";
    try {
      const res = await saveBookmark({
        ...pageMeta,
        url: $("pUrl").value,
        title: $("pTitle").value.trim(),
        collectionId: $("pCol").value,
        tags: $("pTags").value.split(",").map((s) => s.trim()).filter(Boolean),
        note: $("pNote").value.trim(),
        favorite: $("pFav").checked,
        saveSnapshot: $("pSnap").checked,
        captureThumbnail: $("pCapThumb").checked,
        thumbnailBase64: $("pCapThumb").checked ? capturedThumb : null,
        highlightText: pageMeta.selection || "",
      });
      $("savedBar").style.display = "block";
      $("pMsg").textContent = `ok (${res.commit.commitSha.slice(0, 7)})`;
      ext.action.setBadgeText({ tabId: tab.id, text: "OK" });
      ext.action.setBadgeBackgroundColor({ tabId: tab.id, color: "#2aa36b" });
    } catch (err) {
      $("pMsg").textContent = `error: ${err.message}`;
    } finally {
      $("btnSave").disabled = false;
    }
  };
}

init();
