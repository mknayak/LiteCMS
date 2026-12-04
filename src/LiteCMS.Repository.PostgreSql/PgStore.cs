using System.Data;
using System.Data.Common;
using LiteCMS.Core;
using static LiteCMS.Repository.PostgreSql.Enums;

namespace LiteCMS.Repository.PostgreSql;

/// <summary>PostgreSQL authoring store. Each session is one READ COMMITTED transaction.</summary>
public sealed class PgStore(DbDataSource dataSource) : IStore
{
    public async Task<IStoreSession> OpenAsync(CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        return new PgStoreSession(new Db(conn, tx));
    }
}

internal sealed class PgStoreSession : IStoreSession
{
    private readonly Db _db;
    private bool _done;

    public PgStoreSession(Db db)
    {
        _db = db;
        Sites = new PgSites(db);
        Schemas = new PgSchemas(db);
        Items = new PgItems(db);
        Versions = new PgVersions(db);
        References = new PgReferences(db);
        Routes = new PgRoutes(db);
        Comments = new PgComments(db);
        SchemaRequests = new PgSchemaRequests(db);
        Identity = new PgIdentity(db);
        Publishing = new PgPublishing(db);
        Audit = new PgAudit(db);
        Outbox = new PgOutbox(db);
        Idempotency = new PgIdempotency(db);
        Channels = new PgChannels(db);
        CheckRuns = new PgCheckRuns(db);
        Prompts = new PgPrompts(db);
        Auth = new PgAuth(db);
        Webhooks = new PgWebhooks(db);
        Reviews = new PgReviewRuns(db);
        ReviewConfigs = new PgReviewConfigs(db);
    }

    public ISiteRepository Sites { get; }
    public ISchemaRepository Schemas { get; }
    public IItemRepository Items { get; }
    public IVersionRepository Versions { get; }
    public IReferenceRepository References { get; }
    public IRouteRepository Routes { get; }
    public ICommentRepository Comments { get; }
    public ISchemaRequestRepository SchemaRequests { get; }
    public IIdentityRepository Identity { get; }
    public IPublishRepository Publishing { get; }
    public IAuditRepository Audit { get; }
    public IOutbox Outbox { get; }
    public IIdempotencyRepository Idempotency { get; }
    public IChannelRepository Channels { get; }
    public ICheckRunRepository CheckRuns { get; }
    public IPromptRepository Prompts { get; }
    public IAuthRepository Auth { get; }
    public IWebhookRepository Webhooks { get; }
    public IReviewRunRepository Reviews { get; }
    public IReviewConfigRepository ReviewConfigs { get; }

    public async Task CommitAsync(CancellationToken ct = default)
    {
        await _db.Transaction.CommitAsync(ct);
        _done = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_done)
        {
            try { await _db.Transaction.RollbackAsync(); } catch { /* connection may be broken */ }
        }
        await _db.Transaction.DisposeAsync();
        await _db.Connection.DisposeAsync();
    }
}

