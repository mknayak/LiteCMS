using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;

namespace LiteCMS.Search;

/// <summary>One indexed chunk: a block or a page's own fields.</summary>
public sealed record SearchChunk(string JsonPath, string Title, string Body, string Keywords, JsonObject Facets);

public sealed record IndexDocument(
    string SiteId,
    string ItemId,
    string VersionId,
    ItemKind ItemKind,
    string? SchemaKey,
    VersionState State,
    string CreatedBy,
    string? LiveVersionId,
    string Path,
    IReadOnlyList<SearchChunk> Chunks);

/// <summary>
/// What a caller may find. Built from the caller's roles before the query runs, so permission
/// filters are applied inside the query, never after ranking.
/// </summary>
public sealed record SearchScope(
    IReadOnlyList<string> SiteIds,
    string UserId,
    // Sites where the caller may see every non-archived draft (approvers, developers, admins).
    IReadOnlyList<string> AllDraftSiteIds,
    // Sites where the caller may see only their own drafts (authors).
    IReadOnlyList<string> OwnDraftSiteIds);

public enum SearchMode { Auto, Keyword, Semantic }

public sealed record SearchQuery(
    string Text,
    string? SchemaKey = null,
    VersionState? State = null,
    string? PathPrefix = null,
    ItemKind? Kind = null,
    SearchMode Mode = SearchMode.Auto,
    int Take = 10);

public sealed record SearchHit(
    string SiteId,
    string ItemId,
    string VersionId,
    ItemKind Kind,
    string? SchemaKey,
    VersionState State,
    string Path,
    string JsonPath,
    string Title,
    string Snippet,
    double Score);

public interface ISearchIndexer
{
    /// <summary>Indexes a version, replacing earlier chunks of that item except its live version's.</summary>
    Task IndexAsync(IndexDocument document, CancellationToken ct = default);
    Task RemoveItemAsync(string itemId, CancellationToken ct = default);
}

public interface ISearchService
{
    Task<IReadOnlyList<SearchHit>> SearchAsync(SearchScope scope, SearchQuery query, CancellationToken ct = default);
}

/// <summary>
/// Turns content JSON into chunks using the schema's x-search marks:
/// title (weight A, prefixed to every chunk), body (weight B), keyword (exact/trigram), facet (filter only), none (never indexed).
/// Unmarked: long strings → body, short strings → keyword, enums → facet; numbers, booleans, refs → not indexed.
/// </summary>
public static class Chunker
{
    public const int MaxBodyChars = 2400; // ~350 words, so a later embedding model can read a chunk whole

    /// <param name="schemaJson">Schema of the item (page or content).</param>
    /// <param name="componentSchemas">Component key → schema JSON, for inline blocks.</param>
    public static List<SearchChunk> Build(
        string itemTitle, JsonObject fields, JsonObject? schemaJson, IReadOnlyDictionary<string, JsonObject> componentSchemas,
        string? metaTitle = null, string? metaDescription = null)
    {
        var chunks = new List<SearchChunk>();
        var title = string.IsNullOrWhiteSpace(metaTitle) ? itemTitle : metaTitle!;

        // Item-level chunk: own fields (not zones) + meta.
        var acc = new Acc();
        if (!string.IsNullOrWhiteSpace(metaDescription)) acc.Body.AppendLine(metaDescription);
        Collect(fields, schemaJson, acc, skip: "zones", isTop: true);
        var itemTitleText = acc.Title.Length > 0 ? acc.Title.ToString().Trim() : title;
        AddChunks(chunks, "$", itemTitleText, acc);

        // One chunk per inline block, with a context header: "About us › hero › Carousel".
        if (fields["zones"] is JsonObject zones)
            foreach (var (zone, node) in zones)
            {
                if (node is not JsonArray blocks) continue;
                for (var i = 0; i < blocks.Count; i++)
                {
                    if (blocks[i] is not JsonObject b || b["inline"] is not JsonObject inline) continue;
                    var type = b["type"]?.ToString() ?? "Block";
                    componentSchemas.TryGetValue(type, out var cs);
                    var ba = new Acc();
                    Collect(inline, cs, ba, skip: null, isTop: true);
                    var header = $"{itemTitleText} › {zone} › {type}";
                    if (ba.Title.Length > 0) header += " › " + ba.Title.ToString().Trim();
                    AddChunks(chunks, $"$.zones.{zone}[{i}]", header, ba);
                }
            }
        return chunks;
    }

