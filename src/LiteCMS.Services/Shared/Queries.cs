using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Schema;
using LiteCMS.Search;
using LiteCMS.Services.Authoring;

namespace LiteCMS.Services.Shared;

public sealed record SiteRoles(string Site, string Name, IReadOnlyList<string> Roles);
public sealed record WhoAmIResult(string UserId, string Email, string Name, string? Agent, IReadOnlyList<string> GlobalRoles, IReadOnlyList<SiteRoles> Sites);

public sealed class WhoAmI(CmsContext ctx)
{
    public async Task<WhoAmIResult> ExecuteAsync(CallerContext caller, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var sites = new List<SiteRoles>();
        foreach (var site in await s.Sites.ListAsync(ct))
        {
            var roles = caller.RolesFor(site.Id);
            if (roles.Count > 0) sites.Add(new SiteRoles(site.Key, site.Name, roles.Select(r => r.ToString().ToLowerInvariant()).Order().ToList()));
        }
        return new WhoAmIResult(caller.UserId, caller.Email, caller.Name, caller.Agent,
            caller.GlobalRoles.Select(r => r.ToString().ToLowerInvariant()).Order().ToList(), sites);
    }
}

public sealed record SiteInfo(string Key, string Name, string[] Domains, string[] Locales, string DefaultLocale, IReadOnlyList<string> Roles,
    string SignIn, int SiteSchemas, int ExtendedSchemas);

/// <summary>list_sites: the sites you can work on, with locales, your roles and how many schemas each defines or extends.</summary>
public sealed class ListSites(CmsContext ctx)
{
    public async Task<IReadOnlyList<SiteInfo>> ExecuteAsync(CallerContext caller, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var result = new List<SiteInfo>();
        foreach (var site in await s.Sites.ListAsync(ct))
        {
            var roles = caller.RolesFor(site.Id);
            if (roles.Count == 0) continue;
            var own = (await s.Schemas.ListAsync(site.Id, null, ct)).Where(x => x.SiteId == site.Id).ToList();
            var extended = 0;
            foreach (var sc in own)
                if (sc.CurrentVersionId is not null && await s.Schemas.GetVersionAsync(sc.CurrentVersionId, ct) is { } v && SchemaExtension.BaseKey(Json.ParseObject(v.Json)) is not null)
                    extended++;
            var policy = Json.ParseObject(site.Settings)["auth"]?["require"]?.ToString() == "passkey_or_sso" ? "passkey or SSO" : "any";
            result.Add(new SiteInfo(site.Key, site.Name, site.Domains, site.Locales, site.DefaultLocale,
                roles.Select(r => r.ToString().ToLowerInvariant()).Order().ToList(), policy, own.Count, extended));
        }
        return result;
    }
}

public sealed record TreeNode(ItemSummary Item, int ChildCount, IReadOnlyList<TreeNode>? Children);

/// <summary>browse_hierarchy: lists the tree under a path with each node's state.</summary>
public sealed class BrowseHierarchy(CmsContext ctx)
{
    public async Task<TreeNode> ExecuteAsync(CallerContext caller, string site, string path = Paths.WebRoot, int depth = 1, int skip = 0, int take = 50, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadDrafts, ct);
        var root = await Load.ItemAsync(s, caller, path == "/" ? Paths.WebRoot : path, Permission.ReadDrafts, ct, st.Key);
        return await NodeAsync(s, st, root, Math.Clamp(depth, 0, 4), skip, Math.Clamp(take, 1, 200), ct);
    }

    private async Task<TreeNode> NodeAsync(IStoreSession s, Site site, Item item, int depth, int skip, int take, CancellationToken ct)
    {
        var children = await s.Items.ListChildrenAsync(site.Id, item.Id, depth > 0 ? skip : 0, depth > 0 ? take : 201, ct);
        List<TreeNode>? list = null;
        if (depth > 0)
        {
            list = [];
            foreach (var c in children) list.Add(await NodeAsync(s, site, c, depth - 1, 0, take, ct));
        }
        return new TreeNode(await Shape.ItemAsync(s, item, ct, site), children.Count, list);
    }
}

public sealed record SearchContentInput(string Query, string? Site = null, string? Schema = null, string? State = null, string? Path = null,
    string? Kind = null, string Mode = "auto", int Take = 10);
public sealed record SearchResultHit(string ItemId, string Site, string Kind, string? Schema, string State, string Path, string? Url, string JsonPath,
    string Title, string Snippet, double Score, bool CanEdit, bool CanReuse, IReadOnlyList<string> UsedOn);

