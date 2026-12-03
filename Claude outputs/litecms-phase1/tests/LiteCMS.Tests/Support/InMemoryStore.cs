using LiteCMS.Core;
using LiteCMS.Repository;
using LiteCMS.Search;

namespace LiteCMS.Tests.Support;

/// <summary>
/// Transactional in-memory store for tests: a session works on a private copy of the data and
/// replaces the shared state on commit, so dry_run and rollback behave as they do in PostgreSQL.
/// </summary>
public sealed class InMemoryStore : IStore
{
    internal Data State = new();
    private readonly SemaphoreSlim _writer = new(1, 1);

    public async Task<IStoreSession> OpenAsync(CancellationToken ct = default)
    {
        await _writer.WaitAsync(ct); // one session at a time keeps commit semantics simple
        return new Session(this, State.Clone());
    }

    internal sealed class Data
    {
        public Dictionary<string, Site> Sites = new();
        public Dictionary<string, ContentSchema> Schemas = new();
        public Dictionary<string, SchemaVersion> SchemaVersions = new();
        public Dictionary<string, Item> Items = new();
        public Dictionary<string, ItemVersion> Versions = new();
        public List<VersionEvent> Events = new();
        public List<ItemReference> References = new();
        public Dictionary<(string, string, string), Route> Routes = new();
        public Dictionary<string, Comment> Comments = new();
        public Dictionary<string, SchemaRequest> Requests = new();
        public Dictionary<string, User> Users = new();
        public Dictionary<string, Group> Groups = new();
        public Dictionary<string, ApiKey> Keys = new();
        public Dictionary<string, PublishJob> Jobs = new();
        public Dictionary<string, Snapshot> Snapshots = new();
        public List<AuditEntry> Audit = new();
        public List<(OutboxMessage Msg, bool Done)> Outbox = new();
        public Dictionary<(string, string), string> Idempotency = new();
        public long Seq;

        public Data Clone() => new()
        {
            Sites = Sites.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Schemas = Schemas.ToDictionary(k => k.Key, v => v.Value.Clone()),
            SchemaVersions = SchemaVersions.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Items = Items.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Versions = Versions.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Events = Events.ToList(),
            References = References.ToList(),
            Routes = Routes.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Comments = Comments.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Requests = Requests.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Users = Users.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Groups = Groups.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Keys = Keys.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Jobs = Jobs.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Snapshots = Snapshots.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Audit = Audit.ToList(),
            Outbox = Outbox.ToList(),
            Idempotency = new(Idempotency),
            Seq = Seq,
        };
    }

