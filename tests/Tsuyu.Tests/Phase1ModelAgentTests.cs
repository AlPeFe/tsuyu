using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Tsuyu.Tests;

public sealed class Phase1ModelAgentTests
{
    [Theory]
    [InlineData("https://www.instagram.com/p/C12345/", null, "instagram")]
    [InlineData("https://instagr.am/p/C12345/", null, "instagram")]
    [InlineData("https://www.tiktok.com/@user/video/123", null, "tiktok")]
    [InlineData("https://vm.tiktok.com/ZM12345/", null, "tiktok")]
    [InlineData("https://x.com/user/status/123", null, "x")]
    [InlineData("https://twitter.com/user/status/123", null, "x")]
    [InlineData("https://mobile.twitter.com/user/status/123", null, "x")]
    [InlineData("https://t.co/abcde", null, "x")]
    [InlineData("https://www.youtube.com/watch?v=abc123", null, "youtube")]
    [InlineData("https://m.youtube.com/watch?v=abc123", null, "youtube")]
    [InlineData("https://youtu.be/abc123", null, "youtube")]
    [InlineData("https://www.reddit.com/r/dotnet/comments/abc", null, "reddit")]
    [InlineData("https://old.reddit.com/r/dotnet", null, "reddit")]
    [InlineData("https://redd.it/abc123", null, "reddit")]
    [InlineData("https://github.com/AlPeFe/tsuyu", null, "github")]
    [InlineData("https://gist.github.com/user/123", null, "github")]
    [InlineData("https://example.org/post", null, "web")]
    [InlineData("https://not-x.com/post", null, "web")]
    [InlineData("https://mygithub.com/repo", null, "web")]
    [InlineData("", "note", "note")]
    [InlineData("   ", null, "note")]
    [InlineData(null, null, "note")]
    [InlineData("", "file", "file")]
    [InlineData("https://example.org/file.pdf", "file", "file")]
    [InlineData("https://example.org/note", "note", "note")]
    public void InferSourceFromUrl_ResolvesExpectedSource(string? url, string? type, string expected)
    {
        Assert.Equal(expected, Models.InferSourceFromUrl(url, type));
    }

    [Theory]
    [InlineData("link", true)]
    [InlineData("article", true)]
    [InlineData("image", true)]
    [InlineData("video", true)]
    [InlineData("document", true)]
    [InlineData("audio", true)]
    [InlineData("note", true)]
    [InlineData("file", true)]
    [InlineData("NOTE", true)]
    [InlineData("unknown", false)]
    [InlineData("", false)]
    public void IsValidType_IncludesNoteAndFile(string type, bool expected)
    {
        Assert.Equal(expected, Models.IsValidType(type));
    }

    [Fact]
    public void EmptyUrlHelpers_HandlePureNoteAndFileSafely()
    {
        Assert.Equal("", Models.NormalizeUrl(""));
        Assert.Equal("", Models.NormalizeUrl("   "));
        Assert.Equal("", Models.NormalizeUrl(null));
        Assert.Equal("", Models.ExtractDomain(""));
        Assert.Equal("", Models.ExtractDomain("   "));
        Assert.Equal("", Models.HashUrl(""));
        Assert.Equal("", Models.HashUrl("   "));
        Assert.Equal("", Models.HashUrl(null));

        var note = Models.MakeBookmark("", title: "Idea rápida", note: "Recordar probar #dotnet");
        Assert.Equal("", note.Url);
        Assert.Equal("", note.UrlHash);
        Assert.Equal("", note.Domain);
        Assert.Equal("note", note.Type);
        Assert.Equal("note", note.Source);
        Assert.Equal("", note.Favicon);

        var file = Models.MakeBookmark("", title: "informe.pdf", type: "file");
        file.FileKind = "pdf";
        Assert.Equal("file", file.Type);
        Assert.Equal("file", file.Source);
        Assert.Equal("pdf", file.FileKind);

        var entry = Models.ToIndexEntry(file);
        Assert.Equal("", entry.Url);
        Assert.Equal("", entry.UrlHash);
        Assert.Equal("file", entry.Source);
        Assert.Equal("pdf", entry.FileKind);
    }

