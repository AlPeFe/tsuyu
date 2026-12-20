using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tsuyu;

/// <summary>
/// Local filesystem vault store using the exact same folder/JSON layout as GitHubVaultStore.
/// Zero external dependencies, atomic temp-file writes, instant latency.
/// </summary>
public sealed class LocalVaultStore : IVaultStore
{
    public const string ConfigDir = "config";
    public string RootDir { get; }
    public string FullName => "local/vault";
    public string Branch => "local";
    public string StorageKind => "local";

    public LocalVaultStore(string rootDir)
    {
        if (string.IsNullOrWhiteSpace(rootDir))
            throw new TsuyuException("Ruta de bóveda local inválida.");
        RootDir = Path.GetFullPath(rootDir);
    }

    public void Dispose() { }

    private string ResolvePath(string relativePath)
    {
        var clean = relativePath.Replace('\\', '/').TrimStart('/');
        var full = Path.GetFullPath(Path.Combine(RootDir, clean));
        var rootWithSep = RootDir.EndsWith(Path.DirectorySeparatorChar) ? RootDir : RootDir + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.Ordinal) && !string.Equals(full, RootDir, StringComparison.Ordinal))
            throw new TsuyuException("Ruta fuera de la bóveda local.");
        return full;
    }

    private static void AtomicWriteText(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }

    private static void AtomicWriteBytes(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private string ComputeRevisionHash()
    {
        var sb = new StringBuilder();
        foreach (var rel in new[] { "bookmarks/index.json", $"{ConfigDir}/collections.json", $"{ConfigDir}/config.json" })
        {
            var p = ResolvePath(rel);
            if (File.Exists(p))
            {
                var fi = new FileInfo(p);
                sb.Append(rel).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks).Append('|');
            }
        }
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(bytes)[..12];
    }

    private T? ReadJson<T>(string relativePath)
    {
        var p = ResolvePath(relativePath);
        if (!File.Exists(p)) return default;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(p), JsonDefaults.Indented); }
        catch { return default; }
    }

    public Task<JsonObject> InitVaultAsync(bool createIfMissing = true, CancellationToken ct = default)
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(ResolvePath(ConfigDir));
        Directory.CreateDirectory(ResolvePath("bookmarks/items"));
        Directory.CreateDirectory(ResolvePath("snapshots"));
        Directory.CreateDirectory(ResolvePath("thumbnails"));
        Directory.CreateDirectory(ResolvePath("attachments"));

        bool initialized = false;
        var indexPath = ResolvePath("bookmarks/index.json");
        if (!File.Exists(indexPath))
        {
            AtomicWriteText(indexPath, JsonSerializer.Serialize(new IndexDocument { UpdatedAt = Models.NowIso(), Items = [] }, JsonDefaults.Indented) + "\n");
            initialized = true;
        }
        var cfgPath = ResolvePath($"{ConfigDir}/config.json");
        if (!File.Exists(cfgPath))
        {
            AtomicWriteText(cfgPath, Models.DefaultConfig().ToJsonString(JsonDefaults.Indented) + "\n");
            initialized = true;
        }
        var colsPath = ResolvePath($"{ConfigDir}/collections.json");
        if (!File.Exists(colsPath))
        {
            AtomicWriteText(colsPath, JsonSerializer.Serialize(new CollectionsDocument { Collections = [] }, JsonDefaults.Indented) + "\n");
            initialized = true;
        }
        var fltPath = ResolvePath($"{ConfigDir}/filters.json");
        if (!File.Exists(fltPath))
        {
            var defaultFilters = new List<SmartFilter>
            {
                new() { Id = "flt-videos", Name = "Vídeos", Query = "type:video", Tag = "VID" },
                new() { Id = "flt-articles", Name = "Artículos", Query = "type:article", Tag = "ART" },
                new() { Id = "flt-notes", Name = "Notas", Query = "type:note", Tag = "NOT" },
            };
            AtomicWriteText(fltPath, JsonSerializer.Serialize(new FiltersDocument { Filters = defaultFilters }, JsonDefaults.Indented) + "\n");
            initialized = true;
        }

        return Task.FromResult(new JsonObject
        {
            ["repo"] = FullName,
            ["private"] = true,
            ["storageMode"] = StorageKind,
            ["path"] = RootDir,
            ["initialized"] = initialized,
            ["headSha"] = ComputeRevisionHash(),
        });
    }

    public async Task<JsonObject> PullStateAsync(CancellationToken ct = default)
    {
        await InitVaultAsync(createIfMissing: true, ct);
        var cfg = await GetConfigAsync(ct);
        var cols = await GetCollectionsAsync(ct);
        var flts = await GetFiltersAsync(ct);
        var items = await GetIndexAsync(ct);
        return new JsonObject
        {
            ["repo"] = FullName,
            ["private"] = true,
            ["storageMode"] = StorageKind,
            ["branch"] = Branch,
            ["headSha"] = ComputeRevisionHash(),
            ["config"] = cfg,
            ["collections"] = JsonSerializer.SerializeToNode(cols, JsonDefaults.Indented),
            ["filters"] = JsonSerializer.SerializeToNode(flts, JsonDefaults.Indented),
            ["items"] = JsonSerializer.SerializeToNode(items, JsonDefaults.Indented),
        };
    }

    public Task<JsonObject> GetConfigAsync(CancellationToken ct = default, string? gitRef = null)
    {
        var p = ResolvePath($"{ConfigDir}/config.json");
        if (!File.Exists(p)) return Task.FromResult(Models.DefaultConfig());
        try
        {
            var parsed = JsonNode.Parse(File.ReadAllText(p)) as JsonObject;
            return Task.FromResult(parsed is not null ? Models.DeepMerge(Models.DefaultConfig(), parsed) : Models.DefaultConfig());
        }
        catch { return Task.FromResult(Models.DefaultConfig()); }
    }

    public Task<CommitResult> SaveConfigAsync(JsonObject config, string message = "chore(config): update config", CancellationToken ct = default)
    {
        var merged = Models.DeepMerge(Models.DefaultConfig(), config);
        AtomicWriteText(ResolvePath($"{ConfigDir}/config.json"), merged.ToJsonString(JsonDefaults.Indented) + "\n");
        return Task.FromResult(new CommitResult(ComputeRevisionHash(), message, [$"{ConfigDir}/config.json"]));
    }

    public Task<List<CollectionItem>> GetCollectionsAsync(CancellationToken ct = default, string? gitRef = null)
    {
        var doc = ReadJson<CollectionsDocument>($"{ConfigDir}/collections.json");
        return Task.FromResult(doc?.Collections ?? []);
    }

    public Task<List<SmartFilter>> GetFiltersAsync(CancellationToken ct = default, string? gitRef = null)
    {
        var doc = ReadJson<FiltersDocument>($"{ConfigDir}/filters.json");
        return Task.FromResult(doc?.Filters ?? Models.DefaultFilters());
    }

    public Task<CommitResult> SaveCollectionsAsync(List<CollectionItem> collections, string message = "chore(collections): update collections", CancellationToken ct = default)
    {
        AtomicWriteText(
            ResolvePath($"{ConfigDir}/collections.json"),
            JsonSerializer.Serialize(new CollectionsDocument { Collections = collections }, JsonDefaults.Indented) + "\n");
        return Task.FromResult(new CommitResult(ComputeRevisionHash(), message, [$"{ConfigDir}/collections.json"]));
    }

    public Task<List<BookmarkIndexEntry>> GetIndexAsync(CancellationToken ct = default, string? gitRef = null)
    {
        var doc = ReadJson<IndexDocument>("bookmarks/index.json");
        return Task.FromResult(doc?.Items ?? []);
    }

    public Task<Bookmark?> GetBookmarkAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(ReadJson<Bookmark>($"bookmarks/items/{Path.GetFileName(id)}.json"));

    public Task<string?> GetSnapshotAsync(string id, CancellationToken ct = default)
    {
        var p = ResolvePath($"snapshots/{Path.GetFileName(id)}.md");
        return Task.FromResult(File.Exists(p) ? File.ReadAllText(p) : null);
    }

    public Task<byte[]?> GetThumbnailAsync(string path, CancellationToken ct = default)
    {
        var p = ResolvePath(path);
        return Task.FromResult(File.Exists(p) ? File.ReadAllBytes(p) : null);
    }

    public Task<byte[]?> GetAttachmentAsync(string fileName, CancellationToken ct = default)
    {
        var p = ResolvePath($"attachments/{Path.GetFileName(fileName)}");
        return Task.FromResult(File.Exists(p) ? File.ReadAllBytes(p) : null);
    }

    public Task<CommitResult> SaveAttachmentAsync(string fileName, byte[] bytes, CancellationToken ct = default)
    {
        var safeName = Path.GetFileName(fileName);
        AtomicWriteBytes(ResolvePath($"attachments/{safeName}"), bytes);
        return Task.FromResult(new CommitResult(ComputeRevisionHash(), $"attachment: add {safeName}", [$"attachments/{safeName}"]));
    }

    public async Task<CommitResult> SaveBookmarksAsync(
        IReadOnlyList<Bookmark> bookmarks,
        IDictionary<string, string>? snapshots = null,
        IDictionary<string, byte[]>? thumbnails = null,
        List<CollectionItem>? collections = null,
        string? message = null,
        CancellationToken ct = default)
    {
        await InitVaultAsync(createIfMissing: true, ct);
        var index = await GetIndexAsync(ct);
        var byId = index.ToDictionary(i => i.Id, i => i);
        var written = new List<string>();

        foreach (var bm in bookmarks)
        {
            bm.Updated = Models.NowIso();
            var rel = $"bookmarks/items/{Path.GetFileName(bm.Id)}.json";
            AtomicWriteText(
                ResolvePath(rel),
                JsonSerializer.Serialize(bm, JsonDefaults.Indented) + "\n");
            byId[bm.Id] = Models.ToIndexEntry(bm);
            written.Add(rel);
        }

        if (snapshots is not null)
        {
            foreach (var (bmId, md) in snapshots)
            {
                var rel = $"snapshots/{Path.GetFileName(bmId)}.md";
                AtomicWriteText(ResolvePath(rel), md);
                written.Add(rel);
            }
        }

        if (thumbnails is not null)
        {
            foreach (var (relPath, bytes) in thumbnails)
            {
                AtomicWriteBytes(ResolvePath(relPath), bytes);
                written.Add(relPath);
            }
        }

        if (collections is not null)
        {
            var rel = $"{ConfigDir}/collections.json";
            AtomicWriteText(
                ResolvePath(rel),
                JsonSerializer.Serialize(new CollectionsDocument { Collections = collections }, JsonDefaults.Indented) + "\n");
            written.Add(rel);
        }

        var sorted = byId.Values.OrderByDescending(x => x.Created, StringComparer.Ordinal).ToList();
        AtomicWriteText(
            ResolvePath("bookmarks/index.json"),
            JsonSerializer.Serialize(new IndexDocument { UpdatedAt = Models.NowIso(), Items = sorted }, JsonDefaults.Indented) + "\n");
        written.Add("bookmarks/index.json");

        var commitMsg = message ?? $"bookmark: save {bookmarks.Count}";
        return new CommitResult(ComputeRevisionHash(), commitMsg, written);
    }

    public async Task<CommitResult> DeleteBookmarkAsync(string id, bool permanent = false, CancellationToken ct = default)
    {
        var bm = await GetBookmarkAsync(id, ct) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");
        if (!permanent)
        {
            bm.Trashed = true;
            return await SaveBookmarksAsync([bm], message: $"bookmark: move {id} to trash", ct: ct);
        }

        var index = (await GetIndexAsync(ct)).Where(i => i.Id != id).ToList();
        AtomicWriteText(
            ResolvePath("bookmarks/index.json"),
            JsonSerializer.Serialize(new IndexDocument { UpdatedAt = Models.NowIso(), Items = index }, JsonDefaults.Indented) + "\n");

        var pathsToDelete = new List<string?> { $"bookmarks/items/{Path.GetFileName(id)}.json", bm.SnapshotPath, bm.ThumbnailPath };
        foreach (var att in Models.ExtractAttachmentFilenames(bm.Note))
            pathsToDelete.Add($"attachments/{att}");

        foreach (var rel in pathsToDelete)
        {
            if (string.IsNullOrWhiteSpace(rel)) continue;
            var p = ResolvePath(rel);
            if (File.Exists(p)) File.Delete(p);
        }

        return new CommitResult(ComputeRevisionHash(), $"bookmark: permanently delete {id}", ["bookmarks/index.json"]);
    }

    public async Task<JsonObject> GetStatusAsync(CancellationToken ct = default)
    {
        var index = await GetIndexAsync(ct);
        var cols = await GetCollectionsAsync(ct);
        var cfg = await GetConfigAsync(ct);
        var active = index.Where(i => !i.Trashed).ToList();
        return new JsonObject
        {
            ["repo"] = FullName,
            ["private"] = true,
            ["storageMode"] = StorageKind,
            ["branch"] = Branch,
            ["headSha"] = ComputeRevisionHash(),
            ["counts"] = new JsonObject
            {
                ["total"] = active.Count,
                ["favorites"] = active.Count(i => i.Favorite),
                ["trashed"] = index.Count(i => i.Trashed),
                ["collections"] = cols.Count,
            },
            ["configSummary"] = new JsonObject
            {
                ["theme"] = cfg["ui"]?["theme"]?.GetValue<string>() ?? "light",
                ["viewMode"] = cfg["ui"]?["viewMode"]?.GetValue<string>() ?? "list",
            },
        };
    }
}