/// <summary>search_content: permission-filtered search; hits point at the exact field (JSON path) and say whether you may edit or reuse.</summary>
public sealed class SearchContent(CmsContext ctx)
{
    public async Task<IReadOnlyList<SearchResultHit>> ExecuteAsync(CallerContext caller, SearchContentInput input, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var scope = await Scopes.ForAsync(s, caller, ct);
        if (input.Site is not null)
        {
            var site = await Load.SiteAsync(s, input.Site, ct);
            scope = scope with
            {
                SiteIds = scope.SiteIds.Where(x => x == site.Id).ToList(),
                AllDraftSiteIds = scope.AllDraftSiteIds.Where(x => x == site.Id).ToList(),
                OwnDraftSiteIds = scope.OwnDraftSiteIds.Where(x => x == site.Id).ToList(),
            };
        }
        var mode = Enum.TryParse<SearchMode>(input.Mode, true, out var m) ? m : SearchMode.Auto;
        VersionState? state = input.State is null ? null : Enum.Parse<VersionState>(input.State.Replace("_", ""), true);
        ItemKind? kind = input.Kind is null ? null : Enum.Parse<ItemKind>(input.Kind, true);
        var path = input.Path is null ? null : input.Path.StartsWith(Paths.WebRoot) || input.Path.StartsWith(Paths.DataRoot) ? input.Path : Paths.UrlToTreePath(input.Path);
        var hits = await ctx.Search.SearchAsync(scope, new SearchQuery(input.Query, input.Schema, state, path, kind, mode, Math.Clamp(input.Take, 1, 50)), ct);

        var siteKeys = (await s.Sites.ListAsync(ct)).ToDictionary(x => x.Id, x => x.Key);
        var result = new List<SearchResultHit>();
        foreach (var h in hits)
        {
            var usedOn = new List<string>();
            if (h.Kind is ItemKind.Content or ItemKind.Media)
            {
                var referrers = await s.References.ListLiveReferrersAsync([h.ItemId], ct);
                foreach (var it in await s.Items.GetManyAsync(referrers.Take(5), ct)) usedOn.Add(Paths.TreePathToUrl(it.Path) ?? it.Path);
            }
            var canEdit = caller.Has(h.SiteId, Permission.EditContent);
            result.Add(new SearchResultHit(h.ItemId, siteKeys.GetValueOrDefault(h.SiteId, h.SiteId), Shape.Kind(h.Kind), h.SchemaKey, Shape.State(h.State),
                h.Path, Paths.TreePathToUrl(h.Path), h.JsonPath, h.Title, h.Snippet, Math.Round(h.Score, 3), canEdit,
                h.Kind is ItemKind.Content or ItemKind.Media && caller.Has(h.SiteId, Permission.ReadDrafts), usedOn));
        }
        return result;
    }
}

public sealed record ItemDetail(ItemSummary Item, VersionSummary? Latest, VersionSummary? Live, IReadOnlyList<VersionSummary> Versions,
    JsonObject? Fields, JsonObject? Meta, JsonObject? Schema);

/// <summary>get_item: an item or page with its current and live versions. Full fields only when include_fields is set.</summary>
public sealed class GetItem(CmsContext ctx)
{
    public async Task<ItemDetail> ExecuteAsync(CallerContext caller, string item, string? site = null, bool includeFields = false, bool live = false, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var it = await Load.ItemAsync(s, caller, item, Permission.ReadDrafts, ct, site);
        var versions = await s.Versions.ListByItemAsync(it.Id, ct);
        var latest = versions.FirstOrDefault(v => v.Id == it.LatestVersionId);
        var liveV = versions.FirstOrDefault(v => v.Id == it.LiveVersionId);
        var shown = live ? liveV : latest;
        JsonObject? outline = null;
        if (includeFields && it.SchemaId is not null)
            outline = (await new ContentWriter(ctx, s).SchemaAsync(it.SchemaId, ct)).Doc.Outline();
        return new ItemDetail(await Shape.ItemAsync(s, it, ct, latest: latest), latest is null ? null : Shape.Version(latest), liveV is null ? null : Shape.Version(liveV),
            versions.Take(20).Select(Shape.Version).ToList(),
            includeFields && shown is not null ? Json.ParseObject(shown.Fields) : null,
            includeFields && shown is not null ? Json.ParseObject(shown.Meta) : null,
            outline);
    }
}

public sealed record SchemaInfo(string Id, string Key, string Name, string Kind, string Status, string? Scope, int? Version, JsonObject? Outline, JsonObject? Json,
    string? Extends = null);

