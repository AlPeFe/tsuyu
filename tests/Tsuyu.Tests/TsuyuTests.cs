using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Tsuyu.Tests;

internal sealed class MockGitHubServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private readonly Dictionary<string, JsonObject> _repos = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> _blobs = [];
    private readonly Dictionary<string, Dictionary<string, string>> _trees = [];
    private readonly Dictionary<string, JsonObject> _commits = [];
    private readonly Dictionary<string, string> _refs = new(StringComparer.OrdinalIgnoreCase);

    public string BaseUrl { get; }

    public MockGitHubServer()
    {
        int port = FindFreePort();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add($"{BaseUrl}/");
        _listener.Start();
        _loop = Task.Run(() => ServeLoopAsync(_cts.Token));
    }

    public static int FindFreePort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private static string Sha(string seed) =>
        Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(seed)));

    public JsonObject CreateRepo(string owner, string name, bool isPrivate)
    {
        var full = $"{owner}/{name}";
        var meta = new JsonObject
        {
            ["id"] = _repos.Count + 1,
            ["name"] = name,
            ["full_name"] = full,
            ["private"] = isPrivate,
            ["default_branch"] = "main",
        };
        _repos[full] = meta;
        var treeSha = Sha($"init-tree-{full}");
        _trees[treeSha] = [];
        var commitSha = Sha($"init-commit-{full}");
        _commits[commitSha] = new JsonObject
        {
            ["sha"] = commitSha,
            ["tree"] = new JsonObject { ["sha"] = treeSha },
            ["parents"] = new JsonArray(),
            ["message"] = "init",
        };
        _refs[$"{full}:main"] = commitSha;
        return meta;
    }

    private Dictionary<string, string> CurrentFiles(string full, string branch = "main")
    {
        var head = _refs[$"{full}:{branch}"];
        var treeSha = _commits[head]["tree"]!["sha"]!.GetValue<string>();
        return _trees[treeSha];
    }

    private async Task ServeLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().WaitAsync(ct); }
            catch { break; }
            try { await HandleAsync(ctx); }
            catch (Exception ex) { await WriteJsonAsync(ctx.Response, 500, new JsonObject { ["message"] = ex.Message }); }
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var path = req.Url!.AbsolutePath;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string bodyText = "";
        if (req.HasEntityBody)
        {
            using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
            bodyText = await sr.ReadToEndAsync();
        }
        var body = string.IsNullOrWhiteSpace(bodyText) ? new JsonObject() : JsonNode.Parse(bodyText)!.AsObject();

        if (req.HttpMethod == "GET")
        {
            if (path == "/user") { await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["login"] = "tester" }); return; }
            if (parts.Length >= 3 && parts[0] == "repos")
            {
                var full = $"{parts[1]}/{parts[2]}";
                if (!_repos.TryGetValue(full, out var meta)) { await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["message"] = "Not Found" }); return; }
                if (parts.Length == 3) { await WriteJsonAsync(ctx.Response, 200, meta); return; }
                if (parts[3] == "contents")
                {
                    var fpath = string.Join("/", parts.Skip(4).Select(Uri.UnescapeDataString));
                    if (!CurrentFiles(full).TryGetValue(fpath, out var bsha)) { await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["message"] = "Not Found" }); return; }
                    var accept = req.Headers["Accept"] ?? "";
                    if (accept.Contains("application/vnd.github.raw", StringComparison.OrdinalIgnoreCase))
                    {
                        var rawBytes = _blobs[bsha];
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/vnd.github.raw";
                        ctx.Response.Headers["ETag"] = $"\"{bsha}\"";
                        ctx.Response.ContentLength64 = rawBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(rawBytes);
                        ctx.Response.Close();
                        return;
                    }
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject
                    {
                        ["path"] = fpath,
                        ["sha"] = bsha,
                        ["content"] = Convert.ToBase64String(_blobs[bsha]),
                        ["encoding"] = "base64",
                    });
                    return;
                }
                if (parts.Length >= 7 && parts[3] == "git" && parts[4] == "ref" && parts[5] == "heads")
                {
                    var branch = parts[6];
                    if (!_refs.TryGetValue($"{full}:{branch}", out var sha)) { await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["message"] = "Ref not found" }); return; }
                    await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ref"] = $"refs/heads/{branch}", ["object"] = new JsonObject { ["sha"] = sha } });
                    return;
                }
                if (parts.Length >= 6 && parts[3] == "git" && parts[4] == "commits") { await WriteJsonAsync(ctx.Response, 200, _commits[parts[5]]); return; }
            }
        }
        else if (req.HttpMethod == "POST")
        {
            if (path == "/user/repos")
            {
                await WriteJsonAsync(ctx.Response, 201, CreateRepo("tester", body["name"]!.GetValue<string>(), body["private"]?.GetValue<bool>() ?? false));
                return;
            }
            if (parts.Length >= 5 && parts[0] == "repos" && parts[3] == "git")
            {
                if (parts[4] == "blobs")
                {
                    var content = body["content"]!.GetValue<string>();
                    var enc = body["encoding"]?.GetValue<string>() ?? "utf-8";
                    var rawBytes = enc == "base64" ? Convert.FromBase64String(content) : Encoding.UTF8.GetBytes(content);
                    var sha = Sha($"blob:{_blobs.Count}:{content}");
                    _blobs[sha] = rawBytes;
                    await WriteJsonAsync(ctx.Response, 201, new JsonObject { ["sha"] = sha });
                    return;
                }
                if (parts[4] == "trees")
                {
                    var baseSha = body["base_tree"]?.GetValue<string>() ?? "";
                    var next = _trees.TryGetValue(baseSha, out var existing) ? new Dictionary<string, string>(existing) : [];
                    foreach (var entryNode in body["tree"]!.AsArray())
                    {
                        var entry = entryNode!.AsObject();
                        var p = entry["path"]!.GetValue<string>();
                        if (entry["content"] is JsonValue cv && cv.TryGetValue<string>(out var inlineText))
                        {
                            var bsha = Sha($"inline:{_blobs.Count}:{p}:{inlineText}");
                            _blobs[bsha] = Encoding.UTF8.GetBytes(inlineText);
                            next[p] = bsha;
                        }
                        else
                        {
                            var s = entry["sha"]?.GetValue<string>();
                            if (s is null) next.Remove(p); else next[p] = s;
                        }
                    }
                    var tsha = Sha($"tree:{_trees.Count}:{string.Join(';', next.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"))}");
                    _trees[tsha] = next;
                    await WriteJsonAsync(ctx.Response, 201, new JsonObject { ["sha"] = tsha });
                    return;
                }
                if (parts[4] == "commits")
                {
                    var treeSha = body["tree"]!.GetValue<string>();
                    var msg = body["message"]!.GetValue<string>();
                    var csha = Sha($"commit:{_commits.Count}:{treeSha}:{msg}");
                    _commits[csha] = new JsonObject { ["sha"] = csha, ["tree"] = new JsonObject { ["sha"] = treeSha }, ["parents"] = body["parents"]?.DeepClone() ?? new JsonArray(), ["message"] = msg };
                    await WriteJsonAsync(ctx.Response, 201, new JsonObject { ["sha"] = csha });
                    return;
                }
            }
        }
        else if (req.HttpMethod == "PATCH")
        {
            if (parts.Length >= 7 && parts[0] == "repos" && parts[3] == "git" && parts[4] == "refs" && parts[5] == "heads")
            {
                _refs[$"{parts[1]}/{parts[2]}:{parts[6]}"] = body["sha"]!.GetValue<string>();
                await WriteJsonAsync(ctx.Response, 200, new JsonObject { ["ref"] = $"refs/heads/{parts[6]}", ["object"] = new JsonObject { ["sha"] = body["sha"]!.GetValue<string>() } });
                return;
            }
        }

        await WriteJsonAsync(ctx.Response, 404, new JsonObject { ["message"] = $"Unhandled {req.HttpMethod} {path}" });
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int status, JsonNode node)
    {
        var bytes = Encoding.UTF8.GetBytes(node.ToJsonString(JsonDefaults.Compact));
        resp.StatusCode = status;
        resp.ContentType = "application/json";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes);
        resp.Close();
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        _listener.Close();
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}

