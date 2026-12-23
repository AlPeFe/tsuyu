/**
 * tsuyu Background Script (Firefox MV3) — context menus, toolbar badge, and quick save.
 */

import { captureTabThumbnail, findExistingItem, getCachedState, saveBookmark, syncState } from "../lib/api-client.js";

const ext = typeof browser !== "undefined" ? browser : chrome;

function notify(title, message) {
  try {
    ext.notifications.create({
      type: "basic",
      iconUrl: ext.runtime.getURL("icons/matrix-3x3.svg"),
      title,
      message,
    });
  } catch {}
}

function registerMenus() {
  ext.contextMenus.removeAll().then(() => {
    ext.contextMenus.create({ id: "ts-save-page", title: "Guardar página en tsuyu", contexts: ["page"] });
    ext.contextMenus.create({ id: "ts-save-link", title: "Guardar enlace en tsuyu", contexts: ["link"] });
    ext.contextMenus.create({ id: "ts-save-image", title: "Guardar imagen en tsuyu", contexts: ["image"] });
    ext.contextMenus.create({ id: "ts-save-selection", title: "Guardar selección en tsuyu", contexts: ["selection"] });
    ext.contextMenus.create({ id: "ts-save-tabs", title: "Guardar todas las pestañas abiertas en tsuyu", contexts: ["page"] });
  });
}

ext.runtime.onInstalled.addListener(() => registerMenus());
ext.runtime.onStartup?.addListener(() => {
  registerMenus();
  syncState().catch(() => {});
});

async function updateBadge(tabId, url) {
  if (!url || !/^https?:\/\//i.test(url)) {
    ext.action.setBadgeText({ tabId, text: "" });
    return;
  }
  const cache = await getCachedState();
  let liveUrl = url;
  try {
    const liveTab = await ext.tabs.get(tabId);
    if (liveTab?.url) liveUrl = liveTab.url;
  } catch {
    return;
  }
  if (!liveUrl || !/^https?:\/\//i.test(liveUrl)) {
    ext.action.setBadgeText({ tabId, text: "" });
    return;
  }
  const exists = Boolean(findExistingItem(cache.items, liveUrl));
  ext.action.setBadgeText({ tabId, text: exists ? "OK" : "" });
  if (exists) ext.action.setBadgeBackgroundColor({ tabId, color: "#2aa36b" });
}

ext.tabs.onActivated.addListener(async ({ tabId }) => {
  try {
    const tab = await ext.tabs.get(tabId);
    await updateBadge(tabId, tab.url);
  } catch {}
});

ext.tabs.onUpdated.addListener((tabId, info, tab) => {
  if (info.url || info.status === "complete") {
    const targetUrl = info.url || tab?.url || "";
    updateBadge(tabId, targetUrl).catch(() => {});
  }
});

ext.storage.onChanged.addListener((changes, area) => {
  if (area !== "local" || !changes.tsuyu_cache) return;
  ext.tabs.query({ active: true }).then((tabs) => {
    for (const t of tabs || []) {
      if (t?.id) updateBadge(t.id, t.url).catch(() => {});
    }
  }).catch(() => {});
});

ext.contextMenus.onClicked.addListener(async (info, tab) => {
  try {
    const cache = await getCachedState();
    const autoOrganize = cache.config?.extension?.autoOrganizeOnCapture ?? true;

    if (info.menuItemId === "ts-save-page" && tab?.url) {
      let meta = { url: tab.url, title: tab.title || tab.url };
      try { meta = await ext.tabs.sendMessage(tab.id, { type: "TSUYU_EXTRACT_META" }); } catch {}
      const thumbnailBase64 = await captureTabThumbnail(tab.windowId);
      const res = await saveBookmark({ ...meta, thumbnailBase64, autoOrganize, saveSnapshot: true, async: true });
      await updateBadge(tab.id, tab.url);
      const bmTitle = res?.bookmark?.title || meta.title || tab.url;
      notify("tsuyu — guardado", bmTitle);
    } else if (info.menuItemId === "ts-save-link" && info.linkUrl) {
      const res = await saveBookmark({
        url: info.linkUrl,
        title: info.linkText || "",
        autoOrganize,
        fetchMetadata: true,
        async: true,
      });
      notify("tsuyu — enlace guardado", res?.bookmark?.title || info.linkUrl);
    } else if (info.menuItemId === "ts-save-image" && info.srcUrl) {
      await saveBookmark({
        url: info.srcUrl,
        title: tab?.title || "imagen",
        cover: info.srcUrl,
        type: "image",
        autoOrganize,
        async: true,
      });
      notify("tsuyu — imagen guardada", tab?.title || info.srcUrl);
    } else if (info.menuItemId === "ts-save-selection" && tab?.id) {
      const text = (info.selectionText || "").trim();
      let payload = { url: tab.url, title: tab.title, note: text, highlightText: text };
      try {
        const msg = await ext.tabs.sendMessage(tab.id, { type: "TSUYU_HIGHLIGHT_SELECTION", color: "#f4d35e" });
        if (msg?.meta) payload = { ...msg.meta, note: msg.text || text, highlightText: msg.text || text };
      } catch {}
      await saveBookmark({ ...payload, autoOrganize, async: true });
      await updateBadge(tab.id, tab.url);
      notify("tsuyu — selección guardada", text.slice(0, 90));
    } else if (info.menuItemId === "ts-save-tabs") {
      const tabs = (await ext.tabs.query({ currentWindow: true })).filter((t) => /^https?:\/\//i.test(t.url || ""));
      for (const t of tabs) {
        await saveBookmark({ url: t.url, title: t.title || t.url, autoOrganize, async: true });
      }
      notify("tsuyu — pestañas guardadas", `${tabs.length} pestañas enviadas a tsuyu.`);
    }
  } catch (err) {
    notify("tsuyu — error", err.message || String(err));
  }
});

ext.commands?.onCommand.addListener((cmd) => {
  if (cmd === "toggle-sidebar") ext.sidebarAction?.toggle?.();
});
