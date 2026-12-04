using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace LiteCMS.Contracts;

// Published, channel-neutral JSON. Shipped as a NuGet package so channels can deserialise it.
// Everything in here is stable contract: add fields, never rename or remove.

/// <summary>A published page: {site}/objects/{hash}.</summary>
public sealed record PublishedPage
{
    [JsonPropertyName("contract")] public string Contract { get; init; } = "litecms.page/1";
    [JsonPropertyName("site")] public required string Site { get; init; }
    [JsonPropertyName("url")] public required string Url { get; init; }
    [JsonPropertyName("locale")] public required string Locale { get; init; }
    [JsonPropertyName("item_id")] public required string ItemId { get; init; }
    [JsonPropertyName("version_id")] public required string VersionId { get; init; }
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("meta")] public required PublishedMeta Meta { get; init; }
    /// <summary>Non-zone page fields with references resolved.</summary>
    [JsonPropertyName("fields")] public JsonObject Fields { get; init; } = new();
    [JsonPropertyName("zones")] public Dictionary<string, List<PublishedBlock>> Zones { get; init; } = new();
}

public sealed record PublishedMeta
{
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("seo")] public JsonObject? Seo { get; init; }
}

public sealed record PublishedBlock
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    /// <summary>Component key, e.g. Carousel. Channels pick a renderer by this.</summary>
    [JsonPropertyName("type")] public required string Type { get; init; }
    /// <summary>"inline" or "shared".</summary>
    [JsonPropertyName("source")] public required string Source { get; init; }
    /// <summary>For shared blocks: the item that holds the data.</summary>
    [JsonPropertyName("item_id")] public string? ItemId { get; init; }
    /// <summary>
    /// Set for widely-shared items (used by many pages): the data is not embedded; read the item object
    /// through manifest.items[include] instead. Lets one edit update hundreds of pages without rebuilding them.
    /// </summary>
    [JsonPropertyName("include")] public string? Include { get; init; }
    /// <summary>The look the author picked from the component's x-variants (null = default). Channels map it to their own styling.</summary>
    [JsonPropertyName("variant"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Variant { get; init; }
    [JsonPropertyName("data")] public JsonObject Data { get; init; } = new();
}

/// <summary>A published shared item: {site}/objects/{hash}, also addressable by item id.</summary>
public sealed record PublishedItem
{
    [JsonPropertyName("contract")] public string Contract { get; init; } = "litecms.item/1";
    [JsonPropertyName("site")] public required string Site { get; init; }
    [JsonPropertyName("item_id")] public required string ItemId { get; init; }
    [JsonPropertyName("version_id")] public required string VersionId { get; init; }
    [JsonPropertyName("schema")] public required string Schema { get; init; }
    [JsonPropertyName("locale")] public required string Locale { get; init; }
    [JsonPropertyName("data")] public JsonObject Data { get; init; } = new();
}

/// <summary>{site}/manifests/{snapshot}: URL and item id to content hash, per locale.</summary>
public sealed record Manifest
{
    [JsonPropertyName("contract")] public string Contract { get; init; } = "litecms.manifest/1";
    [JsonPropertyName("site")] public required string Site { get; init; }
    [JsonPropertyName("snapshot")] public required string Snapshot { get; init; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; init; }
    /// <summary>locale → url → entry.</summary>
    [JsonPropertyName("routes")] public Dictionary<string, Dictionary<string, ManifestEntry>> Routes { get; init; } = new();
    /// <summary>item id → object hash, for shared items.</summary>
    [JsonPropertyName("items")] public Dictionary<string, string> Items { get; init; } = new();
    [JsonPropertyName("redirects")] public List<Redirect> Redirects { get; init; } = new();
    /// <summary>Which item ids each page embeds; lets the compiler rebuild only affected pages.</summary>
    [JsonPropertyName("deps")] public Dictionary<string, string[]> Dependencies { get; init; } = new();
}

public sealed record ManifestEntry(
    [property: JsonPropertyName("hash")] string Hash,
    [property: JsonPropertyName("item_id")] string ItemId,
    [property: JsonPropertyName("version_id")] string VersionId,
    [property: JsonPropertyName("title")] string? Title);

public sealed record Redirect(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("status")] int Status);

/// <summary>{site}/live: pointer to the live manifest.</summary>
public sealed record LivePointer(
    [property: JsonPropertyName("snapshot")] string Snapshot,
    [property: JsonPropertyName("manifest")] string ManifestKey,
    [property: JsonPropertyName("switched_at")] DateTimeOffset SwitchedAt);
