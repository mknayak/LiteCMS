using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;
using LiteCMS.Search;

namespace LiteCMS.Services;

public sealed class CmsOptions
{
    /// <summary>Base URL of the MCP/authoring host, used for signed preview links.</summary>
    public string AuthoringBaseUrl { get; set; } = "http://localhost:5080";
    /// <summary>HMAC key for preview links. Set from configuration/secret store in production.</summary>
    public string PreviewSigningKey { get; set; } = "dev-only-change-me";
    public TimeSpan PreviewLifetime { get; set; } = TimeSpan.FromMinutes(30);
    /// <summary>Items referenced by more than this many live pages are treated as widely shared.</summary>
    public int WidelySharedThreshold { get; set; } = 100;
    /// <summary>Similarity at or above which the duplicates check warns (0..1). Embeddings: 0.87; trigram fallback: 0.6.</summary>
    public double DuplicateThreshold { get; set; } = 0.87;
    public double DuplicateThresholdTrigram { get; set; } = 0.6;
    /// <summary>Publish, rollback, emergency unpublish and admin tools need a passkey/TOTP check this recent.</summary>
    public TimeSpan StepUpWindow { get; set; } = TimeSpan.FromMinutes(15);
    /// <summary>Where people confirm with a passkey or authenticator code (shown in StepUpRequired errors).</summary>
    /// <summary>Personal API keys (lcms_…) for MCP clients. Off by default: people sign in with OAuth. Turn on for local development.</summary>
    public bool AllowPersonalApiKeys { get; set; }
    /// <summary>Development only: personal keys skip step-up (they have no interactive session to confirm).</summary>
    public bool PersonalKeysSkipStepUp { get; set; }
    /// <summary>Service keys (CI, Worker, delivery) are bound to one site and live at most this long.</summary>
    public int ServiceKeyMaxDays { get; set; } = 90;
    /// <summary>Development: allow http webhooks to localhost.</summary>
    public bool AllowLocalWebhooks { get; set; }
    public string StepUpUrl => AuthoringBaseUrl.TrimEnd('/') + "/step-up";
    /// <summary>Agent review applies to sites whose settings don't say (settings.review.enabled wins). Off by default.</summary>
    public bool ReviewEnabledByDefault { get; set; }
    /// <summary>A model call that takes longer fails closed: the draft goes to an Approver.</summary>
    public TimeSpan ReviewModelTimeout { get; set; } = TimeSpan.FromSeconds(90);
    /// <summary>A run still marked running after this long is treated as abandoned and retried.</summary>
    public TimeSpan ReviewStaleAfter { get; set; } = TimeSpan.FromMinutes(10);
    /// <summary>Wait this long after a failed run before trying again.</summary>
    public TimeSpan ReviewRetryBackoff { get; set; } = TimeSpan.FromMinutes(2);
    /// <summary>After this many failed runs of the same content, a person takes over.</summary>
    public int ReviewMaxAttempts { get; set; } = 3;
    /// <summary>
    /// Deployment guardrails and defaults for agent review (appsettings LiteCMS:Review:Guardrails). Sites configure inside these
    /// through versioned review configs; nothing a site Admin proposes can go past them.
    /// </summary>
    public LiteCMS.Workflow.ReviewGuardrails ReviewGuardrails { get; set; } = new();
}

/// <summary>Sign-in administration used by manage_users. Implemented by the auth Enrolment service.</summary>
public interface IInviteSender
{
    /// <summary>Emails a one-time enrolment link (passkey or authenticator app, then recovery codes).</summary>
    Task SendInviteAsync(string userId, string? invitedBy, CancellationToken ct = default);
    /// <summary>Removes every sign-in factor, ends all sessions, emails the user and sends a fresh invite. Audited and flagged.</summary>
    Task ResetAsync(CallerContext admin, string email, string reason, CancellationToken ct = default);
}

/// <summary>Used where no auth services are configured (tests, tools). Invites are skipped; resets are refused.</summary>
public sealed class NoInviteSender : IInviteSender
{
    public Task SendInviteAsync(string userId, string? invitedBy, CancellationToken ct = default) => Task.CompletedTask;
    public Task ResetAsync(CallerContext admin, string email, string reason, CancellationToken ct = default) =>
        throw new CmsException(ErrorCode.Conflict, "Sign-in reset isn't available on this host.", "Run it on the MCP host, which has email configured.");
}

