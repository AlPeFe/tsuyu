<div align="center">

<img src="landing/icons/matrix-3x3.svg" width="56" height="56" alt="tsuyu logo" />

# tsuyu

**Self-hosted personal archive for bookmarks, social videos, image notes, and files.**  
No external database · Local disk or private GitHub repository · Zero-dependency `.NET 10` server + CPU-only Rust/ONNX classifier.

<p>
  <a href="https://tsuyuapp.alpefe.me"><img src="https://img.shields.io/badge/wiki-tsuyuapp.alpefe.me-2b7de9?style=flat-square" alt="Wiki & Documentation" /></a>
  <img src="https://img.shields.io/badge/.NET-10_%C2%B7_0_NuGets-2aa36b?style=flat-square" alt=".NET 10 Zero NuGets" />
  <img src="https://img.shields.io/badge/classifier-Rust_%2B_ONNX_(CPU)-d85c3f?style=flat-square" alt="Rust + ONNX CPU" />
  <img src="https://img.shields.io/badge/docker-compose_ready-1c1e1a?style=flat-square" alt="Docker Compose" />
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-6c7066?style=flat-square" alt="MIT License" /></a>
</p>

<p>
  <a href="#quick-start">Quick Start</a> ·
  <a href="#screenshots">Screenshots</a> ·
  <a href="#storage-modes">Storage</a> ·
  <a href="#cpu-classification">CPU Classifier</a> ·
  <a href="#clients-firefox-android--pwa">Clients</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#api-cli--mcp">API &amp; MCP</a> ·
  <a href="https://tsuyuapp.alpefe.me">Wiki ↗</a>
</p>

</div>

<p align="center">
  <a href="https://tsuyuapp.alpefe.me/#capturas">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="landing/shots/shot-moodboard.png" />
      <source media="(prefers-color-scheme: light)" srcset="landing/shots/shot-cards.png" />
      <img src="landing/shots/shot-cards.png" alt="tsuyu interface" width="100%" />
    </picture>
  </a>
</p>

---

## What It Does

| | |
| :--- | :--- |
| **No external database** | Your entire vault lives as plain JSON, Markdown, thumbnails, and attachments in `/data/vault` on disk or synced with a private GitHub repository. |
| **Instant responses** | Saving, editing, and moving items respond in milliseconds from RAM while metadata fetching, thumbnails, CPU classification, and persistence run in a background FIFO queue with live SSE updates. |
| **Notes with pasted images** | Create standalone Markdown notes from the top bar and paste screenshots (`Ctrl+V`), drag-and-drop files, or attach photos (up to 8 MB). The first image automatically becomes the card cover. |
| **Social capture &amp; mobile sharing** | Extracts title, author, and cover from YouTube, X/Twitter, TikTok, and Instagram. Share directly from Android via the native app (`ACTION_SEND`) or install as a PWA. |
| **CPU classification &amp; semantic search** | Optional `tsuyu-encoder` sidecar (Rust + ONNX Runtime + `tsuyu-e5-small` ES/EN/ZH/JA, **43 MB INT8**) classifies items into your collections in **~19 ms** and powers hybrid semantic search in **~6 ms** on CPU — no GPU, no Ollama, no Python server, and no external LLM APIs. |
| **Web UI, Firefox, Android, CLI &amp; MCP** | Four views (`cards`, `list`, `headlines`, `moodboard`), light/dark theme (`Putty Stone` / `Anodized Charcoal`), Firefox MV3 extension, native Android app, CLI, and stdio MCP server. |

---

## Quick Start

No `.env` file or tokens are required before starting.

```bash
git clone https://github.com/AlPeFe/tsuyu.git
cd tsuyu
docker compose up -d --build
```

