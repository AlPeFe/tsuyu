import {
  captureTabThumbnail,
  findExistingItem,
  formatSaveAck,
  getCachedState,
  getServerConfig,
  organizeDraft,
  saveBookmark,
  syncState,
  uploadAttachment,
} from "../lib/api-client.js";

const ext = typeof browser !== "undefined" ? browser : chrome;
const $ = (id) => document.getElementById(id);

let mode = "link"; // "link" | "note"
let pageMeta = {};
let capturedThumb = null;
let currentTab = null;
let currentExisting = null;
let userEdited = false;

function setMsg(text, kind = "") {
  const el = $("pMsg");
  el.textContent = text;
  el.className = kind ? `msg ${kind}` : "msg";
}

function setMode(nextMode) {
  mode = nextMode;
  $("tabLink").classList.toggle("active", mode === "link");
  $("tabNote").classList.toggle("active", mode === "note");
  $("linkOnly").style.display = mode === "link" ? "block" : "none";
  $("snapWrap").style.display = mode === "link" ? "inline-flex" : "none";
  $("capWrap").style.display = mode === "link" ? "inline-flex" : "none";
  if (mode === "note") {
    $("savedBar").style.display = "none";
    $("pTitle").value = "";
    $("pTitle").placeholder = "Título de la nota (opcional)";
    $("pNote").rows = 5;
    $("pNote").focus();
  } else {
    $("savedBar").style.display = currentExisting ? "block" : "none";
    $("pTitle").value = currentExisting?.title || pageMeta.title || "";
    $("pTitle").placeholder = "Título del enlace";
    $("pNote").rows = 3;
  }
}

function blobToDataUrl(blob) {
  return new Promise((resolve, reject) => {
    const fr = new FileReader();
    fr.onload = () => resolve(fr.result);
    fr.onerror = reject;
    fr.readAsDataURL(blob);
  });
}

async function handleNotePaste(e) {
  const items = Array.from(e.clipboardData?.items || []);
  const imgItem = items.find((i) => i.type && i.type.startsWith("image/"));
  if (!imgItem) return;
  const file = imgItem.getAsFile();
  if (!file) return;
  e.preventDefault();
  setMsg("subiendo imagen…");
  try {
    const dataUrl = await blobToDataUrl(file);
    const res = await uploadAttachment(dataUrl, file.name || "captura.png", file.type || "image/png");
    const ta = $("pNote");
    const md = `![${res.filename || "imagen"}](${res.url})`;
    const start = ta.selectionStart ?? ta.value.length;
    const end = ta.selectionEnd ?? ta.value.length;
    const prefix = ta.value && !ta.value.slice(0, start).endsWith("\n") ? "\n" : "";
    ta.value = ta.value.slice(0, start) + prefix + md + "\n" + ta.value.slice(end);
    setMsg("imagen adjuntada", "ok");
  } catch (err) {
    setMsg(`error al subir imagen: ${err.message}`, "err");
  }
}