    private sealed class Session(InMemoryStore store, Data d) : IStoreSession,
        ISiteRepository, ISchemaRepository, IItemRepository, IVersionRepository, IReferenceRepository, IRouteRepository,
        ICommentRepository, ISchemaRequestRepository, IIdentityRepository, IPublishRepository, IAuditRepository, IOutbox, IIdempotencyRepository
    {
        private bool _disposed;
        public ISiteRepository Sites => this;
        public ISchemaRepository Schemas => this;
        public IItemRepository Items => this;
        public IVersionRepository Versions => this;
        public IReferenceRepository References => this;
        public IRouteRepository Routes => this;
        public ICommentRepository Comments => this;
        public ISchemaRequestRepository SchemaRequests => this;
        public IIdentityRepository Identity => this;
        public IPublishRepository Publishing => this;
        public IAuditRepository Audit => this;
        public IOutbox Outbox => this;
        public IIdempotencyRepository Idempotency => this;

        public Task CommitAsync(CancellationToken ct = default) { store.State = d.Clone(); return Task.CompletedTask; }
        public ValueTask DisposeAsync()
        {
            if (!_disposed) { _disposed = true; store._writer.Release(); }
            return ValueTask.CompletedTask;
        }

        private static Task<T?> R<T>(T? v) where T : class => Task.FromResult(v);
        private static Task<IReadOnlyList<T>> L<T>(IEnumerable<T> v) => Task.FromResult<IReadOnlyList<T>>(v.ToList());

        // Sites
        Task<Site?> ISiteRepository.GetAsync(string id, CancellationToken ct) => R(d.Sites.GetValueOrDefault(id)?.Clone());
        public Task<Site?> GetByKeyAsync(string key, CancellationToken ct) => R(d.Sites.Values.FirstOrDefault(s => s.Key == key)?.Clone());
        Task<IReadOnlyList<Site>> ISiteRepository.ListAsync(CancellationToken ct) => L(d.Sites.Values.OrderBy(s => s.Key).Select(s => s.Clone()));
        public Task AddAsync(Site s, CancellationToken ct) { d.Sites.Add(s.Id, s.Clone()); return Task.CompletedTask; }
        public Task UpdateAsync(Site s, CancellationToken ct) { d.Sites[s.Id] = s.Clone(); return Task.CompletedTask; }

        // Schemas
        Task<ContentSchema?> ISchemaRepository.GetAsync(string id, CancellationToken ct) => R(d.Schemas.GetValueOrDefault(id)?.Clone());
        public Task<ContentSchema?> GetByKeyAsync(string siteId, string key, CancellationToken ct) =>
            R(d.Schemas.Values.Where(s => s.Key == key && (s.SiteId == siteId || s.SiteId is null)).OrderBy(s => s.SiteId is null).FirstOrDefault()?.Clone());
        public Task<IReadOnlyList<ContentSchema>> ListAsync(string siteId, SchemaKind? kind, CancellationToken ct) =>
            L(d.Schemas.Values.Where(s => (s.SiteId == siteId || s.SiteId is null) && (kind is null || s.Kind == kind)).OrderBy(s => s.Kind).ThenBy(s => s.Key).Select(s => s.Clone()));
        public Task AddAsync(ContentSchema s, CancellationToken ct)
        {
            if (d.Schemas.Values.Any(x => x.Key == s.Key && x.SiteId == s.SiteId)) throw new InvalidOperationException("duplicate schema key");
            d.Schemas.Add(s.Id, s.Clone()); return Task.CompletedTask;
        }
        public Task UpdateAsync(ContentSchema s, CancellationToken ct) { d.Schemas[s.Id] = s.Clone(); return Task.CompletedTask; }
        public Task<SchemaVersion?> GetVersionAsync(string id, CancellationToken ct) => R(d.SchemaVersions.GetValueOrDefault(id)?.Clone());
        public Task<SchemaVersion?> GetLatestVersionAsync(string schemaId, CancellationToken ct) =>
            R(d.SchemaVersions.Values.Where(v => v.SchemaId == schemaId).OrderByDescending(v => v.VersionNo).FirstOrDefault()?.Clone());
        public Task AddVersionAsync(SchemaVersion v, CancellationToken ct) { d.SchemaVersions.Add(v.Id, v.Clone()); return Task.CompletedTask; }
        public Task UpdateVersionAsync(SchemaVersion v, CancellationToken ct)
        {
            var existing = d.SchemaVersions[v.Id];
            var copy = v.Clone();
            if (existing.IsPromoted) copy.Json = existing.Json; // promoted versions are immutable
            d.SchemaVersions[v.Id] = copy; return Task.CompletedTask;
        }

        // Items
        Task<Item?> IItemRepository.GetAsync(string id, CancellationToken ct) => R(d.Items.GetValueOrDefault(id)?.Clone());
        public Task<Item?> GetByPathAsync(string siteId, string path, CancellationToken ct) => R(d.Items.Values.FirstOrDefault(i => i.SiteId == siteId && i.Path == path)?.Clone());
        Task<IReadOnlyList<Item>> IItemRepository.GetManyAsync(IEnumerable<string> ids, CancellationToken ct) => L(ids.Distinct().Where(d.Items.ContainsKey).Select(i => d.Items[i].Clone()));
        public Task<IReadOnlyList<Item>> ListChildrenAsync(string siteId, string parentId, int skip, int take, CancellationToken ct) =>
            L(d.Items.Values.Where(i => i.SiteId == siteId && i.ParentId == parentId).OrderByDescending(i => i.Kind == ItemKind.Folder).ThenBy(i => i.Slug, StringComparer.Ordinal).Skip(skip).Take(take).Select(i => i.Clone()));
        public Task<IReadOnlyList<Item>> ListDescendantsAsync(string siteId, string prefix, CancellationToken ct) =>
            L(d.Items.Values.Where(i => i.SiteId == siteId && i.Path.StartsWith(prefix + "/", StringComparison.Ordinal)).OrderBy(i => i.Path, StringComparer.Ordinal).Select(i => i.Clone()));
        public Task AddAsync(Item i, CancellationToken ct)
        {
            if (d.Items.Values.Any(x => x.SiteId == i.SiteId && x.Path == i.Path)) throw new InvalidOperationException($"duplicate path {i.Path}");
            d.Items.Add(i.Id, i.Clone()); return Task.CompletedTask;
        }
        public Task UpdateAsync(Item i, CancellationToken ct)
        {
            if (d.Items.Values.Any(x => x.Id != i.Id && x.SiteId == i.SiteId && x.Path == i.Path)) throw new InvalidOperationException($"duplicate path {i.Path}");
            d.Items[i.Id] = i.Clone(); return Task.CompletedTask;
        }

        // Versions
        Task<ItemVersion?> IVersionRepository.GetAsync(string id, CancellationToken ct) => R(d.Versions.GetValueOrDefault(id)?.Clone());
        Task<IReadOnlyList<ItemVersion>> IVersionRepository.GetManyAsync(IEnumerable<string> ids, CancellationToken ct) => L(ids.Distinct().Where(d.Versions.ContainsKey).Select(i => d.Versions[i].Clone()));
        public Task<IReadOnlyList<ItemVersion>> ListByItemAsync(string itemId, CancellationToken ct) => L(d.Versions.Values.Where(v => v.ItemId == itemId).OrderByDescending(v => v.VersionNo).Select(v => v.Clone()));
        public Task<IReadOnlyList<ItemVersion>> QueryAsync(VersionQuery q, CancellationToken ct) =>
            L(d.Versions.Values.Where(v => (q.SiteId is null || v.SiteId == q.SiteId) && (q.States is null || q.States.Contains(v.State))
                && (q.CreatedBy is null || v.CreatedBy == q.CreatedBy) && (q.ItemId is null || v.ItemId == q.ItemId))
                .OrderByDescending(v => v.UpdatedAt).Skip(q.Skip).Take(q.Take).Select(v => v.Clone()));
        public Task<IReadOnlyList<ItemVersion>> ListLiveAsync(string siteId, ItemKind? kind, CancellationToken ct) =>
            L(d.Items.Values.Where(i => i.SiteId == siteId && i.ArchivedAt is null && i.LiveVersionId is not null && (kind is null || i.Kind == kind))
                .Select(i => d.Versions[i.LiveVersionId!].Clone()));
        public Task<IReadOnlyList<ItemVersion>> ListScheduledDueAsync(DateTimeOffset now, CancellationToken ct) =>
            L(d.Versions.Values.Where(v => (v.State == VersionState.Approved && v.PublishAt <= now) || (v.State == VersionState.Published && v.UnpublishAt <= now)).Select(v => v.Clone()));
        public Task AddAsync(ItemVersion v, CancellationToken ct) { d.Versions.Add(v.Id, v.Clone()); return Task.CompletedTask; }
        public Task UpdateAsync(ItemVersion v, CancellationToken ct) { d.Versions[v.Id] = v.Clone(); return Task.CompletedTask; }
        public Task AddEventAsync(VersionEvent e, CancellationToken ct) { d.Events.Add(e); return Task.CompletedTask; }
        public Task<IReadOnlyList<VersionEvent>> ListEventsAsync(string versionId, CancellationToken ct) => L(d.Events.Where(e => e.VersionId == versionId).OrderBy(e => e.At));

        // References
        public Task ReplaceForVersionAsync(string versionId, IReadOnlyList<ItemReference> refs, CancellationToken ct)
        {
            d.References.RemoveAll(r => r.FromVersionId == versionId);
            d.References.AddRange(refs.DistinctBy(r => r.JsonPath));
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ItemReference>> ListFromVersionAsync(string versionId, CancellationToken ct) => L(d.References.Where(r => r.FromVersionId == versionId));
        public Task<IReadOnlyList<ItemReference>> ListToItemAsync(string itemId, CancellationToken ct) => L(d.References.Where(r => r.ToItemId == itemId));
        public Task<IReadOnlyList<string>> ListLiveReferrersAsync(IReadOnlyCollection<string> ids, CancellationToken ct) =>
            L(d.References.Where(r => ids.Contains(r.ToItemId) && d.Items.TryGetValue(r.FromItemId, out var i) && i.LiveVersionId == r.FromVersionId)
                .Select(r => r.FromItemId).Distinct());
        public Task PruneInactiveAsync(string itemId, CancellationToken ct)
        {
            var item = d.Items[itemId];
            d.References.RemoveAll(r => r.FromItemId == itemId && d.Versions.TryGetValue(r.FromVersionId, out var v)
                                        && v.State == VersionState.Archived && item.LiveVersionId != v.Id);
            return Task.CompletedTask;
        }

        // Routes
        public Task<Route?> GetAsync(string siteId, string locale, string path, CancellationToken ct) => R(d.Routes.GetValueOrDefault((siteId, locale, path))?.Clone());
        public Task<IReadOnlyList<Route>> ListAsync(string siteId, RouteKind? kind, CancellationToken ct) =>
            L(d.Routes.Values.Where(r => r.SiteId == siteId && (kind is null || r.Kind == kind)).OrderBy(r => r.Path).Select(r => r.Clone()));
        public Task<IReadOnlyList<Route>> ListForItemAsync(string itemId, CancellationToken ct) => L(d.Routes.Values.Where(r => r.ItemId == itemId).Select(r => r.Clone()));
        public Task UpsertAsync(Route r, CancellationToken ct) { d.Routes[(r.SiteId, r.Locale, r.Path)] = r.Clone(); return Task.CompletedTask; }
        public Task DeleteAsync(string siteId, string locale, string path, CancellationToken ct) { d.Routes.Remove((siteId, locale, path)); return Task.CompletedTask; }

        // Comments & requests
        public Task AddAsync(Comment c, CancellationToken ct) { d.Comments.Add(c.Id, c.Clone()); return Task.CompletedTask; }
        public Task<IReadOnlyList<Comment>> ListByVersionAsync(string versionId, CancellationToken ct) => L(d.Comments.Values.Where(c => c.VersionId == versionId).OrderBy(c => c.CreatedAt).Select(c => c.Clone()));
        public Task AddAsync(SchemaRequest r, CancellationToken ct) { d.Requests.Add(r.Id, r.Clone()); return Task.CompletedTask; }
        Task<SchemaRequest?> ISchemaRequestRepository.GetAsync(string id, CancellationToken ct) => R(d.Requests.GetValueOrDefault(id)?.Clone());
        public Task<IReadOnlyList<SchemaRequest>> ListAsync(string siteId, SchemaRequestStatus? status, CancellationToken ct) =>
            L(d.Requests.Values.Where(r => r.SiteId == siteId && (status is null || r.Status == status)).Select(r => r.Clone()));
        public Task UpdateAsync(SchemaRequest r, CancellationToken ct) { d.Requests[r.Id] = r.Clone(); return Task.CompletedTask; }

        // Identity
        public Task<User?> GetUserAsync(string id, CancellationToken ct) => R(d.Users.GetValueOrDefault(id)?.Clone());
        public Task<User?> GetUserByEmailAsync(string email, CancellationToken ct) => R(d.Users.Values.FirstOrDefault(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase))?.Clone());
        public Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct) => L(d.Users.Values.OrderBy(u => u.Email).Select(u => u.Clone()));
        public Task AddUserAsync(User u, CancellationToken ct) { d.Users.Add(u.Id, u.Clone()); return Task.CompletedTask; }
        public Task UpdateUserAsync(User u, CancellationToken ct) { d.Users[u.Id] = u.Clone(); return Task.CompletedTask; }
        public Task<Group?> GetGroupAsync(string id, CancellationToken ct) => R(d.Groups.GetValueOrDefault(id)?.Clone());
        public Task<IReadOnlyList<Group>> ListGroupsAsync(string? siteId, CancellationToken ct) => L(d.Groups.Values.Where(g => siteId is null || g.SiteId == siteId).Select(g => g.Clone()));
        public Task<IReadOnlyList<Group>> ListGroupsForUserAsync(string userId, CancellationToken ct) => L(d.Groups.Values.Where(g => g.MemberIds.Contains(userId)).Select(g => g.Clone()));
        public Task AddGroupAsync(Group g, CancellationToken ct) { d.Groups.Add(g.Id, g.Clone()); return Task.CompletedTask; }
        public Task UpdateGroupAsync(Group g, CancellationToken ct) { d.Groups[g.Id] = g.Clone(); return Task.CompletedTask; }
        public Task<ApiKey?> GetApiKeyByPrefixAsync(string prefix, CancellationToken ct) => R(d.Keys.Values.FirstOrDefault(k => k.Prefix == prefix)?.Clone());
        public Task<IReadOnlyList<ApiKey>> ListApiKeysAsync(string? userId, CancellationToken ct) => L(d.Keys.Values.Where(k => userId is null || k.UserId == userId).Select(k => k.Clone()));
        public Task AddApiKeyAsync(ApiKey k, CancellationToken ct) { d.Keys.Add(k.Id, k.Clone()); return Task.CompletedTask; }
        public Task UpdateApiKeyAsync(ApiKey k, CancellationToken ct) { d.Keys[k.Id] = k.Clone(); return Task.CompletedTask; }

