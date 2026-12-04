using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiteCMS.Core;

namespace LiteCMS.Schema;

/// <summary>A zone declared by a page schema: which components it accepts and how many blocks.</summary>
public sealed record ZoneRule(string Name, IReadOnlyList<string> Allow, int Max);

/// <summary>
/// A parsed LiteCMS schema: a JSON Schema subset (type, properties, required, items, enum,
/// min/maxLength, minimum/maximum, min/maxItems, pattern, format) plus extensions:
/// <c>x-zones</c> (page zones), <c>x-ref</c> (property holds a reference) and <c>x-search</c> (indexing mark).
/// </summary>
public sealed class SchemaDocument
{
    public JsonObject Root { get; }
    public IReadOnlyDictionary<string, ZoneRule> Zones { get; }

    private SchemaDocument(JsonObject root, IReadOnlyDictionary<string, ZoneRule> zones)
    {
        Root = root;
        Zones = zones;
    }

    public static SchemaDocument Parse(string json)
    {
        var root = Json.ParseObject(json);
        var problems = Lint(root);
        if (problems.Count > 0)
            throw CmsException.Invalid("Schema document is not valid.", "Fix the listed problems and save again.", problems);
        return new SchemaDocument(root, ReadZones(root));
    }

    /// <summary>Looks a block of this component may pick (x-variants). Empty: the component has one look.</summary>
    public IReadOnlyList<string> Variants =>
        (Root["x-variants"] as JsonArray)?.Select(v => v!.ToString()).ToList() ?? [];

    public IEnumerable<string> PropertyNames =>
        (Root["properties"] as JsonObject)?.Select(p => p.Key) ?? [];

    /// <summary>A short machine-friendly outline for the AI client: fields, types, required, zones.</summary>
    public JsonObject Outline()
    {
        var o = new JsonObject();
        var req = RequiredOf(Root);
        var fields = new JsonObject();
        if (Root["properties"] is JsonObject props)
            foreach (var (name, node) in props)
            {
                if (node is not JsonObject p) continue;
                var f = new JsonObject { ["type"] = TypeName(p) };
                if (req.Contains(name)) f["required"] = true;
                if (p["description"] is JsonNode d) f["description"] = d.DeepClone();
                if (p["maxLength"] is JsonNode ml) f["maxLength"] = ml.DeepClone();
                if (p["type"]?.ToString() == "string" && p["enum"] is null) f["format"] = ContentFormats.FormatOf(p);
                if (p["enum"] is JsonArray en) f["enum"] = en.DeepClone();
                fields[name] = f;
            }
        o["fields"] = fields;
        if (Variants.Count > 0) o["variants"] = new JsonArray(Variants.Select(v => (JsonNode)v!).ToArray());
        if (Zones.Count > 0)
        {
            var z = new JsonObject();
            foreach (var zone in Zones.Values)
                z[zone.Name] = new JsonObject { ["allow"] = new JsonArray(zone.Allow.Select(a => (JsonNode)a!).ToArray()), ["max"] = zone.Max };
            o["zones"] = z;
        }
        return o;
    }

    private static string TypeName(JsonObject p) =>
        p["x-ref"] is not null ? "ref" : p["type"]?.ToString() ?? "any";

    private static IReadOnlyDictionary<string, ZoneRule> ReadZones(JsonObject root)
    {
        var result = new Dictionary<string, ZoneRule>(StringComparer.Ordinal);
        if (root["x-zones"] is not JsonObject zones) return result;
        foreach (var (name, node) in zones)
        {
            if (node is not JsonObject z) continue;
            var allow = (z["allow"] as JsonArray)?.Select(a => a!.GetValue<string>()).ToList() ?? [];
            var max = z["max"]?.GetValue<int>() ?? 50;
            result[name] = new ZoneRule(name, allow, max);
        }
        return result;
    }

