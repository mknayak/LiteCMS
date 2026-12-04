using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LiteCMS.Core;
using LiteCMS.Workflow;

namespace LiteCMS.Services.Review;

public sealed record PreferredTerm(string Use, string Not);

/// <summary>A fact from a policy source that code can check: "Team plan price" = "$12" (per author per month), valid until a date.</summary>
public sealed record KeyFact(string Fact, string Value, string? Unit = null, DateTimeOffset? ValidUntil = null, string? Source = null, IReadOnlyList<string>? Match = null)
{
    public IReadOnlyList<string> Phrases => Match is { Count: > 0 } m ? m : [Fact];
}

public sealed record Passage(string Source, string Text);
public sealed record StandardSource(string Name, string Kind, string Text);

/// <summary>
/// One prepared standards version (brand or policy): short numbered rules, code-checked lists, key facts and
/// ~300-word passages. Prepared once when an Admin proposes it; reviews only ever use this form.
/// </summary>
public sealed record StandardsBody(
    IReadOnlyList<string> Rules,
    IReadOnlyList<PreferredTerm> PreferredTerms,
    IReadOnlyList<string> BannedTerms,
    IReadOnlyList<string> Names,
    IReadOnlyList<string> Domains,
    IReadOnlyList<KeyFact> KeyFacts,
    IReadOnlyList<StandardSource> Sources,
    IReadOnlyList<Passage> Passages)
{
    public static readonly StandardsBody Empty = new([], [], [], [], [], [], [], []);

    public int PromptTokens => (Rules.Sum(r => r.Length + 6) + 200) / 4;

    public JsonObject ToJson() => new()
    {
        ["rules"] = Arr(Rules),
        ["preferred_terms"] = new JsonArray(PreferredTerms.Select(t => (JsonNode)new JsonObject { ["use"] = t.Use, ["not"] = t.Not }).ToArray()),
        ["banned_terms"] = Arr(BannedTerms),
        ["names"] = Arr(Names),
        ["domains"] = Arr(Domains),
        ["key_facts"] = new JsonArray(KeyFacts.Select(f => (JsonNode)new JsonObject
        {
            ["fact"] = f.Fact, ["value"] = f.Value, ["unit"] = f.Unit, ["valid_until"] = f.ValidUntil?.ToString("o"), ["source"] = f.Source,
            ["match"] = f.Match is null ? null : Arr(f.Match),
        }).ToArray()),
        ["sources"] = new JsonArray(Sources.Select(s => (JsonNode)new JsonObject { ["name"] = s.Name, ["kind"] = s.Kind, ["text"] = s.Text }).ToArray()),
        ["passages"] = new JsonArray(Passages.Select(p => (JsonNode)new JsonObject { ["source"] = p.Source, ["text"] = p.Text }).ToArray()),
        ["prompt_tokens"] = PromptTokens,
    };

    public static StandardsBody Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        JsonObject o;
        try { o = Json.ParseObject(json); } catch { return Empty; }
        return FromJson(o);
    }

    public static StandardsBody FromJson(JsonObject o) => new(
        Strs(o["rules"]),
        (o["preferred_terms"] as JsonArray ?? []).OfType<JsonObject>().Where(t => t["use"] is not null && t["not"] is not null)
            .Select(t => new PreferredTerm(t["use"]!.ToString(), t["not"]!.ToString())).ToList(),
        Strs(o["banned_terms"]), Strs(o["names"]), Strs(o["domains"]),
        (o["key_facts"] as JsonArray ?? []).OfType<JsonObject>().Where(f => f["fact"] is not null && f["value"] is not null)
            .Select(f => new KeyFact(f["fact"]!.ToString(), f["value"]!.ToString(), f["unit"]?.ToString(),
                DateTimeOffset.TryParse(f["valid_until"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var vu) ? vu : null,
                f["source"]?.ToString(), f["match"] is JsonArray m ? Strs(m) : null)).ToList(),
        (o["sources"] as JsonArray ?? []).OfType<JsonObject>().Select(s => new StandardSource(s["name"]?.ToString() ?? "source", s["kind"]?.ToString() ?? "policy", s["text"]?.ToString() ?? "")).ToList(),
        (o["passages"] as JsonArray ?? []).OfType<JsonObject>().Select(p => new Passage(p["source"]?.ToString() ?? "", p["text"]?.ToString() ?? "")).ToList());

    private static List<string> Strs(JsonNode? n) => n is JsonArray a ? a.Select(x => x?.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).ToList() : [];
    private static JsonArray Arr(IEnumerable<string> xs) => new(xs.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());

    /// <summary>Merges brand and policy versions into what one review uses.</summary>
    public static StandardsBody Merge(StandardsBody a, StandardsBody b) => new(
        a.Rules.Concat(b.Rules).ToList(), a.PreferredTerms.Concat(b.PreferredTerms).ToList(), a.BannedTerms.Concat(b.BannedTerms).Distinct().ToList(),
        a.Names.Concat(b.Names).Distinct().ToList(), a.Domains.Concat(b.Domains).Distinct().ToList(), a.KeyFacts.Concat(b.KeyFacts).ToList(),
        a.Sources.Concat(b.Sources).ToList(), a.Passages.Concat(b.Passages).ToList());
}

