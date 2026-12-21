using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tsuyu;

public class TsuyuException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class PrivacyException(string message) : TsuyuException(message);

public sealed class GitHubApiException(HttpStatusCode status, string message)
    : TsuyuException($"GitHub API HTTP {(int)status}: {message}")
{
    public HttpStatusCode Status { get; } = status;
}

public sealed record CommitResult(string CommitSha, string Message, IReadOnlyList<string> Files);

public sealed class GitHubVaultStore : IVaultStore
{
    public const string ConfigDir = ".tsuyu";
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private JsonObject? _repoMeta;

    public string Owner { get; }
    public string Repo { get; }
    public string Token { get; }
    public string Branch { get; private set; }
    public string ApiBase { get; }
    public bool RequirePrivate { get; }
    public string FullName => $"{Owner}/{Repo}";
    public string StorageKind => "github";

    public GitHubVaultStore(
        string owner,
        string repo,
        string token,
        string branch = "main",
        string? apiBase = null,
        bool requirePrivate = true,
        HttpClient? httpClient = null)
    {
        Owner = owner.Trim();
        Repo = repo.Trim();
        Token = token.Trim();
        Branch = string.IsNullOrWhiteSpace(branch) ? "main" : branch.Trim();
        ApiBase = (apiBase ?? Environment.GetEnvironmentVariable("TSUYU_API_BASE") ?? "https://api.github.com").TrimEnd('/');
        RequirePrivate = requirePrivate;
        _ownsHttp = false;
        _http = httpClient ?? SharedHttp;
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    public static string CredentialsPath()
    {
        var home = Environment.GetEnvironmentVariable("TSUYU_HOME");
        if (string.IsNullOrWhiteSpace(home))
        {
            var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            home = Path.Combine(userHome, ".config", "tsuyu");
        }
        return Path.Combine(home, "credentials.json");
    }

    public static LocalCredentials LoadLocalCredentials()
    {
        var path = CredentialsPath();
        if (!File.Exists(path)) return new LocalCredentials();
        try
        {
            return JsonSerializer.Deserialize<LocalCredentials>(File.ReadAllText(path), JsonDefaults.Indented)
                   ?? new LocalCredentials();
        }
        catch { return new LocalCredentials(); }
    }

    public static string SaveLocalCredentials(LocalCredentials creds)
    {
        var path = CredentialsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(creds, JsonDefaults.Indented) + "\n");
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch { }
        }
        return path;
    }

    public static string ResolveGitHubToken(string? explicitToken = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitToken)) return explicitToken.Trim();
        foreach (var env in new[] { "TSUYU_GITHUB_TOKEN", "GITHUB_TOKEN", "GH_TOKEN" })
        {
            var val = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(val)) return val.Trim();
        }
        var creds = LoadLocalCredentials();
        if (!string.IsNullOrWhiteSpace(creds.Token)) return creds.Token.Trim();

        try
        {
            using var proc = Process.Start(new ProcessStartInfo("gh", "auth token")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            });
            if (proc is not null && proc.WaitForExit(5000) && proc.ExitCode == 0)
            {
                var tok = proc.StandardOutput.ReadToEnd().Trim();
                if (!string.IsNullOrEmpty(tok)) return tok;
            }
        }
        catch { }

        throw new TsuyuException(
            "No se encontró token de GitHub. Configura TSUYU_GITHUB_TOKEN, inicia sesión con `gh auth login` o ejecuta `tsuyu init --token <PAT> --repo <owner/repo>`.");
    }

    public static (string Owner, string Repo) ResolveRepoSpec(string? explicitRepo = null)
    {
        var raw = (explicitRepo
                   ?? Environment.GetEnvironmentVariable("TSUYU_REPO")
                   ?? LoadLocalCredentials().Repo
                   ?? "").Trim();
        var slash = raw.IndexOf('/');
        if (slash <= 0 || slash == raw.Length - 1)
            throw new TsuyuException(
                "No hay repositorio privado configurado. Usa TSUYU_REPO=owner/repo, `--repo owner/repo`, o ejecuta `tsuyu init --repo owner/tsuyu-vault --create-private`.");
        return (raw[..slash].Trim(), raw[(slash + 1)..].Trim());
    }

    public static GitHubVaultStore FromEnvironment(
        string? repo = null,
        string? token = null,
        string? branch = null,
        string? apiBase = null,
        bool requirePrivate = true)
    {
        var creds = LoadLocalCredentials();
        var (owner, name) = ResolveRepoSpec(repo);
        var tok = ResolveGitHubToken(token);
        var br = branch ?? Environment.GetEnvironmentVariable("TSUYU_BRANCH") ?? creds.Branch ?? "main";
        var api = apiBase ?? Environment.GetEnvironmentVariable("TSUYU_API_BASE") ?? creds.ApiBase ?? "https://api.github.com";
        return new GitHubVaultStore(owner, name, tok, br, api, requirePrivate);
    }

    private async Task<JsonNode?> RequestAsync(HttpMethod method, string path, object? payload = null, CancellationToken ct = default)
    {
        var url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? path : $"{ApiBase}{path}";
        using var req = new HttpRequestMessage(method, url);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        req.Headers.UserAgent.ParseAdd("tsuyu/1.0 (.NET 10)");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        if (payload is not null)
        {
            var json = payload is JsonNode node
                ? node.ToJsonString(JsonDefaults.Compact)
                : JsonSerializer.Serialize(payload, JsonDefaults.Compact);
            req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (Exception ex) { throw new TsuyuException($"Error de red conectando con GitHub API ({url}): {ex.Message}", ex); }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                string msg = body;
                try { msg = JsonNode.Parse(body)?["message"]?.GetValue<string>() ?? body; }
                catch { }
                throw new GitHubApiException(resp.StatusCode, msg);
            }
            return string.IsNullOrWhiteSpace(body) ? null : JsonNode.Parse(body);
        }
    }

    public async Task<JsonObject> GetAuthenticatedUserAsync(CancellationToken ct = default) =>
        (await RequestAsync(HttpMethod.Get, "/user", ct: ct))!.AsObject();

    public async Task<JsonObject> GetRepoInfoAsync(bool refresh = false, CancellationToken ct = default)
    {
        if (_repoMeta is null || refresh)
        {
            _repoMeta = (await RequestAsync(HttpMethod.Get, $"/repos/{Owner}/{Repo}", ct: ct))!.AsObject();
            var defBranch = _repoMeta["default_branch"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(defBranch)) Branch = defBranch;
        }
        return _repoMeta;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (JsonObject Meta, DateTimeOffset At)> PrivateMetaCache = new();

    public async Task<JsonObject> EnsurePrivateAsync(CancellationToken ct = default)
    {
        var cacheKey = $"{ApiBase}|{Owner}/{Repo}";
        if (ApiBase.Equals("https://api.github.com", StringComparison.OrdinalIgnoreCase)
            && PrivateMetaCache.TryGetValue(cacheKey, out var cached)
            && (DateTimeOffset.UtcNow - cached.At) < TimeSpan.FromMinutes(5))
        {
            _repoMeta = cached.Meta;
            var defBranch = _repoMeta["default_branch"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(defBranch)) Branch = defBranch;
            return cached.Meta;
        }

        var meta = await GetRepoInfoAsync(refresh: true, ct);
        var isPrivate = meta["private"]?.GetValue<bool>() ?? false;
        if (RequirePrivate && !isPrivate)
            throw new PrivacyException(
                $"El repositorio {FullName} es PÚBLICO. tsuyu exige un repositorio privado (`private: true`) para proteger tus marcadores y configuración.");

        if (ApiBase.Equals("https://api.github.com", StringComparison.OrdinalIgnoreCase))
            PrivateMetaCache[cacheKey] = (meta, DateTimeOffset.UtcNow);
        return meta;
    }

    public async Task<JsonObject> CreatePrivateRepoAsync(
        string description = "tsuyu private bookmarks & configuration vault",
        CancellationToken ct = default)
    {
        var user = await GetAuthenticatedUserAsync(ct);
        var login = user["login"]?.GetValue<string>() ?? "";
        var payload = new { name = Repo, description, @private = true, auto_init = true };
        var endpoint = login.Equals(Owner, StringComparison.OrdinalIgnoreCase) ? "/user/repos" : $"/orgs/{Owner}/repos";
        var meta = (await RequestAsync(HttpMethod.Post, endpoint, payload, ct))!.AsObject();
        _repoMeta = meta;
        var defBranch = meta["default_branch"]?.GetValue<string>();
        if (!string.IsNullOrWhiteSpace(defBranch)) Branch = defBranch;
        return meta;
    }

    public async Task<(byte[]? Bytes, string? Sha)> ReadBinaryFileAsync(string path, CancellationToken ct = default, string? gitRef = null)
    {
        var encoded = string.Join("/", path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));
        var refParam = string.IsNullOrWhiteSpace(gitRef) ? Branch : gitRef;
        var url = $"{ApiBase}/repos/{Owner}/{Repo}/contents/{encoded}?ref={Uri.EscapeDataString(refParam)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        // Request raw bytes so GitHub serves files up to 100 MB directly (no 1 MB base64 cap, ~33% less traffic)
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        req.Headers.UserAgent.ParseAdd("tsuyu/1.0 (.NET 10)");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

        HttpResponseMessage resp;
        try { resp = await _http.SendAsync(req, ct); }
        catch (Exception ex) { throw new TsuyuException($"Error de red conectando con GitHub API ({url}): {ex.Message}", ex); }

        using (resp)
        {
            if (resp.StatusCode == HttpStatusCode.NotFound)
                return (null, null);

            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync(ct);
                string msg = errBody;
                try { msg = JsonNode.Parse(errBody)?["message"]?.GetValue<string>() ?? errBody; }
                catch { }
                throw new GitHubApiException(resp.StatusCode, msg);
            }

            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
            var rawBytes = await resp.Content.ReadAsByteArrayAsync(ct);

            // Backward-compatible fallback if a custom proxy/mock ignored Accept: raw and returned Contents JSON
            if (mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (JsonNode.Parse(rawBytes) is JsonObject jo
                        && string.Equals(jo["encoding"]?.GetValue<string>(), "base64", StringComparison.OrdinalIgnoreCase)
                        && jo["content"] is JsonValue cv
                        && cv.TryGetValue<string>(out var b64Raw))
                    {
                        var b64 = b64Raw.Replace("\n", "").Replace("\r", "");
                        return (Convert.FromBase64String(b64), jo["sha"]?.GetValue<string>());
                    }
                }
                catch { }
            }

            var etag = resp.Headers.ETag?.Tag?.Trim('"');
            return (rawBytes, etag);
        }
    }

    public async Task<(string? Content, string? Sha)> ReadTextFileAsync(string path, CancellationToken ct = default, string? gitRef = null)
    {
        var (bytes, sha) = await ReadBinaryFileAsync(path, ct, gitRef);
        return bytes is null ? (null, null) : (Encoding.UTF8.GetString(bytes), sha);
    }

    public async Task<T?> ReadJsonFileAsync<T>(string path, CancellationToken ct = default, string? gitRef = null)
    {
        var (text, _) = await ReadTextFileAsync(path, ct, gitRef);
        return text is null ? default : JsonSerializer.Deserialize<T>(text, JsonDefaults.Indented);
    }

    public async Task<JsonObject?> ReadJsonObjectAsync(string path, CancellationToken ct = default, string? gitRef = null)
    {
        var (text, _) = await ReadTextFileAsync(path, ct, gitRef);
        return text is null ? null : JsonNode.Parse(text)?.AsObject();
    }

    public Task<CommitResult> CommitFilesAsync(
        IDictionary<string, string?> files,
        string message,
        CancellationToken ct = default) => CommitFilesAsync(files, message, null, ct);

    public async Task<CommitResult> CommitFilesAsync(
        IDictionary<string, string?> files,
        string message,
        IDictionary<string, byte[]>? binaryFiles,
        CancellationToken ct = default)
    {
        await EnsurePrivateAsync(ct);

        var refNode = (await RequestAsync(HttpMethod.Get, $"/repos/{Owner}/{Repo}/git/ref/heads/{Uri.EscapeDataString(Branch)}", ct: ct))!.AsObject();
        var headSha = refNode["object"]!["sha"]!.GetValue<string>();
        var headCommit = (await RequestAsync(HttpMethod.Get, $"/repos/{Owner}/{Repo}/git/commits/{headSha}", ct: ct))!.AsObject();
        var baseTreeSha = headCommit["tree"]!["sha"]!.GetValue<string>();

        var touched = new List<string>();
        var treeEntries = new JsonArray();
        foreach (var (rawPath, content) in files)
        {
            var cleanPath = rawPath.TrimStart('/');
            touched.Add(cleanPath);
            if (content is null)
            {
                treeEntries.Add(new JsonObject { ["path"] = cleanPath, ["mode"] = "100644", ["type"] = "blob", ["sha"] = null });
            }
            else
            {
                // Inline UTF-8 content directly in the Git Tree payload (avoids N separate /git/blobs API calls)
                treeEntries.Add(new JsonObject { ["path"] = cleanPath, ["mode"] = "100644", ["type"] = "blob", ["content"] = content });
            }
        }

        if (binaryFiles is not null && binaryFiles.Count > 0)
        {
            using var blobGate = new SemaphoreSlim(6, 6);
            var binTasks = new List<Task<JsonObject>>(binaryFiles.Count);
            foreach (var (rawPath, bytes) in binaryFiles)
            {
                var cleanPath = rawPath.TrimStart('/');
                touched.Add(cleanPath);
                var b64 = Convert.ToBase64String(bytes);
                binTasks.Add(Task.Run(async () =>
                {
                    await blobGate.WaitAsync(ct);
                    try
                    {
                        var blob = (await RequestAsync(HttpMethod.Post, $"/repos/{Owner}/{Repo}/git/blobs", new { content = b64, encoding = "base64" }, ct))!.AsObject();
                        return new JsonObject { ["path"] = cleanPath, ["mode"] = "100644", ["type"] = "blob", ["sha"] = blob["sha"]!.GetValue<string>() };
                    }
                    finally { blobGate.Release(); }
                }, ct));
            }
            foreach (var entry in await Task.WhenAll(binTasks))
                treeEntries.Add(entry);
        }

        var newTree = (await RequestAsync(HttpMethod.Post, $"/repos/{Owner}/{Repo}/git/trees", new JsonObject
        {
            ["base_tree"] = baseTreeSha,
            ["tree"] = treeEntries,
        }, ct))!.AsObject();

        var newCommit = (await RequestAsync(HttpMethod.Post, $"/repos/{Owner}/{Repo}/git/commits", new
        {
            message,
            tree = newTree["sha"]!.GetValue<string>(),
            parents = new[] { headSha },
        }, ct))!.AsObject();

        var commitSha = newCommit["sha"]!.GetValue<string>();
        await RequestAsync(HttpMethod.Patch, $"/repos/{Owner}/{Repo}/git/refs/heads/{Uri.EscapeDataString(Branch)}", new
        {
            sha = commitSha,
            force = false,
        }, ct);

        return new CommitResult(commitSha, message, touched);
    }

    public async Task<JsonObject> InitVaultAsync(bool createIfMissing = false, CancellationToken ct = default)
    {
        bool createdRepo = false;
        JsonObject meta;
        try { meta = await EnsurePrivateAsync(ct); }
        catch (GitHubApiException ex) when (ex.Status == HttpStatusCode.NotFound && createIfMissing)
        {
            meta = await CreatePrivateRepoAsync(ct: ct);
            createdRepo = true;
        }

        var existingSchema = await ReadJsonObjectAsync($"{ConfigDir}/schema-version.json", ct);
        if (existingSchema is not null)
        {
            return new JsonObject
            {
                ["repo"] = FullName,
                ["private"] = meta["private"]?.GetValue<bool>() ?? false,
                ["branch"] = Branch,
                ["createdRepo"] = createdRepo,
                ["initialized"] = false,
                ["schemaVersion"] = existingSchema["version"]?.GetValue<int>() ?? Models.SchemaVersion,
            };
        }

        var readme =
            $"# tsuyu vault (`{FullName}`)\n\n" +
            "Repositorio privado de marcadores, notas y configuración gestionado por `tsuyu`.\n\n" +
            $"- `{ConfigDir}/` — Configuración global, colecciones, etiquetas, filtros y reglas agénticas.\n" +
            "- `bookmarks/index.json` — Índice rápido de marcadores.\n" +
            "- `bookmarks/items/` — Registros completos con notas Markdown y highlights.\n" +
            "- `snapshots/` — Copias permanentes en Markdown.\n";

        var files = new Dictionary<string, string?>
        {
            [$"{ConfigDir}/schema-version.json"] = JsonSerializer.Serialize(new
            {
                version = Models.SchemaVersion,
                repo = FullName,
                @private = true,
                createdAt = Models.NowIso(),
            }, JsonDefaults.Indented) + "\n",
            [$"{ConfigDir}/config.json"] = Models.DefaultConfig().ToJsonString(JsonDefaults.Indented) + "\n",
            [$"{ConfigDir}/collections.json"] = JsonSerializer.Serialize(new CollectionsDocument { Collections = Models.DefaultCollections() }, JsonDefaults.Indented) + "\n",
            [$"{ConfigDir}/tags.json"] = "{\n  \"tags\": {}\n}\n",
            [$"{ConfigDir}/filters.json"] = JsonSerializer.Serialize(new FiltersDocument { Filters = Models.DefaultFilters() }, JsonDefaults.Indented) + "\n",
            ["bookmarks/index.json"] = JsonSerializer.Serialize(new IndexDocument { UpdatedAt = Models.NowIso(), Items = [] }, JsonDefaults.Indented) + "\n",
            ["README.md"] = readme,
        };

        var commit = await CommitFilesAsync(files, "chore(tsuyu): initialize private vault schema & config", ct);
        return new JsonObject
        {
            ["repo"] = FullName,
            ["private"] = meta["private"]?.GetValue<bool>() ?? false,
            ["storageMode"] = StorageKind,
            ["branch"] = Branch,
            ["createdRepo"] = createdRepo,
            ["initialized"] = true,
            ["commitSha"] = commit.CommitSha,
        };
    }

    public async Task<string> GetHeadShaAsync(CancellationToken ct = default)
    {
        var refNode = (await RequestAsync(HttpMethod.Get, $"/repos/{Owner}/{Repo}/git/ref/heads/{Uri.EscapeDataString(Branch)}", ct: ct))!.AsObject();
        return refNode["object"]!["sha"]!.GetValue<string>();
    }

    public async Task<string?> TryGetHeadShaAsync(CancellationToken ct = default)
    {
        try { return await GetHeadShaAsync(ct); }
        catch { return null; }
    }

    public async Task<JsonObject> PullStateAsync(CancellationToken ct = default)
    {
        var meta = await EnsurePrivateAsync(ct);
        var headSha = await GetHeadShaAsync(ct);

        // Read all vault state files in parallel pinned to the exact headSha (no branch-ref CDN staleness)
        var cfgTask = GetConfigAsync(ct, headSha);
        var colsTask = GetCollectionsAsync(ct, headSha);
        var filtersTask = GetFiltersAsync(ct, headSha);
        var itemsTask = GetIndexAsync(ct, headSha);
        await Task.WhenAll(cfgTask, colsTask, filtersTask, itemsTask);

        return new JsonObject
        {
            ["repo"] = FullName,
            ["private"] = meta["private"]?.GetValue<bool>() ?? false,
            ["storageMode"] = StorageKind,
            ["branch"] = Branch,
            ["headSha"] = headSha,
            ["config"] = cfgTask.Result,
            ["collections"] = JsonSerializer.SerializeToNode(colsTask.Result, JsonDefaults.Indented),
            ["filters"] = JsonSerializer.SerializeToNode(filtersTask.Result, JsonDefaults.Indented),
            ["items"] = JsonSerializer.SerializeToNode(itemsTask.Result, JsonDefaults.Indented),
        };
    }

    public async Task<JsonObject> GetConfigAsync(CancellationToken ct = default, string? gitRef = null)
    {
        var raw = await ReadJsonObjectAsync($"{ConfigDir}/config.json", ct, gitRef);
        return Models.DeepMerge(Models.DefaultConfig(), raw);
    }

    public async Task<CommitResult> SaveConfigAsync(JsonObject config, string message = "chore(config): update tsuyu configuration", CancellationToken ct = default)
    {
        var merged = Models.DeepMerge(Models.DefaultConfig(), config);
        return await CommitFilesAsync(new Dictionary<string, string?>
        {
            [$"{ConfigDir}/config.json"] = merged.ToJsonString(JsonDefaults.Indented) + "\n",
        }, message, ct);
    }

    public async Task<List<CollectionItem>> GetCollectionsAsync(CancellationToken ct = default, string? gitRef = null) =>
        (await ReadJsonFileAsync<CollectionsDocument>($"{ConfigDir}/collections.json", ct, gitRef))?.Collections ?? Models.DefaultCollections();

    public async Task<List<SmartFilter>> GetFiltersAsync(CancellationToken ct = default, string? gitRef = null) =>
        (await ReadJsonFileAsync<FiltersDocument>($"{ConfigDir}/filters.json", ct, gitRef))?.Filters ?? Models.DefaultFilters();

    public async Task<CommitResult> SaveCollectionsAsync(List<CollectionItem> collections, string message = "chore(collections): update collections", CancellationToken ct = default) =>
        await CommitFilesAsync(new Dictionary<string, string?>
        {
            [$"{ConfigDir}/collections.json"] = JsonSerializer.Serialize(new CollectionsDocument { Collections = collections }, JsonDefaults.Indented) + "\n",
        }, message, ct);

    public async Task<List<BookmarkIndexEntry>> GetIndexAsync(CancellationToken ct = default, string? gitRef = null) =>
        (await ReadJsonFileAsync<IndexDocument>("bookmarks/index.json", ct, gitRef))?.Items ?? [];

    public Task<Bookmark?> GetBookmarkAsync(string id, CancellationToken ct = default) =>
        ReadJsonFileAsync<Bookmark>($"bookmarks/items/{id}.json", ct);

    public async Task<string?> GetSnapshotAsync(string id, CancellationToken ct = default) =>
        (await ReadTextFileAsync($"snapshots/{id}.md", ct)).Content;

    public async Task<byte[]?> GetThumbnailAsync(string path, CancellationToken ct = default) =>
        (await ReadBinaryFileAsync(path, ct)).Bytes;

    public async Task<byte[]?> GetAttachmentAsync(string fileName, CancellationToken ct = default) =>
        (await ReadBinaryFileAsync($"attachments/{Path.GetFileName(fileName)}", ct)).Bytes;

    public Task<CommitResult> SaveAttachmentAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var safeName = Path.GetFileName(fileName);
        return CommitFilesAsync(
            new Dictionary<string, string?>(),
            $"attachment: add {safeName}",
            new Dictionary<string, byte[]> { [$"attachments/{safeName}"] = bytes },
            ct);
    }

    public async Task<CommitResult> SaveBookmarksAsync(
        IReadOnlyList<Bookmark> bookmarks,
        IDictionary<string, string>? snapshots = null,
        IDictionary<string, byte[]>? thumbnails = null,
        List<CollectionItem>? collections = null,
        string? message = null,
        CancellationToken ct = default)
    {
        string? headSha = null;
        try { headSha = await GetHeadShaAsync(ct); } catch { }
        var index = await GetIndexAsync(ct, headSha);
        var byId = index.ToDictionary(i => i.Id, i => i);
        var files = new Dictionary<string, string?>();
        Dictionary<string, byte[]>? binFiles = null;

        foreach (var bm in bookmarks)
        {
            bm.Updated = Models.NowIso();
            files[$"bookmarks/items/{bm.Id}.json"] = JsonSerializer.Serialize(bm, JsonDefaults.Indented) + "\n";
            byId[bm.Id] = Models.ToIndexEntry(bm);
        }

        if (snapshots is not null)
        {
            foreach (var (bmId, md) in snapshots)
                files[$"snapshots/{bmId}.md"] = md;
        }

        if (thumbnails is not null && thumbnails.Count > 0)
        {
            binFiles = new Dictionary<string, byte[]>();
            foreach (var (path, bytes) in thumbnails)
                binFiles[path] = bytes;
        }

        if (collections is not null)
            files[$"{ConfigDir}/collections.json"] = JsonSerializer.Serialize(new CollectionsDocument { Collections = collections }, JsonDefaults.Indented) + "\n";

        var sorted = byId.Values.OrderByDescending(x => x.Created, StringComparer.Ordinal).ToList();
        files["bookmarks/index.json"] = JsonSerializer.Serialize(new IndexDocument { UpdatedAt = Models.NowIso(), Items = sorted }, JsonDefaults.Indented) + "\n";

        var commitMsg = message ?? (bookmarks.Count == 1
            ? $"bookmark: save {(bookmarks[0].Title.Length > 60 ? bookmarks[0].Title[..60] : bookmarks[0].Title)}"
            : $"bookmark: save {bookmarks.Count} bookmarks");

        return await CommitFilesAsync(files, commitMsg, binFiles, ct);
    }

    public async Task<CommitResult> DeleteBookmarkAsync(string id, bool permanent = false, CancellationToken ct = default)
    {
        var bm = await GetBookmarkAsync(id, ct) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");
        if (!permanent)
        {
            bm.Trashed = true;
            return await SaveBookmarksAsync([bm], message: $"bookmark: move {id} to trash", ct: ct);
        }

        string? headSha = null;
        try { headSha = await GetHeadShaAsync(ct); } catch { }
        var index = (await GetIndexAsync(ct, headSha)).Where(i => i.Id != id).ToList();
        var files = new Dictionary<string, string?>
        {
            [$"bookmarks/items/{id}.json"] = null,
            ["bookmarks/index.json"] = JsonSerializer.Serialize(new IndexDocument { UpdatedAt = Models.NowIso(), Items = index }, JsonDefaults.Indented) + "\n",
        };
        if (!string.IsNullOrWhiteSpace(bm.SnapshotPath))
            files[bm.SnapshotPath!] = null;
        if (!string.IsNullOrWhiteSpace(bm.ThumbnailPath))
            files[bm.ThumbnailPath!] = null;
        foreach (var att in Models.ExtractAttachmentFilenames(bm.Note))
            files[$"attachments/{att}"] = null;

        return await CommitFilesAsync(files, $"bookmark: permanently delete {id}", ct);
    }

    public async Task<JsonObject> GetStatusAsync(CancellationToken ct = default)
    {
        var meta = await EnsurePrivateAsync(ct);
        var refNode = (await RequestAsync(HttpMethod.Get, $"/repos/{Owner}/{Repo}/git/ref/heads/{Uri.EscapeDataString(Branch)}", ct: ct))!.AsObject();
        var index = await GetIndexAsync(ct);
        var cols = await GetCollectionsAsync(ct);
        var cfg = await GetConfigAsync(ct);
        var active = index.Where(i => !i.Trashed).ToList();
        var tagSet = active.SelectMany(i => i.Tags).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return new JsonObject
        {
            ["repo"] = FullName,
            ["private"] = meta["private"]?.GetValue<bool>() ?? false,
            ["storageMode"] = StorageKind,
            ["branch"] = Branch,
            ["headSha"] = refNode["object"]!["sha"]!.GetValue<string>(),
            ["counts"] = new JsonObject
            {
                ["total"] = active.Count,
                ["unsorted"] = active.Count(i => i.CollectionId == "unsorted"),
                ["favorites"] = active.Count(i => i.Favorite),
                ["highlights"] = active.Count(i => i.HighlightCount > 0),
                ["trashed"] = index.Count(i => i.Trashed),
                ["collections"] = cols.Count,
                ["tags"] = tagSet.Count,
            },
            ["configSummary"] = new JsonObject
            {
                ["theme"] = cfg["ui"]?["theme"]?.GetValue<string>() ?? "light",
                ["viewMode"] = cfg["ui"]?["viewMode"]?.GetValue<string>() ?? "cards",
                ["agentMode"] = cfg["agent"]?["mode"]?.GetValue<string>() ?? "hybrid",
                ["rulesCount"] = (cfg["agent"]?["rules"] as JsonArray)?.Count ?? 0,
            },
        };
    }
}
