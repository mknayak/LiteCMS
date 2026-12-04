using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Contracts;
using LiteCMS.Core;
using LiteCMS.Repository;

namespace LiteCMS.Publishing;

/// <summary>
/// Resolves { "ref": "itm_..." } objects into embedded data. Live mode follows item.live_version_id
/// (floating by default, pinned_version freezes a version); preview mode follows the latest version,
/// so authors see drafts of shared items in context.
/// </summary>
public sealed class ReferenceResolver(IStoreSession session, bool preview, int maxDepth = 3)
{
    private readonly Dictionary<string, Item?> _items = new();
    private readonly Dictionary<string, ItemVersion?> _versions = new();
    private readonly Dictionary<string, string> _schemaKeys = new();

    /// <summary>Item ids touched while resolving the current page (its dependency set).</summary>
    public HashSet<string> Dependencies { get; } = new();
    /// <summary>Widely-shared items: block references to these become includes instead of embedded copies.</summary>
    public IReadOnlySet<string> WidelyShared { get; set; } = new HashSet<string>();
    /// <summary>Widely-shared items the current page includes (not dependencies: editing them doesn't rebuild the page).</summary>
    public HashSet<string> Includes { get; } = new();
    public List<string> Warnings { get; } = new();

    public void ResetPage()
    {
        Dependencies.Clear();
        Includes.Clear();
        Warnings.Clear();
    }

    public async Task<Item?> ItemAsync(string id, CancellationToken ct)
    {
        if (!_items.TryGetValue(id, out var item)) _items[id] = item = await session.Items.GetAsync(id, ct);
        return item;
    }

    public async Task<ItemVersion?> VersionAsync(string id, CancellationToken ct)
    {
        if (!_versions.TryGetValue(id, out var v)) _versions[id] = v = await session.Versions.GetAsync(id, ct);
        return v;
    }

    public async Task<string> SchemaKeyAsync(string? schemaId, CancellationToken ct)
    {
        if (schemaId is null) return "";
        if (!_schemaKeys.TryGetValue(schemaId, out var key))
            _schemaKeys[schemaId] = key = (await session.Schemas.GetAsync(schemaId, ct))?.Key ?? "";
        return key;
    }

    /// <summary>Preloads items and versions in two queries, so large rebuilds avoid N+1 lookups.</summary>
    public async Task WarmAsync(IEnumerable<string> itemIds, CancellationToken ct)
    {
        var missing = itemIds.Where(i => !_items.ContainsKey(i)).Distinct().ToList();
        if (missing.Count == 0) return;
        foreach (var it in await session.Items.GetManyAsync(missing, ct)) _items[it.Id] = it;
        var vids = missing.Select(i => _items.GetValueOrDefault(i)).Where(i => i is not null)
            .Select(i => preview ? i!.LatestVersionId : i!.LiveVersionId).Where(v => v is not null && !_versions.ContainsKey(v)).Cast<string>().ToList();
        foreach (var v in await session.Versions.GetManyAsync(vids, ct)) _versions[v.Id] = v;
    }

    public async Task<JsonObject> ResolveObjectAsync(JsonObject source, int depth, HashSet<string> stack, CancellationToken ct, string? skip = null)
    {
        var result = new JsonObject();
        foreach (var (k, v) in source)
        {
            if (k == skip) continue;
            result[k] = await ResolveNodeAsync(v, depth, stack, ct);
        }
        return result;
    }

