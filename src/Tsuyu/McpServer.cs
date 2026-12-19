using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tsuyu;

/// <summary>
/// Model Context Protocol (MCP) stdio JSON-RPC 2.0 server exposing tsuyu tools to AI agents.
/// </summary>
public static class McpServer
{
    public static readonly JsonArray ToolsSchema = JsonNode.Parse("""
        [
          {
            "name": "tsuyu_status",
            "description": "Get status, privacy verification, and statistics of the private GitHub bookmark vault.",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "tsuyu_search",
            "description": "Search bookmarks using Raindrop syntax (#tag, type:video, domain:github.com, is:favorite, has:highlights, free text).",
            "inputSchema": {
              "type": "object",
              "properties": {
                "query": { "type": "string" },
                "collection": { "type": "string" },
                "tag": { "type": "string" },
                "limit": { "type": "integer", "default": 25 }
              }
            }
          },
          {
            "name": "tsuyu_add",
            "description": "Save a URL bookmark (web, Instagram, TikTok, X, YouTube) or a pure note (empty url) to the private GitHub repository, with optional metadata fetch, Markdown snapshot, and agentic auto-organization.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "url": { "type": "string" },
                "title": { "type": "string" },
                "excerpt": { "type": "string" },
                "note": { "type": "string" },
                "type": { "type": "string" },
                "collection": { "type": "string" },
                "tags": { "type": "array", "items": { "type": "string" } },
                "favorite": { "type": "boolean", "default": false },
                "snapshot": { "type": "boolean", "default": false },
                "autoOrganize": { "type": "boolean", "default": true }
              }
            }
          },
          {
            "name": "tsuyu_get",
            "description": "Get full bookmark details including note, highlights, and optional Markdown snapshot.",
            "inputSchema": {
              "type": "object",
              "required": ["id"],
              "properties": {
                "id": { "type": "string" },
                "includeSnapshot": { "type": "boolean", "default": false }
              }
            }
          },
          {
            "name": "tsuyu_update",
            "description": "Update an existing bookmark's title, collection, tags, note, or favorite status.",
            "inputSchema": {
              "type": "object",
              "required": ["id"],
              "properties": {
                "id": { "type": "string" },
                "title": { "type": "string" },
                "collection": { "type": "string" },
                "tags": { "type": "array", "items": { "type": "string" } },
                "note": { "type": "string" },
                "favorite": { "type": "boolean" }
              }
            }
          },
          {
            "name": "tsuyu_add_highlight",
            "description": "Attach a text highlight and optional note to a saved bookmark.",
            "inputSchema": {
              "type": "object",
              "required": ["id", "text"],
              "properties": {
                "id": { "type": "string" },
                "text": { "type": "string" },
                "note": { "type": "string" },
                "color": { "type": "string", "default": "#f4d35e" }
              }
            }
          },
          {
            "name": "tsuyu_list_collections",
            "description": "List all collections stored in .tsuyu/collections.json on GitHub.",
            "inputSchema": { "type": "object", "properties": {} }
          },
          {
            "name": "tsuyu_create_collection",
            "description": "Create a new bookmark collection in GitHub.",
            "inputSchema": {
              "type": "object",
              "required": ["title"],
              "properties": {
                "title": { "type": "string" },
                "id": { "type": "string" },
                "parentId": { "type": "string" },
                "icon": { "type": "string", "default": "ARC" },
                "pill": { "type": "string", "default": "teal" },
                "description": { "type": "string" }
              }
            }
          },
          {
            "name": "tsuyu_triage_unsorted",
            "description": "Autonomously classify, tag, and summarize Unsorted bookmarks using rules + heuristics/LLM.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "dryRun": { "type": "boolean", "default": false },
                "limit": { "type": "integer", "default": 50 }
              }
            }
          },
          {
            "name": "tsuyu_audit",
            "description": "Audit the bookmark vault for duplicates, untagged items, and optionally broken links.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "checkLinks": { "type": "boolean", "default": false },
                "dedupe": { "type": "boolean", "default": false }
              }
            }
          },
          {
            "name": "tsuyu_ask",
            "description": "Query saved bookmarks, notes, and highlights to retrieve relevant knowledge.",
            "inputSchema": {
              "type": "object",
              "required": ["question"],
              "properties": {
                "question": { "type": "string" },
                "limit": { "type": "integer", "default": 8 }
              }
            }
          },
          {
            "name": "tsuyu_digest",
            "description": "Generate a Markdown digest of recent bookmarks from the last N days.",
            "inputSchema": {
              "type": "object",
              "properties": { "days": { "type": "integer", "default": 7 } }
            }
          },
          {
            "name": "tsuyu_config",
            "description": "Read or update tsuyu configuration stored in .tsuyu/config.json on GitHub.",
            "inputSchema": {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["get", "set"], "default": "get" },
                "key": { "type": "string" },
                "value": {}
              }
            }
          },
          {
            "name": "tsuyu_classify_files",
            "description": "Classify local files or plan/apply directory organization by file typology using google/magika (with magic-byte fallback). Dry-run by default.",
            "inputSchema": {
              "type": "object",
              "required": ["path"],
              "properties": {
                "path": { "type": "string" },
                "recursive": { "type": "boolean", "default": false },
                "apply": { "type": "boolean", "default": false },
                "overwrite": { "type": "boolean", "default": false }
              }
            }
          },
          {
            "name": "tsuyu_import",
            "description": "Import bookmarks or notes from a file (Netscape HTML, Instagram/TikTok/X/Tsuyu JSON, Markdown, Raindrop CSV) or a local directory.",
            "inputSchema": {
              "type": "object",
              "required": ["path"],
              "properties": {
                "path": { "type": "string" },
                "recursive": { "type": "boolean", "default": true },
                "dryRun": { "type": "boolean", "default": false }
              }
            }
          }
        ]
        """)!.AsArray();