internal sealed class PgSites(Db db) : ISiteRepository
{
    private static Site Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), Key = r.Str("key"), Name = r.Str("name"), Domains = r.Arr("domains"), Locales = r.Arr("locales"),
        DefaultLocale = r.Str("default_locale"), Settings = r.Str("settings"), CreatedAt = r.Dto("created_at"),
    };

    public Task<Site?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM site WHERE id = @id", new { id }, Map, ct);
    public Task<Site?> GetByKeyAsync(string key, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM site WHERE key = @key", new { key }, Map, ct);
    public async Task<IReadOnlyList<Site>> ListAsync(CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM site ORDER BY key", null, Map, ct);

    public Task AddAsync(Site s, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO site (id, key, name, domains, locales, default_locale, settings, created_at)
        VALUES (@id, @key, @name, @domains, @locales, @default_locale, @settings::jsonb, @created_at)
        """,
        new { id = s.Id, key = s.Key, name = s.Name, domains = s.Domains, locales = s.Locales, default_locale = s.DefaultLocale, settings = s.Settings, created_at = s.CreatedAt }, ct);

    public Task UpdateAsync(Site s, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE site SET name=@name, domains=@domains, locales=@locales, default_locale=@default_locale, settings=@settings::jsonb WHERE id=@id",
        new { id = s.Id, name = s.Name, domains = s.Domains, locales = s.Locales, default_locale = s.DefaultLocale, settings = s.Settings }, ct);
}

internal sealed class PgSchemas(Db db) : ISchemaRepository
{
    private static ContentSchema Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.StrN("site_id"), Key = r.Str("key"), Name = r.Str("name"),
        Kind = Parse<SchemaKind>(r.Str("kind")), Status = Parse<SchemaStatus>(r.Str("status")),
        CurrentVersionId = r.StrN("current_version_id"), CreatedAt = r.Dto("created_at"),
    };

    private static SchemaVersion MapVersion(DbDataReader r) => new()
    {
        Id = r.Str("id"), SchemaId = r.Str("schema_id"), VersionNo = r.Int("version_no"), Json = r.Str("json_schema"),
        GitRef = r.StrN("git_ref"), CreatedBy = r.Str("created_by"), CreatedAt = r.Dto("created_at"),
        PromotedBy = r.StrN("promoted_by"), PromotedAt = r.DtoN("promoted_at"),
    };

    public Task<ContentSchema?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM schema_def WHERE id = @id", new { id }, Map, ct);

    public Task<ContentSchema?> GetByKeyAsync(string siteId, string key, CancellationToken ct = default) =>
        db.FirstAsync(
            "SELECT * FROM schema_def WHERE key = @key AND (site_id = @site_id OR site_id IS NULL) ORDER BY site_id NULLS LAST LIMIT 1",
            new { key, site_id = siteId }, Map, ct);

    public async Task<IReadOnlyList<ContentSchema>> ListAsync(string siteId, SchemaKind? kind = null, CancellationToken ct = default) =>
        await db.QueryAsync(
            "SELECT * FROM schema_def WHERE (site_id = @site_id OR site_id IS NULL) AND (@kind::text IS NULL OR kind = @kind) ORDER BY kind, key",
            new { site_id = siteId, kind = kind is null ? null : Snake(kind.Value) }, Map, ct);

    public Task AddAsync(ContentSchema s, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO schema_def (id, site_id, key, name, kind, status, current_version_id, created_at)
        VALUES (@id, @site_id, @key, @name, @kind, @status, @current_version_id, @created_at)
        """,
        new { id = s.Id, site_id = s.SiteId, key = s.Key, name = s.Name, kind = Snake(s.Kind), status = Snake(s.Status), current_version_id = s.CurrentVersionId, created_at = s.CreatedAt }, ct);

    public Task UpdateAsync(ContentSchema s, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE schema_def SET name=@name, status=@status, current_version_id=@current_version_id WHERE id=@id",
        new { id = s.Id, name = s.Name, status = Snake(s.Status), current_version_id = s.CurrentVersionId }, ct);

    public Task<SchemaVersion?> GetVersionAsync(string versionId, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM schema_version WHERE id = @id", new { id = versionId }, MapVersion, ct);

    public Task<SchemaVersion?> GetLatestVersionAsync(string schemaId, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM schema_version WHERE schema_id = @schema_id ORDER BY version_no DESC LIMIT 1", new { schema_id = schemaId }, MapVersion, ct);

    public Task AddVersionAsync(SchemaVersion v, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO schema_version (id, schema_id, version_no, json_schema, git_ref, created_by, created_at, promoted_by, promoted_at)
        VALUES (@id, @schema_id, @version_no, @json::jsonb, @git_ref, @created_by, @created_at, @promoted_by, @promoted_at)
        """,
        new { id = v.Id, schema_id = v.SchemaId, version_no = v.VersionNo, json = v.Json, git_ref = v.GitRef, created_by = v.CreatedBy, created_at = v.CreatedAt, promoted_by = v.PromotedBy, promoted_at = v.PromotedAt }, ct);

    public Task UpdateVersionAsync(SchemaVersion v, CancellationToken ct = default) => db.ExecAsync(
        // Promoted versions are immutable: only an unpromoted draft may change its JSON.
        """
        UPDATE schema_version SET json_schema = CASE WHEN promoted_at IS NULL THEN @json::jsonb ELSE json_schema END,
               git_ref=@git_ref, promoted_by=@promoted_by, promoted_at=@promoted_at
        WHERE id=@id
        """,
        new { id = v.Id, json = v.Json, git_ref = v.GitRef, promoted_by = v.PromotedBy, promoted_at = v.PromotedAt }, ct);
}

internal sealed class PgItems(Db db) : IItemRepository
{
    private static Item Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), Kind = Parse<ItemKind>(r.Str("kind")), SchemaId = r.StrN("schema_id"),
        ParentId = r.StrN("parent_id"), Slug = r.Str("slug"), Path = r.Str("path"), Name = r.Str("name"),
        LiveVersionId = r.StrN("live_version_id"), LatestVersionId = r.StrN("latest_version_id"),
        CreatedBy = r.Str("created_by"), CreatedAt = r.Dto("created_at"), ArchivedAt = r.DtoN("archived_at"),
    };

    public Task<Item?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM item WHERE id = @id", new { id }, Map, ct);
    public Task<Item?> GetByPathAsync(string siteId, string path, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM item WHERE site_id = @site_id AND path = @path", new { site_id = siteId, path }, Map, ct);
    public async Task<IReadOnlyList<Item>> GetManyAsync(IEnumerable<string> ids, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM item WHERE id = ANY(@ids)", new { ids = ids.Distinct().ToArray() }, Map, ct);
    public async Task<IReadOnlyList<Item>> ListChildrenAsync(string siteId, string parentId, int skip, int take, CancellationToken ct = default) =>
        await db.QueryAsync(
            "SELECT * FROM item WHERE site_id = @site_id AND parent_id = @parent_id ORDER BY kind = 'folder' DESC, slug OFFSET @skip LIMIT @take",
            new { site_id = siteId, parent_id = parentId, skip, take }, Map, ct);
    public async Task<IReadOnlyList<Item>> ListDescendantsAsync(string siteId, string pathPrefix, CancellationToken ct = default) =>
        await db.QueryAsync(
            "SELECT * FROM item WHERE site_id = @site_id AND path LIKE @prefix ORDER BY path",
            new { site_id = siteId, prefix = EscapeLike(pathPrefix) + "/%" }, Map, ct);

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public Task AddAsync(Item i, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO item (id, site_id, kind, schema_id, parent_id, slug, path, name, live_version_id, latest_version_id, created_by, created_at, archived_at)
        VALUES (@id, @site_id, @kind, @schema_id, @parent_id, @slug, @path, @name, @live_version_id, @latest_version_id, @created_by, @created_at, @archived_at)
        """, Args(i), ct);

    public Task UpdateAsync(Item i, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE item SET kind=@kind, schema_id=@schema_id, parent_id=@parent_id, slug=@slug, path=@path, name=@name,
               live_version_id=@live_version_id, latest_version_id=@latest_version_id, archived_at=@archived_at
        WHERE id=@id
        """, Args(i), ct);

    private static object Args(Item i) => new
    {
        id = i.Id, site_id = i.SiteId, kind = Snake(i.Kind), schema_id = i.SchemaId, parent_id = i.ParentId, slug = i.Slug, path = i.Path,
        name = i.Name, live_version_id = i.LiveVersionId, latest_version_id = i.LatestVersionId, created_by = i.CreatedBy,
        created_at = i.CreatedAt, archived_at = i.ArchivedAt,
    };
}

internal sealed class PgVersions(Db db) : IVersionRepository
{
    private static ItemVersion Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), ItemId = r.Str("item_id"), SiteId = r.Str("site_id"), VersionNo = r.Int("version_no"), Locale = r.Str("locale"),
        SchemaVersionId = r.StrN("schema_version_id"), Fields = r.Str("fields"), Meta = r.Str("meta"),
        State = Parse<VersionState>(r.Str("state")), BasedOnVersionId = r.StrN("based_on_version_id"), ContentHash = r.Str("content_hash"),
        CreatedBy = r.Str("created_by"), CreatedAt = r.Dto("created_at"), UpdatedAt = r.Dto("updated_at"),
        SubmittedBy = r.StrN("submitted_by"), SubmitNote = r.StrN("submit_note"), PublishAt = r.DtoN("publish_at"),
        UnpublishAt = r.DtoN("unpublish_at"), ApprovedBy = r.StrN("approved_by"), Brief = r.Str("brief"), BlockHashes = r.Str("block_hashes"),
    };

    private static VersionEvent MapEvent(DbDataReader r) => new()
    {
        Id = r.Str("id"), VersionId = r.Str("version_id"),
        FromState = r.StrN("from_state") is string f ? Parse<VersionState>(f) : null,
        ToState = Parse<VersionState>(r.Str("to_state")), ActorUserId = r.Str("actor_user_id"), Agent = r.StrN("agent"),
        Comment = r.StrN("comment"), At = r.Dto("at"),
    };

    public Task<ItemVersion?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM item_version WHERE id = @id", new { id }, Map, ct);

    public async Task<IReadOnlyList<ItemVersion>> GetManyAsync(IEnumerable<string> ids, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM item_version WHERE id = ANY(@ids)", new { ids = ids.Distinct().ToArray() }, Map, ct);

    public async Task<IReadOnlyList<ItemVersion>> ListByItemAsync(string itemId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM item_version WHERE item_id = @item_id ORDER BY version_no DESC", new { item_id = itemId }, Map, ct);

    public async Task<IReadOnlyList<ItemVersion>> QueryAsync(VersionQuery q, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT * FROM item_version
            WHERE (@site_id::text IS NULL OR site_id = @site_id)
              AND (@states::text[] IS NULL OR state = ANY(@states::text[]))
              AND (@created_by::text IS NULL OR created_by = @created_by)
              AND (@item_id::text IS NULL OR item_id = @item_id)
            ORDER BY updated_at DESC OFFSET @skip LIMIT @take
            """,
            new
            {
                site_id = q.SiteId, states = q.States?.Select(s => Snake(s)).ToArray(), created_by = q.CreatedBy,
                item_id = q.ItemId, skip = q.Skip, take = q.Take,
            }, Map, ct);

    public async Task<IReadOnlyList<ItemVersion>> ListLiveAsync(string siteId, ItemKind? kind = null, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT v.* FROM item i JOIN item_version v ON v.id = i.live_version_id
            WHERE i.site_id = @site_id AND i.archived_at IS NULL AND (@kind::text IS NULL OR i.kind = @kind)
            """,
            new { site_id = siteId, kind = kind is null ? null : Snake(kind.Value) }, Map, ct);

    public async Task<IReadOnlyList<ItemVersion>> ListScheduledDueAsync(DateTimeOffset now, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT * FROM item_version
            WHERE (state = 'approved' AND publish_at IS NOT NULL AND publish_at <= @now)
               OR (state = 'published' AND unpublish_at IS NOT NULL AND unpublish_at <= @now)
            ORDER BY site_id LIMIT 500
            """, new { now }, Map, ct);

    public Task AddAsync(ItemVersion v, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO item_version (id, item_id, site_id, version_no, locale, schema_version_id, fields, meta, state, based_on_version_id,
            content_hash, created_by, created_at, updated_at, submitted_by, submit_note, publish_at, unpublish_at, approved_by, brief, block_hashes)
        VALUES (@id, @item_id, @site_id, @version_no, @locale, @schema_version_id, @fields::jsonb, @meta::jsonb, @state, @based_on_version_id,
            @content_hash, @created_by, @created_at, @updated_at, @submitted_by, @submit_note, @publish_at, @unpublish_at, @approved_by, @brief::jsonb, @block_hashes::jsonb)
        """, Args(v), ct);

    public Task UpdateAsync(ItemVersion v, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE item_version SET schema_version_id=@schema_version_id, fields=@fields::jsonb, meta=@meta::jsonb, state=@state,
            content_hash=@content_hash, updated_at=@updated_at, submitted_by=@submitted_by, submit_note=@submit_note,
            publish_at=@publish_at, unpublish_at=@unpublish_at, approved_by=@approved_by, brief=@brief::jsonb, block_hashes=@block_hashes::jsonb
        WHERE id=@id
        """, Args(v), ct);

    private static object Args(ItemVersion v) => new
    {
        id = v.Id, item_id = v.ItemId, site_id = v.SiteId, version_no = v.VersionNo, locale = v.Locale, schema_version_id = v.SchemaVersionId,
        fields = v.Fields, meta = v.Meta, state = Snake(v.State), based_on_version_id = v.BasedOnVersionId, content_hash = v.ContentHash,
        created_by = v.CreatedBy, created_at = v.CreatedAt, updated_at = v.UpdatedAt, submitted_by = v.SubmittedBy, submit_note = v.SubmitNote,
        publish_at = v.PublishAt, unpublish_at = v.UnpublishAt, approved_by = v.ApprovedBy, brief = string.IsNullOrWhiteSpace(v.Brief) ? "{}" : v.Brief,
        block_hashes = string.IsNullOrWhiteSpace(v.BlockHashes) ? "{}" : v.BlockHashes,
    };

    public Task AddEventAsync(VersionEvent e, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO version_event (id, version_id, from_state, to_state, actor_user_id, agent, comment, at)
        VALUES (@id, @version_id, @from_state, @to_state, @actor_user_id, @agent, @comment, @at)
        """,
        new
        {
            id = e.Id, version_id = e.VersionId, from_state = e.FromState is null ? null : Snake(e.FromState.Value), to_state = Snake(e.ToState),
            actor_user_id = e.ActorUserId, agent = e.Agent, comment = e.Comment, at = e.At,
        }, ct);

    public async Task<IReadOnlyList<VersionEvent>> ListEventsAsync(string versionId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM version_event WHERE version_id = @version_id ORDER BY at", new { version_id = versionId }, MapEvent, ct);
}

internal sealed class PgReferences(Db db) : IReferenceRepository
{
    private static ItemReference Map(DbDataReader r) => new(
        r.Str("from_version_id"), r.Str("from_item_id"), r.Str("json_path"), r.Str("to_item_id"), r.StrN("pinned_version_id"),
        Parse<RefKind>(r.Str("ref_kind")));

    public async Task ReplaceForVersionAsync(string versionId, IReadOnlyList<ItemReference> refs, CancellationToken ct = default)
    {
        await db.ExecAsync("DELETE FROM reference WHERE from_version_id = @v", new { v = versionId }, ct);
        if (refs.Count == 0) return;
        await db.ExecAsync(
            """
            INSERT INTO reference (from_version_id, from_item_id, json_path, to_item_id, pinned_version_id, ref_kind)
            SELECT @v, @from_item, p, t, NULLIF(pin, ''), k
            FROM unnest(@paths::text[], @tos::text[], @pins::text[], @kinds::text[]) AS x(p, t, pin, k)
            ON CONFLICT DO NOTHING
            """,
            new
            {
                v = versionId, from_item = refs[0].FromItemId,
                paths = refs.Select(r => r.JsonPath).ToArray(), tos = refs.Select(r => r.ToItemId).ToArray(),
                pins = refs.Select(r => r.PinnedVersionId ?? "").ToArray(), kinds = refs.Select(r => Snake(r.Kind)).ToArray(),
            }, ct);
    }

    public async Task<IReadOnlyList<ItemReference>> ListFromVersionAsync(string versionId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM reference WHERE from_version_id = @v ORDER BY json_path", new { v = versionId }, Map, ct);

    public async Task<IReadOnlyList<ItemReference>> ListToItemAsync(string itemId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM reference WHERE to_item_id = @t", new { t = itemId }, Map, ct);

    public async Task<IReadOnlyList<string>> ListLiveReferrersAsync(IReadOnlyCollection<string> toItemIds, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT DISTINCT r.from_item_id FROM reference r
            JOIN item i ON i.id = r.from_item_id AND i.live_version_id = r.from_version_id
            WHERE r.to_item_id = ANY(@ids)
            """,
            new { ids = toItemIds.ToArray() }, r => r.GetString(0), ct);

    public async Task<IReadOnlyList<string>> ListWidelySharedAsync(string siteId, int threshold, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT r.to_item_id FROM reference r
            JOIN item p ON p.id = r.from_item_id AND p.live_version_id = r.from_version_id AND p.kind = 'page' AND p.site_id = @s
            JOIN item t ON t.id = r.to_item_id AND t.kind IN ('content', 'media')
            WHERE r.pinned_version_id IS NULL
            GROUP BY r.to_item_id HAVING COUNT(DISTINCT r.from_item_id) > @n
            """,
            new { s = siteId, n = threshold }, r => r.GetString(0), ct);

    public Task PruneInactiveAsync(string itemId, CancellationToken ct = default) => db.ExecAsync(
        """
        DELETE FROM reference r USING item_version v, item i
        WHERE r.from_version_id = v.id AND v.item_id = @item_id AND i.id = v.item_id
          AND v.state = 'archived' AND (i.live_version_id IS DISTINCT FROM v.id)
        """, new { item_id = itemId }, ct);
}

internal sealed class PgRoutes(Db db) : IRouteRepository
{
    private static Route Map(DbDataReader r) => new()
    {
        SiteId = r.Str("site_id"), Locale = r.Str("locale"), Path = r.Str("path"), ItemId = r.StrN("item_id"),
        Kind = Parse<RouteKind>(r.Str("kind")), RedirectTo = r.StrN("redirect_to"), StatusCode = r.Int("status_code"),
    };

    public Task<Route?> GetAsync(string siteId, string locale, string path, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM route WHERE site_id=@s AND locale=@l AND path=@p", new { s = siteId, l = locale, p = path }, Map, ct);
    public async Task<IReadOnlyList<Route>> ListAsync(string siteId, RouteKind? kind = null, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM route WHERE site_id=@s AND (@k::text IS NULL OR kind=@k) ORDER BY path",
            new { s = siteId, k = kind is null ? null : Snake(kind.Value) }, Map, ct);
    public async Task<IReadOnlyList<Route>> ListForItemAsync(string itemId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM route WHERE item_id=@i", new { i = itemId }, Map, ct);

    public Task UpsertAsync(Route r, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO route (site_id, locale, path, item_id, kind, redirect_to, status_code)
        VALUES (@s, @l, @p, @i, @k, @to, @code)
        ON CONFLICT (site_id, locale, path) DO UPDATE SET item_id=EXCLUDED.item_id, kind=EXCLUDED.kind,
            redirect_to=EXCLUDED.redirect_to, status_code=EXCLUDED.status_code
        """,
        new { s = r.SiteId, l = r.Locale, p = r.Path, i = r.ItemId, k = Snake(r.Kind), to = r.RedirectTo, code = r.StatusCode }, ct);

    public Task DeleteAsync(string siteId, string locale, string path, CancellationToken ct = default) =>
        db.ExecAsync("DELETE FROM route WHERE site_id=@s AND locale=@l AND path=@p", new { s = siteId, l = locale, p = path }, ct);
}

internal sealed class PgComments(Db db) : ICommentRepository
{
    public Task AddAsync(Comment c, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO comment (id, version_id, field_path, author_id, body, created_at, resolved_at) VALUES (@id, @v, @f, @a, @b, @at, @r)",
        new { id = c.Id, v = c.VersionId, f = c.FieldPath, a = c.AuthorId, b = c.Body, at = c.CreatedAt, r = c.ResolvedAt }, ct);

    public async Task<IReadOnlyList<Comment>> ListByVersionAsync(string versionId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM comment WHERE version_id=@v ORDER BY created_at", new { v = versionId }, r => new Comment
        {
            Id = r.Str("id"), VersionId = r.Str("version_id"), FieldPath = r.StrN("field_path"), AuthorId = r.Str("author_id"),
            Body = r.Str("body"), CreatedAt = r.Dto("created_at"), ResolvedAt = r.DtoN("resolved_at"),
        }, ct);
}

internal sealed class PgSchemaRequests(Db db) : ISchemaRequestRepository
{
    private static SchemaRequest Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), RequestedBy = r.Str("requested_by"), Summary = r.Str("summary"),
        Detail = r.StrN("detail"), Status = Parse<SchemaRequestStatus>(r.Str("status")), Resolution = r.StrN("resolution"),
        CreatedAt = r.Dto("created_at"),
    };

    public Task AddAsync(SchemaRequest q, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO schema_request (id, site_id, requested_by, summary, detail, status, resolution, created_at) VALUES (@id, @s, @by, @sum, @d, @st, @res, @at)",
        new { id = q.Id, s = q.SiteId, by = q.RequestedBy, sum = q.Summary, d = q.Detail, st = Snake(q.Status), res = q.Resolution, at = q.CreatedAt }, ct);
    public Task<SchemaRequest?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM schema_request WHERE id=@id", new { id }, Map, ct);
    public async Task<IReadOnlyList<SchemaRequest>> ListAsync(string siteId, SchemaRequestStatus? status, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM schema_request WHERE site_id=@s AND (@st::text IS NULL OR status=@st) ORDER BY created_at DESC",
            new { s = siteId, st = status is null ? null : Snake(status.Value) }, Map, ct);
    public Task UpdateAsync(SchemaRequest q, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE schema_request SET status=@st, resolution=@res WHERE id=@id", new { id = q.Id, st = Snake(q.Status), res = q.Resolution }, ct);
}

internal sealed class PgIdentity(Db db) : IIdentityRepository
{
    private static User MapUser(DbDataReader r) => new()
    {
        Id = r.Str("id"), Email = r.Str("email"), Name = r.Str("name"), Active = r.Bool("active"), CreatedAt = r.Dto("created_at"),
        EmailVerifiedAt = r.DtoN("email_verified_at"), FailedAttempts = r.Int("failed_attempts"), LockedUntil = r.DtoN("locked_until"),
    };

    private static Group MapGroup(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.StrN("site_id"), Name = r.Str("name"),
        Roles = r.Arr("roles").Select(Parse<Role>).ToArray(), MemberIds = r.Arr("member_ids"),
    };

    private static ApiKey MapKey(DbDataReader r) => new()
    {
        Id = r.Str("id"), UserId = r.Str("user_id"), Name = r.Str("name"), Prefix = r.Str("prefix"), SecretHash = r.Str("secret_hash"),
        SiteId = r.StrN("site_id"), CreatedAt = r.Dto("created_at"), ExpiresAt = r.DtoN("expires_at"), RevokedAt = r.DtoN("revoked_at"),
        LastUsedAt = r.DtoN("last_used_at"), Kind = Parse<ApiKeyKind>(r.Str("kind")),
    };

    private const string GroupSelect =
        "SELECT g.*, COALESCE(ARRAY(SELECT m.user_id FROM group_member m WHERE m.group_id = g.id ORDER BY m.user_id), '{}') AS member_ids FROM user_group g";

    public Task<User?> GetUserAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM app_user WHERE id=@id", new { id }, MapUser, ct);
    public Task<User?> GetUserByEmailAsync(string email, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM app_user WHERE lower(email)=lower(@e)", new { e = email }, MapUser, ct);
    public async Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM app_user ORDER BY email", null, MapUser, ct);
    public Task AddUserAsync(User u, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO app_user (id, email, name, active, created_at) VALUES (@id, @e, @n, @a, @at)",
        new { id = u.Id, e = u.Email, n = u.Name, a = u.Active, at = u.CreatedAt }, ct);
    public Task UpdateUserAsync(User u, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE app_user SET email=@e, name=@n, active=@a, email_verified_at=@v, failed_attempts=@f, locked_until=@l WHERE id=@id",
        new { id = u.Id, e = u.Email, n = u.Name, a = u.Active, v = u.EmailVerifiedAt, f = u.FailedAttempts, l = u.LockedUntil }, ct);

    public Task<Group?> GetGroupAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync($"{GroupSelect} WHERE g.id=@id", new { id }, MapGroup, ct);
    public async Task<IReadOnlyList<Group>> ListGroupsAsync(string? siteId, CancellationToken ct = default) =>
        await db.QueryAsync($"{GroupSelect} WHERE (@s::text IS NULL OR g.site_id = @s) ORDER BY g.name", new { s = siteId }, MapGroup, ct);
    public async Task<IReadOnlyList<Group>> ListGroupsForUserAsync(string userId, CancellationToken ct = default) =>
        await db.QueryAsync($"{GroupSelect} WHERE EXISTS (SELECT 1 FROM group_member m WHERE m.group_id=g.id AND m.user_id=@u)", new { u = userId }, MapGroup, ct);

    public async Task AddGroupAsync(Group g, CancellationToken ct = default)
    {
        await db.ExecAsync("INSERT INTO user_group (id, site_id, name, roles) VALUES (@id, @s, @n, @r)",
            new { id = g.Id, s = g.SiteId, n = g.Name, r = g.Roles.Select(x => Snake(x)).ToArray() }, ct);
        await SetMembers(g, ct);
    }

    public async Task UpdateGroupAsync(Group g, CancellationToken ct = default)
    {
        await db.ExecAsync("UPDATE user_group SET name=@n, roles=@r WHERE id=@id",
            new { id = g.Id, n = g.Name, r = g.Roles.Select(x => Snake(x)).ToArray() }, ct);
        await SetMembers(g, ct);
    }

    private async Task SetMembers(Group g, CancellationToken ct)
    {
        await db.ExecAsync("DELETE FROM group_member WHERE group_id=@g", new { g = g.Id }, ct);
        if (g.MemberIds.Length > 0)
            await db.ExecAsync("INSERT INTO group_member (group_id, user_id) SELECT @g, unnest(@u::text[])", new { g = g.Id, u = g.MemberIds }, ct);
    }

    public Task<ApiKey?> GetApiKeyByPrefixAsync(string prefix, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM api_key WHERE prefix=@p", new { p = prefix }, MapKey, ct);
    public async Task<IReadOnlyList<ApiKey>> ListApiKeysAsync(string? userId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM api_key WHERE (@u::text IS NULL OR user_id=@u) ORDER BY created_at DESC", new { u = userId }, MapKey, ct);
    public Task AddApiKeyAsync(ApiKey k, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO api_key (id, user_id, name, prefix, secret_hash, site_id, created_at, expires_at, revoked_at, last_used_at, kind)
        VALUES (@id, @u, @n, @p, @h, @s, @at, @exp, @rev, @used, @kind)
        """,
        new { id = k.Id, u = k.UserId, n = k.Name, p = k.Prefix, h = k.SecretHash, s = k.SiteId, at = k.CreatedAt, exp = k.ExpiresAt, rev = k.RevokedAt, used = k.LastUsedAt, kind = Snake(k.Kind) }, ct);
    public Task UpdateApiKeyAsync(ApiKey k, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE api_key SET name=@n, expires_at=@exp, revoked_at=@rev, last_used_at=@used WHERE id=@id",
        new { id = k.Id, n = k.Name, exp = k.ExpiresAt, rev = k.RevokedAt, used = k.LastUsedAt }, ct);
}

internal sealed class PgPublishing(Db db) : IPublishRepository
{
    private static PublishJob MapJob(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), RequestedBy = r.Str("requested_by"), ItemIds = r.Arr("item_ids"),
        FullRebuild = r.Bool("full_rebuild"), Status = Parse<PublishJobStatus>(r.Str("status")), SnapshotId = r.StrN("snapshot_id"),
        Error = r.StrN("error"), PagesWritten = r.Int("pages_written"), ObjectsReused = r.Int("objects_reused"),
        CreatedAt = r.Dto("created_at"), StartedAt = r.DtoN("started_at"), FinishedAt = r.DtoN("finished_at"),
    };

    private static object Args(PublishJob j) => new
    {
        id = j.Id, s = j.SiteId, by = j.RequestedBy, items = j.ItemIds, full = j.FullRebuild, st = Snake(j.Status), snap = j.SnapshotId,
        err = j.Error, pw = j.PagesWritten, ru = j.ObjectsReused, at = j.CreatedAt, started = j.StartedAt, fin = j.FinishedAt,
    };

    public Task AddJobAsync(PublishJob j, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO publish_job (id, site_id, requested_by, item_ids, full_rebuild, status, snapshot_id, error, pages_written, objects_reused, created_at, started_at, finished_at)
        VALUES (@id, @s, @by, @items, @full, @st, @snap, @err, @pw, @ru, @at, @started, @fin)
        """, Args(j), ct);

    public Task UpdateJobAsync(PublishJob j, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE publish_job SET status=@st, snapshot_id=@snap, error=@err, pages_written=@pw, objects_reused=@ru, started_at=@started, finished_at=@fin
        WHERE id=@id
        """, Args(j), ct);

    public Task<PublishJob?> GetJobAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM publish_job WHERE id=@id", new { id }, MapJob, ct);
    public async Task<IReadOnlyList<PublishJob>> ListJobsAsync(string siteId, int take, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM publish_job WHERE site_id=@s ORDER BY created_at DESC LIMIT @take", new { s = siteId, take }, MapJob, ct);

    public Task AddSnapshotAsync(Snapshot s, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO snapshot (id, site_id, manifest_key, is_live, created_at) VALUES (@id, @s, @k, false, @at)",
        new { id = s.Id, s = s.SiteId, k = s.ManifestKey, at = s.CreatedAt }, ct);

    public Task<Snapshot?> GetLiveSnapshotAsync(string siteId, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM snapshot WHERE site_id=@s AND is_live", new { s = siteId }, r => new Snapshot
        {
            Id = r.Str("id"), SiteId = r.Str("site_id"), ManifestKey = r.Str("manifest_key"), IsLive = r.Bool("is_live"), CreatedAt = r.Dto("created_at"),
        }, ct);

    public Task AcquireSiteLockAsync(string siteId, CancellationToken ct = default) =>
        db.ExecAsync("SELECT pg_advisory_xact_lock(hashtext(@s))", new { s = "publish:" + siteId }, ct);

    public async Task SetLiveAsync(string siteId, string snapshotId, CancellationToken ct = default)
    {
        await db.ExecAsync("UPDATE snapshot SET is_live = false WHERE site_id=@s AND is_live", new { s = siteId }, ct);
        await db.ExecAsync("UPDATE snapshot SET is_live = true WHERE id=@id", new { id = snapshotId }, ct);
    }
}

internal sealed class PgAudit(Db db) : IAuditRepository
{
    public Task AddAsync(AuditEntry e, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO audit_log (at, user_id, agent, action, site_id, item_id, version_id, outcome, summary, diff, flagged)
        VALUES (@at, @u, @agent, @action, @s, @i, @v, @o, @sum, @diff::jsonb, @f)
        """,
        new { at = e.At, u = e.UserId, agent = e.Agent, action = e.Action, s = e.SiteId, i = e.ItemId, v = e.VersionId, o = e.Outcome, sum = e.Summary, diff = e.Diff, f = e.Flagged }, ct);

    public async Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery q, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT * FROM audit_log
            WHERE (@u::text IS NULL OR user_id=@u) AND (@s::text IS NULL OR site_id=@s) AND (@i::text IS NULL OR item_id=@i)
              AND (@a::text IS NULL OR agent=@a)
            ORDER BY id DESC LIMIT @take
            """,
            new { u = q.UserId, s = q.SiteId, i = q.ItemId, a = q.Agent, take = q.Take }, r => new AuditEntry
            {
                Id = r.Long("id"), At = r.Dto("at"), UserId = r.Str("user_id"), Agent = r.StrN("agent"), Action = r.Str("action"),
                SiteId = r.StrN("site_id"), ItemId = r.StrN("item_id"), VersionId = r.StrN("version_id"), Outcome = r.Str("outcome"),
                Summary = r.StrN("summary"), Diff = r.StrN("diff"), Flagged = r.Bool("flagged"),
            }, ct);
}

internal sealed class PgOutbox(Db db) : IOutbox
{
    public Task EnqueueAsync(string kind, string payload, CancellationToken ct = default) =>
        db.ExecAsync("INSERT INTO outbox (kind, payload, created_at) VALUES (@k, @p::jsonb, now())", new { k = kind, p = payload }, ct);

    public async Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int max, CancellationToken ct = default) =>
        await db.QueryAsync(
            "SELECT id, kind, payload::text AS payload, created_at FROM outbox WHERE processed_at IS NULL ORDER BY id LIMIT @max FOR UPDATE SKIP LOCKED",
            new { max }, r => new OutboxMessage(r.Long("id"), r.Str("kind"), r.Str("payload"), r.Dto("created_at")), ct);

    public Task MarkProcessedAsync(IEnumerable<long> ids, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE outbox SET processed_at = now() WHERE id = ANY(@ids)", new { ids = ids.ToArray() }, ct);
}

internal sealed class PgIdempotency(Db db) : IIdempotencyRepository
{
    public Task<string?> GetAsync(string userId, string key, CancellationToken ct = default) =>
        db.ScalarAsync<string>("SELECT response::text FROM idempotency WHERE user_id=@u AND key=@k", new { u = userId, k = key }, ct);

    public Task SaveAsync(string userId, string key, string action, string response, CancellationToken ct = default) =>
        db.ExecAsync(
            "INSERT INTO idempotency (user_id, key, action, response) VALUES (@u, @k, @a, @r::jsonb) ON CONFLICT DO NOTHING",
            new { u = userId, k = key, a = action, r = response }, ct);
}

internal sealed class PgChannels(Db db) : IChannelRepository
{
    private static Channel Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), Key = r.Str("key"), Name = r.Str("name"),
        PreviewUrlPattern = r.StrN("preview_url_pattern"), BuiltIn = r.Bool("built_in"), CreatedAt = r.Dto("created_at"),
    };

    public async Task<IReadOnlyList<Channel>> ListAsync(string siteId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM channel WHERE site_id=@s ORDER BY built_in DESC, key", new { s = siteId }, Map, ct);
    public Task<Channel?> GetByKeyAsync(string siteId, string key, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM channel WHERE site_id=@s AND key=@k", new { s = siteId, k = key }, Map, ct);
    public Task AddAsync(Channel c, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO channel (id, site_id, key, name, preview_url_pattern, built_in, created_at) VALUES (@id, @s, @k, @n, @p, @b, @at)",
        new { id = c.Id, s = c.SiteId, k = c.Key, n = c.Name, p = c.PreviewUrlPattern, b = c.BuiltIn, at = c.CreatedAt }, ct);
    public Task UpdateAsync(Channel c, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE channel SET name=@n, preview_url_pattern=@p WHERE id=@id", new { id = c.Id, n = c.Name, p = c.PreviewUrlPattern }, ct);
    public async Task<IReadOnlyList<ChannelComponent>> ListComponentsAsync(string channelId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM channel_component WHERE channel_id=@c ORDER BY component_key", new { c = channelId },
            r => new ChannelComponent(r.Str("channel_id"), r.Str("component_key"), r.StrN("renderer_ref"), r.Str("fallback")), ct);
    public async Task SetComponentsAsync(string channelId, IReadOnlyList<ChannelComponent> components, CancellationToken ct = default)
    {
        await db.ExecAsync("DELETE FROM channel_component WHERE channel_id=@c", new { c = channelId }, ct);
        if (components.Count == 0) return;
        await db.ExecAsync(
            """
            INSERT INTO channel_component (channel_id, component_key, renderer_ref, fallback)
            SELECT @c, k, NULLIF(r, ''), f FROM unnest(@keys::text[], @refs::text[], @fallbacks::text[]) AS x(k, r, f)
            """,
            new
            {
                c = channelId, keys = components.Select(x => x.ComponentKey).ToArray(),
                refs = components.Select(x => x.RendererRef ?? "").ToArray(), fallbacks = components.Select(x => x.Fallback).ToArray(),
            }, ct);
    }
}

internal sealed class PgCheckRuns(Db db) : ICheckRunRepository
{
    public Task AddAsync(CheckRun c, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO check_run (id, version_id, trigger, errors, warnings, findings, at) VALUES (@id, @v, @t, @e, @w, @f::jsonb, @at)",
        new { id = c.Id, v = c.VersionId, t = c.Trigger, e = c.Errors, w = c.Warnings, f = c.Findings, at = c.At }, ct);
    public Task<CheckRun?> GetLatestAsync(string versionId, CancellationToken ct = default) =>
        db.FirstAsync("SELECT id, version_id, trigger, errors, warnings, findings::text AS findings, at FROM check_run WHERE version_id=@v ORDER BY at DESC LIMIT 1",
            new { v = versionId }, r => new CheckRun
            {
                Id = r.Str("id"), VersionId = r.Str("version_id"), Trigger = r.Str("trigger"), Errors = r.Int("errors"),
                Warnings = r.Int("warnings"), Findings = r.Str("findings"), At = r.Dto("at"),
            }, ct);
}

internal sealed class PgPrompts(Db db) : IPromptRepository
{
    private static PromptTemplate Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.StrN("site_id"), Key = r.Str("key"), Title = r.Str("title"), Body = r.Str("body"),
        Roles = r.Arr("roles").Select(Parse<Role>).ToArray(), Starter = r.Bool("starter"), Sort = r.Int("sort"),
        Active = r.Bool("active"), UsageCount = r.Long("usage_count"),
    };

    public async Task<IReadOnlyList<PromptTemplate>> ListAsync(string? siteId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM prompt_template WHERE site_id IS NULL OR site_id = @s ORDER BY sort, title", new { s = siteId }, Map, ct);
    public Task<PromptTemplate?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM prompt_template WHERE id=@id", new { id }, Map, ct);
    public Task AddAsync(PromptTemplate p, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO prompt_template (id, site_id, key, title, body, roles, starter, sort, active, usage_count)
        VALUES (@id, @s, @k, @t, @b, @r, @st, @so, @a, 0)
        """,
        new { id = p.Id, s = p.SiteId, k = p.Key, t = p.Title, b = p.Body, r = p.Roles.Select(x => Snake(x)).ToArray(), st = p.Starter, so = p.Sort, a = p.Active }, ct);
    public Task UpdateAsync(PromptTemplate p, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE prompt_template SET title=@t, body=@b, roles=@r, starter=@st, sort=@so, active=@a WHERE id=@id",
        new { id = p.Id, t = p.Title, b = p.Body, r = p.Roles.Select(x => Snake(x)).ToArray(), st = p.Starter, so = p.Sort, a = p.Active }, ct);
    public Task IncrementUsageAsync(string id, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE prompt_template SET usage_count = usage_count + 1 WHERE id=@id", new { id }, ct);
}

internal sealed class PgAuth(Db db) : IAuthRepository
{
    private static Passkey MapPasskey(DbDataReader r) => new()
    {
        Id = r.Str("id"), UserId = r.Str("user_id"), CredentialId = r.Str("credential_id"), PublicKeyCose = r.GetFieldValue<byte[]>(r.GetOrdinal("public_key")),
        SignCount = r.Long("sign_count"), Aaguid = r.GetGuid(r.GetOrdinal("aaguid")), Name = r.Str("name"), BackupEligible = r.Bool("backup_eligible"),
        CreatedAt = r.Dto("created_at"), LastUsedAt = r.DtoN("last_used_at"),
    };

    public async Task<IReadOnlyList<Passkey>> ListPasskeysAsync(string userId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM user_passkey WHERE user_id=@u ORDER BY created_at", new { u = userId }, MapPasskey, ct);
    public Task<Passkey?> GetPasskeyByCredentialIdAsync(string credentialId, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM user_passkey WHERE credential_id=@c", new { c = credentialId }, MapPasskey, ct);
    public Task AddPasskeyAsync(Passkey p, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO user_passkey (id, user_id, credential_id, public_key, sign_count, aaguid, name, backup_eligible, created_at, last_used_at)
        VALUES (@id, @u, @c, @k, @n, @g, @name, @be, @at, @used)
        """,
        new { id = p.Id, u = p.UserId, c = p.CredentialId, k = p.PublicKeyCose, n = p.SignCount, g = p.Aaguid, name = p.Name, be = p.BackupEligible, at = p.CreatedAt, used = p.LastUsedAt }, ct);
    public Task UpdatePasskeyAsync(Passkey p, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE user_passkey SET sign_count=@n, name=@name, last_used_at=@used WHERE id=@id", new { id = p.Id, n = p.SignCount, name = p.Name, used = p.LastUsedAt }, ct);
    public Task DeletePasskeyAsync(string id, CancellationToken ct = default) => db.ExecAsync("DELETE FROM user_passkey WHERE id=@id", new { id }, ct);

    public Task<TotpEnrollment?> GetTotpAsync(string userId, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM user_totp WHERE user_id=@u", new { u = userId }, r => new TotpEnrollment
        {
            UserId = r.Str("user_id"), SecretProtected = r.Str("secret_protected"),
            LastStep = r.IsDBNull(r.GetOrdinal("last_step")) ? null : r.Long("last_step"),
            ConfirmedAt = r.DtoN("confirmed_at"), CreatedAt = r.Dto("created_at"),
        }, ct);
    public Task UpsertTotpAsync(TotpEnrollment t, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO user_totp (user_id, secret_protected, last_step, confirmed_at, created_at) VALUES (@u, @s, @l, @c, @at)
        ON CONFLICT (user_id) DO UPDATE SET secret_protected=EXCLUDED.secret_protected, last_step=EXCLUDED.last_step, confirmed_at=EXCLUDED.confirmed_at
        """,
        new { u = t.UserId, s = t.SecretProtected, l = t.LastStep, c = t.ConfirmedAt, at = t.CreatedAt }, ct);
    public Task DeleteTotpAsync(string userId, CancellationToken ct = default) => db.ExecAsync("DELETE FROM user_totp WHERE user_id=@u", new { u = userId }, ct);

    public async Task<IReadOnlyList<RecoveryCode>> ListRecoveryCodesAsync(string userId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM recovery_code WHERE user_id=@u", new { u = userId },
            r => new RecoveryCode { Id = r.Str("id"), UserId = r.Str("user_id"), CodeHash = r.Str("code_hash"), UsedAt = r.DtoN("used_at") }, ct);
    public async Task ReplaceRecoveryCodesAsync(string userId, IReadOnlyList<RecoveryCode> codes, CancellationToken ct = default)
    {
        await db.ExecAsync("DELETE FROM recovery_code WHERE user_id=@u", new { u = userId }, ct);
        if (codes.Count == 0) return;
        await db.ExecAsync("INSERT INTO recovery_code (id, user_id, code_hash) SELECT unnest(@ids::text[]), @u, unnest(@hashes::text[])",
            new { u = userId, ids = codes.Select(c => c.Id).ToArray(), hashes = codes.Select(c => c.CodeHash).ToArray() }, ct);
    }
    public Task UpdateRecoveryCodeAsync(RecoveryCode c, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE recovery_code SET used_at=@used WHERE id=@id", new { id = c.Id, used = c.UsedAt }, ct);

    private static LoginChallenge MapChallenge(DbDataReader r) => new()
    {
        Id = r.Str("id"), Kind = Parse<ChallengeKind>(r.Str("kind")), UserId = r.StrN("user_id"), Email = r.StrN("email"),
        SecretHash = r.StrN("secret_hash"), Data = r.Str("data"), Attempts = r.Int("attempts"), CreatedAt = r.Dto("created_at"),
        ExpiresAt = r.Dto("expires_at"), ConsumedAt = r.DtoN("consumed_at"),
    };
    private const string ChallengeSelect = "SELECT id, kind, user_id, email, secret_hash, data::text AS data, attempts, created_at, expires_at, consumed_at FROM login_challenge";

    public Task AddChallengeAsync(LoginChallenge c, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO login_challenge (id, kind, user_id, email, secret_hash, data, attempts, created_at, expires_at, consumed_at)
        VALUES (@id, @k, @u, @e, @h, @d::jsonb, @a, @at, @exp, @used)
        """,
        new { id = c.Id, k = Snake(c.Kind), u = c.UserId, e = c.Email, h = c.SecretHash, d = c.Data, a = c.Attempts, at = c.CreatedAt, exp = c.ExpiresAt, used = c.ConsumedAt }, ct);
    public Task<LoginChallenge?> GetChallengeAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync($"{ChallengeSelect} WHERE id=@id", new { id }, MapChallenge, ct);
    public Task<LoginChallenge?> GetChallengeBySecretAsync(ChallengeKind kind, string secretHash, CancellationToken ct = default) =>
        db.FirstAsync($"{ChallengeSelect} WHERE kind=@k AND secret_hash=@h", new { k = Snake(kind), h = secretHash }, MapChallenge, ct);
    public Task UpdateChallengeAsync(LoginChallenge c, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE login_challenge SET user_id=@u, data=@d::jsonb, attempts=@a, consumed_at=@used WHERE id=@id",
        new { id = c.Id, u = c.UserId, d = c.Data, a = c.Attempts, used = c.ConsumedAt }, ct);

    private static AuthSession MapSession(DbDataReader r) => new()
    {
        Id = r.Str("id"), UserId = r.Str("user_id"), SecretHash = r.Str("secret_hash"), Method = r.Str("method"), CreatedAt = r.Dto("created_at"),
        ExpiresAt = r.Dto("expires_at"), StepUpAt = r.DtoN("step_up_at"), RevokedAt = r.DtoN("revoked_at"), UserAgent = r.StrN("user_agent"),
    };
    public Task AddSessionAsync(AuthSession x, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO auth_session (id, user_id, secret_hash, method, created_at, expires_at, step_up_at, revoked_at, user_agent)
        VALUES (@id, @u, @h, @m, @at, @exp, @su, @rev, @ua)
        """,
        new { id = x.Id, u = x.UserId, h = x.SecretHash, m = x.Method, at = x.CreatedAt, exp = x.ExpiresAt, su = x.StepUpAt, rev = x.RevokedAt, ua = x.UserAgent }, ct);
    public Task<AuthSession?> GetSessionAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM auth_session WHERE id=@id", new { id }, MapSession, ct);
    public Task<AuthSession?> GetSessionBySecretAsync(string secretHash, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM auth_session WHERE secret_hash=@h", new { h = secretHash }, MapSession, ct);
    public Task UpdateSessionAsync(AuthSession x, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE auth_session SET step_up_at=@su, revoked_at=@rev, expires_at=@exp WHERE id=@id", new { id = x.Id, su = x.StepUpAt, rev = x.RevokedAt, exp = x.ExpiresAt }, ct);
    public async Task RevokeUserAsync(string userId, DateTimeOffset at, CancellationToken ct = default)
    {
        await db.ExecAsync("UPDATE auth_session SET revoked_at=@at WHERE user_id=@u AND revoked_at IS NULL", new { u = userId, at }, ct);
        await db.ExecAsync("UPDATE oauth_token SET revoked_at=@at WHERE user_id=@u AND revoked_at IS NULL", new { u = userId, at }, ct);
    }

    private static OAuthClient MapClient(DbDataReader r) => new()
    {
        Id = r.Str("id"), Name = r.Str("name"), RedirectUris = r.Arr("redirect_uris"), SecretHash = r.StrN("secret_hash"),
        CreatedAt = r.Dto("created_at"), LastUsedAt = r.DtoN("last_used_at"),
    };
    public Task AddClientAsync(OAuthClient c, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO oauth_client (id, name, redirect_uris, secret_hash, created_at, last_used_at) VALUES (@id, @n, @r, @h, @at, @used)",
        new { id = c.Id, n = c.Name, r = c.RedirectUris, h = c.SecretHash, at = c.CreatedAt, used = c.LastUsedAt }, ct);
    public Task<OAuthClient?> GetClientAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM oauth_client WHERE id=@id", new { id }, MapClient, ct);
    public Task UpdateClientAsync(OAuthClient c, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE oauth_client SET name=@n, redirect_uris=@r, last_used_at=@used WHERE id=@id", new { id = c.Id, n = c.Name, r = c.RedirectUris, used = c.LastUsedAt }, ct);

    public Task AddCodeAsync(OAuthCode c, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO oauth_code (code_hash, client_id, user_id, session_id, redirect_uri, code_challenge, scope, resource, expires_at, used_at)
        VALUES (@h, @c, @u, @s, @r, @cc, @sc, @res, @exp, @used)
        """,
        new { h = c.CodeHash, c = c.ClientId, u = c.UserId, s = c.SessionId, r = c.RedirectUri, cc = c.CodeChallenge, sc = c.Scope, res = c.Resource, exp = c.ExpiresAt, used = c.UsedAt }, ct);
    public Task<OAuthCode?> GetCodeAsync(string codeHash, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM oauth_code WHERE code_hash=@h", new { h = codeHash }, r => new OAuthCode
        {
            CodeHash = r.Str("code_hash"), ClientId = r.Str("client_id"), UserId = r.Str("user_id"), SessionId = r.Str("session_id"),
            RedirectUri = r.Str("redirect_uri"), CodeChallenge = r.Str("code_challenge"), Scope = r.Str("scope"), Resource = r.StrN("resource"),
            ExpiresAt = r.Dto("expires_at"), UsedAt = r.DtoN("used_at"),
        }, ct);
    public Task UpdateCodeAsync(OAuthCode c, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE oauth_code SET used_at=@used WHERE code_hash=@h", new { h = c.CodeHash, used = c.UsedAt }, ct);

    private static OAuthToken MapToken(DbDataReader r) => new()
    {
        Id = r.Str("id"), Kind = Parse<TokenKind>(r.Str("kind")), TokenHash = r.Str("token_hash"), ClientId = r.Str("client_id"), UserId = r.Str("user_id"),
        SessionId = r.Str("session_id"), Scope = r.Str("scope"), CreatedAt = r.Dto("created_at"), ExpiresAt = r.Dto("expires_at"),
        RevokedAt = r.DtoN("revoked_at"), ReplacedBy = r.StrN("replaced_by"),
    };
    public Task AddTokenAsync(OAuthToken t, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO oauth_token (id, kind, token_hash, client_id, user_id, session_id, scope, created_at, expires_at, revoked_at, replaced_by)
        VALUES (@id, @k, @h, @c, @u, @s, @sc, @at, @exp, @rev, @rep)
        """,
        new { id = t.Id, k = Snake(t.Kind), h = t.TokenHash, c = t.ClientId, u = t.UserId, s = t.SessionId, sc = t.Scope, at = t.CreatedAt, exp = t.ExpiresAt, rev = t.RevokedAt, rep = t.ReplacedBy }, ct);
    public Task<OAuthToken?> GetTokenByHashAsync(string tokenHash, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM oauth_token WHERE token_hash=@h", new { h = tokenHash }, MapToken, ct);
    public Task UpdateTokenAsync(OAuthToken t, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE oauth_token SET revoked_at=@rev, replaced_by=@rep WHERE id=@id", new { id = t.Id, rev = t.RevokedAt, rep = t.ReplacedBy }, ct);
    public Task RevokeSessionTokensAsync(string sessionId, DateTimeOffset at, CancellationToken ct = default) =>
        db.ExecAsync("UPDATE oauth_token SET revoked_at=@at WHERE session_id=@s AND revoked_at IS NULL", new { s = sessionId, at }, ct);

    public Task<ExternalLogin?> GetExternalLoginAsync(string provider, string subject, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM external_login WHERE provider=@p AND subject=@s", new { p = provider, s = subject },
            r => new ExternalLogin(r.Str("provider"), r.Str("subject"), r.Str("user_id"), r.StrN("email"), r.Dto("created_at")), ct);
    public Task AddExternalLoginAsync(ExternalLogin l, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO external_login (provider, subject, user_id, email, created_at) VALUES (@p, @s, @u, @e, @at)",
        new { p = l.Provider, s = l.Subject, u = l.UserId, e = l.Email, at = l.CreatedAt }, ct);

    public async Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        var n = await db.ExecAsync("DELETE FROM login_challenge WHERE expires_at < @cut", new { cut = now.AddDays(-1) }, ct);
        n += await db.ExecAsync("DELETE FROM oauth_code WHERE expires_at < @cut", new { cut = now.AddDays(-1) }, ct);
        n += await db.ExecAsync("DELETE FROM oauth_token WHERE expires_at < @cut", new { cut = now.AddDays(-7) }, ct);
        return n;
    }
}

internal sealed class PgWebhooks(Db db) : IWebhookRepository
{
    private static Webhook MapHook(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), Url = r.Str("url"), Events = r.Arr("events"), SecretProtected = r.Str("secret_protected"),
        Active = r.Bool("active"), CreatedBy = r.Str("created_by"), CreatedAt = r.Dto("created_at"), FailureStreak = r.Int("failure_streak"),
    };

    private static WebhookDelivery MapDelivery(DbDataReader r) => new()
    {
        Id = r.Str("id"), WebhookId = r.Str("webhook_id"), Event = r.Str("event"), Payload = r.Str("payload"), Status = Parse<DeliveryStatus>(r.Str("status")),
        Attempts = r.Int("attempts"), NextAttemptAt = r.Dto("next_attempt_at"),
        LastStatusCode = r.IsDBNull(r.GetOrdinal("last_status_code")) ? null : r.Int("last_status_code"),
        LastError = r.StrN("last_error"), CreatedAt = r.Dto("created_at"), DeliveredAt = r.DtoN("delivered_at"),
    };

    public async Task<IReadOnlyList<Webhook>> ListAsync(string siteId, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM webhook WHERE site_id=@s ORDER BY created_at", new { s = siteId }, MapHook, ct);
    public Task<Webhook?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM webhook WHERE id=@id", new { id }, MapHook, ct);
    public Task AddAsync(Webhook h, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO webhook (id, site_id, url, events, secret_protected, active, created_by, created_at, failure_streak)
        VALUES (@id, @s, @url, @ev, @sec, @active, @by, @at, @fs)
        """,
        new { id = h.Id, s = h.SiteId, url = h.Url, ev = h.Events, sec = h.SecretProtected, active = h.Active, by = h.CreatedBy, at = h.CreatedAt, fs = h.FailureStreak }, ct);
    public Task UpdateAsync(Webhook h, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE webhook SET url=@url, events=@ev, secret_protected=@sec, active=@active, failure_streak=@fs WHERE id=@id",
        new { id = h.Id, url = h.Url, ev = h.Events, sec = h.SecretProtected, active = h.Active, fs = h.FailureStreak }, ct);
    public Task DeleteAsync(string id, CancellationToken ct = default) => db.ExecAsync("DELETE FROM webhook WHERE id=@id", new { id }, ct);

    public Task AddDeliveryAsync(WebhookDelivery d, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO webhook_delivery (id, webhook_id, event, payload, status, attempts, next_attempt_at, last_status_code, last_error, created_at, delivered_at)
        VALUES (@id, @w, @e, @p::jsonb, @st, @a, @next, @code, @err, @at, @done)
        """,
        new { id = d.Id, w = d.WebhookId, e = d.Event, p = d.Payload, st = Snake(d.Status), a = d.Attempts, next = d.NextAttemptAt,
              code = d.LastStatusCode, err = d.LastError, at = d.CreatedAt, done = d.DeliveredAt }, ct);
    public Task<WebhookDelivery?> GetDeliveryAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT * FROM webhook_delivery WHERE id=@id", new { id }, MapDelivery, ct);
    public Task UpdateDeliveryAsync(WebhookDelivery d, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE webhook_delivery SET status=@st, attempts=@a, next_attempt_at=@next, last_status_code=@code, last_error=@err, delivered_at=@done
        WHERE id=@id
        """,
        new { id = d.Id, st = Snake(d.Status), a = d.Attempts, next = d.NextAttemptAt, code = d.LastStatusCode, err = d.LastError, done = d.DeliveredAt }, ct);
    public async Task<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(string webhookId, int take = 20, CancellationToken ct = default) =>
        await db.QueryAsync("SELECT * FROM webhook_delivery WHERE webhook_id=@w ORDER BY created_at DESC LIMIT @n", new { w = webhookId, n = take }, MapDelivery, ct);
    public async Task<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(DateTimeOffset now, int max, CancellationToken ct = default) =>
        await db.QueryAsync(
            """
            SELECT * FROM webhook_delivery WHERE status = 'pending' AND next_attempt_at <= @now
            ORDER BY next_attempt_at LIMIT @n FOR UPDATE SKIP LOCKED
            """,
            new { now, n = max }, MapDelivery, ct);
}

internal sealed class PgReviewRuns(Db db) : IReviewRunRepository
{
    private const string Cols = """
        id, version_id, item_id, site_id, version_no, review_hash, status, outcome, reason, dimensions::text AS dimensions, model,
        started_at, finished_at, spot_check, spot_check_verdict, spot_check_by, spot_check_note, spot_check_at,
        scope::text AS scope, standards::text AS standards, tokens
        """;

    private static ReviewRun Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), VersionId = r.Str("version_id"), ItemId = r.Str("item_id"), SiteId = r.Str("site_id"), VersionNo = r.Int("version_no"),
        ReviewHash = r.Str("review_hash"), Status = Parse<ReviewStatus>(r.Str("status")), Outcome = Parse<ReviewOutcome>(r.Str("outcome")),
        Reason = r.StrN("reason"), Dimensions = r.Str("dimensions"), Model = r.StrN("model"), StartedAt = r.Dto("started_at"),
        FinishedAt = r.DtoN("finished_at"), SpotCheck = r.Bool("spot_check"), SpotCheckVerdict = r.StrN("spot_check_verdict"),
        SpotCheckBy = r.StrN("spot_check_by"), SpotCheckNote = r.StrN("spot_check_note"), SpotCheckAt = r.DtoN("spot_check_at"),
        Scope = r.Str("scope"), Standards = r.Str("standards"), Tokens = r.Int("tokens"),
    };

    private static object Args(ReviewRun x) => new
    {
        id = x.Id, version_id = x.VersionId, item_id = x.ItemId, site_id = x.SiteId, version_no = x.VersionNo, review_hash = x.ReviewHash,
        status = Snake(x.Status), outcome = Snake(x.Outcome), reason = x.Reason, dimensions = x.Dimensions, model = x.Model,
        started_at = x.StartedAt, finished_at = x.FinishedAt, spot_check = x.SpotCheck, spot_check_verdict = x.SpotCheckVerdict,
        spot_check_by = x.SpotCheckBy, spot_check_note = x.SpotCheckNote, spot_check_at = x.SpotCheckAt,
        scope = string.IsNullOrWhiteSpace(x.Scope) ? "{}" : x.Scope, standards = string.IsNullOrWhiteSpace(x.Standards) ? "{}" : x.Standards, tokens = x.Tokens,
    };

    public async Task<bool> TryStartAsync(ReviewRun run, CancellationToken ct = default) =>
        await db.ExecAsync(
            """
            INSERT INTO review_run (id, version_id, item_id, site_id, version_no, review_hash, status, outcome, reason, dimensions, model,
                started_at, finished_at, spot_check, spot_check_verdict, spot_check_by, spot_check_note, spot_check_at, scope, standards, tokens)
            VALUES (@id, @version_id, @item_id, @site_id, @version_no, @review_hash, @status, @outcome, @reason, @dimensions::jsonb, @model,
                @started_at, @finished_at, @spot_check, @spot_check_verdict, @spot_check_by, @spot_check_note, @spot_check_at,
                @scope::jsonb, @standards::jsonb, @tokens)
            ON CONFLICT DO NOTHING
            """, Args(run), ct) == 1;

    public Task UpdateAsync(ReviewRun run, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE review_run SET status=@status, outcome=@outcome, reason=@reason, dimensions=@dimensions::jsonb, model=@model,
            finished_at=@finished_at, spot_check=@spot_check, spot_check_verdict=@spot_check_verdict, spot_check_by=@spot_check_by,
            spot_check_note=@spot_check_note, spot_check_at=@spot_check_at, scope=@scope::jsonb, standards=@standards::jsonb, tokens=@tokens
        WHERE id=@id
        """, Args(run), ct);

    public Task<ReviewRun?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync($"SELECT {Cols} FROM review_run WHERE id = @id", new { id }, Map, ct);

    public Task<ReviewRun?> GetLatestAsync(string versionId, CancellationToken ct = default) =>
        db.FirstAsync($"SELECT {Cols} FROM review_run WHERE version_id = @v ORDER BY started_at DESC LIMIT 1", new { v = versionId }, Map, ct);

    public async Task<IReadOnlyList<ReviewRun>> ListByVersionAsync(string versionId, CancellationToken ct = default) =>
        await db.QueryAsync($"SELECT {Cols} FROM review_run WHERE version_id = @v ORDER BY started_at DESC", new { v = versionId }, Map, ct);

    public async Task<IReadOnlyList<ReviewRun>> QueryAsync(ReviewRunQuery q, CancellationToken ct = default) =>
        await db.QueryAsync(
            $"""
            SELECT {Cols} FROM review_run
            WHERE (@site_id::text IS NULL OR site_id = @site_id)
              AND (@item_id::text IS NULL OR item_id = @item_id)
              AND (@since::timestamptz IS NULL OR started_at >= @since)
              AND (@outcome::text IS NULL OR outcome = @outcome)
              AND (@spot::boolean IS NULL OR (@spot AND spot_check AND spot_check_verdict IS NULL) OR (NOT @spot AND spot_check AND spot_check_verdict IS NOT NULL))
            ORDER BY started_at DESC LIMIT @take
            """,
            new { site_id = q.SiteId, item_id = q.ItemId, since = q.Since, outcome = q.Outcome is null ? null : Snake(q.Outcome.Value), spot = q.SpotCheckOpen, take = q.Take }, Map, ct);

    public async Task<IReadOnlyList<ReviewRun>> ListStaleAsync(DateTimeOffset before, CancellationToken ct = default) =>
        await db.QueryAsync($"SELECT {Cols} FROM review_run WHERE status = 'running' AND started_at < @before LIMIT 100", new { before }, Map, ct);
}

internal sealed class PgReviewConfigs(Db db) : IReviewConfigRepository
{
    private const string Cols = """
        id, site_id, kind, version, status, body::text AS body, note, proposed_by, proposed_at, approved_by, approved_at,
        activated_at, retired_at, dry_run_id, rejected_reason
        """;

    private static ReviewConfig Map(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), Kind = Parse<ReviewConfigKind>(r.Str("kind")), Version = r.Int("version"),
        Status = Parse<ReviewConfigStatus>(r.Str("status")), Body = r.Str("body"), Note = r.StrN("note"), ProposedBy = r.Str("proposed_by"),
        ProposedAt = r.Dto("proposed_at"), ApprovedBy = r.StrN("approved_by"), ApprovedAt = r.DtoN("approved_at"), ActivatedAt = r.DtoN("activated_at"),
        RetiredAt = r.DtoN("retired_at"), DryRunId = r.StrN("dry_run_id"), RejectedReason = r.StrN("rejected_reason"),
    };

    private static object Args(ReviewConfig x) => new
    {
        id = x.Id, site_id = x.SiteId, kind = Snake(x.Kind), version = x.Version, status = Snake(x.Status), body = x.Body, note = x.Note,
        proposed_by = x.ProposedBy, proposed_at = x.ProposedAt, approved_by = x.ApprovedBy, approved_at = x.ApprovedAt, activated_at = x.ActivatedAt,
        retired_at = x.RetiredAt, dry_run_id = x.DryRunId, rejected_reason = x.RejectedReason,
    };

    public Task AddAsync(ReviewConfig c, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO review_config (id, site_id, kind, version, status, body, note, proposed_by, proposed_at, approved_by, approved_at,
            activated_at, retired_at, dry_run_id, rejected_reason)
        VALUES (@id, @site_id, @kind, @version, @status, @body::jsonb, @note, @proposed_by, @proposed_at, @approved_by, @approved_at,
            @activated_at, @retired_at, @dry_run_id, @rejected_reason)
        """, Args(c), ct);

    public Task UpdateAsync(ReviewConfig c, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE review_config SET status=@status, body=@body::jsonb, note=@note, approved_by=@approved_by, approved_at=@approved_at,
            activated_at=@activated_at, retired_at=@retired_at, dry_run_id=@dry_run_id, rejected_reason=@rejected_reason
        WHERE id=@id
        """, Args(c), ct);

    public Task<ReviewConfig?> GetAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync($"SELECT {Cols} FROM review_config WHERE id = @id", new { id }, Map, ct);

    public Task<ReviewConfig?> GetActiveAsync(string siteId, ReviewConfigKind kind, CancellationToken ct = default) =>
        db.FirstAsync($"SELECT {Cols} FROM review_config WHERE site_id = @s AND kind = @k AND status = 'active'", new { s = siteId, k = Snake(kind) }, Map, ct);

    public async Task<IReadOnlyList<ReviewConfig>> ListAsync(string siteId, ReviewConfigKind? kind, int take = 50, CancellationToken ct = default) =>
        await db.QueryAsync($"SELECT {Cols} FROM review_config WHERE site_id = @s AND (@k::text IS NULL OR kind = @k) ORDER BY proposed_at DESC, version DESC LIMIT @take",
            new { s = siteId, k = kind is null ? null : Snake(kind.Value), take }, Map, ct);

    public Task AddDryRunAsync(ReviewDryRun d, CancellationToken ct = default) => db.ExecAsync(
        "INSERT INTO review_dry_run (id, site_id, config_id, created_by, created_at, result) VALUES (@id, @site_id, @config_id, @created_by, @created_at, @result::jsonb)",
        new { id = d.Id, site_id = d.SiteId, config_id = d.ConfigId, created_by = d.CreatedBy, created_at = d.CreatedAt, result = d.Result }, ct);

    public Task<ReviewDryRun?> GetDryRunAsync(string id, CancellationToken ct = default) =>
        db.FirstAsync("SELECT id, site_id, config_id, created_by, created_at, result::text AS result FROM review_dry_run WHERE id = @id", new { id },
            r => new ReviewDryRun { Id = r.Str("id"), SiteId = r.Str("site_id"), ConfigId = r.Str("config_id"), CreatedBy = r.Str("created_by"),
                CreatedAt = r.Dto("created_at"), Result = r.Str("result") }, ct);

    private const string AlertCols = "id, site_id, kind, measure, threshold, detail, run_ids::text AS run_ids, config_id, created_at, dismissed_by, dismissed_at";

    private static ReviewAlert MapAlert(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.Str("site_id"), Kind = r.Str("kind"), Measure = r.GetDouble(r.GetOrdinal("measure")),
        Threshold = r.GetDouble(r.GetOrdinal("threshold")), Detail = r.Str("detail"), RunIds = r.Str("run_ids"), ConfigId = r.StrN("config_id"),
        CreatedAt = r.Dto("created_at"), DismissedBy = r.StrN("dismissed_by"), DismissedAt = r.DtoN("dismissed_at"),
    };

    public Task AddAlertAsync(ReviewAlert a, CancellationToken ct = default) => db.ExecAsync(
        """
        INSERT INTO review_alert (id, site_id, kind, measure, threshold, detail, run_ids, config_id, created_at, dismissed_by, dismissed_at)
        VALUES (@id, @site_id, @kind, @measure, @threshold, @detail, @run_ids::jsonb, @config_id, @created_at, @dismissed_by, @dismissed_at)
        """,
        new { id = a.Id, site_id = a.SiteId, kind = a.Kind, measure = a.Measure, threshold = a.Threshold, detail = a.Detail, run_ids = a.RunIds,
            config_id = a.ConfigId, created_at = a.CreatedAt, dismissed_by = a.DismissedBy, dismissed_at = a.DismissedAt }, ct);

    public Task UpdateAlertAsync(ReviewAlert a, CancellationToken ct = default) => db.ExecAsync(
        "UPDATE review_alert SET dismissed_by=@by, dismissed_at=@at WHERE id=@id", new { id = a.Id, by = a.DismissedBy, at = a.DismissedAt }, ct);

    public async Task<IReadOnlyList<ReviewAlert>> ListAlertsAsync(string siteId, bool openOnly, CancellationToken ct = default) =>
        await db.QueryAsync($"SELECT {AlertCols} FROM review_alert WHERE site_id = @s AND (NOT @open OR dismissed_at IS NULL) ORDER BY created_at DESC LIMIT 100",
            new { s = siteId, open = openOnly }, MapAlert, ct);
}
