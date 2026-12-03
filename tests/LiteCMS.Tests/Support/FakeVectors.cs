using LiteCMS.Core;
using LiteCMS.Search;

namespace LiteCMS.Tests.Support;

/// <summary>
/// Deterministic "embedding": hashed bag of words with a few synonyms folded together, L2-normalised.
/// Good enough to show that semantic search finds meaning that shares no exact keyword.
/// </summary>
public sealed class FakeEmbedder(string modelId = "fake-v1") : IEmbedder
{
    private static readonly Dictionary<string, string> Synonyms = new()
    {
        ["cost"] = "price", ["costs"] = "price", ["pricing"] = "price", ["prices"] = "price", ["plans"] = "price", ["much"] = "price",
        ["photos"] = "image", ["pictures"] = "image", ["gallery"] = "image", ["slides"] = "image",
    };

    public string ModelId { get; } = modelId;
    public int Dimensions => 64;
    public int Calls { get; private set; }

    public Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, EmbedPurpose purpose, CancellationToken ct = default)
    {
        Calls++;
        return Task.FromResult(texts.Select(Embed).ToArray());
    }

    private float[] Embed(string text)
    {
        var v = new float[Dimensions];
        foreach (var raw in text.ToLowerInvariant().Split([' ', ',', '.', '\n', '?', '›', '"'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.Length < 3) continue;
            var w = Synonyms.GetValueOrDefault(raw, raw);
            v[(int)((uint)StringComparer.Ordinal.GetHashCode(w) % Dimensions)] += 1;
        }
        var n = MathF.Sqrt(v.Sum(x => x * x));
        if (n > 0) for (var i = 0; i < v.Length; i++) v[i] /= n;
        return v;
    }
}

/// <summary>Vector store over the in-memory search rows, with the same permission filter.</summary>
public sealed class InMemoryVectorStore(InMemorySearch rows, string modelId) : IVectorStore
{
    private readonly Dictionary<string, (float[] V, string Model)> _vectors = new();

    private static string Key(IndexDocument d, SearchChunk c) => $"{d.VersionId}|{c.JsonPath}";

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);

    public Task<IReadOnlyList<PendingChunk>> PendingAsync(string model, int max, CancellationToken ct = default)
    {
        var list = rows.Rows.Select((r, i) => (r, i))
            .Where(x => !_vectors.TryGetValue(Key(x.r.Doc, x.r.Chunk), out var e) || e.Model != model)
            .Take(max).Select(x => new PendingChunk(x.i, RankFusion.EmbeddingText(x.r.Chunk.Title, x.r.Chunk.Body, x.r.Chunk.Keywords))).ToList();
        return Task.FromResult<IReadOnlyList<PendingChunk>>(list);
    }

    public Task SaveAsync(IReadOnlyList<(long Id, float[] Vector)> embeddings, string model, CancellationToken ct = default)
    {
        var all = rows.Rows;
        foreach (var (id, v) in embeddings) _vectors[Key(all[(int)id].Doc, all[(int)id].Chunk)] = (v, model);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SearchHit>> NearestAsync(SearchScope scope, SearchQuery q, float[] vector, int take, string? excludeItemId = null, CancellationToken ct = default)
    {
        var hits = rows.Rows
            .Where(r => scope.SiteIds.Contains(r.Doc.SiteId) && InMemorySearch.Visible(scope, r.Doc) && r.Doc.ItemId != excludeItemId
                        && (q.SchemaKey is null || r.Doc.SchemaKey == q.SchemaKey) && (q.Kind is null || r.Doc.ItemKind == q.Kind))
            .Where(r => _vectors.TryGetValue(Key(r.Doc, r.Chunk), out var e) && e.Model == modelId)
            .Select(r =>
            {
                var v = _vectors[Key(r.Doc, r.Chunk)].V;
                var cos = v.Zip(vector, (a, b) => (double)a * b).Sum();
                return new SearchHit(r.Doc.SiteId, r.Doc.ItemId, r.Doc.VersionId, r.Doc.ItemKind, r.Doc.SchemaKey, r.Doc.State, r.Doc.Path,
                    r.Chunk.JsonPath, r.Chunk.Title, r.Chunk.Body, cos);
            })
            .Where(h => h.Score > 0)
            .GroupBy(h => h.ItemId).Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score).Take(take).ToList();
        return Task.FromResult<IReadOnlyList<SearchHit>>(hits);
    }
}