async function init() {
  $("btnOpts").onclick = $("btnGoOpts").onclick = () => ext.runtime.openOptionsPage();
  $("btnSide").onclick = () => ext.sidebarAction?.toggle?.();
  $("tabLink").onclick = () => setMode("link");
  $("tabNote").onclick = () => setMode("note");
  $("pNote").addEventListener("paste", handleNotePaste);
  for (const id of ["pTitle", "pCol", "pNote", "pFav"]) {
    $(id).addEventListener("input", () => { userEdited = true; });
    $(id).addEventListener("change", () => { userEdited = true; });
  }

  const srv = await getServerConfig();
  if (!srv.serverUrl) {
    $("setupBox").style.display = "block";
    $("mainForm").style.display = "none";
    $("hostPill").textContent = "OFF";
    return;
  }

  try { $("hostPill").textContent = new URL(srv.serverUrl).host; } catch { $("hostPill").textContent = "OK"; }

  function renderCollectionSelect(cols) {
    const prev = $("pCol").value;
    $("pCol").innerHTML = `<option value="">Automático (IA)</option>` +
      (cols || []).map((c) => `<option value="${c.id}">${c.title}</option>`).join("");
    if (prev && (cols || []).some((c) => c.id === prev)) $("pCol").value = prev;
  }

  function applyExistingState(items, { overwriteFields = false } = {}) {
    if (!pageMeta.url) return;
    currentExisting = findExistingItem(items, pageMeta.url);
    $("savedBar").style.display = mode === "link" && currentExisting ? "block" : "none";
    if (currentTab?.id) {
      ext.action.setBadgeText({ tabId: currentTab.id, text: currentExisting ? "OK" : "" });
      if (currentExisting) ext.action.setBadgeBackgroundColor({ tabId: currentTab.id, color: "#2aa36b" });
    }
    if (overwriteFields && currentExisting && mode === "link") {
      $("pTitle").value = currentExisting.title || pageMeta.title;
      $("pCol").value = currentExisting.collectionId && currentExisting.collectionId !== "unsorted" ? currentExisting.collectionId : "";
      $("pFav").checked = Boolean(currentExisting.favorite);
    }
  }

  let cache = await getCachedState();
  if (!cache.syncedAt) {
    setMsg("sincronizando…");
    try { cache = await syncState(); setMsg(""); }
    catch (err) { setMsg(`error: ${err.message}`, "err"); }
  } else {
    // Silent background refresh so newly created/edited collections & items show up immediately
    syncState().then((fresh) => {
      cache = fresh;
      renderCollectionSelect(fresh.collections);
      applyExistingState(fresh.items, { overwriteFields: !userEdited });
    }).catch(() => {});
  }

  renderCollectionSelect(cache.collections);

  const [tab] = await ext.tabs.query({ active: true, currentWindow: true });
  currentTab = tab || null;
  const isHttp = /^https?:\/\//i.test(tab?.url || "");
  pageMeta = { url: isHttp ? tab.url : "", title: isHttp ? (tab.title || "") : "", excerpt: "", cover: "", favicon: "" };

  if (isHttp && tab?.id) {
    try {
      const m = await ext.tabs.sendMessage(tab.id, { type: "TSUYU_EXTRACT_META" });
      if (m) pageMeta = { ...pageMeta, ...m, url: m.url || pageMeta.url };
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
    if (pageMeta.selection) $("pNote").value = pageMeta.selection;

    applyExistingState(cache.items, { overwriteFields: true });
  } else {
    setMode("note");
  }

  $("btnApp").onclick = () => ext.tabs.create({ url: srv.serverUrl });

  $("btnAuto").onclick = async () => {
    setMsg("clasificando…");
    try {
      const sugg = await organizeDraft({
        url: mode === "link" ? $("pUrl").value : "",
        title: $("pTitle").value,
        excerpt: mode === "link" ? (pageMeta.excerpt || "") : "",
        note: $("pNote").value,
      });
      if (sugg?.collectionId && sugg.collectionId !== "unsorted") {
        $("pCol").value = sugg.collectionId;
      }
      const colName = (cache.collections || []).find((c) => c.id === sugg?.collectionId)?.title || sugg?.collectionId || "auto";
      setMsg(`sugerido: ${colName}`, "ok");
    } catch (err) {
      setMsg(`error: ${err.message}`, "err");
    }
  };

  async function doSave() {
    const selectedCol = $("pCol").value;
    const autoOrganize = !selectedCol;

    if (mode === "note" && !$("pTitle").value.trim() && !$("pNote").value.trim()) {
      setMsg("escribe un título o texto para la nota", "err");
      return;
    }

    $("btnSave").disabled = true;
    setMsg("guardando…");
    try {
      const payload = mode === "note"
        ? {
            type: "note",
            url: "",
            title: $("pTitle").value.trim(),
            note: $("pNote").value.trim(),
            collectionId: selectedCol || undefined,
            autoOrganize,
            favorite: $("pFav").checked,
            async: true,
          }
        : {
            ...pageMeta,
            url: $("pUrl").value,
            title: $("pTitle").value.trim(),
            collectionId: selectedCol || undefined,
            autoOrganize,
            note: $("pNote").value.trim(),
            favorite: $("pFav").checked,
            saveSnapshot: $("pSnap").checked,
            captureThumbnail: $("pCapThumb").checked,
            thumbnailBase64: $("pCapThumb").checked ? capturedThumb : null,
            highlightText: pageMeta.selection || "",
            async: true,
          };

      const res = await saveBookmark(payload);
      if (mode === "link") {
        currentExisting = res?.bookmark || currentExisting;
        $("savedBar").style.display = "block";
        if (currentTab?.id) {
          ext.action.setBadgeText({ tabId: currentTab.id, text: "OK" });
          ext.action.setBadgeBackgroundColor({ tabId: currentTab.id, color: "#2aa36b" });
        }
      } else {
        $("pTitle").value = "";
        $("pNote").value = "";
      }
      setMsg(formatSaveAck(res), "ok");
    } catch (err) {
      setMsg(`error: ${err.message}`, "err");
    } finally {
      $("btnSave").disabled = false;
    }
  }

  $("btnSave").onclick = doSave;
  document.addEventListener("keydown", (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key === "Enter") {
      e.preventDefault();
      doSave();
    }
  });
}

init();