    private sealed class Acc
    {
        public readonly StringBuilder Title = new();
        public readonly StringBuilder Body = new();
        public readonly StringBuilder Keywords = new();
        public readonly JsonObject Facets = new();
    }

    private static void AddChunks(List<SearchChunk> chunks, string path, string title, Acc acc)
    {
        var body = acc.Body.ToString().Trim();
        var kw = acc.Keywords.ToString().Trim();
        if (body.Length == 0 && kw.Length == 0 && title.Length == 0) return;
        if (body.Length <= MaxBodyChars)
        {
            chunks.Add(new(path, title, body, kw, acc.Facets));
            return;
        }
        // Overlapping pieces (~15% overlap) split on whitespace.
        var start = 0;
        var part = 0;
        while (start < body.Length)
        {
            var end = Math.Min(body.Length, start + MaxBodyChars);
            if (end < body.Length) { var ws = body.LastIndexOf(' ', end); if (ws > start + MaxBodyChars / 2) end = ws; }
            chunks.Add(new(part == 0 ? path : $"{path}#{part}", title, body[start..end], kw, acc.Facets));
            if (end >= body.Length) break;
            start = Math.Max(start + 1, end - MaxBodyChars / 7);
            part++;
        }
    }

    private static void Collect(JsonObject data, JsonObject? schema, Acc acc, string? skip, bool isTop)
    {
        var props = schema?["properties"] as JsonObject;
        foreach (var (name, value) in data)
        {
            if (name == skip || value is null) continue;
            var ps = props?[name] as JsonObject;
            var mark = ps?["x-search"]?.ToString();
            if (mark == "none") continue;
            if (ps?["x-ref"] is not null) continue;
            if (value is JsonObject o)
            {
                if (o["ref"] is not null) continue; // references are not text
                Collect(o, ps, acc, null, false);
                continue;
            }
            if (value is JsonArray a)
            {
                var itemSchema = ps?["items"] as JsonObject;
                foreach (var el in a)
                {
                    if (el is JsonObject eo) { if (eo["ref"] is null) Collect(eo, itemSchema, acc, null, false); }
                    else if (el is JsonValue ev && ev.GetValueKind() == JsonValueKind.String)
                        Add(acc, mark ?? (itemSchema?["enum"] is not null ? "facet" : "keyword"), name, ev.GetValue<string>(), isTop);
                }
                continue;
            }
            if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String)
            {
                var s = v.GetValue<string>();
                var effective = mark ?? DefaultMark(name, s, ps);
                Add(acc, effective, name, s, isTop);
            }
        }
    }

    private static string DefaultMark(string name, string value, JsonObject? ps)
    {
        if (ps?["enum"] is not null) return "facet";
        var fmt = ps?["format"]?.ToString();
        if (fmt is "uri" or "date" or "date-time" or "email") return "none";
        if (name is "title" or "headline" or "name" && value.Length <= 200) return "title";
        return value.Length > 80 ? "body" : "keyword";
    }

    private static void Add(Acc acc, string mark, string name, string text, bool isTop)
    {
        text = StripMarkup(text);
        switch (mark)
        {
            case "title":
                if (isTop && acc.Title.Length == 0) acc.Title.Append(text);
                else acc.Body.AppendLine(text);
                break;
            case "body": acc.Body.AppendLine(text); break;
            case "keyword": acc.Keywords.Append(text).Append(' '); break;
            case "facet": acc.Facets[name] = text; break;
        }
    }

    /// <summary>Removes HTML tags and common markdown symbols so snippets read as text.</summary>
    public static string StripMarkup(string s)
    {
        var sb = new StringBuilder(s.Length);
        var inTag = false;
        foreach (var c in s)
        {
            if (c == '<') { inTag = true; continue; }
            if (c == '>' && inTag) { inTag = false; sb.Append(' '); continue; }
            if (!inTag && c is not ('#' or '*' or '_' or '`')) sb.Append(c);
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }
}