        // Publishing
        public Task AddJobAsync(PublishJob j, CancellationToken ct) { d.Jobs.Add(j.Id, j.Clone()); return Task.CompletedTask; }
        public Task UpdateJobAsync(PublishJob j, CancellationToken ct) { d.Jobs[j.Id] = j.Clone(); return Task.CompletedTask; }
        public Task<PublishJob?> GetJobAsync(string id, CancellationToken ct) => R(d.Jobs.GetValueOrDefault(id)?.Clone());
        public Task<IReadOnlyList<PublishJob>> ListJobsAsync(string siteId, int take, CancellationToken ct) => L(d.Jobs.Values.Where(j => j.SiteId == siteId).OrderByDescending(j => j.CreatedAt).Take(take).Select(j => j.Clone()));
        public Task AddSnapshotAsync(Snapshot s, CancellationToken ct) { d.Snapshots.Add(s.Id, s.Clone()); return Task.CompletedTask; }
        public Task<Snapshot?> GetLiveSnapshotAsync(string siteId, CancellationToken ct) => R(d.Snapshots.Values.FirstOrDefault(s => s.SiteId == siteId && s.IsLive)?.Clone());
        public Task SetLiveAsync(string siteId, string snapshotId, CancellationToken ct)
        {
            foreach (var s in d.Snapshots.Values.Where(s => s.SiteId == siteId)) s.IsLive = s.Id == snapshotId;
            return Task.CompletedTask;
        }
        public Task AcquireSiteLockAsync(string siteId, CancellationToken ct) => Task.CompletedTask; // sessions are already serialised

