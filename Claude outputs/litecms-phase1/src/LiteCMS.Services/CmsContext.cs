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
}

/// <summary>Everything a use case needs. Registered once; use cases are cheap to construct.</summary>
public sealed class CmsContext(IStore store, IClock clock, IPublisher publisher, ISearchService search, CmsOptions options)
{
    public IStore Store { get; } = store;
    public IClock Clock { get; } = clock;
    public IPublisher Publisher { get; } = publisher;
    public ISearchService Search { get; } = search;
    public CmsOptions Options { get; } = options;
    public PreviewSigner Preview { get; } = new(options);
}

/// <summary>Every write supports dry_run (validate and diff, write nothing) and an idempotency key.</summary>
public sealed record WriteOptions(bool DryRun = false, string? IdempotencyKey = null)
{
    public static readonly WriteOptions Default = new();
}

/// <summary>A one-line summary plus a diff, returned by every write.</summary>
public sealed record WriteResult<T>(string Summary, bool DryRun, T Data, IReadOnlyList<DiffEntry>? Diff = null);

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
    string? Title, string? SubmitNote, DateTimeOffset? PublishAt);

internal static class Shape
{
    public static string State(VersionState s) => JsonNamingPolicy.SnakeCaseLower.ConvertName(s.ToString());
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
        new(v.Id, v.VersionNo, State(v.State), v.Locale, v.CreatedBy, v.UpdatedAt, PageMeta.Parse(v.Meta).Title, v.SubmitNote, v.PublishAt);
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