    internal static HashSet<string> RequiredOf(JsonObject s) =>
        (s["required"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];

    private static readonly HashSet<string> Types = ["object", "array", "string", "number", "integer", "boolean"];

    /// <summary>Structural checks on a schema document (for developers saving a schema).</summary>
    public static List<string> Lint(JsonObject root)
    {
        var problems = new List<string>();
        if (root["type"]?.ToString() != "object") problems.Add("$: root 'type' must be \"object\".");
        LintNode("$", root, problems, 0);

        if (root["x-variants"] is JsonNode xv &&
            (xv is not JsonArray va || va.Count == 0 || va.Any(v => v?.GetValueKind() != System.Text.Json.JsonValueKind.String || !Regex.IsMatch(v.GetValue<string>(), "^[a-z][a-z0-9-]*$"))))
            problems.Add("$.x-variants: must be a non-empty list of lower-case variant names, e.g. [\"default\", \"dark\"].");

        if (root["x-zones"] is JsonNode xz)
        {
            if (xz is not JsonObject zones) problems.Add("$.x-zones: must be an object of zone name → { allow, max }.");
            else
            {
                if (root["properties"] is JsonObject props && props.ContainsKey("zones"))
                    problems.Add("$.properties.zones: 'zones' is reserved for x-zones; rename the property.");
                foreach (var (name, z) in zones)
                {
                    if (!Regex.IsMatch(name, "^[a-z][a-z0-9_]*$")) problems.Add($"$.x-zones.{name}: zone names are lower-case identifiers.");
                    if (z is not JsonObject zo || zo["allow"] is not JsonArray allow || allow.Count == 0)
                        problems.Add($"$.x-zones.{name}: needs a non-empty 'allow' list of component keys.");
                    else if (zo["max"] is JsonNode m && (m.GetValueKind() != System.Text.Json.JsonValueKind.Number || m.GetValue<int>() < 1))
                        problems.Add($"$.x-zones.{name}.max: must be a positive integer.");
                }
            }
        }
        return problems;
    }

    private static void LintNode(string path, JsonObject node, List<string> problems, int depth)
    {
        if (depth > 8) { problems.Add($"{path}: nesting deeper than 8 levels."); return; }
        var type = node["type"]?.ToString();
        if (node["x-ref"] is JsonNode xr)
        {
            if (xr is not JsonObject) problems.Add($"{path}.x-ref: must be an object, e.g. {{ \"kind\": \"media\" }}.");
            return;
        }
        if (type is null) problems.Add($"{path}: missing 'type'.");
        if (node["x-format"] is JsonNode xf)
        {
            if (type != "string") problems.Add($"{path}.x-format: only string fields take a format.");
            else if (!ContentFormats.All.Contains(xf.ToString())) problems.Add($"{path}.x-format: must be one of {string.Join(", ", ContentFormats.All)}.");
        }
        else if (!Types.Contains(type)) problems.Add($"{path}: unknown type '{type}'.");
        if (node["x-search"] is JsonNode xs && xs.ToString() is var mark && mark is not ("title" or "body" or "keyword" or "facet" or "none"))
            problems.Add($"{path}.x-search: must be one of title, body, keyword, facet, none.");

        if (type == "object" && node["properties"] is JsonNode pn)
        {
            if (pn is not JsonObject props) { problems.Add($"{path}.properties: must be an object."); return; }
            foreach (var (name, child) in props)
            {
                if (ContentFormats.PresentationNames.Contains(name) && (child as JsonObject)?["enum"] is null)
                    problems.Add($"{path}.{name}: content carries no styling. Declare looks as \"x-variants\" on the component (e.g. [\"default\", \"dark\"]) and authors pick a block variant.");
                if (child is JsonObject co) LintNode($"{path}.{name}", co, problems, depth + 1);
                else problems.Add($"{path}.{name}: property definition must be an object.");
            }
            foreach (var r in RequiredOf(node))
                if (!props.ContainsKey(r)) problems.Add($"{path}.required: '{r}' is not a declared property.");
        }
        if (type == "array")
        {
            if (node["items"] is JsonObject items) LintNode($"{path}[]", items, problems, depth + 1);
            else problems.Add($"{path}.items: arrays need an 'items' schema.");
        }
    }
}

/// <summary>
/// Site schemas that extend a global one: <c>{ "x-extends": "Article", "properties": { ... } }</c>.
/// The stored version is flattened (base + own), so validation and publishing never chase bases at runtime.
/// The site's own part is kept under <c>x-own</c>, so a new global version can be re-applied to every site that extends it.
/// Sites may add properties, required fields and zones (or more components in a base zone), never remove or redefine the base's.
/// </summary>
public static class SchemaExtension
{
    public static string? BaseKey(JsonObject json) => json["x-extends"] switch
    {
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => v.GetValue<string>(),
        JsonObject o => o["key"]?.ToString(),
        _ => null,
    };