public sealed class TsuyuTests
{
    [Fact]
    public async Task PublicRepo_IsRejectedByPrivacyEnforcement()
    {
        await using var gh = new MockGitHubServer();
        gh.CreateRepo("tester", "public-bookmarks", isPrivate: false);
        using var store = new GitHubVaultStore("tester", "public-bookmarks", "tok", apiBase: gh.BaseUrl);
        await Assert.ThrowsAsync<PrivacyException>(() => store.InitVaultAsync());
    }

    [Fact]
    public async Task PrivateRepo_FullLifecycle_Config_Snapshots_AgentTriage_Audit_Digest_Ask()
    {
        await using var gh = new MockGitHubServer();
        using var store = new GitHubVaultStore("tester", "tsuyu-vault", "tok", apiBase: gh.BaseUrl);

        var init = await store.InitVaultAsync(createIfMissing: true);
        Assert.True(init["createdRepo"]!.GetValue<bool>());
        Assert.True(init["private"]!.GetValue<bool>());

        var cfg = await store.GetConfigAsync();
        Assert.Equal("light", cfg["ui"]!["theme"]!.GetValue<string>());
        Models.SetNested(cfg, "ui.theme", JsonValue.Create("dark"));
        await store.SaveConfigAsync(cfg);
        Assert.Equal("dark", (await store.GetConfigAsync())["ui"]!["theme"]!.GetValue<string>());

        var bm1 = Models.MakeBookmark("https://github.com/modelcontextprotocol/servers?utm_source=test",
            title: "MCP Reference Servers", excerpt: "Model Context Protocol servers for AI agents");
        var bm2 = Models.MakeBookmark("https://arxiv.org/abs/2308.11432",
            title: "Survey on LLM Autonomous Agents", excerpt: "Autonomous agent paper");
        var bmDup = Models.MakeBookmark("https://github.com/modelcontextprotocol/servers/", title: "MCP Duplicate");
        bm1.SnapshotPath = $"snapshots/{bm1.Id}.md";

        await store.SaveBookmarksAsync([bm1, bm2, bmDup], snapshots: new Dictionary<string, string> { [bm1.Id] = "# MCP\nBody" });

        Assert.Contains("Body", await store.GetSnapshotAsync(bm1.Id));

        var triage = await AgentEngine.TriageUnsortedAsync(store);
        Assert.Equal(3, triage["scanned"]!.GetValue<int>());
        Assert.Equal("dev", (await store.GetBookmarkAsync(bm1.Id))!.CollectionId);
        Assert.Equal("reading", (await store.GetBookmarkAsync(bm2.Id))!.CollectionId);

        var audit = await AgentEngine.AuditVaultAsync(store, dedupe: true);
        Assert.Single(audit["dedupedIds"]!.AsArray());

        var hits = Models.FilterBookmarks(await store.GetIndexAsync(), query: "#github domain:github.com");
        Assert.Single(hits);

        var digest = await AgentEngine.GenerateDigestAsync(store, days: 7);
        Assert.Contains("# tsuyu digest", digest["markdown"]!.GetValue<string>());

        var ask = await AgentEngine.AskVaultAsync(store, "autonomous agents paper");
        Assert.True(ask["matchCount"]!.GetValue<int>() >= 1);
    }

