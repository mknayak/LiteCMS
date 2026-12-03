using System.Data;
using System.Data.Common;
using LiteCMS.Core;

namespace LiteCMS.Search.Db;

/// <summary>
/// Authoring search in PostgreSQL: weighted tsvector (title A, body B, keywords C) plus pg_trgm similarity on
/// title and keyword fields. Permission filters run inside the SQL, before ranking, so a result list never
/// reveals titles, snippets or counts of items the caller cannot read.
/// Phase 2 adds LiteCMS.Search.Vector (pgvector + local ONNX embeddings) and merges both lists with RRF.
/// </summary>
public sealed class PgSearch(DbDataSource dataSource, string textSearchConfig = "english") : ISearchIndexer, ISearchService, ISimilaritySearch
{
    public async Task IndexAsync(IndexDocument d, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Keep only the latest version and the live version of an item in the index.
        await Exec(conn, tx,
            "DELETE FROM search_document WHERE item_id = @item AND (version_id = @ver OR version_id IS DISTINCT FROM @live)",
            ct, ("item", d.ItemId), ("ver", d.VersionId), ("live", d.LiveVersionId));
        await Exec(conn, tx,
            "UPDATE search_document SET is_live = (version_id = @live), is_latest = false WHERE item_id = @item",
            ct, ("item", d.ItemId), ("live", d.LiveVersionId));

        foreach (var c in d.Chunks)
        {
            await Exec(conn, tx,
                $"""
                INSERT INTO search_document (site_id, item_id, version_id, item_kind, schema_key, state, created_by, is_live, is_latest,
                    path, json_path, title, body, keywords, facets, tsv, updated_at)
                VALUES (@site, @item, @ver, @kind, @schema, @state, @by, @is_live, true, @path, @jp, @title, @body, @kw, @facets::jsonb,
                    setweight(to_tsvector('{textSearchConfig}', @title), 'A') ||
                    setweight(to_tsvector('{textSearchConfig}', @body), 'B') ||
                    setweight(to_tsvector('simple', @kw), 'C'),
                    now())
                """,
                ct,
                ("site", d.SiteId), ("item", d.ItemId), ("ver", d.VersionId), ("kind", Snake(d.ItemKind.ToString())),
                ("schema", d.SchemaKey), ("state", Snake(d.State.ToString())), ("by", d.CreatedBy),
                ("is_live", (object)(d.LiveVersionId == d.VersionId)), ("path", d.Path), ("jp", c.JsonPath), ("title", c.Title),
                ("body", c.Body), ("kw", c.Keywords), ("facets", c.Facets.ToJsonString()));
        }
        await tx.CommitAsync(ct);
    }

    public async Task RemoveItemAsync(string itemId, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await Exec(conn, null, "DELETE FROM search_document WHERE item_id = @item", ct, ("item", itemId));
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(SearchScope scope, SearchQuery q, CancellationToken ct = default)
    {
        if (scope.SiteIds.Count == 0 || string.IsNullOrWhiteSpace(q.Text)) return [];
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"""
            WITH q AS (SELECT websearch_to_tsquery('{textSearchConfig}', @text) AS tsq, lower(@text) AS raw)
            SELECT d.site_id, d.item_id, d.version_id, d.item_kind, d.schema_key, d.state, d.path, d.json_path, d.title,
                   ts_headline('{textSearchConfig}', CASE WHEN d.body = '' THEN d.title ELSE d.body END, q.tsq,
                               'MaxWords=30, MinWords=10, ShortWord=2, StartSel=«, StopSel=»') AS snippet,
                   ts_rank_cd(d.tsv, q.tsq, 32)
                     + 0.6 * greatest(similarity(d.title, q.raw), similarity(d.keywords, q.raw))
                     + CASE WHEN position(q.raw in lower(d.keywords)) > 0 THEN 1.0 ELSE 0 END
                     + CASE WHEN d.updated_at > now() - interval '7 days' THEN 0.05 ELSE 0 END AS score
            FROM search_document d, q
            WHERE d.site_id = ANY(@sites)
              AND (d.tsv @@ q.tsq OR d.title % q.raw OR d.keywords % q.raw OR position(q.raw in lower(d.keywords)) > 0)
              AND (
                    (d.is_live AND d.state = 'published')
                 OR (d.state <> 'archived' AND d.site_id = ANY(@all_draft_sites))
                 OR (d.state <> 'archived' AND d.site_id = ANY(@own_draft_sites) AND d.created_by = @user)
              )
              AND (@schema::text IS NULL OR d.schema_key = @schema)
              AND (@state::text IS NULL OR d.state = @state)
              AND (@kind::text IS NULL OR d.item_kind = @kind)
              AND (@path::text IS NULL OR d.path LIKE @path || '%')
            ORDER BY score DESC
            LIMIT 50
            """;
        Add(cmd, "text", q.Text);
        Add(cmd, "sites", scope.SiteIds.ToArray());
        Add(cmd, "all_draft_sites", scope.AllDraftSiteIds.ToArray());
        Add(cmd, "own_draft_sites", scope.OwnDraftSiteIds.ToArray());
        Add(cmd, "user", scope.UserId);
        Add(cmd, "schema", q.SchemaKey);
        Add(cmd, "state", q.State is null ? null : Snake(q.State.Value.ToString()));
        Add(cmd, "kind", q.Kind is null ? null : Snake(q.Kind.Value.ToString()));
        Add(cmd, "path", q.PathPrefix);

        var hits = new List<SearchHit>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                hits.Add(new SearchHit(
                    r.GetString(0), r.GetString(1), r.GetString(2), ParseEnum<ItemKind>(r.GetString(3)),
                    r.IsDBNull(4) ? null : r.GetString(4), ParseEnum<VersionState>(r.GetString(5)), r.GetString(6), r.GetString(7),
                    r.GetString(8), r.GetString(9), Convert.ToDouble(r.GetValue(10))));

        // One hit per item (best chunk wins); prefer the latest version the caller may see.
        return hits.GroupBy(h => h.ItemId).Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score).Take(Math.Clamp(q.Take, 1, 50)).ToList();
    }

