using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Schema;
using LiteCMS.Search;

namespace LiteCMS.Services.Authoring;

public sealed record ProposeContentInput(string Site, string? Schema = null, string? Name = null);

public sealed record ContentProposal(
    IReadOnlyList<SchemaOption> Schemas,
    string? SuggestedSchema,
    string? ProposedPath,
    IReadOnlyList<SimilarHit> Similar);

/// <summary>propose_content: schema choices, where the item would live, and near-duplicates to reuse instead. Writes nothing.</summary>
public sealed class ProposeContent(CmsContext ctx)
{
    public async Task<ContentProposal> ExecuteAsync(CallerContext caller, ProposeContentInput input, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.EditContent, ct);
        var writer = new ContentWriter(ctx, s);
        var options = new List<SchemaOption>();
        foreach (var sc in await s.Schemas.ListAsync(site.Id, null, ct))
        {
            if (sc.Status != SchemaStatus.Active || sc.Kind == SchemaKind.Page) continue;
            if (input.Schema is not null && sc.Key != input.Schema) continue;
            var loaded = await writer.SchemaAsync(sc.Id, ct);
            options.Add(new SchemaOption(sc.Key, sc.Name, sc.Kind.ToString().ToLowerInvariant(), loaded.Doc.Outline()));
        }
        var suggested = options.Count == 1 ? options[0].Key : input.Schema;
        string? path = suggested is null || input.Name is null ? null : ContentItems.PathFor(suggested, Paths.Slugify(input.Name));
        IReadOnlyList<SimilarHit> similar = [];
        if (!string.IsNullOrWhiteSpace(input.Name))
            similar = await ctx.Similar.FindSimilarAsync(await Scopes.ForAsync(s, caller, ct), new SimilarQuery(input.Name!, suggested, Take: 5), ct);
        return new ContentProposal(options, suggested, path, similar);
    }
}

public sealed record CreateItemInput(string Site, string Schema, string Name, JsonObject Fields, string? Slug = null, string? Locale = null, JsonObject? Brief = null);

/// <summary>create_item: creates a reusable content item (or a shared component instance, or a media item) under Data.</summary>
public sealed class CreateItem(CmsContext ctx)
{
    public async Task<WriteResult<CreatedItem>> ExecuteAsync(CallerContext caller, CreateItemInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.EditContent, ct);
        var writer = new ContentWriter(ctx, s);
        var (item, version, diff) = await ContentItems.CreateAsync(ctx, s, writer, caller, site, input.Schema, input.Name, input.Slug, input.Fields, input.Locale, ct);
        if (input.Brief is not null)
        {
            version.Brief = Review.ContentBrief.Merge("{}", input.Brief).ToJson();
            await s.Versions.UpdateAsync(version, ct);
        }
        var summary = $"Created draft {input.Schema} \"{item.Name}\" at {item.Path}.";
        await Audit.WriteAsync(s, ctx, caller, "create_item", summary, site.Id, item.Id, version.Id, diff, ct: ct);
        var result = new CreatedItem(await Shape.ItemAsync(s, item, ct, site, version), Shape.Version(version), ctx.Preview.UrlFor(version.Id));
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<CreatedItem>(summary, opts.DryRun, result, diff);
    }
}

internal static class ContentItems
{
    public static string PathFor(string schemaKey, string slug) => $"{Paths.DataRoot}/{Paths.Slugify(schemaKey)}/{slug}";