Open **[http://localhost:8765](http://localhost:8765)** and pick your storage backend in the first-run wizard:

1. **Local disk**: initializes `/data/vault` inside your Docker volume and opens immediately.
2. **Private GitHub repository**: signs in with GitHub Device Flow (no custom OAuth App needed) or a personal access token, selects or creates a private repo, and syncs automatically.

> **Exposing over LAN / Internet**  
> If you publish port `8765` behind Cloudflare Tunnel, Caddy, or Nginx, set `TSUYU_API_KEY` (via environment or `.env`) to enforce `Authorization: Bearer <key>` on API and attachment requests.

---

## Screenshots

<table>
  <tr>
    <td width="50%">
      <img src="landing/shots/shot-cards.png" alt="Cards view in Putty Stone light theme" />
      <br /><sub><strong>Cards (Putty Stone)</strong> · Collections, type filters, and automatic covers</sub>
    </td>
    <td width="50%">
      <img src="landing/shots/shot-moodboard.png" alt="Moodboard view in Anodized Charcoal dark theme" />
      <br /><sub><strong>Moodboard (Anodized Charcoal)</strong> · High-density visual grid</sub>
    </td>
  </tr>
  <tr>
    <td width="50%">
      <img src="landing/shots/shot-detail.png" alt="Note inspector with pasted image attachment" />
      <br /><sub><strong>Note Inspector</strong> · Markdown notes, pasted images, and live previews</sub>
    </td>
    <td width="50%">
      <img src="landing/shots/shot-wizard.png" alt="First-run storage setup wizard" />
      <br /><sub><strong>First-Run Wizard</strong> · Choose local disk or private GitHub in the browser</sub>
    </td>
  </tr>
</table>

---

## Storage Modes

You can switch storage backends or export your archive (JSON, Netscape HTML, Markdown) at any time — no proprietary format.

| Mode | Location | Best For |
| :--- | :--- | :--- |
| **Local disk** | `./data/vault` (`/data/vault` in Docker) | Maximum speed, 100% offline, easy backups with `rsync`, Borg, or Restic. |
| **Private GitHub** | `owner/repo` via GitHub Contents API | Full Git commit history on every change and automatic off-site backup. |

Vault layout:

```text
vault/
├── config/                         # Collections, smart filters, and vault config
├── attachments/<id>.<ext>          # Images and files pasted or attached to notes
├── bookmarks/
│   ├── index.json                  # Compact index cached in RAM
│   └── items/<id>.json             # Full metadata for each bookmark or note
├── snapshots/<id>.md               # Captured Markdown copy of web pages
└── thumbnails/<id>.jpg             # Cached preview thumbnails
```

> Credentials saved from the web setup wizard are persisted in `/data/server-settings.json` (mode `0600`) and are never committed to the vault repository.

---

## CPU Classification &amp; Semantic Search

Classification and semantic search in Tsuyu run **exclusively on CPU** — zero Ollama, zero external LLM providers, zero Python in production, and zero GPU requirements.

By default, Tsuyu uses fast built-in heuristic rules. To enable multilingual zero-shot collection routing and hybrid semantic search (`ES + EN + ZH + JA`), start the optional `encoder` profile:

```bash
TSUYU_ENCODER_URL=http://tsuyu-encoder:8081 \
docker compose --profile encoder up -d --build
```

- **Native Rust sidecar (`encoder/`)** running ONNX Runtime (`ort` + `tokenizers`) with **`tsuyu-e5-small-es-en-zh-ja-int8`** — a vocabulary-pruned (`250k → 52.6k`), INT8-quantized derivative of `intfloat/multilingual-e5-small` (**43.1 MB**, MIT license), reproducible in ~15 seconds via [`scripts/optimize-e5-small-4lang.py`](scripts/optimize-e5-small-4lang.py).
- **Hybrid semantic search**: embeddings are stored locally in `/data/semantic-index.json` (never bloating `index.json` or Git commits) and fused with literal substring/tag matching in `GET /api/search` (`≈ sem` matches in the search bar).
- **Low-RAM &amp; idle auto-unload**: `TSUYU_ENCODER_LOW_RAM=true` trims temporary load buffers and `TSUYU_ENCODER_IDLE_SECS=300` unloads the model after 5 minutes of inactivity, dropping container RAM to **~15–20 MiB** and reloading on demand in **~105 ms** with zero warm latency overhead.

### Intel N100 (6W CPU) Benchmarks

| Engine / Model | Disk | `/analyze` (warm) | `/embed` | Active RAM (N100) | Idle RAM | 20-Query Semantic Search |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| Previous `GLiNER2` (DeBERTa-v3 FP16) | `615 MB` | `~5,150 ms` | — | `1,460 MiB` | — | — |
| `granite-embedding-107m` 6L INT8 | `32.7 MB` | `~6 ms` | `~3 ms` | `~80 MiB` | `~15 MiB` | `75%` Top-1 · `0.867` MRR |
| **`tsuyu-e5-small` 12L INT8 (`ES/EN/ZH/JA`)** | **`43.1 MB`** | **`19.1 ms`** | **`5–7 ms`** | **`~90–109 MiB`** | **`~15–20 MiB`** | **`85%` Top-1 · `95%` Top-3 · `0.902` MRR** |

---

## Clients: Firefox, Android &amp; PWA

- **Firefox Extension (Manifest V3)** — [`firefox-extension/`](firefox-extension/) · [Download `.xpi`](https://tsuyuapp.alpefe.me/downloads/tsuyu-firefox-1.1.2.xpi)
  - Popup (`Alt+Shift+S`) with two modes (**Current Link** with viewport screenshot capture and **Quick Note** with `Ctrl+V` image pasting), context menus, and synced sidebar (`Alt+Shift+G`).
- **Native Android App (Kotlin)** — [`android/`](android/README.md) · [Download APK](https://tsuyuapp.alpefe.me/downloads/tsuyu-android-1.0.1.apk)
  - Registers directly in Android's native **Share** sheet (`ACTION_SEND` / `ACTION_SEND_MULTIPLE`) for links (TikTok, Instagram, YouTube, X, Reddit, browsers), single or multiple photos (auto-resized under 8 MB), PDFs, and plain text, plus an optional 1-tap instant-share mode and embedded WebView.
- **Mobile PWA** — Installable directly from Chrome/Edge on Android via `manifest.webmanifest` (`share_target`).

---

## Architecture

```text
tsuyu/
├── src/Tsuyu/            # Single .NET 10 binary (0 external NuGet packages): web, REST, SSE, CLI & MCP
├── web/                  # Vanilla HTML/CSS/JS frontend (zero bundlers) + PWA share_target
├── encoder/              # Optional Rust + ONNX Runtime CPU bi-encoder (classification + semantic search)
├── firefox-extension/    # Firefox Manifest V3 extension (popup, quick notes, context menu, sidebar)
├── android/              # Native Kotlin Android app (Share Sheet receiver + WebView client)
├── landing/              # Technical wiki & documentation deployed at https://tsuyuapp.alpefe.me
├── skill/tsuyu/          # Agent skill and CLI/MCP reference
├── core/schema.md        # Vault data schema
├── docs/                 # Operational guides (mobile capture)
└── tests/Tsuyu.Tests/    # Unit & integration test suite
```

---

## API, CLI &amp; MCP

The single `tsuyu` binary exposes all three modes:

```bash
# Web server + REST API + SSE
dotnet run --project src/Tsuyu -- serve --host 127.0.0.1 --port 8765

# Stdio MCP server for AI agents
dotnet run --project src/Tsuyu -- mcp

# Package Firefox extension (.xpi in dist/)
dotnet run --project src/Tsuyu -- pack-extension
```

Core endpoints:

| Method &amp; Path | Purpose |
| :--- | :--- |
| `GET /api/health` | Service status, storage mode, encoder status, and pending background jobs |
| `GET /api/state` | Full RAM-cached vault state (collections, filters, config, index) |
| `POST /api/bookmarks` | Create/update link or note (`async: true` returns immediately) |
| `GET /api/events` | Real-time SSE stream (`queue`, `state_updated`, `error`) |
| `POST /api/attachments` | Upload pasted images or files (up to 8 MB) |
| `GET /api/search` | Hybrid lexical + semantic search (`?q=...&limit=40`) |
| `POST /api/search/reindex` | Rebuild local semantic embeddings for all active bookmarks |
| `POST /api/bookmarks/import` | Auto-detect importer (Netscape HTML, Raindrop CSV, IG/TikTok/X, JSON, Markdown) |
| `POST / DELETE /api/collections` | Create or remove collections |

Full API and environment variable reference at **[tsuyuapp.alpefe.me](https://tsuyuapp.alpefe.me)**.

---

## Local Development &amp; Tests

Requirements: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (plus Rust 1.85+ if editing `encoder/`, and JDK 21 + Android SDK if building `android/`).

```bash
# Build and run all unit/integration tests
dotnet build Tsuyu.sln -c Release
dotnet test Tsuyu.sln

# Install `tsuyu` binary to ~/.local/bin and skill to ~/.agents/skills/tsuyu
bash scripts/install-skill.sh
```

See [`CONTRIBUTING.md`](CONTRIBUTING.md) and [`SECURITY.md`](SECURITY.md) before opening a pull request or reporting a vulnerability.

---

## Documentation &amp; License

- **Full Wiki**: [tsuyuapp.alpefe.me](https://tsuyuapp.alpefe.me)
- **Android App Guide**: [`android/README.md`](android/README.md)
- **Vault Schema**: [`core/schema.md`](core/schema.md)
- **CPU Encoder (Rust + ONNX)**: [`encoder/README.md`](encoder/README.md)
- **Visual System**: `ARC` (`Systems & Archives`) · [`AlPeFe/brand`](https://github.com/AlPeFe/brand)
- **License**: [MIT](LICENSE) © 2026 AlPeFe
