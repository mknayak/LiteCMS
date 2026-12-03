using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;

namespace LiteCMS.Services.Authoring;

public sealed record ProposePageInput(string Site, string? Url = null, string? Title = null, string? Description = null, string? Schema = null);

public sealed record SchemaOption(string Key, string Name, string Kind, JsonObject Outline);

public sealed record PageProposal(
    string? Url,
    IReadOnlyList<string> UrlProblems,
    bool UrlAvailable,
    IReadOnlyList<string> Alternatives,
    string? ParentPath,
    bool ParentExists,
    string? NearestExistingParent,
    string? Title,
    string? Description,
    IReadOnlyList<string> MetaWarnings,
    IReadOnlyList<SchemaOption> Schemas,
    string? SuggestedSchema);

/// <summary>propose_page: from a brief, proposes URL, parent, schema and starting zones. Writes nothing.</summary>
public sealed class ProposePage(CmsContext ctx)
{
    public async Task<PageProposal> ExecuteAsync(CallerContext caller, ProposePageInput input, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.EditContent, ct);

        var url = input.Url is not null ? Paths.NormalizeUrl(input.Url)
                : input.Title is not null ? "/" + Paths.Slugify(input.Title) : null;
        List<string> problems = url is null ? ["No URL yet: pass url, or a title to derive one from."] : Paths.ValidateUrl(url).ToList();
        var available = false;
        IReadOnlyList<string> alternatives = [];
        string? parentPath = null, nearest = null;
        var parentExists = false;
        if (url is not null && problems.Count == 0)
        {
            available = await UrlRules.IsFreeAsync(s, site, url, ct);
            if (!available) alternatives = await UrlRules.AlternativesAsync(s, site, url, ctx.Clock, ct);
            var tree = Paths.UrlToTreePath(url);
            parentPath = Paths.Parent(tree);
            var parent = await s.Items.GetByPathAsync(site.Id, parentPath, ct);
            parentExists = parent is not null && parent.ArchivedAt is null && parent.Kind is ItemKind.Folder or ItemKind.Page;
            if (!parentExists) nearest = await UrlRules.NearestExistingAsync(s, site, parentPath, ct);
            if (!parentExists) problems.Add($"Parent {Paths.TreePathToUrl(parentPath) ?? parentPath} does not exist; nearest existing parent is {Paths.TreePathToUrl(nearest ?? Paths.WebRoot) ?? "/"}. Create the parent page first, or ask an Admin for a new section.");
        }

        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Title)) warnings.Add("Title is required.");
        else if (input.Title.Length > 60) warnings.Add($"Title is {input.Title.Length} characters; aim for 60 or fewer.");
        if (string.IsNullOrWhiteSpace(input.Description)) warnings.Add("Meta description is recommended (160 characters or fewer).");
        else if (input.Description.Length > 160) warnings.Add($"Description is {input.Description.Length} characters; limit is 160.");

        var writer = new ContentWriter(ctx, s);
        var options = new List<SchemaOption>();
        foreach (var sc in (await s.Schemas.ListAsync(site.Id, SchemaKind.Page, ct)).Where(x => x.Status == SchemaStatus.Active))
        {
            var loaded = await writer.SchemaAsync(sc.Id, ct);
            options.Add(new SchemaOption(sc.Key, sc.Name, "page", loaded.Doc.Outline()));
        }
        var suggested = input.Schema is not null && options.Any(o => o.Key == input.Schema) ? input.Schema
                      : options.Count == 1 ? options[0].Key : null;
        return new PageProposal(url, problems, available, alternatives, parentPath, parentExists, nearest, input.Title, input.Description,
            warnings, options, suggested);
    }
}

public sealed record CreatePageInput(
    string Site, string Url, string Title, string? Description, string Schema, JsonObject? Fields = null, string? Locale = null, JsonObject? Brief = null);

public sealed record CreatedItem(ItemSummary Item, VersionSummary Version, string PreviewUrl);

/// <summary>create_page: creates the page as a draft from a confirmed proposal; validates against the schema.</summary>
public sealed class CreatePage(CmsContext ctx)
{
    public async Task<WriteResult<CreatedItem>> ExecuteAsync(CallerContext caller, CreatePageInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.EditContent, ct);
        var url = Paths.NormalizeUrl(input.Url);
        var problems = Paths.ValidateUrl(url);
        if (problems.Count > 0) throw CmsException.Invalid("The URL is not valid.", string.Join(" ", problems));
        if (string.IsNullOrWhiteSpace(input.Title)) throw CmsException.Invalid("A page needs a title.");
        if (input.Description is { Length: > 300 }) throw CmsException.Invalid($"Description is {input.Description.Length} characters.", "Keep it to 160 characters or fewer.");
        if (!await UrlRules.IsFreeAsync(s, site, url, ct))
        {
            var alts = await UrlRules.AlternativesAsync(s, site, url, ctx.Clock, ct);
            throw CmsException.Conflict($"URL {url} is taken.", $"Free alternatives: {string.Join(", ", alts)}.");
        }