    /// <summary>Creates a Data item; the schema decides where it lives (/data/{schema}/{slug}).</summary>
    public static async Task<(Item Item, ItemVersion Version, List<DiffEntry> Diff)> CreateAsync(
        CmsContext ctx, IStoreSession s, ContentWriter writer, CallerContext caller, Site site,
        string schemaKey, string name, string? slug, JsonObject fields, string? locale, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw CmsException.Invalid("The item needs a name.");
        var schema = await writer.ActiveSchemaAsync(site.Id, schemaKey, ct, SchemaKind.Content, SchemaKind.Component, SchemaKind.Media);
        var finalSlug = slug is null ? Paths.Slugify(name) : slug;
        if (!Paths.IsValidSlug(finalSlug)) throw CmsException.Invalid($"Slug '{finalSlug}' is not valid.", $"Try '{Paths.Slugify(finalSlug)}'.");

        var folderPath = $"{Paths.DataRoot}/{Paths.Slugify(schemaKey)}";
        var folder = await s.Items.GetByPathAsync(site.Id, folderPath, ct);
        if (folder is null)
        {
            var dataRoot = await s.Items.GetByPathAsync(site.Id, Paths.DataRoot, ct) ?? throw CmsException.Invalid("Site has no /data root.", "Ask an Admin to repair the site.");
            folder = new Item
            {
                SiteId = site.Id, Kind = ItemKind.Folder, ParentId = dataRoot.Id, Slug = Paths.Slugify(schemaKey), Path = folderPath,
                Name = schema.Schema.Name, CreatedBy = caller.UserId, CreatedAt = ctx.Clock.UtcNow,
            };
            await s.Items.AddAsync(folder, ct);
        }

        var path = $"{folderPath}/{finalSlug}";
        if (await s.Items.GetByPathAsync(site.Id, path, ct) is not null)
        {
            for (var n = 2; n < 50; n++)
                if (await s.Items.GetByPathAsync(site.Id, $"{path}-{n}", ct) is null) { path = $"{path}-{n}"; finalSlug = $"{finalSlug}-{n}"; break; }
        }

        var item = new Item
        {
            SiteId = site.Id, Kind = schema.Schema.Kind == SchemaKind.Media ? ItemKind.Media : ItemKind.Content, SchemaId = schema.Schema.Id,
            ParentId = folder.Id, Slug = finalSlug, Path = path, Name = name.Trim(), CreatedBy = caller.UserId, CreatedAt = ctx.Clock.UtcNow,
        };
        await s.Items.AddAsync(item, ct);
        var version = new ItemVersion { ItemId = item.Id, SiteId = site.Id, VersionNo = 1, Locale = locale ?? site.DefaultLocale, CreatedBy = caller.UserId };
        var diff = await writer.SaveAsync(item, version, fields.DeepClone().AsObject(), null, isNew: true, schema, ct);
        return (item, version, diff);
    }
}

public sealed record UpdateDraftInput(string Item, JsonObject? Fields = null, string? Title = null, string? Description = null, string? Site = null);

/// <summary>update_draft: applies a JSON merge patch to the item's draft (creating one from the latest version if needed).</summary>
public sealed class UpdateDraft(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, UpdateDraftInput input, WriteOptions opts, CancellationToken ct = default)
    {
        if (input.Fields is null && input.Title is null && input.Description is null)
            throw CmsException.Invalid("Nothing to change.", "Pass fields (a merge patch), title or description.");
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        return await new ContentWriter(ctx, s).EditAsync(caller, item, "update_draft", (fields, meta) =>
        {
            if (input.Fields is not null) JsonMerge.Apply(fields, input.Fields);
            var newMeta = meta with { Title = input.Title ?? meta.Title, Description = input.Description ?? meta.Description };
            if (item.Kind == ItemKind.Page && input.Title is not null) item.Name = input.Title;
            var changed = string.Join(", ", (input.Fields?.Select(f => f.Key) ?? []).Concat(input.Title is null ? [] : ["title"]).Concat(input.Description is null ? [] : ["description"]));
            return (fields, newMeta, $"Updated {changed} on {item.Path}.");
        }, opts, ct);
    }
}

public sealed record SetSeoInput(string Item, string? Title = null, string? Description = null, JsonObject? Seo = null, string? Site = null);

/// <summary>set_seo: title tag, meta description, Open Graph tags (og:*) and structured data.</summary>
public sealed class SetSeo(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, SetSeoInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        if (item.Kind != ItemKind.Page) throw CmsException.Invalid("SEO metadata applies to pages.");
        return await new ContentWriter(ctx, s).EditAsync(caller, item, "set_seo", (fields, meta) =>
        {
            var seo = meta.Seo?.DeepClone() as JsonObject ?? new JsonObject();
            if (input.Seo is not null) JsonMerge.Apply(seo, input.Seo);
            return (fields, meta with { Title = input.Title ?? meta.Title, Description = input.Description ?? meta.Description, Seo = seo }, $"Updated SEO on {item.Path}.");
        }, opts, ct);
    }
}

internal static class Scopes
{
    /// <summary>Builds the search scope from the caller's roles: who can see which drafts, on which sites.</summary>
    public static async Task<SearchScope> ForAsync(IStoreSession s, CallerContext caller, CancellationToken ct)
    {
        var sites = caller.SiteIds((await s.Sites.ListAsync(ct)).Select(x => x.Id));
        var all = sites.Where(id => caller.RolesFor(id).Any(r => r is Role.Approver or Role.Developer or Role.Admin)).ToList();
        var own = sites.Where(id => caller.RolesFor(id).Contains(Role.Author)).ToList();
        return new SearchScope(sites, caller.UserId, all, own);
    }
}