    public static async Task<JsonNode?> DispatchToolAsync(
        string name, JsonObject args, GitHubVaultStore? store = null, CancellationToken ct = default)
    {
        if (name == "tsuyu_classify_files")
        {
            var path = args["path"]?.GetValue<string>() ?? throw new ArgumentException("Missing path");
            if (File.Exists(path))
            {
                var single = await FileClassifier.ClassifyAsync(path, ct);
                return JsonSerializer.SerializeToNode(single, JsonDefaults.Indented);
            }
            if (Directory.Exists(path))
            {
                bool recursive = args["recursive"]?.GetValue<bool>() ?? false;
                var plan = FileClassifier.OrganizeDirectoryPlan(path, recursive);
                if (args["apply"]?.GetValue<bool>() == true)
                {
                    var applied = FileClassifier.ApplyDirectoryOrganization(plan, args["overwrite"]?.GetValue<bool>() ?? false);
                    return JsonSerializer.SerializeToNode(applied, JsonDefaults.Indented);
                }
                return JsonSerializer.SerializeToNode(plan, JsonDefaults.Indented);
            }
            throw new TsuyuException($"Path not found: {path}");
        }

        bool ownsStore = store is null;
        var st = store ?? GitHubVaultStore.FromEnvironment();
        try
        {
            switch (name)
            {
                case "tsuyu_status":
                    return await st.GetStatusAsync(ct);

                case "tsuyu_search":
                {
                    var items = Models.FilterBookmarks(
                        await st.GetIndexAsync(ct),
                        query: args["query"]?.GetValue<string>(),
                        collectionId: args["collection"]?.GetValue<string>(),
                        tag: args["tag"]?.GetValue<string>());
                    return JsonSerializer.SerializeToNode(items.Take(args["limit"]?.GetValue<int>() ?? 25).ToList(), JsonDefaults.Indented);
                }

                case "tsuyu_add":
                {
                    var url = args["url"]?.GetValue<string>()?.Trim() ?? "";
                    var titleArg = args["title"]?.GetValue<string>()?.Trim();
                    var noteArg = args["note"]?.GetValue<string>()?.Trim();
                    if (string.IsNullOrEmpty(url) && string.IsNullOrEmpty(titleArg) && string.IsNullOrEmpty(noteArg))
                        throw new ArgumentException("Missing url (or title/note for a pure note)");

                    bool snap = args["snapshot"]?.GetValue<bool>() ?? false;
                    var meta = string.IsNullOrEmpty(url)
                        ? new PageMetadata { Source = "note" }
                        : await MetadataFetcher.FetchAsync(url, snap, ct);
                    var tags = args["tags"] is JsonArray ta ? ta.Select(x => x?.GetValue<string>() ?? "").ToList() : new List<string>();
                    if (meta.SuggestedTags.Count > 0) tags.AddRange(meta.SuggestedTags);

                    var bm = Models.MakeBookmark(
                        url,
                        title: titleArg ?? meta.Title,
                        excerpt: args["excerpt"]?.GetValue<string>() ?? meta.Excerpt,
                        note: noteArg,
                        collectionId: args["collection"]?.GetValue<string>() ?? "unsorted",
                        tags: tags,
                        type: args["type"]?.GetValue<string>() ?? (string.IsNullOrEmpty(url) ? "note" : meta.Type),
                        cover: meta.Cover,
                        favicon: meta.Favicon,
                        favorite: args["favorite"]?.GetValue<bool>() ?? false);
                    if (!string.IsNullOrWhiteSpace(meta.Source)) bm.Source = meta.Source;

                    if (args["autoOrganize"]?.GetValue<bool>() ?? true)
                    {
                        var cfg = await st.GetConfigAsync(ct);
                        var cols = await st.GetCollectionsAsync(ct);
                        var allTags = (await st.GetIndexAsync(ct)).SelectMany(i => i.Tags).Distinct().ToList();
                        var sugg = await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg, ct);
                        var explicitCol = args["collection"]?.GetValue<string>();
                        var explicitType = args["type"]?.GetValue<string>();
                        AgentEngine.ApplyOrganize(bm, sugg);
                        if (!string.IsNullOrWhiteSpace(explicitCol)) bm.CollectionId = explicitCol;
                        if (!string.IsNullOrWhiteSpace(explicitType)) bm.Type = explicitType;
                    }
                    Dictionary<string, string>? snapshots = null;
                    if (snap && !string.IsNullOrWhiteSpace(meta.SnapshotMarkdown))
                    {
                        bm.SnapshotPath = $"snapshots/{bm.Id}.md";
                        snapshots = new() { [bm.Id] = meta.SnapshotMarkdown! };
                    }
                    var commit = await st.SaveBookmarksAsync([bm], snapshots: snapshots, ct: ct);
                    return new JsonObject
                    {
                        ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                        ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                    };
                }

                case "tsuyu_get":
                {
                    var id = args["id"]?.GetValue<string>() ?? throw new ArgumentException("Missing id");
                    var bm = await st.GetBookmarkAsync(id, ct);
                    if (bm is null) return null;
                    var node = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented)!.AsObject();
                    if ((args["includeSnapshot"]?.GetValue<bool>() ?? false) && !string.IsNullOrWhiteSpace(bm.SnapshotPath))
                        node["snapshotMarkdown"] = await st.GetSnapshotAsync(id, ct);
                    return node;
                }

                case "tsuyu_update":
                {
                    var id = args["id"]?.GetValue<string>() ?? throw new ArgumentException("Missing id");
                    var bm = await st.GetBookmarkAsync(id, ct) ?? throw new TsuyuException($"Bookmark not found: {id}");
                    if (args["title"]?.GetValue<string>() is string t) bm.Title = t;
                    if (args["collection"]?.GetValue<string>() is string c) bm.CollectionId = c;
                    if (args["note"]?.GetValue<string>() is string n) bm.Note = n;
                    if (args["tags"] is JsonArray ta) bm.Tags = Models.NormalizeTags(ta.Select(x => x?.GetValue<string>() ?? ""));
                    if (args["favorite"] is JsonValue fv) bm.Favorite = fv.GetValue<bool>();
                    var commit = await st.SaveBookmarksAsync([bm], message: $"mcp: update bookmark {bm.Id}", ct: ct);
                    return new JsonObject
                    {
                        ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                        ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                    };
                }

                case "tsuyu_add_highlight":
                {
                    var id = args["id"]?.GetValue<string>() ?? throw new ArgumentException("Missing id");
                    var bm = await st.GetBookmarkAsync(id, ct) ?? throw new TsuyuException($"Bookmark not found: {id}");
                    var hl = new BookmarkHighlight
                    {
                        Text = args["text"]?.GetValue<string>() ?? "",
                        Note = args["note"]?.GetValue<string>() ?? "",
                        Color = args["color"]?.GetValue<string>() ?? "#f4d35e",
                    };
                    bm.Highlights.Add(hl);
                    var commit = await st.SaveBookmarksAsync([bm], message: $"mcp: add highlight to {bm.Id}", ct: ct);
                    return new JsonObject
                    {
                        ["highlight"] = JsonSerializer.SerializeToNode(hl, JsonDefaults.Indented),
                        ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                    };
                }

                case "tsuyu_list_collections":
                    return JsonSerializer.SerializeToNode(await st.GetCollectionsAsync(ct), JsonDefaults.Indented);

                case "tsuyu_create_collection":
                {
                    var cols = await st.GetCollectionsAsync(ct);
                    var title = args["title"]?.GetValue<string>() ?? throw new ArgumentException("Missing title");
                    var cid = args["id"]?.GetValue<string>() ?? title.ToLowerInvariant().Replace(' ', '-');
                    var col = new CollectionItem
                    {
                        Id = cid,
                        Title = title,
                        ParentId = args["parentId"]?.GetValue<string>(),
                        Icon = args["icon"]?.GetValue<string>() ?? "ARC",
                        Pill = args["pill"]?.GetValue<string>() ?? "teal",
                        Description = args["description"]?.GetValue<string>() ?? "",
                    };
                    cols.Add(col);
                    var commit = await st.SaveCollectionsAsync(cols, $"mcp: create collection {cid}", ct);
                    return new JsonObject
                    {
                        ["collection"] = JsonSerializer.SerializeToNode(col, JsonDefaults.Indented),
                        ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                    };
                }

                case "tsuyu_triage_unsorted":
                    return await AgentEngine.TriageUnsortedAsync(st, args["dryRun"]?.GetValue<bool>() ?? false, args["limit"]?.GetValue<int>() ?? 50, ct);

                case "tsuyu_audit":
                    return await AgentEngine.AuditVaultAsync(st, args["checkLinks"]?.GetValue<bool>() ?? false, args["dedupe"]?.GetValue<bool>() ?? false, ct);

                case "tsuyu_ask":
                    return await AgentEngine.AskVaultAsync(st, args["question"]?.GetValue<string>() ?? "", args["limit"]?.GetValue<int>() ?? 8, ct);

                case "tsuyu_digest":
                    return await AgentEngine.GenerateDigestAsync(st, args["days"]?.GetValue<int>() ?? 7, ct);

                case "tsuyu_config":
                {
                    var cfg = await st.GetConfigAsync(ct);
                    var action = args["action"]?.GetValue<string>() ?? "get";
                    var key = args["key"]?.GetValue<string>() ?? "";
                    if (action == "set" && !string.IsNullOrEmpty(key))
                    {
                        Models.SetNested(cfg, key, args["value"]?.DeepClone());
                        var commit = await st.SaveConfigAsync(cfg, $"mcp(config): set {key}", ct);
                        return new JsonObject
                        {
                            ["key"] = key,
                            ["value"] = args["value"]?.DeepClone(),
                            ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                        };
                    }
                    return Models.GetNested(cfg, key)?.DeepClone();
                }

                case "tsuyu_import":
                {
                    var path = args["path"]?.GetValue<string>() ?? throw new ArgumentException("Missing path");
                    bool dryRun = args["dryRun"]?.GetValue<bool>() ?? false;
                    var knownCols = (await st.GetCollectionsAsync(ct)).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                    List<Bookmark> bms;
                    string fmtLabel;
                    if (Directory.Exists(path))
                    {
                        fmtLabel = "Directory";
                        var items = await UniversalImporter.ImportFromDirectoryAsync(path, args["recursive"]?.GetValue<bool>() ?? true, ct);
                        bms = items.Select(i => Models.FromImportedItem(i, knownCols)).ToList();
                    }
                    else if (File.Exists(path))
                    {
                        var content = await File.ReadAllTextAsync(path, ct);
                        if (Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                        {
                            fmtLabel = "RaindropCsv";
                            bms = Models.ParseRaindropCsv(content);
                        }
                        else
                        {
                            var fmt = UniversalImporter.DetectFormat(Path.GetFileName(path), content);
                            fmtLabel = fmt.ToString();
                            var items = UniversalImporter.ParseAuto(Path.GetFileName(path), content);
                            bms = items.Select(i => Models.FromImportedItem(i, knownCols)).ToList();
                        }
                    }
                    else
                    {
                        throw new TsuyuException($"Path not found: {path}");
                    }

                    if (dryRun)
                    {
                        return new JsonObject
                        {
                            ["format"] = fmtLabel,
                            ["count"] = bms.Count,
                            ["dryRun"] = true,
                            ["preview"] = JsonSerializer.SerializeToNode(bms.Take(25).ToList(), JsonDefaults.Indented),
                        };
                    }

                    var commit = bms.Count > 0
                        ? await st.SaveBookmarksAsync(bms, message: $"mcp(import:{fmtLabel}): {bms.Count} items", ct: ct)
                        : null;
                    return new JsonObject
                    {
                        ["imported"] = bms.Count,
                        ["format"] = fmtLabel,
                        ["commit"] = commit is null ? null : JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                    };
                }

                default:
                    throw new ArgumentException($"Unknown tool: {name}");
            }
        }
        finally { if (ownsStore) st.Dispose(); }
    }

    public static async Task<JsonObject?> HandleRpcAsync(JsonObject msg, GitHubVaultStore? store = null, CancellationToken ct = default)
    {
        var id = msg["id"]?.DeepClone();
        var method = msg["method"]?.GetValue<string>() ?? "";
        var @params = msg["params"] as JsonObject ?? new JsonObject();

        if (method == "initialize")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = new JsonObject
                {
                    ["protocolVersion"] = "2024-11-05",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "tsuyu-mcp", ["version"] = "1.0.0" },
                },
            };
        }
        if (method == "notifications/initialized") return null;
        if (method == "tools/list")
        {
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = new JsonObject { ["tools"] = ToolsSchema.DeepClone() },
            };
        }
        if (method == "tools/call")
        {
            var toolName = @params["name"]?.GetValue<string>() ?? "";
            var toolArgs = @params["arguments"] as JsonObject ?? new JsonObject();
            try
            {
                var res = await DispatchToolAsync(toolName, toolArgs, store, ct);
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = res?.ToJsonString(JsonDefaults.Indented) ?? "null" } },
                        ["isError"] = false,
                    },
                };
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = $"Error: {ex.Message}" } },
                        ["isError"] = true,
                    },
                };
            }
        }
        if (id is not null)
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not found: {method}" } };
        return null;
    }

    public static async Task<int> RunStdioAsync(CancellationToken ct = default)
    {
        string? line;
        while ((line = await Console.In.ReadLineAsync(ct)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? msg;
            try { msg = JsonNode.Parse(line)?.AsObject(); } catch { continue; }
            if (msg is null) continue;
            var resp = await HandleRpcAsync(msg, ct: ct);
            if (resp is not null)
            {
                await Console.Out.WriteLineAsync(resp.ToJsonString(JsonDefaults.Compact));
                await Console.Out.FlushAsync(ct);
            }
        }
        return 0;
    }
}
