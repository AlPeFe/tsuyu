using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tsuyu;

public enum ImportFormat
{
    Unknown,
    NetscapeHtml,
    InstagramJson,
    TikTokJson,
    TwitterXJson,
    TsuyuJson,
    MarkdownNote,
}

public sealed record ImportedItem(
    string Url,
    string Title,
    string Excerpt,
    string Note,
    string Type,
    string Source,
    List<string> Tags,
    string? CollectionHint,
    string? CreatedIso,
    string? FileKind);

public static partial class UniversalImporter
{
    private static readonly HashSet<string> NoteExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt",
    };

    public static ImportFormat DetectFormat(string fileName, string content)
    {
        var ext = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        var nameLower = (fileName ?? "").ToLowerInvariant();
        var trimmed = (content ?? "").TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

        if (trimmed.Length == 0)
        {
            return ext is ".md" or ".markdown" or ".txt" ? ImportFormat.MarkdownNote : ImportFormat.Unknown;
        }

        // X / Twitter archive JS wrapper: window.YTD.like.part0 = [...]
        if (YtdWrapperRegex().IsMatch(trimmed))
            return ImportFormat.TwitterXJson;

        // Netscape Bookmark HTML (Firefox / Chrome / Edge)
        if (trimmed.Contains("NETSCAPE-Bookmark-file", StringComparison.OrdinalIgnoreCase) ||
            (trimmed.Contains("<DL>", StringComparison.OrdinalIgnoreCase) &&
             trimmed.Contains("<A ", StringComparison.OrdinalIgnoreCase) &&
             (trimmed.Contains("HREF=", StringComparison.OrdinalIgnoreCase) ||
              trimmed.Contains("ADD_DATE=", StringComparison.OrdinalIgnoreCase))))
        {
            return ImportFormat.NetscapeHtml;
        }

        // JSON formats
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            if (trimmed.Contains("\"saved_saved_media\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"saved_saved_collections\"", StringComparison.Ordinal))
                return ImportFormat.InstagramJson;

            if (trimmed.Contains("\"FavoriteVideoList\"", StringComparison.Ordinal) ||
                (trimmed.Contains("\"Favorite Videos\"", StringComparison.Ordinal) &&
                 trimmed.Contains("\"Link\"", StringComparison.Ordinal)) ||
                trimmed.Contains("\"ItemFavoriteList\"", StringComparison.Ordinal))
                return ImportFormat.TikTokJson;

            bool hasTwitterFields =
                trimmed.Contains("\"full_text\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"fullText\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"tweetId\"", StringComparison.Ordinal) ||
                trimmed.Contains("\"bookmark_count\"", StringComparison.Ordinal) ||
                (trimmed.Contains("\"expanded_url\"", StringComparison.Ordinal) &&
                 trimmed.Contains("\"created_at\"", StringComparison.Ordinal));

            if (hasTwitterFields)
                return ImportFormat.TwitterXJson;

            bool hasTsuyuFields =
                (trimmed.Contains("\"items\"", StringComparison.Ordinal) &&
                 (trimmed.Contains("\"collections\"", StringComparison.Ordinal) ||
                  trimmed.Contains("\"schemaVersion\"", StringComparison.Ordinal) ||
                  trimmed.Contains("\"vault\"", StringComparison.Ordinal) ||
                  trimmed.Contains("\"tsuyu\"", StringComparison.OrdinalIgnoreCase))) ||
                (trimmed.Contains("\"url\"", StringComparison.Ordinal) &&
                 (trimmed.Contains("\"createdAt\"", StringComparison.Ordinal) ||
                  trimmed.Contains("\"excerpt\"", StringComparison.Ordinal)));

            if (hasTsuyuFields)
                return ImportFormat.TsuyuJson;

            // Filename-based tie-breaker for JSON files
            if (ext == ".json")
            {
                if (nameLower.Contains("instagram") || nameLower.Contains("saved_posts") || nameLower.Contains("saved_collections"))
                    return ImportFormat.InstagramJson;
                if (nameLower.Contains("tiktok"))
                    return ImportFormat.TikTokJson;
                if (nameLower.Contains("twitter") || nameLower.Contains("x_bookmarks") || nameLower.Contains("like.js") || nameLower.Contains("bookmarks"))
                    return ImportFormat.TwitterXJson;
                if (nameLower.Contains("tsuyu"))
                    return ImportFormat.TsuyuJson;
            }
        }

        // TikTok plain-text Favorite Videos.txt export
        if (Regex.IsMatch(trimmed, @"(?m)^Date:\s*.+") &&
            Regex.IsMatch(trimmed, @"(?m)^Link:\s*https?://"))
        {
            return ImportFormat.TikTokJson;
        }

        // Markdown / text notes
        if (ext is ".md" or ".markdown" or ".txt" ||
            trimmed.StartsWith("---\n", StringComparison.Ordinal) ||
            trimmed.StartsWith("---\r\n", StringComparison.Ordinal) ||
            trimmed.StartsWith("# ", StringComparison.Ordinal))
        {
            return ImportFormat.MarkdownNote;
        }

        return ImportFormat.Unknown;
    }

    public static List<ImportedItem> ParseAuto(string fileName, string content) =>
        DetectFormat(fileName, content) switch
        {
            ImportFormat.NetscapeHtml => ParseNetscapeHtml(content),
            ImportFormat.InstagramJson => ParseInstagramExportJson(content),
            ImportFormat.TikTokJson => ParseTikTokExportJson(content),
            ImportFormat.TwitterXJson => ParseTwitterXExportJson(content),
            ImportFormat.TsuyuJson => ParseTsuyuJson(content),
            ImportFormat.MarkdownNote => [ParseMarkdownNote(fileName, content)],
            _ => [],
        };

    public static List<ImportedItem> ParseNetscapeHtml(string html)
    {
        var items = new List<ImportedItem>();
        if (string.IsNullOrWhiteSpace(html))
            return items;

        var folderStack = new Stack<string>();
        string? pendingFolder = null;
        int lastItemIndex = -1;

        var matches = NetscapeTokenRegex().Matches(html);
        foreach (Match m in matches)
        {
            if (m.Groups["h3"].Success)
            {
                var folder = WebUtility.HtmlDecode(StripTags(m.Groups["h3"].Value)).Trim();
                pendingFolder = string.IsNullOrEmpty(folder) ? null : folder;
                lastItemIndex = -1;
            }
            else if (m.Groups["dlopen"].Success)
            {
                folderStack.Push(pendingFolder ?? "");
                pendingFolder = null;
                lastItemIndex = -1;
            }
            else if (m.Groups["dlclose"].Success)
            {
                if (folderStack.Count > 0)
                    folderStack.Pop();
                pendingFolder = null;
                lastItemIndex = -1;
            }
            else if (m.Groups["attrs"].Success)
            {
                var attrs = ParseHtmlAttributes(m.Groups["attrs"].Value);
                if (!attrs.TryGetValue("href", out var rawHref))
                    continue;

                var url = WebUtility.HtmlDecode(rawHref).Trim();
                if (string.IsNullOrEmpty(url) ||
                    url.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                    url.StartsWith("place:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var title = WebUtility.HtmlDecode(StripTags(m.Groups["title"].Value)).Trim();
                if (string.IsNullOrEmpty(title))
                    title = url;

                string? createdIso = null;
                if (attrs.TryGetValue("add_date", out var rawDate) && long.TryParse(rawDate, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unix))
                {
                    createdIso = UnixToIso(unix);
                }

                var tags = new List<string>();
                if (attrs.TryGetValue("tags", out var rawTags) && !string.IsNullOrWhiteSpace(rawTags))
                {
                    tags = SplitTags(WebUtility.HtmlDecode(rawTags));
                }

                var folderPath = BuildFolderPath(folderStack);
                var type = InferTypeFromUrl(url);

                items.Add(new ImportedItem(
                    Url: url,
                    Title: title,
                    Excerpt: "",
                    Note: "",
                    Type: type,
                    Source: "bookmark-import",
                    Tags: tags,
                    CollectionHint: folderPath,
                    CreatedIso: createdIso,
                    FileKind: "html"));
                lastItemIndex = items.Count - 1;
            }
            else if (m.Groups["dd"].Success && lastItemIndex >= 0)
            {
                var desc = WebUtility.HtmlDecode(StripTags(m.Groups["dd"].Value)).Trim();
                if (!string.IsNullOrEmpty(desc))
                {
                    var prev = items[lastItemIndex];
                    var excerpt = Truncate(desc, 280);
                    items[lastItemIndex] = prev with { Excerpt = excerpt, Note = desc };
                }
                lastItemIndex = -1;
            }
        }

        return items;
    }

    public static List<ImportedItem> ParseInstagramExportJson(string json)
    {
        var items = new List<ImportedItem>();
        if (string.IsNullOrWhiteSpace(json))
            return items;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("saved_saved_media", out var savedMedia) && savedMedia.ValueKind == JsonValueKind.Array)
                {
                    ParseInstagramMediaArray(savedMedia, null, items);
                }

                if (root.TryGetProperty("saved_saved_collections", out var savedCollections) && savedCollections.ValueKind == JsonValueKind.Array)
                {
                    ParseInstagramCollectionsArray(savedCollections, items);
                }
            }
            else if (root.ValueKind == JsonValueKind.Array)
            {
                ParseInstagramMediaArray(root, null, items);
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return items;
    }

    private static void ParseInstagramCollectionsArray(JsonElement arr, List<ImportedItem> items)
    {
        string? currentCollection = null;

        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;

            var entryTitle = GetString(entry, "title")?.Trim();
            var hasMediaList =
                (entry.TryGetProperty("media_list_data", out var mld) && mld.ValueKind == JsonValueKind.Array) ||
                (entry.TryGetProperty("saved_saved_media", out mld) && mld.ValueKind == JsonValueKind.Array) ||
                (entry.TryGetProperty("items", out mld) && mld.ValueKind == JsonValueKind.Array);

            // Extract collection name from header entry (Instagram official format: title == "COLLECTION" + string_map_data.Name.value)
            if (string.Equals(entryTitle, "COLLECTION", StringComparison.OrdinalIgnoreCase) &&
                entry.TryGetProperty("string_map_data", out var hdrMap) &&
                hdrMap.ValueKind == JsonValueKind.Object)
            {
                var name = GetNestedString(hdrMap, "Name", "value")
                           ?? GetNestedString(hdrMap, "name", "value");
                if (!string.IsNullOrWhiteSpace(name))
                    currentCollection = name.Trim();

                if (hasMediaList && mld.ValueKind == JsonValueKind.Array)
                    ParseInstagramMediaArray(mld, currentCollection, items);
                continue;
            }

            // Nested collection object with title + media list
            if (hasMediaList && mld.ValueKind == JsonValueKind.Array)
            {
                var colName = entryTitle;
                if (string.IsNullOrWhiteSpace(colName) && entry.TryGetProperty("string_map_data", out var colMap))
                    colName = GetNestedString(colMap, "Name", "value");

                ParseInstagramMediaArray(mld, string.IsNullOrWhiteSpace(colName) ? currentCollection : colName.Trim(), items);
                continue;
            }

            // Flat item inside saved_saved_collections under the preceding COLLECTION header
            var item = TryParseInstagramMediaEntry(entry, currentCollection);
            if (item is not null)
                items.Add(item);
        }
    }

    private static void ParseInstagramMediaArray(JsonElement arr, string? collectionHint, List<ImportedItem> items)
    {
        foreach (var entry in arr.EnumerateArray())
        {
            var item = TryParseInstagramMediaEntry(entry, collectionHint);
            if (item is not null)
                items.Add(item);
        }
    }

    private static ImportedItem? TryParseInstagramMediaEntry(JsonElement entry, string? collectionHint)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            return null;

        string? href = null;
        string? mapValue = null;
        long? timestamp = null;

        if (entry.TryGetProperty("string_map_data", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in map.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var h = GetString(prop.Value, "href");
                var v = GetString(prop.Value, "value");
                var ts = GetLong(prop.Value, "timestamp");

                if (href is null && !string.IsNullOrWhiteSpace(h))
                    href = h.Trim();
                if (mapValue is null && !string.IsNullOrWhiteSpace(v))
                    mapValue = v.Trim();
                if (timestamp is null && ts is > 0)
                    timestamp = ts;
            }
        }

        href ??= GetString(entry, "href") ?? GetString(entry, "url");
        if (string.IsNullOrWhiteSpace(href))
            return null;

        var title = GetString(entry, "title")?.Trim();
        if (string.IsNullOrEmpty(title) || string.Equals(title, "COLLECTION", StringComparison.OrdinalIgnoreCase))
            title = mapValue;
        if (string.IsNullOrEmpty(title))
            title = href;

        var tags = new List<string> { "instagram" };
        var type = "image";
        if (href.Contains("/reel/", StringComparison.OrdinalIgnoreCase) ||
            href.Contains("/tv/", StringComparison.OrdinalIgnoreCase))
        {
            type = "video";
            tags.Add("reel");
        }
        else if (href.Contains("/p/", StringComparison.OrdinalIgnoreCase))
        {
            type = "image";
        }

        return new ImportedItem(
            Url: href.Trim(),
            Title: title,
            Excerpt: !string.IsNullOrEmpty(mapValue) && !string.Equals(mapValue, title, StringComparison.Ordinal) ? mapValue : "",
            Note: "",
            Type: type,
            Source: "instagram",
            Tags: tags,
            CollectionHint: string.IsNullOrWhiteSpace(collectionHint) ? null : collectionHint.Trim(),
            CreatedIso: timestamp.HasValue ? UnixToIso(timestamp.Value) : null,
            FileKind: "json");
    }

    public static List<ImportedItem> ParseTikTokExportJson(string content)
    {
        var items = new List<ImportedItem>();
        if (string.IsNullOrWhiteSpace(content))
            return items;

        var trimmed = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return ParseTikTokText(trimmed);
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            JsonElement? listEl = null;

            if (root.ValueKind == JsonValueKind.Array)
            {
                listEl = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("FavoriteVideoList", out var directList) && directList.ValueKind == JsonValueKind.Array)
                {
                    listEl = directList;
                }
                else if (TryGetNestedArray(root, ["Activity", "Favorite Videos", "FavoriteVideoList"], out var favList))
                {
                    listEl = favList;
                }
                else if (TryGetNestedArray(root, ["Your Activity", "Favorite Videos", "FavoriteVideoList"], out var yourFavList))
                {
                    listEl = yourFavList;
                }
                else if (TryGetNestedArray(root, ["Activity", "Like List", "ItemFavoriteList"], out var likeList))
                {
                    listEl = likeList;
                }
                else if (TryGetNestedArray(root, ["Your Activity", "Like List", "ItemFavoriteList"], out var yourLikeList))
                {
                    listEl = yourLikeList;
                }
            }

            if (listEl is not JsonElement arr)
                return items;

            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                var link = (GetString(entry, "Link") ?? GetString(entry, "link") ?? GetString(entry, "url"))?.Trim();
                if (string.IsNullOrEmpty(link))
                    continue;

                var dateRaw = GetString(entry, "Date") ?? GetString(entry, "date");
                var createdIso = ParseDateToIso(dateRaw);
                var title = (GetString(entry, "Title") ?? GetString(entry, "title") ?? GetString(entry, "Description"))?.Trim();
                if (string.IsNullOrEmpty(title))
                    title = BuildTikTokTitle(link);

                items.Add(new ImportedItem(
                    Url: link,
                    Title: title,
                    Excerpt: "",
                    Note: "",
                    Type: "video",
                    Source: "tiktok",
                    Tags: ["tiktok"],
                    CollectionHint: null,
                    CreatedIso: createdIso,
                    FileKind: "json"));
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return items;
    }

    private static List<ImportedItem> ParseTikTokText(string text)
    {
        var items = new List<ImportedItem>();
        string? pendingDate = null;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                pendingDate = null;
                continue;
            }

            if (line.StartsWith("Date:", StringComparison.OrdinalIgnoreCase))
            {
                pendingDate = line["Date:".Length..].Trim();
            }
            else if (line.StartsWith("Link:", StringComparison.OrdinalIgnoreCase))
            {
                var link = line["Link:".Length..].Trim();
                if (string.IsNullOrEmpty(link))
                    continue;

                items.Add(new ImportedItem(
                    Url: link,
                    Title: BuildTikTokTitle(link),
                    Excerpt: "",
                    Note: "",
                    Type: "video",
                    Source: "tiktok",
                    Tags: ["tiktok"],
                    CollectionHint: null,
                    CreatedIso: ParseDateToIso(pendingDate),
                    FileKind: "text"));
                pendingDate = null;
            }
        }

        return items;
    }

    private static string BuildTikTokTitle(string url)
    {
        var m = Regex.Match(url, @"/video/(\d+)");
        return m.Success ? $"TikTok {m.Groups[1].Value}" : "TikTok video";
    }

    public static List<ImportedItem> ParseTwitterXExportJson(string content)
    {
        var items = new List<ImportedItem>();
        if (string.IsNullOrWhiteSpace(content))
            return items;

        var json = content.TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        var wrapperMatch = YtdWrapperRegex().Match(json);
        if (wrapperMatch.Success)
        {
            json = json[wrapperMatch.Length..].Trim();
            if (json.EndsWith(';'))
                json = json[..^1].TrimEnd();
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return items;

            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                // Official X archive wraps entries in { "like": {...} } / { "bookmark": {...} } / { "tweet": {...} }
                JsonElement obj = entry;
                if (entry.TryGetProperty("like", out var likeObj) && likeObj.ValueKind == JsonValueKind.Object)
                    obj = likeObj;
                else if (entry.TryGetProperty("bookmark", out var bmObj) && bmObj.ValueKind == JsonValueKind.Object)
                    obj = bmObj;
                else if (entry.TryGetProperty("tweet", out var twObj) && twObj.ValueKind == JsonValueKind.Object)
                    obj = twObj;

                var text = (GetString(obj, "full_text")
                            ?? GetString(obj, "fullText")
                            ?? GetString(obj, "text")
                            ?? GetString(obj, "content")
                            ?? "").Trim();

                var id = GetString(obj, "id_str")
                         ?? GetString(obj, "tweetId")
                         ?? GetString(obj, "id")
                         ?? (obj.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.Number ? idProp.GetRawText() : null);

                var handle = GetString(obj, "screen_name")
                             ?? GetString(obj, "username")
                             ?? GetString(obj, "author")
                             ?? (obj.TryGetProperty("user", out var userObj) && userObj.ValueKind == JsonValueKind.Object
                                 ? GetString(userObj, "screen_name") ?? GetString(userObj, "username")
                                 : null);

                var url = (GetString(obj, "url")
                           ?? GetString(obj, "expanded_url")
                           ?? GetString(obj, "expandedUrl")
                           ?? GetString(obj, "tweet_url")
                           ?? GetString(obj, "link"))?.Trim();

                if (string.IsNullOrEmpty(url) && !string.IsNullOrEmpty(id))
                {
                    var cleanHandle = string.IsNullOrWhiteSpace(handle) ? "i/web" : handle.Trim().TrimStart('@');
                    url = $"https://x.com/{cleanHandle}/status/{id.Trim()}";
                }

                if (string.IsNullOrEmpty(url) && string.IsNullOrEmpty(text))
                    continue;

                var createdRaw = GetString(obj, "created_at") ?? GetString(obj, "createdAt") ?? GetString(obj, "date");
                var createdIso = ParseDateToIso(createdRaw);

                var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
                var title = !string.IsNullOrEmpty(firstLine)
                    ? Truncate(firstLine, 100)
                    : !string.IsNullOrEmpty(handle)
                        ? $"@{handle.TrimStart('@')}"
                        : url ?? "X post";

                var tags = new List<string> { "x" };
                if (obj.TryGetProperty("tags", out var tagsProp) && tagsProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tagsProp.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.String)
                            AddUniqueTag(tags, t.GetString());
                    }
                }

                // Extract hashtags from post text (concise, max 4 total tags)
                if (!string.IsNullOrEmpty(text) && tags.Count < 4)
                {
                    foreach (Match hm in HashtagRegex().Matches(text))
                    {
                        AddUniqueTag(tags, hm.Groups[1].Value);
                        if (tags.Count >= 4) break;
                    }
                }

                var colHint = (GetString(obj, "folder") ?? GetString(obj, "collection") ?? GetString(obj, "folder_name"))?.Trim();

                items.Add(new ImportedItem(
                    Url: url ?? "",
                    Title: title,
                    Excerpt: Truncate(text, 280),
                    Note: text,
                    Type: "link",
                    Source: "twitter",
                    Tags: tags,
                    CollectionHint: string.IsNullOrEmpty(colHint) ? null : colHint,
                    CreatedIso: createdIso,
                    FileKind: "json"));
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return items;
    }

    public static List<ImportedItem> ParseTsuyuJson(string json)
    {
        var items = new List<ImportedItem>();
        if (string.IsNullOrWhiteSpace(json))
            return items;

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement arr;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
                arr = doc.RootElement;
            else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                     doc.RootElement.TryGetProperty("items", out var itemsProp) &&
                     itemsProp.ValueKind == JsonValueKind.Array)
                arr = itemsProp;
            else
                return items;

            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;

                var url = (GetString(entry, "url") ?? "").Trim();
                var title = (GetString(entry, "title") ?? url).Trim();
                var excerpt = GetString(entry, "excerpt") ?? "";
                var note = GetString(entry, "note") ?? "";
                var type = GetString(entry, "type") ?? InferTypeFromUrl(url);
                var source = GetString(entry, "source") ?? "tsuyu-json";
                var col = GetString(entry, "collection");
                var created = GetString(entry, "createdAt") ?? GetString(entry, "created");
                var fileKind = GetString(entry, "fileKind");

                var tags = new List<string>();
                if (entry.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tagsEl.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.String)
                            AddUniqueTag(tags, t.GetString());
                    }
                }

                items.Add(new ImportedItem(url, title, excerpt, note, type, source, tags, col, created, fileKind));
            }
        }
        catch (JsonException)
        {
            return [];
        }

        return items;
    }

    public static ImportedItem ParseMarkdownNote(string fileName, string content)
    {
        var raw = (content ?? "").TrimStart('\uFEFF').Replace("\r\n", "\n");
        string? fmTitle = null;
        string? fmUrl = null;
        string? fmCollection = null;
        string? fmDate = null;
        var tags = new List<string>();
        string body = raw;

        if (raw.StartsWith("---\n", StringComparison.Ordinal))
        {
            var endIdx = raw.IndexOf("\n---\n", 4, StringComparison.Ordinal);
            int bodyOffset = endIdx >= 0 ? endIdx + 5 : -1;

            if (endIdx < 0 && raw.EndsWith("\n---", StringComparison.Ordinal))
            {
                endIdx = raw.Length - 4;
                bodyOffset = raw.Length;
            }

            if (endIdx >= 0)
            {
                var frontmatter = raw[4..endIdx];
                body = raw[bodyOffset..];

                string? currentListKey = null;
                foreach (var rawLine in frontmatter.Split('\n'))
                {
                    var trimmed = rawLine.Trim();
                    if (trimmed.Length == 0 || trimmed.StartsWith('#'))
                        continue;

                    if (trimmed.StartsWith("- ", StringComparison.Ordinal) && currentListKey == "tags")
                    {
                        AddUniqueTag(tags, Unquote(trimmed[2..].Trim()));
                        continue;
                    }

                    currentListKey = null;
                    var colon = trimmed.IndexOf(':');
                    if (colon <= 0)
                        continue;

                    var key = trimmed[..colon].Trim().ToLowerInvariant();
                    var val = trimmed[(colon + 1)..].Trim();

                    switch (key)
                    {
                        case "title":
                            fmTitle = Unquote(val);
                            break;
                        case "url" or "link" or "source":
                            fmUrl = Unquote(val);
                            break;
                        case "collection" or "folder" or "category":
                            fmCollection = Unquote(val);
                            break;
                        case "date" or "created" or "created_at":
                            fmDate = ParseDateToIso(Unquote(val)) ?? Unquote(val);
                            break;
                        case "tags":
                            if (string.IsNullOrEmpty(val))
                            {
                                currentListKey = "tags";
                            }
                            else if (val.StartsWith('[') && val.EndsWith(']'))
                            {
                                foreach (var t in val[1..^1].Split(','))
                                    AddUniqueTag(tags, Unquote(t.Trim()));
                            }
                            else
                            {
                                foreach (var t in val.Split(','))
                                    AddUniqueTag(tags, Unquote(t.Trim()));
                            }
                            break;
                    }
                }
            }
        }

        body = body.Trim();

        // Determine title: frontmatter -> first markdown H1 -> filename without extension
        var title = fmTitle;
        if (string.IsNullOrWhiteSpace(title))
        {
            foreach (var line in body.Split('\n'))
            {
                var l = line.Trim();
                if (l.StartsWith("# ", StringComparison.Ordinal))
                {
                    title = l[2..].Trim();
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(title))
            title = Path.GetFileNameWithoutExtension(fileName ?? "") is { Length: > 0 } stem ? stem : "Untitled note";

        // Build excerpt from first 1-2 meaningful body lines (skipping leading H1 headings)
        var excerptLines = new List<string>();
        foreach (var line in body.Split('\n'))
        {
            var l = line.Trim();
            if (l.Length == 0)
            {
                if (excerptLines.Count > 0) break;
                continue;
            }
            if (excerptLines.Count == 0 && l.StartsWith('#'))
                continue;
            excerptLines.Add(l);
            if (excerptLines.Count >= 2)
                break;
        }
        var excerpt = Truncate(string.Join(" ", excerptLines), 240);

        return new ImportedItem(
            Url: fmUrl ?? "",
            Title: title,
            Excerpt: excerpt,
            Note: body,
            Type: "note",
            Source: "note",
            Tags: tags,
            CollectionHint: string.IsNullOrWhiteSpace(fmCollection) ? null : fmCollection.Trim(),
            CreatedIso: string.IsNullOrWhiteSpace(fmDate) ? null : fmDate,
            FileKind: "markdown");
    }

    public static async Task<List<ImportedItem>> ImportFromDirectoryAsync(
        string dirPath,
        bool recursive = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            throw new ArgumentException("Directory path is required.", nameof(dirPath));

        var fullDir = Path.GetFullPath(dirPath);
        if (!Directory.Exists(fullDir))
            throw new DirectoryNotFoundException($"Directory not found: {fullDir}");

        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var allFiles = Directory.EnumerateFiles(fullDir, "*", option)
            .Select(Path.GetFullPath)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();

        var items = new List<ImportedItem>();
        var otherFiles = new List<string>();

        foreach (var file in allFiles)
        {
            ct.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(file);
            if (NoteExtensions.Contains(ext))
            {
                var content = await File.ReadAllTextAsync(file, ct);
                var note = ParseMarkdownNote(file, content);
                if (string.IsNullOrWhiteSpace(note.Url))
                    note = note with { Url = new Uri(file).AbsoluteUri };
                if (note.CreatedIso is null)
                    note = note with { CreatedIso = File.GetLastWriteTimeUtc(file).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) };
                items.Add(note);
            }
            else
            {
                otherFiles.Add(file);
            }
        }

        if (otherFiles.Count > 0)
        {
            var classified = await FileClassifier.ClassifyBatchAsync(otherFiles, ct);
            foreach (var c in classified)
            {
                var fullPath = Path.GetFullPath(c.FilePath);
                var created = File.Exists(fullPath)
                    ? File.GetLastWriteTimeUtc(fullPath).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
                    : null;

                items.Add(new ImportedItem(
                    Url: new Uri(fullPath).AbsoluteUri,
                    Title: c.FileName,
                    Excerpt: $"{c.Label} ({c.MimeType}, {FormatBytes(c.SizeBytes)})",
                    Note: "",
                    Type: c.TsuyuType,
                    Source: "file-import",
                    Tags: [.. c.SuggestedTags],
                    CollectionHint: c.SuggestedCollection,
                    CreatedIso: created,
                    FileKind: c.Label));
            }
        }

        return items;
    }

    private static Dictionary<string, string> ParseHtmlAttributes(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match am in HtmlAttrRegex().Matches(raw))
        {
            var key = am.Groups["k"].Value;
            var val = am.Groups["vq"].Success ? am.Groups["vq"].Value
                    : am.Groups["vs"].Success ? am.Groups["vs"].Value
                    : am.Groups["vu"].Value;
            dict[key] = val;
        }
        return dict;
    }

    private static string? BuildFolderPath(Stack<string> stack)
    {
        var parts = stack.Reverse().Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        return parts.Count == 0 ? null : string.Join(" / ", parts);
    }

    private static string StripTags(string html) =>
        Regex.Replace(html, @"<[^>]+>", "").Trim();

    private static string InferTypeFromUrl(string url)
    {
        var lower = url.ToLowerInvariant();
        if (lower.Contains("youtube.com/watch") || lower.Contains("youtu.be/") ||
            lower.Contains("vimeo.com/") || lower.Contains("tiktok.com/") ||
            lower.Contains("instagram.com/reel/") || lower.EndsWith(".mp4") || lower.EndsWith(".webm"))
            return "video";
        if (lower.EndsWith(".png") || lower.EndsWith(".jpg") || lower.EndsWith(".jpeg") ||
            lower.EndsWith(".gif") || lower.EndsWith(".webp") || lower.EndsWith(".svg"))
            return "image";
        if (lower.EndsWith(".pdf") || lower.EndsWith(".epub"))
            return "document";
        if (lower.EndsWith(".mp3") || lower.EndsWith(".wav") || lower.EndsWith(".ogg") || lower.EndsWith(".flac"))
            return "audio";
        return "link";
    }

    private static List<string> SplitTags(string raw)
    {
        var list = new List<string>();
        foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries))
            AddUniqueTag(list, part);
        return list;
    }

    private static void AddUniqueTag(List<string> list, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        var norm = raw.Trim().TrimStart('#').ToLowerInvariant();
        norm = Regex.Replace(norm, @"\s+", "-");
        if (norm.Length > 0 && !list.Contains(norm, StringComparer.Ordinal))
            list.Add(norm);
    }

    private static string? UnixToIso(long value)
    {
        try
        {
            var dto = value > 100_000_000_000L
                ? DateTimeOffset.FromUnixTimeMilliseconds(value)
                : DateTimeOffset.FromUnixTimeSeconds(value);
            return dto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static string? ParseDateToIso(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();

        // Twitter legacy date format: "Wed Oct 10 20:19:24 +0000 2018"
        var normalizedTwitter = Regex.Replace(trimmed, @"([+-]\d{2})(\d{2})(\s+\d{4})$", "$1:$2$3");
        if (DateTimeOffset.TryParseExact(
                normalizedTwitter,
                "ddd MMM dd HH:mm:ss zzz yyyy",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var twitterDto))
        {
            return twitterDto.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var dto))
        {
            return dto.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static string Unquote(string val)
    {
        if (val.Length >= 2 &&
            ((val[0] == '"' && val[^1] == '"') || (val[0] == '\'' && val[^1] == '\'')))
            return val[1..^1];
        return val;
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..Math.Max(0, maxLen - 1)].TrimEnd() + "…";

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static long? GetLong(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var v) ? v : null;

    private static string? GetNestedString(JsonElement obj, string key1, string key2) =>
        obj.TryGetProperty(key1, out var nested) && nested.ValueKind == JsonValueKind.Object
            ? GetString(nested, key2)
            : null;

    private static bool TryGetNestedArray(JsonElement root, string[] path, out JsonElement array)
    {
        var cur = root;
        foreach (var step in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(step, out var next))
            {
                array = default;
                return false;
            }
            cur = next;
        }
        if (cur.ValueKind == JsonValueKind.Array)
        {
            array = cur;
            return true;
        }
        array = default;
        return false;
    }

    [GeneratedRegex(@"^\s*window\.YTD\.[\w.]+\s*=\s*", RegexOptions.IgnoreCase)]
    private static partial Regex YtdWrapperRegex();

    [GeneratedRegex(
        @"<H3\b[^>]*>(?<h3>.*?)</H3>|(?<dlopen><DL\b[^>]*>)|(?<dlclose></DL>)|<A\b(?<attrs>[^>]*)>(?<title>.*?)</A>|<DD\b[^>]*>(?<dd>[^<]*(?:<(?!(?:/?DL|DT|H3|A)\b)[^>]*>[^<]*)*)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex NetscapeTokenRegex();

    [GeneratedRegex(@"(?<k>[A-Za-z0-9_-]+)\s*=\s*(?:""(?<vq>[^""]*)""|'(?<vs>[^']*)'|(?<vu>[^\s>]+))")]
    private static partial Regex HtmlAttrRegex();

    [GeneratedRegex(@"(?<!\w)#([A-Za-z0-9_]{2,32})")]
    private static partial Regex HashtagRegex();
}
