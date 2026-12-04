using LiteCMS.Core;

namespace LiteCMS.Repository;

/// <summary>
/// Entry point to the authoring store. A session is one database transaction:
/// nothing is written until <see cref="IStoreSession.CommitAsync"/>; disposing without commit rolls back.
/// That is also how dry_run works: run the use case, then don't commit.
/// </summary>
public interface IStore
{
    Task<IStoreSession> OpenAsync(CancellationToken ct = default);
}

public interface IStoreSession : IAsyncDisposable
{
    ISiteRepository Sites { get; }
    ISchemaRepository Schemas { get; }
    IItemRepository Items { get; }
    IVersionRepository Versions { get; }
    IReferenceRepository References { get; }
    IRouteRepository Routes { get; }
    ICommentRepository Comments { get; }
    ISchemaRequestRepository SchemaRequests { get; }
    IIdentityRepository Identity { get; }
    IPublishRepository Publishing { get; }
    IAuditRepository Audit { get; }
    IOutbox Outbox { get; }
    IIdempotencyRepository Idempotency { get; }
    IChannelRepository Channels { get; }
    ICheckRunRepository CheckRuns { get; }
    IPromptRepository Prompts { get; }
    IAuthRepository Auth { get; }
    IWebhookRepository Webhooks { get; }
    IReviewRunRepository Reviews { get; }
    IReviewConfigRepository ReviewConfigs { get; }
    Task CommitAsync(CancellationToken ct = default);
}

public interface ISiteRepository
{
    Task<Site?> GetAsync(string id, CancellationToken ct = default);
    Task<Site?> GetByKeyAsync(string key, CancellationToken ct = default);
    Task<IReadOnlyList<Site>> ListAsync(CancellationToken ct = default);
    Task AddAsync(Site site, CancellationToken ct = default);
    Task UpdateAsync(Site site, CancellationToken ct = default);
}

public interface ISchemaRepository
{
    Task<ContentSchema?> GetAsync(string id, CancellationToken ct = default);
    /// <summary>Finds a schema by key on the site, falling back to a global schema with that key.</summary>
    Task<ContentSchema?> GetByKeyAsync(string siteId, string key, CancellationToken ct = default);
    Task<IReadOnlyList<ContentSchema>> ListAsync(string siteId, SchemaKind? kind = null, CancellationToken ct = default);
    Task AddAsync(ContentSchema schema, CancellationToken ct = default);
    Task UpdateAsync(ContentSchema schema, CancellationToken ct = default);
    Task<SchemaVersion?> GetVersionAsync(string versionId, CancellationToken ct = default);
    Task<SchemaVersion?> GetLatestVersionAsync(string schemaId, CancellationToken ct = default);
    Task AddVersionAsync(SchemaVersion version, CancellationToken ct = default);
    Task UpdateVersionAsync(SchemaVersion version, CancellationToken ct = default);
}

public interface IItemRepository
{
    Task<Item?> GetAsync(string id, CancellationToken ct = default);
    Task<Item?> GetByPathAsync(string siteId, string path, CancellationToken ct = default);
    Task<IReadOnlyList<Item>> GetManyAsync(IEnumerable<string> ids, CancellationToken ct = default);
    Task<IReadOnlyList<Item>> ListChildrenAsync(string siteId, string parentId, int skip, int take, CancellationToken ct = default);
    /// <summary>All items whose path starts with the prefix + "/" (not the prefix itself).</summary>
    Task<IReadOnlyList<Item>> ListDescendantsAsync(string siteId, string pathPrefix, CancellationToken ct = default);
    Task AddAsync(Item item, CancellationToken ct = default);
    Task UpdateAsync(Item item, CancellationToken ct = default);
}

public sealed record VersionQuery(
    string? SiteId = null,
    VersionState[]? States = null,
    string? CreatedBy = null,
    string? ItemId = null,
    int Skip = 0,
    int Take = 50);

public interface IVersionRepository
{
    Task<ItemVersion?> GetAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<ItemVersion>> GetManyAsync(IEnumerable<string> ids, CancellationToken ct = default);
    Task<IReadOnlyList<ItemVersion>> ListByItemAsync(string itemId, CancellationToken ct = default);
    Task<IReadOnlyList<ItemVersion>> QueryAsync(VersionQuery query, CancellationToken ct = default);
    /// <summary>Live versions (item.live_version_id) of a site, optionally only for one item kind.</summary>
    Task<IReadOnlyList<ItemVersion>> ListLiveAsync(string siteId, ItemKind? kind = null, CancellationToken ct = default);
    /// <summary>Approved versions with publish_at due, or published versions with unpublish_at due.</summary>
    Task<IReadOnlyList<ItemVersion>> ListScheduledDueAsync(DateTimeOffset now, CancellationToken ct = default);
    Task AddAsync(ItemVersion version, CancellationToken ct = default);
    Task UpdateAsync(ItemVersion version, CancellationToken ct = default);
    Task AddEventAsync(VersionEvent evt, CancellationToken ct = default);
    Task<IReadOnlyList<VersionEvent>> ListEventsAsync(string versionId, CancellationToken ct = default);
}

