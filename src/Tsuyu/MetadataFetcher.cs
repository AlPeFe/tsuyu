using System.Net;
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
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    static MetadataFetcher()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0 tsuyu/1.0");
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
            Favicon = string.IsNullOrEmpty(domain) ? "" : $"https://www.google.com/s2/favicons?domain={domain}&sz=64",
            Type = Models.InferTypeFromUrl(norm),
            Source = socialPlatform,
        };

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