public sealed class ListSchemas(CmsContext ctx)
{
    public async Task<IReadOnlyList<SchemaInfo>> ExecuteAsync(CallerContext caller, string site, string? kind = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadPublished, ct);
        SchemaKind? k = kind is null ? null : Enum.Parse<SchemaKind>(kind, true);
        var list = new List<SchemaInfo>();
        foreach (var sc in await s.Schemas.ListAsync(st.Id, k, ct))
        {
            var v = sc.CurrentVersionId is null ? null : await s.Schemas.GetVersionAsync(sc.CurrentVersionId, ct);
            list.Add(new SchemaInfo(sc.Id, sc.Key, sc.Name, sc.Kind.ToString().ToLowerInvariant(), sc.Status.ToString().ToLowerInvariant(),
                sc.SiteId is null ? "global" : "site", v?.VersionNo, null, null, v is null ? null : SchemaExtension.BaseKey(Json.ParseObject(v.Json))));
        }
        return list;
    }
}

public sealed class GetSchema(CmsContext ctx)
{
    public async Task<SchemaInfo> ExecuteAsync(CallerContext caller, string site, string key, bool includeJson = false, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadPublished, ct);
        var sc = await s.Schemas.GetByKeyAsync(st.Id, key, ct) ?? throw CmsException.NotFound("Schema", key, "list_schemas shows what is available.");
        var v = sc.CurrentVersionId is null ? await s.Schemas.GetLatestVersionAsync(sc.Id, ct) : await s.Schemas.GetVersionAsync(sc.CurrentVersionId, ct);
        var doc = v is null ? null : SchemaDocument.Parse(v.Json);
        return new SchemaInfo(sc.Id, sc.Key, sc.Name, sc.Kind.ToString().ToLowerInvariant(), sc.Status.ToString().ToLowerInvariant(),
            sc.SiteId is null ? "global" : "site", v?.VersionNo, doc?.Outline(), includeJson && v is not null ? Json.ParseObject(v.Json) : null,
            v is null ? null : SchemaExtension.BaseKey(Json.ParseObject(v.Json)));
    }
}

public sealed record ComponentInfo(string Key, string Name, string Status, JsonObject Outline, IReadOnlyList<string> AllowedIn);

/// <summary>search_components: finds registered components and which page-schema zones allow them (instead of listing hundreds).</summary>
public sealed class SearchComponents(CmsContext ctx)
{
    public async Task<IReadOnlyList<ComponentInfo>> ExecuteAsync(CallerContext caller, string site, string? query = null, string? pageSchema = null, string? zone = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadPublished, ct);
        var writer = new ContentWriter(ctx, s);
        var allowedIn = new Dictionary<string, List<string>>();
        foreach (var ps in (await s.Schemas.ListAsync(st.Id, SchemaKind.Page, ct)).Where(p => p.CurrentVersionId is not null))
        {
            if (pageSchema is not null && ps.Key != pageSchema) continue;
            var doc = (await writer.SchemaAsync(ps.Id, ct)).Doc;
            foreach (var z in doc.Zones.Values)
            {
                if (zone is not null && z.Name != zone) continue;
                foreach (var a in z.Allow)
                {
                    if (!allowedIn.TryGetValue(a, out var l)) allowedIn[a] = l = [];
                    l.Add($"{ps.Key}.{z.Name}");
                }
            }
        }
        var result = new List<ComponentInfo>();
        foreach (var (key, comp) in await writer.ComponentsAsync(st.Id, ct))
        {
            if (query is not null && !key.Contains(query, StringComparison.OrdinalIgnoreCase) && !comp.Schema.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var where = allowedIn.GetValueOrDefault(key) ?? [];
            if ((pageSchema is not null || zone is not null) && where.Count == 0) continue;
            result.Add(new ComponentInfo(key, comp.Schema.Name, comp.Schema.Status.ToString().ToLowerInvariant(), comp.Doc.Outline(), where));
        }
        return result.Take(25).ToList();
    }
}

public sealed record Usage(string ItemId, string Path, string? Url, string Name, string VersionId, string State, string JsonPath, string RefKind, bool Live);

