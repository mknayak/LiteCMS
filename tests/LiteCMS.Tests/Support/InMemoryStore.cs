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
        public Dictionary<string, Channel> Channels = new();
        public Dictionary<string, List<ChannelComponent>> ChannelComponents = new();
        public List<CheckRun> CheckRuns = new();
        public Dictionary<string, ReviewRun> Reviews = new();
        public Dictionary<string, ReviewConfig> ReviewConfigs = new();
        public Dictionary<string, ReviewDryRun> DryRuns = new();
        public Dictionary<string, ReviewAlert> Alerts = new();
        public Dictionary<string, PromptTemplate> Prompts = new();
        public Dictionary<string, Passkey> Passkeys = new();
        public Dictionary<string, Webhook> Webhooks = new();
        public Dictionary<string, WebhookDelivery> Deliveries = new();
        public Dictionary<string, TotpEnrollment> Totps = new();
        public Dictionary<string, RecoveryCode> Recovery = new();
        public Dictionary<string, LoginChallenge> Challenges = new();
        public Dictionary<string, AuthSession> AuthSessions = new();
        public Dictionary<string, OAuthClient> Clients = new();
        public Dictionary<string, OAuthCode> Codes = new();
        public Dictionary<string, OAuthToken> Tokens = new();
        public List<ExternalLogin> External = new();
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
            Channels = Channels.ToDictionary(k => k.Key, v => v.Value.Clone()),
            ChannelComponents = ChannelComponents.ToDictionary(k => k.Key, v => v.Value.ToList()),
            CheckRuns = CheckRuns.ToList(),
            Reviews = Reviews.ToDictionary(k => k.Key, v => v.Value.Clone()),
            ReviewConfigs = ReviewConfigs.ToDictionary(k => k.Key, v => v.Value.Clone()),
            DryRuns = DryRuns.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Alerts = Alerts.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Prompts = Prompts.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Passkeys = Passkeys.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Webhooks = Webhooks.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Deliveries = Deliveries.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Totps = Totps.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Recovery = Recovery.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Challenges = Challenges.ToDictionary(k => k.Key, v => v.Value.Clone()),
            AuthSessions = AuthSessions.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Clients = Clients.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Codes = Codes.ToDictionary(k => k.Key, v => v.Value.Clone()),
            Tokens = Tokens.ToDictionary(k => k.Key, v => v.Value.Clone()),
            External = External.ToList(),
            Seq = Seq,
        };
    }

    private sealed class Session(InMemoryStore store, Data d) : IStoreSession,
        ISiteRepository, ISchemaRepository, IItemRepository, IVersionRepository, IReferenceRepository, IRouteRepository,
        ICommentRepository, ISchemaRequestRepository, IIdentityRepository, IPublishRepository, IAuditRepository, IOutbox, IIdempotencyRepository,
        IChannelRepository, ICheckRunRepository, IPromptRepository, IAuthRepository, IWebhookRepository, IReviewRunRepository, IReviewConfigRepository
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
        public IChannelRepository Channels => this;
        public ICheckRunRepository CheckRuns => this;
        public IPromptRepository Prompts => this;
        public IAuthRepository Auth => this;
        public IWebhookRepository Webhooks => this;
        public IReviewRunRepository Reviews => this;
        public IReviewConfigRepository ReviewConfigs => this;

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
        public Task<IReadOnlyList<string>> ListWidelySharedAsync(string siteId, int threshold, CancellationToken ct) =>
            L(d.References.Where(r => r.PinnedVersionId is null && d.Items.TryGetValue(r.FromItemId, out var p) && p.SiteId == siteId
                                      && p.Kind == ItemKind.Page && p.LiveVersionId == r.FromVersionId
                                      && d.Items.TryGetValue(r.ToItemId, out var t) && t.Kind is ItemKind.Content or ItemKind.Media)
                .GroupBy(r => r.ToItemId).Where(g => g.Select(r => r.FromItemId).Distinct().Count() > threshold).Select(g => g.Key));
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

        // Channels
        Task<IReadOnlyList<Channel>> IChannelRepository.ListAsync(string siteId, CancellationToken ct) =>
            L(d.Channels.Values.Where(c => c.SiteId == siteId).OrderByDescending(c => c.BuiltIn).ThenBy(c => c.Key).Select(c => c.Clone()));
        Task<Channel?> IChannelRepository.GetByKeyAsync(string siteId, string key, CancellationToken ct) => R(d.Channels.Values.FirstOrDefault(c => c.SiteId == siteId && c.Key == key)?.Clone());
        public Task AddAsync(Channel c, CancellationToken ct)
        {
            if (d.Channels.Values.Any(x => x.SiteId == c.SiteId && x.Key == c.Key)) throw new InvalidOperationException("duplicate channel");
            d.Channels.Add(c.Id, c.Clone()); return Task.CompletedTask;
        }
        public Task UpdateAsync(Channel c, CancellationToken ct) { d.Channels[c.Id] = c.Clone(); return Task.CompletedTask; }
        public Task<IReadOnlyList<ChannelComponent>> ListComponentsAsync(string channelId, CancellationToken ct) =>
            L(d.ChannelComponents.GetValueOrDefault(channelId) ?? []);
        public Task SetComponentsAsync(string channelId, IReadOnlyList<ChannelComponent> components, CancellationToken ct) { d.ChannelComponents[channelId] = components.ToList(); return Task.CompletedTask; }

        // Check runs
        public Task AddAsync(CheckRun r, CancellationToken ct) { d.CheckRuns.Add(r); return Task.CompletedTask; }
        public Task<CheckRun?> GetLatestAsync(string versionId, CancellationToken ct) => R(d.CheckRuns.Where(r => r.VersionId == versionId).LastOrDefault());

        // Review runs
        Task<bool> IReviewRunRepository.TryStartAsync(ReviewRun r, CancellationToken ct)
        {
            if (d.Reviews.Values.Any(x => x.VersionId == r.VersionId && x.ReviewHash == r.ReviewHash && x.Status == ReviewStatus.Running)) return Task.FromResult(false);
            d.Reviews[r.Id] = r.Clone(); return Task.FromResult(true);
        }
        Task IReviewRunRepository.UpdateAsync(ReviewRun r, CancellationToken ct) { d.Reviews[r.Id] = r.Clone(); return Task.CompletedTask; }
        Task<ReviewRun?> IReviewRunRepository.GetAsync(string id, CancellationToken ct) => R(d.Reviews.GetValueOrDefault(id)?.Clone());
        Task<ReviewRun?> IReviewRunRepository.GetLatestAsync(string versionId, CancellationToken ct) =>
            R(d.Reviews.Values.Where(r => r.VersionId == versionId).OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id).FirstOrDefault()?.Clone());
        Task<IReadOnlyList<ReviewRun>> IReviewRunRepository.ListByVersionAsync(string versionId, CancellationToken ct) =>
            L(d.Reviews.Values.Where(r => r.VersionId == versionId).OrderByDescending(r => r.StartedAt).Select(r => r.Clone()));
        Task<IReadOnlyList<ReviewRun>> IReviewRunRepository.QueryAsync(ReviewRunQuery q, CancellationToken ct) =>
            L(d.Reviews.Values.Where(r => (q.SiteId is null || r.SiteId == q.SiteId) && (q.Outcome is null || r.Outcome == q.Outcome)
                    && (q.ItemId is null || r.ItemId == q.ItemId) && (q.Since is null || r.StartedAt >= q.Since)
                    && (q.SpotCheckOpen is null || (q.SpotCheckOpen.Value ? r.SpotCheck && r.SpotCheckVerdict is null : r.SpotCheck && r.SpotCheckVerdict is not null)))
                .OrderByDescending(r => r.StartedAt).Take(q.Take).Select(r => r.Clone()));
        Task<IReadOnlyList<ReviewRun>> IReviewRunRepository.ListStaleAsync(DateTimeOffset before, CancellationToken ct) =>
            L(d.Reviews.Values.Where(r => r.Status == ReviewStatus.Running && r.StartedAt < before).Select(r => r.Clone()));

        // Review configs
        Task IReviewConfigRepository.AddAsync(ReviewConfig c, CancellationToken ct)
        {
            if (d.ReviewConfigs.Values.Any(x => x.SiteId == c.SiteId && x.Kind == c.Kind && x.Version == c.Version)) throw new InvalidOperationException("duplicate config version");
            d.ReviewConfigs[c.Id] = c.Clone(); return Task.CompletedTask;
        }
        Task IReviewConfigRepository.UpdateAsync(ReviewConfig c, CancellationToken ct)
        {
            if (c.Status == ReviewConfigStatus.Active && d.ReviewConfigs.Values.Any(x => x.Id != c.Id && x.SiteId == c.SiteId && x.Kind == c.Kind && x.Status == ReviewConfigStatus.Active))
                throw new InvalidOperationException("two active configs");
            d.ReviewConfigs[c.Id] = c.Clone(); return Task.CompletedTask;
        }
        Task<ReviewConfig?> IReviewConfigRepository.GetAsync(string id, CancellationToken ct) => R(d.ReviewConfigs.GetValueOrDefault(id)?.Clone());
        Task<ReviewConfig?> IReviewConfigRepository.GetActiveAsync(string siteId, ReviewConfigKind kind, CancellationToken ct) =>
            R(d.ReviewConfigs.Values.FirstOrDefault(x => x.SiteId == siteId && x.Kind == kind && x.Status == ReviewConfigStatus.Active)?.Clone());
        Task<IReadOnlyList<ReviewConfig>> IReviewConfigRepository.ListAsync(string siteId, ReviewConfigKind? kind, int take, CancellationToken ct) =>
            L(d.ReviewConfigs.Values.Where(x => x.SiteId == siteId && (kind is null || x.Kind == kind)).OrderByDescending(x => x.ProposedAt).ThenByDescending(x => x.Version).Take(take).Select(x => x.Clone()));
        Task IReviewConfigRepository.AddDryRunAsync(ReviewDryRun r, CancellationToken ct) { d.DryRuns[r.Id] = r.Clone(); return Task.CompletedTask; }
        Task<ReviewDryRun?> IReviewConfigRepository.GetDryRunAsync(string id, CancellationToken ct) => R(d.DryRuns.GetValueOrDefault(id)?.Clone());
        Task IReviewConfigRepository.AddAlertAsync(ReviewAlert a, CancellationToken ct) { d.Alerts[a.Id] = a.Clone(); return Task.CompletedTask; }
        Task IReviewConfigRepository.UpdateAlertAsync(ReviewAlert a, CancellationToken ct) { d.Alerts[a.Id] = a.Clone(); return Task.CompletedTask; }
        Task<IReadOnlyList<ReviewAlert>> IReviewConfigRepository.ListAlertsAsync(string siteId, bool openOnly, CancellationToken ct) =>
            L(d.Alerts.Values.Where(a => a.SiteId == siteId && (!openOnly || a.DismissedAt is null)).OrderByDescending(a => a.CreatedAt).Select(a => a.Clone()));

        // Prompts
        Task<IReadOnlyList<PromptTemplate>> IPromptRepository.ListAsync(string? siteId, CancellationToken ct) =>
            L(d.Prompts.Values.Where(p => p.SiteId is null || p.SiteId == siteId).OrderBy(p => p.Sort).ThenBy(p => p.Title).Select(p => p.Clone()));
        Task<PromptTemplate?> IPromptRepository.GetAsync(string id, CancellationToken ct) => R(d.Prompts.GetValueOrDefault(id)?.Clone());
        public Task AddAsync(PromptTemplate p, CancellationToken ct) { d.Prompts.Add(p.Id, p.Clone()); return Task.CompletedTask; }
        public Task UpdateAsync(PromptTemplate p, CancellationToken ct) { var u = d.Prompts[p.Id].UsageCount; d.Prompts[p.Id] = p.Clone(); d.Prompts[p.Id].UsageCount = u; return Task.CompletedTask; }
        public Task IncrementUsageAsync(string id, CancellationToken ct) { d.Prompts[id].UsageCount++; return Task.CompletedTask; }

        // Auth
        private static Task Done => Task.CompletedTask;
        // ---- webhooks
        Task<IReadOnlyList<Webhook>> IWebhookRepository.ListAsync(string siteId, CancellationToken ct) =>
            L(d.Webhooks.Values.Where(h => h.SiteId == siteId).OrderBy(h => h.CreatedAt).Select(h => h.Clone()));
        Task<Webhook?> IWebhookRepository.GetAsync(string id, CancellationToken ct) => R(d.Webhooks.GetValueOrDefault(id)?.Clone());
        Task IWebhookRepository.AddAsync(Webhook h, CancellationToken ct) { d.Webhooks[h.Id] = h.Clone(); return Done; }
        Task IWebhookRepository.UpdateAsync(Webhook h, CancellationToken ct) { d.Webhooks[h.Id] = h.Clone(); return Done; }
        Task IWebhookRepository.DeleteAsync(string id, CancellationToken ct)
        {
            d.Webhooks.Remove(id);
            foreach (var k in d.Deliveries.Where(x => x.Value.WebhookId == id).Select(x => x.Key).ToList()) d.Deliveries.Remove(k);
            return Done;
        }
        public Task AddDeliveryAsync(WebhookDelivery x, CancellationToken ct) { d.Deliveries[x.Id] = x.Clone(); return Done; }
        public Task<WebhookDelivery?> GetDeliveryAsync(string id, CancellationToken ct) => R(d.Deliveries.GetValueOrDefault(id)?.Clone());
        public Task UpdateDeliveryAsync(WebhookDelivery x, CancellationToken ct) { d.Deliveries[x.Id] = x.Clone(); return Done; }
        public Task<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(string webhookId, int take, CancellationToken ct) =>
            L(d.Deliveries.Values.Where(x => x.WebhookId == webhookId).OrderByDescending(x => x.CreatedAt).Take(take).Select(x => x.Clone()));
        public Task<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(DateTimeOffset now, int max, CancellationToken ct) =>
            L(d.Deliveries.Values.Where(x => x.Status == DeliveryStatus.Pending && x.NextAttemptAt <= now).OrderBy(x => x.NextAttemptAt).Take(max).Select(x => x.Clone()));

        public Task<IReadOnlyList<Passkey>> ListPasskeysAsync(string userId, CancellationToken ct) => L(d.Passkeys.Values.Where(p => p.UserId == userId).Select(p => p.Clone()));
        public Task<Passkey?> GetPasskeyByCredentialIdAsync(string credentialId, CancellationToken ct) => R(d.Passkeys.Values.FirstOrDefault(p => p.CredentialId == credentialId)?.Clone());
        public Task AddPasskeyAsync(Passkey p, CancellationToken ct)
        {
            if (d.Passkeys.Values.Any(x => x.CredentialId == p.CredentialId)) throw new InvalidOperationException("duplicate credential");
            d.Passkeys[p.Id] = p.Clone(); return Done;
        }
        public Task UpdatePasskeyAsync(Passkey p, CancellationToken ct) { d.Passkeys[p.Id] = p.Clone(); return Done; }
        public Task DeletePasskeyAsync(string id, CancellationToken ct) { d.Passkeys.Remove(id); return Done; }
        public Task<TotpEnrollment?> GetTotpAsync(string userId, CancellationToken ct) => R(d.Totps.GetValueOrDefault(userId)?.Clone());
        public Task UpsertTotpAsync(TotpEnrollment t, CancellationToken ct) { d.Totps[t.UserId] = t.Clone(); return Done; }
        public Task DeleteTotpAsync(string userId, CancellationToken ct) { d.Totps.Remove(userId); return Done; }
        public Task<IReadOnlyList<RecoveryCode>> ListRecoveryCodesAsync(string userId, CancellationToken ct) => L(d.Recovery.Values.Where(r => r.UserId == userId).Select(r => r.Clone()));
        public Task ReplaceRecoveryCodesAsync(string userId, IReadOnlyList<RecoveryCode> codes, CancellationToken ct)
        {
            foreach (var k in d.Recovery.Where(r => r.Value.UserId == userId).Select(r => r.Key).ToList()) d.Recovery.Remove(k);
            foreach (var c in codes) d.Recovery[c.Id] = c.Clone();
            return Done;
        }
        public Task UpdateRecoveryCodeAsync(RecoveryCode c, CancellationToken ct) { d.Recovery[c.Id] = c.Clone(); return Done; }
        public Task AddChallengeAsync(LoginChallenge c, CancellationToken ct) { d.Challenges[c.Id] = c.Clone(); return Done; }
        public Task<LoginChallenge?> GetChallengeAsync(string id, CancellationToken ct) => R(d.Challenges.GetValueOrDefault(id)?.Clone());
        public Task<LoginChallenge?> GetChallengeBySecretAsync(ChallengeKind kind, string secretHash, CancellationToken ct) =>
            R(d.Challenges.Values.FirstOrDefault(c => c.Kind == kind && c.SecretHash == secretHash)?.Clone());
        public Task UpdateChallengeAsync(LoginChallenge c, CancellationToken ct) { d.Challenges[c.Id] = c.Clone(); return Done; }
        public Task AddSessionAsync(AuthSession x, CancellationToken ct) { d.AuthSessions[x.Id] = x.Clone(); return Done; }
        Task<AuthSession?> IAuthRepository.GetSessionAsync(string id, CancellationToken ct) => R(d.AuthSessions.GetValueOrDefault(id)?.Clone());
        public Task<AuthSession?> GetSessionBySecretAsync(string h, CancellationToken ct) => R(d.AuthSessions.Values.FirstOrDefault(x => x.SecretHash == h)?.Clone());
        public Task UpdateSessionAsync(AuthSession x, CancellationToken ct) { d.AuthSessions[x.Id] = x.Clone(); return Done; }
        public Task RevokeUserAsync(string userId, DateTimeOffset at, CancellationToken ct)
        {
            foreach (var x in d.AuthSessions.Values.Where(x => x.UserId == userId && x.RevokedAt is null)) x.RevokedAt = at;
            foreach (var t in d.Tokens.Values.Where(t => t.UserId == userId && t.RevokedAt is null)) t.RevokedAt = at;
            return Done;
        }
        public Task AddClientAsync(OAuthClient c, CancellationToken ct) { d.Clients[c.Id] = c.Clone(); return Done; }
        public Task<OAuthClient?> GetClientAsync(string id, CancellationToken ct) => R(d.Clients.GetValueOrDefault(id)?.Clone());
        public Task UpdateClientAsync(OAuthClient c, CancellationToken ct) { d.Clients[c.Id] = c.Clone(); return Done; }
        public Task AddCodeAsync(OAuthCode c, CancellationToken ct) { d.Codes[c.CodeHash] = c.Clone(); return Done; }
        public Task<OAuthCode?> GetCodeAsync(string h, CancellationToken ct) => R(d.Codes.GetValueOrDefault(h)?.Clone());
        public Task UpdateCodeAsync(OAuthCode c, CancellationToken ct) { d.Codes[c.CodeHash] = c.Clone(); return Done; }
        public Task AddTokenAsync(OAuthToken t, CancellationToken ct) { d.Tokens[t.Id] = t.Clone(); return Done; }
        public Task<OAuthToken?> GetTokenByHashAsync(string h, CancellationToken ct) => R(d.Tokens.Values.FirstOrDefault(t => t.TokenHash == h)?.Clone());
        public Task UpdateTokenAsync(OAuthToken t, CancellationToken ct) { d.Tokens[t.Id] = t.Clone(); return Done; }
        public Task RevokeSessionTokensAsync(string sessionId, DateTimeOffset at, CancellationToken ct)
        {
            foreach (var t in d.Tokens.Values.Where(t => t.SessionId == sessionId && t.RevokedAt is null)) t.RevokedAt = at;
            return Done;
        }
        public Task<ExternalLogin?> GetExternalLoginAsync(string provider, string subject, CancellationToken ct) =>
            Task.FromResult(d.External.FirstOrDefault(e => e.Provider == provider && e.Subject == subject));
        public Task AddExternalLoginAsync(ExternalLogin l, CancellationToken ct) { d.External.Add(l); return Done; }
        public Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct)
        {
            var n = 0;
            foreach (var k in d.Challenges.Where(c => c.Value.ExpiresAt < now.AddDays(-1)).Select(c => c.Key).ToList()) { d.Challenges.Remove(k); n++; }
            return Task.FromResult(n);
        }
    }
}

