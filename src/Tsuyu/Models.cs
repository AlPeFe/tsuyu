using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tsuyu;

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Indented = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = true,
    };

    public static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };
}

public sealed class BookmarkHighlight
{
    public string Id { get; set; } = Models.GenerateId("hl");
    public string Text { get; set; } = "";
    public string Note { get; set; } = "";
    public string Color { get; set; } = "#f4d35e";
    public string Created { get; set; } = Models.NowIso();
}

public sealed class BookmarkAgentMeta
{
    public bool AutoTagged { get; set; }
    public bool AutoClassified { get; set; }
    public string Summary { get; set; } = "";
    public string? LastReviewed { get; set; }
    public string? ContentKind { get; set; }
    public JsonObject? Extracted { get; set; }
}

public sealed class Bookmark
{
    public string Id { get; set; } = Models.GenerateId("bm");
    public string Url { get; set; } = "";
    public string UrlHash { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Title { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string Note { get; set; } = "";
    public string CollectionId { get; set; } = "unsorted";
    public List<string> Tags { get; set; } = [];
    public string Type { get; set; } = "link";
    public string Source { get; set; } = "web";
    public string? FileKind { get; set; }
    public string Cover { get; set; } = "";
    public string Favicon { get; set; } = "";
    public bool Favorite { get; set; }
    public bool Trashed { get; set; }
    public bool Broken { get; set; }
    public List<BookmarkHighlight> Highlights { get; set; } = [];
    public string? ThumbnailPath { get; set; }
    public string? SnapshotPath { get; set; }
    public BookmarkAgentMeta Agent { get; set; } = new();
    public string Created { get; set; } = Models.NowIso();
    public string Updated { get; set; } = Models.NowIso();
}

public sealed class BookmarkIndexEntry
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string UrlHash { get; set; } = "";
    public string Domain { get; set; } = "";
    public string Title { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string CollectionId { get; set; } = "unsorted";
    public List<string> Tags { get; set; } = [];
    public string Type { get; set; } = "link";
    public string Source { get; set; } = "web";
    public string? FileKind { get; set; }
    public string Cover { get; set; } = "";
    public string? ThumbnailPath { get; set; }
    public string Favicon { get; set; } = "";
    public bool Favorite { get; set; }
    public bool Trashed { get; set; }
    public bool Broken { get; set; }
    public int HighlightCount { get; set; }
    public string? FirstHighlight { get; set; }
    public bool HasNote { get; set; }
    public bool HasSnapshot { get; set; }
    public string Created { get; set; } = "";
    public string Updated { get; set; } = "";
}

public sealed class CollectionItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? ParentId { get; set; }
    public string Icon { get; set; } = "ARC";
    public string Pill { get; set; } = "teal";
    public string Description { get; set; } = "";
    public string? View { get; set; }
    public string? Sort { get; set; }
    public string Created { get; set; } = Models.NowIso();
    public string Updated { get; set; } = Models.NowIso();
}

public sealed class SmartFilter
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Query { get; set; } = "";
    public string Tag { get; set; } = "FLT";
}

public sealed class IndexDocument
{
    public string UpdatedAt { get; set; } = Models.NowIso();
    public List<BookmarkIndexEntry> Items { get; set; } = [];
}

public sealed class CollectionsDocument
{
    public List<CollectionItem> Collections { get; set; } = [];
}

public sealed class FiltersDocument
{
    public List<SmartFilter> Filters { get; set; } = [];
}

public sealed class LocalCredentials
{
    public string? Repo { get; set; }
    public string? Branch { get; set; }
    public string? Token { get; set; }
    public string? ApiBase { get; set; }
    public string? ServerUrl { get; set; }
    public string? ServerApiKey { get; set; }
}

public static class Models
{
    public const int SchemaVersion = 1;

    private static readonly HashSet<string> ValidTypes = new(StringComparer.OrdinalIgnoreCase)
        { "link", "article", "image", "video", "document", "audio", "note", "file" };

    public static bool IsValidType(string? type) =>
        !string.IsNullOrWhiteSpace(type) && ValidTypes.Contains(type);