    [Fact]
    public async Task DnsRestApi_BearerAuth_Cors_And_FirefoxCaptureFlow()
    {
        await using var gh = new MockGitHubServer();
        using (var initStore = new GitHubVaultStore("tester", "dns-vault", "tok", apiBase: gh.BaseUrl))
            await initStore.InitVaultAsync(createIfMissing: true);

        int port = MockGitHubServer.FindFreePort();
        var root = WebServer.LocateProjectRoot();
        await using var app = WebServer.BuildApp(
            webRoot: Path.Combine(root, "web"),
            host: "127.0.0.1",
            port: port,
            storeFactory: () => new GitHubVaultStore("tester", "dns-vault", "tok", apiBase: gh.BaseUrl),
            apiKeyOverride: "secret-dns-key");

        await app.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // Public health endpoint works without key
            var health = await http.GetAsync("/api/health");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            var hJson = JsonNode.Parse(await health.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(hJson["authRequired"]!.GetValue<bool>());
            Assert.Equal("tsuyu", hJson["service"]!.GetValue<string>());

            // Protected endpoint rejects missing Bearer token
            var unauth = await http.GetAsync("/api/state");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // With Bearer token + Firefox extension Origin (like Firefox extension over DNS)
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret-dns-key");
            http.DefaultRequestHeaders.Add("Origin", "moz-extension://tsuyu-test-ext");
            var stateResp = await http.GetAsync("/api/state");
            Assert.Equal(HttpStatusCode.OK, stateResp.StatusCode);
            Assert.True(stateResp.Headers.Contains("Access-Control-Allow-Origin"));

            // Simulate Firefox Extension saving a bookmark with highlight, real mini-capture thumbnail & auto-organize
            var fakeJpeg = new byte[256];
            fakeJpeg[0] = 0xFF; fakeJpeg[1] = 0xD8; fakeJpeg[2] = 0xFF;
            var thumbDataUrl = "data:image/jpeg;base64," + Convert.ToBase64String(fakeJpeg);

            var postResp = await http.PostAsync("/api/bookmarks", new StringContent(JsonSerializer.Serialize(new
            {
                url = "https://github.com/AlPeFe/brand",
                title = "AlPeFe Brand Specification",
                highlightText = "Putty Stone #d9dad3 and Anodized Charcoal #141513",
                thumbnailBase64 = thumbDataUrl,
                autoOrganize = true,
                source = "firefox",
            }), Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
            var created = JsonNode.Parse(await postResp.Content.ReadAsStringAsync())!.AsObject();
            var bmId = created["bookmark"]!["id"]!.GetValue<string>();
            Assert.Equal("dev", created["bookmark"]!["collectionId"]!.GetValue<string>());
            Assert.Equal($"thumbnails/{bmId}.jpg", created["bookmark"]!["thumbnailPath"]!.GetValue<string>());
            Assert.Single(created["bookmark"]!["highlights"]!.AsArray());

            // Verify serving the binary thumbnail via ?key= (as <img src="..."> does in browsers)
            using var imgClient = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            var thumbResp = await imgClient.GetAsync($"/api/thumbnails/{bmId}?key=secret-dns-key");
            Assert.Equal(HttpStatusCode.OK, thumbResp.StatusCode);
            Assert.Equal("image/jpeg", thumbResp.Content.Headers.ContentType?.MediaType);
            Assert.Equal(fakeJpeg, await thumbResp.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task CliAndMcpServer_WorkEndToEnd()
    {
        await using var gh = new MockGitHubServer();
        var tmpHome = Path.Combine(Path.GetTempPath(), "tsuyu-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpHome);

        var prevHome = Environment.GetEnvironmentVariable("TSUYU_HOME");
        var prevBase = Environment.GetEnvironmentVariable("TSUYU_API_BASE");
        var prevTok = Environment.GetEnvironmentVariable("TSUYU_GITHUB_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("TSUYU_HOME", tmpHome);
            Environment.SetEnvironmentVariable("TSUYU_API_BASE", gh.BaseUrl);
            Environment.SetEnvironmentVariable("TSUYU_GITHUB_TOKEN", "test-tok");

            Assert.Equal(0, await CliApp.RunAsync(["init", "--repo", "tester/cli-vault", "--create-private", "--json"]));
            Assert.Equal(0, await CliApp.RunAsync(["config", "set", "ui.theme", "dark", "--json"]));
            Assert.Equal(0, await CliApp.RunAsync([
                "add", "https://github.com/AlPeFe/brand",
                "--title", "AlPeFe Brand",
                "--auto-organize", "--no-fetch", "--json"
            ]));

            using var store = new GitHubVaultStore("tester", "cli-vault", "test-tok", apiBase: gh.BaseUrl);
            var initRpc = await McpServer.HandleRpcAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "initialize" }, store);
            Assert.Equal("tsuyu-mcp", initRpc!["result"]!["serverInfo"]!["name"]!.GetValue<string>());

            var searchRpc = await McpServer.HandleRpcAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 2,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "tsuyu_search",
                    ["arguments"] = new JsonObject { ["query"] = "#github" },
                },
            }, store);
            Assert.False(searchRpc!["result"]!["isError"]!.GetValue<bool>());
            var payload = JsonNode.Parse(searchRpc["result"]!["content"]![0]!["text"]!.GetValue<string>())!.AsArray();
            Assert.Single(payload);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TSUYU_HOME", prevHome);
            Environment.SetEnvironmentVariable("TSUYU_API_BASE", prevBase);
            Environment.SetEnvironmentVariable("TSUYU_GITHUB_TOKEN", prevTok);
            try { Directory.Delete(tmpHome, recursive: true); } catch { }
        }
    }

    [Fact]
    public void BrandCompliance_Dockerfile_ExtensionPacker_And_SkillIntegrity()
    {
        var root = WebServer.LocateProjectRoot();

        // 1. AlPeFe/brand check: web/styles.css must contain ZERO hardcoded hex colors (all colors via tokens.css)
        var stylesCss = File.ReadAllText(Path.Combine(root, "web", "styles.css"));
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", stylesCss);
        Assert.True(File.Exists(Path.Combine(root, "web", "assets", "fonts", "ark-pixel-12px-latin.woff2")));
        Assert.True(File.Exists(Path.Combine(root, "web", "assets", "fonts", "OpenMono-Regular.woff2")));

        // 2. Dockerfile & docker-compose.yml exist
        Assert.True(File.Exists(Path.Combine(root, "Dockerfile")));
        Assert.True(File.Exists(Path.Combine(root, "docker-compose.yml")));

        // 3. Firefox extension XPI builds cleanly with DNS api-client & Matrix 3x3 icon
        var xpiPath = ExtensionPacker.Pack(root);
        Assert.True(File.Exists(xpiPath));
        using (var zip = ZipFile.OpenRead(xpiPath))
        {
            var entries = zip.Entries.Select(e => e.FullName).ToHashSet();
            Assert.Contains("manifest.json", entries);
            Assert.Contains("lib/api-client.js", entries);
            Assert.Contains("lib/brand.css", entries);
            Assert.Contains("icons/matrix-3x3.svg", entries);
            Assert.Contains("popup/popup.js", entries);
            Assert.Contains("sidebar/sidebar.js", entries);
            Assert.Contains("options/options.js", entries);
        }

        // 4. Skill SKILL.md frontmatter
        var skill = File.ReadAllText(Path.Combine(root, "skill", "tsuyu", "SKILL.md"));
        Assert.StartsWith("---\nname: tsuyu\n", skill);
    }

    [Fact]
    public async Task GitHubVaultStore_ReadsLargeRawAttachmentAndChecksHeadSha()
    {
        await using var gh = new MockGitHubServer();
        gh.CreateRepo("tester", "raw-vault", isPrivate: true);
        using var store = new GitHubVaultStore("tester", "raw-vault", "tok", apiBase: gh.BaseUrl);
        await store.InitVaultAsync();

        var head1 = await store.TryGetHeadShaAsync();
        Assert.False(string.IsNullOrEmpty(head1));

        // 1.5 MB binary attachment exceeds the legacy 1 MB JSON-base64 Contents API cap
        var bigPayload = new byte[1_500_000];
        Random.Shared.NextBytes(bigPayload);
        await store.SaveAttachmentAsync("big-photo.jpg", bigPayload);

        var head2 = await store.TryGetHeadShaAsync();
        Assert.NotEqual(head1, head2);

        var downloaded = await store.GetAttachmentAsync("big-photo.jpg");
        Assert.NotNull(downloaded);
        Assert.Equal(bigPayload.Length, downloaded!.Length);
        Assert.Equal(bigPayload[0], downloaded[0]);
        Assert.Equal(bigPayload[^1], downloaded[^1]);
    }

    [Fact]
    public void ParseRaindropCsvWithCollections_CreatesNestedCollectionsAndHighlights()
    {
        var csv = """
id,title,note,excerpt,url,folder,tags,created,cover,highlights,favorite
1,"LiveKit",,"AI agents",https://livekit.com/,Unsorted,,2026-11-27T07:09:27.847Z,https://livekit.com/og.png,,false
2,"Dribbble",,"Design",https://dribbble.com/search/app,Barra de marcadores / dev,,2022-08-27T10:44:19.000Z,,Highlight:Great design,true
3,"Books Item",,"Book",https://example.com/book,Books,,2024-12-27T10:33:10.380Z,,,false
""";
        var (bms, cols) = Models.ParseRaindropCsvWithCollections(csv, []);
        Assert.Equal(3, bms.Count);
        Assert.Equal("unsorted", bms[0].CollectionId);
        Assert.Equal("barra-de-marcadores-dev", bms[1].CollectionId);
        Assert.True(bms[1].Favorite);
        Assert.Single(bms[1].Highlights);
        Assert.Equal("Great design", bms[1].Highlights[0].Text);
        Assert.Equal("books", bms[2].CollectionId);

        Assert.Equal(3, cols.Count);
        var parent = cols.Single(c => c.Id == "barra-de-marcadores");
        var child = cols.Single(c => c.Id == "barra-de-marcadores-dev");
        Assert.Null(parent.ParentId);
        Assert.Equal("barra-de-marcadores", child.ParentId);
        Assert.Equal("dev", child.Title);
    }
}