/// <summary>Everything a use case needs. Registered once; use cases are cheap to construct.</summary>
public sealed class CmsContext(IStore store, IClock clock, IPublisher publisher, ISearchService search, ISimilaritySearch similar, CmsOptions options)
{
    public IStore Store { get; } = store;
    public IClock Clock { get; } = clock;
    /// <summary>The compiler, wrapped so every successful publish notifies subscribed webhooks.</summary>
    public IPublisher Publisher { get; } = publisher is Webhooks.WebhookPublisher ? publisher : new Webhooks.WebhookPublisher(publisher, store, clock);
    public ISearchService Search { get; } = search;
    /// <summary>Near-duplicate lookup: embeddings when available, trigram otherwise.</summary>
    public ISimilaritySearch Similar { get; } = similar;
    public CmsOptions Options { get; } = options;
    public PreviewSigner Preview { get; } = new(options);
    /// <summary>Set by the host once the auth services exist (they depend on the same store).</summary>
    public IInviteSender Invites { get; set; } = new NoInviteSender();
    /// <summary>Encrypts recoverable secrets (webhook signing keys). Hosts set ASP.NET Data Protection; the default only suits tests.</summary>
    public Auth.ISecretProtector Secrets { get; set; } = new Auth.PlainSecretProtector();
    /// <summary>Scores intent, brand and policy for agent review. Hosts set the Anthropic model when a key is configured; otherwise review fails closed to an Approver.</summary>
    public Review.IReviewModel ReviewModel { get; set; } = new Review.UnavailableReviewModel();

    /// <summary>The agent review settings that apply to a site.</summary>
    public LiteCMS.Workflow.ReviewPolicy ReviewPolicyFor(Site site) =>
        LiteCMS.Workflow.ReviewPolicy.FromSettings(site.Settings, Options.ReviewEnabledByDefault, Options.ReviewGuardrails);

    public void RequireStepUp(CallerContext caller, string action) => caller.RequireStepUp(Clock.UtcNow, Options.StepUpWindow, Options.StepUpUrl, action);
}

/// <summary>Every write supports dry_run (validate and diff, write nothing) and an idempotency key.</summary>
public sealed record WriteOptions(bool DryRun = false, string? IdempotencyKey = null)
{
    public static readonly WriteOptions Default = new();
}

/// <summary>A one-line summary plus a diff, returned by every write.</summary>
public sealed record WriteResult<T>(string Summary, bool DryRun, T Data, IReadOnlyList<DiffEntry>? Diff = null);

internal static class Events
{
    public static System.Text.Json.Nodes.JsonObject VersionEvent(Item item, ItemVersion version, string? reason = null) => new()
    {
        ["item_id"] = item.Id, ["path"] = item.Path, ["url"] = Paths.TreePathToUrl(item.Path), ["version_id"] = version.Id,
        ["version"] = version.VersionNo, ["state"] = version.State.ToString().ToLowerInvariant(), ["reason"] = reason,
    };
}

internal static class Audit
{
    public static Task WriteAsync(IStoreSession s, CmsContext ctx, CallerContext caller, string action, string summary,
        string? siteId = null, string? itemId = null, string? versionId = null, IReadOnlyList<DiffEntry>? diff = null,
        bool flagged = false, CancellationToken ct = default) =>
        s.Audit.AddAsync(new AuditEntry
        {
            At = ctx.Clock.UtcNow, UserId = caller.UserId, Agent = caller.Agent, Action = action, SiteId = siteId,
            ItemId = itemId, VersionId = versionId, Summary = summary, Flagged = flagged,
            Diff = diff is null || diff.Count == 0 ? null : JsonSerializer.Serialize(diff.Take(50), Json.Options),
        }, ct);
}

/// <summary>Loading helpers that turn "not found" and "no access" into fixable errors.</summary>
internal static class Load
{
    /// <summary>An item by tree path (/web/…, /data/…) or URL (/about); null when there is none.</summary>
    public static async Task<Item?> ItemByPathOrNullAsync(IStoreSession s, string siteId, string reference, CancellationToken ct)
    {
        if (!reference.StartsWith('/')) return null;
        var isTree = reference.StartsWith(Paths.WebRoot + "/", StringComparison.Ordinal) || reference.StartsWith(Paths.DataRoot + "/", StringComparison.Ordinal);
        try { return await s.Items.GetByPathAsync(siteId, isTree ? reference : Paths.UrlToTreePath(reference), ct); }
        catch (CmsException) { return null; }
    }

    public static async Task<Site> SiteAsync(IStoreSession s, string siteKeyOrId, CancellationToken ct)
    {
        var site = siteKeyOrId.StartsWith("site_", StringComparison.Ordinal)
            ? await s.Sites.GetAsync(siteKeyOrId, ct)
            : await s.Sites.GetByKeyAsync(siteKeyOrId, ct);
        if (site is null)
        {
            var keys = (await s.Sites.ListAsync(ct)).Select(x => x.Key);
            throw CmsException.NotFound("Site", siteKeyOrId, $"Known sites: {string.Join(", ", keys)}.");
        }
        return site;
    }

    public static async Task<Site> SiteAsync(IStoreSession s, CallerContext caller, string siteKeyOrId, Permission p, CancellationToken ct)
    {
        var site = await SiteAsync(s, siteKeyOrId, ct);
        caller.Require(site.Id, p);
        return site;
    }

