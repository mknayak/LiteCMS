using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LiteCMS.Workflow;

/// <summary>What kind of difference a change is. A version runs the checks of every class it contains.</summary>
public enum ChangeClass
{
    NoChange, MinorText, TextWithClaim, LargerText, LinkChange, MetaChange, UrlChange, ImageChange,
    ReorderOrVariant, BlockRemoved, BlockAdded, BriefChanged, NewPage, SharedItem,
}

/// <summary>One detected difference: its class, where (field:x, block:id, meta:title…) and a one-line detail.</summary>
public sealed record ChangeFinding(ChangeClass Class, string Unit, string Detail);

/// <summary>A version as the classifier sees it. Fields are the content JSON; meta and brief are compared by value.</summary>
public sealed record ChangeSnapshot(JsonObject Fields, string? Title, string? Description, string? Url, string BriefHash);

/// <summary>Site rules the classifier needs.</summary>
public sealed record ChangeRules(int MinorEditWords = 30, IReadOnlyList<string>? Names = null, IReadOnlyList<string>? AllowedDomains = null, string? SiteHost = null);

/// <summary>
/// Every difference between a version and its baseline (the live version), classified by code.
/// Classifying costs no tokens; it decides which AI checks run and on which parts of the page.
/// </summary>
public sealed record ChangeSet(
    bool HasBaseline,
    IReadOnlyList<ChangeFinding> Findings,
    int WordsChanged,
    int TotalWords,
    IReadOnlyList<string> ChangedUnits,
    IReadOnlyList<string> ClaimSentences,
    IReadOnlyList<string> UnknownLinks)
{
    public IReadOnlyList<ChangeClass> Classes => Findings.Select(f => f.Class).Distinct().OrderBy(c => c).ToList();
    public bool Has(ChangeClass c) => Findings.Any(f => f.Class == c);

    /// <summary>A one-line description for people: "Text edit with a claim: a new price in block b3".</summary>
    public string Describe() => Findings.Count == 0 ? "No change from the live version"
        : string.Join("; ", Findings.GroupBy(f => f.Class).Select(g => $"{Label(g.Key)}: {string.Join(", ", g.Select(f => f.Detail).Distinct().Take(3))}"));

    public static string Label(ChangeClass c) => c switch
    {
        ChangeClass.NoChange => "No change",
        ChangeClass.MinorText => "Minor text edit",
        ChangeClass.TextWithClaim => "Text edit with a claim",
        ChangeClass.LargerText => "Larger text edit",
        ChangeClass.LinkChange => "Link added or changed",
        ChangeClass.MetaChange => "Meta change",
        ChangeClass.UrlChange => "URL change",
        ChangeClass.ImageChange => "Image change",
        ChangeClass.ReorderOrVariant => "Reorder or variant change",
        ChangeClass.BlockRemoved => "Block removed",
        ChangeClass.BlockAdded => "Block added",
        ChangeClass.BriefChanged => "Brief changed",
        ChangeClass.NewPage => "New page",
        ChangeClass.SharedItem => "Shared item change",
        _ => c.ToString(),
    };
}

/// <summary>How much of the page an AI check sees.</summary>
public enum ReviewScopeKind { None, Changed, Outline, Full }

/// <summary>Which AI checks a change set calls for, on what, and why the others were skipped.</summary>
public sealed record ReviewPlan(
    ReviewScopeKind Intent,
    ReviewScopeKind Brand,
    ReviewScopeKind Policy,
    IReadOnlyList<string> Units,
    IReadOnlyList<string> ClaimSentences,
    IReadOnlyList<(string Check, string Why)> Skipped,
    IReadOnlyList<string> Floors)
{
    public bool UsesAi => Intent != ReviewScopeKind.None || Brand != ReviewScopeKind.None || Policy != ReviewScopeKind.None;
    public ReviewScopeKind For(ReviewDimension d) => d switch
    {
        ReviewDimension.Intent => Intent, ReviewDimension.Brand => Brand, ReviewDimension.Policy => Policy, _ => ReviewScopeKind.Full,
    };
}

