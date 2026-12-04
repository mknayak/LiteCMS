using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiteCMS.Core;

namespace LiteCMS.Schema;

public sealed record ValidationError(string Path, string Message)
{
    public override string ToString() => $"{Path}: {Message}";
}

/// <summary>Validates content JSON against a <see cref="SchemaDocument"/>.</summary>
public static class ContentValidator
{
    /// <summary>
    /// Validates field data. For page schemas the "zones" property is skipped here;
    /// use <see cref="ValidateZones"/> for zone structure and allow-lists.
    /// </summary>
    public static List<ValidationError> Validate(SchemaDocument schema, JsonObject data)
    {
        var errors = new List<ValidationError>();
        ValidateObject("$", schema.Root, data, errors, skip: schema.Zones.Count > 0 ? "zones" : null);
        return errors;
    }

    /// <summary>Validates zone structure: known zones, block shape, allow-lists, max counts, unique ids.</summary>
    public static List<ValidationError> ValidateZones(SchemaDocument pageSchema, JsonObject data)
    {
        var errors = new List<ValidationError>();
        if (data["zones"] is null) return errors;
        if (data["zones"] is not JsonObject zones)
        {
            errors.Add(new("$.zones", "must be an object of zone name → block list."));
            return errors;
        }
        var ids = new HashSet<string>();
        foreach (var (name, node) in zones)
        {
            var path = $"$.zones.{name}";
            if (!pageSchema.Zones.TryGetValue(name, out var rule))
            {
                errors.Add(new(path, $"zone '{name}' is not declared by this page schema; declared zones: {string.Join(", ", pageSchema.Zones.Keys)}."));
                continue;
            }
            if (node is not JsonArray blocks) { errors.Add(new(path, "must be an array of blocks.")); continue; }
            if (blocks.Count > rule.Max) errors.Add(new(path, $"has {blocks.Count} blocks; the zone allows at most {rule.Max}."));
            for (var i = 0; i < blocks.Count; i++)
            {
                var bp = $"{path}[{i}]";
                if (blocks[i] is not JsonObject b) { errors.Add(new(bp, "block must be an object.")); continue; }
                var id = b["id"]?.GetValueKind() == JsonValueKind.String ? b["id"]!.GetValue<string>() : null;
                var type = b["type"]?.GetValueKind() == JsonValueKind.String ? b["type"]!.GetValue<string>() : null;
                if (string.IsNullOrEmpty(id)) errors.Add(new(bp, "block needs a string 'id'."));
                else if (!ids.Add(id)) errors.Add(new(bp, $"block id '{id}' is used twice on this page."));
                if (string.IsNullOrEmpty(type)) errors.Add(new(bp, "block needs a 'type' (component key)."));
                else if (!rule.Allow.Contains(type))
                    errors.Add(new(bp, $"component '{type}' is not allowed in zone '{name}'; allowed: {string.Join(", ", rule.Allow)}."));
                var hasInline = b["inline"] is JsonObject;
                var hasRef = b["ref"]?.GetValueKind() == JsonValueKind.String;
                if (hasInline == hasRef) errors.Add(new(bp, "block must have exactly one of 'inline' (object) or 'ref' (item id)."));
                foreach (var (key, _) in b)
                    if (!ContentFormats.BlockKeys.Contains(key))
                        errors.Add(new($"{bp}.{key}", ContentFormats.PresentationNames.Contains(key)
                            ? "blocks carry no styling; pick a 'variant' the component offers (get_schema lists x-variants)."
                            : $"is not a block key; blocks have {string.Join(", ", ContentFormats.BlockKeys)}."));
                if (b["variant"] is JsonNode vn && vn.GetValueKind() != JsonValueKind.String)
                    errors.Add(new($"{bp}.variant", "must be a string naming one of the component's variants."));
            }
        }
        return errors;
    }

    private static void ValidateObject(string path, JsonObject schema, JsonObject data, List<ValidationError> errors, string? skip = null)
    {
        var props = schema["properties"] as JsonObject ?? new JsonObject();
        foreach (var r in SchemaDocument.RequiredOf(schema))
            if (r != skip && (data[r] is null || (data[r] is JsonValue v && v.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetValue<string>()))))
                errors.Add(new($"{path}.{r}", "is required."));

