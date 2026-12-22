/**
 * tsuyu Content Script — extracts page metadata, readable Markdown snapshot, and highlights text on page.
 */
(() => {
  const ext = typeof browser !== "undefined" ? browser : chrome;

  function getMeta(selectors) {
    for (const sel of selectors) {
      const el = document.querySelector(sel);
      const val = el?.getAttribute("content") || el?.getAttribute("href") || "";
      if (val.trim()) return val.trim();
    }
    return "";
  }

  function extractMarkdown() {
    const root = document.querySelector("article, main, [role='main']") || document.body;
    if (!root) return "";
    const blocks = [];
    for (const node of root.querySelectorAll("h1, h2, h3, p, blockquote, li")) {
      if (node.closest("nav, footer, aside, script, style")) continue;
      const text = (node.innerText || "").replace(/\s+/g, " ").trim();
      if (text.length < 12 && !/^H[1-3]$/.test(node.tagName)) continue;
      if (node.tagName === "H1") blocks.push(`# ${text}`);
      else if (node.tagName === "H2") blocks.push(`## ${text}`);
      else if (node.tagName === "H3") blocks.push(`### ${text}`);
      else if (node.tagName === "BLOCKQUOTE") blocks.push(`> ${text}`);
      else if (node.tagName === "LI") blocks.push(`- ${text}`);
      else blocks.push(text);
      if (blocks.length >= 120) break;
    }
    return `# ${document.title}\n\n- **URL**: ${location.href}\n\n---\n\n${blocks.join("\n\n")}\n`;
  }

  function extractYouTubeVideoId(rawUrl) {
    if (!rawUrl) return null;
    try {
      const u = new URL(rawUrl, location.href);
      const host = u.hostname.toLowerCase();
      if (host === "youtu.be") {
        const id = u.pathname.replace(/^\/+/, "").split("/")[0];
        return /^[a-zA-Z0-9_-]{11}$/.test(id) ? id : null;
      }
      if (host === "youtube.com" || host.endsWith(".youtube.com")) {
        const v = u.searchParams.get("v");
        if (v && /^[a-zA-Z0-9_-]{11}$/.test(v)) return v;
        const m = u.pathname.match(/^\/(?:shorts|live|embed)\/([a-zA-Z0-9_-]{11})(?:\/|$)/i);
        if (m) return m[1];
      }
    } catch {}
    return null;
  }

  function isYouTubeHost(hostname) {
    const h = (hostname || "").toLowerCase();
    return h === "youtube.com" || h.endsWith(".youtube.com") || h === "youtu.be";
  }

  function cleanYouTubeDocTitle(rawTitle) {
    return (rawTitle || "")
      .replace(/^\(\d+\)\s*/, "")
      .replace(/\s*-\s*YouTube$/i, "")
      .trim();
  }

  function isOgMetaStale() {
    const ogUrl = getMeta(['meta[property="og:url"]']);
    const isYt = isYouTubeHost(location.hostname);
    if (isYt) {
      const currentVid = extractYouTubeVideoId(location.href);
      if (!ogUrl) return Boolean(currentVid);
      const ogVid = extractYouTubeVideoId(ogUrl);
      if (currentVid || ogVid) return currentVid !== ogVid;
      try {
        const a = new URL(ogUrl, location.href);
        return a.pathname.replace(/\/+$/, "") !== location.pathname.replace(/\/+$/, "");
      } catch {
        return true;
      }
    }
    if (!ogUrl) return false;
    try {
      const a = new URL(ogUrl, location.href);
      if (a.origin !== location.origin) return false;
      return a.pathname.replace(/\/+$/, "") !== location.pathname.replace(/\/+$/, "");
    } catch {
      return false;
    }
  }

  function extractPageMeta() {
    const isYt = isYouTubeHost(location.hostname);
    const ytVid = isYt ? extractYouTubeVideoId(location.href) : null;
    const staleOg = isOgMetaStale();

    let title = "";
    if (isYt && ytVid) {
      const domTitle = document.querySelector(
        "ytd-watch-metadata h1 yt-formatted-string, h1.ytd-watch-metadata, ytd-reel-video-renderer[is-active] h2"
      )?.textContent?.trim();
      title = domTitle || cleanYouTubeDocTitle(document.title) || (!staleOg ? getMeta(['meta[property="og:title"]', 'meta[name="twitter:title"]']) : "") || location.href;
    } else if (staleOg) {
      title = (isYt ? cleanYouTubeDocTitle(document.title) : document.title) || location.href;
    } else {
      title = getMeta(['meta[property="og:title"]', 'meta[name="twitter:title"]']) || document.title || location.href;
    }

    const excerpt = staleOg
      ? ""
      : getMeta(['meta[property="og:description"]', 'meta[name="twitter:description"]', 'meta[name="description"]']).slice(0, 400);

    let cover = "";
    if (isYt && ytVid) {
      cover = staleOg
        ? `https://i.ytimg.com/vi/${ytVid}/hqdefault.jpg`
        : (getMeta(['meta[property="og:image"]', 'meta[name="twitter:image"]']) || `https://i.ytimg.com/vi/${ytVid}/hqdefault.jpg`);
    } else if (!staleOg) {
      cover = getMeta(['meta[property="og:image"]', 'meta[name="twitter:image"]']);
    }
    if (cover) { try { cover = new URL(cover, location.href).toString(); } catch {} }

    let favicon = getMeta(['link[rel="icon"]', 'link[rel="shortcut icon"]', 'link[rel="apple-touch-icon"]']);
    if (favicon) { try { favicon = new URL(favicon, location.href).toString(); } catch {} }
    return {
      url: location.href,
      title,
      excerpt,
      cover,
      favicon,
      selection: (window.getSelection()?.toString() || "").trim(),
      snapshotMarkdown: extractMarkdown(),
    };
  }

  function highlightSelection(color = "#f4d35e") {
    const sel = window.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed) return "";
    const text = sel.toString().trim();
    if (!text) return "";
    try {
      const range = sel.getRangeAt(0);
      const mark = document.createElement("mark");
      mark.style.backgroundColor = color;
      mark.style.color = "#1c190c";
      mark.style.padding = "1px 2px";
      mark.style.borderRadius = "3px";
      mark.title = "tsuyu highlight";
      range.surroundContents(mark);
      sel.removeAllRanges();
    } catch {}
    return text;
  }

  ext.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
    if (msg?.type === "TSUYU_EXTRACT_META") { sendResponse(extractPageMeta()); return true; }
    if (msg?.type === "TSUYU_HIGHLIGHT_SELECTION") {
      sendResponse({ text: highlightSelection(msg.color || "#f4d35e"), meta: extractPageMeta() });
      return true;
    }
    return false;
  });
})();
