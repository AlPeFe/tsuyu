using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tsuyu;

public sealed class SocialMetadata
{
    public string Source { get; set; } = "web";
    public string? Title { get; set; }
    public string? Excerpt { get; set; }
    public string? Cover { get; set; }
    public string? Type { get; set; }
    public string? Author { get; set; }
    public string? PublishedAt { get; set; }
    public List<string> SuggestedTags { get; set; } = [];
    public string? SnapshotMarkdown { get; set; }
}

public static class SocialExtractors
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true })
    {
        Timeout = TimeSpan.FromSeconds(12),
    };

    private static readonly Regex UrlRegex = new(
        @"https?://[^\s<>""]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HashtagRegex = new(
        @"(?<![\w/&#])#([\p{L}\p{N}_]{2,40})",
        RegexOptions.Compiled);

    private static readonly Regex TweetUrlRegex = new(
        @"^/(?:(?<user>[A-Za-z0-9_]{1,30})/status|i/web/status|i/status)/(?<id>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex YouTubeIdRegex = new(
        @"(?:youtube\.com/(?:watch\?.*?v=|shorts/|live/|embed/)|youtu\.be/)([a-zA-Z0-9_-]{11})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly TimeSpan YtDlpTimeout = TimeSpan.FromSeconds(12);

    static SocialExtractors()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0 tsuyu/1.0");
    }

    public static string DetectSocialPlatform(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "web";
        var norm = Models.NormalizeUrl(url);
        if (!Uri.TryCreate(norm, UriKind.Absolute, out var uri)) return "web";
        var host = uri.Host.ToLowerInvariant();

        if (MatchesDomain(host, "x.com", "twitter.com", "fxtwitter.com", "vxtwitter.com", "fixupx.com"))
            return "x";
        if (MatchesDomain(host, "tiktok.com", "vm.tiktok.com", "vt.tiktok.com"))
            return "tiktok";
        if (MatchesDomain(host, "instagram.com", "instagr.am"))
            return "instagram";
        if (MatchesDomain(host, "youtube.com", "youtu.be"))
            return "youtube";

        return "web";
    }

    public static (string? Url, string RemainingText) ExtractUrlFromSharedText(string? sharedText, string? explicitUrl = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitUrl))
        {
            var explicitMatch = UrlRegex.Match(explicitUrl);
            if (explicitMatch.Success)
            {
                var found = TrimTrailingUrlPunctuation(explicitMatch.Value);
                var noteFromExplicit = StripUrlFromText(explicitUrl, explicitMatch.Index, explicitMatch.Length);
                var combined = JoinNonEmpty(sharedText?.Trim(), noteFromExplicit);
                return (found, combined);
            }
        }

        if (string.IsNullOrWhiteSpace(sharedText))
            return (null, "");

        var match = UrlRegex.Match(sharedText);
        if (!match.Success)
            return (null, NormalizeInlineWhitespace(sharedText));

        var rawUrl = match.Value;
        var cleanUrl = TrimTrailingUrlPunctuation(rawUrl);
        var trimmedTail = rawUrl[cleanUrl.Length..];

        var before = sharedText[..match.Index];
        var after = trimmedTail + sharedText[(match.Index + match.Length)..];
        var remaining = NormalizeInlineWhitespace($"{before} {after}");
        return (cleanUrl, remaining);
    }

    public static (string? User, string? TweetId) ExtractTweetInfo(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return (null, null);
        var norm = Models.NormalizeUrl(url);
        if (!Uri.TryCreate(norm, UriKind.Absolute, out var uri)) return (null, null);
        var m = TweetUrlRegex.Match(uri.AbsolutePath);
        if (!m.Success) return (null, null);
        var user = m.Groups["user"].Success ? m.Groups["user"].Value : null;
        var id = m.Groups["id"].Value;
        return (user, id);
    }

    public static string? ExtractYouTubeVideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = YouTubeIdRegex.Match(url);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static SocialMetadata? ParseFxTwitterJson(string? json, string originalUrl, bool includeSnapshot = true)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number && codeEl.GetInt32() != 200)
                return null;

            if (!root.TryGetProperty("tweet", out var tweet) || tweet.ValueKind != JsonValueKind.Object)
                return null;

            var text = GetString(tweet, "text") ?? "";
            var createdAt = GetString(tweet, "created_at");
            string? authorName = null;
            string? authorHandle = null;
            if (tweet.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object)
            {
                authorName = GetString(author, "name");
                authorHandle = GetString(author, "screen_name");
            }

            var displayAuthor = FormatAuthor(authorName, authorHandle);

            var mediaLinks = new List<string>();
            string? cover = null;
            bool hasVideo = false;
            if (tweet.TryGetProperty("media", out var media) && media.ValueKind == JsonValueKind.Object)
            {
                if (media.TryGetProperty("photos", out var photos) && photos.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in photos.EnumerateArray())
                    {
                        var u = GetString(p, "url");
                        if (string.IsNullOrWhiteSpace(u)) continue;
                        cover ??= u;
                        mediaLinks.Add(u);
                    }
                }

                if (media.TryGetProperty("videos", out var videos) && videos.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in videos.EnumerateArray())
                    {
                        hasVideo = true;
                        var thumb = GetString(v, "thumbnail_url");
                        var vurl = GetString(v, "url");
                        if (!string.IsNullOrWhiteSpace(thumb)) cover ??= thumb;
                        if (!string.IsNullOrWhiteSpace(vurl)) mediaLinks.Add(vurl);
                        else if (!string.IsNullOrWhiteSpace(thumb)) mediaLinks.Add(thumb);
                    }
                }

                if (media.TryGetProperty("all", out var all) && all.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in all.EnumerateArray())
                    {
                        var mType = GetString(item, "type")?.ToLowerInvariant();
                        if (mType is "video" or "gif")
                        {
                            hasVideo = true;
                            var thumb = GetString(item, "thumbnail_url");
                            if (!string.IsNullOrWhiteSpace(thumb)) cover ??= thumb;
                        }
                        else if (mType == "photo")
                        {
                            var u = GetString(item, "url");
                            if (!string.IsNullOrWhiteSpace(u)) cover ??= u;
                        }

                        var link = GetString(item, "url") ?? GetString(item, "thumbnail_url");
                        if (!string.IsNullOrWhiteSpace(link) && !mediaLinks.Contains(link))
                            mediaLinks.Add(link);
                    }
                }
            }

            var cleanText = NormalizeMultiline(text);
            var firstLine = NormalizeInlineWhitespace(cleanText.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
            var title = BuildSocialTitle(displayAuthor, firstLine, "Post en X");
            var excerpt = Truncate(NormalizeInlineWhitespace(cleanText), 400);

            var tags = new List<string> { "x" };
            tags.AddRange(ExtractHashtags(cleanText));

            string? snapshot = null;
            if (includeSnapshot)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# {title}");
                sb.AppendLine();
                sb.AppendLine($"- **URL**: {originalUrl}");
                sb.AppendLine("- **Plataforma**: X (Twitter)");
                if (!string.IsNullOrWhiteSpace(displayAuthor))
                    sb.AppendLine($"- **Autor**: {displayAuthor}");
                if (!string.IsNullOrWhiteSpace(createdAt))
                    sb.AppendLine($"- **Fecha**: {createdAt}");
                if (TryGetInt(tweet, "likes", out var likes) || TryGetInt(tweet, "retweets", out var retweets) || TryGetInt(tweet, "replies", out var replies))
                {
                    var stats = new List<string>();
                    if (TryGetInt(tweet, "likes", out likes)) stats.Add($"{likes} likes");
                    if (TryGetInt(tweet, "retweets", out retweets)) stats.Add($"{retweets} reposts");
                    if (TryGetInt(tweet, "replies", out replies)) stats.Add($"{replies} replies");
                    if (stats.Count > 0) sb.AppendLine($"- **Métricas**: {string.Join(" · ", stats)}");
                }

                if (!string.IsNullOrWhiteSpace(cleanText))
                {
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                    sb.AppendLine(cleanText);
                }

                if (tweet.TryGetProperty("quote", out var quote) && quote.ValueKind == JsonValueKind.Object)
                {
                    var qText = NormalizeMultiline(GetString(quote, "text") ?? "");
                    string? qAuthor = null;
                    if (quote.TryGetProperty("author", out var qa) && qa.ValueKind == JsonValueKind.Object)
                        qAuthor = FormatAuthor(GetString(qa, "name"), GetString(qa, "screen_name"));
                    if (!string.IsNullOrWhiteSpace(qText))
                    {
                        sb.AppendLine();
                        sb.AppendLine(string.IsNullOrWhiteSpace(qAuthor) ? "## Cita" : $"## Cita de {qAuthor}");
                        sb.AppendLine();
                        foreach (var line in qText.Split('\n'))
                            sb.AppendLine($"> {line}");
                    }
                }

                if (mediaLinks.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("## Multimedia");
                    sb.AppendLine();
                    foreach (var ml in mediaLinks)
                        sb.AppendLine($"- {ml}");
                }

                snapshot = sb.ToString();
            }

            return new SocialMetadata
            {
                Source = "x",
                Title = title,
                Excerpt = excerpt,
                Cover = cover,
                Type = hasVideo ? "video" : "link",
                Author = string.IsNullOrWhiteSpace(displayAuthor) ? null : displayAuthor,
                PublishedAt = createdAt,
                SuggestedTags = Models.NormalizeTags(tags),
                SnapshotMarkdown = snapshot,
            };
        }
        catch
        {
            return null;
        }
    }

    public static SocialMetadata? ParseOEmbedJson(string? json, string platform, string originalUrl, bool includeSnapshot = true)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var normalizedPlatform = string.IsNullOrWhiteSpace(platform) ? DetectSocialPlatform(originalUrl) : platform.ToLowerInvariant();
            var rawTitle = GetString(root, "title");
            var authorName = GetString(root, "author_name");
            var authorUrl = GetString(root, "author_url");
            var thumb = GetString(root, "thumbnail_url");
            var html = GetString(root, "html");
            var provider = GetString(root, "provider_name") ?? normalizedPlatform;

            var htmlText = "";
            if (!string.IsNullOrWhiteSpace(html))
            {
                if (normalizedPlatform == "x")
                {
                    var pMatch = Regex.Match(html, @"<p[^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    htmlText = StripHtmlToText(pMatch.Success ? pMatch.Groups[1].Value : html);
                }
                else
                {
                    htmlText = StripHtmlToText(html);
                }
            }

            if (normalizedPlatform == "youtube" && string.IsNullOrWhiteSpace(thumb))
            {
                var vid = ExtractYouTubeVideoId(originalUrl);
                if (!string.IsNullOrWhiteSpace(vid))
                    thumb = $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg";
            }

            string? authorHandle = null;
            if (normalizedPlatform == "x" && !string.IsNullOrWhiteSpace(authorUrl) && Uri.TryCreate(authorUrl, UriKind.Absolute, out var aUri))
            {
                var seg = aUri.AbsolutePath.Trim('/').Split('/').FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(seg)) authorHandle = seg;
            }
            var displayAuthor = FormatAuthor(authorName, authorHandle);

            var cleanTitle = !string.IsNullOrWhiteSpace(rawTitle)
                ? NormalizeInlineWhitespace(WebUtility.HtmlDecode(rawTitle))
                : BuildSocialTitle(displayAuthor, htmlText, $"Post en {provider}");

            var excerptSource = normalizedPlatform == "x"
                ? htmlText
                : (!string.IsNullOrWhiteSpace(rawTitle) ? rawTitle : htmlText);
            var excerpt = Truncate(NormalizeInlineWhitespace(excerptSource), 400);

            if (string.IsNullOrWhiteSpace(cleanTitle) && string.IsNullOrWhiteSpace(excerpt) && string.IsNullOrWhiteSpace(thumb))
                return null;

            var tags = new List<string>();
            if (normalizedPlatform != "web") tags.Add(normalizedPlatform);
            tags.AddRange(ExtractHashtags($"{rawTitle} {htmlText}"));

            var type = normalizedPlatform is "youtube" or "tiktok" ? "video" : "link";

            string? snapshot = null;
            if (includeSnapshot)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# {cleanTitle}");
                sb.AppendLine();
                sb.AppendLine($"- **URL**: {originalUrl}");
                sb.AppendLine($"- **Plataforma**: {provider}");
                if (!string.IsNullOrWhiteSpace(displayAuthor))
                    sb.AppendLine($"- **Autor**: {displayAuthor}");
                var body = !string.IsNullOrWhiteSpace(htmlText) ? htmlText : rawTitle;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                    sb.AppendLine(NormalizeMultiline(body));
                }
                snapshot = sb.ToString();
            }

            return new SocialMetadata
            {
                Source = normalizedPlatform,
                Title = cleanTitle,
                Excerpt = excerpt,
                Cover = string.IsNullOrWhiteSpace(thumb) ? null : thumb,
                Type = type,
                Author = string.IsNullOrWhiteSpace(displayAuthor) ? null : displayAuthor,
                SuggestedTags = Models.NormalizeTags(tags),
                SnapshotMarkdown = snapshot,
            };
        }
        catch
        {
            return null;
        }
    }

    public static SocialMetadata? ParseYtDlpJson(string? json, string platform, string originalUrl, bool includeSnapshot = true)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var normalizedPlatform = string.IsNullOrWhiteSpace(platform) ? DetectSocialPlatform(originalUrl) : platform.ToLowerInvariant();
            var rawTitle = NormalizeInlineWhitespace(GetString(root, "title") ?? "");
            var description = NormalizeMultiline(GetString(root, "description") ?? "");
            var uploader = GetString(root, "uploader") ?? GetString(root, "channel") ?? GetString(root, "creator");
            var uploaderId = GetString(root, "uploader_id");
            var displayAuthor = FormatAuthor(uploader, uploaderId?.TrimStart('@'));

            var thumb = GetString(root, "thumbnail");
            if (string.IsNullOrWhiteSpace(thumb) && root.TryGetProperty("thumbnails", out var thumbs) && thumbs.ValueKind == JsonValueKind.Array)
            {
                for (int i = thumbs.GetArrayLength() - 1; i >= 0; i--)
                {
                    var u = GetString(thumbs[i], "url");
                    if (!string.IsNullOrWhiteSpace(u)) { thumb = u; break; }
                }
            }
            if (normalizedPlatform == "youtube" && string.IsNullOrWhiteSpace(thumb))
            {
                var vid = GetString(root, "id") ?? ExtractYouTubeVideoId(originalUrl);
                if (!string.IsNullOrWhiteSpace(vid))
                    thumb = $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg";
            }

            var uploadDate = FormatUploadDate(GetString(root, "upload_date"));
            var durationStr = GetString(root, "duration_string");
            if (string.IsNullOrWhiteSpace(durationStr) && TryGetDouble(root, "duration", out var durSec) && durSec > 0)
            {
                var ts = TimeSpan.FromSeconds(durSec);
                durationStr = ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");
            }

            var vcodec = GetString(root, "vcodec");
            bool isVideo = normalizedPlatform is "youtube" or "tiktok"
                           || (!string.IsNullOrWhiteSpace(vcodec) && !vcodec.Equals("none", StringComparison.OrdinalIgnoreCase))
                           || !string.IsNullOrWhiteSpace(durationStr);

            bool isGenericTitle = string.IsNullOrWhiteSpace(rawTitle)
                                  || rawTitle.StartsWith("Video by ", StringComparison.OrdinalIgnoreCase)
                                  || rawTitle.StartsWith("Post by ", StringComparison.OrdinalIgnoreCase)
                                  || rawTitle.Equals(normalizedPlatform, StringComparison.OrdinalIgnoreCase);

            var descFirstLine = NormalizeInlineWhitespace(description.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
            var title = isGenericTitle && !string.IsNullOrWhiteSpace(descFirstLine)
                ? Truncate(descFirstLine, 120)
                : (!string.IsNullOrWhiteSpace(rawTitle)
                    ? rawTitle
                    : BuildSocialTitle(displayAuthor, descFirstLine, $"Post en {normalizedPlatform}"));

            var excerpt = Truncate(NormalizeInlineWhitespace(!string.IsNullOrWhiteSpace(description) ? description : rawTitle), 400);

            var tags = new List<string>();
            if (normalizedPlatform != "web") tags.Add(normalizedPlatform);
            if (root.TryGetProperty("tags", out var tagArr) && tagArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tagArr.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        tags.Add(t.GetString()!);
                    if (tags.Count >= 12) break;
                }
            }
            tags.AddRange(ExtractHashtags($"{rawTitle} {description}"));

            var resolvedUrl = GetString(root, "webpage_url") ?? originalUrl;
            string? snapshot = null;
            if (includeSnapshot)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"# {title}");
                sb.AppendLine();
                sb.AppendLine($"- **URL**: {resolvedUrl}");
                sb.AppendLine($"- **Plataforma**: {normalizedPlatform}");
                if (!string.IsNullOrWhiteSpace(displayAuthor))
                    sb.AppendLine($"- **Autor**: {displayAuthor}");
                if (!string.IsNullOrWhiteSpace(uploadDate))
                    sb.AppendLine($"- **Fecha**: {uploadDate}");
                if (!string.IsNullOrWhiteSpace(durationStr))
                    sb.AppendLine($"- **Duración**: {durationStr}");
                if (!string.IsNullOrWhiteSpace(description))
                {
                    sb.AppendLine();
                    sb.AppendLine("---");
                    sb.AppendLine();
                    sb.AppendLine(description);
                }
                snapshot = sb.ToString();
            }

            return new SocialMetadata
            {
                Source = normalizedPlatform,
                Title = title,
                Excerpt = excerpt,
                Cover = string.IsNullOrWhiteSpace(thumb) ? null : thumb,
                Type = isVideo ? "video" : "image",
                Author = string.IsNullOrWhiteSpace(displayAuthor) ? null : displayAuthor,
                PublishedAt = uploadDate,
                SuggestedTags = Models.NormalizeTags(tags).Take(12).ToList(),
                SnapshotMarkdown = snapshot,
            };
        }
        catch
        {
            return null;
        }
    }

    public static async Task<SocialMetadata?> TryExtractAsync(string url, bool includeSnapshot = false, CancellationToken ct = default)
    {
        var norm = Models.NormalizeUrl(url);
        var platform = DetectSocialPlatform(norm);
        if (platform == "web") return null;

        SocialMetadata? result = platform switch
        {
            "x" => await ExtractXAsync(norm, includeSnapshot, ct),
            "tiktok" => await ExtractTikTokAsync(norm, includeSnapshot, ct),
            "instagram" => await TryRunYtDlpAsync(norm, "instagram", includeSnapshot, ct),
            "youtube" => await ExtractYouTubeAsync(norm, includeSnapshot, ct),
            _ => null,
        };

        if (result is not null)
        {
            result.Source = platform;
            result.SuggestedTags = Models.NormalizeTags(result.SuggestedTags);
            if (!includeSnapshot)
                result.SnapshotMarkdown = null;
        }

        return result;
    }

    private static async Task<SocialMetadata?> ExtractXAsync(string url, bool includeSnapshot, CancellationToken ct)
    {
        var (user, id) = ExtractTweetInfo(url);
        if (!string.IsNullOrWhiteSpace(id))
        {
            var fxUser = string.IsNullOrWhiteSpace(user) ? "i" : user;
            var fxUrl = $"https://api.fxtwitter.com/{Uri.EscapeDataString(fxUser)}/status/{Uri.EscapeDataString(id)}";
            var fxJson = await TryGetStringAsync(fxUrl, ct);
            var fxMeta = ParseFxTwitterJson(fxJson, url, includeSnapshot);
            if (fxMeta is not null) return fxMeta;
        }

        var oembedUrl = $"https://publish.twitter.com/oembed?url={Uri.EscapeDataString(url)}";
        var oembedJson = await TryGetStringAsync(oembedUrl, ct);
        return ParseOEmbedJson(oembedJson, "x", url, includeSnapshot);
    }

    private static async Task<SocialMetadata?> ExtractTikTokAsync(string url, bool includeSnapshot, CancellationToken ct)
    {
        var oembedUrl = $"https://www.tiktok.com/oembed?url={Uri.EscapeDataString(url)}";
        var oembedJson = await TryGetStringAsync(oembedUrl, ct);
        var meta = ParseOEmbedJson(oembedJson, "tiktok", url, includeSnapshot);

        if (meta is null || includeSnapshot || string.IsNullOrWhiteSpace(meta.Cover) || string.IsNullOrWhiteSpace(meta.Excerpt))
        {
            var yt = await TryRunYtDlpAsync(url, "tiktok", includeSnapshot, ct);
            meta = MergeMetadata(meta, yt);
        }

        return meta;
    }

    private static async Task<SocialMetadata?> ExtractYouTubeAsync(string url, bool includeSnapshot, CancellationToken ct)
    {
        var oembedUrl = $"https://www.youtube.com/oembed?url={Uri.EscapeDataString(url)}&format=json";
        var oembedJson = await TryGetStringAsync(oembedUrl, ct);
        var meta = ParseOEmbedJson(oembedJson, "youtube", url, includeSnapshot);

        var vid = ExtractYouTubeVideoId(url);
        if (!string.IsNullOrWhiteSpace(vid))
        {
            meta ??= new SocialMetadata { Source = "youtube", Type = "video", SuggestedTags = ["youtube"] };
            if (string.IsNullOrWhiteSpace(meta.Cover))
                meta.Cover = $"https://i.ytimg.com/vi/{vid}/hqdefault.jpg";
        }

        if (includeSnapshot || meta is null || string.IsNullOrWhiteSpace(meta.Title))
        {
            var yt = await TryRunYtDlpAsync(url, "youtube", includeSnapshot, ct);
            meta = MergeMetadata(meta, yt);
        }

        return meta;
    }

    private static SocialMetadata? MergeMetadata(SocialMetadata? primary, SocialMetadata? enrichment)
    {
        if (primary is null) return enrichment;
        if (enrichment is null) return primary;

        return new SocialMetadata
        {
            Source = !string.IsNullOrWhiteSpace(primary.Source) ? primary.Source : enrichment.Source,
            Title = !string.IsNullOrWhiteSpace(enrichment.Title) && string.IsNullOrWhiteSpace(primary.Title)
                ? enrichment.Title
                : primary.Title,
            Excerpt = !string.IsNullOrWhiteSpace(enrichment.Excerpt)
                ? enrichment.Excerpt
                : primary.Excerpt,
            Cover = !string.IsNullOrWhiteSpace(primary.Cover) ? primary.Cover : enrichment.Cover,
            Type = !string.IsNullOrWhiteSpace(enrichment.Type) ? enrichment.Type : primary.Type,
            Author = !string.IsNullOrWhiteSpace(primary.Author) ? primary.Author : enrichment.Author,
            PublishedAt = !string.IsNullOrWhiteSpace(enrichment.PublishedAt) ? enrichment.PublishedAt : primary.PublishedAt,
            SuggestedTags = Models.NormalizeTags(primary.SuggestedTags.Concat(enrichment.SuggestedTags)),
            SnapshotMarkdown = !string.IsNullOrWhiteSpace(enrichment.SnapshotMarkdown)
                ? enrichment.SnapshotMarkdown
                : primary.SnapshotMarkdown,
        };
    }

    private static async Task<string?> TryGetStringAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(ct);
        }
        catch
        {
            return null;
        }
    }

    private static async Task<SocialMetadata?> TryRunYtDlpAsync(string url, string platform, bool includeSnapshot, CancellationToken ct)
    {
        var bin = Environment.GetEnvironmentVariable("TSUYU_YTDLP_BIN");
        if (string.IsNullOrWhiteSpace(bin)) bin = "yt-dlp";
        if (bin.Equals("none", StringComparison.OrdinalIgnoreCase) || bin.Equals("disabled", StringComparison.OrdinalIgnoreCase))
            return null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(YtDlpTimeout);

        var psi = new ProcessStartInfo
        {
            FileName = bin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!MetadataFetcher.IsSafeExternalUrl(url))
            return null;

        psi.ArgumentList.Add("--dump-json");
        psi.ArgumentList.Add("--no-download");
        psi.ArgumentList.Add("--no-warnings");
        psi.ArgumentList.Add("--skip-download");
        psi.ArgumentList.Add("--no-playlist");
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(url);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(linkedCts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(linkedCts.Token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask);
                await proc.WaitForExitAsync(linkedCts.Token);
            }
            catch
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            if (proc.ExitCode != 0) return null;
            var output = stdoutTask.Result;
            if (string.IsNullOrWhiteSpace(output)) return null;

            return ParseYtDlpJson(output, platform, url, includeSnapshot);
        }
        catch
        {
            return null;
        }
    }

    private static bool MatchesDomain(string host, params string[] domains)
    {
        foreach (var d in domains)
        {
            if (host.Equals(d, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string TrimTrailingUrlPunctuation(string url)
    {
        var s = url.TrimEnd();
        while (s.Length > 0)
        {
            var last = s[^1];
            if (last is '.' or ',' or ';' or ':' or '!' or '?' or '"' or '\'' or ']' or '}')
            {
                s = s[..^1];
                continue;
            }
            if (last == ')' && s.Count(c => c == ')') > s.Count(c => c == '('))
            {
                s = s[..^1];
                continue;
            }
            break;
        }
        return s;
    }

    private static string StripUrlFromText(string text, int index, int length)
    {
        var before = text[..index];
        var after = text[(index + length)..];
        return NormalizeInlineWhitespace($"{before} {after}");
    }

    private static string JoinNonEmpty(params string?[] parts) =>
        string.Join("\n", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));

    private static IEnumerable<string> ExtractHashtags(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) yield break;
        foreach (Match m in HashtagRegex.Matches(text))
            yield return m.Groups[1].Value;
    }

    private static string FormatAuthor(string? name, string? handle)
    {
        var n = NormalizeInlineWhitespace(name ?? "");
        var h = NormalizeInlineWhitespace((handle ?? "").TrimStart('@'));
        if (!string.IsNullOrEmpty(n) && !string.IsNullOrEmpty(h))
            return n.Equals(h, StringComparison.OrdinalIgnoreCase) ? $"@{h}" : $"{n} (@{h})";
        if (!string.IsNullOrEmpty(h)) return $"@{h}";
        return n;
    }

    private static string BuildSocialTitle(string author, string text, string fallback)
    {
        var body = Truncate(NormalizeInlineWhitespace(text), 90);
        if (!string.IsNullOrWhiteSpace(author) && !string.IsNullOrWhiteSpace(body))
            return $"{author}: {body}";
        if (!string.IsNullOrWhiteSpace(body))
            return body;
        if (!string.IsNullOrWhiteSpace(author))
            return $"{author} — {fallback}";
        return fallback;
    }

    private static string StripHtmlToText(string html)
    {
        var withBreaks = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        var noTags = Regex.Replace(withBreaks, @"<[^>]+>", " ");
        return NormalizeMultiline(WebUtility.HtmlDecode(noTags));
    }

    private static string? FormatUploadDate(string? yyyymmdd)
    {
        if (string.IsNullOrWhiteSpace(yyyymmdd)) return null;
        if (yyyymmdd.Length == 8 && yyyymmdd.All(char.IsDigit))
            return $"{yyyymmdd[..4]}-{yyyymmdd[4..6]}-{yyyymmdd[6..8]}";
        return yyyymmdd.Trim();
    }

    private static string NormalizeInlineWhitespace(string text) =>
        Regex.Replace(text, @"\s+", " ").Trim();

    private static string NormalizeMultiline(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n')
            .Select(l => Regex.Replace(l, @"[ \t]+", " ").Trim());
        return Regex.Replace(string.Join("\n", lines), @"\n{3,}", "\n\n").Trim();
    }

    private static string Truncate(string text, int maxLen)
    {
        if (text.Length <= maxLen) return text;
        return text[..(maxLen - 1)].TrimEnd() + "…";
    }

    private static string? GetString(JsonElement obj, string prop)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    private static bool TryGetInt(JsonElement obj, string prop, out int value)
    {
        value = 0;
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt32(out value);
        return false;
    }

    private static bool TryGetDouble(JsonElement obj, string prop, out double value)
    {
        value = 0;
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number)
            return el.TryGetDouble(out value);
        return false;
    }
}
