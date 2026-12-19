---
name: tsuyu
description: Manage, capture, organize, audit, and query the user's Raindrop-style bookmark archive (`tsuyu`, .NET 10) backed by a private GitHub repository using the `tsuyu` CLI or MCP server. Activate when the user asks to save a URL/bookmark, search bookmarks or highlights, triage unsorted items, audit duplicates or broken links, generate a reading digest, edit `.tsuyu/config.json` in GitHub, or answer questions from saved bookmarks and snapshots.
---

# tsuyu — Agentic Bookmark & Archive Skill

`tsuyu` (`ARC` line, `.NET 10`) stores 100% of bookmarks, collections, tags, highlights, Markdown snapshots, and configuration (`.tsuyu/config.json`) in a **private GitHub repository**, served over Docker/DNS to the Web UI and Firefox extension.

## Prerequisites & Resolution

1. Invoke `tsuyu --json ...` (installed in `~/.local/bin/tsuyu` or via `dotnet run --project <root>/src/Tsuyu --`).
2. Auth resolves in order: `--token` / `TSUYU_GITHUB_TOKEN` / `GITHUB_TOKEN` / `GH_TOKEN` → `~/.config/tsuyu/credentials.json` → `gh auth token`.
3. Privacy is mandatory: never disable `private: true` enforcement.
4. If the `tsuyu` MCP server (`tsuyu mcp`) is connected, call `tsuyu_*` tools directly (`tsuyu_status`, `tsuyu_search`, `tsuyu_add`, `tsuyu_get`, `tsuyu_update`, `tsuyu_add_highlight`, `tsuyu_triage_unsorted`, `tsuyu_audit`, `tsuyu_ask`, `tsuyu_digest`, `tsuyu_config`).

## Core Workflows

### 1. Check Status / Initialize Private Repo
```bash
tsuyu status --json
tsuyu init --repo AlPeFe/tsuyu-vault --create-private --json
```

### 2. Capture URL with Auto-Organization & Markdown Snapshot
```bash
tsuyu add "<url>" --auto-organize --snapshot --note "<context>" --json
```

### 3. Autonomous Inbox Triage
```bash
tsuyu agent triage --dry-run --json
tsuyu agent triage --json
```
Review any item remaining in `unsorted` and classify it with `tsuyu update <id> --collection <col> --add-tags <tags> --json`.

### 4. Audit & Deduplicate
```bash
tsuyu agent audit --check-links --json
tsuyu agent audit --dedupe --json
```

### 5. Query the Archive
```bash
tsuyu search "#mcp domain:github.com" --json
tsuyu agent ask "<question>" --json
tsuyu get <id> --include-snapshot --json
```

### 6. Update GitHub-Backed Configuration & Rules
```bash
tsuyu config get --json
tsuyu config set ui.theme dark --json
tsuyu agent rules add "MDN Docs" --domain developer.mozilla.org --collection dev --tags mdn,docs --json
```

See `references/cli-reference.md` for full command & MCP schemas.