        var tree = Paths.UrlToTreePath(url);
        var parent = await s.Items.GetByPathAsync(site.Id, Paths.Parent(tree), ct);
        if (parent is null || parent.ArchivedAt is not null || parent.Kind is not (ItemKind.Folder or ItemKind.Page))
        {
            var nearest = await UrlRules.NearestExistingAsync(s, site, Paths.Parent(tree), ct);
            throw CmsException.Invalid($"The parent of {url} does not exist.",
                $"Nearest existing parent: {Paths.TreePathToUrl(nearest ?? Paths.WebRoot) ?? "/"}. Create the parent page first, or ask an Admin to create a section.");
        }

        var writer = new ContentWriter(ctx, s);
        var schema = await writer.ActiveSchemaAsync(site.Id, input.Schema, ct, SchemaKind.Page);
        var now = ctx.Clock.UtcNow;
        var item = new Item
        {
            SiteId = site.Id, Kind = ItemKind.Page, SchemaId = schema.Schema.Id, ParentId = parent.Id, Slug = Paths.LastSegment(tree),
            Path = tree, Name = input.Title.Trim(), CreatedBy = caller.UserId, CreatedAt = now,
        };
        await s.Items.AddAsync(item, ct);
        var version = new ItemVersion
        {
            ItemId = item.Id, SiteId = site.Id, VersionNo = 1, Locale = input.Locale ?? site.DefaultLocale, CreatedBy = caller.UserId,
            Brief = input.Brief is null ? "{}" : Review.ContentBrief.Merge("{}", input.Brief).ToJson(),
        };
        var fields = input.Fields?.DeepClone() as JsonObject ?? new JsonObject();
        if (schema.Doc.Zones.Count > 0 && fields["zones"] is null) fields["zones"] = new JsonObject();
        var meta = new PageMeta { Url = url, Title = input.Title.Trim(), Description = input.Description?.Trim() };
        var diff = await writer.SaveAsync(item, version, fields, meta, isNew: true, schema, ct);
        await s.Routes.UpsertAsync(new Route { SiteId = site.Id, Locale = version.Locale, Path = url, ItemId = item.Id, Kind = RouteKind.Canonical, StatusCode = 200 }, ct);

        var summary = $"Created draft page {url} \"{item.Name}\" ({schema.Schema.Key}).";
        await Audit.WriteAsync(s, ctx, caller, "create_page", summary, site.Id, item.Id, version.Id, diff, ct: ct);
        var result = new CreatedItem(await Shape.ItemAsync(s, item, ct, site, version), Shape.Version(version), ctx.Preview.UrlFor(version.Id));
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<CreatedItem>(summary, opts.DryRun, result, diff);
    }
}

public sealed record MovePageInput(string Item, string NewUrl, string? Site = null);
public sealed record MovedPage(string ItemId, string From, string To, bool Live);