    /// <summary>Near-duplicate fallback without embeddings: trigram similarity on title and the start of the body.</summary>
    public async Task<IReadOnlyList<SimilarHit>> FindSimilarAsync(SearchScope scope, SimilarQuery q, CancellationToken ct = default)
    {
        if (scope.SiteIds.Count == 0 || string.IsNullOrWhiteSpace(q.Text)) return [];
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH q AS (SELECT lower(left(@text, 400)) AS raw)
            SELECT d.site_id, d.item_id, d.version_id, d.item_kind, d.schema_key, d.state, d.path, d.json_path, d.title,
                   left(d.body, 220) AS snippet,
                   greatest(similarity(lower(d.title), q.raw), similarity(lower(left(d.title || ' ' || d.body, 400)), q.raw)) AS score
            FROM search_document d, q
            WHERE d.site_id = ANY(@sites)
              AND (
                    (d.is_live AND d.state = 'published')
                 OR (d.state <> 'archived' AND d.site_id = ANY(@all_draft_sites))
                 OR (d.state <> 'archived' AND d.site_id = ANY(@own_draft_sites) AND d.created_by = @user)
              )
              AND (@schema::text IS NULL OR d.schema_key = @schema)
              AND (@kind::text IS NULL OR d.item_kind = @kind)
              AND (@exclude::text IS NULL OR d.item_id <> @exclude)
            ORDER BY score DESC
            LIMIT 50
            """;
        Add(cmd, "text", q.Text);
        Add(cmd, "sites", scope.SiteIds.ToArray());
        Add(cmd, "all_draft_sites", scope.AllDraftSiteIds.ToArray());
        Add(cmd, "own_draft_sites", scope.OwnDraftSiteIds.ToArray());
        Add(cmd, "user", scope.UserId);
        Add(cmd, "schema", q.SchemaKey);
        Add(cmd, "kind", q.Kind is null ? null : Snake(q.Kind.Value.ToString()));
        Add(cmd, "exclude", q.ExcludeItemId);
        var hits = new List<SearchHit>();
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct))
                hits.Add(new SearchHit(
                    r.GetString(0), r.GetString(1), r.GetString(2), ParseEnum<ItemKind>(r.GetString(3)),
                    r.IsDBNull(4) ? null : r.GetString(4), ParseEnum<VersionState>(r.GetString(5)), r.GetString(6), r.GetString(7),
                    r.GetString(8), r.GetString(9), Convert.ToDouble(r.GetValue(10))));
        return hits.GroupBy(h => h.ItemId).Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score).Take(Math.Clamp(q.Take, 1, 20))
            .Select(h => new SimilarHit(h, Math.Round(h.Score, 3), "trigram")).ToList();
    }

    private static async Task Exec(DbConnection conn, DbTransaction? tx, string sql, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (n, v) in args) Add(cmd, n, v);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void Add(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        if (value is null or string) p.DbType = DbType.String;
        else if (value is bool) p.DbType = DbType.Boolean;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static string Snake(string pascal) =>
        string.Concat(pascal.Select((c, i) => char.IsUpper(c) && i > 0 ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static T ParseEnum<T>(string snake) where T : struct, Enum => Enum.Parse<T>(snake.Replace("_", ""), true);
}