    [Fact]
    public void ToIndexEntry_PreservesSourceAndFileKindAndInfersWhenEmpty()
    {
        var bm = Models.MakeBookmark("https://github.com/AlPeFe/tsuyu", title: "tsuyu");
        bm.FileKind = "markdown";

        var entry = Models.ToIndexEntry(bm);
        Assert.Equal("github", entry.Source);
        Assert.Equal("markdown", entry.FileKind);

        var legacySourceEmpty = new Bookmark
        {
            Id = "bm_legacy",
            Url = "https://youtu.be/abc",
            Title = "Demo",
            Type = "video",
            Source = "",
        };
        var inferredEntry = Models.ToIndexEntry(legacySourceEmpty);
        Assert.Equal("youtube", inferredEntry.Source);
    }

    [Fact]
    public void LegacyBookmarkJson_DeserializesWithBackwardCompatibleDefaults()
    {
        const string legacyJson = """
            {
              "id": "bm_20260101000000_abcd1234",
              "url": "https://example.com/article",
              "urlHash": "0123456789abcdef",
              "domain": "example.com",
              "title": "Legacy Bookmark",
              "excerpt": "Saved before phase 1",
              "note": "",
              "collectionId": "reading",
              "tags": ["legacy"],
              "type": "article",
              "agent": {
                "autoTagged": true,
                "autoClassified": false,
                "summary": "Resumen antiguo"
              }
            }
            """;

        var bm = JsonSerializer.Deserialize<Bookmark>(legacyJson, JsonDefaults.Indented);
        Assert.NotNull(bm);
        Assert.Equal("web", bm!.Source);
        Assert.Null(bm.FileKind);
        Assert.Null(bm.Agent.ContentKind);
        Assert.Null(bm.Agent.Extracted);
        Assert.Equal("Resumen antiguo", bm.Agent.Summary);

        var idx = JsonSerializer.Deserialize<BookmarkIndexEntry>(legacyJson, JsonDefaults.Indented);
        Assert.NotNull(idx);
        Assert.Equal("web", idx!.Source);
        Assert.Null(idx.FileKind);
    }

