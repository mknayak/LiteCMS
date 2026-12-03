using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Schema;

namespace LiteCMS.Services.Authoring;

public sealed record AddBlockInput(
    string Item, string Zone, string Type, JsonObject? Inline = null, string? Ref = null,
    int? Position = null, string? After = null, string? Site = null);

/// <summary>add_block: adds an inline block or a reference to a shared item; the zone's allow-list is checked on save.</summary>
public sealed class AddBlock(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, AddBlockInput input, WriteOptions opts, CancellationToken ct = default)
    {
        if ((input.Inline is null) == (input.Ref is null))
            throw CmsException.Invalid("Pass exactly one of inline (block data) or ref (shared item id).");
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        if (item.Kind != ItemKind.Page) throw CmsException.Invalid("Blocks live in page zones; this item is not a page.");
        return await new ContentWriter(ctx, s).EditAsync(caller, item, "add_block", (fields, meta) =>
        {
            var zones = Zones.GetOrCreate(fields);
            var list = zones[input.Zone] as JsonArray ?? new JsonArray();
            zones[input.Zone] = list;
            var id = Zones.NewBlockId(fields);
            var block = new JsonObject { ["id"] = id, ["type"] = input.Type };
            if (input.Inline is not null) block["inline"] = input.Inline.DeepClone();
            else block["ref"] = input.Ref;
            var index = BlockOps.InsertIndex(list, input.Position, input.After);
            list.Insert(index, block);
            return (fields, meta, $"Added {input.Type} block {id} to zone {input.Zone} at position {index} on {item.Path}.");
        }, opts, ct);
    }
}

public sealed record MoveBlockInput(string Item, string BlockId, string? ToZone = null, int? Position = null, string? After = null, string? Site = null);

public sealed class MoveBlock(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, MoveBlockInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        return await new ContentWriter(ctx, s).EditAsync(caller, item, "move_block", (fields, meta) =>
        {
            var (zone, _, block) = BlockOps.Find(fields, input.BlockId);
            ((JsonArray)Zones.GetOrCreate(fields)[zone]!).Remove(block);
            var target = input.ToZone ?? zone;
            var zones = Zones.GetOrCreate(fields);
            var list = zones[target] as JsonArray ?? new JsonArray();
            zones[target] = list;
            var index = BlockOps.InsertIndex(list, input.Position, input.After);
            list.Insert(index, block);
            return (fields, meta, $"Moved block {input.BlockId} to zone {target} position {index} on {item.Path}.");
        }, opts, ct);
    }
}

public sealed record RemoveBlockInput(string Item, string BlockId, string? Site = null);

public sealed class RemoveBlock(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, RemoveBlockInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        return await new ContentWriter(ctx, s).EditAsync(caller, item, "remove_block", (fields, meta) =>
        {
            var (zone, _, block) = BlockOps.Find(fields, input.BlockId);
            ((JsonArray)Zones.GetOrCreate(fields)[zone]!).Remove(block);
            var shared = block["ref"] is null ? "" : $" (the shared item {block["ref"]} itself is unchanged)";
            return (fields, meta, $"Removed {block["type"]} block {input.BlockId} from zone {zone} on {item.Path}{shared}.");
        }, opts, ct);
    }
}

public sealed record PromoteBlockInput(string Item, string BlockId, string Name, string? Slug = null, string? Site = null);
public sealed record PromotedBlock(VersionSummary Page, ItemSummary SharedItem);

/// <summary>promote_block: turns an inline block into a shared item under Data and references it from the page.</summary>
public sealed class PromoteBlock(CmsContext ctx)
{
    public async Task<WriteResult<PromotedBlock>> ExecuteAsync(CallerContext caller, PromoteBlockInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        var site = await Load.SiteAsync(s, item.SiteId, ct);
        var writer = new ContentWriter(ctx, s);
        var (draft, _) = await writer.EnsureDraftAsync(caller, item, ct);
        var (_, _, block) = BlockOps.Find(Json.ParseObject(draft.Fields), input.BlockId);
        if (block["inline"] is not JsonObject inline) throw CmsException.Invalid($"Block {input.BlockId} is already shared.");
        var type = block["type"]!.ToString();

        var (shared, sharedVersion, _) = await ContentItems.CreateAsync(ctx, s, writer, caller, site, type, input.Name, input.Slug, inline, draft.Locale, ct);
        var result = await writer.EditAsync(caller, item, "promote_block", (fields, meta) =>
        {
            var (_, _, b) = BlockOps.Find(fields, input.BlockId);
            b.Remove("inline");
            b["ref"] = shared.Id;
            return (fields, meta, $"Promoted block {input.BlockId} on {item.Path} to shared {type} \"{shared.Name}\" ({shared.Path}).");
        }, opts, ct);
        return new WriteResult<PromotedBlock>(result.Summary, opts.DryRun,
            new PromotedBlock(result.Data, await Shape.ItemAsync(s, shared, ct, site, sharedVersion)), result.Diff);
    }
}

public sealed record DetachBlockInput(string Item, string BlockId, string? Site = null);

/// <summary>detach_block: copies a shared item's content into the page as an inline block; later edits affect this page only.</summary>
public sealed class DetachBlock(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, DetachBlockInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var item = await Load.ItemAsync(s, caller, input.Item, Permission.EditContent, ct, input.Site);
        var writer = new ContentWriter(ctx, s);
        var (draft, _) = await writer.EnsureDraftAsync(caller, item, ct);
        var (_, _, current) = BlockOps.Find(Json.ParseObject(draft.Fields), input.BlockId);
        var refId = current["ref"]?.ToString() ?? throw CmsException.Invalid($"Block {input.BlockId} is already inline.");
        var shared = await s.Items.GetAsync(refId, ct) ?? throw CmsException.NotFound("Item", refId);
        var sourceVersionId = shared.LiveVersionId ?? shared.LatestVersionId ?? throw CmsException.Invalid("The shared item has no content.");
        var source = await s.Versions.GetAsync(sourceVersionId, ct);
        var data = Json.ParseObject(source!.Fields);
        return await writer.EditAsync(caller, item, "detach_block", (fields, meta) =>
        {
            var (_, _, b) = BlockOps.Find(fields, input.BlockId);
            b.Remove("ref");
            b.Remove("pinned_version");
            b["inline"] = data.DeepClone();
            return (fields, meta, $"Detached block {input.BlockId} on {item.Path} from shared \"{shared.Name}\"; it is now inline.");
        }, opts, ct);
    }
}

internal static class BlockOps
{
    public static (string Zone, int Index, JsonObject Block) Find(JsonObject fields, string blockId)
    {
        var found = Zones.Find(fields, blockId);
        if (found is null)
        {
            var ids = Zones.Blocks(fields).Select(b => $"{b.Block["id"]} ({b.Block["type"]} in {b.Zone})");
            throw CmsException.NotFound("Block", blockId, $"Blocks on this page: {string.Join(", ", ids)}.");
        }
        return found.Value;
    }

    public static int InsertIndex(JsonArray list, int? position, string? after)
    {
        if (after is not null)
        {
            for (var i = 0; i < list.Count; i++)
                if (list[i]?["id"]?.ToString() == after) return i + 1;
            throw CmsException.NotFound("Block", after, "The 'after' block must be in the target zone.");
        }
        return position is null ? list.Count : Math.Clamp(position.Value, 0, list.Count);
    }
}