    private async Task<JsonNode?> ResolveNodeAsync(JsonNode? node, int depth, HashSet<string> stack, CancellationToken ct)
    {
        switch (node)
        {
            case JsonObject o when o["ref"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.String:
                var resolved = await ResolveRefAsync(rv.GetValue<string>(), o["pinned_version"]?.ToString(), depth, stack, ct);
                // Local overrides on the reference (e.g. alt text for this use) win over the item's own fields.
                foreach (var (k, v) in o)
                    if (k is not ("ref" or "pinned_version")) resolved[k] = v?.DeepClone();
                return resolved;
            case JsonObject o:
                return await ResolveObjectAsync(o, depth, stack, ct);
            case JsonArray a:
                var arr = new JsonArray();
                foreach (var el in a) arr.Add(await ResolveNodeAsync(el, depth, stack, ct));
                return arr;
            default:
                return node?.DeepClone();
        }
    }

    /// <summary>Resolves one reference to an object: pages become links, everything else embeds its fields.</summary>
    public async Task<JsonObject> ResolveRefAsync(string itemId, string? pinnedVersionId, int depth, HashSet<string> stack, CancellationToken ct)
    {
        var item = await ItemAsync(itemId, ct);
        var versionId = pinnedVersionId ?? (item is null ? null : preview ? item.LatestVersionId : item.LiveVersionId);
        if (item is null || item.ArchivedAt is not null || versionId is null)
        {
            Warnings.Add($"Reference to {itemId} could not be resolved (not published).");
            return new JsonObject { ["id"] = itemId, ["missing"] = true };
        }
        Dependencies.Add(itemId);
        var version = await VersionAsync(versionId, ct);
        if (version is null) return new JsonObject { ["id"] = itemId, ["missing"] = true };

        if (item.Kind == ItemKind.Page)
        {
            var meta = PageMeta.Parse(version.Meta);
            return new JsonObject { ["id"] = itemId, ["url"] = Paths.TreePathToUrl(item.Path), ["title"] = meta.Title ?? item.Name };
        }

        var result = new JsonObject { ["id"] = itemId, ["type"] = await SchemaKeyAsync(item.SchemaId, ct) };
        if (depth >= maxDepth || stack.Contains(itemId))
        {
            result["truncated"] = true;
            return result;
        }
        stack.Add(itemId);
        var data = await ResolveObjectAsync(Json.ParseObject(version.Fields), depth + 1, stack, ct);
        stack.Remove(itemId);
        foreach (var (k, v) in data) result[k] = v?.DeepClone();
        return result;
    }
}

/// <summary>Builds channel-neutral published JSON for pages and shared items.</summary>
public static class PageBuilder
{
    public static async Task<PublishedPage> BuildPageAsync(
        Site site, Item item, ItemVersion version, ReferenceResolver resolver, CancellationToken ct)
    {
        var fields = Json.ParseObject(version.Fields);
        var meta = PageMeta.Parse(version.Meta);
        var stack = new HashSet<string> { item.Id };

        var zones = new Dictionary<string, List<PublishedBlock>>();
        if (fields["zones"] is JsonObject zoneObj)
            foreach (var (zone, node) in zoneObj)
            {
                var list = new List<PublishedBlock>();
                if (node is JsonArray blocks)
                    foreach (var b in blocks.OfType<JsonObject>())
                    {
                        var id = b["id"]?.ToString() ?? "";
                        var type = b["type"]?.ToString() ?? "";
                        var variant = b["variant"]?.ToString();
                        if (b["inline"] is JsonObject inline)
                        {
                            list.Add(new PublishedBlock
                            {
                                Id = id, Type = type, Source = "inline", Variant = variant,
                                Data = await resolver.ResolveObjectAsync(inline, 1, stack, ct),
                            });
                        }
                        else if (b["ref"]?.ToString() is string includeId && b["pinned_version"] is null && resolver.WidelyShared.Contains(includeId))
                        {
                            var shared = await resolver.ItemAsync(includeId, ct);
                            if (shared is null || shared.ArchivedAt is not null || shared.LiveVersionId is null) continue;
                            resolver.Includes.Add(includeId);
                            list.Add(new PublishedBlock { Id = id, Type = type, Source = "shared", ItemId = includeId, Include = includeId, Variant = variant });
                        }
                        else if (b["ref"]?.ToString() is string refId)
                        {
                            var resolved = await resolver.ResolveRefAsync(refId, b["pinned_version"]?.ToString(), 1, stack, ct);
                            if (resolved["missing"] is not null) continue; // never ship a block that points at nothing
                            resolved.Remove("id");
                            resolved.Remove("type");
                            list.Add(new PublishedBlock { Id = id, Type = type, Source = "shared", ItemId = refId, Data = resolved, Variant = variant });
                        }
                    }
                zones[zone] = list;
            }

        return new PublishedPage
        {
            Site = site.Key,
            Url = Paths.TreePathToUrl(item.Path) ?? "/",
            Locale = version.Locale,
            ItemId = item.Id,
            VersionId = version.Id,
            Schema = await resolver.SchemaKeyAsync(item.SchemaId, ct),
            Meta = new PublishedMeta { Title = meta.Title ?? item.Name, Description = meta.Description, Seo = meta.Seo?.DeepClone() as JsonObject },
            Fields = await resolver.ResolveObjectAsync(fields, 1, stack, ct, skip: "zones"),
            Zones = zones,
        };
    }

    public static async Task<PublishedItem> BuildItemAsync(Site site, Item item, ItemVersion version, ReferenceResolver resolver, CancellationToken ct) =>
        new()
        {
            Site = site.Key,
            ItemId = item.Id,
            VersionId = version.Id,
            Locale = version.Locale,
            Schema = await resolver.SchemaKeyAsync(item.SchemaId, ct),
            Data = await resolver.ResolveObjectAsync(Json.ParseObject(version.Fields), 1, [item.Id], ct),
        };

    /// <summary>Serialises with stable key order so identical content always hashes the same.</summary>
    public static (byte[] Bytes, string Hash) Serialize<T>(T value)
    {
        var node = JsonSerializer.SerializeToNode(value, Json.Options);
        var canonical = Json.Canonical(node);
        return (System.Text.Encoding.UTF8.GetBytes(canonical), Json.Hash(canonical));
    }
}