    [Theory]
    [InlineData("""{"collectionId":"dev","tags":["dotnet"]}""", "dev")]
    [InlineData("```json\n{\"collectionId\":\"ai\",\"tags\":[\"llm\"]}\n```", "ai")]
    [InlineData("Aquí tienes el resultado:\n```json\n{\"collectionId\":\"reading\",\"summary\":\"ok\"}\n```\nEspero que sirva.", "reading")]
    [InlineData("<think>Analizando el contenido {interno}</think>\n{\"collectionId\":\"design\",\"contentKind\":\"herramienta\"}", "design")]
    [InlineData("Respuesta: {\"collectionId\":\"dev\",\"summary\":\"Uso de {llaves} en C#\"}", "dev")]
    public void ExtractJsonObject_ParsesResilientlyFromSmallModels(string raw, string expectedCollection)
    {
        var obj = AgentEngine.ExtractJsonObject(raw);
        Assert.NotNull(obj);
        Assert.Equal(expectedCollection, obj!["collectionId"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sin json aqui")]
    [InlineData("[1, 2, 3]")]
    [InlineData("{roto")]
    public void ExtractJsonObject_ReturnsNullForInvalidInputs(string? raw)
    {
        Assert.Null(AgentEngine.ExtractJsonObject(raw));
    }

    [Theory]
    [InlineData("http://tsuyu-ai:8080/v1", true)]
    [InlineData("http://localhost:11434/v1", true)]
    [InlineData("http://127.0.0.1:8080/v1", true)]
    [InlineData("http://ollama:11434/v1", true)]
    [InlineData("http://192.168.1.50:8080/v1", true)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("https://openrouter.ai/api/v1", false)]
    public void IsLocalOrDockerHost_DetectsLocalEndpoints(string baseUrl, bool expected)
    {
        Assert.Equal(expected, AgentEngine.IsLocalOrDockerHost(baseUrl));
    }

    [Fact]
    public void HeuristicOrganize_ExtractsFactsAndInfersContentKind()
    {
        var cols = Models.DefaultCollections();
        var cfg = Models.DefaultConfig();

        var note = Models.MakeBookmark(
            "",
            title: "Tutorial de RAG #ia #dotnet",
            note: "Con @alpefe para el evento del 2026-12-20, coste 29.90€");
        var sugg = AgentEngine.HeuristicOrganize(note, cols, [], cfg);

        Assert.Equal("tutorial", sugg.ContentKind);
        Assert.Contains("ia", sugg.Tags);
        Assert.Contains("dotnet", sugg.Tags);
        Assert.NotNull(sugg.Extracted);
        Assert.Equal("2026-12-20", sugg.Extracted!["date"]?.GetValue<string>());
        Assert.Equal("29.90€", sugg.Extracted["price"]?.GetValue<string>());
        Assert.Contains("@alpefe", sugg.Extracted["mentions"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Contains("ia", sugg.Extracted["hashtags"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.NotEmpty(sugg.Summary);

        var plainNote = Models.MakeBookmark("", title: "Lista de compras", note: "Leche y pan");
        var plainSugg = AgentEngine.HeuristicOrganize(plainNote, cols, [], cfg);
        Assert.Equal("nota", plainSugg.ContentKind);
        Assert.Null(plainSugg.Extracted);

        var gh = Models.MakeBookmark("https://github.com/dotnet/runtime", title: ".NET Runtime");
        Assert.Equal("herramienta", AgentEngine.HeuristicOrganize(gh, cols, [], cfg).ContentKind);

        var yt = Models.MakeBookmark("https://youtube.com/watch?v=123", title: "Charla de arquitectura");
        Assert.Equal("video", AgentEngine.HeuristicOrganize(yt, cols, [], cfg).ContentKind);

        var recipe = Models.MakeBookmark("https://example.org/ramen", title: "Receta de ramen casero");
        Assert.Equal("receta", AgentEngine.HeuristicOrganize(recipe, cols, [], cfg).ContentKind);
    }

    [Fact]
    public void ApplyOrganize_PersistsContentKindAndExtracted()
    {
        var bm = Models.MakeBookmark("", title: "Nota con #rust");
        var extracted = new JsonObject
        {
            ["hashtags"] = new JsonArray("rust"),
            ["author"] = "Pol",
        };
        var sugg = new OrganizeSuggestion(
            "dev",
            ["rust"],
            "note",
            "Nota técnica sobre Rust",
            [],
            "hybrid+llm",
            ContentKind: "nota",
            Extracted: extracted);

        AgentEngine.ApplyOrganize(bm, sugg);

        Assert.Equal("dev", bm.CollectionId);
        Assert.Equal("nota", bm.Agent.ContentKind);
        Assert.NotNull(bm.Agent.Extracted);
        Assert.Equal("Pol", bm.Agent.Extracted!["author"]?.GetValue<string>());
        Assert.True(bm.Agent.AutoTagged);
        Assert.True(bm.Agent.AutoClassified);
        Assert.NotNull(bm.Agent.LastReviewed);

        // Ensure applying a legacy 6-arg suggestion does not wipe existing metadata
        var legacySugg = new OrganizeSuggestion("reading", ["rust"], "note", "Actualizado", [], "heuristic");
        AgentEngine.ApplyOrganize(bm, legacySugg);
        Assert.Equal("nota", bm.Agent.ContentKind);
        Assert.Equal("Pol", bm.Agent.Extracted["author"]?.GetValue<string>());
    }
}