/// <summary>
/// Turns what an Admin uploads (guides, term lists, policy documents) into the prepared form, by code.
/// Admins read and edit the result before it can be activated; an AI assistant (Studio) can also write the rules directly.
/// </summary>
public static partial class StandardsPreparer
{
    public const int PassageWords = 300;

    public static StandardsBody Prepare(StandardsBody given)
    {
        var guideText = string.Join("\n", given.Sources.Where(s => s.Kind is "guide" or "terms").Select(s => s.Text));
        var policyText = given.Sources.Where(s => s.Kind is "policy").ToList();

        var rules = given.Rules.Count > 0 ? given.Rules : RulesFrom(guideText);
        var preferred = given.PreferredTerms.Count > 0 ? given.PreferredTerms : PreferredFrom(guideText);
        var banned = given.BannedTerms.Count > 0 ? given.BannedTerms : BannedFrom(guideText);
        var facts = given.KeyFacts.Count > 0 ? given.KeyFacts : policyText.SelectMany(s => FactsFrom(s.Name, s.Text)).Take(200).ToList();
        var passages = policyText.SelectMany(s => Split(s.Name, s.Text)).ToList();
        return given with { Rules = rules.Take(60).ToList(), PreferredTerms = preferred, BannedTerms = banned, KeyFacts = facts, Passages = passages };
    }

    /// <summary>Bullets, numbered lines and short imperative sentences become numbered rules.</summary>
    public static List<string> RulesFrom(string guide)
    {
        var rules = new List<string>();
        foreach (var raw in guide.Replace("\r", "").Split('\n'))
        {
            var line = BulletPrefix().Replace(raw.Trim(), "").Trim();
            if (line.Length < 8 || line.EndsWith(':')) continue;
            if (line.StartsWith('#')) continue;
            foreach (var sentence in Regex.Split(line, @"(?<=[.!?])\s+").Select(x => x.Trim()).Where(x => x.Length >= 8))
                rules.Add(sentence.Length <= 220 ? sentence : sentence[..217] + "…");
        }
        return rules.Distinct(StringComparer.OrdinalIgnoreCase).Take(40).ToList();
    }