/// <summary>move_page: changes URL and parent, moves descendants, and adds 301 redirects from the old paths.</summary>
public sealed class MovePage(CmsContext ctx)
{
    public async Task<WriteResult<IReadOnlyList<MovedPage>>> ExecuteAsync(CallerContext caller, MovePageInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        if (item.Kind != ItemKind.Page) throw CmsException.Invalid("Only pages have URLs to move.");
        var site = await Load.SiteAsync(s, item.SiteId, ct);
        var newUrl = Paths.NormalizeUrl(input.NewUrl);
        var problems = Paths.ValidateUrl(newUrl);
        if (problems.Count > 0) throw CmsException.Invalid("The new URL is not valid.", string.Join(" ", problems));
        var oldTree = item.Path;
        var newTree = Paths.UrlToTreePath(newUrl);
        if (newTree == oldTree) throw CmsException.Invalid("The page is already at that URL.");
        if (oldTree == $"{Paths.WebRoot}/{Paths.HomeSlug}") throw CmsException.Invalid("The home page can't be moved.");
        if (newTree.StartsWith(oldTree + "/", StringComparison.Ordinal)) throw CmsException.Invalid("A page can't move under itself.");
        if (!await UrlRules.IsFreeAsync(s, site, newUrl, ct))
            throw CmsException.Conflict($"URL {newUrl} is taken.", $"Free alternatives: {string.Join(", ", await UrlRules.AlternativesAsync(s, site, newUrl, ctx.Clock, ct))}.");
        var parent = await s.Items.GetByPathAsync(site.Id, Paths.Parent(newTree), ct);
        if (parent is null || parent.Kind is not (ItemKind.Folder or ItemKind.Page))
            throw CmsException.Invalid($"The new parent {Paths.TreePathToUrl(Paths.Parent(newTree)) ?? Paths.Parent(newTree)} does not exist.");

        var moved = new List<MovedPage>();
        var descendants = await s.Items.ListDescendantsAsync(site.Id, oldTree, ct);
        foreach (var it in descendants.Prepend(item))
        {
            var fromTree = it.Path;
            var toTree = newTree + fromTree[oldTree.Length..];
            it.Path = toTree;
            it.Slug = Paths.LastSegment(toTree);
            if (it.Id == item.Id) it.ParentId = parent.Id;
            await s.Items.UpdateAsync(it, ct);
            if (it.Kind != ItemKind.Page) continue;
            var from = Paths.TreePathToUrl(fromTree)!;
            var to = Paths.TreePathToUrl(toTree)!;
            foreach (var r in await s.Routes.ListForItemAsync(it.Id, ct))
            {
                if (r.Kind != RouteKind.Canonical) continue;
                await s.Routes.UpsertAsync(new Route { SiteId = site.Id, Locale = r.Locale, Path = from, Kind = RouteKind.Redirect, RedirectTo = to, StatusCode = 301 }, ct);
                await s.Routes.UpsertAsync(new Route { SiteId = site.Id, Locale = r.Locale, Path = to, ItemId = it.Id, Kind = RouteKind.Canonical, StatusCode = 200 }, ct);
            }
            moved.Add(new MovedPage(it.Id, from, to, it.LiveVersionId is not null));
        }
        // Point older redirects straight at the new URLs (no chains).
        var map = moved.ToDictionary(m => m.From, m => m.To);
        foreach (var r in await s.Routes.ListAsync(site.Id, RouteKind.Redirect, ct))
            if (r.RedirectTo is not null && map.TryGetValue(r.RedirectTo, out var final) && r.Path != final)
            {
                r.RedirectTo = final;
                await s.Routes.UpsertAsync(r, ct);
            }

        await s.Outbox.EnqueueAsync(OutboxKinds.ItemMoved, System.Text.Json.JsonSerializer.Serialize(new { item_id = item.Id, site_id = site.Id, from = oldTree, to = newTree }), ct);
        var live = moved.Count(m => m.Live);
        var summary = $"Moved {moved.Count} page(s) from {Paths.TreePathToUrl(oldTree)} to {newUrl} with 301 redirects."
                      + (live > 0 ? $" {live} live page(s) keep their old URL until an approver publishes them." : "");
        await Audit.WriteAsync(s, ctx, caller, "move_page", summary, site.Id, item.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<IReadOnlyList<MovedPage>>(summary, opts.DryRun, moved);
    }
}

internal static class UrlRules
{
    public static async Task<bool> IsFreeAsync(IStoreSession s, Site site, string url, CancellationToken ct)
    {
        if (await s.Items.GetByPathAsync(site.Id, Paths.UrlToTreePath(url), ct) is not null) return false;
        var route = await s.Routes.GetAsync(site.Id, site.DefaultLocale, url, ct);
        return route is null || route.Kind == RouteKind.Redirect;
    }

    public static async Task<IReadOnlyList<string>> AlternativesAsync(IStoreSession s, Site site, string url, IClock clock, CancellationToken ct)
    {
        var parent = Paths.TreePathToUrl(Paths.Parent(Paths.UrlToTreePath(url))) ?? "";
        var slug = url == "/" ? "home" : Paths.LastSegment(url);
        var basePath = parent == "/" ? "" : parent;
        var candidates = new[] { $"{slug}-{clock.UtcNow.Year}", $"{slug}-2", $"new-{slug}", $"{slug}-3", $"{slug}-overview" }
            .Select(c => $"{basePath}/{c}");
        var free = new List<string>();
        foreach (var c in candidates)
            if (await IsFreeAsync(s, site, c, ct)) { free.Add(c); if (free.Count == 3) break; }
        return free;
    }

    public static async Task<string?> NearestExistingAsync(IStoreSession s, Site site, string treePath, CancellationToken ct)
    {
        for (var p = treePath; p.Length > 1; p = Paths.Parent(p))
            if (await s.Items.GetByPathAsync(site.Id, p, ct) is { ArchivedAt: null }) return p;
        return null;
    }
}
