using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Contracts;

namespace LiteCMS.Publishing;

/// <summary>
/// Plain text of a published page for machine readers (llms-full.txt, the public MCP's search).
/// Widely-shared items are published once and pages only carry an <c>include</c>, so their text is read
/// from the item's own object here; otherwise it would be missing from every page that includes it.
/// </summary>
public static class PublishedText
{
    // Not prose: identifiers, links and media.
    private static readonly HashSet<string> Skip = ["id", "type", "url", "src", "image", "ref", "alt", "href"];

    // Headings first, so "Hero: title, subtitle, cta" reads in that order rather than alphabetically.
    private static readonly string[] Lead = ["title", "heading", "headline", "name", "subtitle", "summary"];

    /// <summary>Text of each block in zone order, with includes resolved through the manifest.</summary>
    public static async Task<List<string>> OfPageAsync(PublishedPage page, Manifest manifest, string siteKey, IPublishTarget target, CancellationToken ct)
    {
        var texts = new List<string>();
        Dictionary<string, JsonNode?>? included = null;
        foreach (var blocks in page.Zones.Values)
            foreach (var b in blocks)
            {
                JsonNode? data = b.Data;
                if (b.Include is string inc && (data is null || data is JsonObject { Count: 0 }))
                {
                    included ??= [];
                    if (!included.TryGetValue(inc, out data))
                        included[inc] = data = manifest.Items.TryGetValue(inc, out var hash) && await target.ReadAsync(Keys.Object(siteKey, hash), ct) is { } bytes
                            ? JsonNode.Parse(bytes)?["data"] : null;
                }
                texts.AddRange(Strings(data));
            }
        return texts;
    }

    public static IEnumerable<string> Strings(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var k in Lead)
                    if (o[k] is { } lead) foreach (var s in Strings(lead)) yield return s;
                foreach (var (k, v) in o)
                    if (!Skip.Contains(k) && Array.IndexOf(Lead, k) < 0) foreach (var s in Strings(v)) yield return s;
                break;
            case JsonArray a:
                foreach (var v in a) foreach (var s in Strings(v)) yield return s;
                break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 1 } s && !s.StartsWith("http", StringComparison.Ordinal):
                yield return s;
                break;
        }
    }
}
