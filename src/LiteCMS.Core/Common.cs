using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiteCMS.Core;

public static class Ids
{
    /// <summary>Time-ordered id with a readable prefix, e.g. itm_0193c5...</summary>
    public static string New(string prefix) => $"{prefix}_{Guid.CreateVersion7():N}";
}

public interface IClock { DateTimeOffset UtcNow { get; } }

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

public enum ErrorCode { NotFound, Invalid, Conflict, Forbidden, Unauthenticated, StepUpRequired }

/// <summary>
/// Errors say how to fix the problem. <see cref="Fix"/> is shown to the AI client verbatim,
/// e.g. "URL taken; free alternatives: /pricing-2026, /plans".
/// </summary>
public class CmsException(ErrorCode code, string message, string? fix = null, IReadOnlyList<string>? details = null)
    : Exception(message)
{
    public ErrorCode Code { get; } = code;
    public string? Fix { get; } = fix;
    public IReadOnlyList<string> Details { get; } = details ?? [];

    public static CmsException NotFound(string what, string id, string? fix = null) =>
        new(ErrorCode.NotFound, $"{what} '{id}' not found.", fix);
    public static CmsException Invalid(string message, string? fix = null, IReadOnlyList<string>? details = null) =>
        new(ErrorCode.Invalid, message, fix, details);
    public static CmsException Conflict(string message, string? fix = null) => new(ErrorCode.Conflict, message, fix);
    public static CmsException Forbidden(string message, string? fix = null) => new(ErrorCode.Forbidden, message, fix);
}

/// <summary>Page metadata stored in item_version.meta.</summary>
public sealed record PageMeta
{
    public string? Url { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public JsonObject? Seo { get; init; }

    public static PageMeta Parse(string json) =>
        string.IsNullOrWhiteSpace(json) ? new() : JsonSerializer.Deserialize<PageMeta>(json, Json.Options) ?? new();
    public string ToJson() => JsonSerializer.Serialize(this, Json.Options);
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static JsonObject ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        return JsonNode.Parse(json) as JsonObject
            ?? throw CmsException.Invalid("Expected a JSON object.");
    }

    public static string Compact(JsonNode? node) => node?.ToJsonString() ?? "null";

    /// <summary>Canonical JSON: object keys sorted, no whitespace. Used for content hashing.</summary>
    public static string Canonical(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(node, sb);
        return sb.ToString();

        static void Write(JsonNode? n, StringBuilder sb)
        {
            switch (n)
            {
                case null: sb.Append("null"); break;
                case JsonObject o:
                    sb.Append('{');
                    var first = true;
                    foreach (var kv in o.OrderBy(k => k.Key, StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(JsonSerializer.Serialize(kv.Key)).Append(':');
                        Write(kv.Value, sb);
                    }
                    sb.Append('}');
                    break;
                case JsonArray a:
                    sb.Append('[');
                    for (var i = 0; i < a.Count; i++) { if (i > 0) sb.Append(','); Write(a[i], sb); }
                    sb.Append(']');
                    break;
                default: sb.Append(n.ToJsonString()); break;
            }
        }
    }

    public static string Hash(JsonNode? node) => Hash(Canonical(node));

    public static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];
}

/// <summary>Rules that keep the tree and URLs in agreement.</summary>
public static partial class Paths
{
    public const string WebRoot = "/web";
    public const string DataRoot = "/data";
    /// <summary>The home page ("/") is stored as /web/index.</summary>
    public const string HomeSlug = "index";

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex SlugRegex();

    public static bool IsValidSlug(string slug) => slug.Length <= 80 && SlugRegex().IsMatch(slug);

    public static string Slugify(string text)
    {
        // Decompose accents (é → e + ◌́) and drop the marks before replacing everything else with hyphens.
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormKD);
        var bare = new string(decomposed.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());
        var s = Regex.Replace(bare, @"[^a-z0-9]+", "-").Trim('-');
        if (s.Length > 80) s = s[..80].Trim('-');
        return s.Length == 0 ? "item" : s;
    }

    /// <summary>Normalises a URL path: lower case, leading slash, no trailing slash, no query.</summary>
    public static string NormalizeUrl(string url)
    {
        var u = url.Trim();
        var q = u.IndexOfAny(['?', '#']);
        if (q >= 0) u = u[..q];
        u = "/" + u.Trim('/').ToLowerInvariant();
        return u;
    }

    public static string UrlToTreePath(string url)
    {
        var u = NormalizeUrl(url);
        return u == "/" ? $"{WebRoot}/{HomeSlug}" : WebRoot + u;
    }

    public static string? TreePathToUrl(string path)
    {
        if (path == $"{WebRoot}/{HomeSlug}") return "/";
        if (path.StartsWith(WebRoot + "/", StringComparison.Ordinal)) return path[WebRoot.Length..];
        return null;
    }

    public static string Parent(string path)
    {
        var i = path.LastIndexOf('/');
        return i <= 0 ? "/" : path[..i];
    }

    public static string LastSegment(string path) => path[(path.LastIndexOf('/') + 1)..];

    /// <summary>Checks every segment of a URL; returns problems in plain words.</summary>
    public static IReadOnlyList<string> ValidateUrl(string url)
    {
        var problems = new List<string>();
        var u = NormalizeUrl(url);
        if (u == "/") return problems;
        foreach (var seg in u.Trim('/').Split('/'))
            if (!IsValidSlug(seg))
                problems.Add($"Segment '{seg}' must be lower-case letters, digits and single hyphens (max 80 chars); try '{Slugify(seg)}'.");
        if (u.Split('/').Length > 8) problems.Add("URLs may be at most 7 levels deep.");
        return problems;
    }
}

public sealed record DiffEntry(string Path, string Op, JsonNode? Before, JsonNode? After);

public static class JsonDiff
{
    /// <summary>Field-level diff of two JSON documents. Paths use JSON Pointer-ish notation (/zones/main/0).</summary>
    public static List<DiffEntry> Compute(JsonNode? before, JsonNode? after, int maxEntries = 200)
    {
        var list = new List<DiffEntry>();
        Walk("", before, after, list, maxEntries);
        return list;
    }

    private static void Walk(string path, JsonNode? a, JsonNode? b, List<DiffEntry> list, int max)
    {
        if (list.Count >= max) return;
        if (a is JsonObject oa && b is JsonObject ob)
        {
            foreach (var kv in oa)
            {
                var p = $"{path}/{kv.Key}";
                if (!ob.ContainsKey(kv.Key)) list.Add(new(p, "remove", kv.Value?.DeepClone(), null));
                else Walk(p, kv.Value, ob[kv.Key], list, max);
            }
            foreach (var kv in ob)
                if (!oa.ContainsKey(kv.Key)) list.Add(new($"{path}/{kv.Key}", "add", null, kv.Value?.DeepClone()));
            return;
        }
        if (a is JsonArray aa && b is JsonArray ab)
        {
            var n = Math.Max(aa.Count, ab.Count);
            for (var i = 0; i < n; i++)
            {
                var p = $"{path}/{i}";
                if (i >= aa.Count) list.Add(new(p, "add", null, ab[i]?.DeepClone()));
                else if (i >= ab.Count) list.Add(new(p, "remove", aa[i]?.DeepClone(), null));
                else Walk(p, aa[i], ab[i], list, max);
            }
            return;
        }
        if (!JsonNode.DeepEquals(a, b))
            list.Add(new(path.Length == 0 ? "/" : path, a is null ? "add" : b is null ? "remove" : "replace", a?.DeepClone(), b?.DeepClone()));
    }
}
