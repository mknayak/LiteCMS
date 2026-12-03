using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;
using LiteCMS.Schema;
using LiteCMS.Search;
using LiteCMS.Services.Review;
using LiteCMS.Workflow;

namespace LiteCMS.Services;

/// <summary>Turns a bearer token into a caller. Disabled users and revoked or expired keys are refused immediately.</summary>
/// <summary>
/// Turns a bearer token into a caller. Accepts OAuth access tokens (people, via MCP clients and Studio) and API keys:
/// service keys always (CI, Worker, delivery; one site, no publishing), personal keys only when the deployment allows them.
/// Everything is checked per request, so deactivation, revoked sessions and group changes apply at once.
/// A site whose settings say <c>{"auth": {"require": "passkey_or_sso"}}</c> ignores roles earned through weaker sign-ins.
/// </summary>
public sealed class Authenticator(IStore store, IClock clock, CmsOptions options, Auth.OAuthServer? oauth = null)
{
    public async Task<CallerContext> AuthenticateAsync(string? bearerToken, string? agent, CancellationToken ct = default)
    {
        var token = bearerToken?.Trim();
        if (string.IsNullOrEmpty(token))
            throw new CmsException(ErrorCode.Unauthenticated, "Sign in to use LiteCMS.", "Connect your MCP client again; it will open the sign-in page.");
        if (!ApiKeyTokens.TryParse(token, out var prefix, out var secret))
        {
            var valid = oauth is null ? null : await oauth.ValidateAccessTokenAsync(token, ct);
            if (valid is null)
                throw new CmsException(ErrorCode.Unauthenticated, "Your sign-in has expired or was revoked.", "Your MCP client should refresh or sign in again.");
            await using var s0 = await store.OpenAsync(ct);
            var g0 = await s0.Identity.ListGroupsForUserAsync(valid.User.Id, ct);
            var strict = await StrictSitesAsync(s0, ct);
            var method = valid.Session.Method;
            return CallerFactory.Build(valid.User, g0, agent, null, method, valid.Session.StepUpAt,
                siteAllowed: site => !strict.Contains(site) || MeetsStrict(method));
        }
        await using var s = await store.OpenAsync(ct);
        var key = await s.Identity.GetApiKeyByPrefixAsync(prefix, ct);
        var now = clock.UtcNow;
        if (key is null || !ApiKeyTokens.Verify(secret, key.SecretHash) || key.RevokedAt is not null || key.ExpiresAt <= now)
            throw new CmsException(ErrorCode.Unauthenticated, "API key is invalid, revoked or expired.", "Ask an Admin to issue a new key.");
        var service = key.Kind == ApiKeyKind.Service;
        if (!service && !options.AllowPersonalApiKeys)
            throw new CmsException(ErrorCode.Unauthenticated, "Personal API keys are turned off here.", "Remove the key from your MCP client and connect without one: it will open the sign-in page.");
        var user = await s.Identity.GetUserAsync(key.UserId, ct);
        if (user is null || !user.Active) throw new CmsException(ErrorCode.Unauthenticated, "This account is deactivated.");
        var groups = await s.Identity.ListGroupsForUserAsync(user.Id, ct);
        var strictSites = await StrictSitesAsync(s, ct);
        if (key.LastUsedAt is null || now - key.LastUsedAt > TimeSpan.FromMinutes(5))
        {
            key.LastUsedAt = now;
            await s.Identity.UpdateApiKeyAsync(key, ct);
            await s.CommitAsync(ct);
        }
        return CallerFactory.Build(user, groups, agent, key.SiteId, service ? "service_key" : "api_key", null,
            stepUpExempt: !service && options.PersonalKeysSkipStepUp, isServiceKey: service,
            siteAllowed: site => service || !strictSites.Contains(site));
    }

    /// <summary>passkey_or_sso sites accept passkeys and SSO, not email code + authenticator.</summary>
    public static bool MeetsStrict(string method) => method == "passkey" || method.StartsWith("sso:", StringComparison.Ordinal);

    private static async Task<HashSet<string>> StrictSitesAsync(IStoreSession s, CancellationToken ct)
    {
        var strict = new HashSet<string>();
        foreach (var site in await s.Sites.ListAsync(ct))
            if (Json.ParseObject(site.Settings)["auth"]?["require"]?.ToString() == "passkey_or_sso") strict.Add(site.Id);
        return strict;
    }
}