/// <summary>where_used: pages and items that reference an item (one query on the reference table).</summary>
public sealed class WhereUsed(CmsContext ctx)
{
    public async Task<IReadOnlyList<Usage>> ExecuteAsync(CallerContext caller, string item, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var it = await Load.ItemAsync(s, caller, item, Permission.ReadDrafts, ct, site);
        var refs = await s.References.ListToItemAsync(it.Id, ct);
        var items = (await s.Items.GetManyAsync(refs.Select(r => r.FromItemId), ct)).ToDictionary(i => i.Id);
        var versions = (await s.Versions.GetManyAsync(refs.Select(r => r.FromVersionId), ct)).ToDictionary(v => v.Id);
        return refs.Where(r => items.ContainsKey(r.FromItemId) && versions.ContainsKey(r.FromVersionId))
            .Select(r =>
            {
                var from = items[r.FromItemId];
                var v = versions[r.FromVersionId];
                return new Usage(from.Id, from.Path, Paths.TreePathToUrl(from.Path), from.Name, v.Id, Shape.State(v.State), r.JsonPath,
                    r.Kind.ToString().ToLowerInvariant(), from.LiveVersionId == v.Id);
            })
            .Where(u => u.State != "archived" || u.Live)
            .OrderByDescending(u => u.Live).ThenBy(u => u.Path).ToList();
    }
}

public sealed record VersionDiff(string From, string To, IReadOnlyList<DiffEntry> Changes);

public sealed class DiffVersions(CmsContext ctx)
{
    public async Task<VersionDiff> ExecuteAsync(CallerContext caller, string fromVersion, string toVersion, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var a = await Load.VersionAsync(s, caller, fromVersion, Permission.ReadDrafts, ct);
        var b = await Load.VersionAsync(s, caller, toVersion, Permission.ReadDrafts, ct);
        if (a.ItemId != b.ItemId) throw CmsException.Invalid("Both versions must belong to the same item.");
        JsonObject Snap(ItemVersion v) => new() { ["fields"] = Json.ParseObject(v.Fields), ["meta"] = Json.ParseObject(v.Meta) };
        return new VersionDiff(a.Id, b.Id, JsonDiff.Compute(Snap(a), Snap(b)));
    }
}

public sealed class GetActivity(CmsContext ctx)
{
    public async Task<IReadOnlyList<AuditEntry>> ExecuteAsync(CallerContext caller, int take = 30, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        return await s.Audit.QueryAsync(new AuditQuery(UserId: caller.UserId, Take: Math.Clamp(take, 1, 200)), ct);
    }
}

public sealed record FindSimilarInput(string? Text = null, string? Item = null, string? Site = null, string? Schema = null, int Take = 5);
public sealed record SimilarResult(string ItemId, string? Url, string Path, string Title, string? Schema, string State, double Similarity, string Method, bool CanEdit, bool CanReuse);

/// <summary>find_similar: near-duplicates of a text or of an existing item, to reuse before creating something new.</summary>
public sealed class FindSimilar(CmsContext ctx)
{
    public async Task<IReadOnlyList<SimilarResult>> ExecuteAsync(CallerContext caller, FindSimilarInput input, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        string text;
        string? exclude = null;
        string? schema = input.Schema;
        string? siteId = input.Site is null ? null : (await Load.SiteAsync(s, caller, input.Site, Permission.ReadDrafts, ct)).Id;
        if (input.Item is not null)
        {
            var item = await Load.ItemAsync(s, caller, input.Item, Permission.ReadDrafts, ct, input.Site);
            var v = item.LatestVersionId is null ? null : await s.Versions.GetAsync(item.LatestVersionId, ct);
            text = DraftChecks.DuplicateProbe(item, PageMeta.Parse(v?.Meta ?? "{}"), Json.ParseObject(v?.Fields));
            exclude = item.Id;
            siteId ??= item.SiteId;
            schema ??= item.SchemaId is null ? null : (await s.Schemas.GetAsync(item.SchemaId, ct))?.Key;
        }
        else text = input.Text ?? throw CmsException.Invalid("Pass text or item.");
        var scope = await Scopes.ForAsync(s, caller, ct);
        if (siteId is not null) scope = scope with { SiteIds = scope.SiteIds.Where(x => x == siteId).ToList() };
        var hits = await ctx.Similar.FindSimilarAsync(scope, new SimilarQuery(text, schema, null, exclude, Math.Clamp(input.Take, 1, 20)), ct);
        return hits.Select(h => new SimilarResult(h.Hit.ItemId, Paths.TreePathToUrl(h.Hit.Path), h.Hit.Path, h.Hit.Title, h.Hit.SchemaKey,
            Shape.State(h.Hit.State), h.Similarity, h.Method, caller.Has(h.Hit.SiteId, Permission.EditContent),
            h.Hit.Kind is ItemKind.Content or ItemKind.Media)).ToList();
    }
}