public static partial class ChangeClassifier
{
    /// <summary>Compares <paramref name="current"/> with <paramref name="baseline"/> (null: never published → new page).</summary>
    public static ChangeSet Classify(ChangeSnapshot? baseline, ChangeSnapshot current, ChangeRules rules, bool isSharedItem = false, int cumulativeWords = 0)
    {
        var totalWords = Words(TextOf(current.Fields)).Count;
        if (baseline is null)
            return new ChangeSet(false, [new(ChangeClass.NewPage, "page", "no live version to compare with")], totalWords, totalWords, ["*"], [], []);

        var findings = new List<ChangeFinding>();
        var changed = new List<string>();
        var claims = new List<string>();
        var unknownLinks = new List<string>();
        var textUnits = new List<(string Unit, int Words)>();
        var words = 0;

        void CompareText(string unit, string label, JsonNode? before, JsonNode? after)
        {
            var (bt, bl, bi) = Split(before);
            var (at, al, ai) = Split(after);
            var any = false;
            if (bt != at)
            {
                var w = WordDiff(bt, at);
                if (w > 0)
                {
                    words += w;
                    textUnits.Add((unit, w));
                    any = true;
                    var newClaims = ClaimSentences(bt, at, rules.Names ?? []);
                    if (newClaims.Count > 0)
                    {
                        claims.AddRange(newClaims);
                        findings.Add(new(ChangeClass.TextWithClaim, unit, $"{Claimish(newClaims[0])} in {label}"));
                    }
                }
            }
            var added = al.Except(bl, StringComparer.Ordinal).ToList();
            if (added.Count > 0 || bl.Except(al, StringComparer.Ordinal).Any())
            {
                any = true;
                findings.Add(new(ChangeClass.LinkChange, unit, added.Count > 0 ? $"{added[0]} in {label}" : $"a link removed in {label}"));
                foreach (var l in added.Where(l => IsUnknownDomain(l, rules))) unknownLinks.Add(l);
            }
            if (!bi.SequenceEqual(ai))
            {
                any = true;
                findings.Add(new(ChangeClass.ImageChange, unit, $"image or alt text in {label}"));
            }
            if (any) changed.Add(unit);
        }

        // Top-level fields.
        var keys = baseline.Fields.Select(k => k.Key).Union(current.Fields.Select(k => k.Key)).Where(k => k != "zones").ToList();
        foreach (var k in keys)
        {
            var b = baseline.Fields[k];
            var a = current.Fields[k];
            if (JsonNode.DeepEquals(b, a)) continue;
            CompareText($"field:{k}", $"field '{k}'", b, a);
        }

        // Blocks: matched by id, then by content hash (so a block re-created with the same content is not "new").
        var bBlocks = Blocks(baseline.Fields);
        var aBlocks = Blocks(current.Fields);
        var bById = bBlocks.ToDictionary(b => b.Id);
        var bHashes = bBlocks.Select(b => b.Hash).ToHashSet();
        var aHashes = aBlocks.Select(b => b.Hash).ToHashSet();
        foreach (var blk in aBlocks)
        {
            if (bById.TryGetValue(blk.Id, out var old))
            {
                if (old.Hash != blk.Hash) CompareText($"block:{blk.Id}", $"{blk.Type} {blk.Id}", old.Content, blk.Content);
                if (old.Variant != blk.Variant)
                    findings.Add(new(ChangeClass.ReorderOrVariant, $"block:{blk.Id}", $"{blk.Type} {blk.Id} variant {old.Variant ?? "default"} → {blk.Variant ?? "default"}"));
            }
            else if (!bHashes.Contains(blk.Hash))
            {
                findings.Add(new(ChangeClass.BlockAdded, $"block:{blk.Id}", $"{blk.Type} {blk.Id}"));
                changed.Add($"block:{blk.Id}");
                var (t, l, _) = Split(blk.Content);
                var w = Words(t).Count;
                words += w;
                var newClaims = ClaimSentences("", t, rules.Names ?? []);
                claims.AddRange(newClaims);
                foreach (var link in l.Where(x => IsUnknownDomain(x, rules))) unknownLinks.Add(link);
            }
        }
        var aIds = aBlocks.Select(b => b.Id).ToHashSet();
        foreach (var old in bBlocks.Where(b => !aIds.Contains(b.Id) && !aHashes.Contains(b.Hash)))
            findings.Add(new(ChangeClass.BlockRemoved, $"block:{old.Id}", $"{old.Type} {old.Id}"));
        // Order: compare the sequence of blocks both versions share, zone by zone.
        foreach (var zone in aBlocks.Select(b => b.Zone).Distinct())
        {
            var common = aBlocks.Where(b => b.Zone == zone).Select(b => b.Hash).Where(bHashes.Contains).ToList();
            var before = bBlocks.Where(b => b.Zone == zone).Select(b => b.Hash).Where(common.Contains).ToList();
            if (!common.SequenceEqual(before)) findings.Add(new(ChangeClass.ReorderOrVariant, $"zone:{zone}", $"blocks reordered in {zone}"));
        }

        // Meta.
        foreach (var (name, b, a) in new[] { ("title", baseline.Title, current.Title), ("description", baseline.Description, current.Description) })
        {
            if (Norm(b) == Norm(a)) continue;
            findings.Add(new(ChangeClass.MetaChange, $"meta:{name}", $"meta {name}"));
            changed.Add($"meta:{name}");
            words += WordDiff(b ?? "", a ?? "");
            var c = ClaimSentences(b ?? "", a ?? "", rules.Names ?? []);
            if (c.Count > 0) { claims.AddRange(c); findings.Add(new(ChangeClass.TextWithClaim, $"meta:{name}", $"{Claimish(c[0])} in meta {name}")); }
        }
        if (baseline.Url is not null && current.Url is not null && !string.Equals(baseline.Url, current.Url, StringComparison.OrdinalIgnoreCase))
            findings.Add(new(ChangeClass.UrlChange, "meta:url", $"{baseline.Url} → {current.Url}"));
        if (baseline.BriefHash != current.BriefHash) findings.Add(new(ChangeClass.BriefChanged, "brief", "the brief was edited"));

        // Text edits: minor or larger, judged on words changed since the last AI-reviewed version too.
        var counted = Math.Max(words, cumulativeWords);
        foreach (var (unit, w) in textUnits)
            if (!findings.Any(f => f.Unit == unit && f.Class == ChangeClass.TextWithClaim))
                findings.Add(new(counted > rules.MinorEditWords ? ChangeClass.LargerText : ChangeClass.MinorText, unit, $"{w} word{(w == 1 ? "" : "s")} in {unit.Split(':')[1]}"));
        if (counted > rules.MinorEditWords && textUnits.Count > 0 && !findings.Any(f => f.Class == ChangeClass.LargerText))
            findings.Add(new(ChangeClass.LargerText, textUnits[0].Unit, $"{counted} words changed since the last AI review"));
        if (isSharedItem && findings.Count > 0) findings.Add(new(ChangeClass.SharedItem, "item", "a shared item used by other pages"));

        return new ChangeSet(true, findings, words, totalWords, changed.Distinct().ToList(), claims.Distinct().Take(20).ToList(), unknownLinks.Distinct().ToList());
    }