public interface IReferenceRepository
{
    /// <summary>Replaces every reference row written by a version.</summary>
    Task ReplaceForVersionAsync(string versionId, IReadOnlyList<ItemReference> refs, CancellationToken ct = default);
    Task<IReadOnlyList<ItemReference>> ListFromVersionAsync(string versionId, CancellationToken ct = default);
    /// <summary>References pointing at an item, from any version.</summary>
    Task<IReadOnlyList<ItemReference>> ListToItemAsync(string itemId, CancellationToken ct = default);
    /// <summary>Items whose live version references any of the given items (the rebuild set).</summary>
    Task<IReadOnlyList<string>> ListLiveReferrersAsync(IReadOnlyCollection<string> toItemIds, CancellationToken ct = default);
    /// <summary>Unpinned content/media items used by more than <paramref name="threshold"/> live pages of a site (published as separate objects).</summary>
    Task<IReadOnlyList<string>> ListWidelySharedAsync(string siteId, int threshold, CancellationToken ct = default);
    /// <summary>Drops reference rows of versions that are neither draft/pending/approved nor live (active_reference rule).</summary>
    Task PruneInactiveAsync(string itemId, CancellationToken ct = default);
}

public interface IRouteRepository
{
    Task<Route?> GetAsync(string siteId, string locale, string path, CancellationToken ct = default);
    Task<IReadOnlyList<Route>> ListAsync(string siteId, RouteKind? kind = null, CancellationToken ct = default);
    Task<IReadOnlyList<Route>> ListForItemAsync(string itemId, CancellationToken ct = default);
    Task UpsertAsync(Route route, CancellationToken ct = default);
    Task DeleteAsync(string siteId, string locale, string path, CancellationToken ct = default);
}

public interface ICommentRepository
{
    Task AddAsync(Comment comment, CancellationToken ct = default);
    Task<IReadOnlyList<Comment>> ListByVersionAsync(string versionId, CancellationToken ct = default);
}

public interface ISchemaRequestRepository
{
    Task AddAsync(SchemaRequest request, CancellationToken ct = default);
    Task<SchemaRequest?> GetAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<SchemaRequest>> ListAsync(string siteId, SchemaRequestStatus? status, CancellationToken ct = default);
    Task UpdateAsync(SchemaRequest request, CancellationToken ct = default);
}

public interface IIdentityRepository
{
    Task<User?> GetUserAsync(string id, CancellationToken ct = default);
    Task<User?> GetUserByEmailAsync(string email, CancellationToken ct = default);
    Task<IReadOnlyList<User>> ListUsersAsync(CancellationToken ct = default);
    Task AddUserAsync(User user, CancellationToken ct = default);
    Task UpdateUserAsync(User user, CancellationToken ct = default);

    Task<Group?> GetGroupAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<Group>> ListGroupsAsync(string? siteId, CancellationToken ct = default);
    Task<IReadOnlyList<Group>> ListGroupsForUserAsync(string userId, CancellationToken ct = default);
    Task AddGroupAsync(Group group, CancellationToken ct = default);
    Task UpdateGroupAsync(Group group, CancellationToken ct = default);

    Task<ApiKey?> GetApiKeyByPrefixAsync(string prefix, CancellationToken ct = default);
    Task<IReadOnlyList<ApiKey>> ListApiKeysAsync(string? userId, CancellationToken ct = default);
    Task AddApiKeyAsync(ApiKey key, CancellationToken ct = default);
    Task UpdateApiKeyAsync(ApiKey key, CancellationToken ct = default);
}

public interface IPublishRepository
{
    Task AddJobAsync(PublishJob job, CancellationToken ct = default);
    Task UpdateJobAsync(PublishJob job, CancellationToken ct = default);
    Task<PublishJob?> GetJobAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<PublishJob>> ListJobsAsync(string siteId, int take, CancellationToken ct = default);
    Task AddSnapshotAsync(Snapshot snapshot, CancellationToken ct = default);
    Task<Snapshot?> GetLiveSnapshotAsync(string siteId, CancellationToken ct = default);
    /// <summary>Marks one snapshot live and every other snapshot of the site not live.</summary>
    Task SetLiveAsync(string siteId, string snapshotId, CancellationToken ct = default);
    /// <summary>Serialises publishes per site; held until the session commits or rolls back.</summary>
    Task AcquireSiteLockAsync(string siteId, CancellationToken ct = default);
}

public sealed record AuditQuery(string? UserId = null, string? SiteId = null, string? ItemId = null, string? Agent = null, int Take = 50);

