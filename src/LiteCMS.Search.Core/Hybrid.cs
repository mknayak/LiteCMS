using LiteCMS.Core;

namespace LiteCMS.Search;

public enum EmbedPurpose { Query, Passage }

/// <summary>
/// Turns text into normalised vectors. The default is a local 384-dimension ONNX model (no API key);
/// LiteCMS.Search.Vector also adapts any Microsoft.Extensions.AI IEmbeddingGenerator, so a cloud model can be swapped in.
/// </summary>
public interface IEmbedder
{
    /// <summary>Stored with every chunk; a different model id triggers background re-embedding.</summary>
    string ModelId { get; }
    int Dimensions { get; }
    Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, EmbedPurpose purpose, CancellationToken ct = default);
}

/// <summary>A chunk that still needs an embedding (new, or embedded by another model).</summary>
public sealed record PendingChunk(long Id, string Text);

/// <summary>Vector storage and nearest-neighbour search, permission-filtered inside the query.</summary>
public interface IVectorStore
{
    /// <summary>False when the database has no vector support; search then stays keyword-only.</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
    Task<IReadOnlyList<SearchHit>> NearestAsync(SearchScope scope, SearchQuery query, float[] vector, int take, string? excludeItemId = null, CancellationToken ct = default);
    Task<IReadOnlyList<PendingChunk>> PendingAsync(string modelId, int max, CancellationToken ct = default);
    Task SaveAsync(IReadOnlyList<(long Id, float[] Vector)> embeddings, string modelId, CancellationToken ct = default);
}

public sealed record SimilarQuery(string Text, string? SchemaKey = null, ItemKind? Kind = null, string? ExcludeItemId = null, int Take = 5);

/// <summary>A near-duplicate candidate. Similarity is 0..1 (cosine for vectors, trigram for keyword fallback).</summary>
public sealed record SimilarHit(SearchHit Hit, double Similarity, string Method);

/// <summary>Search plus near-duplicate lookup. Implemented by keyword search alone, or by <see cref="HybridSearchService"/>.</summary>
public interface ISimilaritySearch
{
    Task<IReadOnlyList<SimilarHit>> FindSimilarAsync(SearchScope scope, SimilarQuery query, CancellationToken ct = default);
}

public static class RankFusion
{
    /// <summary>
    /// Reciprocal rank fusion: score = Σ 1 / (k + rank). Neither list's score scale dominates.
    /// Lists are ranked best-first; items are identified by item id.
    /// </summary>
    public static List<SearchHit> Merge(IReadOnlyList<IReadOnlyList<SearchHit>> lists, int k = 60, int take = 10)
    {
        var scores = new Dictionary<string, double>();
        var best = new Dictionary<string, SearchHit>();
        foreach (var list in lists)
            for (var rank = 0; rank < list.Count; rank++)
            {
                var hit = list[rank];
                scores[hit.ItemId] = scores.GetValueOrDefault(hit.ItemId) + 1.0 / (k + rank + 1);
                // Keep the hit from the list that ranked it highest (its snippet and JSON path explain the match).
                if (!best.TryGetValue(hit.ItemId, out var b) || rank < RankIn(list, b)) best[hit.ItemId] = hit;
            }
        return scores.OrderByDescending(s => s.Value)
            .Select(s => best[s.Key] with { Score = Math.Round(s.Value, 5) })
            .Take(take).ToList();

        static int RankIn(IReadOnlyList<SearchHit> list, SearchHit h)
        {
            for (var i = 0; i < list.Count; i++) if (list[i].ItemId == h.ItemId) return i;
            return int.MaxValue;
        }
    }

    /// <summary>Text sent to the embedding model for a chunk: its context header, body and keywords.</summary>
    public static string EmbeddingText(string title, string body, string keywords)
    {
        var text = $"{title}\n{body}\n{keywords}".Trim();
        return text.Length > 2000 ? text[..2000] : text;
    }
}

/// <summary>
/// Hybrid authoring search: keyword (full-text + trigram) and vector queries in parallel, merged with
/// reciprocal rank fusion (k = 60). Both queries apply the caller's permission scope before ranking.
/// Falls back to keyword search when no embedder or vector store is configured.
/// </summary>
public sealed class HybridSearchService(ISearchService keyword, ISimilaritySearch keywordSimilarity, IVectorStore? vectors, IEmbedder? embedder)
    : ISearchService, ISimilaritySearch
{
    private bool? _available;

    public async Task<bool> SemanticEnabledAsync(CancellationToken ct = default)
    {
        if (vectors is null || embedder is null) return false;
        return _available ??= await vectors.IsAvailableAsync(ct);
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(SearchScope scope, SearchQuery query, CancellationToken ct = default)
    {
        var take = Math.Clamp(query.Take, 1, 50);
        if (query.Mode == SearchMode.Keyword || !await SemanticEnabledAsync(ct))
            return await keyword.SearchAsync(scope, query, ct);

        var vectorTask = VectorAsync(scope, query, ct);
        if (query.Mode == SearchMode.Semantic) return (await vectorTask).Take(take).ToList();

        var keywordTask = keyword.SearchAsync(scope, query with { Take = 50 }, ct);
        await Task.WhenAll(keywordTask, vectorTask);
        var kw = keywordTask.Result;
        var merged = RankFusion.Merge([kw, vectorTask.Result], take: 50);
        // Boost: exact matches on keyword fields (codes, SKUs) stay on top.
        var exact = kw.Where(h => h.Score >= 1.0).Select(h => h.ItemId).ToHashSet();
        return merged.Select(h => exact.Contains(h.ItemId) ? h with { Score = Math.Round(h.Score + 1.0 / 60, 5) } : h)
            .OrderByDescending(h => h.Score).Take(take).ToList();
    }

    private async Task<IReadOnlyList<SearchHit>> VectorAsync(SearchScope scope, SearchQuery query, CancellationToken ct)
    {
        var vector = (await embedder!.EmbedAsync([query.Text], EmbedPurpose.Query, ct))[0];
        return await vectors!.NearestAsync(scope, query, vector, 50, null, ct);
    }

    public async Task<IReadOnlyList<SimilarHit>> FindSimilarAsync(SearchScope scope, SimilarQuery query, CancellationToken ct = default)
    {
        if (!await SemanticEnabledAsync(ct)) return await keywordSimilarity.FindSimilarAsync(scope, query, ct);
        var vector = (await embedder!.EmbedAsync([query.Text], EmbedPurpose.Passage, ct))[0];
        var hits = await vectors!.NearestAsync(scope, new SearchQuery(query.Text, query.SchemaKey, Kind: query.Kind), vector,
            Math.Clamp(query.Take, 1, 20), query.ExcludeItemId, ct);
        return hits.Select(h => new SimilarHit(h, Math.Round(h.Score, 3), "embedding")).ToList();
    }
}

/// <summary>Embeds chunks that have no embedding yet (or one from another model). Run by the Worker.</summary>
public sealed class EmbeddingBackfill(IVectorStore vectors, IEmbedder embedder)
{
    public async Task<int> RunOnceAsync(int batch = 32, CancellationToken ct = default)
    {
        if (!await vectors.IsAvailableAsync(ct)) return 0;
        var pending = await vectors.PendingAsync(embedder.ModelId, batch, ct);
        if (pending.Count == 0) return 0;
        var vectorsOut = await embedder.EmbedAsync(pending.Select(p => p.Text).ToList(), EmbedPurpose.Passage, ct);
        await vectors.SaveAsync(pending.Select((p, i) => (p.Id, vectorsOut[i])).ToList(), embedder.ModelId, ct);
        return pending.Count;
    }
}
