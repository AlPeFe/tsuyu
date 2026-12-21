using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Extensions.FileProviders;

namespace Tsuyu;

/// <summary>
/// Minimal ASP.NET Core 10 server for Docker/DNS deployment.
/// Serves `web/` and exposes the complete REST API used by both the Web UI and the Firefox Extension over DNS.
/// </summary>
public static class WebServer
{
    private static readonly HttpClient GhAuthHttp = CreateGhAuthHttp();

    private static HttpClient CreateGhAuthHttp()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("tsuyu-setup/1.0");
        return client;
    }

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
        Func<IVaultStore>? storeFactory = null,
        string? apiKeyOverride = null,
        string? dataDirOverride = null)
    {
        var root = webRoot ?? Path.Combine(LocateProjectRoot(), "web");
        var runtimeSettings = RuntimeSettings.LoadEffective(dataDirOverride);
        if (apiKeyOverride is not null)
        {
            runtimeSettings.ApiKey = apiKeyOverride;
            runtimeSettings.ApiKeyLockedByEnv = !string.IsNullOrWhiteSpace(apiKeyOverride);
        }
        var settingsGate = new object();
        var corsConfigRaw = (Environment.GetEnvironmentVariable("TSUYU_CORS_ORIGINS") ?? "").Trim();
        var allowedCorsOrigins = corsConfigRaw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string GetActiveApiKey()
        {
            if (apiKeyOverride is not null) return apiKeyOverride;
            lock (settingsGate) return runtimeSettings.ApiKey ?? "";
        }

        bool IsApiKeyEnvLocked()
        {
            if (apiKeyOverride is not null) return !string.IsNullOrWhiteSpace(apiKeyOverride);
            lock (settingsGate) return runtimeSettings.ApiKeyLockedByEnv;
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Limits.MaxRequestBodySize = 12 * 1024 * 1024; // 12 MB cap (covers 8 MB base64 attachment + JSON)
        });
        if (!string.IsNullOrWhiteSpace(host) && port.HasValue)
            builder.WebHost.UseUrls($"http://{host}:{port.Value}");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        var app = builder.Build();

        IVaultStore OpenStore()
        {
            if (storeFactory is not null) return storeFactory();
            lock (settingsGate) return runtimeSettings.CreateStore();
        }

        bool TryGetConfiguredVault(out string repoName, out string storageMode)
        {
            try
            {
                using var s = OpenStore();
                repoName = s.FullName;
                storageMode = s.StorageKind;
                return true;
            }
            catch
            {
                repoName = "";
                storageMode = "unconfigured";
                return false;
            }
        }

        // Per-IP failed-auth rate limiter (30 failures / 5 min window)
        var authFailures = new ConcurrentDictionary<string, (int Count, DateTimeOffset WindowStart)>(StringComparer.Ordinal);

        bool HasValidAuth(HttpContext ctx, string activeKey, bool allowQueryKey)
        {
            if (string.IsNullOrWhiteSpace(activeKey)) return true;
            var auth = ctx.Request.Headers.Authorization.ToString();
            var provided = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth[7..].Trim()
                : ctx.Request.Headers["X-Tsuyu-Key"].ToString().Trim();
            if (string.IsNullOrEmpty(provided) && allowQueryKey)
                provided = ctx.Request.Query["key"].ToString().Trim();
            if (string.IsNullOrEmpty(provided)) return false;

            var a = Encoding.UTF8.GetBytes(provided);
            var b = Encoding.UTF8.GetBytes(activeKey);
            return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
        }

        bool IsOriginAllowed(HttpContext ctx, string reqOrigin)
        {
            if (string.IsNullOrWhiteSpace(reqOrigin)) return false;
            if (corsConfigRaw == "*") return true;
            if (allowedCorsOrigins.Contains(reqOrigin)) return true;
            if (reqOrigin.StartsWith("moz-extension://", StringComparison.OrdinalIgnoreCase) ||
                reqOrigin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                return true;
            if (Uri.TryCreate(reqOrigin, UriKind.Absolute, out var originUri))
            {
                var reqHost = ctx.Request.Host;
                if (reqHost.HasValue &&
                    string.Equals(originUri.Host, reqHost.Host, StringComparison.OrdinalIgnoreCase) &&
                    (!reqHost.Port.HasValue || originUri.Port == reqHost.Port.Value))
                    return true;
            }
            return false;
        }

        // Security headers + strict CORS + Optional Bearer/API-Key auth
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            if (!ctx.Request.Path.StartsWithSegments("/api"))
            {
                ctx.Response.Headers["Content-Security-Policy"] =
                    "default-src 'self'; img-src 'self' https: data: blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
            }

            var reqOrigin = ctx.Request.Headers.Origin.ToString();
            if (!string.IsNullOrEmpty(reqOrigin) && IsOriginAllowed(ctx, reqOrigin))
            {
                ctx.Response.Headers["Access-Control-Allow-Origin"] = reqOrigin;
                ctx.Response.Headers["Access-Control-Allow-Headers"] = "Authorization, Content-Type, X-Tsuyu-Key";
                ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET, POST, PUT, PATCH, DELETE, OPTIONS";
                ctx.Response.Headers["Vary"] = "Origin";
            }

            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 204;
                return;
            }

            var activeKey = GetActiveApiKey();
            var isSetupRoute = ctx.Request.Path.StartsWithSegments("/api/setup");
            var isPublicHealth = ctx.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase);
            var allowUnconfiguredSetup = isSetupRoute && !IsApiKeyEnvLocked() && !TryGetConfiguredVault(out _, out _);

            if (ctx.Request.Path.StartsWithSegments("/api") &&
                !isPublicHealth &&
                !allowUnconfiguredSetup &&
                !string.IsNullOrWhiteSpace(activeKey))
            {
                var clientIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                var now = DateTimeOffset.UtcNow;
                if (authFailures.TryGetValue(clientIp, out var failState) &&
                    (now - failState.WindowStart) < TimeSpan.FromMinutes(5) &&
                    failState.Count >= 30)
                {
                    ctx.Response.StatusCode = 429;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Demasiados intentos fallidos. Espera unos minutos." });
                    return;
                }

                var allowQueryKey = ctx.Request.Path.StartsWithSegments("/api/thumbnails") ||
                                    ctx.Request.Path.StartsWithSegments("/api/attachments") ||
                                    ctx.Request.Path.StartsWithSegments("/api/events");

                if (!HasValidAuth(ctx, activeKey, allowQueryKey))
                {
                    authFailures.AddOrUpdate(
                        clientIp,
                        _ => (1, now),
                        (_, prev) => (now - prev.WindowStart) < TimeSpan.FromMinutes(5) ? (prev.Count + 1, prev.WindowStart) : (1, now));
                    if (authFailures.Count > 1024) authFailures.Clear();

                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Unauthorized: se requiere clave API válida." });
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
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[tsuyu-api] Unhandled error: {ex}");
                return Results.Json(new { error = "Error interno del servidor." }, statusCode: 500);
            }
        }

        // ---- In-memory vault cache + serialized write lock + background sync worker + SSE ----
        var vaultLock = new SemaphoreSlim(1, 1);
        JsonObject? cachedState = null;
        DateTimeOffset cachedStateAt = DateTimeOffset.MinValue;
        var bookmarkCache = new ConcurrentDictionary<string, Bookmark>(StringComparer.Ordinal);
        var snapshotCache = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var thumbnailCache = new ConcurrentDictionary<string, (byte[] Bytes, string Mime)>(StringComparer.Ordinal);
        var attachmentCache = new ConcurrentDictionary<string, (byte[] Bytes, string Mime)>(StringComparer.Ordinal);
        var semanticIndex = new SemanticIndex(Path.Combine(RuntimeSettings.ResolveDataDir(dataDirOverride), "semantic-index.json"));
        var cacheTtl = TimeSpan.FromMinutes(5);

        static string? ExtractFirstNoteImageUrl(string? note)
        {
            if (string.IsNullOrWhiteSpace(note)) return null;
            var m = Regex.Match(note, @"!\[[^\]]*\]\((/api/attachments/[A-Za-z0-9_.\-]+)\)");
            return m.Success ? m.Groups[1].Value : null;
        }

        static bool IsSafeInlineImageExt(string ext) => ext.ToLowerInvariant() is "png" or "jpg" or "jpeg" or "webp" or "gif" or "avif";

        static string GuessMimeFromExt(string ext) => ext.ToLowerInvariant() switch
        {
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            "gif" => "image/gif",
            "avif" => "image/avif",
            "pdf" => "application/pdf",
            "txt" => "text/plain; charset=utf-8",
            "md" => "text/markdown; charset=utf-8",
            "json" => "application/json",
            "csv" => "text/csv; charset=utf-8",
            "mp4" => "video/mp4",
            "webm" => "video/webm",
            "mp3" => "audio/mpeg",
            "ogg" => "audio/ogg",
            "wav" => "audio/wav",
            "zip" => "application/zip",
            _ => "application/octet-stream",
        };

        void CacheThumbnailBounded(string key, byte[] bytes, string mime)
        {
            if (thumbnailCache.Count >= 256)
            {
                foreach (var oldKey in thumbnailCache.Keys.Take(64))
                    thumbnailCache.TryRemove(oldKey, out _);
            }
            thumbnailCache[key] = (bytes, mime);
        }

        void CacheAttachmentBounded(string key, byte[] bytes, string mime)
        {
            long totalBytes = attachmentCache.Values.Sum(v => (long)v.Bytes.Length);
            if (attachmentCache.Count >= 64 || totalBytes + bytes.Length > 64L * 1024 * 1024)
            {
                foreach (var oldKey in attachmentCache.Keys.Take(Math.Max(1, attachmentCache.Count / 2)))
                    attachmentCache.TryRemove(oldKey, out _);
            }
            if (bytes.Length <= 8 * 1024 * 1024)
                attachmentCache[key] = (bytes, mime);
        }

        var sseClients = new ConcurrentDictionary<Guid, Channel<string>>();
        int pendingJobs = 0;
        string activeJobLabel = "";

        void BroadcastEvent(object payload)
        {
            var json = JsonSerializer.Serialize(payload, JsonDefaults.Compact);
            foreach (var kv in sseClients)
                kv.Value.Writer.TryWrite(json);
        }

        var jobQueue = Channel.CreateBounded<(string Label, Func<Task> Work)>(new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });

        void EnqueueBackground(string label, Func<Task> work)
        {
            if (!jobQueue.Writer.TryWrite((label, work)))
                throw new TsuyuException("Cola de trabajos saturada; inténtalo de nuevo en unos segundos.");
            var count = Interlocked.Increment(ref pendingJobs);
            if (string.IsNullOrEmpty(activeJobLabel)) activeJobLabel = label;
            BroadcastEvent(new { type = "queue", pending = count, label = activeJobLabel });
        }

        _ = Task.Run(async () =>
        {
            await foreach (var (label, work) in jobQueue.Reader.ReadAllAsync())
            {
                activeJobLabel = label;
                BroadcastEvent(new { type = "queue", pending = Volatile.Read(ref pendingJobs), label });
                try
                {
                    await work();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[tsuyu-bg] {label} failed: {ex.Message}");
                    BroadcastEvent(new { type = "error", label, message = ex.Message });
                }
                finally
                {
                    var left = Interlocked.Decrement(ref pendingJobs);
                    if (left <= 0) activeJobLabel = "";
                    BroadcastEvent(new { type = "queue", pending = Math.Max(0, left), label = activeJobLabel });
                }
            }
        });

        // ---- Public Health (trimmed when unauthenticated + authRequired) ----
        app.MapGet("/api/health", (HttpContext ctx) =>
        {
            var configured = TryGetConfiguredVault(out var repoName, out var storageMode);
            var activeKey = GetActiveApiKey();
            var authRequired = !string.IsNullOrWhiteSpace(activeKey);
            var isAuthed = !authRequired || HasValidAuth(ctx, activeKey, allowQueryKey: false);

            if (!isAuthed)
            {
                return Results.Ok(new
                {
                    ok = true,
                    service = "tsuyu",
                    configured,
                    authRequired = true,
                });
            }

            string clientId;
            lock (settingsGate) clientId = runtimeSettings.GitHubClientId;
            var encoderAvailable = !string.IsNullOrEmpty(AgentEngine.ResolveEncoderUrl(null));
            var cfgObj = cachedState?["config"] as JsonObject;
            var encoderEnabled = encoderAvailable && (cfgObj is null || AgentEngine.IsEncoderEnabled(cfgObj));
            return Results.Ok(new
            {
                ok = true,
                service = "tsuyu",
                version = "1.0.0",
                configured,
                storageMode,
                repo = repoName,
                authRequired,
                githubDeviceFlowConfigured = !string.IsNullOrWhiteSpace(clientId),
                encoderAvailable,
                encoderConfigured = encoderAvailable,
                encoderEnabled,
                semanticSearchEnabled = encoderEnabled,
                semanticIndexedCount = semanticIndex.Count,
                pendingJobs = Volatile.Read(ref pendingJobs),
            });
        });

        // ---- First-run Setup & Storage Switching (Local / GitHub Device Flow / GitHub PAT) ----
        var pendingGhSessions = new ConcurrentDictionary<string, (string Token, string Login, DateTimeOffset ExpiresAt)>(StringComparer.Ordinal);
        var ghAuthHttp = GhAuthHttp;

        async Task<(string Login, string AvatarUrl, List<object> PrivateRepos)> FetchGitHubIdentityAsync(string token, CancellationToken ct)
        {
            var apiBase = (Environment.GetEnvironmentVariable("TSUYU_GITHUB_API") ?? "https://api.github.com").TrimEnd('/');
            using var uReq = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/user");
            uReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            uReq.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var uResp = await ghAuthHttp.SendAsync(uReq, ct);
            var uBody = await uResp.Content.ReadAsStringAsync(ct);
            if (!uResp.IsSuccessStatusCode)
                throw new TsuyuException($"Token de GitHub inválido ({(int)uResp.StatusCode}).");

            var uJson = JsonNode.Parse(uBody)?.AsObject() ?? throw new TsuyuException("Respuesta inesperada de GitHub.");
            var login = uJson["login"]?.GetValue<string>() ?? "";
            var avatar = uJson["avatar_url"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(login))
                throw new TsuyuException("No se pudo obtener el usuario de GitHub.");

            var privateRepos = new List<object>();
            try
            {
                using var rReq = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/user/repos?visibility=private&affiliation=owner&sort=updated&per_page=30");
                rReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                rReq.Headers.Accept.ParseAdd("application/vnd.github+json");
                using var rResp = await ghAuthHttp.SendAsync(rReq, ct);
                if (rResp.IsSuccessStatusCode && JsonNode.Parse(await rResp.Content.ReadAsStringAsync(ct)) is JsonArray arr)
                {
                    foreach (var item in arr.OfType<JsonObject>())
                    {
                        var fn = item["full_name"]?.GetValue<string>();
                        var br = item["default_branch"]?.GetValue<string>() ?? "main";
                        if (!string.IsNullOrWhiteSpace(fn))
                            privateRepos.Add(new { fullName = fn, defaultBranch = br });
                    }
                }
            }
            catch { }

            return (login, avatar, privateRepos);
        }

        void PruneExpiredSessions()
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var kv in pendingGhSessions)
            {
                if (kv.Value.ExpiresAt < now) pendingGhSessions.TryRemove(kv.Key, out _);
            }
        }

        app.MapGet("/api/setup/status", () =>
        {
            var configured = TryGetConfiguredVault(out var repoName, out var storageMode);
            string localPath, clientId;
            lock (settingsGate)
            {
                localPath = runtimeSettings.LocalVaultPath;
                clientId = runtimeSettings.GitHubClientId;
            }
            return Results.Ok(new
            {
                configured,
                storageMode,
                repo = repoName,
                localVaultPath = localPath,
                githubDeviceFlowConfigured = !string.IsNullOrWhiteSpace(clientId),
                encoderAvailable = !string.IsNullOrEmpty(AgentEngine.ResolveEncoderUrl(null)),
                authRequired = !string.IsNullOrWhiteSpace(GetActiveApiKey()),
            });
        });

        async Task ApplyWizardEncoderChoiceAsync(IVaultStore targetStore, JsonObject reqBody, CancellationToken ct)
        {
            if (reqBody["enableEncoder"] is not JsonValue ev || !ev.TryGetValue<bool>(out var enableEncoder))
                return;
            var currentCfg = await targetStore.GetConfigAsync(ct);
            Models.SetNested(currentCfg, "agent.enabled", JsonValue.Create(true));
            Models.SetNested(currentCfg, "agent.mode", JsonValue.Create(enableEncoder ? "encoder" : "heuristic"));
            await targetStore.SaveConfigAsync(currentCfg, $"chore(setup): {(enableEncoder ? "enable" : "disable")} CPU semantic encoder", ct);

            if (enableEncoder)
            {
                var encUrl = AgentEngine.ResolveEncoderUrl(currentCfg);
                if (!string.IsNullOrEmpty(encUrl))
                {
                    EnqueueBackground("preparando modelo CPU…", async () =>
                    {
                        await AgentEngine.WarmupEncoderAsync(encUrl, CancellationToken.None);
                    });
                }
            }
        }

        app.MapPost("/api/setup/local", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = ctx.Request.ContentLength > 0
                ? (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject()
                : new JsonObject();

            var reqApiKey = body["apiKey"]?.GetValue<string>()?.Trim();
            var reqPath = body["localPath"]?.GetValue<string>()?.Trim();
            var dataDir = Path.GetFullPath(RuntimeSettings.ResolveDataDir(dataDirOverride));
            var targetPath = string.IsNullOrWhiteSpace(reqPath)
                ? Path.Combine(dataDir, "vault")
                : Path.GetFullPath(Path.IsPathRooted(reqPath) ? reqPath : Path.Combine(dataDir, reqPath));
            var dataDirWithSep = dataDir.EndsWith(Path.DirectorySeparatorChar) ? dataDir : dataDir + Path.DirectorySeparatorChar;
            if (!targetPath.StartsWith(dataDirWithSep, StringComparison.Ordinal) &&
                !string.Equals(targetPath, dataDir, StringComparison.Ordinal))
                throw new TsuyuException("La ruta de bóveda local debe permanecer dentro del directorio de datos.");

            using var localStore = new LocalVaultStore(targetPath);
            var init = await localStore.InitVaultAsync(createIfMissing: true, ct);
            await ApplyWizardEncoderChoiceAsync(localStore, body, ct);

            lock (settingsGate)
            {
                runtimeSettings.StorageMode = "local";
                runtimeSettings.LocalVaultPath = targetPath;
                if (reqApiKey is not null && !runtimeSettings.ApiKeyLockedByEnv) runtimeSettings.ApiKey = reqApiKey;
                runtimeSettings.SaveToDisk(dataDirOverride);
            }

            await vaultLock.WaitAsync(ct);
            try { cachedState = null; cachedStateAt = DateTimeOffset.MinValue; bookmarkCache.Clear(); snapshotCache.Clear(); thumbnailCache.Clear(); attachmentCache.Clear(); }
            finally { vaultLock.Release(); }

            return Results.Ok(new
            {
                ok = true,
                storageMode = "local",
                repo = localStore.FullName,
                path = targetPath,
                initialized = init["initialized"]?.GetValue<bool>() ?? false,
                authRequired = !string.IsNullOrWhiteSpace(GetActiveApiKey()),
            });
        }));

        app.MapPost("/api/setup/github/device/start", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = ctx.Request.ContentLength > 0
                ? (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject()
                : new JsonObject();

            string clientId;
            lock (settingsGate) clientId = body["clientId"]?.GetValue<string>()?.Trim() ?? runtimeSettings.GitHubClientId;
            if (string.IsNullOrWhiteSpace(clientId))
                throw new TsuyuException("Falta el Client ID de la GitHub OAuth App (con Device Flow activado). Puedes introducirlo aquí o usar un token personal.");

            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["scope"] = "repo",
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/device/code") { Content = form };
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await ghAuthHttp.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            var json = JsonNode.Parse(text)?.AsObject() ?? throw new TsuyuException("Respuesta inválida de GitHub Device Flow.");
            if (!resp.IsSuccessStatusCode || json["error"] is not null)
                throw new TsuyuException(json["error_description"]?.GetValue<string>() ?? json["error"]?.GetValue<string>() ?? "Error iniciando Device Flow en GitHub.");

            lock (settingsGate)
            {
                runtimeSettings.GitHubClientId = clientId;
            }

            return Results.Ok(new
            {
                deviceCode = json["device_code"]?.GetValue<string>() ?? "",
                userCode = json["user_code"]?.GetValue<string>() ?? "",
                verificationUri = json["verification_uri"]?.GetValue<string>() ?? "https://github.com/login/device",
                expiresIn = json["expires_in"]?.GetValue<int>() ?? 900,
                interval = json["interval"]?.GetValue<int>() ?? 5,
            });
        }));

        app.MapPost("/api/setup/github/device/poll", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload inválido");
            var deviceCode = body["deviceCode"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(deviceCode)) throw new TsuyuException("Falta deviceCode.");

            string clientId;
            lock (settingsGate) clientId = body["clientId"]?.GetValue<string>()?.Trim() ?? runtimeSettings.GitHubClientId;
            if (string.IsNullOrWhiteSpace(clientId)) throw new TsuyuException("Falta clientId.");

            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["device_code"] = deviceCode,
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token") { Content = form };
            req.Headers.Accept.ParseAdd("application/json");
            using var resp = await ghAuthHttp.SendAsync(req, ct);
            var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct))?.AsObject()
                       ?? throw new TsuyuException("Respuesta inválida de GitHub.");

            var err = json["error"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(err))
            {
                if (err is "authorization_pending" or "slow_down")
                    return Results.Ok(new { status = "pending", slowDown = err == "slow_down" });
                return Results.Ok(new { status = "error", error = json["error_description"]?.GetValue<string>() ?? err });
            }

            var accessToken = json["access_token"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(accessToken))
                return Results.Ok(new { status = "pending" });

            var (login, avatar, privateRepos) = await FetchGitHubIdentityAsync(accessToken, ct);
            PruneExpiredSessions();
            var sessionId = Models.GenerateId("ghs");
            pendingGhSessions[sessionId] = (accessToken, login, DateTimeOffset.UtcNow.AddMinutes(15));

            return Results.Ok(new
            {
                status = "authorized",
                sessionId,
                login,
                avatarUrl = avatar,
                suggestedRepo = $"{login}/tsuyu-vault",
                privateRepos,
            });
        }));

        app.MapPost("/api/setup/github/verify-token", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload inválido");
            var token = body["token"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(token))
                throw new TsuyuException("Introduce tu token personal de GitHub.");

            var (login, avatar, privateRepos) = await FetchGitHubIdentityAsync(token, ct);
            PruneExpiredSessions();
            var sessionId = Models.GenerateId("ghs");
            pendingGhSessions[sessionId] = (token, login, DateTimeOffset.UtcNow.AddMinutes(15));

            return Results.Ok(new
            {
                sessionId,
                login,
                avatarUrl = avatar,
                suggestedRepo = $"{login}/tsuyu-vault",
                privateRepos,
            });
        }));

        app.MapPost("/api/setup/github/complete", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload inválido");
            var sessionId = body["sessionId"]?.GetValue<string>()?.Trim() ?? "";
            if (!pendingGhSessions.TryGetValue(sessionId, out var sess) || sess.ExpiresAt < DateTimeOffset.UtcNow)
                throw new TsuyuException("La sesión de conexión con GitHub ha caducado. Vuelve a conectar.");

            var repoInput = body["repo"]?.GetValue<string>()?.Trim() ?? $"{sess.Login}/tsuyu-vault";
            if (!repoInput.Contains('/')) repoInput = $"{sess.Login}/{repoInput}";
            var parts = repoInput.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) throw new TsuyuException("Formato de repositorio inválido (usa propietario/repositorio).");

            var branch = body["branch"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(branch)) branch = "main";
            bool createIfMissing = body["createIfMissing"]?.GetValue<bool>() ?? true;
            var reqApiKey = body["apiKey"]?.GetValue<string>()?.Trim();
            var apiBase = Environment.GetEnvironmentVariable("TSUYU_GITHUB_API") ?? "https://api.github.com";

            using var ghStore = new GitHubVaultStore(parts[0], parts[1], sess.Token, branch, apiBase, requirePrivate: true);
            var init = await ghStore.InitVaultAsync(createIfMissing: createIfMissing, ct);
            await ApplyWizardEncoderChoiceAsync(ghStore, body, ct);

            pendingGhSessions.TryRemove(sessionId, out _);

            lock (settingsGate)
            {
                runtimeSettings.StorageMode = "github";
                runtimeSettings.GitHubRepo = $"{parts[0]}/{parts[1]}";
                runtimeSettings.GitHubBranch = ghStore.Branch;
                runtimeSettings.GitHubToken = sess.Token;
                if (reqApiKey is not null && !runtimeSettings.ApiKeyLockedByEnv) runtimeSettings.ApiKey = reqApiKey;
                runtimeSettings.SaveToDisk(dataDirOverride);
            }

            await vaultLock.WaitAsync(ct);
            try { cachedState = null; cachedStateAt = DateTimeOffset.MinValue; bookmarkCache.Clear(); snapshotCache.Clear(); thumbnailCache.Clear(); attachmentCache.Clear(); }
            finally { vaultLock.Release(); }

            return Results.Ok(new
            {
                ok = true,
                storageMode = "github",
                repo = $"{parts[0]}/{parts[1]}",
                branch = ghStore.Branch,
                created = init["created"]?.GetValue<bool>() ?? false,
                initialized = init["initialized"]?.GetValue<bool>() ?? false,
                authRequired = !string.IsNullOrWhiteSpace(GetActiveApiKey()),
            });
        }));

        // ---- Server-Sent Events for real-time background sync updates ----
        app.MapGet("/api/events", async (HttpContext ctx, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var clientId = Guid.NewGuid();
            var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
            sseClients[clientId] = ch;
            try
            {
                var initJson = JsonSerializer.Serialize(new { type = "queue", pending = Volatile.Read(ref pendingJobs), label = activeJobLabel }, JsonDefaults.Compact);
                await ctx.Response.WriteAsync($"data: {initJson}\n\n", ct);
                await ctx.Response.Body.FlushAsync(ct);

                while (!ct.IsCancellationRequested)
                {
                    using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    pingCts.CancelAfter(TimeSpan.FromSeconds(25));
                    try
                    {
                        var msg = await ch.Reader.ReadAsync(pingCts.Token);
                        await ctx.Response.WriteAsync($"data: {msg}\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        await ctx.Response.WriteAsync(": ping\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                sseClients.TryRemove(clientId, out _);
                ch.Writer.TryComplete();
            }
        });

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
                if (!forceRefresh && cachedState is not null)
                {
                    var localHead = cachedState["headSha"]?.GetValue<string>();
                    var remoteHead = await store.TryGetHeadShaAsync(ct);
                    if (!string.IsNullOrEmpty(localHead) && string.Equals(localHead, remoteHead, StringComparison.Ordinal))
                    {
                        cachedStateAt = DateTimeOffset.UtcNow;
                        return cachedState;
                    }
                }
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
                if (cachedState?["items"] is JsonArray stateItems)
                {
                    var match = stateItems
                        .OfType<JsonObject>()
                        .FirstOrDefault(o => string.Equals(o["id"]?.GetValue<string>(), id, StringComparison.Ordinal));
                    if (match is not null)
                    {
                        if (match["trashed"] is JsonValue tv) bm.Trashed = tv.GetValue<bool>();
                        if (match["collectionId"]?.GetValue<string>() is string cid && !string.IsNullOrEmpty(cid)) bm.CollectionId = cid;
                    }
                }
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
            bool runAsync = body["async"]?.GetValue<bool>() ?? false;
            var actor = body["source"]?.GetValue<string>() ?? "api";
            var explicitThumbB64 = body["thumbnailBase64"]?.GetValue<string>();
            var captureThumb = body["captureThumbnail"]?.GetValue<bool>() ?? true;
            var explicitSnapMd = body["snapshotMarkdown"]?.GetValue<string>();
            var itemSrcOverride = body["itemSource"]?.GetValue<string>();
            var fileKindOverride = body["fileKind"]?.GetValue<string>();
            var hlText = body["highlightText"]?.GetValue<string>();
            var hlNote = body["highlightNote"]?.GetValue<string>();
            var hlColor = body["highlightColor"]?.GetValue<string>();
            var reqCol = body["collectionId"]?.GetValue<string>();
            var reqTags = body["tags"] is JsonArray ta0
                ? ta0.Select(x => x?.GetValue<string>() ?? "").ToList()
                : Models.ParseTagsCsv(body["tags"]?.GetValue<string>());
            var reqExcerpt = body["excerpt"]?.GetValue<string>();
            var reqCover = body["cover"]?.GetValue<string>();
            var reqFavicon = body["favicon"]?.GetValue<string>();
            bool reqFav = body["favorite"]?.GetValue<bool>() ?? false;
            bool allowDup = body["allowDuplicate"]?.GetValue<bool>() == true;

            var normUrl = Models.NormalizeUrl(rawUrl);

            // FAST ASYNC PATH: save immediately to RAM (<15ms), run metadata + ONNX + thumbnail + GitHub commit in background!
            if (runAsync)
            {
                Bookmark bm;
                bool updatedExisting = false;
                await vaultLock.WaitAsync(ct);
                try
                {
                    var currentState = cachedState;
                    if (currentState is null)
                    {
                        using var initStore = OpenStore();
                        currentState = await initStore.PullStateAsync(ct);
                        cachedState = currentState;
                        cachedStateAt = DateTimeOffset.UtcNow;
                    }
                    var index = currentState["items"] is JsonArray idxArr
                        ? JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(idxArr.ToJsonString(), JsonDefaults.Indented) ?? []
                        : new List<BookmarkIndexEntry>();
                    var existingEntry = !string.IsNullOrEmpty(normUrl)
                        ? index.FirstOrDefault(i => !i.Trashed && !string.IsNullOrEmpty(i.Url) && Models.NormalizeUrl(i.Url).Equals(normUrl, StringComparison.OrdinalIgnoreCase))
                        : null;

                    if (existingEntry is not null && !allowDup)
                    {
                        updatedExisting = true;
                        bm = bookmarkCache.TryGetValue(existingEntry.Id, out var cachedBm)
                            ? cachedBm
                            : Models.MakeBookmark(normUrl, title: existingEntry.Title, excerpt: existingEntry.Excerpt, collectionId: existingEntry.CollectionId, tags: existingEntry.Tags, type: existingEntry.Type, cover: existingEntry.Cover, favicon: existingEntry.Favicon, favorite: existingEntry.Favorite, created: existingEntry.Created);
                        bm.Id = existingEntry.Id;
                        if (!string.IsNullOrWhiteSpace(rawTitle)) bm.Title = rawTitle;
                        if (reqExcerpt is not null) bm.Excerpt = reqExcerpt.Trim();
                        if (!string.IsNullOrWhiteSpace(rawNote)) bm.Note = rawNote;
                        if (!string.IsNullOrWhiteSpace(reqCol)) bm.CollectionId = reqCol.Trim();
                        if (reqTags.Count > 0) bm.Tags = Models.NormalizeTags(bm.Tags.Concat(reqTags));
                        if (!string.IsNullOrWhiteSpace(reqCover)) bm.Cover = reqCover.Trim();
                        if (body["favorite"] is JsonValue fv0) bm.Favorite = fv0.GetValue<bool>();
                    }
                    else
                    {
                        var resolvedType = !string.IsNullOrWhiteSpace(rawType)
                            ? rawType
                            : (!string.IsNullOrEmpty(normUrl) ? Models.InferTypeFromUrl(normUrl) : "note");
                        var fallbackTitle = !string.IsNullOrWhiteSpace(rawTitle)
                            ? rawTitle
                            : (!string.IsNullOrWhiteSpace(rawNote)
                                ? (rawNote.Length > 72 ? rawNote[..72] + "…" : rawNote)
                                : (!string.IsNullOrEmpty(normUrl) ? Models.ExtractDomain(normUrl) : "Nota"));

                        bm = Models.MakeBookmark(
                            normUrl,
                            title: fallbackTitle,
                            excerpt: reqExcerpt,
                            note: rawNote,
                            collectionId: string.IsNullOrWhiteSpace(reqCol) ? "unsorted" : reqCol,
                            tags: reqTags,
                            type: resolvedType,
                            cover: reqCover,
                            favicon: reqFavicon,
                            favorite: reqFav);

                        if (!string.IsNullOrWhiteSpace(itemSrcOverride)) bm.Source = itemSrcOverride.Trim().ToLowerInvariant();
                        if (!string.IsNullOrWhiteSpace(fileKindOverride)) bm.FileKind = fileKindOverride.Trim().ToLowerInvariant();
                        if (string.IsNullOrEmpty(bm.Url) && string.IsNullOrWhiteSpace(bm.Excerpt) && !string.IsNullOrWhiteSpace(bm.Note))
                            bm.Excerpt = Models.BuildNoteExcerpt(bm.Note);
                        if (string.IsNullOrWhiteSpace(bm.Cover) && ExtractFirstNoteImageUrl(bm.Note) is string noteImg)
                            bm.Cover = noteImg;
                    }

                    if (!string.IsNullOrWhiteSpace(hlText))
                    {
                        var cfg0 = currentState["config"] as JsonObject;
                        bm.Highlights.Add(new BookmarkHighlight
                        {
                            Text = hlText.Trim(),
                            Note = hlNote?.Trim() ?? "",
                            Color = hlColor ?? cfg0?["extension"]?["highlightColor"]?.GetValue<string>() ?? "#f4d35e",
                        });
                    }

                    UpdateCachedItems([bm], newHeadSha: null);
                }
                finally { vaultLock.Release(); }

                var bmId = bm.Id;
                var hadExplicitTitle = !string.IsNullOrWhiteSpace(rawTitle);
                var hadExplicitExcerpt = !string.IsNullOrWhiteSpace(reqExcerpt);
                var hadExplicitCol = !string.IsNullOrWhiteSpace(reqCol) && !reqCol.Equals("unsorted", StringComparison.OrdinalIgnoreCase);

                EnqueueBackground(
                    "guardando…",
                    async () =>
                    {
                        PageMetadata? bgMeta = null;
                        if (!string.IsNullOrEmpty(normUrl) && (fetchMeta || (saveSnapshot && string.IsNullOrWhiteSpace(explicitSnapMd))))
                            bgMeta = await MetadataFetcher.FetchAsync(normUrl, saveSnapshot, CancellationToken.None);

                        // Merge fetched metadata and read classification inputs under microsecond RAM lock
                        Bookmark workBm;
                        JsonObject cfg;
                        List<CollectionItem> cols;
                        List<string> allTags;
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            var latestBm = bookmarkCache.TryGetValue(bmId, out var inMem) ? inMem : bm;
                            if (bgMeta is not null)
                            {
                                if (!hadExplicitTitle && !string.IsNullOrWhiteSpace(bgMeta.Title)) latestBm.Title = bgMeta.Title;
                                if (!hadExplicitExcerpt && !string.IsNullOrWhiteSpace(bgMeta.Excerpt)) latestBm.Excerpt = bgMeta.Excerpt;
                                if (string.IsNullOrWhiteSpace(latestBm.Cover) && !string.IsNullOrWhiteSpace(bgMeta.Cover)) latestBm.Cover = bgMeta.Cover;
                                if (string.IsNullOrWhiteSpace(latestBm.Favicon) && !string.IsNullOrWhiteSpace(bgMeta.Favicon)) latestBm.Favicon = bgMeta.Favicon;
                                if (!string.IsNullOrWhiteSpace(bgMeta.Type)) latestBm.Type = bgMeta.Type;
                                if (!string.IsNullOrWhiteSpace(bgMeta.Source)) latestBm.Source = bgMeta.Source;
                                if (bgMeta.SuggestedTags.Count > 0) latestBm.Tags = Models.NormalizeTags(latestBm.Tags.Concat(bgMeta.SuggestedTags));
                                UpdateCachedItems([latestBm], newHeadSha: null);
                            }

                            var st = cachedState;
                            cfg = st?["config"] as JsonObject ?? Models.DefaultConfig();
                            cols = st?["collections"] is JsonArray colArr
                                ? JsonSerializer.Deserialize<List<CollectionItem>>(colArr.ToJsonString(), JsonDefaults.Indented) ?? []
                                : Models.DefaultCollections();
                            allTags = st?["items"] is JsonArray idxArr2
                                ? (JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(idxArr2.ToJsonString(), JsonDefaults.Indented) ?? []).SelectMany(i => i.Tags).Distinct().ToList()
                                : new List<string>();
                            workBm = JsonSerializer.Deserialize<Bookmark>(JsonSerializer.Serialize(latestBm, JsonDefaults.Compact), JsonDefaults.Compact)!;
                        }
                        finally { vaultLock.Release(); }

                        // Run ONNX/LLM classification and thumbnail capture in parallel OUTSIDE lock
                        Task<OrganizeSuggestion?> bgOrgTask = autoOrganize
                            ? Task.Run<OrganizeSuggestion?>(async () => await AgentEngine.OrganizeBookmarkAsync(workBm, cols, allTags, cfg, CancellationToken.None))
                            : Task.FromResult<OrganizeSuggestion?>(null);

                        var bgThumbBytes = MetadataFetcher.DecodeDataUrlOrBase64(explicitThumbB64, out var bgThumbExt);
                        Task<(byte[] Bytes, string Ext)?> bgThumbTask = (bgThumbBytes is null && !string.IsNullOrEmpty(workBm.Url) && captureThumb)
                            ? MetadataFetcher.CaptureThumbnailAsync(workBm.Url, workBm.Cover, CancellationToken.None)
                            : Task.FromResult<(byte[] Bytes, string Ext)?>(null);

                        await Task.WhenAll(bgOrgTask, bgThumbTask);

                        // Apply results to RAM cache under microsecond lock and snapshot for GitHub commit
                        Bookmark commitBm;
                        Dictionary<string, string>? bgSnapshots = null;
                        Dictionary<string, byte[]>? bgThumbs = null;
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            var latestBm = bookmarkCache.TryGetValue(bmId, out var inMem) ? inMem : workBm;
                            if (bgOrgTask.Result is { } bgSugg)
                            {
                                var prevCol = latestBm.CollectionId;
                                bool userAlreadyMoved = !string.IsNullOrWhiteSpace(prevCol) &&
                                    !prevCol.Equals("unsorted", StringComparison.OrdinalIgnoreCase);
                                AgentEngine.ApplyOrganize(latestBm, bgSugg);
                                if (hadExplicitCol || userAlreadyMoved) latestBm.CollectionId = prevCol;
                                if (bgSugg.Embedding is { Length: > 0 })
                                    semanticIndex.Upsert(latestBm.Id, SemanticIndex.HashText(SemanticIndex.BuildEmbeddingText(latestBm)), bgSugg.Embedding);
                            }

                            var bgSnapMd = explicitSnapMd ?? bgMeta?.SnapshotMarkdown;
                            if (saveSnapshot && !string.IsNullOrWhiteSpace(bgSnapMd))
                            {
                                latestBm.SnapshotPath = $"snapshots/{latestBm.Id}.md";
                                bgSnapshots = new() { [latestBm.Id] = bgSnapMd! };
                                snapshotCache[latestBm.Id] = bgSnapMd!;
                            }

                            if (bgThumbBytes is null && bgThumbTask.Result is { } cap)
                            {
                                bgThumbBytes = cap.Bytes;
                                bgThumbExt = cap.Ext;
                            }
                            if (bgThumbBytes is not null)
                            {
                                latestBm.ThumbnailPath = $"thumbnails/{latestBm.Id}.{bgThumbExt}";
                                bgThumbs = new() { [latestBm.ThumbnailPath] = bgThumbBytes };
                                var mime = bgThumbExt switch { "png" => "image/png", "webp" => "image/webp", _ => "image/jpeg" };
                                CacheThumbnailBounded(latestBm.Id, bgThumbBytes, mime);
                            }

                            UpdateCachedItems([latestBm], newHeadSha: null);
                            commitBm = JsonSerializer.Deserialize<Bookmark>(JsonSerializer.Serialize(latestBm, JsonDefaults.Compact), JsonDefaults.Compact)!;
                        }
                        finally { vaultLock.Release(); }

                        // Notify UI immediately with enriched title/tags/collection/thumbnail before GitHub commit finishes
                        BroadcastEvent(new { type = "state_updated", bookmarkId = commitBm.Id });

                        // Commit to GitHub OUTSIDE RAM lock (already serialized by single-reader FIFO channel)
                        using var bgStore = OpenStore();
                        var bgCommit = await bgStore.SaveBookmarksAsync([commitBm], snapshots: bgSnapshots, thumbnails: bgThumbs,
                            message: $"{actor}: save {(commitBm.Title.Length > 55 ? commitBm.Title[..55] : commitBm.Title)}", ct: CancellationToken.None);

                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = bgCommit.CommitSha, bookmarkId = commitBm.Id });
                    });

                var asyncResp = new JsonObject
                {
                    ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                    ["queued"] = true,
                    ["updated"] = updatedExisting,
                };
                return Results.Content(asyncResp.ToJsonString(JsonDefaults.Compact), "application/json");
            }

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
                var oldAutoExcerpt = string.IsNullOrEmpty(bm.Url) ? Models.BuildNoteExcerpt(bm.Note) : "";
                bool explicitExcerptProvided = false;
                if (body["excerpt"]?.GetValue<string>() is string ex)
                {
                    bm.Excerpt = ex.Trim();
                    explicitExcerptProvided = !string.IsNullOrWhiteSpace(bm.Excerpt) && bm.Excerpt != oldAutoExcerpt;
                }
                if (body["note"]?.GetValue<string>() is string n)
                {
                    bm.Note = n.Trim();
                    if (string.IsNullOrEmpty(bm.Url))
                    {
                        var noteImg = ExtractFirstNoteImageUrl(bm.Note);
                        if (!string.IsNullOrEmpty(noteImg)) bm.Cover = noteImg;
                        else if (bm.Cover.StartsWith("/api/attachments/", StringComparison.Ordinal)) bm.Cover = "";
                        if (!explicitExcerptProvided && (string.IsNullOrWhiteSpace(bm.Excerpt) || bm.Excerpt == oldAutoExcerpt))
                            bm.Excerpt = Models.BuildNoteExcerpt(bm.Note);
                    }
                }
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
                if (string.IsNullOrEmpty(bm.Url) && string.IsNullOrWhiteSpace(bm.Excerpt) && !string.IsNullOrWhiteSpace(bm.Note))
                    bm.Excerpt = Models.BuildNoteExcerpt(bm.Note);
                if (string.IsNullOrWhiteSpace(bm.Cover) && ExtractFirstNoteImageUrl(bm.Note) is string syncNoteImg)
                    bm.Cover = syncNoteImg;
            }

            if (!string.IsNullOrWhiteSpace(hlText))
            {
                var cfg = await store.GetConfigAsync(ct);
                bm.Highlights.Add(new BookmarkHighlight
                {
                    Text = hlText.Trim(),
                    Note = hlNote?.Trim() ?? "",
                    Color = hlColor ?? cfg["extension"]?["highlightColor"]?.GetValue<string>() ?? "#f4d35e",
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
            {
                AgentEngine.ApplyOrganize(bm, sugg);
                if (sugg.Embedding is { Length: > 0 })
                    semanticIndex.Upsert(bm.Id, SemanticIndex.HashText(SemanticIndex.BuildEmbeddingText(bm)), sugg.Embedding);
            }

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
                var mime = thumbExt switch { "png" => "image/png", "webp" => "image/webp", _ => "image/jpeg" };
                thumbnailCache[bm.Id] = (thumbBytes, mime);
            }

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
            bool runAsync = body["async"]?.GetValue<bool>() ?? false;

            await vaultLock.WaitAsync(ct);
            Bookmark bm;
            try
            {
                if (!bookmarkCache.TryGetValue(id, out var existing))
                {
                    using var loadStore = OpenStore();
                    existing = await loadStore.GetBookmarkAsync(id, ct);
                }
                bm = existing ?? throw new TsuyuException($"Bookmark no encontrado: {id}");

                if (body["title"]?.GetValue<string>() is string t) bm.Title = t.Trim();
                if (body["url"]?.GetValue<string>() is string u)
                {
                    bm.Url = Models.NormalizeUrl(u);
                    bm.UrlHash = Models.HashUrl(bm.Url);
                    bm.Domain = Models.ExtractDomain(bm.Url);
                    bm.Source = Models.InferSourceFromUrl(bm.Url, bm.Type);
                }
                var oldAutoExcerpt = string.IsNullOrEmpty(bm.Url) ? Models.BuildNoteExcerpt(bm.Note) : "";
                bool explicitExcerptProvided = false;
                if (body["excerpt"]?.GetValue<string>() is string ex)
                {
                    bm.Excerpt = ex.Trim();
                    explicitExcerptProvided = !string.IsNullOrWhiteSpace(bm.Excerpt) && bm.Excerpt != oldAutoExcerpt;
                }
                if (body["note"]?.GetValue<string>() is string n)
                {
                    bm.Note = n.Trim();
                    if (string.IsNullOrEmpty(bm.Url))
                    {
                        var noteImg = ExtractFirstNoteImageUrl(bm.Note);
                        if (!string.IsNullOrEmpty(noteImg)) bm.Cover = noteImg;
                        else if (bm.Cover.StartsWith("/api/attachments/", StringComparison.Ordinal)) bm.Cover = "";
                        if (!explicitExcerptProvided && (string.IsNullOrWhiteSpace(bm.Excerpt) || bm.Excerpt == oldAutoExcerpt))
                            bm.Excerpt = Models.BuildNoteExcerpt(bm.Note);
                    }
                }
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

                UpdateCachedItems([bm], newHeadSha: null);

                if (runAsync)
                {
                    var snapshotBm = JsonSerializer.Deserialize<Bookmark>(JsonSerializer.Serialize(bm, JsonDefaults.Compact), JsonDefaults.Compact)!;
                    EnqueueBackground("guardando…", async () =>
                    {
                        using var bgStore = OpenStore();
                        var bgCommit = await bgStore.SaveBookmarksAsync([snapshotBm], message: $"bookmark: update {snapshotBm.Id}", ct: CancellationToken.None);
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = bgCommit.CommitSha, bookmarkId = snapshotBm.Id });
                    });
                    var asyncResp = new JsonObject
                    {
                        ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                        ["queued"] = true,
                    };
                    return Results.Content(asyncResp.ToJsonString(JsonDefaults.Compact), "application/json");
                }

                using var store = OpenStore();
                var commit = await store.SaveBookmarksAsync([bm], message: $"bookmark: update {bm.Id}", ct: ct);
                UpdateCachedItems([bm], commit.CommitSha);
                var resp = new JsonObject
                {
                    ["bookmark"] = JsonSerializer.SerializeToNode(bm, JsonDefaults.Indented),
                    ["commit"] = JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
                };
                return Results.Content(resp.ToJsonString(JsonDefaults.Compact), "application/json");
            }
            finally { vaultLock.Release(); }
        }));

        app.MapGet("/api/thumbnails/{id}", (string id, HttpContext ctx, CancellationToken ct) => HandleApiAsync(async () =>
        {
            var cleanId = Path.GetFileNameWithoutExtension(id);
            if (thumbnailCache.TryGetValue(cleanId, out var cachedThumb))
            {
                ctx.Response.Headers.CacheControl = "private, max-age=86400";
                return Results.File(cachedThumb.Bytes, cachedThumb.Mime);
            }
            using var store = OpenStore();
            foreach (var (ext, mime) in new[] { ("jpg", "image/jpeg"), ("png", "image/png"), ("webp", "image/webp") })
            {
                var bytes = await store.GetThumbnailAsync($"thumbnails/{cleanId}.{ext}", ct);
                if (bytes is not null)
                {
                    CacheThumbnailBounded(cleanId, bytes, mime);
                    ctx.Response.Headers.CacheControl = "private, max-age=86400";
                    return Results.File(bytes, mime);
                }
            }
            return Results.NotFound(new { error = "Thumbnail no encontrado" });
        }));

        // ---- Note Attachments (pasted images & files stored in private GitHub vault) ----
        app.MapPost("/api/attachments", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            var rawData = body["dataBase64"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(rawData))
                throw new TsuyuException("Falta dataBase64");

            var reqMime = body["contentType"]?.GetValue<string>()?.Trim().ToLowerInvariant() ?? "";
            var origName = body["filename"]?.GetValue<string>()?.Trim() ?? "";

            string b64 = rawData;
            if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = b64.IndexOf(',');
                if (comma < 0) throw new TsuyuException("Data URL inválido");
                var header = b64[5..comma];
                var semi = header.IndexOf(';');
                var parsedMime = (semi >= 0 ? header[..semi] : header).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(reqMime) && !string.IsNullOrEmpty(parsedMime)) reqMime = parsedMime;
                b64 = b64[(comma + 1)..];
            }

            byte[] bytes;
            try { bytes = Convert.FromBase64String(b64); }
            catch { throw new TsuyuException("Base64 inválido"); }

            const int maxAttachmentBytes = 8 * 1024 * 1024;
            if (bytes.Length == 0) throw new TsuyuException("Archivo vacío");
            if (bytes.Length > maxAttachmentBytes) throw new TsuyuException("El archivo supera el límite de 8 MB");

            var ext = Path.GetExtension(origName).TrimStart('.').ToLowerInvariant();
            ext = Regex.Replace(ext, @"[^a-z0-9]", "");
            if (string.IsNullOrEmpty(ext))
            {
                ext = reqMime switch
                {
                    "image/png" => "png",
                    "image/jpeg" => "jpg",
                    "image/webp" => "webp",
                    "image/gif" => "gif",
                    "image/svg+xml" => "svg",
                    "image/avif" => "avif",
                    "application/pdf" => "pdf",
                    "text/plain" => "txt",
                    "text/markdown" => "md",
                    "application/json" => "json",
                    "text/csv" => "csv",
                    "video/mp4" => "mp4",
                    "video/webm" => "webm",
                    "audio/mpeg" => "mp3",
                    "application/zip" => "zip",
                    _ => "bin",
                };
            }
            if (ext.Length > 10) ext = ext[..10];

            var mime = GuessMimeFromExt(ext);
            var safeFile = $"{Models.GenerateId("att")}.{ext}";
            var isImage = IsSafeInlineImageExt(ext);
            var displayName = string.IsNullOrWhiteSpace(origName) ? (isImage ? $"imagen.{ext}" : safeFile) : Path.GetFileName(origName);

            CacheAttachmentBounded(safeFile, bytes, mime);
            EnqueueBackground("guardando…", async () =>
            {
                using var bgStore = OpenStore();
                var bgCommit = await bgStore.SaveAttachmentAsync(safeFile, bytes, CancellationToken.None);
                await vaultLock.WaitAsync(CancellationToken.None);
                try
                {
                    if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                }
                finally { vaultLock.Release(); }
            });

            return Results.Ok(new
            {
                file = safeFile,
                url = $"/api/attachments/{safeFile}",
                contentType = mime,
                isImage,
                size = bytes.Length,
                filename = displayName,
                queued = true,
            });
        }));

        app.MapGet("/api/attachments/{file}", (string file, HttpContext ctx, CancellationToken ct) => HandleApiAsync(async () =>
        {
            var safeFile = Path.GetFileName(file);
            if (string.IsNullOrWhiteSpace(safeFile))
                return Results.NotFound(new { error = "Adjunto no encontrado" });

            var ext = Path.GetExtension(safeFile).TrimStart('.');
            var safeMime = GuessMimeFromExt(ext);
            var inlineSafe = IsSafeInlineImageExt(ext);

            void ApplyAttachmentHeaders()
            {
                ctx.Response.Headers.CacheControl = "private, max-age=86400";
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
                if (!inlineSafe)
                {
                    var sanitizedName = Regex.Replace(safeFile, @"[^A-Za-z0-9_.\-]", "_");
                    ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{sanitizedName}\"";
                }
            }

            if (attachmentCache.TryGetValue(safeFile, out var cachedAtt))
            {
                ApplyAttachmentHeaders();
                return Results.File(cachedAtt.Bytes, safeMime);
            }

            using var store = OpenStore();
            var bytes = await store.GetAttachmentAsync(safeFile, ct);
            if (bytes is null)
                return Results.NotFound(new { error = "Adjunto no encontrado" });

            CacheAttachmentBounded(safeFile, bytes, safeMime);
            ApplyAttachmentHeaders();
            return Results.File(bytes, safeMime);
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

        app.MapDelete("/api/bookmarks/{id}", (string id, bool? permanent, bool? async, CancellationToken ct) => HandleApiAsync(async () =>
        {
            await vaultLock.WaitAsync(ct);
            try
            {
                if (async == true)
                {
                    if (permanent == true)
                    {
                        if (bookmarkCache.TryGetValue(id, out var delBm))
                        {
                            foreach (var att in Models.ExtractAttachmentFilenames(delBm.Note))
                                attachmentCache.TryRemove(att, out _);
                        }
                        UpdateCachedItems([], newHeadSha: null, removePermanentId: id);
                        semanticIndex.Remove(id);
                    }
                    else if (cachedState?["items"] is JsonArray arr)
                    {
                        var items = JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(arr.ToJsonString(), JsonDefaults.Indented) ?? [];
                        var target = items.FirstOrDefault(i => i.Id == id);
                        if (target is not null) target.Trashed = true;
                        cachedState["items"] = JsonSerializer.SerializeToNode(items, JsonDefaults.Indented);
                        if (bookmarkCache.TryGetValue(id, out var cbm)) cbm.Trashed = true;
                    }
                    bool isPerm = permanent == true;
                    EnqueueBackground("eliminando…", async () =>
                    {
                        using var bgStore = OpenStore();
                        var bgCommit = await bgStore.DeleteBookmarkAsync(id, isPerm, CancellationToken.None);
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = bgCommit.CommitSha, bookmarkId = id });
                    });
                    return Results.Ok(new { id, permanent = isPerm, queued = true });
                }

                using var store = OpenStore();
                if (permanent == true && bookmarkCache.TryGetValue(id, out var syncDelBm))
                {
                    foreach (var att in Models.ExtractAttachmentFilenames(syncDelBm.Note))
                        attachmentCache.TryRemove(att, out _);
                }
                var commit = await store.DeleteBookmarkAsync(id, permanent == true, ct);
                if (permanent == true)
                {
                    semanticIndex.Remove(id);
                    UpdateCachedItems([], commit.CommitSha, removePermanentId: id);
                }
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
            var existingCollections = await store.GetCollectionsAsync(ct);
            var knownCols = existingCollections.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<CollectionItem>? updatedCollections = null;

            List<Bookmark> bms;
            string detectedFormat;
            if (lowerName.EndsWith(".csv"))
            {
                detectedFormat = "RaindropCsv";
                var (parsedBms, parsedCols) = Models.ParseRaindropCsvWithCollections(content, existingCollections);
                bms = parsedBms;
                if (parsedCols.Count > existingCollections.Count)
                    updatedCollections = parsedCols;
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

            // Skip duplicates already present in the vault by normalized URL (unless allowDuplicates=true)
            bool allowDuplicates = body["allowDuplicates"]?.GetValue<bool>() == true;
            int skippedDuplicates = 0;
            if (!allowDuplicates && bms.Count > 0)
            {
                var existingUrls = (await store.GetIndexAsync(ct))
                    .Where(i => !i.Trashed && !string.IsNullOrWhiteSpace(i.Url))
                    .Select(i => Models.NormalizeUrl(i.Url))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var deduped = new List<Bookmark>(bms.Count);
                foreach (var bm in bms)
                {
                    var norm = Models.NormalizeUrl(bm.Url);
                    if (!string.IsNullOrEmpty(norm) && !existingUrls.Add(norm))
                    {
                        skippedDuplicates++;
                        continue;
                    }
                    deduped.Add(bm);
                }
                bms = deduped;
            }

            if (body["autoOrganize"]?.GetValue<bool>() == true && bms.Count > 0)
            {
                var cfg = await store.GetConfigAsync(ct);
                var cols = updatedCollections ?? existingCollections;
                var allTags = (await store.GetIndexAsync(ct)).SelectMany(i => i.Tags).Distinct().ToList();
                foreach (var bm in bms)
                {
                    var prevCol = bm.CollectionId;
                    var sugg = await AgentEngine.OrganizeBookmarkAsync(bm, cols, allTags, cfg, ct);
                    AgentEngine.ApplyOrganize(bm, sugg);
                    if (!string.IsNullOrWhiteSpace(prevCol) && !prevCol.Equals("unsorted", StringComparison.OrdinalIgnoreCase))
                        bm.CollectionId = prevCol;
                    if (sugg.Embedding is { Length: > 0 })
                        semanticIndex.Upsert(bm.Id, SemanticIndex.HashText(SemanticIndex.BuildEmbeddingText(bm)), sugg.Embedding);
                }
            }

            var commit = bms.Count > 0
                ? await store.SaveBookmarksAsync(bms, collections: updatedCollections, message: $"import({detectedFormat}): {bms.Count} items from {Path.GetFileName(filename)}", ct: ct)
                : null;
            if (commit is not null)
            {
                if (updatedCollections is not null && cachedState is not null)
                    cachedState["collections"] = JsonSerializer.SerializeToNode(updatedCollections, JsonDefaults.Indented);
                UpdateCachedItems(bms, commit.CommitSha);
            }
            return Results.Ok(new { imported = bms.Count, skippedDuplicates, collectionsCreated = updatedCollections is null ? 0 : updatedCollections.Count - existingCollections.Count, format = detectedFormat, commit });
        }));

        app.MapPost("/api/files/classify", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var classifyRoot = Environment.GetEnvironmentVariable("TSUYU_CLASSIFY_ROOT")?.Trim();
            if (string.IsNullOrWhiteSpace(classifyRoot))
                throw new PrivacyException("Endpoint /api/files/classify deshabilitado en modo web (define TSUYU_CLASSIFY_ROOT para habilitarlo en un directorio acotado).");

            var canonicalRoot = Path.GetFullPath(classifyRoot);
            var rootWithSep = canonicalRoot.EndsWith(Path.DirectorySeparatorChar) ? canonicalRoot : canonicalRoot + Path.DirectorySeparatorChar;

            string ResolveConfinedPath(string input)
            {
                var full = Path.GetFullPath(Path.IsPathRooted(input) ? input : Path.Combine(canonicalRoot, input));
                if (!full.StartsWith(rootWithSep, StringComparison.Ordinal) && !string.Equals(full, canonicalRoot, StringComparison.Ordinal))
                    throw new PrivacyException("Ruta fuera de TSUYU_CLASSIFY_ROOT.");
                if (File.Exists(full))
                {
                    var target = new FileInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (target is not null && !target.StartsWith(rootWithSep, StringComparison.Ordinal))
                        throw new PrivacyException("Enlace simbólico fuera de TSUYU_CLASSIFY_ROOT.");
                }
                else if (Directory.Exists(full))
                {
                    var target = new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                    if (target is not null && !target.StartsWith(rootWithSep, StringComparison.Ordinal) && !string.Equals(target, canonicalRoot, StringComparison.Ordinal))
                        throw new PrivacyException("Enlace simbólico fuera de TSUYU_CLASSIFY_ROOT.");
                }
                return full;
            }

            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload JSON inválido");
            var path = body["path"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(path))
            {
                var safePath = ResolveConfinedPath(path);
                if (Directory.Exists(safePath))
                {
                    bool recursive = body["recursive"]?.GetValue<bool>() ?? false;
                    var plan = FileClassifier.OrganizeDirectoryPlan(safePath, recursive);
                    return Results.Ok(plan);
                }
                if (File.Exists(safePath))
                {
                    var single = await FileClassifier.ClassifyAsync(safePath, ct);
                    return Results.Ok(single);
                }
                throw new TsuyuException("Ruta no encontrada.");
            }
            if (body["paths"] is JsonArray arr)
            {
                var paths = arr.Select(x => x?.GetValue<string>() ?? "")
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(ResolveConfinedPath)
                    .ToList();
                var batch = await FileClassifier.ClassifyBatchAsync(paths, ct);
                return Results.Ok(batch);
            }
            throw new TsuyuException("Indica `path` (archivo o carpeta) o `paths` (array).");
        }));

        app.MapGet("/api/bookmarks/export", (string? format, CancellationToken ct) => HandleApiAsync(async () =>
        {
            var st = await GetOrLoadStateAsync(forceRefresh: false, ct);
            var items = st["items"] is JsonArray ia
                ? JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(ia.ToJsonString(), JsonDefaults.Indented) ?? []
                : new List<BookmarkIndexEntry>();
            var cols = st["collections"] is JsonArray ca
                ? JsonSerializer.Deserialize<List<CollectionItem>>(ca.ToJsonString(), JsonDefaults.Indented) ?? []
                : new List<CollectionItem>();
            return (format ?? "json").ToLowerInvariant() switch
            {
                "html" => Results.Content(Models.ExportNetscapeHtml(items, cols), "text/html; charset=utf-8"),
                "markdown" or "md" => Results.Content(Models.ExportMarkdown(items, cols), "text/markdown; charset=utf-8"),
                _ => Results.Content(JsonSerializer.Serialize(new { collections = cols, items }, JsonDefaults.Indented), "application/json"),
            };
        }));

        // ---- Config & Collections stored in private GitHub repo ----
        long configSaveSeq = 0;
        app.MapPut("/api/config", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var cfg = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                      ?? throw new TsuyuException("Config JSON inválida");
            bool runAsync = ctx.Request.Query["async"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);

            await vaultLock.WaitAsync(ct);
            try
            {
                var prevCfg = cachedState?["config"] as JsonObject;
                var wasEncoderEnabled = prevCfg is not null && AgentEngine.IsEncoderEnabled(prevCfg);
                var merged = Models.DeepMerge(Models.DefaultConfig(), cfg);
                var nowEncoderEnabled = AgentEngine.IsEncoderEnabled(merged);

                // Avoid redundant GitHub commits when the normalized config did not actually change
                if (prevCfg is not null &&
                    string.Equals(
                        Models.DeepMerge(Models.DefaultConfig(), prevCfg).ToJsonString(JsonDefaults.Compact),
                        merged.ToJsonString(JsonDefaults.Compact),
                        StringComparison.Ordinal))
                {
                    return Results.Ok(new { ok = true, unchanged = true });
                }

                if (cachedState is not null)
                {
                    cachedState["config"] = merged.DeepClone();
                    cachedStateAt = DateTimeOffset.UtcNow;
                }
                if (!wasEncoderEnabled && nowEncoderEnabled)
                {
                    var encUrl = AgentEngine.ResolveEncoderUrl(merged);
                    if (!string.IsNullOrEmpty(encUrl))
                    {
                        EnqueueBackground("preparando modelo CPU…", async () =>
                        {
                            if (await AgentEngine.WarmupEncoderAsync(encUrl, CancellationToken.None))
                            {
                                using var idxStore = OpenStore();
                                var active = (await idxStore.GetIndexAsync(CancellationToken.None)).Where(i => !i.Trashed).ToList();
                                await semanticIndex.IndexMissingAsync(encUrl, active, maxToEmbed: Math.Min(active.Count, 500), CancellationToken.None);
                            }
                        });
                    }
                }
                if (runAsync)
                {
                    var mySeq = Interlocked.Increment(ref configSaveSeq);
                    var snapshotCfg = merged.DeepClone().AsObject();
                    EnqueueBackground("guardando…", async () =>
                    {
                        // Coalesce burst updates: skip stale config writes if a newer one is already queued
                        if (Volatile.Read(ref configSaveSeq) != mySeq) return;
                        using var bgStore = OpenStore();
                        var bgCommit = await bgStore.SaveConfigAsync(snapshotCfg, "chore(config): update via tsuyu API", CancellationToken.None);
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = bgCommit.CommitSha });
                    });
                    return Results.Ok(new { queued = true });
                }

                Interlocked.Increment(ref configSaveSeq);
                using var store = OpenStore();
                var commit = await store.SaveConfigAsync(merged, "chore(config): update via tsuyu API", ct);
                if (cachedState is not null) cachedState["headSha"] = commit.CommitSha;
                return Results.Ok(new { commit });
            }
            finally { vaultLock.Release(); }
        }));

        app.MapPost("/api/collections", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Colección inválida");
            bool runAsync = body["async"]?.GetValue<bool>() ?? false;
            var col = JsonSerializer.Deserialize<CollectionItem>(body.ToJsonString(), JsonDefaults.Indented)
                      ?? throw new TsuyuException("Colección inválida");
            if (string.IsNullOrWhiteSpace(col.Id)) col.Id = Models.GenerateId("col");

            await vaultLock.WaitAsync(ct);
            try
            {
                var st = cachedState;
                List<CollectionItem> cols;
                if (st?["collections"] is JsonArray ca)
                    cols = JsonSerializer.Deserialize<List<CollectionItem>>(ca.ToJsonString(), JsonDefaults.Indented) ?? [];
                else
                {
                    using var loadStore = OpenStore();
                    cols = await loadStore.GetCollectionsAsync(ct);
                }
                cols.Add(col);
                if (cachedState is not null)
                {
                    cachedState["collections"] = JsonSerializer.SerializeToNode(cols, JsonDefaults.Indented);
                    cachedStateAt = DateTimeOffset.UtcNow;
                }

                if (runAsync)
                {
                    var colsCopy = JsonSerializer.Deserialize<List<CollectionItem>>(JsonSerializer.Serialize(cols, JsonDefaults.Compact), JsonDefaults.Compact)!;
                    EnqueueBackground("guardando…", async () =>
                    {
                        using var bgStore = OpenStore();
                        var bgCommit = await bgStore.SaveCollectionsAsync(colsCopy, $"collection: create {col.Id}", CancellationToken.None);
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = bgCommit.CommitSha });
                    });
                    return Results.Ok(new { collection = col, queued = true });
                }

                using var store = OpenStore();
                var commit = await store.SaveCollectionsAsync(cols, $"collection: create {col.Id}", ct);
                if (cachedState is not null) cachedState["headSha"] = commit.CommitSha;
                return Results.Ok(new { collection = col, commit });
            }
            finally { vaultLock.Release(); }
        }));

        app.MapPut("/api/collections/{id}", async (string id, HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject()
                       ?? throw new TsuyuException("Payload de colección inválido");
            bool runAsync = body["async"]?.GetValue<bool>() ?? false;

            await vaultLock.WaitAsync(ct);
            try
            {
                var st = cachedState;
                List<CollectionItem> cols;
                if (st?["collections"] is JsonArray ca)
                    cols = JsonSerializer.Deserialize<List<CollectionItem>>(ca.ToJsonString(), JsonDefaults.Indented) ?? [];
                else
                {
                    using var loadStore = OpenStore();
                    cols = await loadStore.GetCollectionsAsync(ct);
                }

                var col = cols.FirstOrDefault(c => string.Equals(c.Id, id, StringComparison.OrdinalIgnoreCase))
                          ?? throw new TsuyuException($"Colección no encontrada: {id}");

                if (body["title"]?.GetValue<string>() is string t && !string.IsNullOrWhiteSpace(t)) col.Title = t.Trim();
                if (body["icon"]?.GetValue<string>() is string ic && !string.IsNullOrWhiteSpace(ic)) col.Icon = ic.Trim().ToUpperInvariant();
                if (body["pill"]?.GetValue<string>() is string pl && !string.IsNullOrWhiteSpace(pl)) col.Pill = pl.Trim().ToLowerInvariant();
                if (body["description"]?.GetValue<string>() is string desc) col.Description = desc.Trim();

                if (cachedState is not null)
                {
                    cachedState["collections"] = JsonSerializer.SerializeToNode(cols, JsonDefaults.Indented);
                    cachedStateAt = DateTimeOffset.UtcNow;
                }

                if (runAsync)
                {
                    var colsCopy = JsonSerializer.Deserialize<List<CollectionItem>>(JsonSerializer.Serialize(cols, JsonDefaults.Compact), JsonDefaults.Compact)!;
                    EnqueueBackground("guardando…", async () =>
                    {
                        using var bgStore = OpenStore();
                        var bgCommit = await bgStore.SaveCollectionsAsync(colsCopy, $"collection: update {col.Id}", CancellationToken.None);
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = bgCommit.CommitSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = bgCommit.CommitSha });
                    });
                    return Results.Ok(new { collection = col, queued = true });
                }

                using var store = OpenStore();
                var commit = await store.SaveCollectionsAsync(cols, $"collection: update {col.Id}", ct);
                if (cachedState is not null) cachedState["headSha"] = commit.CommitSha;
                return Results.Ok(new { collection = col, commit });
            }
            finally { vaultLock.Release(); }
        }));

        app.MapDelete("/api/collections/{id}", (string id, bool? async, CancellationToken ct) => HandleApiAsync(async () =>
        {
            await vaultLock.WaitAsync(ct);
            try
            {
                var st = cachedState;
                List<CollectionItem> cols;
                if (st?["collections"] is JsonArray ca)
                    cols = JsonSerializer.Deserialize<List<CollectionItem>>(ca.ToJsonString(), JsonDefaults.Indented) ?? [];
                else
                {
                    using var loadStore = OpenStore();
                    cols = await loadStore.GetCollectionsAsync(ct);
                }

                var removedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { id };
                bool grew = true;
                while (grew)
                {
                    grew = false;
                    foreach (var c in cols)
                    {
                        if (!string.IsNullOrEmpty(c.ParentId) && removedIds.Contains(c.ParentId) && removedIds.Add(c.Id))
                            grew = true;
                    }
                }

                var remaining = cols.Where(c => !removedIds.Contains(c.Id)).ToList();
                var affectedIds = new List<string>();
                if (cachedState is not null)
                {
                    cachedState["collections"] = JsonSerializer.SerializeToNode(remaining, JsonDefaults.Indented);
                    if (cachedState["items"] is JsonArray ia)
                    {
                        var entries = JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(ia.ToJsonString(), JsonDefaults.Indented) ?? [];
                        foreach (var e in entries)
                        {
                            if (removedIds.Contains(e.CollectionId))
                            {
                                e.CollectionId = "unsorted";
                                affectedIds.Add(e.Id);
                            }
                        }
                        cachedState["items"] = JsonSerializer.SerializeToNode(entries, JsonDefaults.Indented);
                    }
                    foreach (var aid in affectedIds)
                    {
                        if (bookmarkCache.TryGetValue(aid, out var cbm)) cbm.CollectionId = "unsorted";
                    }
                    cachedStateAt = DateTimeOffset.UtcNow;
                }

                if (async == true)
                {
                    var remainingCopy = JsonSerializer.Deserialize<List<CollectionItem>>(JsonSerializer.Serialize(remaining, JsonDefaults.Compact), JsonDefaults.Compact)!;
                    EnqueueBackground("eliminando…", async () =>
                    {
                        using var bgStore = OpenStore();
                        var commitCol = await bgStore.SaveCollectionsAsync(remainingCopy, $"collection: delete {id}", CancellationToken.None);
                        string lastSha = commitCol.CommitSha;
                        if (affectedIds.Count > 0)
                        {
                            var toSave = new List<Bookmark>();
                            foreach (var aid in affectedIds)
                            {
                                var bm = bookmarkCache.TryGetValue(aid, out var memBm) ? memBm : await bgStore.GetBookmarkAsync(aid, CancellationToken.None);
                                if (bm is not null)
                                {
                                    bm.CollectionId = "unsorted";
                                    toSave.Add(bm);
                                }
                            }
                            if (toSave.Count > 0)
                            {
                                var commitBm = await bgStore.SaveBookmarksAsync(toSave, message: $"collection: unassign from deleted {id}", ct: CancellationToken.None);
                                lastSha = commitBm.CommitSha;
                            }
                        }
                        await vaultLock.WaitAsync(CancellationToken.None);
                        try
                        {
                            if (cachedState is not null) cachedState["headSha"] = lastSha;
                        }
                        finally { vaultLock.Release(); }
                        BroadcastEvent(new { type = "state_updated", headSha = lastSha });
                    });
                    return Results.Ok(new { id, removed = removedIds.Count, reassigned = affectedIds.Count, queued = true });
                }

                using var store = OpenStore();
                var commit = await store.SaveCollectionsAsync(remaining, $"collection: delete {id}", ct);
                string finalSha = commit.CommitSha;
                var idx = await store.GetIndexAsync(ct);
                var toUpdate = new List<Bookmark>();
                foreach (var entry in idx.Where(i => removedIds.Contains(i.CollectionId)))
                {
                    var bm = await store.GetBookmarkAsync(entry.Id, ct);
                    if (bm is not null)
                    {
                        bm.CollectionId = "unsorted";
                        toUpdate.Add(bm);
                    }
                }
                if (toUpdate.Count > 0)
                {
                    var bmCommit = await store.SaveBookmarksAsync(toUpdate, message: $"collection: unassign from deleted {id}", ct: ct);
                    finalSha = bmCommit.CommitSha;
                    UpdateCachedItems(toUpdate, finalSha);
                }
                else if (cachedState is not null)
                {
                    cachedState["headSha"] = finalSha;
                }
                return Results.Ok(new { id, removed = removedIds.Count, reassigned = toUpdate.Count, headSha = finalSha });
            }
            finally { vaultLock.Release(); }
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

        app.MapGet("/api/search", async (string? q, int? limit, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var query = (q ?? "").Trim();
            if (query.Length > 512) query = query[..512];
            var maxHits = Math.Clamp(limit ?? 40, 1, 100);
            if (string.IsNullOrEmpty(query))
                return Results.Ok(new { query = "", semantic = false, matches = Array.Empty<object>() });

            using var store = OpenStore();
            var stateObj = cachedState ?? await store.PullStateAsync(ct);
            var cfg = stateObj["config"] as JsonObject ?? await store.GetConfigAsync(ct);
            var index = stateObj["items"] is JsonArray idxArr
                ? JsonSerializer.Deserialize<List<BookmarkIndexEntry>>(idxArr.ToJsonString(), JsonDefaults.Indented) ?? []
                : await store.GetIndexAsync(ct);
            var active = index.Where(i => !i.Trashed).ToList();

            IReadOnlyDictionary<string, float>? semScores = null;
            var encoderUrl = AgentEngine.IsEncoderEnabled(cfg) ? AgentEngine.ResolveEncoderUrl(cfg) : null;
            if (!string.IsNullOrEmpty(encoderUrl))
            {
                await semanticIndex.IndexMissingAsync(encoderUrl, active, maxToEmbed: 32, ct);
                var qVecs = await AgentEngine.EmbedTextsAsync(encoderUrl, [query], mode: "query", ct);
                if (qVecs is { Count: 1 })
                    semScores = semanticIndex.ScoreCandidates(qVecs[0], active.Select(a => a.Id));
            }

            var matches = SemanticIndex.HybridRank(query, active, semScores, limit: maxHits);
            return Results.Ok(new
            {
                query,
                semantic = semScores is not null,
                indexedCount = semanticIndex.Count,
                matches,
            });
        }));

        app.MapPost("/api/search/reindex", async (CancellationToken ct) => await HandleApiAsync(async () =>
        {
            using var store = OpenStore();
            var cfg = await store.GetConfigAsync(ct);
            var encoderUrl = AgentEngine.ResolveEncoderUrl(cfg);
            if (string.IsNullOrEmpty(encoderUrl))
                throw new TsuyuException("El encoder semántico no está disponible en este servidor (TSUYU_ENCODER_URL).");
            if (!AgentEngine.IsEncoderEnabled(cfg))
                throw new TsuyuException("El encoder semántico está desactivado en Configuración.");

            await AgentEngine.WarmupEncoderAsync(encoderUrl, ct);
            var active = (await store.GetIndexAsync(ct)).Where(i => !i.Trashed).ToList();
            semanticIndex.PruneDeleted(active.Select(a => a.Id).ToHashSet(StringComparer.Ordinal));
            var newlyIndexed = await semanticIndex.IndexMissingAsync(encoderUrl, active, maxToEmbed: Math.Min(active.Count, 2000), ct);
            return Results.Ok(new { ok = true, newlyIndexed, totalIndexed = semanticIndex.Count, totalActive = active.Count });
        }));

        app.MapPost("/api/encoder/warmup", async (CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var encoderUrl = AgentEngine.ResolveEncoderUrl(null);
            if (string.IsNullOrEmpty(encoderUrl))
                throw new TsuyuException("El encoder semántico no está disponible en este servidor (TSUYU_ENCODER_URL).");
            var ok = await AgentEngine.WarmupEncoderAsync(encoderUrl, ct);
            if (!ok)
                throw new TsuyuException("No se pudo iniciar o descargar el modelo en tsuyu-encoder.");
            return Results.Ok(new { ok = true, warmedUp = true });
        }));

        app.MapPost("/api/agent/ask", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject();
            using var store = OpenStore();
            var cfg = await store.GetConfigAsync(ct);
            var res = await AgentEngine.AskVaultAsync(
                store,
                body["question"]?.GetValue<string>() ?? "",
                body["limit"]?.GetValue<int>() ?? 8,
                semanticIndex,
                cfg,
                ct);
            return Results.Content(res.ToJsonString(JsonDefaults.Compact), "application/json");
        }));

        app.MapPost("/api/fetch-metadata", async (HttpContext ctx, CancellationToken ct) => await HandleApiAsync(async () =>
        {
            var body = (await JsonNode.ParseAsync(ctx.Request.Body, cancellationToken: ct))?.AsObject() ?? new JsonObject();
            var url = body["url"]?.GetValue<string>() ?? throw new TsuyuException("Falta url");
            var norm = Models.NormalizeUrl(url);
            if (!MetadataFetcher.IsSafeExternalUrl(norm))
                throw new TsuyuException("URL bloqueada por política de seguridad (solo se permiten URLs públicas http/https).");
            var meta = await MetadataFetcher.FetchAsync(norm, body["snapshot"]?.GetValue<bool>() ?? false, ct);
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
        // Auto-initialize vault on container startup if configured and TSUYU_AUTO_INIT=true
        var autoInit = Environment.GetEnvironmentVariable("TSUYU_AUTO_INIT");
        var startupSettings = RuntimeSettings.LoadEffective();
        if (!startupSettings.IsConfigured)
        {
            Console.WriteLine("tsuyu: sin configurar todavía — abre la web para completar el asistente inicial.");
        }
        else if (string.Equals(autoInit, "true", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var store = startupSettings.CreateStore();
                var init = await store.InitVaultAsync(createIfMissing: true);
                Console.WriteLine($"tsuyu vault ready: {init["repo"]} (mode={store.StorageKind}, initialized={init["initialized"]})");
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