/// <summary>Simple in-memory search with the same permission rules as PgSearch (filter before ranking).</summary>
public sealed class InMemorySearch : ISearchIndexer, ISearchService, ISimilaritySearch
{
    /// <summary>Rows as (chunk id, text) for the in-memory vector store.</summary>
    public IReadOnlyList<(IndexDocument Doc, SearchChunk Chunk)> Rows { get { lock (_rows) return _rows.ToList(); } }

    /// <summary>Word-overlap (Jaccard) similarity: a stand-in for trigram similarity.</summary>
    public Task<IReadOnlyList<SimilarHit>> FindSimilarAsync(SearchScope scope, SimilarQuery q, CancellationToken ct = default)
    {
        static HashSet<string> Words(string t) => t.ToLowerInvariant().Split([' ', ',', '.', '\n', '›'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var probe = Words(q.Text);
        List<SimilarHit> hits;
        lock (_rows)
            hits = _rows.Where(r => scope.SiteIds.Contains(r.Doc.SiteId) && r.Doc.ItemId != q.ExcludeItemId && Visible(scope, r.Doc)
                                    && (q.SchemaKey is null || r.Doc.SchemaKey == q.SchemaKey))
                .Select(r =>
                {
                    var w = Words($"{r.Chunk.Title} {r.Chunk.Body}");
                    var sim = w.Count == 0 ? 0 : (double)probe.Intersect(w).Count() / probe.Union(w).Count();
                    return new SimilarHit(new SearchHit(r.Doc.SiteId, r.Doc.ItemId, r.Doc.VersionId, r.Doc.ItemKind, r.Doc.SchemaKey, r.Doc.State,
                        r.Doc.Path, r.Chunk.JsonPath, r.Chunk.Title, r.Chunk.Body, sim), Math.Round(sim, 3), "trigram");
                })
                .GroupBy(h => h.Hit.ItemId).Select(g => g.OrderByDescending(h => h.Similarity).First())
                .OrderByDescending(h => h.Similarity).Take(q.Take).ToList();
        return Task.FromResult<IReadOnlyList<SimilarHit>>(hits);
    }

    internal static bool Visible(SearchScope scope, IndexDocument d) =>
        (d.LiveVersionId == d.VersionId && d.State == VersionState.Published)
        || (d.State != VersionState.Archived && scope.AllDraftSiteIds.Contains(d.SiteId))
        || (d.State != VersionState.Archived && scope.OwnDraftSiteIds.Contains(d.SiteId) && d.CreatedBy == scope.UserId);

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
