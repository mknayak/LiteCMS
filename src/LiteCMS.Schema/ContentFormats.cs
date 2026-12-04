using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiteCMS.Schema;

/// <summary>
/// The allowed shapes of text content, enforced at save. A string field declares <c>"x-format"</c>:
/// <list type="bullet">
/// <item><c>plain</c> (the default): plain text. No markup, no tags.</item>
/// <item><c>rich</c>: the small Markdown subset (## to ####, lists, **bold**, *italic*, [links](/url), &gt; quotes, `code`)
/// plus these HTML tags with no attributes: p, h2, h3, h4, ul, ol, li, strong, em, blockquote, code, pre, br; and a with href only.</item>
/// <item><c>link</c>: an https URL, a site path (/about), #anchor or mailto:. Same rule as <c>"format": "uri"</c>.</item>
/// </list>
/// Nothing carries presentation: no style, class or id attributes, no script, iframe, img or h1 tags.
/// Looks come from the site theme and from a block's <c>variant</c>, chosen from the component's <c>x-variants</c>.
/// </summary>
public static partial class ContentFormats
{
    public const string Plain = "plain", Rich = "rich", Link = "link";
    public static readonly string[] All = [Plain, Rich, Link];

    public static readonly HashSet<string> RichTags = new(StringComparer.OrdinalIgnoreCase)
        { "p", "h2", "h3", "h4", "ul", "ol", "li", "a", "strong", "em", "blockquote", "code", "pre", "br" };

    /// <summary>Block keys allowed on a page block. Anything else (style, class, css…) is refused.</summary>
    public static readonly HashSet<string> BlockKeys = new(StringComparer.Ordinal) { "id", "type", "inline", "ref", "pinned_version", "variant" };

    /// <summary>Schema property names that would smuggle presentation into content.</summary>
    public static readonly HashSet<string> PresentationNames = new(StringComparer.OrdinalIgnoreCase)
        { "style", "styles", "class", "classname", "css", "inline_style", "inlinestyle" };

    /// <summary>The format of a string property: x-format, else link for format uri, else plain.</summary>
    public static string FormatOf(JsonObject property) =>
        property["x-format"]?.ToString() is string f && All.Contains(f) ? f
        : property["format"]?.ToString() == "uri" ? Link
        : Plain;

    /// <summary>Problems with a value for the given format, each a sentence the AI can act on. Empty when fine.</summary>
    public static List<string> Check(string format, string value) => format switch
    {
        Rich => CheckRich(value),
        Link => LinkProblem(value) is string p ? [p] : [],
        _ => CheckPlain(value),
    };

    public static List<string> CheckPlain(string s)
    {
        var problems = new List<string>();
        if (AnyTag().IsMatch(s) || s.Contains("<!--", StringComparison.Ordinal))
            problems.Add("is plain text; remove the HTML tags (this field takes words only, and the theme handles the look).");
        if (ControlChars().IsMatch(s)) problems.Add("contains control characters; remove them.");
        return problems;
    }

    public static List<string> CheckRich(string s)
    {
        var problems = new List<string>();
        if (s.Contains("<!--", StringComparison.Ordinal)) problems.Add("contains an HTML comment; remove it.");
        foreach (Match m in AnyTag().Matches(s))
        {
            var name = m.Groups["name"].Value.ToLowerInvariant();
            var attrs = m.Groups["attrs"].Value.Trim().TrimEnd('/').Trim();
            if (name == "h1") { problems.Add("uses <h1>; the page title is the only h1. Start sections at <h2> (or ##)."); continue; }
            if (!RichTags.Contains(name))
            {
                problems.Add($"uses <{name}>, which rich text does not allow. Allowed: {string.Join(", ", RichTags)}." +
                    (name is "img" or "picture" or "video" or "iframe" ? " Put media in its own block (Image, Carousel) instead." : ""));
                continue;
            }
            if (m.Value.StartsWith("</", StringComparison.Ordinal) || attrs.Length == 0) continue;
            if (name != "a") { problems.Add($"<{name}> has attributes ({Short(attrs)}); rich text tags take none. Styling comes from the theme or a block variant."); continue; }
            var href = HrefOnly().Match(attrs);
            if (!href.Success) { problems.Add($"<a> may only carry href (found {Short(attrs)}); no style, class, target or event attributes."); continue; }
            if (LinkProblem(System.Net.WebUtility.HtmlDecode(href.Groups["url"].Value)) is string lp) problems.Add($"link {Short(href.Groups["url"].Value)} {lp}");
        }
        foreach (Match m in MarkdownLink().Matches(s))
            if (LinkProblem(m.Groups["url"].Value) is string lp) problems.Add($"link {Short(m.Groups["url"].Value)} {lp}");
        if (MarkdownH1().IsMatch(s)) problems.Add("has a level-1 heading (# ); the page title is the only h1. Use ## for sections.");
        if (ControlChars().IsMatch(s)) problems.Add("contains control characters; remove them.");
        return problems.Distinct().ToList();
    }

    /// <summary>Null when the link is allowed; otherwise why not.</summary>
    public static string? LinkProblem(string url)
    {
        var u = url.Trim();
        if (u.Length == 0) return "is empty.";
        if (u.StartsWith("//", StringComparison.Ordinal)) return "is protocol-relative; write https://… in full.";
        if (u.StartsWith('/') || u.StartsWith('#')) return null;
        if (u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(u, UriKind.Absolute, out var parsed) && parsed.Host.Length > 0 ? null : "is not a valid https URL.";
        if (u.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) return u.Contains('@') ? null : "is not a valid mailto: address.";
        if (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return "uses http; links must use https:// (or a site path like /about).";
        return "is not allowed; links must be https://…, a site path like /about, #anchor or mailto:.";
    }

    private static string Short(string s) => s.Length > 60 ? s[..57] + "…" : s;

    [GeneratedRegex(@"</?(?<name>[a-zA-Z][a-zA-Z0-9-]*)(?<attrs>(?:\s[^<>]*)?/?)>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"^\s*href\s*=\s*(""(?<url>[^""]*)""|'(?<url>[^']*)')\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HrefOnly();

    [GeneratedRegex(@"\]\((?<url>[^)\s]*)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"(?m)^#\s")]
    private static partial Regex MarkdownH1();

    [GeneratedRegex(@"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F]")]
    private static partial Regex ControlChars();
}