public interface IAuditRepository
{
    Task AddAsync(AuditEntry entry, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken ct = default);
}

/// <summary>Transactional outbox: written in the same transaction as the change; the Worker drains it.</summary>
public interface IOutbox
{
    Task EnqueueAsync(string kind, string payload, CancellationToken ct = default);
    /// <summary>Claims up to <paramref name="max"/> unprocessed messages (SKIP LOCKED in PostgreSQL).</summary>
    Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int max, CancellationToken ct = default);
    Task MarkProcessedAsync(IEnumerable<long> ids, CancellationToken ct = default);
}

public static class OutboxKinds
{
    public const string VersionSaved = "version.saved";
    public const string VersionStateChanged = "version.state_changed";
    public const string ItemMoved = "item.moved";
}

public interface IIdempotencyRepository
{
    Task<string?> GetAsync(string userId, string key, CancellationToken ct = default);
    Task SaveAsync(string userId, string key, string action, string response, CancellationToken ct = default);
}

public interface IChannelRepository
{
    Task<IReadOnlyList<Channel>> ListAsync(string siteId, CancellationToken ct = default);
    Task<Channel?> GetByKeyAsync(string siteId, string key, CancellationToken ct = default);
    Task AddAsync(Channel channel, CancellationToken ct = default);
    Task UpdateAsync(Channel channel, CancellationToken ct = default);
    Task<IReadOnlyList<ChannelComponent>> ListComponentsAsync(string channelId, CancellationToken ct = default);
    /// <summary>Replaces the component mappings of a channel.</summary>
    Task SetComponentsAsync(string channelId, IReadOnlyList<ChannelComponent> components, CancellationToken ct = default);
}

public interface ICheckRunRepository
{
    Task AddAsync(CheckRun run, CancellationToken ct = default);
    Task<CheckRun?> GetLatestAsync(string versionId, CancellationToken ct = default);
}

public interface IPromptRepository
{
    /// <summary>Site templates plus built-in (global) ones.</summary>
    Task<IReadOnlyList<PromptTemplate>> ListAsync(string? siteId, CancellationToken ct = default);
    Task<PromptTemplate?> GetAsync(string id, CancellationToken ct = default);
    Task AddAsync(PromptTemplate prompt, CancellationToken ct = default);
    Task UpdateAsync(PromptTemplate prompt, CancellationToken ct = default);
    Task IncrementUsageAsync(string id, CancellationToken ct = default);
}

/// <summary>Sign-in factors, ceremonies, sessions and OAuth artefacts.</summary>
public interface IAuthRepository
{
    Task<IReadOnlyList<Passkey>> ListPasskeysAsync(string userId, CancellationToken ct = default);
    Task<Passkey?> GetPasskeyByCredentialIdAsync(string credentialId, CancellationToken ct = default);
    Task AddPasskeyAsync(Passkey passkey, CancellationToken ct = default);
    Task UpdatePasskeyAsync(Passkey passkey, CancellationToken ct = default);
    Task DeletePasskeyAsync(string id, CancellationToken ct = default);

    Task<TotpEnrollment?> GetTotpAsync(string userId, CancellationToken ct = default);
    Task UpsertTotpAsync(TotpEnrollment totp, CancellationToken ct = default);
    Task DeleteTotpAsync(string userId, CancellationToken ct = default);

    Task<IReadOnlyList<RecoveryCode>> ListRecoveryCodesAsync(string userId, CancellationToken ct = default);
    /// <summary>Replaces every recovery code of the user.</summary>
    Task ReplaceRecoveryCodesAsync(string userId, IReadOnlyList<RecoveryCode> codes, CancellationToken ct = default);
    Task UpdateRecoveryCodeAsync(RecoveryCode code, CancellationToken ct = default);

    Task AddChallengeAsync(LoginChallenge challenge, CancellationToken ct = default);
    Task<LoginChallenge?> GetChallengeAsync(string id, CancellationToken ct = default);
    Task<LoginChallenge?> GetChallengeBySecretAsync(ChallengeKind kind, string secretHash, CancellationToken ct = default);
    Task UpdateChallengeAsync(LoginChallenge challenge, CancellationToken ct = default);

    Task AddSessionAsync(AuthSession session, CancellationToken ct = default);
    Task<AuthSession?> GetSessionAsync(string id, CancellationToken ct = default);
    Task<AuthSession?> GetSessionBySecretAsync(string secretHash, CancellationToken ct = default);
    Task UpdateSessionAsync(AuthSession session, CancellationToken ct = default);
    /// <summary>Revokes every session and token of a user (deactivation, 2FA reset).</summary>
    Task RevokeUserAsync(string userId, DateTimeOffset at, CancellationToken ct = default);