    /// <summary>
    /// The AI checks a change set calls for. Floors hold whatever the site configures: a new page or brief change gets intent on the
    /// whole page, and any claim gets a policy check.
    /// </summary>
    public static ReviewPlan Plan(ChangeSet set, ReviewPolicy policy)
    {
        var skipped = new List<(string, string)>();
        var floors = new List<string>();
        if (!set.HasBaseline)
            return new ReviewPlan(ReviewScopeKind.Full, On(policy, ReviewDimension.Brand, ReviewScopeKind.Full, skipped),
                On(policy, ReviewDimension.Policy, ReviewScopeKind.Full, skipped), ["*"], set.ClaimSentences, skipped, floors);

        var intent = ReviewScopeKind.None;
        if (set.Has(ChangeClass.BriefChanged)) intent = ReviewScopeKind.Full;
        else if (set.Has(ChangeClass.BlockAdded) || set.Has(ChangeClass.BlockRemoved)
                 || (set.Has(ChangeClass.LargerText) && set.TotalWords > 0 && set.WordsChanged * 2 > set.TotalWords))
            intent = ReviewScopeKind.Outline;
        if (intent == ReviewScopeKind.None) skipped.Add(("Intent", "what the page covers did not change (no brief change, no blocks added or removed, under half the text edited)"));

        var brandNeeded = set.Has(ChangeClass.LargerText) || set.Has(ChangeClass.BlockAdded) || set.Has(ChangeClass.MetaChange);
        var brand = brandNeeded ? On(policy, ReviewDimension.Brand, ReviewScopeKind.Changed, skipped) : ReviewScopeKind.None;
        if (!brandNeeded) skipped.Add(("Brand", "no new or substantially rewritten text"));

        var policyNeeded = set.ClaimSentences.Count > 0 || set.UnknownLinks.Count > 0 || set.Has(ChangeClass.LargerText) || set.Has(ChangeClass.BlockAdded);
        var pol = ReviewScopeKind.None;
        if (policyNeeded)
        {
            pol = On(policy, ReviewDimension.Policy, ReviewScopeKind.Changed, skipped);
            if (pol == ReviewScopeKind.None && set.ClaimSentences.Count > 0)
            {
                pol = ReviewScopeKind.Changed; // floor: a new claim is always checked
                skipped.RemoveAll(s => s.Item1 == "Policy");
                floors.Add("A claim was added, so policy runs even though it is switched off for this site.");
            }
        }
        else skipped.Add(("Policy", "no claim signal, no unknown link domain and no larger rewrite"));
        if (intent == ReviewScopeKind.Full) floors.Add("The brief changed, so intent is checked on the whole page.");
        return new ReviewPlan(intent, brand, pol, set.ChangedUnits, set.ClaimSentences, skipped, floors);
    }

