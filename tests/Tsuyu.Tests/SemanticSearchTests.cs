using System.Text.Json.Nodes;
using Tsuyu;
using Xunit;

namespace Tsuyu.Tests;

public sealed class SemanticSearchTests
{
    [Fact]
    public void SemanticIndex_PersistsAndScoresUnitVectors()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"tsuyu-sem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var path = Path.Combine(tmp, "semantic-index.json");
            var idx = new SemanticIndex(path);

            idx.Upsert("bm_1", "hash1", [3f, 4f]); // normalized -> [0.6, 0.8]
            idx.Upsert("bm_2", "hash2", [1f, 0f]); // normalized -> [1.0, 0.0]

            Assert.Equal(2, idx.Count);
            Assert.True(idx.HasFresh("bm_1", "hash1"));
            Assert.False(idx.HasFresh("bm_1", "different"));

            // Reload from disk
            var reloaded = new SemanticIndex(path);
            Assert.Equal(2, reloaded.Count);
            var scores = reloaded.ScoreCandidates([0.6f, 0.8f], ["bm_1", "bm_2"]);
            Assert.True(scores["bm_1"] > 0.999f);
            Assert.True(scores["bm_2"] < 0.61f);

            reloaded.Remove("bm_2");
            Assert.Equal(1, reloaded.Count);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void HybridRank_SurfacesZeroKeywordOverlapSemanticMatches()
    {
        var items = new List<BookmarkIndexEntry>
        {
            new() { Id = "bm_pasta", Title = "Pasta cremosa de pesto y burrata", Excerpt = "15 minutos al horno", CollectionId = "recetas" },
            new() { Id = "bm_docker", Title = "Docker Compose reverse proxy Linux", Excerpt = "Cloudflare Tunnel", CollectionId = "dev" },
            new() { Id = "bm_trash", Title = "Cena italiana", Trashed = true },
        };

        var semScores = new Dictionary<string, float>
        {
            ["bm_pasta"] = 0.845f,
            ["bm_docker"] = 0.720f,
            ["bm_trash"] = 0.950f,
        };

        // Zero literal word overlap with "Pasta cremosa de pesto y burrata", yet semantic score surfaces it!
        var hits = SemanticIndex.HybridRank("cena italiana rápida", items, semScores, limit: 10);
        Assert.Single(hits);
        Assert.Equal("bm_pasta", hits[0].Id);
        Assert.Equal(0.0, hits[0].LexicalScore);
        Assert.True(hits[0].SemanticScore >= 0.84);
    }

    [Fact]
    public void ParseEncoderResponse_ExtractsEmbeddingVectorWhenProvided()
    {
        var bm = Models.MakeBookmark("https://example.com/pasta", "Pasta al pesto", "Receta rápida");
        var cols = new List<CollectionItem> { new() { Id = "recetas", Title = "Recetas" } };
        var fallback = AgentEngine.HeuristicOrganize(bm, cols, [], Models.DefaultConfig());

        var raw = """
        {
          "collectionId": "recetas",
          "collectionScore": 0.85,
          "contentKind": "receta",
          "tags": ["receta"],
          "embedding": [0.1, 0.2, 0.3, 0.4]
        }
        """;

        var parsed = AgentEngine.ParseEncoderResponse(raw, bm, fallback, cols);
        Assert.NotNull(parsed);
        Assert.Equal("recetas", parsed!.CollectionId);
        Assert.Equal("receta", parsed.ContentKind);
        Assert.NotNull(parsed.Embedding);
        Assert.Equal(4, parsed.Embedding!.Length);
        Assert.Equal(0.3f, parsed.Embedding[2], 4);
    }

    [Fact]
    public void IsEncoderEnabled_RespectsVaultAgentModeToggle()
    {
        var encCfg = Models.DefaultConfig();
        Assert.True(AgentEngine.IsEncoderEnabled(encCfg, envOverride: "http://tsuyu-encoder:8081"));
        Assert.False(AgentEngine.IsEncoderEnabled(encCfg, envOverride: ""));

        var heuristicCfg = Models.DefaultConfig();
        Models.SetNested(heuristicCfg, "agent.mode", JsonValue.Create("heuristic"));
        Assert.False(AgentEngine.IsEncoderEnabled(heuristicCfg, envOverride: "http://tsuyu-encoder:8081"));

        var disabledCfg = Models.DefaultConfig();
        Models.SetNested(disabledCfg, "agent.enabled", JsonValue.Create(false));
        Assert.False(AgentEngine.IsEncoderEnabled(disabledCfg, envOverride: "http://tsuyu-encoder:8081"));
    }
}
