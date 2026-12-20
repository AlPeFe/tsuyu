using System.Text.Json.Nodes;
using Xunit;

namespace Tsuyu.Tests;

public class Phase4EncoderIntegrationTests
{
    private static List<CollectionItem> SampleCollections() =>
    [
        new() { Id = "recetas", Title = "Recetas", Description = "Cocina, platos e ingredientes" },
        new() { Id = "dev", Title = "Desarrollo", Description = "Código, Rust, .NET y Docker" },
        new() { Id = "viajes", Title = "Viajes", Description = "Sitios, restaurantes y rutas" },
    ];

    [Fact]
    public void ParseEncoderResponse_AppliesCollectionTagsContentKindAndExtracted()
    {
        var bm = Models.MakeBookmark(
            "https://www.tiktok.com/@chef/video/123",
            title: "Pasta cremosa de champiñones en 15 minutos con parmesano");
        var cfg = Models.DefaultConfig();
        var heuristic = AgentEngine.HeuristicOrganize(bm, SampleCollections(), ["cocina", "cena"], cfg);

        var encoderJson = """
            {
              "collectionId": "recetas",
              "collectionScore": 0.95,
              "contentKind": "receta",
              "tags": ["cocina", "cena", "pasta-cremosa", "champiñones"],
              "extracted": {
                "plato": "Pasta cremosa",
                "ingrediente": ["champiñones", "parmesano"],
                "tiempo": "15 minutos"
              },
              "entities": [],
              "latencyMs": 31,
              "engine": "gliner2-rs"
            }
            """;

        var result = AgentEngine.ParseEncoderResponse(encoderJson, bm, heuristic, SampleCollections(), maxTags: 5);
        Assert.NotNull(result);
        Assert.Equal("recetas", result!.CollectionId);
        Assert.Equal("hybrid+encoder", result.Engine);
        Assert.Equal("receta", result.ContentKind);
        Assert.Contains("cocina", result.Tags);
        Assert.Contains("pasta-cremosa", result.Tags);
        Assert.NotNull(result.Extracted);
        Assert.Equal("Pasta cremosa", result.Extracted!["plato"]?.GetValue<string>());
        Assert.Equal("15 minutos", result.Extracted["tiempo"]?.GetValue<string>());
        Assert.Equal(2, result.Extracted["ingrediente"]?.AsArray().Count);
    }

    [Fact]
    public void ParseEncoderResponse_PreservesExplicitRuleCollectionOverEncoder()
    {
        var bm = Models.MakeBookmark("https://github.com/AlPeFe/tsuyu", title: "Receta de despliegue Docker");
        var cfg = Models.DefaultConfig(); // has builtin rule-github -> dev
        var heuristic = AgentEngine.HeuristicOrganize(bm, SampleCollections(), [], cfg);

        var encoderJson = """
            {
              "collectionId": "recetas",
              "collectionScore": 0.72,
              "contentKind": "herramienta",
              "tags": ["docker", "dotnet"],
              "extracted": { "herramienta": "Docker" }
            }
            """;

        var result = AgentEngine.ParseEncoderResponse(encoderJson, bm, heuristic, SampleCollections(), maxTags: 5);
        Assert.NotNull(result);
        Assert.Equal("dev", result!.CollectionId);
        Assert.Contains("docker", result.Tags);
        Assert.Equal("Docker", result.Extracted?["herramienta"]?.GetValue<string>());
    }

    [Fact]
    public void ResolveEncoderUrl_OnlyTrustsEnvironmentVariableNotMutableConfig()
    {
        var cfg = Models.DefaultConfig();
        Assert.Equal("http://tsuyu-encoder:8081", AgentEngine.ResolveEncoderUrl(cfg, envOverride: "http://tsuyu-encoder:8081/"));

        // Mutable config.json must NOT override encoder URL (prevents config-driven SSRF)
        cfg["agent"]!["encoder"] = new JsonObject
        {
            ["enabled"] = true,
            ["baseUrl"] = "http://169.254.169.254/",
        };
        Assert.Null(AgentEngine.ResolveEncoderUrl(cfg, envOverride: ""));
        Assert.Null(AgentEngine.ResolveEncoderUrl(cfg, envOverride: "file:///etc/passwd"));
    }

    [Fact]
    public void ParseEncoderResponse_ReturnsNullOnInvalidPayload()
    {
        var bm = Models.MakeBookmark("", title: "Nota rápida", type: "note");
        var heuristic = AgentEngine.HeuristicOrganize(bm, SampleCollections(), [], Models.DefaultConfig());
        Assert.Null(AgentEngine.ParseEncoderResponse("not-json", bm, heuristic, SampleCollections()));
    }
}