    /// <summary>Accepts an item id, a tree path (/web/..., /data/...) or a page URL.</summary>
    public static async Task<Item> ItemAsync(IStoreSession s, CallerContext caller, string idOrPath, Permission p, CancellationToken ct, string? siteKey = null)
    {
        Item? item;
        if (idOrPath.StartsWith("itm_", StringComparison.Ordinal)) item = await s.Items.GetAsync(idOrPath, ct);
        else
        {
            if (siteKey is null) throw CmsException.Invalid("A site is needed to look up an item by path or URL.", "Pass site as well, or use the item id.");
            var site = await SiteAsync(s, siteKey, ct);
            var isTreePath = idOrPath is Paths.WebRoot or Paths.DataRoot
                             || idOrPath.StartsWith(Paths.WebRoot + "/", StringComparison.Ordinal)
                             || idOrPath.StartsWith(Paths.DataRoot + "/", StringComparison.Ordinal);
            var path = isTreePath ? idOrPath : Paths.UrlToTreePath(idOrPath);
            item = await s.Items.GetByPathAsync(site.Id, path, ct);
        }
        if (item is null) throw CmsException.NotFound("Item", idOrPath, "Use search_content or browse_hierarchy to find it.");
        caller.Require(item.SiteId, p);
        return item;
    }

    public static async Task<ItemVersion> VersionAsync(IStoreSession s, CallerContext caller, string versionId, Permission p, CancellationToken ct)
    {
        var v = await s.Versions.GetAsync(versionId, ct) ?? throw CmsException.NotFound("Version", versionId);
        caller.Require(v.SiteId, p);
        return v;
    }

    /// <summary>Resolves an item id or version id to the version a workflow action applies to.</summary>
    public static async Task<(Item Item, ItemVersion Version)> TargetAsync(IStoreSession s, CallerContext caller, string id, Permission p,
        Func<Item, string?> pickVersion, CancellationToken ct, string? siteKey = null)
    {
        if (id.StartsWith("ver_", StringComparison.Ordinal))
        {
            var v = await VersionAsync(s, caller, id, p, ct);
            var it = await s.Items.GetAsync(v.ItemId, ct) ?? throw CmsException.NotFound("Item", v.ItemId);
            return (it, v);
        }
        var item = await ItemAsync(s, caller, id, p, ct, siteKey);
        var vid = pickVersion(item) ?? throw CmsException.Conflict("This item has no version for that action.");
        var version = await s.Versions.GetAsync(vid, ct) ?? throw CmsException.NotFound("Version", vid);
        return (item, version);
    }
}

/// <summary>Shapes returned to MCP clients: ids and summaries by default, full bodies only on request.</summary>
public sealed record ItemSummary(
    string Id, string Site, string Kind, string Path, string? Url, string Name, string? Schema,
    string? LatestVersionId, string? LatestState, string? LiveVersionId, bool Archived);

public sealed record VersionSummary(
    string Id, int VersionNo, string State, string Locale, string CreatedBy, DateTimeOffset UpdatedAt,
    string? Title, string? SubmitNote, DateTimeOffset? PublishAt, string? StateLabel = null);

internal static class Shape
{
    public static string State(VersionState s) => JsonNamingPolicy.SnakeCaseLower.ConvertName(s.ToString());
    public static string Enum<T>(T value) where T : struct, System.Enum => JsonNamingPolicy.SnakeCaseLower.ConvertName(value.ToString());
    /// <summary>How people see the state, e.g. "Returned (by AI Agent)".</summary>
    public static string StateLabel(VersionState s) => s switch
    {
        VersionState.Draft => "Draft",
        VersionState.InReview => "In AI review",
        VersionState.Returned => "Returned (by AI Agent)",
        VersionState.PendingApproval => "Awaiting approval",
        VersionState.Approved => "Approved",
        VersionState.Published => "Live",
        _ => "Archived",
    };
    public static string Kind(ItemKind k) => k.ToString().ToLowerInvariant();
    public static string JobStatus(PublishJobStatus st) => st.ToString().ToLowerInvariant();

    public static async Task<ItemSummary> ItemAsync(IStoreSession s, Item i, CancellationToken ct, Site? site = null, ItemVersion? latest = null)
    {
        site ??= await s.Sites.GetAsync(i.SiteId, ct);
        latest ??= i.LatestVersionId is null ? null : await s.Versions.GetAsync(i.LatestVersionId, ct);
        var schema = i.SchemaId is null ? null : (await s.Schemas.GetAsync(i.SchemaId, ct))?.Key;
        return new ItemSummary(i.Id, site?.Key ?? i.SiteId, Kind(i.Kind), i.Path, Paths.TreePathToUrl(i.Path), i.Name, schema,
            latest?.Id, latest is null ? null : State(latest.State), i.LiveVersionId, i.ArchivedAt is not null);
    }

    public static VersionSummary Version(ItemVersion v) =>
        new(v.Id, v.VersionNo, State(v.State), v.Locale, v.CreatedBy, v.UpdatedAt, PageMeta.Parse(v.Meta).Title, v.SubmitNote, v.PublishAt, StateLabel(v.State));
}

internal static class JsonMerge
{
    /// <summary>RFC 7386 JSON Merge Patch: objects merge, null deletes, everything else replaces.</summary>
    public static JsonObject Apply(JsonObject target, JsonObject patch)
    {
        foreach (var (k, v) in patch)
        {
            if (v is null) target.Remove(k);
            else if (v is JsonObject po && target[k] is JsonObject to) Apply(to, po);
            else target[k] = v.DeepClone();
        }
        return target;
    }
}