    Task AddClientAsync(OAuthClient client, CancellationToken ct = default);
    Task<OAuthClient?> GetClientAsync(string id, CancellationToken ct = default);
    Task UpdateClientAsync(OAuthClient client, CancellationToken ct = default);

    Task AddCodeAsync(OAuthCode code, CancellationToken ct = default);
    Task<OAuthCode?> GetCodeAsync(string codeHash, CancellationToken ct = default);
    Task UpdateCodeAsync(OAuthCode code, CancellationToken ct = default);

    Task AddTokenAsync(OAuthToken token, CancellationToken ct = default);
    Task<OAuthToken?> GetTokenByHashAsync(string tokenHash, CancellationToken ct = default);
    Task UpdateTokenAsync(OAuthToken token, CancellationToken ct = default);
    Task RevokeSessionTokensAsync(string sessionId, DateTimeOffset at, CancellationToken ct = default);

    Task<ExternalLogin?> GetExternalLoginAsync(string provider, string subject, CancellationToken ct = default);
    Task AddExternalLoginAsync(ExternalLogin login, CancellationToken ct = default);

    /// <summary>Deletes expired challenges, codes and tokens (housekeeping).</summary>
    Task<int> PurgeExpiredAsync(DateTimeOffset now, CancellationToken ct = default);
}

public interface IWebhookRepository
{
    Task<IReadOnlyList<Webhook>> ListAsync(string siteId, CancellationToken ct = default);
    Task<Webhook?> GetAsync(string id, CancellationToken ct = default);
    Task AddAsync(Webhook hook, CancellationToken ct = default);
    Task UpdateAsync(Webhook hook, CancellationToken ct = default);
    Task DeleteAsync(string id, CancellationToken ct = default);
    Task AddDeliveryAsync(WebhookDelivery delivery, CancellationToken ct = default);
    Task<WebhookDelivery?> GetDeliveryAsync(string id, CancellationToken ct = default);
    Task UpdateDeliveryAsync(WebhookDelivery delivery, CancellationToken ct = default);
    Task<IReadOnlyList<WebhookDelivery>> ListDeliveriesAsync(string webhookId, int take = 20, CancellationToken ct = default);
    /// <summary>Pending deliveries due now, locked for this transaction (other workers skip them), oldest first.</summary>
    Task<IReadOnlyList<WebhookDelivery>> ClaimDueAsync(DateTimeOffset now, int max, CancellationToken ct = default);
}

public sealed record ReviewRunQuery(string? SiteId = null, ReviewOutcome? Outcome = null, bool? SpotCheckOpen = null, int Take = 50,
    string? ItemId = null, DateTimeOffset? Since = null);

/// <summary>Versioned review rules and standards, their dry runs, and drift alerts.</summary>
public interface IReviewConfigRepository
{
    Task AddAsync(ReviewConfig config, CancellationToken ct = default);
    Task UpdateAsync(ReviewConfig config, CancellationToken ct = default);
    Task<ReviewConfig?> GetAsync(string id, CancellationToken ct = default);
    Task<ReviewConfig?> GetActiveAsync(string siteId, ReviewConfigKind kind, CancellationToken ct = default);
    /// <summary>Newest first. Kind null: every kind.</summary>
    Task<IReadOnlyList<ReviewConfig>> ListAsync(string siteId, ReviewConfigKind? kind, int take = 50, CancellationToken ct = default);
    Task AddDryRunAsync(ReviewDryRun run, CancellationToken ct = default);
    Task<ReviewDryRun?> GetDryRunAsync(string id, CancellationToken ct = default);
    Task AddAlertAsync(ReviewAlert alert, CancellationToken ct = default);
    Task UpdateAlertAsync(ReviewAlert alert, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewAlert>> ListAlertsAsync(string siteId, bool openOnly, CancellationToken ct = default);
}

/// <summary>Agent review runs. One running run per version and hash at a time (claimed with <see cref="TryStartAsync"/>).</summary>
public interface IReviewRunRepository
{
    /// <summary>Inserts a running run unless one is already running for the same version and hash. Returns false if another worker has it.</summary>
    Task<bool> TryStartAsync(ReviewRun run, CancellationToken ct = default);
    Task UpdateAsync(ReviewRun run, CancellationToken ct = default);
    Task<ReviewRun?> GetAsync(string id, CancellationToken ct = default);
    Task<ReviewRun?> GetLatestAsync(string versionId, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewRun>> ListByVersionAsync(string versionId, CancellationToken ct = default);
    Task<IReadOnlyList<ReviewRun>> QueryAsync(ReviewRunQuery query, CancellationToken ct = default);
    /// <summary>Runs still marked running that started before <paramref name="before"/> (a worker died mid-review).</summary>
    Task<IReadOnlyList<ReviewRun>> ListStaleAsync(DateTimeOffset before, CancellationToken ct = default);
}
