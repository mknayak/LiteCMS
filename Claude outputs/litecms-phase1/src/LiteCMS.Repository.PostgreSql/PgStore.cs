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
        UnpublishAt = r.DtoN("unpublish_at"), ApprovedBy = r.StrN("approved_by"),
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
            content_hash, created_by, created_at, updated_at, submitted_by, submit_note, publish_at, unpublish_at, approved_by)
        VALUES (@id, @item_id, @site_id, @version_no, @locale, @schema_version_id, @fields::jsonb, @meta::jsonb, @state, @based_on_version_id,
            @content_hash, @created_by, @created_at, @updated_at, @submitted_by, @submit_note, @publish_at, @unpublish_at, @approved_by)
        """, Args(v), ct);

    public Task UpdateAsync(ItemVersion v, CancellationToken ct = default) => db.ExecAsync(
        """
        UPDATE item_version SET schema_version_id=@schema_version_id, fields=@fields::jsonb, meta=@meta::jsonb, state=@state,
            content_hash=@content_hash, updated_at=@updated_at, submitted_by=@submitted_by, submit_note=@submit_note,
            publish_at=@publish_at, unpublish_at=@unpublish_at, approved_by=@approved_by
        WHERE id=@id
        """, Args(v), ct);

    private static object Args(ItemVersion v) => new
    {
        id = v.Id, item_id = v.ItemId, site_id = v.SiteId, version_no = v.VersionNo, locale = v.Locale, schema_version_id = v.SchemaVersionId,
        fields = v.Fields, meta = v.Meta, state = Snake(v.State), based_on_version_id = v.BasedOnVersionId, content_hash = v.ContentHash,
        created_by = v.CreatedBy, created_at = v.CreatedAt, updated_at = v.UpdatedAt, submitted_by = v.SubmittedBy, submit_note = v.SubmitNote,
        publish_at = v.PublishAt, unpublish_at = v.UnpublishAt, approved_by = v.ApprovedBy,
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
    { Id = r.Str("id"), Email = r.Str("email"), Name = r.Str("name"), Active = r.Bool("active"), CreatedAt = r.Dto("created_at") };

    private static Group MapGroup(DbDataReader r) => new()
    {
        Id = r.Str("id"), SiteId = r.StrN("site_id"), Name = r.Str("name"),
        Roles = r.Arr("roles").Select(Parse<Role>).ToArray(), MemberIds = r.Arr("member_ids"),
    };

    private static ApiKey MapKey(DbDataReader r) => new()
    {
        Id = r.Str("id"), UserId = r.Str("user_id"), Name = r.Str("name"), Prefix = r.Str("prefix"), SecretHash = r.Str("secret_hash"),
        SiteId = r.StrN("site_id"), CreatedAt = r.Dto("created_at"), ExpiresAt = r.DtoN("expires_at"), RevokedAt = r.DtoN("revoked_at"),
        LastUsedAt = r.DtoN("last_used_at"),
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
        "UPDATE app_user SET email=@e, name=@n, active=@a WHERE id=@id", new { id = u.Id, e = u.Email, n = u.Name, a = u.Active }, ct);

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
        INSERT INTO api_key (id, user_id, name, prefix, secret_hash, site_id, created_at, expires_at, revoked_at, last_used_at)
        VALUES (@id, @u, @n, @p, @h, @s, @at, @exp, @rev, @used)
        """,
        new { id = k.Id, u = k.UserId, n = k.Name, p = k.Prefix, h = k.SecretHash, s = k.SiteId, at = k.CreatedAt, exp = k.ExpiresAt, rev = k.RevokedAt, used = k.LastUsedAt }, ct);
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