    private static ReviewScopeKind On(ReviewPolicy p, ReviewDimension d, ReviewScopeKind scope, List<(string, string)> skipped)
    {
        if (p.IsOn(d)) return scope;
        skipped.Add((d.ToString(), "switched off for this site"));
        return ReviewScopeKind.None;
    }

    /// <summary>Words added plus words removed between two texts (a multiset difference, so moves within a field are free).</summary>
    public static int WordDiff(string before, string after)
    {
        var b = Words(before).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var a = Words(after).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        var n = 0;
        foreach (var k in a.Keys.Union(b.Keys)) n += Math.Abs(a.GetValueOrDefault(k) - b.GetValueOrDefault(k));
        return n;
    }

    /// <summary>Words changed between two field sets (for the cumulative count since the last AI-reviewed version).</summary>
    public static int WordsBetween(JsonObject before, JsonObject after) => WordDiff(TextOf(before), TextOf(after));

    /// <summary>
    /// New or changed sentences that add a claim signal: digits, currency, %, dates, superlatives, negation or modal words,
    /// or a product/partner name. A signal counts only when the text gains it, so fixing a typo near a number is not a claim.
    /// </summary>
    public static List<string> ClaimSentences(string before, string after, IReadOnlyList<string> names)
    {
        var oldSignals = Signals(before, names).GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        var newSignals = Signals(after, names).GroupBy(s => s).ToDictionary(g => g.Key, g => g.Count());
        var gained = newSignals.Where(kv => kv.Value > oldSignals.GetValueOrDefault(kv.Key)).Select(kv => kv.Key).ToHashSet();
        if (gained.Count == 0) return [];
        var oldSentences = Sentences(before).ToHashSet(StringComparer.Ordinal);
        return Sentences(after).Where(s => !oldSentences.Contains(s) && Signals(s, names).Any(gained.Contains)).ToList();
    }