    /// <summary>The site's own part of a flattened document (or the document itself if it was never flattened).</summary>
    public static JsonObject Own(JsonObject json) => (json["x-own"] as JsonObject)?.DeepClone().AsObject() ?? json.DeepClone().AsObject();

    public static JsonObject Flatten(JsonObject own, JsonObject baseJson, string baseKey, int baseVersion)
    {
        if (SchemaExtension.BaseKey(baseJson) is not null)
            throw CmsException.Invalid($"'{baseKey}' itself extends another schema; extend one level only.");
        var problems = new List<string>();
        var merged = baseJson.DeepClone().AsObject();
        merged.Remove("x-own");
        var baseProps = merged["properties"] as JsonObject ?? [];
        merged["properties"] = baseProps;
        if (own["properties"] is JsonObject ownProps)
            foreach (var (name, def) in ownProps)
            {
                if (baseProps.ContainsKey(name)) problems.Add($"$.properties.{name}: already defined by {baseKey}; sites can add fields, not redefine them.");
                else baseProps[name] = def?.DeepClone();
            }
        var required = SchemaDocument.RequiredOf(merged);
        foreach (var r in SchemaDocument.RequiredOf(own)) required.Add(r);
        if (required.Count > 0) merged["required"] = new JsonArray(required.Order(StringComparer.Ordinal).Select(r => (JsonNode)r!).ToArray());

        if (own["x-zones"] is JsonObject ownZones)
        {
            var zones = merged["x-zones"] as JsonObject ?? [];
            merged["x-zones"] = zones;
            foreach (var (name, z) in ownZones)
            {
                if (z is not JsonObject zo) continue;
                if (zones[name] is JsonObject bz)
                {
                    // Same zone: may allow more components and raise max, never fewer.
                    var allow = (bz["allow"] as JsonArray ?? []).Select(a => a!.ToString()).ToList();
                    foreach (var a in (zo["allow"] as JsonArray ?? []).Select(a => a!.ToString())) if (!allow.Contains(a)) allow.Add(a);
                    bz["allow"] = new JsonArray(allow.Select(a => (JsonNode)a!).ToArray());
                    if (zo["max"] is JsonNode m && bz["max"] is JsonNode bm && m.GetValue<int>() < bm.GetValue<int>())
                        problems.Add($"$.x-zones.{name}.max: can't be lower than {baseKey}'s {bm.GetValue<int>()}.");
                    else if (zo["max"] is JsonNode m2) bz["max"] = m2.GetValue<int>();
                }
                else zones[name] = zo.DeepClone();
            }
        }
        foreach (var key in new[] { "title", "description" })
            if (own[key] is JsonNode n) merged[key] = n.DeepClone();
        if (problems.Count > 0) throw CmsException.Invalid($"This schema can't extend {baseKey}.", "Fix the listed problems.", problems);

        var ownCopy = own.DeepClone().AsObject();
        ownCopy["x-extends"] = baseKey;
        merged["x-extends"] = new JsonObject { ["key"] = baseKey, ["version"] = baseVersion };
        merged["x-own"] = ownCopy;
        return merged;
    }
}