        // Audit, outbox, idempotency
        public Task AddAsync(AuditEntry e, CancellationToken ct) { e.Id = ++d.Seq; d.Audit.Add(e); return Task.CompletedTask; }
        public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery q, CancellationToken ct) =>
            L(d.Audit.Where(e => (q.UserId is null || e.UserId == q.UserId) && (q.SiteId is null || e.SiteId == q.SiteId) && (q.ItemId is null || e.ItemId == q.ItemId)
                && (q.Agent is null || e.Agent == q.Agent)).OrderByDescending(e => e.Id).Take(q.Take));
        public Task EnqueueAsync(string kind, string payload, CancellationToken ct) { d.Outbox.Add((new OutboxMessage(++d.Seq, kind, payload, DateTimeOffset.UtcNow), false)); return Task.CompletedTask; }
        public Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int max, CancellationToken ct) => L(d.Outbox.Where(o => !o.Done).Take(max).Select(o => o.Msg));
        public Task MarkProcessedAsync(IEnumerable<long> ids, CancellationToken ct)
        {
            var set = ids.ToHashSet();
            for (var i = 0; i < d.Outbox.Count; i++) if (set.Contains(d.Outbox[i].Msg.Id)) d.Outbox[i] = (d.Outbox[i].Msg, true);
            return Task.CompletedTask;
        }
        Task<string?> IIdempotencyRepository.GetAsync(string userId, string key, CancellationToken ct) => Task.FromResult(d.Idempotency.GetValueOrDefault((userId, key)));
        public Task SaveAsync(string userId, string key, string action, string response, CancellationToken ct) { d.Idempotency.TryAdd((userId, key), response); return Task.CompletedTask; }
    }
}

