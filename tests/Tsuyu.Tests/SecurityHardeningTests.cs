using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace Tsuyu.Tests;

public class SecurityHardeningTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8765/api/health", false)]
    [InlineData("http://localhost:8080/", false)]
    [InlineData("http://[::1]:8080/", false)]
    [InlineData("http://[::ffff:127.0.0.1]/", false)]
    [InlineData("http://169.254.169.254/latest/meta-data/", false)]
    [InlineData("http://10.0.0.1/admin", false)]
    [InlineData("http://192.168.1.223:8765/", false)]
    [InlineData("http://172.16.0.5/", false)]
    [InlineData("http://100.64.0.1/", false)]
    [InlineData("http://tsuyu-encoder:8081/health", false)]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("https://example.com/article", true)]
    [InlineData("https://github.com/AlPeFe/tsuyu", true)]
    public void IsSafeExternalUrl_BlocksInternalAndDangerousTargets(string url, bool expected)
    {
        Assert.Equal(expected, MetadataFetcher.IsSafeExternalUrl(url));
    }

    [Fact]
    public async Task WebServer_EnforcesSecurityHardeningEndToEnd()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"tsuyu-sec-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        const string secretKey = "test-super-secret-api-key-12345";
        var port = Random.Shared.Next(32000, 48000);

        await using var app = WebServer.BuildApp(
            webRoot: Path.Combine(tmpDir, "web"),
            host: "127.0.0.1",
            port: port,
            apiKeyOverride: secretKey,
            dataDirOverride: tmpDir);

        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        try
        {
            // 1. Unauthenticated /api/health hides sensitive repo/storage details
            var pubHealth = await http.GetAsync("/api/health");
            Assert.Equal(HttpStatusCode.OK, pubHealth.StatusCode);
            Assert.Equal("nosniff", pubHealth.Headers.GetValues("X-Content-Type-Options").First());
            Assert.Equal("DENY", pubHealth.Headers.GetValues("X-Frame-Options").First());
            Assert.Equal("no-referrer", pubHealth.Headers.GetValues("Referrer-Policy").First());
            var pubJson = JsonNode.Parse(await pubHealth.Content.ReadAsStringAsync())!.AsObject();
            Assert.True(pubJson["authRequired"]!.GetValue<bool>());
            Assert.Null(pubJson["repo"]);

            // 2. Strict CORS does NOT reflect arbitrary third-party origins, but allows moz-extension://
            using var evilReq = new HttpRequestMessage(HttpMethod.Get, "/api/health");
            evilReq.Headers.Add("Origin", "https://evil.example");
            var evilResp = await http.SendAsync(evilReq);
            Assert.False(evilResp.Headers.Contains("Access-Control-Allow-Origin"));

            using var extReq = new HttpRequestMessage(HttpMethod.Get, "/api/health");
            extReq.Headers.Add("Origin", "moz-extension://1234-5678");
            var extResp = await http.SendAsync(extReq);
            Assert.Equal("moz-extension://1234-5678", extResp.Headers.GetValues("Access-Control-Allow-Origin").First());

            // 3. /api/setup/local requires auth when API key is env-locked (prevents first-run hijack)
            var unauthedSetup = await http.PostAsync("/api/setup/local", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthedSetup.StatusCode);

            // Attach valid Bearer token for authenticated tests
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);

            // 4. /api/setup/local rejects paths escaping dataDir
            var escapeResp = await http.PostAsync("/api/setup/local",
                new StringContent("""{"localPath":"/tmp/tsuyu-escape-attempt"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, escapeResp.StatusCode);

            // Initialize local vault cleanly inside dataDir (and ensure apiKey cannot overwrite env-locked key)
            var initResp = await http.PostAsync("/api/setup/local",
                new StringContent("""{"apiKey":"attacker-override"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, initResp.StatusCode);

            // Verify env-locked key is still required (override was ignored)
            using var checkAuth = new HttpClient { BaseAddress = http.BaseAddress };
            checkAuth.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "attacker-override");
            Assert.Equal(HttpStatusCode.Unauthorized, (await checkAuth.GetAsync("/api/state")).StatusCode);

            // 5. /api/fetch-metadata blocks SSRF internal targets
            var ssrfResp = await http.PostAsync("/api/fetch-metadata",
                new StringContent("""{"url":"http://127.0.0.1:8765/api/health"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, ssrfResp.StatusCode);

            // 6. /api/files/classify is disabled by default over HTTP (403)
            var classifyResp = await http.PostAsync("/api/files/classify",
                new StringContent("""{"path":"/etc/passwd"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Forbidden, classifyResp.StatusCode);

            // 7. SVG / HTML attachments cannot execute inline XSS (forced octet-stream + attachment + CSP sandbox)
            var svgB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>"));
            var upResp = await http.PostAsync("/api/attachments",
                new StringContent($$"""{"filename":"evil.svg","contentType":"text/html","dataBase64":"{{svgB64}}"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, upResp.StatusCode);
            var upJson = JsonNode.Parse(await upResp.Content.ReadAsStringAsync())!.AsObject();
            Assert.False(upJson["isImage"]!.GetValue<bool>());
            var attUrl = upJson["url"]!.GetValue<string>();

            var getAtt = await http.GetAsync(attUrl);
            Assert.Equal(HttpStatusCode.OK, getAtt.StatusCode);
            Assert.Equal("application/octet-stream", getAtt.Content.Headers.ContentType?.MediaType);
            Assert.Contains("attachment", getAtt.Content.Headers.ContentDisposition?.ToString() ?? "");
            Assert.Contains("sandbox", getAtt.Headers.GetValues("Content-Security-Policy").First());
            Assert.Equal("nosniff", getAtt.Headers.GetValues("X-Content-Type-Options").First());
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
