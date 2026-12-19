using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tsuyu;

public sealed record OrganizeSuggestion(
    string CollectionId,
    List<string> Tags,
    string Type,
    string Summary,
    List<string> MatchedRules,
    string Engine,
    string? ContentKind = null,
    JsonObject? Extracted = null);

public static class AgentEngine
{
    private static readonly Dictionary<string, (string[] Keywords, string[] Domains)> BuiltinSignals = new()
    {
        ["ai"] = (
            ["llm", "agent", "agentic", "mcp", "model context protocol", "openai", "anthropic", "claude", "gemini", "gpt", "ollama", "rag", "prompt", "transformer", "huggingface", "deepseek", "llama", "copilot"],
            ["openai.com", "anthropic.com", "huggingface.co", "deepmind.google", "ollama.com", "modelcontextprotocol.io"]
        ),
        ["dev"] = (
            ["github", "git", "dotnet", "csharp", "python", "rust", "golang", "typescript", "javascript", "docker", "kubernetes", "linux", "api", "sdk", "cli", "database", "postgres", "sqlite", "firefox", "webextension", "code"],
            ["github.com", "gitlab.com", "developer.mozilla.org", "learn.microsoft.com", "stackoverflow.com", "nuget.org", "crates.io", "npmjs.com"]
        ),
        ["design"] = (
            ["design", "ui", "ux", "figma", "typography", "color", "css", "tailwind", "svg", "icon", "moodboard", "camera", "fujifilm", "optics", "photo"],
            ["figma.com", "dribbble.com", "behance.net", "awwwards.com", "unsplash.com", "lucide.dev"]
        ),
        ["reading"] = (
            ["paper", "arxiv", "research", "essay", "guide", "tutorial", "book", "article", "study", "newsletter", "blog"],
            ["arxiv.org", "medium.com", "substack.com", "wikipedia.org", "paulgraham.com", "news.ycombinator.com"]
        ),
    };

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "your", "have", "are", "how", "why", "what",
        "para", "como", "con", "por", "una", "uno", "los", "las", "del", "que", "sobre", "desde", "todo",
    };

    public static (string? CollectionId, string? Type, List<string> Tags, List<string> MatchedRules) EvaluateRules(
        Bookmark bm, JsonArray? rules)
    {
        string? col = null;
        string? type = null;
        var tags = new List<string>();
        var matched = new List<string>();
        if (rules is null) return (null, null, tags, matched);

        var urlLow = bm.Url.ToLowerInvariant();
        var domainLow = bm.Domain.ToLowerInvariant();
        var textLow = $"{bm.Title} {bm.Excerpt} {bm.Note}".ToLowerInvariant();

        foreach (var node in rules)
        {
            if (node is not JsonObject rule) continue;
            if (rule["enabled"]?.GetValue<bool>() == false) continue;

            var cond = rule["match"] as JsonObject;
            bool ok = true;
            if (cond is not null)
            {
                var domC = cond["domainContains"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(domC) && !domainLow.Contains(domC, StringComparison.OrdinalIgnoreCase)) ok = false;
                var urlC = cond["urlContains"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(urlC) && !urlLow.Contains(urlC, StringComparison.OrdinalIgnoreCase)) ok = false;
                var titleC = cond["titleContains"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(titleC) && !bm.Title.Contains(titleC, StringComparison.OrdinalIgnoreCase)) ok = false;
                var textC = cond["textContains"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(textC) && !textLow.Contains(textC, StringComparison.OrdinalIgnoreCase)) ok = false;
            }
            if (!ok) continue;

            matched.Add(rule["name"]?.GetValue<string>() ?? rule["id"]?.GetValue<string>() ?? "rule");
            if (rule["actions"] is JsonObject actions)
            {
                if (actions["collectionId"]?.GetValue<string>() is string ac && !string.IsNullOrEmpty(ac)) col = ac;
                if (actions["type"]?.GetValue<string>() is string at && !string.IsNullOrEmpty(at)) type = at;
                if (actions["addTags"] is JsonArray addTags)
                    tags.AddRange(addTags.Select(x => x?.GetValue<string>() ?? ""));
            }
        }
        return (col, type, Models.NormalizeTags(tags), matched);
    }

    private static readonly Regex HashtagRegex = new(@"(?<=^|[\s(])#([a-zA-Z0-9áéíóúÁÉÍÓÚñÑ][a-zA-Z0-9áéíóúÁÉÍÓÚñÑ_-]{1,30})", RegexOptions.Compiled);
    private static readonly Regex MentionRegex = new(@"(?<=^|[\s(])@([a-zA-Z0-9_][a-zA-Z0-9_.-]{1,30})", RegexOptions.Compiled);
    private static readonly Regex PriceRegex = new(@"(?:[€$£]\s?\d{1,6}(?:[.,]\d{1,2})?|\d{1,6}(?:[.,]\d{1,2})?\s?(?:€|eur|usd|gbp|\$|£))", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IsoDateRegex = new(@"\b(20\d{2}-\d{2}-\d{2})\b", RegexOptions.Compiled);
    private static readonly Regex ThinkBlockRegex = new(@"<think>.*?</think>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex CodeFenceRegex = new(@"^```(?:json)?\s*(.*?)\s*```$", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);

    public static bool IsLocalOrDockerHost(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)) return false;
        var host = uri.Host.ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1" or "0.0.0.0" or "host.docker.internal" or "tsuyu-ai")
            return true;
        if (host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal))
            return true;
        if (!host.Contains('.'))
            return true;
        if (System.Net.IPAddress.TryParse(host, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
                return true;
        }
        return false;
    }

    public static JsonObject? ExtractJsonObject(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var cleaned = ThinkBlockRegex.Replace(raw, "").Trim();
        var fence = CodeFenceRegex.Match(cleaned);
        if (fence.Success)
            cleaned = fence.Groups[1].Value.Trim();

        static JsonObject? TryParseObject(string candidate)
        {
            try { return JsonNode.Parse(candidate) as JsonObject; }
            catch { return null; }
        }

        var direct = TryParseObject(cleaned);
        if (direct is not null) return direct;

        // Try fenced block embedded inside surrounding prose
        var embeddedFence = Regex.Match(cleaned, @"```(?:json)?\s*(\{.*?\})\s*```", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (embeddedFence.Success)
        {
            var parsed = TryParseObject(embeddedFence.Groups[1].Value.Trim());
            if (parsed is not null) return parsed;
        }

        // Scan outermost balanced {...} object respecting JSON strings/escapes
        for (int i = 0; i < cleaned.Length; i++)
        {
            if (cleaned[i] != '{') continue;
            int depth = 0;
            bool inStr = false;
            bool esc = false;
            for (int j = i; j < cleaned.Length; j++)
            {
                char c = cleaned[j];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                }
                else
                {
                    if (c == '"') inStr = true;
                    else if (c == '{') depth++;
                    else if (c == '}')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            var parsed = TryParseObject(cleaned[i..(j + 1)]);
                            if (parsed is not null) return parsed;
                            break;
                        }
                    }
                }
            }
        }

        // Final fallback: first '{' to last '}'
        var start = cleaned.IndexOf('{');
        var end = cleaned.LastIndexOf('}');
        if (start >= 0 && end > start)
            return TryParseObject(cleaned[start..(end + 1)]);

        return null;
    }

    private static string InferContentKind(Bookmark bm, string effectiveType, string text)
    {
        if (Regex.IsMatch(text, @"\b(tutorial|how[- ]to|gu[ií]a|paso a paso|step[- ]by[- ]step|curso|course)\b"))
            return "tutorial";
        if (Regex.IsMatch(text, @"\b(receta|recipe|ingredientes|ingredients)\b"))
            return "receta";
        if (Regex.IsMatch(text, @"\b(restaurante|restaurant|cafeter[ií]a|hotel|museo|direcci[oó]n|ubicaci[oó]n)\b")
            || text.Contains("google.com/maps") || text.Contains("maps.app.goo.gl"))
            return "lugar";
        if (Regex.IsMatch(text, @"\b(herramienta|tool|cli|sdk|library|librer[ií]a|framework|open[- ]source)\b")
            || string.Equals(bm.Source, "github", StringComparison.OrdinalIgnoreCase))
            return "herramienta";
        if (effectiveType == "video") return "video";
        if (effectiveType == "note") return "nota";
        if (effectiveType == "article" || Regex.IsMatch(text, @"\b(art[ií]culo|article|essay|ensayo|blog|newsletter)\b"))
            return "articulo";
        return "referencia";
    }

    private static (List<string> Hashtags, JsonObject? Extracted) ExtractOfflineFacts(Bookmark bm)
    {
        var rawText = $"{bm.Title}\n{bm.Excerpt}\n{bm.Note}";
        var hashtags = HashtagRegex.Matches(rawText)
            .Select(m => m.Groups[1].Value.TrimEnd('.', ','))
            .Where(t => Regex.IsMatch(t, @"[a-zA-ZáéíóúÁÉÍÓÚñÑ]"))
            .Select(t => t.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var mentions = MentionRegex.Matches(rawText)
            .Select(m => "@" + m.Groups[1].Value.TrimEnd('.', ','))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var prices = PriceRegex.Matches(rawText)
            .Select(m => m.Value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var dates = IsoDateRegex.Matches(rawText)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var extracted = new JsonObject();
        if (hashtags.Count > 0)
            extracted["hashtags"] = new JsonArray(hashtags.Select(h => (JsonNode?)JsonValue.Create(h)).ToArray());
        if (mentions.Count > 0)
            extracted["mentions"] = new JsonArray(mentions.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());
        if (prices.Count == 1)
            extracted["price"] = prices[0];
        else if (prices.Count > 1)
            extracted["prices"] = new JsonArray(prices.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray());
        if (dates.Count == 1)
            extracted["date"] = dates[0];
        else if (dates.Count > 1)
            extracted["dates"] = new JsonArray(dates.Select(d => (JsonNode?)JsonValue.Create(d)).ToArray());

        return (hashtags, extracted.Count > 0 ? extracted : null);
    }

    public static void ApplyOrganize(Bookmark bm, OrganizeSuggestion sugg)
    {
        bm.CollectionId = sugg.CollectionId;
        bm.Tags = sugg.Tags;
        bm.Type = sugg.Type;
        bm.Agent.AutoTagged = true;
        bm.Agent.AutoClassified = true;
        bm.Agent.Summary = sugg.Summary;
        if (!string.IsNullOrWhiteSpace(sugg.ContentKind))
            bm.Agent.ContentKind = sugg.ContentKind;
        if (sugg.Extracted is not null && sugg.Extracted.Count > 0)
            bm.Agent.Extracted = sugg.Extracted.DeepClone().AsObject();
        bm.Agent.LastReviewed = Models.NowIso();
    }

    public static OrganizeSuggestion HeuristicOrganize(
        Bookmark bm, IReadOnlyList<CollectionItem> collections, IReadOnlyCollection<string> existingTags, JsonObject config)
    {
        var agentCfg = config["agent"] as JsonObject;
        var (ruleCol, ruleType, ruleTags, matchedRules) = EvaluateRules(bm, agentCfg?["rules"] as JsonArray);

        var colIds = collections.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var text = $"{bm.Title} {bm.Excerpt} {bm.Note} {bm.Url}".ToLowerInvariant();
        var domain = bm.Domain.ToLowerInvariant();

        var (hashtags, extracted) = ExtractOfflineFacts(bm);
        var scores = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var suggestedTags = new List<string>(ruleTags);
        suggestedTags.AddRange(hashtags);

        foreach (var col in collections)
        {
            double score = 0;
            foreach (Match m in Regex.Matches($"{col.Title} {col.Description}".ToLowerInvariant(), @"[a-z0-9áéíóúñ]{3,}"))
            {
                if (!Stopwords.Contains(m.Value) && text.Contains(m.Value)) score += 1.5;
            }
            if (BuiltinSignals.TryGetValue(col.Id, out var sig))
            {
                if (!string.IsNullOrEmpty(domain) && sig.Domains.Any(d => domain.Contains(d))) score += 4.0;
                foreach (var kw in sig.Keywords)
                {
                    if (text.Contains(kw))
                    {
                        score += 2.0;
                        if (kw.Length <= 18 && !kw.Contains(' ')) suggestedTags.Add(kw);
                    }
                }
            }
            if (score > 0) scores[col.Id] = score;
        }

        foreach (var t in existingTags)
        {
            if (t.Length >= 3 && Regex.IsMatch(text, $@"\b{Regex.Escape(t)}\b", RegexOptions.IgnoreCase))
                suggestedTags.Add(t);
        }

        string? chosenCol = !string.IsNullOrEmpty(ruleCol) && colIds.Contains(ruleCol) ? ruleCol : null;
        if (chosenCol is null && scores.Count > 0)
        {
            var best = scores.OrderByDescending(kv => kv.Value).First();
            if (best.Value >= 2.0) chosenCol = best.Key;
        }

        var maxTags = agentCfg?["maxSuggestedTags"]?.GetValue<int>() ?? 5;
        var mergedTags = Models.NormalizeTags(bm.Tags.Concat(suggestedTags))
            .Take(Math.Max(maxTags, bm.Tags.Count))
            .ToList();

        var effectiveType = ruleType ?? bm.Type;
        var contentKind = InferContentKind(bm, effectiveType, text);

        var summary = !string.IsNullOrWhiteSpace(bm.Excerpt)
            ? bm.Excerpt
            : !string.IsNullOrWhiteSpace(bm.Note)
                ? bm.Note
                : (!string.IsNullOrEmpty(domain) || !string.IsNullOrEmpty(bm.Url))
                    ? $"Recurso guardado de {(string.IsNullOrEmpty(domain) ? bm.Url : domain)}"
                    : "Nota guardada";
        if (summary.Length > 220) summary = summary[..220];

        return new OrganizeSuggestion(
            chosenCol ?? (string.IsNullOrEmpty(bm.CollectionId) ? "unsorted" : bm.CollectionId),
            mergedTags,
            effectiveType,
            summary,
            matchedRules,
            "heuristic",
            contentKind,
            extracted);
    }

    private static async Task<JsonObject?> CallLlmJsonAsync(string prompt, JsonObject? llmCfg, CancellationToken ct)
    {
        var envProvider = Environment.GetEnvironmentVariable("TSUYU_LLM_PROVIDER")?.Trim();
        var envBaseUrl = Environment.GetEnvironmentVariable("TSUYU_LLM_BASE_URL")?.Trim();
        var envModel = Environment.GetEnvironmentVariable("TSUYU_LLM_MODEL")?.Trim();
        var envApiKey = Environment.GetEnvironmentVariable("TSUYU_LLM_API_KEY")?.Trim();

        var provider = (!string.IsNullOrEmpty(envProvider)
            ? envProvider
            : llmCfg?["provider"]?.GetValue<string>() ?? "none").ToLowerInvariant();
        if (provider == "none") return null;

        var apiKey = !string.IsNullOrEmpty(envApiKey)
            ? envApiKey
            : llmCfg?["apiKey"]?.GetValue<string>()?.Trim() ?? "";
        if (string.IsNullOrEmpty(apiKey) && llmCfg?["apiKeyEnv"]?.GetValue<string>() is string envName && !string.IsNullOrEmpty(envName))
            apiKey = Environment.GetEnvironmentVariable(envName) ?? "";

        if (provider is "openai_compatible" or "ollama")
        {
            var baseUrl = (!string.IsNullOrEmpty(envBaseUrl)
                ? envBaseUrl
                : llmCfg?["baseUrl"]?.GetValue<string>() ?? (provider == "ollama" ? "http://localhost:11434/v1" : "https://api.openai.com/v1")).TrimEnd('/');
            var model = !string.IsNullOrEmpty(envModel)
                ? envModel
                : llmCfg?["model"]?.GetValue<string>() ?? (provider == "ollama" ? "llama3.2" : "gpt-4o-mini");

            if (provider == "openai_compatible" && string.IsNullOrEmpty(apiKey) && !IsLocalOrDockerHost(baseUrl))
                return null;

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            if (!string.IsNullOrEmpty(apiKey)) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                model,
                temperature = llmCfg?["temperature"]?.GetValue<double>() ?? 0.2,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = "You are tsuyu's bookmark organizer agent. Return strict JSON only." },
                    new { role = "user", content = prompt },
                },
            }), Encoding.UTF8, "application/json");

            try
            {
                using var resp = await http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) return null;
                var content = ExtractJsonObject(await resp.Content.ReadAsStringAsync(ct))?["choices"]?[0]?["message"]?["content"]?.GetValue<string>();
                return ExtractJsonObject(content);
            }
            catch { return null; }
        }
        return null;
    }

    public static string? ResolveEncoderUrl(JsonObject? config, string? envOverride = null)
    {
        var envUrl = (envOverride ?? Environment.GetEnvironmentVariable("TSUYU_ENCODER_URL"))?.Trim();
        if (!string.IsNullOrEmpty(envUrl)) return envUrl.TrimEnd('/');

        var agentCfg = config?["agent"] as JsonObject;
        var encCfg = agentCfg?["encoder"] as JsonObject;
        if (encCfg is not null)
        {
            if (encCfg["enabled"]?.GetValue<bool>() == false) return null;
            var url = encCfg["baseUrl"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrEmpty(url)) return url.TrimEnd('/');
        }

        var llmCfg = agentCfg?["llm"] as JsonObject;
        var provider = (Environment.GetEnvironmentVariable("TSUYU_LLM_PROVIDER")?.Trim()
            ?? llmCfg?["provider"]?.GetValue<string>() ?? "").ToLowerInvariant();
        if (provider == "encoder")
        {
            var url = (Environment.GetEnvironmentVariable("TSUYU_LLM_BASE_URL")?.Trim()
                ?? llmCfg?["baseUrl"]?.GetValue<string>()?.Trim());
            return string.IsNullOrEmpty(url) ? "http://tsuyu-encoder:8081" : url.TrimEnd('/');
        }
        return null;
    }

    public static OrganizeSuggestion? ParseEncoderResponse(
        string? rawJson,
        Bookmark bm,
        OrganizeSuggestion heuristicFallback,
        IReadOnlyList<CollectionItem> collections,
        int maxTags = 5)
    {
        var node = ExtractJsonObject(rawJson);
        if (node is null) return null;

        var validCols = collections.Select(c => c.Id).Append("unsorted").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var encCol = node["collectionId"]?.GetValue<string>()?.Trim();
        bool hasRuleCollection = heuristicFallback.MatchedRules.Count > 0
            && !string.Equals(heuristicFallback.CollectionId, "unsorted", StringComparison.OrdinalIgnoreCase);

        var chosenCol = hasRuleCollection
            ? heuristicFallback.CollectionId
            : (!string.IsNullOrEmpty(encCol) && validCols.Contains(encCol) && !encCol.Equals("unsorted", StringComparison.OrdinalIgnoreCase)
                ? encCol
                : heuristicFallback.CollectionId);

        var encTags = node["tags"] is JsonArray ta
            ? ta.Select(x => x?.GetValue<string>() ?? "").Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
            : new List<string>();
        var mergedTags = Models.NormalizeTags(bm.Tags.Concat(encTags).Concat(heuristicFallback.Tags))
            .Take(Math.Max(maxTags, bm.Tags.Count))
            .ToList();

        var contentKind = node["contentKind"]?.GetValue<string>()?.Trim().ToLowerInvariant();
        if (contentKind?.Length > 40) contentKind = contentKind[..40];

        JsonObject? mergedExtracted = heuristicFallback.Extracted is not null
            ? heuristicFallback.Extracted.DeepClone().AsObject()
            : null;
        if (node["extracted"] is JsonObject encExtracted)
        {
            mergedExtracted ??= new JsonObject();
            foreach (var kv in encExtracted)
            {
                if (kv.Value is null) continue;
                if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out var sv) && string.IsNullOrWhiteSpace(sv)) continue;
                if (kv.Value is JsonArray ja && ja.Count == 0) continue;
                mergedExtracted[kv.Key] = kv.Value.DeepClone();
            }
            if (mergedExtracted.Count == 0) mergedExtracted = null;
        }

        return heuristicFallback with
        {
            CollectionId = chosenCol,
            Tags = mergedTags,
            Engine = "hybrid+encoder",
            ContentKind = !string.IsNullOrWhiteSpace(contentKind) ? contentKind : heuristicFallback.ContentKind,
            Extracted = mergedExtracted,
        };
    }

    private static async Task<OrganizeSuggestion?> CallEncoderAsync(
        string encoderBaseUrl,
        Bookmark bm,
        OrganizeSuggestion heuristicFallback,
        IReadOnlyList<CollectionItem> collections,
        IReadOnlyCollection<string> existingTags,
        int maxTags,
        CancellationToken ct)
    {
        var text = string.Join("\n", new[] { bm.Title, bm.Excerpt, bm.Note }.Where(s => !string.IsNullOrWhiteSpace(s))).Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{encoderBaseUrl.TrimEnd('/')}/analyze");
            req.Content = new StringContent(JsonSerializer.Serialize(new
            {
                text,
                collections = collections.Select(c => new { id = c.Id, title = c.Title, description = c.Description }),
                existingTags = existingTags.Take(40),
                maxTags,
            }), Encoding.UTF8, "application/json");

            using var resp = await http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var body = await resp.Content.ReadAsStringAsync(ct);
            return ParseEncoderResponse(body, bm, heuristicFallback, collections, maxTags);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<OrganizeSuggestion> OrganizeBookmarkAsync(
        Bookmark bm, IReadOnlyList<CollectionItem> collections, IReadOnlyCollection<string> existingTags, JsonObject config, CancellationToken ct = default)
    {
        var suggestion = HeuristicOrganize(bm, collections, existingTags, config);
        var mode = (config["agent"]?["mode"]?.GetValue<string>() ?? "hybrid").ToLowerInvariant();
        var maxTags = config["agent"]?["maxSuggestedTags"]?.GetValue<int>() ?? 5;

        if (mode is "encoder" or "hybrid" or "llm")
        {
            var encoderUrl = ResolveEncoderUrl(config);
            if (!string.IsNullOrEmpty(encoderUrl))
            {
                var encOut = await CallEncoderAsync(encoderUrl, bm, suggestion, collections, existingTags, maxTags, ct);
                if (encOut is not null)
                    return encOut;
            }
        }

        if (mode is "llm" or "hybrid")
        {
            var prompt = JsonSerializer.Serialize(new
            {
                task = "Classify this bookmark or note into one of the available collections (or 'unsorted'), suggest up to 5 concise lowercase tags, pick type (link|article|image|video|document|audio|note|file), pick contentKind (tutorial|herramienta|receta|articulo|video|referencia|nota|lugar), write a 1-sentence factual summary in Spanish, and extract concise structured facts into extracted (e.g. author, entities, tools, price, location, date; omit empty fields).",
                collections = collections.Select(c => new { c.Id, c.Title, c.Description }),
                existingTags = existingTags.Take(60),
                bookmark = new { bm.Url, bm.Source, bm.FileKind, bm.Title, bm.Excerpt, bm.Note },
                outputSchema = new
                {
                    collectionId = "string",
                    tags = new[] { "string" },
                    type = "string",
                    contentKind = "string",
                    summary = "string",
                    extracted = new { author = "string (optional)", entities = new[] { "string" }, tools = new[] { "string" }, price = "string (optional)", location = "string (optional)", date = "string (optional)" },
                },
            });
            var llmOut = await CallLlmJsonAsync(prompt, config["agent"]?["llm"] as JsonObject, ct);
            if (llmOut is not null)
            {
                var validCols = collections.Select(c => c.Id).Append("unsorted").ToHashSet(StringComparer.OrdinalIgnoreCase);
                var col = llmOut["collectionId"]?.GetValue<string>();
                var tags = llmOut["tags"] is JsonArray ta
                    ? Models.NormalizeTags(suggestion.Tags.Concat(ta.Select(x => x?.GetValue<string>() ?? ""))).Take(Math.Max(maxTags, bm.Tags.Count)).ToList()
                    : suggestion.Tags;
                var type = llmOut["type"]?.GetValue<string>();
                var contentKind = llmOut["contentKind"]?.GetValue<string>()?.Trim().ToLowerInvariant();
                if (contentKind?.Length > 40) contentKind = contentKind[..40];
                var sum = llmOut["summary"]?.GetValue<string>();

                JsonObject? mergedExtracted = suggestion.Extracted is not null
                    ? suggestion.Extracted.DeepClone().AsObject()
                    : null;
                if (llmOut["extracted"] is JsonObject llmExtracted)
                {
                    mergedExtracted ??= new JsonObject();
                    foreach (var kv in llmExtracted)
                    {
                        if (kv.Value is null) continue;
                        if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out var sv) && string.IsNullOrWhiteSpace(sv)) continue;
                        if (kv.Value is JsonArray ja && ja.Count == 0) continue;
                        mergedExtracted[kv.Key] = kv.Value.DeepClone();
                    }
                    if (mergedExtracted.Count == 0) mergedExtracted = null;
                }

                return suggestion with
                {
                    CollectionId = !string.IsNullOrEmpty(col) && validCols.Contains(col) ? col : suggestion.CollectionId,
                    Tags = tags,
                    Type = Models.IsValidType(type) ? type!.ToLowerInvariant() : suggestion.Type,
                    Summary = !string.IsNullOrWhiteSpace(sum) ? (sum.Length > 240 ? sum[..240] : sum) : suggestion.Summary,
                    Engine = "hybrid+llm",
                    ContentKind = !string.IsNullOrWhiteSpace(contentKind) ? contentKind : suggestion.ContentKind,
                    Extracted = mergedExtracted,
                };
            }
        }
        return suggestion;
    }

    public static async Task<JsonObject> TriageUnsortedAsync(GitHubVaultStore store, bool dryRun = false, int limit = 50, CancellationToken ct = default)
    {
        var config = await store.GetConfigAsync(ct);
        var cols = await store.GetCollectionsAsync(ct);
        var index = await store.GetIndexAsync(ct);
        var allTags = index.SelectMany(i => i.Tags).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();

        var unsorted = index.Where(i => !i.Trashed && i.CollectionId == "unsorted").Take(limit).ToList();
        var proposals = new JsonArray();
        var updated = new List<Bookmark>();

        foreach (var entry in unsorted)
        {
            var bm = await store.GetBookmarkAsync(entry.Id, ct) ?? Models.MakeBookmark(entry.Url, entry.Title, entry.Excerpt, collectionId: entry.CollectionId, tags: entry.Tags);
            var sugg = await OrganizeBookmarkAsync(bm, cols, allTags, config, ct);
            bool changed = sugg.CollectionId != bm.CollectionId
                || !sugg.Tags.ToHashSet().SetEquals(bm.Tags)
                || sugg.Type != bm.Type
                || (!string.IsNullOrWhiteSpace(sugg.ContentKind) && sugg.ContentKind != bm.Agent.ContentKind)
                || (sugg.Extracted is not null && sugg.Extracted.Count > 0 && sugg.Extracted.ToJsonString() != bm.Agent.Extracted?.ToJsonString());

            var afterNode = new JsonObject
            {
                ["collectionId"] = sugg.CollectionId,
                ["tags"] = new JsonArray(sugg.Tags.Select(t => JsonValue.Create(t)).ToArray()),
                ["type"] = sugg.Type,
                ["summary"] = sugg.Summary,
            };
            if (!string.IsNullOrWhiteSpace(sugg.ContentKind))
                afterNode["contentKind"] = sugg.ContentKind;
            if (sugg.Extracted is not null && sugg.Extracted.Count > 0)
                afterNode["extracted"] = sugg.Extracted.DeepClone();

            proposals.Add(new JsonObject
            {
                ["id"] = bm.Id,
                ["title"] = bm.Title,
                ["url"] = bm.Url,
                ["before"] = new JsonObject
                {
                    ["collectionId"] = bm.CollectionId,
                    ["tags"] = new JsonArray(bm.Tags.Select(t => JsonValue.Create(t)).ToArray()),
                    ["type"] = bm.Type,
                },
                ["after"] = afterNode,
                ["engine"] = sugg.Engine,
                ["changed"] = changed,
            });

            if (changed && !dryRun)
            {
                ApplyOrganize(bm, sugg);
                updated.Add(bm);
            }
        }

        CommitResult? commit = null;
        if (updated.Count > 0 && !dryRun)
            commit = await store.SaveBookmarksAsync(updated, message: $"agent(triage): auto-organize {updated.Count} unsorted bookmarks", ct: ct);

        return new JsonObject
        {
            ["scanned"] = unsorted.Count,
            ["changed"] = proposals.Count(p => p?["changed"]?.GetValue<bool>() == true),
            ["dryRun"] = dryRun,
            ["commit"] = commit is null ? null : JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
            ["proposals"] = proposals,
        };
    }

    public static async Task<JsonObject> AuditVaultAsync(GitHubVaultStore store, bool checkLinks = false, bool dedupe = false, CancellationToken ct = default)
    {
        var active = (await store.GetIndexAsync(ct)).Where(i => !i.Trashed).ToList();
        var duplicates = active
            .Where(i => !string.IsNullOrWhiteSpace(i.Url))
            .GroupBy(i => Models.NormalizeUrl(i.Url), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();
        var untagged = active.Where(i => i.Tags.Count == 0).ToList();
        var unsorted = active.Where(i => i.CollectionId == "unsorted").ToList();

        var broken = new JsonArray();
        if (checkLinks)
        {
            foreach (var item in active.Where(i => !string.IsNullOrWhiteSpace(i.Url)))
            {
                var (alive, status) = await MetadataFetcher.CheckAliveAsync(item.Url, ct);
                if (!alive) broken.Add(new JsonObject { ["id"] = item.Id, ["title"] = item.Title, ["url"] = item.Url, ["status"] = status });
            }
        }

        var dedupedIds = new List<string>();
        CommitResult? commit = null;
        if (dedupe && duplicates.Count > 0)
        {
            var toTrash = new List<Bookmark>();
            foreach (var grp in duplicates)
            {
                foreach (var dup in grp.OrderByDescending(x => x.Created, StringComparer.Ordinal).Skip(1))
                {
                    var full = await store.GetBookmarkAsync(dup.Id, ct);
                    if (full is not null) { full.Trashed = true; toTrash.Add(full); dedupedIds.Add(full.Id); }
                }
            }
            if (toTrash.Count > 0)
                commit = await store.SaveBookmarksAsync(toTrash, message: $"agent(audit): move {toTrash.Count} duplicate bookmarks to trash", ct: ct);
        }

        return new JsonObject
        {
            ["totalActive"] = active.Count,
            ["duplicates"] = new JsonArray(duplicates.Select(g => new JsonObject
            {
                ["url"] = g.Key,
                ["count"] = g.Count(),
                ["ids"] = new JsonArray(g.Select(x => JsonValue.Create(x.Id)).ToArray()),
            }).ToArray()),
            ["untaggedCount"] = untagged.Count,
            ["unsortedCount"] = unsorted.Count,
            ["brokenChecked"] = checkLinks,
            ["broken"] = broken,
            ["dedupedIds"] = new JsonArray(dedupedIds.Select(id => JsonValue.Create(id)).ToArray()),
            ["commit"] = commit is null ? null : JsonSerializer.SerializeToNode(commit, JsonDefaults.Indented),
        };
    }

    public static async Task<JsonObject> GenerateDigestAsync(GitHubVaultStore store, int days = 7, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-ddTHH:mm:ssZ");
        var recent = (await store.GetIndexAsync(ct)).Where(i => !i.Trashed && string.CompareOrdinal(i.Created, cutoff) >= 0).ToList();
        var cols = (await store.GetCollectionsAsync(ct)).ToDictionary(c => c.Id, c => c.Title);

        var sb = new StringBuilder();
        sb.AppendLine($"# tsuyu digest — últimos {days} días");
        sb.AppendLine();
        sb.AppendLine($"Total de marcadores nuevos: **{recent.Count}**");
        sb.AppendLine();
        foreach (var grp in recent.GroupBy(i => i.CollectionId))
        {
            var cname = cols.TryGetValue(grp.Key, out var t) ? t : (grp.Key == "unsorted" ? "Sin ordenar" : grp.Key);
            sb.AppendLine($"## {cname} ({grp.Count()})");
            sb.AppendLine();
            foreach (var it in grp)
            {
                var tags = string.Join(" ", it.Tags.Select(x => $"`#{x}`"));
                sb.AppendLine($"- [{it.Title}]({it.Url}) {tags}".TrimEnd());
                if (!string.IsNullOrWhiteSpace(it.Excerpt)) sb.AppendLine($"  - {it.Excerpt}");
            }
            sb.AppendLine();
        }

        return new JsonObject
        {
            ["days"] = days,
            ["count"] = recent.Count,
            ["markdown"] = sb.ToString(),
            ["items"] = JsonSerializer.SerializeToNode(recent, JsonDefaults.Indented),
        };
    }

    public static async Task<JsonObject> AskVaultAsync(GitHubVaultStore store, string question, int topK = 8, CancellationToken ct = default)
    {
        var tokens = Regex.Matches(question.ToLowerInvariant(), @"[a-z0-9áéíóúñ]{2,}")
            .Select(m => m.Value).Where(t => !Stopwords.Contains(t)).Distinct().ToList();

        var active = (await store.GetIndexAsync(ct)).Where(i => !i.Trashed);
        var scored = new List<(double Score, BookmarkIndexEntry Item)>();
        foreach (var item in active)
        {
            var title = item.Title.ToLowerInvariant();
            var excerpt = item.Excerpt.ToLowerInvariant();
            var tags = string.Join(' ', item.Tags).ToLowerInvariant();
            var domain = item.Domain.ToLowerInvariant();
            double score = 0;
            foreach (var tok in tokens)
            {
                if (title.Contains(tok)) score += 3.0;
                if (tags.Contains(tok)) score += 2.5;
                if (excerpt.Contains(tok)) score += 1.5;
                if (domain.Contains(tok)) score += 1.0;
            }
            if (score > 0) scored.Add((score, item));
        }

        var matches = new JsonArray();
        foreach (var (score, item) in scored.OrderByDescending(x => x.Score).Take(topK))
        {
            var full = await store.GetBookmarkAsync(item.Id, ct);
            matches.Add(new JsonObject
            {
                ["score"] = Math.Round(score, 2),
                ["id"] = item.Id,
                ["title"] = full?.Title ?? item.Title,
                ["url"] = full?.Url ?? item.Url,
                ["collectionId"] = full?.CollectionId ?? item.CollectionId,
                ["tags"] = new JsonArray((full?.Tags ?? item.Tags).Select(t => JsonValue.Create(t)).ToArray()),
                ["excerpt"] = full?.Excerpt ?? item.Excerpt,
                ["note"] = full?.Note ?? "",
                ["highlights"] = JsonSerializer.SerializeToNode(full?.Highlights ?? [], JsonDefaults.Indented),
            });
        }

        return new JsonObject { ["question"] = question, ["matchCount"] = matches.Count, ["matches"] = matches };
    }
}