    /// <summary>"Say LiteCMS, not Lite CMS" / "Use X instead of Y" / "X (not Y)".</summary>
    public static List<PreferredTerm> PreferredFrom(string guide) =>
        PreferredPattern().Matches(guide).Select(m => new PreferredTerm(Clean(m.Groups["use"].Value), Clean(m.Groups["not"].Value)))
            .Where(t => t.Use.Length > 0 && t.Not.Length > 0 && t.Use.Length < 60 && t.Not.Length < 60 && !t.Use.Equals(t.Not, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(t => t.Not.ToLowerInvariant()).ToList();

    public static List<string> BannedFrom(string guide) =>
        BannedPattern().Matches(guide).Select(m => Clean(m.Groups["t"].Value)).Where(t => t.Length is > 1 and < 60).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>"Team plan price: $12 per author per month (until 2027-06-30)".</summary>
    public static IEnumerable<KeyFact> FactsFrom(string source, string text)
    {
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var m = FactLine().Match(BulletPrefix().Replace(raw.Trim(), ""));
            if (!m.Success) continue;
            var value = FigurePattern().Match(m.Groups["v"].Value);
            if (!value.Success) continue;
            var rest = m.Groups["v"].Value[(value.Index + value.Length)..].Trim();
            DateTimeOffset? until = null;
            var u = UntilPattern().Match(rest);
            if (u.Success && DateTimeOffset.TryParse(u.Groups["d"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) { until = d; rest = rest[..u.Index].Trim(); }
            yield return new KeyFact(m.Groups["k"].Value.Trim(), value.Value.Trim(), rest.Trim(' ', '(', ')', ',', '.').NullIfEmpty(), until, source);
        }
    }

    /// <summary>Paragraph-aware passages of about <see cref="PassageWords"/> words.</summary>
    public static IEnumerable<Passage> Split(string source, string text)
    {
        var sb = new StringBuilder();
        var words = 0;
        foreach (var para in Regex.Split(text.Replace("\r", ""), @"\n\s*\n"))
        {
            var p = para.Trim();
            if (p.Length == 0) continue;
            var n = p.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
            if (words > 0 && words + n > PassageWords) { yield return new Passage(source, sb.ToString().Trim()); sb.Clear(); words = 0; }
            sb.AppendLine(p).AppendLine();
            words += n;
        }
        if (words > 0) yield return new Passage(source, sb.ToString().Trim());
    }

    private static string Clean(string s) => s.Trim().Trim('"', '“', '”', '\'', '‘', '’', '.', ',', ';').Trim();
    private static string? NullIfEmpty(this string s) => s.Length == 0 ? null : s;

    [GeneratedRegex(@"^([-*•]|\d+[.)])\s+")] private static partial Regex BulletPrefix();
    [GeneratedRegex(@"(?:say|use|write)\s+[""“']?(?<use>[^""”',.\n]{1,50}?)[""”']?,?\s+(?:not|instead of|rather than)\s+[""“']?(?<not>[^""”'.,;\n]{1,50})", RegexOptions.IgnoreCase)] private static partial Regex PreferredPattern();
    [GeneratedRegex(@"(?:never (?:say|use|write)|avoid(?: the word| saying)?|don't (?:say|use|write)|do not (?:say|use|write)|banned:)\s+[""“']?(?<t>[^""”'.,;\n]{2,50})", RegexOptions.IgnoreCase)] private static partial Regex BannedPattern();
    [GeneratedRegex(@"^(?<k>[A-Za-z][^:]{2,60}):\s*(?<v>.*\d.*)$")] private static partial Regex FactLine();
    [GeneratedRegex(@"[$€£¥₹]\s?\d[\d,.]*|\d[\d,.]*\s?%|\d[\d,.]*")] internal static partial Regex FigurePattern();
    [GeneratedRegex(@"\(?\b(?:until|valid until|expires)\s+(?<d>\d{4}-\d{2}-\d{2})\)?", RegexOptions.IgnoreCase)] private static partial Regex UntilPattern();
}

/// <summary>Code checks against prepared standards: terms, key facts, and passage retrieval for claims.</summary>
public static partial class StandardsChecks
{
    public static List<ReviewCheck> Terms(StandardsBody std, string text)
    {
        var checks = new List<ReviewCheck>();
        if (std.PreferredTerms.Count > 0)
        {
            var wrong = std.PreferredTerms.Where(t => Contains(text, t.Not)).ToList();
            checks.Add(new ReviewCheck("Preferred terms", wrong.Count == 0,
                wrong.Count == 0 ? "House terms are used as the standards say." : string.Join(" ", wrong.Take(5).Select(t => $"Use \"{t.Use}\", not \"{t.Not}\".")),
                Deterministic: true));
        }
        if (std.BannedTerms.Count > 0)
        {
            var hit = std.BannedTerms.Where(t => Contains(text, t)).ToList();
            checks.Add(new ReviewCheck("Standards: banned terms", hit.Count == 0,
                hit.Count == 0 ? "No banned terms from the brand standards." : "Remove: " + string.Join(", ", hit.Take(5).Select(h => $"\"{h}\"")) + ".",
                Deterministic: true));
        }
        return checks;
    }

    public sealed record FactResult(string Claim, KeyFact Fact, bool Passed, string Evidence);

    /// <summary>
    /// Claims that name a key fact are settled by code: same value and still valid passes; a different value or an expired fact fails.
    /// Returns the results and the claims the table did not cover (those still go to the AI).
    /// </summary>
    public static (List<FactResult> Results, List<string> Uncovered) KeyFacts(StandardsBody std, IReadOnlyList<string> claims, DateTimeOffset now)
    {
        var results = new List<FactResult>();
        var uncovered = new List<string>();
        foreach (var claim in claims)
        {
            var fact = std.KeyFacts.FirstOrDefault(f => f.Phrases.Any(p => Contains(claim, p)));
            if (fact is null) { uncovered.Add(claim); continue; }
            var figures = StandardsPreparer.FigurePattern().Matches(claim).Select(m => Norm(m.Value)).ToList();
            var expected = Norm(fact.Value);
            if (fact.ValidUntil is { } vu && vu < now)
                results.Add(new(claim, fact, false, $"The key fact \"{fact.Fact}\" expired on {vu:yyyy-MM-dd}; a new {fact.Source ?? "policy"} version must be activated before this claim can pass."));
            else if (figures.Contains(expected) || Contains(claim, fact.Value))
                results.Add(new(claim, fact, true, $"Matches the key fact \"{fact.Fact}\": {fact.Value}{(fact.Unit is null ? "" : " " + fact.Unit)}."));
            else if (figures.Count > 0)
                results.Add(new(claim, fact, false, $"Says {string.Join(", ", figures)}; the key fact \"{fact.Fact}\" is {fact.Value}{(fact.Unit is null ? "" : " " + fact.Unit)}."));
            else uncovered.Add(claim); // names the fact but states no figure: let the AI judge it
        }
        return (results, uncovered);
    }

    /// <summary>The top passages for each claim (keyword overlap, figures weigh double). A claim with no match above the bar gets none.</summary>
    public static (List<Passage> Passages, List<string> Unsourced) Retrieve(IReadOnlyList<Passage> passages, IReadOnlyList<string> claims, int perClaim = 3, int max = 8)
    {
        var chosen = new List<Passage>();
        var unsourced = new List<string>();
        if (passages.Count == 0) return (chosen, claims.ToList());
        var indexed = passages.Select(p => (p, Tokens(p.Text))).ToList();
        foreach (var claim in claims)
        {
            var q = Tokens(claim);
            var ranked = indexed.Select(x => (x.p, Score: q.Sum(t => x.Item2.Contains(t) ? (char.IsDigit(t[0]) || "$€£¥₹".Contains(t[0]) ? 2 : 1) : 0)))
                .Where(x => x.Score >= 2).OrderByDescending(x => x.Score).Take(perClaim).Select(x => x.p).ToList();
            if (ranked.Count == 0) unsourced.Add(claim);
            chosen.AddRange(ranked);
        }
        return (chosen.Distinct().Take(max).ToList(), unsourced);
    }

    /// <summary>The top passages for a whole draft (new pages: no claim list yet).</summary>
    public static List<Passage> ForText(IReadOnlyList<Passage> passages, string text, int max = 6)
    {
        var q = Tokens(text);
        return passages.Select(p => (p, Score: Tokens(p.Text).Count(q.Contains))).Where(x => x.Score >= 3)
            .OrderByDescending(x => x.Score).Take(max).Select(x => x.p).ToList();
    }

    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "the", "and", "for", "with", "that", "this", "from", "are", "was", "you", "your", "our", "has", "have", "its", "into", "per", "all",
        "can", "will", "not", "but", "they", "their", "them", "who", "what", "when", "where", "how", "more", "most", "any", "each", "also",
    };

    private static HashSet<string> Tokens(string text) =>
        TokenPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value.TrimEnd('.', ',')).Where(t => t.Length >= 3 || char.IsDigit(t[0]) || "$€£¥₹".Contains(t[0]))
            .Where(t => !Stop.Contains(t)).ToHashSet();

    private static bool Contains(string text, string phrase) =>
        phrase.Length > 0 && Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(phrase)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase);

    private static string Norm(string figure) => Regex.Replace(figure, @"[\s,]", "").TrimEnd('.').ToLowerInvariant();

    [GeneratedRegex(@"[$€£¥₹]?\d[\d,.]*%?|[\p{L}][\p{L}\p{N}'-]*")] private static partial Regex TokenPattern();
}