/// <summary>Simple in-memory search with the same permission rules as PgSearch (filter before ranking).</summary>
public sealed class InMemorySearch : ISearchIndexer, ISearchService
{
    private readonly List<(IndexDocument Doc, SearchChunk Chunk)> _rows = new();

    public Task IndexAsync(IndexDocument d, CancellationToken ct = default)
    {
        lock (_rows)
        {
            _rows.RemoveAll(r => r.Doc.ItemId == d.ItemId && (r.Doc.VersionId == d.VersionId || r.Doc.VersionId != d.LiveVersionId));
            for (var i = 0; i < _rows.Count; i++)
                if (_rows[i].Doc.ItemId == d.ItemId) _rows[i] = (_rows[i].Doc with { LiveVersionId = d.LiveVersionId }, _rows[i].Chunk);
            foreach (var c in d.Chunks) _rows.Add((d, c));
        }
        return Task.CompletedTask;
    }

    public Task RemoveItemAsync(string itemId, CancellationToken ct = default)
    {
        lock (_rows) _rows.RemoveAll(r => r.Doc.ItemId == itemId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SearchHit>> SearchAsync(SearchScope scope, SearchQuery q, CancellationToken ct = default)
    {
        var terms = q.Text.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        List<SearchHit> hits;
        lock (_rows)
            hits = _rows.Where(r => scope.SiteIds.Contains(r.Doc.SiteId))
                .Where(r => (r.Doc.LiveVersionId == r.Doc.VersionId && r.Doc.State == VersionState.Published)
                         || (r.Doc.State != VersionState.Archived && scope.AllDraftSiteIds.Contains(r.Doc.SiteId))
                         || (r.Doc.State != VersionState.Archived && scope.OwnDraftSiteIds.Contains(r.Doc.SiteId) && r.Doc.CreatedBy == scope.UserId))
                .Where(r => (q.SchemaKey is null || r.Doc.SchemaKey == q.SchemaKey) && (q.Kind is null || r.Doc.ItemKind == q.Kind)
                         && (q.PathPrefix is null || r.Doc.Path.StartsWith(q.PathPrefix, StringComparison.Ordinal)) && (q.State is null || r.Doc.State == q.State))
                .Select(r =>
                {
                    var text = $"{r.Chunk.Title} {r.Chunk.Body} {r.Chunk.Keywords}".ToLowerInvariant();
                    var score = terms.Count(text.Contains) + (r.Chunk.Title.ToLowerInvariant().Contains(q.Text.ToLowerInvariant()) ? 1 : 0);
                    return new SearchHit(r.Doc.SiteId, r.Doc.ItemId, r.Doc.VersionId, r.Doc.ItemKind, r.Doc.SchemaKey, r.Doc.State, r.Doc.Path,
                        r.Chunk.JsonPath, r.Chunk.Title, r.Chunk.Body.Length > 120 ? r.Chunk.Body[..120] : r.Chunk.Body, score);
                })
                .Where(h => h.Score > 0).ToList();
        return Task.FromResult<IReadOnlyList<SearchHit>>(hits.GroupBy(h => h.ItemId).Select(g => g.OrderByDescending(h => h.Score).First())
            .OrderByDescending(h => h.Score).Take(q.Take).ToList());
    }
}

public sealed class MemoryPublishTarget : LiteCMS.Publishing.IPublishTarget
{
    public readonly Dictionary<string, byte[]> Files = new();
    public int Writes;
    public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(Files.ContainsKey(key));
    public Task WriteAsync(string key, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default) { Files[key] = content.ToArray(); Writes++; return Task.CompletedTask; }
    public Task<byte[]?> ReadAsync(string key, CancellationToken ct = default) => Task.FromResult(Files.GetValueOrDefault(key));
    public Task DeleteAsync(string key, CancellationToken ct = default) { Files.Remove(key); return Task.CompletedTask; }
    public Task PurgeAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => Task.CompletedTask;
    public string Text(string key) => System.Text.Encoding.UTF8.GetString(Files[key]);
}

public sealed class TestClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    public void Advance(TimeSpan t) => UtcNow += t;
}
