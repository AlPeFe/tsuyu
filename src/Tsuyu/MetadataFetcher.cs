using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Tsuyu;

public sealed class PageMetadata
{
    public string Url { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Title { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string Cover { get; set; } = "";
    public string Favicon { get; set; } = "";
    public string Type { get; set; } = "link";
    public string? SnapshotMarkdown { get; set; }
    public int? Status { get; set; }
    public string? FetchError { get; set; }
    public string Source { get; set; } = "web";
    public string? Author { get; set; }
    public List<string> SuggestedTags { get; set; } = [];
}

public static class MetadataFetcher
{
    private static readonly HttpClient Http = CreateSafeHttpClient();

    private static HttpClient CreateSafeHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 5,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                if (IsDisallowedHostname(host))
                    throw new HttpRequestException($"Blocked SSRF host: {host}");

                IPAddress[] addresses;
                if (IPAddress.TryParse(host, out var literalIp))
                {
                    addresses = [literalIp];
                }
                else
                {
                    addresses = await Dns.GetHostAddressesAsync(host, ct);
                }

                if (addresses.Length == 0)
                    throw new HttpRequestException($"DNS resolution returned no addresses for {host}");

                foreach (var addr in addresses)
                {
                    if (IsDisallowedIp(addr))
                        throw new HttpRequestException($"Blocked SSRF target IP ({addr}) for host {host}");
                }

                Exception? lastEx = null;
                foreach (var addr in addresses)
                {
                    var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                    {
                        NoDelay = true,
                    };
                    try
                    {
                        await socket.ConnectAsync(addr, context.DnsEndPoint.Port, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch (Exception ex)
                    {
                        socket.Dispose();
                        lastEx = ex;
                    }
                }
                throw lastEx ?? new HttpRequestException($"Could not connect to {host}");
            },
        };

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0 tsuyu/1.0");
        return client;
    }

    public static bool IsDisallowedHostname(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (h is "localhost" or "localhost.localdomain" or "ip6-localhost" or "ip6-loopback" or "host.docker.internal" or "metadata.google.internal")
            return true;
        if (h.EndsWith(".local", StringComparison.Ordinal) ||
            h.EndsWith(".internal", StringComparison.Ordinal) ||
            h.EndsWith(".localhost", StringComparison.Ordinal))
            return true;
        if (!IPAddress.TryParse(h, out _) && !h.Contains('.'))
            return true;
        return false;
    }

    public static bool IsDisallowedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) ||
            ip.Equals(IPAddress.None) || ip.Equals(IPAddress.IPv6None))
            return true;

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 0) return true;                                       // 0.0.0.0/8
            if (b[0] == 10) return true;                                      // 10.0.0.0/8 (RFC1918)
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;        // 100.64.0.0/10 (CGNAT)
            if (b[0] == 127) return true;                                     // 127.0.0.0/8 (Loopback)
            if (b[0] == 169 && b[1] == 254) return true;                      // 169.254.0.0/16 (Link-Local / IMDS)
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;         // 172.16.0.0/12 (RFC1918)
            if (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) return true;
            if (b[0] == 192 && b[1] == 168) return true;                      // 192.168.0.0/16 (RFC1918)
            if (b[0] == 198 && (b[1] == 18 || b[1] == 19)) return true;       // 198.18.0.0/15 (Benchmark)
            if (b[0] >= 224) return true;                                     // Multicast & Reserved
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6Teredo)
                return true;
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;                           // fc00::/7 (Unique Local)
            return false;
        }

        return true;
    }

    public static bool IsSafeExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("http" or "https")) return false;
        if (IsDisallowedHostname(uri.Host)) return false;
        if (IPAddress.TryParse(uri.Host, out var ip) && IsDisallowedIp(ip)) return false;
        return true;
    }

    public static async Task<PageMetadata> FetchAsync(string url, bool includeSnapshot = false, CancellationToken ct = default)
    {
        var norm = Models.NormalizeUrl(url);
        var domain = Models.ExtractDomain(norm);
        var socialPlatform = SocialExtractors.DetectSocialPlatform(norm);
        var meta = new PageMetadata
        {
            Url = norm,
            Domain = domain,
            Title = string.IsNullOrEmpty(domain) ? norm : domain,
            Favicon = string.IsNullOrEmpty(domain) ? "" : $"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(domain)}&sz=64",
            Type = Models.InferTypeFromUrl(norm),
            Source = socialPlatform,
        };

        if (!IsSafeExternalUrl(norm))
        {
            meta.FetchError = "URL bloqueada por política de seguridad (solo se permiten URLs públicas http/https).";
            return meta;
        }

        SocialMetadata? social = null;
        if (socialPlatform != "web")
        {
            social = await SocialExtractors.TryExtractAsync(norm, includeSnapshot, ct);
            if (social is not null)
            {
                if (!string.IsNullOrWhiteSpace(social.Title)) meta.Title = social.Title;
                if (!string.IsNullOrWhiteSpace(social.Excerpt)) meta.Excerpt = social.Excerpt;
                if (!string.IsNullOrWhiteSpace(social.Cover)) meta.Cover = social.Cover;
                if (!string.IsNullOrWhiteSpace(social.Type)) meta.Type = social.Type;
                if (!string.IsNullOrWhiteSpace(social.Author)) meta.Author = social.Author;
                if (social.SuggestedTags.Count > 0) meta.SuggestedTags = [.. social.SuggestedTags];
                if (!string.IsNullOrWhiteSpace(social.SnapshotMarkdown)) meta.SnapshotMarkdown = social.SnapshotMarkdown;

                bool hasRichSocial = !string.IsNullOrWhiteSpace(social.Title) &&
                                     (!string.IsNullOrWhiteSpace(social.Excerpt) || !string.IsNullOrWhiteSpace(social.Cover));
                if (hasRichSocial && (!includeSnapshot || !string.IsNullOrWhiteSpace(social.SnapshotMarkdown)))
                    return meta;
            }
        }

        try
        {
            using var resp = await Http.GetAsync(norm, HttpCompletionOption.ResponseHeadersRead, ct);
            meta.Status = (int)resp.StatusCode;
            var ctype = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
            if (ctype.StartsWith("image/")) { meta.Type = "image"; meta.Cover = norm; return meta; }
            if (ctype.Contains("pdf")) { meta.Type = "document"; return meta; }

            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            var buf = new byte[512 * 1024];
            int total = 0, read;
            while (total < buf.Length && (read = await stream.ReadAsync(buf.AsMemory(total, buf.Length - total), ct)) > 0)
                total += read;

            ParseHtml(Encoding.UTF8.GetString(buf, 0, total), norm, meta, includeSnapshot, preserveSocial: social is not null);
        }
        catch (Exception ex) { meta.FetchError = ex.Message; }

        return meta;
    }

    private static void ParseHtml(string html, string baseUrl, PageMetadata meta, bool includeSnapshot, bool preserveSocial = false)
    {
        string FindMeta(params string[] keys)
        {
            foreach (var key in keys)
            {
                var p1 = $@"<meta[^>]+(?:property|name)\s*=\s*[""']{Regex.Escape(key)}[""'][^>]+content\s*=\s*[""']([^""']+)[""']";
                var m = Regex.Match(html, p1, RegexOptions.IgnoreCase);
                if (!m.Success)
                {
                    var p2 = $@"<meta[^>]+content\s*=\s*[""']([^""']+)[""'][^>]+(?:property|name)\s*=\s*[""']{Regex.Escape(key)}[""']";
                    m = Regex.Match(html, p2, RegexOptions.IgnoreCase);
                }
                if (m.Success) return WebUtility.HtmlDecode(m.Groups[1].Value).Trim();
            }
            return "";
        }

        var ogTitle = FindMeta("og:title", "twitter:title");
        if (string.IsNullOrEmpty(ogTitle))
        {
            var tm = Regex.Match(html, @"<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (tm.Success) ogTitle = WebUtility.HtmlDecode(tm.Groups[1].Value).Trim();
        }
        bool hasDefaultTitle = string.IsNullOrWhiteSpace(meta.Title) || meta.Title == meta.Domain || meta.Title == meta.Url;
        if (!string.IsNullOrEmpty(ogTitle) && (!preserveSocial || hasDefaultTitle))
            meta.Title = Regex.Replace(Regex.Replace(ogTitle, "<[^>]+>", " "), @"\s+", " ").Trim();

        var desc = FindMeta("og:description", "twitter:description", "description");
        if (!string.IsNullOrEmpty(desc) && (!preserveSocial || string.IsNullOrWhiteSpace(meta.Excerpt)))
        {
            desc = Regex.Replace(Regex.Replace(desc, "<[^>]+>", " "), @"\s+", " ").Trim();
            meta.Excerpt = desc.Length > 400 ? desc[..400] : desc;
        }

        var cover = FindMeta("og:image", "twitter:image");
        if (string.IsNullOrEmpty(cover))
        {
            // Automatic YouTube high-res thumbnail extraction
            var yt = Regex.Match(baseUrl, @"(?:youtube\.com/watch\?.*?v=|youtu\.be/|youtube\.com/shorts/)([a-zA-Z0-9_-]{11})", RegexOptions.IgnoreCase);
            if (yt.Success) cover = $"https://i.ytimg.com/vi/{yt.Groups[1].Value}/hqdefault.jpg";
        }
        if (!string.IsNullOrEmpty(cover) && (!preserveSocial || string.IsNullOrWhiteSpace(meta.Cover)) && Uri.TryCreate(new Uri(baseUrl), cover, out var coverUri))
            meta.Cover = coverUri.ToString();

        var iconMatch = Regex.Match(html, @"<link[^>]+rel\s*=\s*[""'][^""']*icon[^""']*[""'][^>]+href\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
        if (iconMatch.Success && Uri.TryCreate(new Uri(baseUrl), iconMatch.Groups[1].Value, out var iconUri))
            meta.Favicon = iconUri.ToString();

        if (!preserveSocial || meta.Type == "link")
            meta.Type = Models.InferTypeFromUrl(baseUrl, FindMeta("og:type"));

        if (includeSnapshot && (!preserveSocial || string.IsNullOrWhiteSpace(meta.SnapshotMarkdown)))
        {
            var cleaned = Regex.Replace(html, @"<(script|style|noscript|svg|nav|footer)[^>]*>.*?</\1>", " ", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var blocks = new List<string>();
            foreach (Match bm in Regex.Matches(cleaned, @"<(h[1-3]|p|blockquote|li)[^>]*>(.*?)</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            {
                var tag = bm.Groups[1].Value.ToLowerInvariant();
                var text = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(bm.Groups[2].Value, "<[^>]+>", " ")), @"\s+", " ").Trim();
                if (text.Length < 12 && !tag.StartsWith('h')) continue;
                blocks.Add(tag switch
                {
                    "h1" => $"# {text}",
                    "h2" => $"## {text}",
                    "h3" => $"### {text}",
                    "blockquote" => $"> {text}",
                    "li" => $"- {text}",
                    _ => text,
                });
                if (blocks.Count >= 120) break;
            }
            if (blocks.Count > 0)
            {
                meta.SnapshotMarkdown =
                    $"# {meta.Title}\n\n- **URL**: {meta.Url}\n- **Dominio**: {meta.Domain}\n\n---\n\n" +
                    string.Join("\n\n", blocks) + "\n";
            }
        }
    }

    /// <summary>
    /// Downloads a compact thumbnail image from either `coverUrl` or a screenshot endpoint (`TSUYU_SCREENSHOT_URL`)
    /// so every bookmark gets a persistent mini-capture stored in `thumbnails/&lt;id&gt;.jpg` inside the private repo.
    /// </summary>
    public static async Task<(byte[] Bytes, string Ext)?> CaptureThumbnailAsync(
        string pageUrl, string? coverUrl = null, CancellationToken ct = default)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(coverUrl))
            candidates.Add(coverUrl.Trim());

        var tpl = Environment.GetEnvironmentVariable("TSUYU_SCREENSHOT_URL");
        if (tpl is null)
            tpl = "https://image.thum.io/get/width/480/crop/300/noanimate/{url}";

        if (!string.IsNullOrWhiteSpace(tpl) && !tpl.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var shotUrl = tpl.Contains("{url_encoded}")
                ? tpl.Replace("{url_encoded}", Uri.EscapeDataString(pageUrl))
                : tpl.Replace("{url}", pageUrl);
            candidates.Add(shotUrl);
        }

        const int maxBytes = 400 * 1024;
        foreach (var target in candidates)
        {
            if (!IsSafeExternalUrl(target)) continue;
            try
            {
                using var resp = await Http.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var ctype = resp.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() ?? "";
                if (!ctype.StartsWith("image/")) continue;

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var ms = new MemoryStream();
                var buf = new byte[16384];
                int read;
                while ((read = await stream.ReadAsync(buf, ct)) > 0)
                {
                    if (ms.Length + read > maxBytes) { ms.SetLength(0); break; }
                    ms.Write(buf, 0, read);
                }
                if (ms.Length < 256) continue;

                var ext = ctype.Contains("png") ? "png" : ctype.Contains("webp") ? "webp" : "jpg";
                return (ms.ToArray(), ext);
            }
            catch { }
        }
        return null;
    }

    public static byte[]? DecodeDataUrlOrBase64(string? raw, out string ext)
    {
        ext = "jpg";
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim();
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = s.IndexOf(',');
            if (comma < 0) return null;
            var header = s[..comma].ToLowerInvariant();
            if (header.Contains("image/png")) ext = "png";
            else if (header.Contains("image/webp")) ext = "webp";
            s = s[(comma + 1)..];
        }
        try
        {
            var bytes = Convert.FromBase64String(s);
            return bytes.Length is >= 128 and <= 500 * 1024 ? bytes : null;
        }
        catch { return null; }
    }

    public static async Task<(bool Alive, string Status)> CheckAliveAsync(string url, CancellationToken ct = default)
    {
        if (!IsSafeExternalUrl(url))
            return (false, "blocked");
        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var resp = await Http.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode is 403 or 405)
            {
                using var getResp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                return ((int)getResp.StatusCode < 400, ((int)getResp.StatusCode).ToString());
            }
            return ((int)resp.StatusCode < 400, ((int)resp.StatusCode).ToString());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
