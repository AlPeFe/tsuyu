using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Tsuyu;

public sealed record SemanticMatch(string Id, double Score, double SemanticScore, double LexicalScore);

/// <summary>
/// Lightweight server-side vector index persisted outside the Git vault (in <c>dataDir/semantic-index.json</c>)
/// so semantic embeddings never bloat <c>index.json</c> or git commit diffs.
/// </summary>
public sealed class SemanticIndex
{
    private sealed class StoredRecord
    {
        public string Hash { get; set; } = "";
        public float[] Vec { get; set; } = [];
    }

    private sealed class StoredDocument
    {
        public int Version { get; set; } = 1;
        public int Dim { get; set; }
        public Dictionary<string, StoredRecord> Items { get; set; } = new(StringComparer.Ordinal);
    }

    private readonly string _filePath;
    private readonly object _gate = new();
    private readonly Dictionary<string, StoredRecord> _items = new(StringComparer.Ordinal);
    private int _dim;

    public SemanticIndex(string filePath)
    {
        _filePath = filePath;
        LoadFromDisk();
    }

    public int Count
    {
        get { lock (_gate) return _items.Count; }
    }

    public static string BuildEmbeddingText(string title, string excerpt, string note, IEnumerable<string>? tags = null)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(title)) parts.Add(title.Trim());
        if (!string.IsNullOrWhiteSpace(excerpt)) parts.Add(excerpt.Trim());
        if (!string.IsNullOrWhiteSpace(note))
        {
            var cleanNote = Models.BuildNoteExcerpt(note, 500);
            if (!string.IsNullOrWhiteSpace(cleanNote)) parts.Add(cleanNote);
        }
        if (tags is not null)
        {
            var t = string.Join(" ", tags.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => "#" + x.Trim()));
            if (!string.IsNullOrWhiteSpace(t)) parts.Add(t);
        }
        var joined = string.Join("\n", parts);
        return joined.Length > 1500 ? joined[..1500] : joined;
    }

    public static string BuildEmbeddingText(Bookmark bm) =>
        BuildEmbeddingText(bm.Title, bm.Excerpt, bm.Note, bm.Tags);

    public static string BuildEmbeddingText(BookmarkIndexEntry entry) =>
        BuildEmbeddingText(entry.Title, entry.Excerpt, "", entry.Tags);

    public static string HashText(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];

    public bool HasFresh(string id, string contentHash)
    {
        lock (_gate)
        {
            return _items.TryGetValue(id, out var rec)
                && string.Equals(rec.Hash, contentHash, StringComparison.Ordinal)
                && rec.Vec.Length > 0;
        }
    }

    public void Upsert(string id, string contentHash, float[] vector, bool persist = true)
    {
        if (string.IsNullOrWhiteSpace(id) || vector.Length == 0) return;
        var normalized = Normalize(vector);
        lock (_gate)
        {
            if (_dim == 0 || _dim != normalized.Length)
            {
                if (_dim != 0 && _dim != normalized.Length)
                    _items.Clear();
                _dim = normalized.Length;
            }
            _items[id] = new StoredRecord { Hash = contentHash, Vec = normalized };
            if (persist) SaveLocked();
        }
    }

    public void UpsertBatch(IEnumerable<(string Id, string ContentHash, float[] Vector)> entries)
    {
        bool changed = false;
        lock (_gate)
        {
            foreach (var (id, hash, vec) in entries)
            {
                if (string.IsNullOrWhiteSpace(id) || vec.Length == 0) continue;
                var norm = Normalize(vec);
                if (_dim == 0 || _dim != norm.Length)
                {
                    if (_dim != 0 && _dim != norm.Length)
                        _items.Clear();
                    _dim = norm.Length;
                }
                _items[id] = new StoredRecord { Hash = hash, Vec = norm };
                changed = true;
            }
            if (changed) SaveLocked();
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            if (_items.Remove(id))
                SaveLocked();
        }
    }

    public void PruneDeleted(ISet<string> validIds)
    {
        lock (_gate)
        {
            var stale = _items.Keys.Where(k => !validIds.Contains(k)).ToList();
            if (stale.Count == 0) return;
            foreach (var k in stale) _items.Remove(k);
            SaveLocked();
        }
    }

    /// <summary>
    /// Computes exact cosine similarity over <paramref name="candidateIds"/> using the stored unit vectors.
    /// </summary>
    public Dictionary<string, float> ScoreCandidates(float[] queryVector, IEnumerable<string> candidateIds)
    {
        var result = new Dictionary<string, float>(StringComparer.Ordinal);
        if (queryVector.Length == 0) return result;
        var q = Normalize(queryVector);
        lock (_gate)
        {
            if (_dim == 0 || _dim != q.Length) return result;
            foreach (var id in candidateIds)
            {
                if (_items.TryGetValue(id, out var rec) && rec.Vec.Length == q.Length)
                    result[id] = Dot(q, rec.Vec);
            }
        }
        return result;
    }

    /// <summary>
    /// Ensures unindexed or stale bookmarks (up to <paramref name="maxToEmbed"/>) are embedded via the encoder.
    /// </summary>
    public async Task<int> IndexMissingAsync(
        string encoderBaseUrl,
        IReadOnlyList<BookmarkIndexEntry> entries,
        int maxToEmbed = 64,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(encoderBaseUrl) || entries.Count == 0) return 0;

        var missing = new List<(string Id, string Hash, string Text)>();
        foreach (var e in entries)
        {
            if (e.Trashed) continue;
            var text = BuildEmbeddingText(e);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var hash = HashText(text);
            if (!HasFresh(e.Id, hash))
            {
                missing.Add((e.Id, hash, text));
                if (missing.Count >= maxToEmbed) break;
            }
        }
        if (missing.Count == 0) return 0;

        int indexed = 0;
        const int batchSize = 32;
        for (int offset = 0; offset < missing.Count; offset += batchSize)
        {
            var slice = missing.Skip(offset).Take(batchSize).ToList();
            var vecs = await AgentEngine.EmbedTextsAsync(
                encoderBaseUrl,
                slice.Select(x => x.Text).ToList(),
                mode: "passage",
                ct);
            if (vecs is null || vecs.Count != slice.Count) break;
            UpsertBatch(slice.Zip(vecs, (item, vec) => (item.Id, item.Hash, vec)));
            indexed += slice.Count;
        }
        return indexed;
    }

    /// <summary>
    /// Combines lexical substring/token matching with semantic cosine similarity (hybrid search).
    /// </summary>
    public static List<SemanticMatch> HybridRank(
        string query,
        IReadOnlyList<BookmarkIndexEntry> activeEntries,
        IReadOnlyDictionary<string, float>? semanticScores,
        int limit = 40,
        float semanticMinThreshold = 0.785f)
    {
        var q = (query ?? "").Trim();
        if (string.IsNullOrEmpty(q) || activeEntries.Count == 0) return [];

        var qLow = q.ToLowerInvariant();
        var tokens = qLow.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 2)
            .Distinct()
            .ToList();

        // Compute adaptive semantic floor over non-trashed active entries only
        float maxSem = 0f;
        if (semanticScores is { Count: > 0 })
        {
            foreach (var item in activeEntries)
            {
                if (item.Trashed) continue;
                if (semanticScores.TryGetValue(item.Id, out var v) && v > maxSem)
                    maxSem = v;
            }
        }
        float effectiveSemFloor = Math.Max(semanticMinThreshold, maxSem - 0.08f);

        var ranked = new List<SemanticMatch>();
        foreach (var item in activeEntries)
        {
            if (item.Trashed) continue;
            var title = item.Title.ToLowerInvariant();
            var excerpt = item.Excerpt.ToLowerInvariant();
            var tags = string.Join(' ', item.Tags).ToLowerInvariant();
            var domain = item.Domain.ToLowerInvariant();
            var url = item.Url.ToLowerInvariant();

            double lex = 0;
            if (title.Contains(qLow, StringComparison.Ordinal)) lex += 6.0;
            if (excerpt.Contains(qLow, StringComparison.Ordinal)) lex += 3.0;
            if (url.Contains(qLow, StringComparison.Ordinal)) lex += 2.0;

            int matchedTokens = 0;
            foreach (var tok in tokens)
            {
                bool hit = false;
                if (title.Contains(tok, StringComparison.Ordinal)) { lex += 3.0; hit = true; }
                if (tags.Contains(tok, StringComparison.Ordinal)) { lex += 2.5; hit = true; }
                if (excerpt.Contains(tok, StringComparison.Ordinal)) { lex += 1.5; hit = true; }
                if (domain.Contains(tok, StringComparison.Ordinal)) { lex += 1.0; hit = true; }
                if (hit) matchedTokens++;
            }
            if (tokens.Count > 1 && matchedTokens == tokens.Count)
                lex += 2.5;

            float sem = 0f;
            if (semanticScores is not null)
                semanticScores.TryGetValue(item.Id, out sem);

            bool keepByLex = lex > 0;
            bool keepBySem = sem >= effectiveSemFloor;
            if (!keepByLex && !keepBySem) continue;

            // Normalize lexical into ~0..1 range and blend with semantic similarity
            double lexNorm = lex > 0 ? Math.Min(1.0, lex / 10.0) : 0.0;
            double semNorm = sem > 0 ? Math.Clamp((sem - 0.70) / 0.25, 0.0, 1.0) : 0.0;
            double combined = keepByLex
                ? 0.65 * lexNorm + 0.35 * semNorm + 0.50 // lexical matches stay boosted above semantic-only
                : semNorm;

            ranked.Add(new SemanticMatch(item.Id, Math.Round(combined, 4), Math.Round(sem, 4), Math.Round(lex, 2)));
        }

        ranked.Sort((a, b) => b.Score.CompareTo(a.Score));
        if (ranked.Count > limit)
            ranked.RemoveRange(limit, ranked.Count - limit);
        return ranked;
    }

    public static float Dot(float[] a, float[] b)
    {
        float sum = 0f;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            sum += a[i] * b[i];
        return sum;
    }

    private static float[] Normalize(float[] vec)
    {
        double sq = 0;
        for (int i = 0; i < vec.Length; i++) sq += vec[i] * vec[i];
        var norm = (float)Math.Sqrt(sq);
        if (norm < 1e-6f) return (float[])vec.Clone();
        var outVec = new float[vec.Length];
        for (int i = 0; i < vec.Length; i++) outVec[i] = vec[i] / norm;
        return outVec;
    }

    private void LoadFromDisk()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var doc = JsonSerializer.Deserialize<StoredDocument>(File.ReadAllText(_filePath), JsonDefaults.Compact);
            if (doc is null || doc.Items is null) return;
            _dim = doc.Dim;
            foreach (var kv in doc.Items)
            {
                if (kv.Value?.Vec is { Length: > 0 })
                    _items[kv.Key] = kv.Value;
            }
        }
        catch
        {
            // Ignore corrupt/partial cache file; it will rebuild cleanly on demand
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var doc = new StoredDocument { Version = 1, Dim = _dim, Items = _items };
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(doc, JsonDefaults.Compact));
            if (!OperatingSystem.IsWindows())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                catch { }
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch
        {
            // Non-fatal: in-memory semantic index still works even on read-only paths
        }
    }
}