/// <summary>Drains the outbox: indexes every saved version for authoring search (drafts included).</summary>
public sealed class OutboxProcessor(IStore store, ISearchIndexer indexer)
{
    public async Task<int> ProcessBatchAsync(int max = 100, CancellationToken ct = default)
    {
        await using var s = await store.OpenAsync(ct);
        var messages = await s.Outbox.ClaimAsync(max, ct);
        if (messages.Count == 0) return 0;
        var versionIds = new HashSet<string>();
        var itemIds = new HashSet<string>();
        foreach (var m in messages)
        {
            var payload = JsonNode.Parse(m.Payload) as JsonObject;
            if (m.Kind is OutboxKinds.VersionSaved or OutboxKinds.VersionStateChanged && payload?["version_id"]?.ToString() is string vid) versionIds.Add(vid);
            if (m.Kind == OutboxKinds.ItemMoved && payload?["item_id"]?.ToString() is string iid) itemIds.Add(iid);
        }
        foreach (var vid in versionIds)
        {
            var v = await s.Versions.GetAsync(vid, ct);
            if (v is not null) await IndexVersionAsync(s, indexer, v, ct);
        }
        foreach (var iid in itemIds)
        {
            var item = await s.Items.GetAsync(iid, ct);
            if (item is null) continue;
            foreach (var it in (await s.Items.ListDescendantsAsync(item.SiteId, item.Path, ct)).Prepend(item))
                if (it.LatestVersionId is not null && await s.Versions.GetAsync(it.LatestVersionId, ct) is { } lv)
                    await IndexVersionAsync(s, indexer, lv, ct);
        }
        await s.Outbox.MarkProcessedAsync(messages.Select(m => m.Id), ct);
        await s.CommitAsync(ct);
        return messages.Count;
    }

    public static async Task IndexVersionAsync(IStoreSession s, ISearchIndexer indexer, ItemVersion v, CancellationToken ct)
    {
        var item = await s.Items.GetAsync(v.ItemId, ct);
        if (item is null) return;
        if (item.ArchivedAt is not null) { await indexer.RemoveItemAsync(item.Id, ct); return; }
        // Index the latest version; the live version stays indexed alongside it.
        var latest = item.LatestVersionId == v.Id ? v : item.LatestVersionId is null ? v : await s.Versions.GetAsync(item.LatestVersionId, ct) ?? v;
        JsonObject? schemaJson = null;
        string? schemaKey = null;
        if (item.SchemaId is not null && await s.Schemas.GetAsync(item.SchemaId, ct) is { } sc)
        {
            schemaKey = sc.Key;
            var sv = latest.SchemaVersionId is null ? null : await s.Schemas.GetVersionAsync(latest.SchemaVersionId, ct);
            schemaJson = sv is null ? null : Json.ParseObject(sv.Json);
        }
        var components = new Dictionary<string, JsonObject>();
        if (item.Kind == ItemKind.Page)
            foreach (var c in await s.Schemas.ListAsync(item.SiteId, SchemaKind.Component, ct))
                if (c.CurrentVersionId is not null && await s.Schemas.GetVersionAsync(c.CurrentVersionId, ct) is { } cv)
                    components[c.Key] = Json.ParseObject(cv.Json);
        var meta = PageMeta.Parse(latest.Meta);
        var chunks = Chunker.Build(item.Name, Json.ParseObject(latest.Fields), schemaJson, components, meta.Title, meta.Description);
        await indexer.IndexAsync(new IndexDocument(item.SiteId, item.Id, latest.Id, item.Kind, schemaKey, latest.State, latest.CreatedBy,
            item.LiveVersionId, item.Path, chunks), ct);
    }
}

/// <summary>Publishes approved versions whose publish_at is due and unpublishes those whose unpublish_at is due.</summary>
public sealed class ScheduledPublisher(CmsContext ctx)
{
    public async Task<int> RunDueAsync(CancellationToken ct = default)
    {
        var bySite = new Dictionary<string, HashSet<string>>();
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            var due = await s.Versions.ListScheduledDueAsync(ctx.Clock.UtcNow, ct);
            if (due.Count == 0) return 0;
            foreach (var v in due)
            {
                var item = await s.Items.GetAsync(v.ItemId, ct);
                if (item is null) continue;
                var actor = new CallerContext { UserId = v.ApprovedBy ?? "system", Agent = "scheduler", AuthMethod = "system", StepUpExempt = true };
                if (v.State == VersionState.Approved)
                    await PublishFlow.MakeLiveAsync(ctx, s, actor, item, v, WorkflowAction.Publish, "scheduled publish", ct);
                else if (v.State == VersionState.Published && item.LiveVersionId == v.Id)
                {
                    var evt = VersionWorkflow.Apply(v, WorkflowAction.Unpublish, actor.UserId, actor.Agent, "scheduled unpublish", ctx.Clock.UtcNow);
                    v.UnpublishAt = null;
                    await s.Versions.UpdateAsync(v, ct);
                    await s.Versions.AddEventAsync(evt, ct);
                    item.LiveVersionId = null;
                    await s.Items.UpdateAsync(item, ct);
                }
                else continue;
                if (!bySite.TryGetValue(item.SiteId, out var set)) bySite[item.SiteId] = set = [];
                set.Add(item.Id);
                await s.Audit.AddAsync(new AuditEntry { At = ctx.Clock.UtcNow, UserId = actor.UserId, Agent = "scheduler", Action = "scheduled_publish", SiteId = item.SiteId, ItemId = item.Id, VersionId = v.Id, Summary = $"Scheduled change applied to {item.Path}." }, ct);
            }
            await s.CommitAsync(ct);
        }
        foreach (var (siteId, items) in bySite)
            await ctx.Publisher.PublishAsync(new PublishRequest(siteId, items, false, "scheduler"), ct);
        return bySite.Sum(b => b.Value.Count);
    }
}