    private static IEnumerable<string> Signals(string text, IReadOnlyList<string> names)
    {
        foreach (Match m in SignalToken().Matches(text)) yield return m.Value.ToLowerInvariant();
        foreach (var n in names.Where(n => n.Length > 1))
            for (var i = text.IndexOf(n, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(n, i + n.Length, StringComparison.OrdinalIgnoreCase))
                yield return "name:" + n.ToLowerInvariant();
    }

    private static string Claimish(string sentence)
    {
        var m = SignalToken().Match(sentence);
        var what = !m.Success ? "a name" : char.IsDigit(m.Value[0]) || "$€£¥₹".Contains(m.Value[0]) ? $"a figure ({m.Value})" : $"\"{m.Value}\"";
        return $"new claim with {what}";
    }

    private static bool IsUnknownDomain(string link, ChangeRules rules)
    {
        if (!link.StartsWith("http", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(link, UriKind.Absolute, out var u)) return false;
        var host = u.Host.ToLowerInvariant();
        if (rules.SiteHost is { Length: > 0 } sh && (host == sh || host.EndsWith("." + sh))) return false;
        return !(rules.AllowedDomains ?? []).Any(d => host == d.ToLowerInvariant() || host.EndsWith("." + d.ToLowerInvariant()));
    }

    private sealed record BlockInfo(string Zone, string Id, string Type, string? Variant, string Hash, JsonNode? Content);

    private static List<BlockInfo> Blocks(JsonObject fields)
    {
        var list = new List<BlockInfo>();
        if (fields["zones"] is not JsonObject zones) return list;
        foreach (var (zone, node) in zones)
            if (node is JsonArray arr)
                foreach (var b in arr.OfType<JsonObject>())
                {
                    var content = new JsonObject { ["type"] = b["type"]?.DeepClone(), ["inline"] = b["inline"]?.DeepClone(), ["ref"] = b["ref"]?.DeepClone(), ["pinned_version"] = b["pinned_version"]?.DeepClone() };
                    list.Add(new BlockInfo(zone, b["id"]?.ToString() ?? "", b["type"]?.ToString() ?? "block", b["variant"]?.ToString(), Hash(content), content));
                }
        return list;
    }

    /// <summary>A block's content hash: its type and data, not its position, id or variant.</summary>
    public static string Hash(JsonNode? node) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node?.ToJsonString() ?? "null")))[..16].ToLowerInvariant();

    /// <summary>Per-block hashes for a version, keyed by block id (stored as item_version.block_hashes).</summary>
    public static JsonObject BlockHashes(JsonObject fields)
    {
        var o = new JsonObject();
        foreach (var b in Blocks(fields)) o[b.Id] = b.Hash;
        return o;
    }

    /// <summary>Splits a value into (text, links, images): text is words people read; links are URLs; images are refs and alt texts.</summary>
    private static (string Text, List<string> Links, List<string> Images) Split(JsonNode? node)
    {
        var text = new StringBuilder();
        var links = new List<string>();
        var images = new List<string>();
        void Walk(JsonNode? n, string key)
        {
            switch (n)
            {
                case JsonObject o:
                    if (o["ref"]?.ToString() is string r) { (key is "image" or "media" || o.ContainsKey("alt") ? images : links).Add("ref:" + r + (o["pinned_version"] is { } pv ? "@" + pv : "")); }
                    foreach (var (k, v) in o) if (k is not ("ref" or "pinned_version" or "type")) Walk(v, k);
                    break;
                case JsonArray a:
                    foreach (var x in a) Walk(x, key);
                    break;
                case JsonValue v when v.TryGetValue<string>(out var s):
                    if (key == "alt") { images.Add("alt:" + s); break; }
                    if (key is "url" or "href" or "link" || IsLinkLike(s)) { links.Add(s.Trim()); break; }
                    foreach (Match m in EmbeddedLink().Matches(s)) links.Add(m.Groups["u"].Value);
                    text.Append(Strip(s)).Append('\n');
                    break;
                case JsonValue v:
                    text.Append(v.ToJsonString()).Append('\n');
                    break;
            }
        }
        Walk(node, "");
        return (text.ToString(), links.Distinct().ToList(), images);
    }

    private static bool IsLinkLike(string s) =>
        !s.Contains(' ') && (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                             || s.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || (s.StartsWith('/') && s.Length > 1));

    private static string TextOf(JsonObject fields)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in fields)
        {
            if (k == "zones") foreach (var b in Blocks(fields)) sb.Append(Split(b.Content).Text);
            else sb.Append(Split(v).Text);
        }
        return sb.ToString();
    }

    private static List<string> Words(string text) => WordToken().Matches(text).Select(m => m.Value).ToList();

    private static IEnumerable<string> Sentences(string text) =>
        SentenceSplit().Split(text).Select(s => Regex.Replace(s.Trim(), @"\s+", " ")).Where(s => s.Length > 0);

    private static string Strip(string s) => TagOrMarkdown().Replace(MarkdownLinkText().Replace(s, "$1"), " ");
    private static string Norm(string? s) => Regex.Replace((s ?? "").Trim(), @"\s+", " ");

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}'’\-.,%]*")] private static partial Regex WordToken();
    [GeneratedRegex(@"(?<=[.!?])\s+|\n+")] private static partial Regex SentenceSplit();
    [GeneratedRegex(@"<[^>]+>|[*_`#>]+")] private static partial Regex TagOrMarkdown();
    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")] private static partial Regex MarkdownLinkText();
    [GeneratedRegex(@"\]\((?<u>[^)\s]+)\)|href\s*=\s*[""'](?<u>[^""']+)[""']", RegexOptions.IgnoreCase)] private static partial Regex EmbeddedLink();

    /// <summary>Claim signals: figures, currency, %, months, superlatives, and negation or modal words that can flip a meaning.</summary>
    [GeneratedRegex(@"[$€£¥₹]\s?\d[\d,.]*|\d[\d,.]*\s?%|\d[\d,.:/-]*|\b(?:january|february|march|april|may|june|july|august|september|october|november|december|best|only|guaranteed?|fastest|cheapest|largest|leading|first|#1|free|unlimited|always|never|not|no longer|must|cannot|can't|won't|will|may|might|should|certified|compliant|approved)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SignalToken();
}
