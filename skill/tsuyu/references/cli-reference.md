# tsuyu CLI & MCP Reference

## Global Flags
`tsuyu <command> [args] [--repo owner/repo] [--token PAT] [--branch main] [--json]`

## Commands
- `serve [--host 0.0.0.0] [--port 8765]` — ASP.NET Core 10 Web UI + DNS REST API
- `mcp` — stdio JSON-RPC 2.0 MCP server
- `pack-extension` — builds `dist/tsuyu-firefox-*.xpi`
- `init [--create-private]` — verifies/creates private repo and initializes `.tsuyu/`
- `status` — repo privacy, head SHA, counts, config summary
- `config get [dotted.key]` / `config set <key> <val>` — reads/writes `.tsuyu/config.json` in GitHub
- `add <url> [--collection] [--tags] [--note] [--favorite] [--snapshot] [--auto-organize]`
- `search [query]` — supports `#tag`, `type:...`, `domain:...`, `collection:...`, `is:favorite`, `is:untagged`, `has:highlights`, `has:note`, `has:snapshot`
- `get <id> [--include-snapshot]` / `update <id>` / `delete <id> [--permanent]` / `highlight <id> "<text>"`
- `collections list|create|delete` / `tags list|rename`
- `import <file.csv|.html>` / `export --format json|html|markdown`
- `agent triage|audit|digest|ask|rules`

## MCP Registration
```json
{
  "mcpServers": {
    "tsuyu": {
      "command": "tsuyu",
      "args": ["mcp"]
    }
  }
}
```
