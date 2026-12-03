using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using LiteCMS.Core;

namespace LiteCMS.Search.Vector;

/// <summary>
/// pgvector storage on search_document.embedding (vector(384), HNSW, cosine). Vectors are sent as text literals
/// ('[0.1,0.2,...]'::vector), so no extra driver plug-in is needed. The permission filter is part of the vector query
/// itself; on pgvector 0.8+ the iterative index scan keeps filtered results complete.
/// </summary>
public sealed class PgVectorStore(DbDataSource dataSource, string modelId) : IVectorStore
{
    private (bool Available, bool Iterative)? _caps;

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default) => (await CapsAsync(ct)).Available;

    private async Task<(bool Available, bool Iterative)> CapsAsync(CancellationToken ct)
    {
        if (_caps is { } c) return c;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT extversion FROM pg_extension WHERE extname = 'vector'),
                   EXISTS (SELECT 1 FROM information_schema.columns WHERE table_name = 'search_document' AND column_name = 'embedding')
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        var version = r.IsDBNull(0) ? null : r.GetString(0);
        var hasColumn = r.GetBoolean(1);
        var iterative = version is not null && Version.TryParse(version, out var v) && v >= new Version(0, 8);
        _caps = (version is not null && hasColumn, iterative);
        return _caps.Value;
    }

    public async Task<IReadOnlyList<SearchHit>> NearestAsync(SearchScope scope, SearchQuery q, float[] vector, int take, string? excludeItemId = null, CancellationToken ct = default)
    {
        if (scope.SiteIds.Count == 0) return [];
        var caps = await CapsAsync(ct);
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var set = conn.CreateCommand())
        {
            set.Transaction = tx;
            set.CommandText = caps.Iterative
                ? "SET LOCAL hnsw.ef_search = 100; SET LOCAL hnsw.iterative_scan = relaxed_order;"
                : "SET LOCAL hnsw.ef_search = 200;";
            await set.ExecuteNonQueryAsync(ct);
        }
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT d.site_id, d.item_id, d.version_id, d.item_kind, d.schema_key, d.state, d.path, d.json_path, d.title,
                   left(CASE WHEN d.body = '' THEN d.title ELSE d.body END, 220) AS snippet,
                   1 - (d.embedding <=> @v::vector) AS score
            FROM search_document d
            WHERE d.embedding IS NOT NULL AND d.embedding_model = @model
              AND d.site_id = ANY(@sites)
              AND (
                    (d.is_live AND d.state = 'published')
                 OR (d.state <> 'archived' AND d.site_id = ANY(@all_draft_sites))
                 OR (d.state <> 'archived' AND d.site_id = ANY(@own_draft_sites) AND d.created_by = @user)
              )
              AND (@schema::text IS NULL OR d.schema_key = @schema)
              AND (@state::text IS NULL OR d.state = @state)
              AND (@kind::text IS NULL OR d.item_kind = @kind)
              AND (@path::text IS NULL OR d.path LIKE @path || '%')
              AND (@exclude::text IS NULL OR d.item_id <> @exclude)
            ORDER BY d.embedding <=> @v::vector
            LIMIT 200
            """;
        Add(cmd, "v", ToLiteral(vector));
        Add(cmd, "model", modelId);
        Add(cmd, "sites", scope.SiteIds.ToArray());
        Add(cmd, "all_draft_sites", scope.AllDraftSiteIds.ToArray());
        Add(cmd, "own_draft_sites", scope.OwnDraftSiteIds.ToArray());
        Add(cmd, "user", scope.UserId);
        Add(cmd, "schema", q.SchemaKey);
        Add(cmd, "state", q.State is null ? null : Snake(q.State.Value.ToString()));
        Add(cmd, "kind", q.Kind is null ? null : Snake(q.Kind.Value.ToString()));
        Add(cmd, "path", q.PathPrefix);
        Add(cmd, "exclude", excludeItemId);

        var hits = new List<SearchHit>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                hits.Add(new SearchHit(r.GetString(0), r.GetString(1), r.GetString(2), ParseEnum<ItemKind>(r.GetString(3)),
                    r.IsDBNull(4) ? null : r.GetString(4), ParseEnum<VersionState>(r.GetString(5)), r.GetString(6), r.GetString(7),
                    r.GetString(8), r.GetString(9), Convert.ToDouble(r.GetValue(10), CultureInfo.InvariantCulture)));
        await tx.CommitAsync(ct);
        // Best chunk per item, nearest first.
        return hits.GroupBy(h => h.ItemId).Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score).Take(take).ToList();
    }

    public async Task<IReadOnlyList<PendingChunk>> PendingAsync(string model, int max, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, body, keywords FROM search_document
            WHERE embedding IS NULL OR embedding_model IS DISTINCT FROM @model
            ORDER BY id LIMIT @max
            """;
        Add(cmd, "model", model);
        Add(cmd, "max", max);
        var list = new List<PendingChunk>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new PendingChunk(r.GetInt64(0), RankFusion.EmbeddingText(r.GetString(1), r.GetString(2), r.GetString(3))));
        return list;
    }

    public async Task SaveAsync(IReadOnlyList<(long Id, float[] Vector)> embeddings, string model, CancellationToken ct = default)
    {
        if (embeddings.Count == 0) return;
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE search_document d SET embedding = x.v::vector, embedding_model = @model
            FROM unnest(@ids::bigint[], @vs::text[]) AS x(id, v)
            WHERE d.id = x.id
            """;
        Add(cmd, "model", model);
        Add(cmd, "ids", embeddings.Select(e => e.Id).ToArray());
        Add(cmd, "vs", embeddings.Select(e => ToLiteral(e.Vector)).ToArray());
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static string ToLiteral(float[] v)
    {
        var sb = new StringBuilder(v.Length * 10).Append('[');
        for (var i = 0; i < v.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(v[i].ToString("G7", CultureInfo.InvariantCulture));
        }
        return sb.Append(']').ToString();
    }

    private static void Add(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        if (value is null or string) p.DbType = DbType.String;
        else if (value is int) p.DbType = DbType.Int32;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static T ParseEnum<T>(string snake) where T : struct, Enum => Enum.Parse<T>(snake.Replace("_", ""), true);
}