    private static readonly HashSet<string> TrackingParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "utm_source", "utm_medium", "utm_campaign", "utm_term", "utm_content", "fbclid", "gclid", "ref"
    };

    public static string NowIso() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

    public static string GenerateId(string prefix = "bm")
    {
        var ts = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var hex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        return $"{prefix}_{ts}_{hex}";
    }

    public static string HashUrl(string? url) =>
        string.IsNullOrWhiteSpace(url)
            ? ""
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];

    /// <summary>
    /// Builds a clean searchable plain-text excerpt from a Markdown note body,
    /// stripping inline attachment image syntax while keeping readable text.
    /// </summary>
    public static string BuildNoteExcerpt(string? note, int maxLen = 240)
    {
        if (string.IsNullOrWhiteSpace(note)) return "";
        var s = Regex.Replace(note, @"!\[[^\]]*\]\([^)]+\)", " ");
        s = Regex.Replace(s, @"\[([^\]]+)\]\(/api/attachments/[^)]+\)", "$1");
        s = Regex.Replace(s, @"[`*_#>]+", " ");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.Length <= maxLen) return s;
        return s[..(maxLen - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// Extracts distinct attachment filenames referenced via `/api/attachments/&lt;file&gt;` in a note.
    /// </summary>
    public static List<string> ExtractAttachmentFilenames(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return [];
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(note, @"/api/attachments/([A-Za-z0-9_.\-]+)"))
        {
            var safe = Path.GetFileName(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(safe) && seen.Add(safe))
                list.Add(safe);
        }
        return list;
    }

    /// <summary>
    /// Default vault configuration. Classification always runs on CPU via the local Rust/ONNX
    /// contextual encoder (<c>TSUYU_ENCODER_URL</c>) with local heuristic rules as fallback.
    /// </summary>
    public static JsonObject DefaultConfig() => JsonNode.Parse("""
        {
          "version": 1,
          "ui": {
            "theme": "light",
            "viewMode": "list",
            "sortBy": "created_desc",
            "density": "comfortable",
            "showCovers": true,
            "showExcerpts": true,
            "showTags": true,
            "openInNewTab": true,
            "language": "es"
          },
          "sync": {
            "autoSyncMinutes": 5,
            "requirePrivateRepo": true,
            "saveSnapshotsByDefault": true,
            "commitAuthorName": "tsuyu"
          },
          "extension": {
            "serverUrl": "https://tsuyu.alpefe.me",
            "autoOrganizeOnCapture": true,
            "highlightColor": "#f4d35e",
            "showBadgeCount": true,
            "defaultCollectionId": "unsorted"
          },
          "agent": {
            "enabled": true,
            "mode": "encoder",
            "autoTag": true,
            "autoClassify": true,
            "autoSummarize": true,
            "maxSuggestedTags": 5,
            "rules": [
              {
                "id": "rule-github",
                "name": "GitHub Repos",
                "enabled": true,
                "match": { "domainContains": "github.com" },
                "actions": { "collectionId": "dev", "addTags": ["github", "code"] }
              },
              {
                "id": "rule-youtube",
                "name": "YouTube Videos",
                "enabled": true,
                "match": { "domainContains": "youtube.com" },
                "actions": { "type": "video", "addTags": ["video"] }
              },
              {
                "id": "rule-arxiv",
                "name": "Research Papers",
                "enabled": true,
                "match": { "domainContains": "arxiv.org" },
                "actions": { "collectionId": "reading", "type": "document", "addTags": ["paper", "research"] }
              }
            ]
          }
        }
        """)!.AsObject();

    public static List<CollectionItem> DefaultCollections() =>
    [
        new() { Id = "dev", Title = "Desarrollo", Icon = "DEV", Pill = "teal", Description = "Repositorios, documentación técnica y herramientas .NET/Rust/CLI", Created = "2026-01-01T00:00:00Z", Updated = "2026-01-01T00:00:00Z" },
        new() { Id = "ai", Title = "IA y Agentes", ParentId = "dev", Icon = "AGT", Pill = "violet", Description = "LLMs, MCP, skills, memoria persistente y automatización", Created = "2026-01-01T00:00:00Z", Updated = "2026-01-01T00:00:00Z" },
        new() { Id = "reading", Title = "Lectura y Archivo", Icon = "ARC", Pill = "sky", Description = "Artículos, papers, ensayos y documentación de referencia", Created = "2026-01-01T00:00:00Z", Updated = "2026-01-01T00:00:00Z" },
        new() { Id = "design", Title = "Óptica y Diseño", Icon = "OPT", Pill = "amber", Description = "Fotografía, UI, tipografía, hardware visual y moodboards", View = "moodboard", Created = "2026-01-01T00:00:00Z", Updated = "2026-01-01T00:00:00Z" },
    ];

    public static List<SmartFilter> DefaultFilters() =>
    [
        new() { Id = "flt-untagged", Name = "Sin etiquetas", Query = "is:untagged", Tag = "TAG" },
        new() { Id = "flt-highlights", Name = "Con destacados", Query = "has:highlights", Tag = "HL" },
        new() { Id = "flt-videos", Name = "Vídeos", Query = "type:video", Tag = "VID" },
        new() { Id = "flt-articles", Name = "Artículos", Query = "type:article", Tag = "ART" },
    ];

    public static string NormalizeUrl(string? raw)
    {
        var url = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(url)) return "";
        if (!Regex.IsMatch(url, @"^[a-zA-Z][a-zA-Z0-9+.-]*://"))
            url = "https://" + url;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return url;

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
        };
        if ((uri.Scheme == "https" && uri.Port == 443) || (uri.Scheme == "http" && uri.Port == 80))
            builder.Port = -1;

        var path = builder.Path;
        if (path.Length > 1 && path.EndsWith('/'))
            builder.Path = path.TrimEnd('/');

        if (!string.IsNullOrEmpty(uri.Query))
        {
            var pairs = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2))
                .Where(kv => !TrackingParams.Contains(Uri.UnescapeDataString(kv[0])))
                .Select(kv => kv.Length == 2 ? $"{kv[0]}={kv[1]}" : kv[0]);
            builder.Query = string.Join("&", pairs);
        }

        var result = builder.Uri.ToString();
        if (uri.AbsolutePath == "/" && string.IsNullOrEmpty(builder.Query) && string.IsNullOrEmpty(builder.Fragment))
            return result;
        if (builder.Path != "/" && result.EndsWith('/') && string.IsNullOrEmpty(builder.Query) && string.IsNullOrEmpty(builder.Fragment))
            return result.TrimEnd('/');
        return result;
    }

    public static string ExtractDomain(string? url)
    {
        var norm = NormalizeUrl(url);
        if (string.IsNullOrEmpty(norm)) return "";
        if (!Uri.TryCreate(norm, UriKind.Absolute, out var uri))
            return "";
        var host = uri.Host.ToLowerInvariant();
        return host.StartsWith("www.") ? host[4..] : host;
    }

    public static string InferSourceFromUrl(string? url, string? type = null)
    {
        if (string.Equals(type, "note", StringComparison.OrdinalIgnoreCase)) return "note";
        if (string.Equals(type, "file", StringComparison.OrdinalIgnoreCase)) return "file";
        if (string.IsNullOrWhiteSpace(url)) return "note";

        var domain = ExtractDomain(url);
        if (string.IsNullOrEmpty(domain)) return "web";

        static bool MatchesDomain(string host, params string[] targets) =>
            targets.Any(t =>
                host.Equals(t, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + t, StringComparison.OrdinalIgnoreCase));

        if (MatchesDomain(domain, "instagram.com", "instagr.am")) return "instagram";
        if (MatchesDomain(domain, "tiktok.com", "vm.tiktok.com")) return "tiktok";
        if (MatchesDomain(domain, "x.com", "twitter.com", "t.co")) return "x";
        if (MatchesDomain(domain, "youtube.com", "youtu.be")) return "youtube";
        if (MatchesDomain(domain, "reddit.com", "redd.it")) return "reddit";
        if (MatchesDomain(domain, "github.com")) return "github";
        return "web";
    }

    public static List<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags is null) return [];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var raw in tags)
        {
            var clean = Regex.Replace(raw.Trim().TrimStart('#').ToLowerInvariant(), @"\s+", "-");
            if (!string.IsNullOrEmpty(clean) && seen.Add(clean))
                result.Add(clean);
        }
        return result;
    }

    public static List<string> ParseTagsCsv(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : NormalizeTags(raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries));

    public static string InferTypeFromUrl(string? url, string? ogType = null)
    {
        var u = (url ?? "").ToLowerInvariant();
        var og = (ogType ?? "").ToLowerInvariant();
        if (Regex.IsMatch(u, @"\.(png|jpe?g|webp|gif|svg)(\?|$)") || og.Contains("image")) return "image";
        if (u.Contains("youtube.com") || u.Contains("youtu.be") || u.Contains("vimeo.com") || u.Contains("twitch.tv") || og.Contains("video")) return "video";
        if (Regex.IsMatch(u, @"\.(mp3|wav|ogg|flac)(\?|$)") || u.Contains("spotify.com") || u.Contains("soundcloud.com") || og.Contains("audio")) return "audio";
        if (Regex.IsMatch(u, @"\.(pdf|docx?|pptx?|epub)(\?|$)") || u.Contains("arxiv.org")) return "document";
        if (og.Contains("article") || u.Contains("medium.com") || u.Contains("substack.com") || u.Contains("dev.to") || u.Contains("wikipedia.org") || u.Contains("/blog/") || u.Contains("/posts/") || u.Contains("/articles/")) return "article";
        return "link";
    }

    public static Bookmark MakeBookmark(
        string url,
        string? title = null,
        string? excerpt = null,
        string? note = null,
        string? collectionId = null,
        IEnumerable<string>? tags = null,
        string? type = null,
        string? cover = null,
        string? favicon = null,
        bool favorite = false,
        string? created = null)
    {
        var norm = NormalizeUrl(url);
        var domain = ExtractDomain(norm);
        var ts = string.IsNullOrWhiteSpace(created) ? NowIso() : created!;
        var resolvedType = IsValidType(type)
            ? type!.ToLowerInvariant()
            : (string.IsNullOrWhiteSpace(norm) ? "note" : InferTypeFromUrl(norm));
        var resolvedSource = InferSourceFromUrl(norm, resolvedType);
        return new Bookmark
        {
            Id = GenerateId("bm"),
            Url = norm,
            UrlHash = HashUrl(norm),
            Domain = domain,
            Title = string.IsNullOrWhiteSpace(title) ? (string.IsNullOrEmpty(domain) ? norm : domain) : title.Trim(),
            Excerpt = (excerpt ?? "").Trim(),
            Note = (note ?? "").Trim(),
            CollectionId = string.IsNullOrWhiteSpace(collectionId) ? "unsorted" : collectionId.Trim(),
            Tags = NormalizeTags(tags),
            Type = resolvedType,
            Source = resolvedSource,
            Cover = (cover ?? "").Trim(),
            Favicon = string.IsNullOrWhiteSpace(favicon)
                ? (string.IsNullOrEmpty(domain) ? "" : $"https://www.google.com/s2/favicons?domain={domain}&sz=64")
                : favicon.Trim(),
            Favorite = favorite,
            Created = ts,
            Updated = NowIso(),
        };
    }

    public static Bookmark FromImportedItem(
        ImportedItem item,
        IReadOnlyCollection<string>? knownCollectionIds = null)
    {
        string collectionId = "unsorted";
        if (!string.IsNullOrWhiteSpace(item.CollectionHint))
        {
            var hintSlug = Regex.Replace(item.CollectionHint.Trim().ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
            if (knownCollectionIds is not null)
            {
                if (knownCollectionIds.Contains(item.CollectionHint.Trim(), StringComparer.OrdinalIgnoreCase))
                    collectionId = item.CollectionHint.Trim();
                else if (!string.IsNullOrEmpty(hintSlug) && knownCollectionIds.Contains(hintSlug, StringComparer.OrdinalIgnoreCase))
                    collectionId = hintSlug;
            }
            else if (!string.IsNullOrEmpty(hintSlug) && hintSlug is "dev" or "ai" or "reading" or "design")
            {
                collectionId = hintSlug;
            }
        }

        var tags = new List<string>(item.Tags);
        if (!string.IsNullOrWhiteSpace(item.CollectionHint) && collectionId == "unsorted")
            tags.Add(item.CollectionHint);

        var bm = MakeBookmark(
            item.Url,
            title: item.Title,
            excerpt: item.Excerpt,
            note: item.Note,
            collectionId: collectionId,
            tags: tags,
            type: item.Type,
            created: item.CreatedIso);

        if (!string.IsNullOrWhiteSpace(item.Source))
            bm.Source = item.Source.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(item.FileKind))
            bm.FileKind = item.FileKind.Trim().ToLowerInvariant();
        return bm;
    }

    public static BookmarkIndexEntry ToIndexEntry(Bookmark bm) => new()
    {
        Id = bm.Id,
        Url = bm.Url,
        UrlHash = string.IsNullOrEmpty(bm.UrlHash) ? HashUrl(bm.Url) : bm.UrlHash,
        Domain = string.IsNullOrEmpty(bm.Domain) ? ExtractDomain(bm.Url) : bm.Domain,
        Title = bm.Title,
        Excerpt = bm.Excerpt.Length > 280 ? bm.Excerpt[..280] : bm.Excerpt,
        CollectionId = string.IsNullOrEmpty(bm.CollectionId) ? "unsorted" : bm.CollectionId,
        Tags = [.. bm.Tags],
        Type = string.IsNullOrEmpty(bm.Type) ? "link" : bm.Type,
        Source = string.IsNullOrEmpty(bm.Source) ? InferSourceFromUrl(bm.Url, bm.Type) : bm.Source,
        FileKind = bm.FileKind,
        Cover = bm.Cover,
        ThumbnailPath = bm.ThumbnailPath,
        Favicon = bm.Favicon,
        Favorite = bm.Favorite,
        Trashed = bm.Trashed,
        Broken = bm.Broken,
        HighlightCount = bm.Highlights.Count,
        FirstHighlight = bm.Highlights.Count > 0 ? (bm.Highlights[0].Text.Length > 140 ? bm.Highlights[0].Text[..140] : bm.Highlights[0].Text) : null,
        HasNote = !string.IsNullOrWhiteSpace(bm.Note),
        HasSnapshot = !string.IsNullOrWhiteSpace(bm.SnapshotPath),
        Created = bm.Created,
        Updated = bm.Updated,
    };

    public static JsonObject DeepMerge(JsonObject baseObj, JsonObject? overrideObj)
    {
        var result = baseObj.DeepClone().AsObject();
        if (overrideObj is null) return result;
        foreach (var kv in overrideObj)
        {
            if (kv.Value is JsonObject ovChild && result[kv.Key] is JsonObject baseChild)
                result[kv.Key] = DeepMerge(baseChild, ovChild);
            else
                result[kv.Key] = kv.Value?.DeepClone();
        }
        return result;
    }

    public static JsonNode? GetNested(JsonObject obj, string dottedPath)
    {
        if (string.IsNullOrWhiteSpace(dottedPath)) return obj;
        JsonNode? cur = obj;
        foreach (var part in dottedPath.Split('.'))
        {
            if (cur is JsonObject jo && jo.TryGetPropertyValue(part, out var next))
                cur = next;
            else
                return null;
        }
        return cur;
    }

    public static void SetNested(JsonObject obj, string dottedPath, JsonNode? value)
    {
        var parts = dottedPath.Split('.');
        JsonObject cur = obj;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (cur[parts[i]] is not JsonObject next)
            {
                next = new JsonObject();
                cur[parts[i]] = next;
            }
            cur = next;
        }
        cur[parts[^1]] = value;
    }

    public static JsonNode? ParseCliValue(string raw)
    {
        if (raw.Equals("true", StringComparison.OrdinalIgnoreCase)) return JsonValue.Create(true);
        if (raw.Equals("false", StringComparison.OrdinalIgnoreCase)) return JsonValue.Create(false);
        if (raw.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        try { return JsonNode.Parse(raw); }
        catch { return JsonValue.Create(raw); }
    }

    public static List<BookmarkIndexEntry> FilterBookmarks(
        IEnumerable<BookmarkIndexEntry> items,
        string? query = null,
        string? collectionId = null,
        string? tag = null,
        string? type = null,
        bool? favorite = null,
        bool includeTrashed = false,
        bool onlyTrashed = false,
        string sortBy = "created_desc")
    {
        var terms = new List<string>();
        var tags = new List<string>();
        var types = new List<string>();
        var sources = new List<string>();
        var fileKinds = new List<string>();
        var domains = new List<string>();
        var cols = new List<string>();
        var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in Regex.Matches(query ?? "", "\"[^\"]+\"|\\S+"))
        {
            var raw = m.Value.Trim('"');
            var low = raw.ToLowerInvariant();
            if (raw.StartsWith('#') && raw.Length > 1)
                tags.Add(low[1..]);
            else if (low.Contains(':'))
            {
                var idx = low.IndexOf(':');
                var key = low[..idx];
                var val = low[(idx + 1)..].Trim('"');
                switch (key)
                {
                    case "tag": tags.Add(val); break;
                    case "type": types.Add(val); break;
                    case "source":
                    case "src": sources.Add(val); break;
                    case "file":
                    case "filekind": fileKinds.Add(val); break;
                    case "domain":
                    case "site": domains.Add(val); break;
                    case "collection":
                    case "in": cols.Add(val); break;
                    case "is":
                    case "has": flags.Add($"{key}:{val}"); break;
                    default: terms.Add(low); break;
                }
            }
            else
            {
                terms.Add(low);
            }
        }

        if (!string.IsNullOrWhiteSpace(tag)) tags.Add(tag.TrimStart('#').ToLowerInvariant());
        if (!string.IsNullOrWhiteSpace(type)) types.Add(type.ToLowerInvariant());

        var filtered = new List<BookmarkIndexEntry>();
        foreach (var item in items)
        {
            if (onlyTrashed) { if (!item.Trashed) continue; }
            else if (!includeTrashed && item.Trashed) continue;

            if (!string.IsNullOrWhiteSpace(collectionId) && collectionId is not ("all" or "*"))
            {
                if (collectionId == "favorites") { if (!item.Favorite) continue; }
                else if (collectionId == "highlights") { if (item.HighlightCount <= 0) continue; }
                else if (collectionId == "broken") { if (!item.Broken) continue; }
                else if (collectionId == "trash") { if (!item.Trashed) continue; }
                else if (!string.Equals(item.CollectionId, collectionId, StringComparison.OrdinalIgnoreCase)) continue;
            }

            if (favorite == true && !item.Favorite) continue;

            var itemTags = item.Tags.Select(t => t.ToLowerInvariant()).ToHashSet();
            if (tags.Count > 0 && !tags.All(itemTags.Contains)) continue;
            if (types.Count > 0 && !types.Contains(item.Type.ToLowerInvariant())) continue;
            if (sources.Count > 0 && !sources.Contains((item.Source ?? "").ToLowerInvariant())) continue;
            if (fileKinds.Count > 0 && !fileKinds.Contains((item.FileKind ?? "").ToLowerInvariant())) continue;
            if (domains.Count > 0 && !domains.Any(d => item.Domain.Contains(d, StringComparison.OrdinalIgnoreCase))) continue;
            if (cols.Count > 0 && !cols.Contains(item.CollectionId.ToLowerInvariant())) continue;

            if (flags.Contains("is:favorite") && !item.Favorite) continue;
            if (flags.Contains("is:untagged") && itemTags.Count > 0) continue;
            if (flags.Contains("is:broken") && !item.Broken) continue;
            if (flags.Contains("has:highlights") && item.HighlightCount <= 0) continue;
            if (flags.Contains("has:note") && !item.HasNote) continue;
            if (flags.Contains("has:snapshot") && !item.HasSnapshot) continue;

            if (terms.Count > 0)
            {
                var hay = $"{item.Title} {item.Url} {item.Domain} {item.Excerpt} {string.Join(' ', itemTags)}".ToLowerInvariant();
                if (!terms.All(hay.Contains)) continue;
            }

            filtered.Add(item);
        }

        return sortBy switch
        {
            "created_asc" => [.. filtered.OrderBy(x => x.Created, StringComparer.Ordinal)],
            "title_asc" => [.. filtered.OrderBy(x => x.Title, StringComparer.OrdinalIgnoreCase)],
            "title_desc" => [.. filtered.OrderByDescending(x => x.Title, StringComparer.OrdinalIgnoreCase)],
            "domain_asc" => [.. filtered.OrderBy(x => x.Domain, StringComparer.OrdinalIgnoreCase)],
            _ => [.. filtered.OrderByDescending(x => x.Created, StringComparer.Ordinal)],
        };
    }

    public static List<Bookmark> ParseRaindropCsv(string csv) =>
        ParseRaindropCsvWithCollections(csv, []).Bookmarks;

    public static (List<Bookmark> Bookmarks, List<CollectionItem> Collections) ParseRaindropCsvWithCollections(
        string csv, IReadOnlyList<CollectionItem> existingCollections)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < csv.Length; i++)
        {
            char c = csv[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < csv.Length && csv[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else field.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { row.Add(field.ToString()); field.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < csv.Length && csv[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(row);
                row = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        var cols = existingCollections.ToList();
        if (rows.Count < 2) return ([], cols);

        var colById = cols.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var pills = new[] { "teal", "sky", "violet", "amber", "coral", "lime" };
        static string Slugify(string s) => Regex.Replace(s.Trim().ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
        static string MakeCode(string title)
        {
            var letters = Regex.Replace(title.Trim(), @"[^A-Za-z0-9]", "").ToUpperInvariant();
            return letters.Length >= 3 ? letters[..3] : (letters.Length > 0 ? letters : "COL");
        }

        string EnsureFolderChain(string rawFolder)
        {
            var segments = rawFolder.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (segments.Length == 0) return "unsorted";
            if (segments.Length == 1 && segments[0].Equals("unsorted", StringComparison.OrdinalIgnoreCase))
                return "unsorted";

            string? parentId = null;
            string lastId = "unsorted";
            var pathAcc = new List<string>();
            foreach (var seg in segments)
            {
                pathAcc.Add(seg);
                var id = Slugify(string.Join("-", pathAcc));
                if (string.IsNullOrEmpty(id)) continue;
                if (!colById.ContainsKey(id))
                {
                    var item = new CollectionItem
                    {
                        Id = id,
                        Title = seg,
                        ParentId = parentId,
                        Icon = MakeCode(seg),
                        Pill = pills[cols.Count % pills.Length],
                        Description = seg,
                    };
                    cols.Add(item);
                    colById[id] = item;
                }
                parentId = id;
                lastId = id;
            }
            return lastId;
        }

        var headers = rows[0].Select(h => h.Trim().ToLowerInvariant()).ToList();
        var list = new List<Bookmark>();
        foreach (var r in rows.Skip(1))
        {
            string Get(string name)
            {
                var idx = headers.IndexOf(name);
                return idx >= 0 && idx < r.Count ? r[idx].Trim() : "";
            }
            var url = Get("url");
            if (string.IsNullOrWhiteSpace(url)) continue;
            var folder = Get("folder");
            if (string.IsNullOrEmpty(folder)) folder = Get("collection");
            var colId = string.IsNullOrWhiteSpace(folder) ? "unsorted" : EnsureFolderChain(folder);
            var fav = Get("favorite").ToLowerInvariant() is "true" or "1" or "yes";
            var bm = MakeBookmark(url, title: Get("title"), excerpt: Get("excerpt"), note: Get("note"),
                collectionId: colId, tags: ParseTagsCsv(Get("tags")), cover: Get("cover"), favorite: fav, created: Get("created"));
            var rawHl = Get("highlights");
            if (!string.IsNullOrWhiteSpace(rawHl))
            {
                foreach (var hlLine in rawHl.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var cleanHl = hlLine.StartsWith("Highlight:", StringComparison.OrdinalIgnoreCase)
                        ? hlLine["Highlight:".Length..].Trim()
                        : hlLine;
                    if (!string.IsNullOrWhiteSpace(cleanHl))
                        bm.Highlights.Add(new BookmarkHighlight { Text = cleanHl });
                }
            }
            list.Add(bm);
        }
        return (list, cols);
    }

    public static List<Bookmark> ParseNetscapeHtml(string html)
    {
        var list = new List<Bookmark>();
        var currentFolder = "unsorted";
        foreach (var line in html.Split('\n'))
        {
            var fm = Regex.Match(line, @"<H3[^>]*>(.*?)</H3>", RegexOptions.IgnoreCase);
            if (fm.Success)
            {
                var name = WebUtility.HtmlDecode(Regex.Replace(fm.Groups[1].Value, "<[^>]+>", "")).Trim();
                var slug = Regex.Replace(name.ToLowerInvariant(), @"[^a-z0-9_-]+", "-").Trim('-');
                if (!string.IsNullOrEmpty(slug)) currentFolder = slug;
                continue;
            }
            var lm = Regex.Match(line, @"<A\s+([^>]+)>(.*?)</A>", RegexOptions.IgnoreCase);
            if (!lm.Success) continue;
            var attrs = lm.Groups[1].Value;
            var hm = Regex.Match(attrs, @"HREF=""([^""]+)""", RegexOptions.IgnoreCase);
            if (!hm.Success) continue;
            var url = WebUtility.HtmlDecode(hm.Groups[1].Value);
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                continue;
            var tm = Regex.Match(attrs, @"TAGS=""([^""]*)""", RegexOptions.IgnoreCase);
            var tags = tm.Success ? ParseTagsCsv(WebUtility.HtmlDecode(tm.Groups[1].Value)) : [];
            var title = WebUtility.HtmlDecode(Regex.Replace(lm.Groups[2].Value, "<[^>]+>", "")).Trim();
            list.Add(MakeBookmark(url, title: title, collectionId: currentFolder, tags: tags));
        }
        return list;
    }

    public static string ExportNetscapeHtml(IEnumerable<BookmarkIndexEntry> items, IEnumerable<CollectionItem> collections)
    {
        var colNames = collections.ToDictionary(c => c.Id, c => c.Title);
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine("<TITLE>tsuyu bookmarks</TITLE>");
        sb.AppendLine("<H1>tsuyu bookmarks</H1>");
        sb.AppendLine("<DL><p>");
        foreach (var grp in items.Where(i => !i.Trashed).GroupBy(i => i.CollectionId))
        {
            var cname = colNames.TryGetValue(grp.Key, out var t) ? t : (grp.Key == "unsorted" ? "Sin ordenar" : grp.Key);
            sb.AppendLine($"    <DT><H3>{WebUtility.HtmlEncode(cname)}</H3>");
            sb.AppendLine("    <DL><p>");
            foreach (var bm in grp)
            {
                var tags = WebUtility.HtmlEncode(string.Join(",", bm.Tags));
                sb.AppendLine($"        <DT><A HREF=\"{WebUtility.HtmlEncode(bm.Url)}\" TAGS=\"{tags}\">{WebUtility.HtmlEncode(bm.Title)}</A>");
                if (!string.IsNullOrWhiteSpace(bm.Excerpt))
                    sb.AppendLine($"        <DD>{WebUtility.HtmlEncode(bm.Excerpt)}");
            }
            sb.AppendLine("    </DL><p>");
        }
        sb.AppendLine("</DL><p>");
        return sb.ToString();
    }

    public static string ExportMarkdown(IEnumerable<BookmarkIndexEntry> items, IEnumerable<CollectionItem> collections)
    {
        var colNames = collections.ToDictionary(c => c.Id, c => c.Title);
        var sb = new StringBuilder();
        sb.AppendLine("# tsuyu vault export");
        sb.AppendLine();
        foreach (var grp in items.Where(i => !i.Trashed).GroupBy(i => i.CollectionId))
        {
            var cname = colNames.TryGetValue(grp.Key, out var t) ? t : (grp.Key == "unsorted" ? "Sin ordenar" : grp.Key);
            sb.AppendLine($"## {cname} ({grp.Count()})");
            sb.AppendLine();
            foreach (var bm in grp)
            {
                var star = bm.Favorite ? "[★] " : "";
                var tags = string.Join(" ", bm.Tags.Select(x => $"`#{x}`"));
                sb.AppendLine($"- {star}[{bm.Title}]({bm.Url}) {tags}".TrimEnd());
                if (!string.IsNullOrWhiteSpace(bm.Excerpt))
                    sb.AppendLine($"  > {bm.Excerpt}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
