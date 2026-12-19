using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tsuyu;

return await CliApp.RunAsync(args);

public static class CliApp
{
    private sealed class ParsedArgs
    {
        public List<string> Positionals { get; } = [];
        public Dictionary<string, string?> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

        public bool HasFlag(string name) => Flags.Contains(name);
        public string? Opt(string name, string? fallback = null) =>
            Options.TryGetValue(name, out var val) && val is not null ? val : fallback;
        public int OptInt(string name, int fallback) =>
            int.TryParse(Opt(name), out var n) ? n : fallback;
    }

    private static readonly HashSet<string> KnownBoolFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "create-private", "favorite", "snapshot", "auto-organize", "no-fetch",
        "trash", "include-trashed", "include-snapshot", "restore", "permanent",
        "dry-run", "check-links", "dedupe", "recursive", "apply", "overwrite", "help", "h",
    };

    private static ParsedArgs Parse(string[] rawArgs)
    {
        var p = new ParsedArgs();
        for (int i = 0; i < rawArgs.Length; i++)
        {
            var tok = rawArgs[i];
            if (tok.StartsWith("--"))
            {
                var body = tok[2..];
                var eq = body.IndexOf('=');
                if (eq > 0) p.Options[body[..eq]] = body[(eq + 1)..];
                else if (KnownBoolFlags.Contains(body)) p.Flags.Add(body);
                else if (i + 1 < rawArgs.Length && !rawArgs[i + 1].StartsWith("--")) p.Options[body] = rawArgs[++i];
                else p.Flags.Add(body);
            }
            else if (tok == "-h") p.Flags.Add("help");
            else p.Positionals.Add(tok);
        }
        return p;
    }

    private static void Out(object? data, bool asJson, string? humanText = null)
    {
        if (asJson || humanText is null)
        {
            var json = data is JsonNode node
                ? node.ToJsonString(JsonDefaults.Indented)
                : JsonSerializer.Serialize(data, JsonDefaults.Indented);
            Console.WriteLine(json);
        }
        else Console.WriteLine(humanText);
    }

    private static GitHubVaultStore OpenStore(ParsedArgs p) =>
        GitHubVaultStore.FromEnvironment(
            repo: p.Opt("repo"), token: p.Opt("token"), branch: p.Opt("branch"), apiBase: p.Opt("api-base"));

    public static async Task<int> RunAsync(string[] rawArgs)
    {
        var p = Parse(rawArgs);
        bool asJson = p.HasFlag("json");

        if (p.Positionals.Count == 0 || p.HasFlag("help"))
        {
            PrintUsage();
            return 0;
        }

        var cmd = p.Positionals[0].ToLowerInvariant();
        try
        {
            switch (cmd)
            {
                case "serve":
                {
                    var host = p.Opt("host") ?? Environment.GetEnvironmentVariable("TSUYU_HOST") ?? "0.0.0.0";
                    var envPort = int.TryParse(Environment.GetEnvironmentVariable("TSUYU_PORT"), out var ep) ? ep : 8765;
                    var port = p.OptInt("port", envPort);
                    return await WebServer.RunAsync(host, port, p.Opt("web-root"));
                }

                case "mcp":
                    return await McpServer.RunStdioAsync();

                case "pack-extension":
                {
                    var xpi = ExtensionPacker.Pack(p.Opt("root"));
                    var size = new FileInfo(xpi).Length;
                    Out(new { xpi, bytes = size }, asJson, $"OK  extension empaquetada: {xpi} ({size} bytes)");
                    return 0;
                }

                case "init":
                {
                    var token = GitHubVaultStore.ResolveGitHubToken(p.Opt("token"));
                    var apiBase = p.Opt("api-base");
                    var repoSpec = p.Opt("repo");
                    if (string.IsNullOrWhiteSpace(repoSpec) || !repoSpec.Contains('/'))
                    {
                        using var probe = new GitHubVaultStore("me", "tmp", token, apiBase: apiBase);
                        var login = (await probe.GetAuthenticatedUserAsync())["login"]?.GetValue<string>()
                                    ?? throw new TsuyuException("No se pudo detectar el usuario de GitHub; indica `--repo owner/repo`.");
                        repoSpec = string.IsNullOrWhiteSpace(repoSpec) ? $"{login}/tsuyu-vault" : $"{login}/{repoSpec}";
                    }
                    var slash = repoSpec.IndexOf('/');
                    var owner = repoSpec[..slash];
                    var name = repoSpec[(slash + 1)..];
                    using var store = new GitHubVaultStore(owner, name, token, p.Opt("branch", "main")!, apiBase);
                    var res = await store.InitVaultAsync(createIfMissing: p.HasFlag("create-private"));

                    var creds = GitHubVaultStore.LoadLocalCredentials();
                    creds.Repo = $"{owner}/{name}";
                    creds.Branch = store.Branch;
                    if (!string.IsNullOrWhiteSpace(p.Opt("token"))) creds.Token = p.Opt("token");
                    if (!string.IsNullOrWhiteSpace(apiBase)) creds.ApiBase = apiBase;
                    var credsFile = GitHubVaultStore.SaveLocalCredentials(creds);
                    res["credentialsFile"] = credsFile;

                    Out(res, asJson,
                        $"OK  vault privado: {res["repo"]} ({res["branch"]})\n" +
                        $"    creado={res["createdRepo"]} inicializado={res["initialized"]}\n" +
                        $"    credenciales={credsFile}");
                    return 0;
                }

                case "status":
                {
                    using var store = OpenStore(p);
                    var st = await store.GetStatusAsync();
                    var c = st["counts"]!.AsObject();
                    var cfg = st["configSummary"]!.AsObject();
                    var sha = st["headSha"]!.GetValue<string>();
                    Out(st, asJson,
                        $"tsuyu  {st["repo"]}  private={st["private"]}  {st["branch"]}@{sha[..Math.Min(7, sha.Length)]}\n" +
                        $"items  total={c["total"]}  unsorted={c["unsorted"]}  fav={c["favorites"]}  hl={c["highlights"]}  trash={c["trashed"]}\n" +
                        $"meta   collections={c["collections"]}  tags={c["tags"]}  theme={cfg["theme"]}  view={cfg["viewMode"]}  agent={cfg["agentMode"]}");
                    return 0;
                }

                case "config":
                {
                    using var store = OpenStore(p);
                    var action = p.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "get";
                    var cfg = await store.GetConfigAsync();
                    if (action == "get")
                    {
                        Out(Models.GetNested(cfg, p.Positionals.ElementAtOrDefault(2) ?? ""), asJson: true);
                        return 0;
                    }
                    if (action == "set" && p.Positionals.Count >= 4)
                    {
                        var key = p.Positionals[2];
                        var val = Models.ParseCliValue(p.Positionals[3]);
                        Models.SetNested(cfg, key, val);
                        var commit = await store.SaveConfigAsync(cfg, $"chore(config): set {key}");
                        Out(new { key, value = val, commit }, asJson, $"OK  {key} = {val} ({commit.CommitSha[..Math.Min(7, commit.CommitSha.Length)]})");
                        return 0;
                    }
                    throw new TsuyuException("Uso: tsuyu config get [clave] | tsuyu config set <clave> <valor>");
                }

                case "add":
                case "note":
                {
                    bool isNoteCmd = cmd == "note";
                    var url = isNoteCmd ? "" : (p.Positionals.ElementAtOrDefault(1) ?? "");
                    var titleArg = p.Opt("title") ?? (isNoteCmd ? p.Positionals.ElementAtOrDefault(1) : null);
                    var noteArg = p.Opt("note") ?? (isNoteCmd && p.Positionals.Count > 2 ? string.Join(' ', p.Positionals.Skip(2)) : null);
                    if (string.IsNullOrWhiteSpace(url) && string.IsNullOrWhiteSpace(titleArg) && string.IsNullOrWhiteSpace(noteArg))
                        throw new TsuyuException("Uso: tsuyu add <url> | tsuyu note <título> [--note \"...\"]");

                    using var store = OpenStore(p);
                    bool snap = p.HasFlag("snapshot");
                    var meta = (string.IsNullOrWhiteSpace(url) || p.HasFlag("no-fetch"))
                        ? new PageMetadata { Source = string.IsNullOrWhiteSpace(url) ? "note" : "web" }
                        : await MetadataFetcher.FetchAsync(url, snap);

                    var tags = Models.ParseTagsCsv(p.Opt("tags"));
                    if (meta.SuggestedTags.Count > 0) tags.AddRange(meta.SuggestedTags);
                    var bm = Models.MakeBookmark(
                        url,
                        title: titleArg ?? meta.Title,
                        excerpt: p.Opt("excerpt") ?? meta.Excerpt,
                        note: noteArg,
                        collectionId: p.Opt("collection") ?? "unsorted",
                        tags: tags,
                        type: p.Opt("type") ?? (isNoteCmd ? "note" : meta.Type),
                        cover: p.Opt("cover") ?? meta.Cover,
                        favicon: meta.Favicon,
                        favorite: p.HasFlag("favorite"));
                    if (!string.IsNullOrWhiteSpace(meta.Source)) bm.Source = meta.Source;

                    if (p.HasFlag("auto-organize"))
                    {
                        var cfg = await store.GetConfigAsync();
                        var cols = await store.GetCollectionsAsync();
                        var allTags = (await store.GetIndexAsync()).SelectMany(i => i.Tags).Distinct().ToList();
                        var sugg = await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg);
                        var explicitCol = p.Opt("collection");
                        var explicitType = p.Opt("type");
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
                    var commit = await store.SaveBookmarksAsync([bm], snapshots: snapshots);
                    Out(new { bookmark = bm, commit }, asJson,
                        $"OK  [{bm.Id}] ({bm.Source}/{bm.Type}) {bm.Title}  col={bm.CollectionId}  tags=[{string.Join(",", bm.Tags)}]");
                    return 0;
                }

                case "list":
                case "search":
                {
                    using var store = OpenStore(p);
                    var query = p.Positionals.Count > 1 ? string.Join(' ', p.Positionals.Skip(1)) : "";
                    var items = Models.FilterBookmarks(await store.GetIndexAsync(), query, p.Opt("collection"),
                        p.Opt("tag"), p.Opt("type"), p.HasFlag("favorite") ? true : null, p.HasFlag("include-trashed"),
                        p.HasFlag("trash"), p.Opt("sort", "created_desc")!);
                    var limit = p.OptInt("limit", 0);
                    if (limit > 0) items = items.Take(limit).ToList();
                    var text = items.Count == 0
                        ? "(sin resultados)"
                        : string.Join("\n", items.Select(i => $"{i.Id}  {(i.Favorite ? "*" : "-")}  {i.CollectionId,-10}  {i.Title} ({i.Domain}) {string.Join(' ', i.Tags.Select(t => "#" + t))}".TrimEnd()));
                    Out(items, asJson, text);
                    return 0;
                }

                case "get":
                {
                    var id = p.Positionals.ElementAtOrDefault(1) ?? throw new TsuyuException("Uso: tsuyu get <id>");
                    using var store = OpenStore(p);
                    var bm = await store.GetBookmarkAsync(id) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");
                    var node = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented)!.AsObject();
                    if (p.HasFlag("include-snapshot") && !string.IsNullOrWhiteSpace(bm.SnapshotPath))
                        node["snapshotMarkdown"] = await store.GetSnapshotAsync(id);
                    Out(node, asJson: true);
                    return 0;
                }

                case "update":
                {
                    var id = p.Positionals.ElementAtOrDefault(1) ?? throw new TsuyuException("Uso: tsuyu update <id> [opciones]");
                    using var store = OpenStore(p);
                    var bm = await store.GetBookmarkAsync(id) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");
                    if (p.Opt("title") is string t) bm.Title = t;
                    if (p.Opt("excerpt") is string ex) bm.Excerpt = ex;
                    if (p.Opt("note") is string n) bm.Note = n;
                    if (p.Opt("collection") is string c) bm.CollectionId = c;
                    if (p.Opt("type") is string ty) bm.Type = ty;
                    if (p.Opt("tags") is string tg) bm.Tags = Models.ParseTagsCsv(tg);
                    if (p.Opt("add-tags") is string atg) bm.Tags = Models.NormalizeTags(bm.Tags.Concat(Models.ParseTagsCsv(atg)));
                    if (p.Opt("favorite") is string fav) bm.Favorite = fav.ToLowerInvariant() is "true" or "1" or "yes";
                    if (p.HasFlag("restore")) bm.Trashed = false;
                    var commit = await store.SaveBookmarksAsync([bm], message: $"bookmark: update {bm.Id}");
                    Out(new { bookmark = bm, commit }, asJson, $"OK  actualizado {bm.Id}");
                    return 0;
                }

                case "delete":
                {
                    var id = p.Positionals.ElementAtOrDefault(1) ?? throw new TsuyuException("Uso: tsuyu delete <id> [--permanent]");
                    using var store = OpenStore(p);
                    bool perm = p.HasFlag("permanent");
                    var commit = await store.DeleteBookmarkAsync(id, perm);
                    Out(new { id, permanent = perm, commit }, asJson, $"OK  {id} {(perm ? "eliminado" : "en papelera")}");
                    return 0;
                }

                case "highlight":
                {
                    var id = p.Positionals.ElementAtOrDefault(1) ?? throw new TsuyuException("Uso: tsuyu highlight <id> <texto>");
                    var text = p.Positionals.ElementAtOrDefault(2) ?? throw new TsuyuException("Falta el texto del highlight");
                    using var store = OpenStore(p);
                    var bm = await store.GetBookmarkAsync(id) ?? throw new TsuyuException($"Bookmark no encontrado: {id}");
                    var hl = new BookmarkHighlight { Text = text, Note = p.Opt("note", "")!, Color = p.Opt("color", "#f4d35e")! };
                    bm.Highlights.Add(hl);
                    var commit = await store.SaveBookmarksAsync([bm], message: $"highlight: add to {bm.Id}");
                    Out(new { highlight = hl, commit }, asJson, $"OK  highlight añadido a {bm.Id}");
                    return 0;
                }

                case "collections":
                {
                    using var store = OpenStore(p);
                    var sub = p.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "list";
                    var cols = await store.GetCollectionsAsync();
                    if (sub == "list")
                    {
                        Out(cols, asJson, string.Join("\n", cols.Select(c => $"{c.Icon,-4}  {c.Id,-12}  {c.Title}")));
                        return 0;
                    }
                    if (sub == "create")
                    {
                        var title = p.Positionals.ElementAtOrDefault(2) ?? throw new TsuyuException("Falta el título");
                        var cid = p.Opt("id") ?? Regex.Replace(title.ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
                        if (string.IsNullOrEmpty(cid)) cid = Models.GenerateId("col");
                        if (cols.Any(c => c.Id == cid)) throw new TsuyuException($"Ya existe la colección '{cid}'");
                        var col = new CollectionItem
                        {
                            Id = cid,
                            Title = title,
                            ParentId = p.Opt("parent"),
                            Icon = p.Opt("icon", "ARC")!,
                            Pill = p.Opt("pill", "teal")!,
                            Description = p.Opt("description", "")!,
                        };
                        cols.Add(col);
                        var commit = await store.SaveCollectionsAsync(cols, $"collection: create {cid}");
                        Out(new { collection = col, commit }, asJson, $"OK  colección creada: {col.Id} ({col.Title})");
                        return 0;
                    }
                    if (sub == "delete")
                    {
                        var cid = p.Positionals.ElementAtOrDefault(2) ?? throw new TsuyuException("Falta el id");
                        var next = cols.Where(c => c.Id != cid).ToList();
                        if (next.Count == cols.Count) throw new TsuyuException($"Colección no encontrada: {cid}");
                        var commit = await store.SaveCollectionsAsync(next, $"collection: delete {cid}");
                        Out(new { deleted = cid, commit }, asJson, $"OK  eliminada: {cid}");
                        return 0;
                    }
                    throw new TsuyuException("Uso: tsuyu collections list|create|delete");
                }

                case "tags":
                {
                    using var store = OpenStore(p);
                    var sub = p.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "list";
                    var index = (await store.GetIndexAsync()).Where(i => !i.Trashed).ToList();
                    if (sub == "list")
                    {
                        var ranked = index.SelectMany(i => i.Tags).GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
                            .Select(g => new { tag = g.Key, count = g.Count() }).OrderByDescending(x => x.count).ThenBy(x => x.tag).ToList();
                        Out(ranked, asJson, ranked.Count == 0 ? "(sin etiquetas)" : string.Join("\n", ranked.Select(r => $"#{r.tag,-18} {r.count}")));
                        return 0;
                    }
                    if (sub == "rename" && p.Positionals.Count >= 4)
                    {
                        var oldTag = p.Positionals[2].TrimStart('#').ToLowerInvariant();
                        var newTag = p.Positionals[3].TrimStart('#').ToLowerInvariant();
                        var changed = new List<Bookmark>();
                        foreach (var it in index.Where(i => i.Tags.Contains(oldTag, StringComparer.OrdinalIgnoreCase)))
                        {
                            var bm = await store.GetBookmarkAsync(it.Id);
                            if (bm is not null)
                            {
                                bm.Tags = Models.NormalizeTags(bm.Tags.Select(t => t.Equals(oldTag, StringComparison.OrdinalIgnoreCase) ? newTag : t));
                                changed.Add(bm);
                            }
                        }
                        var commit = changed.Count > 0 ? await store.SaveBookmarksAsync(changed, message: $"tags: rename #{oldTag} -> #{newTag}") : null;
                        Out(new { renamed = changed.Count, commit }, asJson, $"OK  #{oldTag} -> #{newTag} ({changed.Count})");
                        return 0;
                    }
                    throw new TsuyuException("Uso: tsuyu tags list | tsuyu tags rename <vieja> <nueva>");
                }

                case "import":
                {
                    var target = p.Positionals.ElementAtOrDefault(1) ?? throw new TsuyuException("Uso: tsuyu import <archivo|carpeta> [--recursive] [--auto-organize] [--dry-run]");
                    bool dryRun = p.HasFlag("dry-run");
                    bool autoOrg = p.HasFlag("auto-organize");

                    List<Bookmark> bms;
                    string fmtLabel;
                    HashSet<string>? knownCols = null;
                    GitHubVaultStore? store = dryRun ? null : OpenStore(p);
                    try
                    {
                        if (store is not null)
                            knownCols = (await store.GetCollectionsAsync()).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

                        if (Directory.Exists(target))
                        {
                            fmtLabel = "Directory";
                            var items = await UniversalImporter.ImportFromDirectoryAsync(target, recursive: p.HasFlag("recursive"));
                            bms = items.Select(i => Models.FromImportedItem(i, knownCols)).ToList();
                        }
                        else if (File.Exists(target))
                        {
                            var content = await File.ReadAllTextAsync(target);
                            var ext = Path.GetExtension(target).ToLowerInvariant();
                            if (ext == ".csv")
                            {
                                fmtLabel = "RaindropCsv";
                                bms = Models.ParseRaindropCsv(content);
                            }
                            else
                            {
                                var fmt = UniversalImporter.DetectFormat(Path.GetFileName(target), content);
                                if (fmt == ImportFormat.Unknown)
                                    throw new TsuyuException("Formato no reconocido. Soportados: .csv (Raindrop), .html (navegador), JSON de Instagram/TikTok/X/Tsuyu, .txt TikTok, .md notas o carpeta.");
                                fmtLabel = fmt.ToString();
                                var items = UniversalImporter.ParseAuto(Path.GetFileName(target), content);
                                bms = items.Select(i => Models.FromImportedItem(i, knownCols)).ToList();
                            }
                        }
                        else
                        {
                            throw new TsuyuException($"Ruta no encontrada: {target}");
                        }

                        if (autoOrg && store is not null && bms.Count > 0)
                        {
                            var cfg = await store.GetConfigAsync();
                            var cols = await store.GetCollectionsAsync();
                            var allTags = (await store.GetIndexAsync()).SelectMany(i => i.Tags).Distinct().ToList();
                            foreach (var bm in bms)
                            {
                                var sugg = await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg);
                                AgentEngine.ApplyOrganize(bm, sugg);
                            }
                        }

                        if (dryRun)
                        {
                            Out(new { format = fmtLabel, count = bms.Count, dryRun = true, preview = bms.Take(25) }, asJson,
                                $"DRY-RUN  formato={fmtLabel}  detectados={bms.Count}");
                            return 0;
                        }

                        var commit = bms.Count > 0
                            ? await store!.SaveBookmarksAsync(bms, message: $"import({fmtLabel}): {bms.Count} items from {Path.GetFileName(target)}")
                            : null;
                        Out(new { imported = bms.Count, format = fmtLabel, commit }, asJson, $"OK  importados {bms.Count} elementos ({fmtLabel})");
                        return 0;
                    }
                    finally
                    {
                        store?.Dispose();
                    }
                }

                case "files":
                {
                    var sub = p.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "";
                    var target = p.Positionals.ElementAtOrDefault(2) ?? throw new TsuyuException("Uso: tsuyu files classify <archivo|carpeta> [--recursive] | tsuyu files organize <carpeta> [--recursive] [--apply] [--overwrite]");
                    if (sub == "classify")
                    {
                        if (File.Exists(target))
                        {
                            var res = await FileClassifier.ClassifyAsync(target);
                            Out(res, asJson, $"{res.FileName}  label={res.Label}  group={res.Group}  type={res.TsuyuType}  col={res.SuggestedCollection}  engine={res.Engine}");
                            return 0;
                        }
                        if (Directory.Exists(target))
                        {
                            var opt = p.HasFlag("recursive") ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                            var files = Directory.EnumerateFiles(target, "*", opt).OrderBy(x => x, StringComparer.Ordinal).ToList();
                            var results = await FileClassifier.ClassifyBatchAsync(files);
                            Out(results, asJson, string.Join("\n", results.Select(r => $"{r.Label,-14} {r.TsuyuType,-10} {r.SuggestedCollection,-10} {r.FileName}")));
                            return 0;
                        }
                        throw new TsuyuException($"Ruta no encontrada: {target}");
                    }
                    if (sub == "organize")
                    {
                        if (!Directory.Exists(target)) throw new TsuyuException($"Carpeta no encontrada: {target}");
                        var plan = FileClassifier.OrganizeDirectoryPlan(target, recursive: p.HasFlag("recursive"));
                        if (p.HasFlag("apply"))
                        {
                            var applied = FileClassifier.ApplyDirectoryOrganization(plan, overwrite: p.HasFlag("overwrite"));
                            Out(applied, asJson, $"OK  movidos={applied.MovedCount}  omitidos={applied.SkippedCount}  errores={applied.Errors.Count}");
                            return 0;
                        }
                        var lines = plan.Entries.Select(e => $"{e.Classification.Label,-12} {Path.GetFileName(e.SourcePath)} -> {e.Subfolder}/{Path.GetFileName(e.TargetPath)}");
                        Out(plan, asJson, $"PLAN (dry-run, usa --apply para mover)  total={plan.Entries.Count}\n" + string.Join("\n", lines));
                        return 0;
                    }
                    throw new TsuyuException("Uso: tsuyu files classify|organize <ruta> [--recursive] [--apply]");
                }

                case "export":
                {
                    using var store = OpenStore(p);
                    var fmt = p.Opt("format", "json")!.ToLowerInvariant();
                    var index = await store.GetIndexAsync();
                    var cols = await store.GetCollectionsAsync();
                    var output = fmt switch
                    {
                        "html" => Models.ExportNetscapeHtml(index, cols),
                        "markdown" or "md" => Models.ExportMarkdown(index, cols),
                        _ => JsonSerializer.Serialize(new { collections = cols, items = index }, JsonDefaults.Indented),
                    };
                    if (p.Opt("output") is string outFile) { await File.WriteAllTextAsync(outFile, output); Console.WriteLine($"OK  {outFile}"); }
                    else Console.WriteLine(output);
                    return 0;
                }

                case "agent":
                {
                    using var store = OpenStore(p);
                    var sub = p.Positionals.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "";
                    switch (sub)
                    {
                        case "triage":
                        {
                            var res = await AgentEngine.TriageUnsortedAsync(store, p.HasFlag("dry-run"), p.OptInt("limit", 50));
                            Out(res, asJson, $"triage  scanned={res["scanned"]}  changed={res["changed"]}  dryRun={res["dryRun"]}");
                            return 0;
                        }
                        case "audit":
                        {
                            var res = await AgentEngine.AuditVaultAsync(store, p.HasFlag("check-links"), p.HasFlag("dedupe"));
                            Out(res, asJson, $"audit   active={res["totalActive"]}  dup={(res["duplicates"] as JsonArray)?.Count}  untagged={res["untaggedCount"]}  unsorted={res["unsortedCount"]}");
                            return 0;
                        }
                        case "digest":
                        {
                            var res = await AgentEngine.GenerateDigestAsync(store, p.OptInt("days", 7));
                            Out(res, asJson, res["markdown"]?.GetValue<string>());
                            return 0;
                        }
                        case "ask":
                        {
                            var q = p.Positionals.Count > 2 ? string.Join(' ', p.Positionals.Skip(2)) : throw new TsuyuException("Uso: tsuyu agent ask <pregunta>");
                            var res = await AgentEngine.AskVaultAsync(store, q, p.OptInt("limit", 8));
                            var lines = new List<string> { $"ask  matches={res["matchCount"]}" };
                            foreach (var m in (res["matches"] as JsonArray) ?? []) lines.Add($"  [{m?["score"]}] {m?["title"]} ({m?["url"]})");
                            Out(res, asJson, string.Join("\n", lines));
                            return 0;
                        }
                        case "rules":
                        {
                            var ract = p.Positionals.ElementAtOrDefault(2)?.ToLowerInvariant() ?? "list";
                            var cfg = await store.GetConfigAsync();
                            var rules = cfg["agent"]?["rules"] as JsonArray ?? [];
                            if (ract == "list") { Out(rules, asJson: true); return 0; }
                            if (ract == "add")
                            {
                                var name = p.Positionals.ElementAtOrDefault(3) ?? throw new TsuyuException("Falta nombre de regla");
                                var match = new JsonObject();
                                if (p.Opt("domain") is string d) match["domainContains"] = d;
                                if (p.Opt("text") is string t) match["textContains"] = t;
                                var actions = new JsonObject();
                                if (p.Opt("collection") is string c) actions["collectionId"] = c;
                                if (p.Opt("type") is string ty) actions["type"] = ty;
                                if (p.Opt("tags") is string tg) actions["addTags"] = new JsonArray(Models.ParseTagsCsv(tg).Select(x => JsonValue.Create(x)).ToArray());
                                var rule = new JsonObject { ["id"] = Models.GenerateId("rule"), ["name"] = name, ["enabled"] = true, ["match"] = match, ["actions"] = actions };
                                rules.Add(rule);
                                var commit = await store.SaveConfigAsync(cfg, $"agent(rules): add {name}");
                                Out(new { rule, commit }, asJson, $"OK  regla añadida: {name}");
                                return 0;
                            }
                            throw new TsuyuException("Uso: tsuyu agent rules list | add <nombre> [--domain ...] [--collection ...] [--tags ...]");
                        }
                        default:
                            throw new TsuyuException("Uso: tsuyu agent triage|audit|digest|ask|rules");
                    }
                }

                default:
                    throw new TsuyuException($"Comando desconocido: {cmd}. Usa `tsuyu --help`.");
            }
        }
        catch (TsuyuException ex)
        {
            if (asJson) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = ex.Message }));
            else Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            tsuyu (.NET 10) — Archivo de marcadores respaldado en repositorio privado de GitHub

            Uso: tsuyu <comando> [argumentos] [--repo owner/repo] [--token PAT] [--json]

            Comandos:
              serve [--host 0.0.0.0] [--port 8765]   Inicia el servidor web + API REST para Docker/DNS
              mcp                                    Servidor MCP (stdio JSON-RPC 2.0)
              pack-extension                         Empaqueta dist/tsuyu-firefox-*.xpi
              init [--repo o/r] [--create-private]   Conecta o crea el repo privado e inicializa .tsuyu/
              status                                 Estado del vault privado
              config get [clave] | set <k> <v>       Lee/edita .tsuyu/config.json en GitHub
              add <url> [--auto-organize] [--snapshot] Guarda un marcador en GitHub
              note <título> [--note "..."] [--tags]  Guarda una nota pura (sin URL) en GitHub
              search [query] [--collection] [--tag]  Busca (soporta source:instagram, file:pdf, #tag)
              get|update|delete|highlight            Gestiona marcadores y destacados
              collections list|create|delete         Gestiona colecciones en GitHub
              tags list|rename                       Gestiona etiquetas
              import <file|dir> [--dry-run]          Importa (HTML, IG, TikTok, X, CSV, MD, carpetas)
              files classify|organize <ruta>         Clasifica/ordena ficheros por tipología (Magika)
              export --format json|html|md           Exporta el vault
              agent triage|audit|digest|ask|rules    Flujos agénticos sobre el vault
            """);
    }
}
