using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.FileProviders;

namespace Tsuyu;

/// <summary>
/// Minimal ASP.NET Core 10 server for Docker/DNS deployment.
/// Serves `web/` and exposes the complete REST API used by both the Web UI and the Firefox Extension over DNS.
/// </summary>
public static class WebServer
{
    public static string LocateProjectRoot()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "web")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        return Directory.GetCurrentDirectory();
    }

    public static WebApplication BuildApp(
        string? webRoot = null,
        string? host = null,
        int? port = null,
        Func<GitHubVaultStore>? storeFactory = null,
        string? apiKeyOverride = null)
    {
        var root = webRoot ?? Path.Combine(LocateProjectRoot(), "web");
        var apiKey = apiKeyOverride ?? Environment.GetEnvironmentVariable("TSUYU_API_KEY") ?? "";
        var corsOrigin = Environment.GetEnvironmentVariable("TSUYU_CORS_ORIGINS") ?? "*";

        var builder = WebApplication.CreateSlimBuilder();
        if (!string.IsNullOrWhiteSpace(host) && port.HasValue)
            builder.WebHost.UseUrls($"http://{host}:{port.Value}");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var app = builder.Build();

        GitHubVaultStore OpenStore() => storeFactory is not null ? storeFactory() : GitHubVaultStore.FromEnvironment();

        bool TryGetConfiguredRepo(out string repoName)
        {
            try
            {
                using var s = OpenStore();
                repoName = s.FullName;
                return true;
            }
            catch
            {
                repoName = "";
                return false;
            }
        }

        // CORS + Optional Bearer/API-Key auth for DNS deployment
        app.Use(async (ctx, next) =>
        {
            var reqOrigin = ctx.Request.Headers.Origin.ToString();
            var allowOrigin = corsOrigin == "*" ? (string.IsNullOrEmpty(reqOrigin) ? "*" : reqOrigin) : corsOrigin;
            ctx.Response.Headers["Access-Control-Allow-Origin"] = allowOrigin;
            ctx.Response.Headers["Access-Control-Allow-Headers"] = "Authorization, Content-Type, X-Tsuyu-Key";
            ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
            ctx.Response.Headers["Vary"] = "Origin";

            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 204;
                return;
            }

            if (ctx.Request.Path.StartsWithSegments("/api") &&
                !ctx.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(apiKey))
            {
                var auth = ctx.Request.Headers.Authorization.ToString();
                var provided = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? auth[7..].Trim()
                    : ctx.Request.Headers["X-Tsuyu-Key"].ToString().Trim();
                if (string.IsNullOrEmpty(provided) && ctx.Request.Path.StartsWithSegments("/api/thumbnails"))
                    provided = ctx.Request.Query["key"].ToString().Trim();

                var a = Encoding.UTF8.GetBytes(provided);
                var b = Encoding.UTF8.GetBytes(apiKey);
                if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
                {
                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Unauthorized: se requiere TSUYU_API_KEY válida." });
                    return;
                }
            }

            await next();
        });

        async Task<IResult> HandleApiAsync(Func<Task<IResult>> action)
        {
            try { return await action(); }
            catch (PrivacyException ex) { return Results.Json(new { error = ex.Message }, statusCode: 403); }
            catch (GitHubApiException ex) { return Results.Json(new { error = ex.Message }, statusCode: (int)ex.Status); }
            catch (TsuyuException ex) { return Results.Json(new { error = ex.Message }, statusCode: 400); }
            catch (Exception ex) { return Results.Json(new { error = ex.Message }, statusCode: 500); }
        }

        // ---- Public Health ----
        app.MapGet("/api/health", () =>
        {
            var configured = TryGetConfiguredRepo(out var repoName);
            return Results.Ok(new
            {
                ok = true,
                service = "tsuyu",
                version = "1.0.0",
                configured,
                repo = repoName,
                authRequired = !string.IsNullOrWhiteSpace(apiKey),
                encoderConfigured = !string.IsNullOrEmpty(AgentEngine.ResolveEncoderUrl(null)),
            });
        });

        // ---- In-memory vault cache + serialized write lock (instant reloads, zero race-condition dupes) ----
        var vaultLock = new SemaphoreSlim(1, 1);
        JsonObject? cachedState = null;
        DateTimeOffset cachedStateAt = DateTimeOffset.MinValue;
        var bookmarkCache = new System.Collections.Concurrent.ConcurrentDictionary<string, Bookmark>(StringComparer.Ordinal);
        var snapshotCache = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var cacheTtl = TimeSpan.FromMinutes(5);

        async Task<JsonObject> GetOrLoadStateAsync(bool forceRefresh, CancellationToken ct)
        {
            if (!forceRefresh && cachedState is not null && (DateTimeOffset.UtcNow - cachedStateAt) < cacheTtl)
                return cachedState;

            await vaultLock.WaitAsync(ct);
            try
            {
                if (!forceRefresh && cachedState is not null && (DateTimeOffset.UtcNow - cachedStateAt) < cacheTtl)
                    return cachedState;
                using var store = OpenStore();
                cachedState = await store.PullStateAsync(ct);
                cachedStateAt = DateTimeOffset.UtcNow;
                if (forceRefresh) { bookmarkCache.Clear(); snapshotCache.Clear(); }
                return cachedState;
            }
            finally { vaultLock.Release(); }
        }

        void UpdateCachedItems(IEnumerable<Bookmark> saved, string? newHeadSha, string? removePermanentId = null)
        {
            if (!string.IsNullOrEmpty(removePermanentId))
            {
                bookmarkCache.TryRemove(removePermanentId, out _);
                snapshotCache.TryRemove(removePermanentId, out _);
            }
            var savedList = saved.ToList();
            foreach (var bm in savedList) bookmarkCache[bm.Id] = bm;

            if (cachedState is null) return;
            if (!string.IsNullOrEmpty(newHeadSha)) cachedState["headSha"] = newHeadSha;
            var current = cachedState["items"] is JsonArray arr
                ? JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(arr.ToJsonString(), JsonDefaults.Indented) ?? []
                : new List<BookmarkIndexEntry>();
            var byId = current.ToDictionary(i => i.Id, i => i);
            if (!string.IsNullOrEmpty(removePermanentId)) byId.Remove(removePermanentId);
            foreach (var bm in savedList) byId[bm.Id] = Models.ToIndexEntry(bm);
            var sorted = byId.Values.OrderByDescending(x => x.Created, StringComparer.Ordinal).ToList();
            cachedState["items"] = JsonSerializer.SerializeToNode(sorted, JsonDefaults.Indented);
            cachedStateAt = DateTimeOffset.UtcNow;
        }

        void InvalidateCache() { cachedState = null; cachedStateAt = DateTimeOffset.MinValue; bookmarkCache.Clear(); snapshotCache.Clear(); }

        // ---- Full Vault State ----
        app.MapGet("/api/state", (CancellationToken ct) => HandleApiAsync(async () =>
        {
            var state = await GetOrLoadStateAsync(forceRefresh: false, ct);
            return Results.Content(state.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapPost("/api/sync", (CancellationToken ct) => HandleApiAsync(async () =>
        {
            var state = await GetOrLoadStateAsync(forceRefresh: true, ct);
            return Results.Content(state.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        // ---- Bookmark CRUD ----
        app.MapGet("/api/bookmarks/{id}", (string id, bool? includeSnapshot, CancellationToken ct) => HandleApiAsync(async () =>
        {
            using var store = OpenStore();
            if (!bookmarkCache.TryGetValue(id, out var bm))
            {
                bm = await store.GetBookmarkAsync(id, ct);
                if (bm is null) return Results.NotFound(new { error = $"Bookmark no encontrado: {id}" });
                bookmarkCache[id] = bm;
            }
            var node = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented)!.AsObject();
            if (includeSnapshot == true && !string.IsNullOrWhiteSpace(bm.SnapshotPath))
            {
                if (!snapshotCache.TryGetValue(id, out var snap))
                {
                    snap = await store.GetSnapshotAsync(id, ct);
                    if (snap is not null) snapshotCache[id] = snap;
                }
                node["snapshotMarkdown"] = snap;
            }
            return Results.Content(node.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapPost("/api/bookmarks", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            var rawUrl = body["url"]?.GetValue<string>()?.Trim() ?? "";
            var rawTitle = body["title"]?.GetValue<string>()?.Trim() ?? "";
            var rawNote = body["note"]?.GetValue<string>()?.Trim() ?? "";
            var rawType = body["type"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrEmpty(rawUrl) && string.IsNullOrEmpty(rawTitle) && string.IsNullOrEmpty(rawNote))
                throw new TsuyuException("Falta el campo url (o title/note para guardar una nota)");

            bool autoOrganize = body["autoOrganize"]?.GetValue<bool>() ?? false;
            bool saveSnapshot = body["saveSnapshot"]?.GetValue<bool>() ?? false;
            bool fetchMeta = body["fetchMetadata"]?.GetValue<bool>() ?? false;

            var normUrl = Models.NormalizeUrl(rawUrl);

            // Fetch metadata & thumbnails BEFORE acquiring the vault write lock
            PageMetadata? meta = null;
            if (!string.IsNullOrEmpty(normUrl) && (fetchMeta || (saveSnapshot && string.IsNullOrWhiteSpace(body["snapshotMarkdown"]?.GetValue<string>()))))
                meta = await MetadataFetcher.FetchAsync(normUrl, saveSnapshot, ct);

            await vaultLock.WaitAsync(ct);
            try
            {
            using var store = OpenStore();
            var currentState = cachedState ?? await store.PullStateAsync(ct);
            cachedState = currentState;
            cachedStateAt = DateTimeOffset.UtcNow;
            var index = currentState["items"] is JsonArray idxArr
                ? JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(idxArr.ToJsonString(), JsonDefaults.Indented) ?? []
                : await store.GetIndexAsync(ct);
            var existingEntry = !string.IsNullOrEmpty(normUrl)
                ? index.FirstOrDefault(i => !i.Trashed && !string.IsNullOrEmpty(i.Url) && Models.NormalizeUrl(i.Url).Equals(normUrl, StringComparison.OrdinalIgnoreCase))
                : null;

            Bookmark bm;
            bool updatedExisting = false;
            if (existingEntry is not null && body["allowDuplicate"]?.GetValue<bool>() != true)
            {
                updatedExisting = true;
                bm = await store.GetBookmarkAsync(existingEntry.Id, ct) ?? Models.MakeBookmark(normUrl);
                if (!string.IsNullOrWhiteSpace(rawTitle)) bm.Title = rawTitle;
                if (body["excerpt"]?.GetValue<string>() is string ex) bm.Excerpt = ex.Trim();
                if (body["note"]?.GetValue<string>() is string n) bm.Note = n.Trim();
                if (body["collectionId"]?.GetValue<string>() is string col && !string.IsNullOrWhiteSpace(col)) bm.CollectionId = col.Trim();
                if (body["tags"] is JsonArray ta) bm.Tags = Models.NormalizeTags(ta.Select(x => x?.GetValue<string>() ?? ""));
                if (body["cover"]?.GetValue<string>() is string cov && !string.IsNullOrWhiteSpace(cov)) bm.Cover = cov.Trim();
                if (body["favorite"] is JsonValue fv) bm.Favorite = fv.GetValue<bool>();
                if (body["fileKind"]?.GetValue<string>() is string fk && !string.IsNullOrWhiteSpace(fk)) bm.FileKind = fk.Trim().ToLowerInvariant();
            }
            else
            {
                var tags = body["tags"] is JsonArray ta
                    ? ta.Select(x => x?.GetValue<string>() ?? "").ToList()
                    : Models.ParseTagsCsv(body["tags"]?.GetValue<string>());
                if (meta?.SuggestedTags is { Count: > 0 })
                    tags.AddRange(meta.SuggestedTags);

                var resolvedType = !string.IsNullOrWhiteSpace(rawType)
                    ? rawType
                    : (!string.IsNullOrEmpty(normUrl) ? meta?.Type : "note");
                var fallbackTitle = !string.IsNullOrWhiteSpace(rawTitle)
                    ? rawTitle
                    : (!string.IsNullOrWhiteSpace(meta?.Title)
                        ? meta.Title
                        : (!string.IsNullOrWhiteSpace(rawNote)
                            ? (rawNote.Length > 72 ? rawNote[..72] + "…" : rawNote)
                            : normUrl));

                bm = Models.MakeBookmark(
                    normUrl,
                    title: fallbackTitle,
                    excerpt: body["excerpt"]?.GetValue<string>() ?? meta?.Excerpt,
                    note: body["note"]?.GetValue<string>(),
                    collectionId: body["collectionId"]?.GetValue<string>() ?? "unsorted",
                    tags: tags,
                    type: resolvedType,
                    cover: body["cover"]?.GetValue<string>() ?? meta?.Cover,
                    favicon: body["favicon"]?.GetValue<string>() ?? meta?.Favicon,
                    favorite: body["favorite"]?.GetValue<bool>() ?? false);

                if (body["itemSource"]?.GetValue<string>() is string itemSrc && !string.IsNullOrWhiteSpace(itemSrc))
                    bm.Source = itemSrc.Trim().ToLowerInvariant();
                else if (meta is not null && !string.IsNullOrWhiteSpace(meta.Source))
                    bm.Source = meta.Source;

                if (body["fileKind"]?.GetValue<string>() is string fk && !string.IsNullOrWhiteSpace(fk))
                    bm.FileKind = fk.Trim().ToLowerInvariant();
            }

            if (body["highlightText"]?.GetValue<string>() is string hlText && !string.IsNullOrWhiteSpace(hlText))
            {
                var cfg = await store.GetConfigAsync(ct);
                bm.Highlights.Add(new BookmarkHighlight
                {
                    Text = hlText.Trim(),
                    Note = body["highlightNote"]?.GetValue<string>()?.Trim() ?? "",
                    Color = body["highlightColor"]?.GetValue<string>() ?? cfg["extension"]?["highlightColor"]?.GetValue<string>() ?? "#f4d35e",
                });
            }

            // Run ONNX/LLM classification and thumbnail capture in parallel to cut latency in half
            Task<OrganizeSuggestion?> orgTask = Task.FromResult<OrganizeSuggestion?>(null);
            if (autoOrganize)
            {
                var cfg = currentState["config"] as JsonObject ?? await store.GetConfigAsync(ct);
                var cols = currentState["collections"] is JsonArray colArr
                    ? JsonSerializer.Deserialize<List<CollectionItem>>(colArr.ToJsonString(), JsonDefaults.Indented) ?? []
                    : await store.GetCollectionsAsync(ct);
                var allTags = index.SelectMany(i => i.Tags).Distinct().ToList();
                orgTask = Task.Run<OrganizeSuggestion?>(async () => await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg, ct), ct);
            }

            Dictionary<string, byte[]>? thumbnails = null;
            var thumbBytes = MetadataFetcher.DecodeDataUrlOrBase64(body["thumbnailBase64"]?.GetValue<string>(), out var thumbExt);
            Task<(byte[] Bytes, string Ext)?> thumbTask = (thumbBytes is null && !string.IsNullOrEmpty(bm.Url) && (body["captureThumbnail"]?.GetValue<bool>() ?? true))
                ? MetadataFetcher.CaptureThumbnailAsync(bm.Url, bm.Cover, ct)
                : Task.FromResult<(byte[] Bytes, string Ext)?>(null);

            await Task.WhenAll(orgTask, thumbTask);

            if (orgTask.Result is { } sugg)
                AgentEngine.ApplyOrganize(bm, sugg);

            Dictionary<string, string>? snapshots = null;
            var snapMd = body["snapshotMarkdown"]?.GetValue<string>() ?? meta?.SnapshotMarkdown;
            if (saveSnapshot && !string.IsNullOrWhiteSpace(snapMd))
            {
                bm.SnapshotPath = $"snapshots/{bm.Id}.md";
                snapshots = new() { [bm.Id] = snapMd! };
                snapshotCache[bm.Id] = snapMd!;
            }

            if (thumbBytes is null && thumbTask.Result is { } captured)
            {
                thumbBytes = captured.Bytes;
                thumbExt = captured.Ext;
            }
            if (thumbBytes is not null)
            {
                bm.ThumbnailPath = $"thumbnails/{bm.Id}.{thumbExt}";
                thumbnails = new() { [bm.ThumbnailPath] = thumbBytes };
            }

            var actor = body["source"]?.GetValue<string>() ?? "api";
            var commit = await store.SaveBookmarksAsync([bm], snapshots: snapshots, thumbnails: thumbnails,
                message: $"{actor}: save {(bm.Title.Length > 55 ? bm.Title[..55] : bm.Title)}", ct: ct);
            UpdateCachedItems([bm], commit.CommitSha);

            var respNode = new JsonObject
            {
                ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                ["updated"] = updatedExisting,
            };
            return Results.Content(respNode.ToJsonString(JsonDefaults.Compact), "application/json");
            }
            finally { vaultLock.Release(); }
        }));

        app.MapPut("/api/bookmarks/{id}", async (string id, HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            using var store = OpenStore();
            var bm = await store.GetBookmarkAsync(id, ct) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");

            if (body["title"]?.GetValue<string>() is string t) bm.Title = t.Trim();
            if (body["url"]?.GetValue<string>() is string u)
            {
                bm.Url = Models.NormalizeUrl(u);
                bm.UrlHash = Models.HashUrl(bm.Url);
                bm.Domain = Models.ExtractDomain(bm.Url);
                bm.Source = Models.InferSourceFromUrl(bm.Url, bm.Type);
            }
            if (body["excerpt"]?.GetValue<string>() is string ex) bm.Excerpt = ex.Trim();
            if (body["note"]?.GetValue<string>() is string n) bm.Note = n.Trim();
            if (body["collectionId"]?.GetValue<string>() is string c) bm.CollectionId = c.Trim();
            if (body["type"]?.GetValue<string>() is string ty) bm.Type = ty.Trim();
            if (body["source"]?.GetValue<string>() is string src && !string.IsNullOrWhiteSpace(src)) bm.Source = src.Trim().ToLowerInvariant();
            if (body["fileKind"]?.GetValue<string>() is string fk) bm.FileKind = string.IsNullOrWhiteSpace(fk) ? null : fk.Trim().ToLowerInvariant();
            if (body["cover"]?.GetValue<string>() is string cov) bm.Cover = cov.Trim();
            if (body["favorite"] is JsonValue fav) bm.Favorite = fav.GetValue<bool>();
            if (body["trashed"] is JsonValue tr) bm.Trashed = tr.GetValue<bool>();
            if (body["tags"] is JsonArray ta) bm.Tags = Models.NormalizeTags(ta.Select(x => x?.GetValue<string>() ?? ""));
            if (body["highlights"] is JsonArray ha)
                bm.Highlights = JsonSerializer.Deserialize<List<BookmarkHighlight>>(ha.ToJsonString(), JsonDefaults.Indented) ?? [];

            var commit = await store.SaveBookmarksAsync([bm], message: $"bookmark: update {bm.Id}", ct: ct);
            UpdateCachedItems([bm], commit.CommitSha);
            var resp = new JsonObject
            {
                ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
            };
            return Results.Content(resp.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapGet("/api/thumbnails/{id}", (string id, HttpContext ctx, CancellationToken ct) => HandleApiAsync(async () =>
        {
            using var store = OpenStore();
            var cleanId = Path.GetFileNameWithoutExtension(id);
            foreach (var (ext, mime) in new[] { ("jpg", "image/jpeg"), ("png", "image/png"), ("webp", "image/webp") })
            {
                var bytes = await store.GetThumbnailAsync($"thumbnails/{cleanId}.{ext}", ct);
                if (bytes is not null)
                {
                    ctx.Response.Headers.CacheControl = "private, max-age=86400";
                    return Results.File(bytes, mime);
                }
            }
            return Results.NotFound(new { error = "Thumbnail no encontrado" });
        }));

        app.MapPost("/api/bookmarks/{id}/thumbnail", async (string id, HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = ctx.Request.ContentLength > 0
                ? (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject()
                : new JsonObject();
            using var store = OpenStore();
            var bm = await store.GetBookmarkAsync(id, ct) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");
            var bytes = MetadataFetcher.DecodeDataUrlOrBase64(body["thumbnailBase64"]?.GetValue<string>(), out var ext);
            if (bytes is null)
            {
                var captured = await MetadataFetcher.CaptureThumbnailAsync(bm.Url, bm.Cover, ct);
                if (captured is null) throw new TsuyuException("No se pudo capturar la miniatura de esta URL.");
                bytes = captured.Value.Bytes;
                ext = captured.Value.Ext;
            }
            bm.ThumbnailPath = $"thumbnails/{bm.Id}.{ext}";
            var commit = await store.SaveBookmarksAsync([bm], thumbnails: new Dictionary<string, byte[]> { [bm.ThumbnailPath] = bytes },
                message: $"thumbnail: capture {bm.Id}", ct: ct);
            return Results.Ok(new { thumbnailPath = bm.ThumbnailPath, commit });
        }));

        app.MapDelete("/api/bookmarks/{id}", (string id, bool? permanent, CancellationToken ct) => HandleApiAsync(async () =>
        {
            await vaultLock.WaitAsync(ct);
            try
            {
                using var store = OpenStore();
                var commit = await store.DeleteBookmarkAsync(id, permanent == true, ct);
                if (permanent == true) UpdateCachedItems([], commit.CommitSha, removePermanentId: id);
                else InvalidateCache();
                return Results.Ok(new { id, permanent = permanent == true, commit });
            }
            finally { vaultLock.Release(); }
        }));

        app.MapPost("/api/bookmarks/bulk", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            var ids = (body["ids"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "").Where(x => !string.IsNullOrEmpty(x)).ToList() ?? [];
            var action = body["action"]?.GetValue<string>() ?? "";
            using var store = OpenStore();
            var list = new List<Bookmark>();
            foreach (var id in ids)
            {
                var bm = await store.GetBookmarkAsync(id, ct);
                if (bm is null) continue;
                switch (action)
                {
                    case "move":
                        bm.CollectionId = body["collectionId"]?.GetValue<string>() ?? "unsorted";
                        break;
                    case "addTags":
                        var extra = (body["tags"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? "") ?? [];
                        bm.Tags = Models.NormalizeTags(bm.Tags.Concat(extra));
                        break;
                    case "trash":
                        bm.Trashed = true;
                        break;
                }
                list.Add(bm);
            }
            var commit = list.Count > 0 ? await store.SaveBookmarksAsync(list, message: $"bulk({action}): {list.Count} bookmarks", ct: ct) : null;
            if (commit is not null) UpdateCachedItems(list, commit.CommitSha);
            return Results.Ok(new { updated = list.Count, commit });
        }));

        app.MapPost("/api/bookmarks/import", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            var filename = body["filename"]?.GetValue<string>() ?? "import.json";
            var content = body["content"]?.GetValue<string>() ?? "";
            var lowerName = filename.ToLowerInvariant();

            using var store = OpenStore();
            var knownCols = (await store.GetCollectionsAsync(ct)).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

            List<Bookmark> bms;
            string detectedFormat;
            if (lowerName.EndsWith(".csv"))
            {
                detectedFormat = "RaindropCsv";
                bms = Models.ParseRaindropCsv(content);
            }
            else
            {
                var fmt = UniversalImporter.DetectFormat(filename, content);
                if (fmt != ImportFormat.Unknown)
                {
                    detectedFormat = fmt.ToString();
                    var imported = UniversalImporter.ParseAuto(filename, content);
                    bms = imported.Select(i => Models.FromImportedItem(i, knownCols)).ToList();
                }
                else
                {
                    detectedFormat = "TsuyuJson";
                    bms = ParseJsonImport(content);
                }
            }

            if (body["autoOrganize"]?.GetValue<bool>() == true && bms.Count > 0)
            {
                var cfg = await store.GetConfigAsync(ct);
                var cols = await store.GetCollectionsAsync(ct);
                var allTags = (await store.GetIndexAsync(ct)).SelectMany(i => i.Tags).Distinct().ToList();
                foreach (var bm in bms)
                {
                    var sugg = await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg, ct);
                    AgentEngine.ApplyOrganize(bm, sugg);
                }
            }

            var commit = bms.Count > 0
                ? await store.SaveBookmarksAsync(bms, message: $"import({detectedFormat}): {bms.Count} items from {Path.GetFileName(filename)}", ct: ct)
                : null;
            if (commit is not null) UpdateCachedItems(bms, commit.CommitSha);
            return Results.Ok(new { imported = bms.Count, format = detectedFormat, commit });
        }));

        app.MapPost("/api/files/classify", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            var path = body["path"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(path))
            {
                if (Directory.Exists(path))
                {
                    bool recursive = body["recursive"]?.GetValue<bool>() ?? false;
                    var plan = FileClassifier.OrganizeDirectoryPlan(path, recursive);
                    return Results.Ok(plan);
                }
                if (File.Exists(path))
                {
                    var single = await FileClassifier.ClassifyAsync(path, ct);
                    return Results.Ok(single);
                }
                throw new TsuyuException($"Ruta no encontrada: {path}");
            }
            if (body["paths"] is JsonArray arr)
            {
                var paths = arr.Select(x => x?.GetValue<string>() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                var batch = await FileClassifier.ClassifyBatchAsync(paths, ct);
                return Results.Ok(batch);
            }
            throw new TsuyuException("Indica `path` (archivo o carpeta) o `paths` (array).");
        }));

        app.MapGet("/api/bookmarks/export", (string? format, CancellationToken ct) => HandleApiAsync(async () =>
        {
            using var store = OpenStore();
            var items = await store.GetIndexAsync(ct);
            var cols = await store.GetCollectionsAsync(ct);
            return (format ?? "json").ToLowerInvariant() switch
            {
                "html" => Results.Content(Models.ExportNetscapeHtml(items, cols), "text/html; charset=utf-8"),
                "markdown" or "md" => Results.Content(Models.ExportMarkdown(items, cols), "text/markdown; charset=utf-8"),
                _ => Results.Content(JsonSerializer.Serialize(new { collections = cols, items }, JsonDefaults.Indented), "application/json"),
            };
        }));

        // ---- Config & Collections stored in private GitHub repo ----
        app.MapPut("/api/config", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var cfg = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                      ?? throw new TsuyuException("Config JSON inválida");
            using var store = OpenStore();
            var commit = await store.SaveConfigAsync(cfg, "chore(config): update via tsuyu API", ct);
            if (cachedState is not null)
            {
                cachedState["config"] = Models.DeepMerge(Models.DefaultConfig(), cfg);
                cachedState["headSha"] = commit.CommitSha;
                cachedStateAt = DateTimeOffset.UtcNow;
            }
            return Results.Ok(new { commit });
        }));

        app.MapPost("/api/collections", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var col = await JsonSerializer.DeserializeAsync<CollectionItem>(ctx.Request.Body, JsonDefaults.Indented, ct)
                      ?? throw new TsuyuException("Colección inválida");
            using var store = OpenStore();
            var cols = await store.GetCollectionsAsync(ct);
            if (string.IsNullOrWhiteSpace(col.Id)) col.Id = Models.GenerateId("col");
            cols.Add(col);
            var commit = await store.SaveCollectionsAsync(cols, $"collection: create {col.Id}", ct);
            if (cachedState is not null)
            {
                cachedState["collections"] = JsonSerializer.SerializeToNode(cols, JsonDefaults.Indented);
                cachedState["headSha"] = commit.CommitSha;
                cachedStateAt = DateTimeOffset.UtcNow;
            }
            return Results.Ok(new { collection = col, commit });
        }));

        // ---- Agent Endpoints ----
        app.MapPost("/api/agent/organize", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject();
            var bm = Models.MakeBookmark(
                body["url"]?.GetValue<string>() ?? "",
                title: body["title"]?.GetValue<string>(),
                excerpt: body["excerpt"]?.GetValue<string>(),
                note: body["note"]?.GetValue<string>(),
                tags: (body["tags"] as JsonArray)?.Select(x => x?.GetValue<string>() ?? ""));
            using var store = OpenStore();
            var cfg = await store.GetConfigAsync(ct);
            var cols = await store.GetCollectionsAsync(ct);
            var allTags = (await store.GetIndexAsync(ct)).SelectMany(i => i.Tags).Distinct().ToList();
            var sugg = await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg, ct);
            return Results.Ok(sugg);
        }));

        app.MapPost("/api/agent/triage", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = ctx.Request.ContentLength > 0
                ? (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject()
                : new JsonObject();
            using var store = OpenStore();
            var res = await AgentEngine.TriageUnsortedAsync(store, body["dryRun"]?.GetValue<bool>() ?? false, body["limit"]?.GetValue<int>() ?? 50, ct);
            if (body["dryRun"]?.GetValue<bool>() != true) InvalidateCache();
            return Results.Content(res.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapPost("/api/agent/audit", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = ctx.Request.ContentLength > 0
                ? (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject()
                : new JsonObject();
            using var store = OpenStore();
            var res = await AgentEngine.AuditVaultAsync(store, body["checkLinks"]?.GetValue<bool>() ?? false, body["dedupe"]?.GetValue<bool>() ?? false, ct);
            if (body["dedupe"]?.GetValue<bool>() == true) InvalidateCache();
            return Results.Content(res.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapPost("/api/agent/ask", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject();
            using var store = OpenStore();
            var res = await AgentEngine.AskVaultAsync(store, body["question"]?.GetValue<string>() ?? "", body["limit"]?.GetValue<int>() ?? 8, ct);
            return Results.Content(res.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapPost("/api/fetch-metadata", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject();
            var url = body["url"]?.GetValue<string>() ?? throw new TsuyuException("Falta url");
            var meta = await MetadataFetcher.FetchAsync(url, body["snapshot"]?.GetValue<bool>() ?? false, ct);
            return Results.Ok(meta);
        }));

        // ---- Static Web UI ----
        if (Directory.Exists(root))
        {
            var fp = new PhysicalFileProvider(Path.GetFullPath(root));
            var contentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
            contentTypes.Mappings[".webmanifest"] = "application/manifest+json";
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fp });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = fp, ContentTypeProvider = contentTypes });
        }

        return app;
    }

    private static List<Bookmark> ParseJsonImport(string content)
    {
        var node = JsonNode.Parse(content);
        var arr = node as JsonArray ?? node?["items"] as JsonArray ?? [];
        var list = new List<Bookmark>();
        foreach (var item in arr)
        {
            if (item is not JsonObject jo) continue;
            var url = jo["url"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(url)) continue;
            var tags = jo["tags"] is JsonArray ta ? ta.Select(x => x?.GetValue<string>() ?? "") : [];
            list.Add(Models.MakeBookmark(url, jo["title"]?.GetValue<string>(), jo["excerpt"]?.GetValue<string>(),
                jo["note"]?.GetValue<string>(), jo["collectionId"]?.GetValue<string>(), tags));
        }
        return list;
    }

    public static async Task<int> RunAsync(string host = "0.0.0.0", int port = 8765, string? webRoot = null)
    {
        // Auto-initialize private repo schema on container startup if TSUYU_AUTO_INIT=true
        var autoInit = Environment.GetEnvironmentVariable("TSUYU_AUTO_INIT");
        if (string.Equals(autoInit, "true", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var store = GitHubVaultStore.FromEnvironment();
                var init = await store.InitVaultAsync(createIfMissing: true);
                Console.WriteLine($"tsuyu vault ready: {init["repo"]} (private={init["private"]}, initialized={init["initialized"]})");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Aviso en auto-init: {ex.Message}");
            }
        }

        var app = BuildApp(webRoot, host, port);
        Console.WriteLine($"tsuyu (.NET 10) escuchando en http://{host}:{port}");
        await app.RunAsync();
        return 0;
    }
}