        var allowExtra = schema["additionalProperties"] is JsonValue ap && ap.GetValueKind() == JsonValueKind.True;
        foreach (var (name, value) in data)
        {
            if (name == skip) continue;
            if (props[name] is JsonObject ps) ValidateNode($"{path}.{name}", ps, value, errors);
            else if (!allowExtra) errors.Add(new($"{path}.{name}", $"is not a field of this schema; fields: {string.Join(", ", props.Select(p => p.Key))}."));
        }
    }

    private static void ValidateNode(string path, JsonObject s, JsonNode? value, List<ValidationError> errors)
    {
        if (value is null) return; // null means "not set"; required is checked by the parent
        if (s["x-ref"] is JsonObject)
        {
            if (value is not JsonObject r || r["ref"]?.GetValueKind() != JsonValueKind.String || !r["ref"]!.GetValue<string>().StartsWith("itm_"))
                errors.Add(new(path, "must be a reference: { \"ref\": \"itm_...\" }."));
            return;
        }
        var type = s["type"]?.ToString();
        var kind = value.GetValueKind();
        switch (type)
        {
            case "object":
                if (value is JsonObject o) ValidateObject(path, s, o, errors);
                else errors.Add(new(path, "must be an object."));
                break;
            case "array":
                if (value is not JsonArray a) { errors.Add(new(path, "must be an array.")); break; }
                if (s["minItems"]?.GetValue<int>() is int mi && a.Count < mi) errors.Add(new(path, $"needs at least {mi} items."));
                if (s["maxItems"]?.GetValue<int>() is int ma && a.Count > ma) errors.Add(new(path, $"allows at most {ma} items."));
                if (s["items"] is JsonObject itemSchema)
                    for (var i = 0; i < a.Count; i++) ValidateNode($"{path}[{i}]", itemSchema, a[i], errors);
                break;
            case "string":
                if (kind != JsonValueKind.String) { errors.Add(new(path, "must be a string.")); break; }
                var str = value.GetValue<string>();
                if (s["minLength"]?.GetValue<int>() is int mn && str.Length < mn) errors.Add(new(path, $"must be at least {mn} characters."));
                if (s["maxLength"]?.GetValue<int>() is int mx && str.Length > mx) errors.Add(new(path, $"is {str.Length} characters; limit is {mx}."));
                if (s["pattern"]?.ToString() is string pat && !Regex.IsMatch(str, pat)) errors.Add(new(path, $"must match pattern {pat}."));
                if (s["format"]?.ToString() is string fmt && fmt != "uri" && !FormatOk(fmt, str)) errors.Add(new(path, $"is not a valid {fmt}."));
                if (s["enum"] is null)
                    foreach (var problem in ContentFormats.Check(ContentFormats.FormatOf(s), str)) errors.Add(new(path, problem));
                break;
            case "integer":
                if (kind != JsonValueKind.Number || !value.AsValue().TryGetValue<long>(out _)) { errors.Add(new(path, "must be an integer.")); break; }
                CheckRange(path, s, value.GetValue<double>(), errors);
                break;
            case "number":
                if (kind != JsonValueKind.Number) { errors.Add(new(path, "must be a number.")); break; }
                CheckRange(path, s, value.GetValue<double>(), errors);
                break;
            case "boolean":
                if (kind is not (JsonValueKind.True or JsonValueKind.False)) errors.Add(new(path, "must be true or false."));
                break;
        }
        if (s["enum"] is JsonArray en && !en.Any(e => JsonNode.DeepEquals(e, value)))
            errors.Add(new(path, $"must be one of {string.Join(", ", en.Select(e => e?.ToJsonString()))}."));
    }

    private static void CheckRange(string path, JsonObject s, double v, List<ValidationError> errors)
    {
        if (s["minimum"]?.GetValue<double>() is double min && v < min) errors.Add(new(path, $"must be ≥ {min}."));
        if (s["maximum"]?.GetValue<double>() is double max && v > max) errors.Add(new(path, $"must be ≤ {max}."));
    }

    private static bool FormatOk(string format, string s) => format switch
    {
        "email" => Regex.IsMatch(s, @"^[^@\s]+@[^@\s]+\.[^@\s]+$"),
        "date" => DateOnly.TryParse(s, out _),
        "date-time" => DateTimeOffset.TryParse(s, out _),
        _ => true,
    };
}

/// <summary>A reference found inside content JSON.</summary>
public sealed record FoundReference(string JsonPath, string ToItemId, string? PinnedVersionId, bool IsBlock);

public static class ReferenceExtractor
{
    /// <summary>
    /// Finds every { "ref": "itm_..." } object. Block references are refs directly on a block
    /// (/zones/{zone}/{index}); everything else is a field reference (link or media).
    /// </summary>
    public static List<FoundReference> Extract(JsonNode? root)
    {
        var list = new List<FoundReference>();
        Walk(root, "", list);
        return list;
    }

    private static void Walk(JsonNode? node, string path, List<FoundReference> list)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["ref"] is JsonValue rv && rv.GetValueKind() == JsonValueKind.String && rv.GetValue<string>().StartsWith("itm_", StringComparison.Ordinal))
                {
                    var pinned = o["pinned_version"]?.GetValueKind() == JsonValueKind.String ? o["pinned_version"]!.GetValue<string>() : null;
                    list.Add(new(path.Length == 0 ? "/" : path, rv.GetValue<string>(), pinned, IsBlockPath(path)));
                }
                foreach (var (k, v) in o)
                    if (k != "ref") Walk(v, $"{path}/{k}", list);
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) Walk(a[i], $"{path}/{i}", list);
                break;
        }
    }

    private static bool IsBlockPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 && parts[0] == "zones" && int.TryParse(parts[2], out _);
    }
}

/// <summary>Helpers for working with page zones in field JSON.</summary>
public static class Zones
{
    public static JsonObject GetOrCreate(JsonObject fields)
    {
        if (fields["zones"] is JsonObject z) return z;
        z = new JsonObject();
        fields["zones"] = z;
        return z;
    }

    public static IEnumerable<(string Zone, int Index, JsonObject Block)> Blocks(JsonObject fields)
    {
        if (fields["zones"] is not JsonObject zones) yield break;
        foreach (var (name, node) in zones)
            if (node is JsonArray arr)
                for (var i = 0; i < arr.Count; i++)
                    if (arr[i] is JsonObject b) yield return (name, i, b);
    }

    public static (string Zone, int Index, JsonObject Block)? Find(JsonObject fields, string blockId) =>
        Blocks(fields).Cast<(string, int, JsonObject)?>().FirstOrDefault(b => b!.Value.Item3["id"]?.ToString() == blockId);

    public static string NewBlockId(JsonObject fields)
    {
        var used = Blocks(fields).Select(b => b.Block["id"]?.ToString()).ToHashSet();
        for (var n = used.Count + 1; ; n++)
            if (!used.Contains($"b{n}")) return $"b{n}";
    }
}
