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

  function extractPageMeta() {
    const title = getMeta(['meta[property="og:title"]', 'meta[name="twitter:title"]']) || document.title || location.href;
    const excerpt = getMeta(['meta[property="og:description"]', 'meta[name="twitter:description"]', 'meta[name="description"]']).slice(0, 400);
    let cover = getMeta(['meta[property="og:image"]', 'meta[name="twitter:image"]']);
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
