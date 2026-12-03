using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LiteCMS.Core;

namespace LiteCMS.Workflow;

/// <summary>The four things agents check. Intent runs first; the other three run in parallel once it passes.</summary>
public enum ReviewDimension { Intent, Brand, Policy, UI }

/// <summary>One sub-check. Each must pass on its own: there is no averaging.</summary>
public sealed record ReviewCheck(string Name, bool Passed, string Evidence, string? Source = null, string? Path = null, bool Deterministic = false);

/// <summary>
/// The result for one dimension. <see cref="Error"/> means the scorer could not run (no model key, timeout, unreadable reply):
/// that never auto-approves and never returns the draft; it sends it to an Approver.
/// </summary>
public sealed record DimensionResult(
    ReviewDimension Dimension,
    IReadOnlyList<ReviewCheck> Checks,
    int? Score = null,
    int? Threshold = null,
    bool Skipped = false,
    string? Error = null)
{
    public bool Passed => !Skipped && Error is null && Checks.All(c => c.Passed) && (Score is null || Threshold is null || Score >= Threshold);
    public IEnumerable<ReviewCheck> Failures => Error is null && !Skipped ? Checks.Where(c => !c.Passed) : [];
    public bool BelowThreshold => Score is not null && Threshold is not null && Score < Threshold;
}

/// <summary>Content that needs a named Approver's sign-off even with a clean score.</summary>
public sealed record ManualApprovalRules(bool NewUrl = true, bool UrlChange = true, IReadOnlyList<string>? Schemas = null, IReadOnlyList<string>? Paths = null)
{
    public IReadOnlyList<string> SchemaKeys => Schemas ?? [];
    public IReadOnlyList<string> PathPrefixes => Paths ?? ["/legal"];
}

/// <summary>
/// A site's agent review settings, read from <c>site.settings.review</c>:
/// <code>
/// { "enabled": true, "thresholds": { "intent": 90, "brand": 85, "policy": 85 },
///   "manual_approval": { "new_url": true, "url_change": true, "schemas": ["LegalPage"], "paths": ["/legal"] },
///   "spot_check_rate": 0.05, "brand_guide": "Plain, direct...", "policy_sources": ["/data/policy/pricing-sheet"] }
/// </code>
/// </summary>
public sealed record ReviewPolicy(
    bool Enabled,
    int IntentThreshold = 90,
    int BrandThreshold = 85,
    int PolicyThreshold = 85,
    ManualApprovalRules? Manual = null,
    double SpotCheckRate = 0.05,
    string? BrandGuide = null,
    IReadOnlyList<string>? PolicySources = null)
{
    public ManualApprovalRules ManualRules => Manual ?? new ManualApprovalRules();
    public IReadOnlyList<string> Sources => PolicySources ?? [];

    public int? ThresholdFor(ReviewDimension d) => d switch
    {
        ReviewDimension.Intent => IntentThreshold,
        ReviewDimension.Brand => BrandThreshold,
        ReviewDimension.Policy => PolicyThreshold,
        _ => null, // UI is rules that run as code: every rule must pass.
    };

    /// <summary>Reads the policy from site settings; <paramref name="defaultEnabled"/> applies when the site doesn't say.</summary>
    public static ReviewPolicy FromSettings(string? siteSettingsJson, bool defaultEnabled)
    {
        JsonObject? root = null;
        try { root = string.IsNullOrWhiteSpace(siteSettingsJson) ? null : JsonNode.Parse(siteSettingsJson) as JsonObject; } catch { }
        var r = root?["review"] as JsonObject;
        if (r is null) return new ReviewPolicy(defaultEnabled);
        var t = r["thresholds"] as JsonObject;
        var m = r["manual_approval"] as JsonObject;
        return new ReviewPolicy(
            Bool(r["enabled"]) ?? defaultEnabled,
            Clamp(Int(t?["intent"]) ?? 90), Clamp(Int(t?["brand"]) ?? 85), Clamp(Int(t?["policy"]) ?? 85),
            m is null ? null : new ManualApprovalRules(Bool(m["new_url"]) ?? true, Bool(m["url_change"]) ?? true, Strings(m["schemas"]), Strings(m["paths"])),
            Math.Clamp(Double(r["spot_check_rate"]) ?? 0.05, 0, 1),
            r["brand_guide"]?.ToString() is { Length: > 0 } g ? g : null,
            Strings(r["policy_sources"]));
    }

    public JsonObject ToJson() => new()
    {
        ["enabled"] = Enabled,
        ["thresholds"] = new JsonObject { ["intent"] = IntentThreshold, ["brand"] = BrandThreshold, ["policy"] = PolicyThreshold },
        ["manual_approval"] = new JsonObject
        {
            ["new_url"] = ManualRules.NewUrl, ["url_change"] = ManualRules.UrlChange,
            ["schemas"] = new JsonArray(ManualRules.SchemaKeys.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["paths"] = new JsonArray(ManualRules.PathPrefixes.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        },
        ["spot_check_rate"] = SpotCheckRate,
        ["brand_guide"] = BrandGuide,
        ["policy_sources"] = new JsonArray(Sources.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
    };

    private static int Clamp(int v) => Math.Clamp(v, 0, 100);
    private static bool? Bool(JsonNode? n) { try { return n?.GetValue<bool>(); } catch { return bool.TryParse(n?.ToString(), out var b) ? b : null; } }
    private static int? Int(JsonNode? n) => int.TryParse(n?.ToString(), out var i) ? i : null;
    private static double? Double(JsonNode? n) => double.TryParse(n?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
    private static IReadOnlyList<string>? Strings(JsonNode? n) =>
        n is JsonArray a ? a.Select(x => x?.ToString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToList() : null;
}

/// <summary>What the decision rule needs to know about the content under review.</summary>
public sealed record ReviewSubject(ItemKind Kind, bool HasLiveVersion, string? Url, string? LiveUrl, string? SchemaKey);

public sealed record ReviewDecision(ReviewOutcome Outcome, WorkflowAction Action, string Reason, bool SpotCheck);

/// <summary>
/// The decision rule from the design: a draft is auto-approved only when every sub-check of every dimension passes,
/// every score meets its own threshold, and the content is not on the manual-approval list.
/// Failures return the draft to the author. A scorer that could not run sends it to an Approver (fail closed).
/// </summary>
public static class ReviewDecider
{
    public static ReviewDecision Decide(ReviewPolicy policy, IReadOnlyList<DimensionResult> dims, ReviewSubject subject, string sampleKey)
    {
        var failed = dims.Where(d => d.Error is null && !d.Skipped && !d.Passed).ToList();
        if (failed.Count > 0)
        {
            var parts = failed.Select(d =>
            {
                var n = d.Failures.Count();
                var what = n > 0 ? $"{n} sub-check{(n == 1 ? "" : "s")} failed" : "";
                if (d.BelowThreshold) what = (what.Length > 0 ? what + ", " : "") + $"scored {d.Score} (needs {d.Threshold})";
                return $"{d.Dimension}: {what}";
            });
            return new(ReviewOutcome.Returned, WorkflowAction.ReturnByAgent, string.Join("; ", parts), false);
        }
        var errored = dims.Where(d => d.Error is not null).ToList();
        if (errored.Count > 0)
            return new(ReviewOutcome.AwaitingApproval, WorkflowAction.RouteToApprover,
                $"AI scoring was unavailable for {string.Join(", ", errored.Select(d => d.Dimension))} ({errored[0].Error}), so a person must check it", false);
        if (ManualReason(policy.ManualRules, subject) is string why)
            return new(ReviewOutcome.AwaitingApproval, WorkflowAction.RouteToApprover, why, false);
        return new(ReviewOutcome.AutoApproved, WorkflowAction.AutoApprove, "Every check passed and the content needs no sign-off",
            IsSampled(sampleKey, policy.SpotCheckRate));
    }

    /// <summary>Why the content needs a named Approver, or null.</summary>
    public static string? ManualReason(ManualApprovalRules rules, ReviewSubject subject)
    {
        if (subject.Kind == ItemKind.Page && rules.NewUrl && !subject.HasLiveVersion)
            return $"New page: it creates the URL {subject.Url ?? "(new)"}, and new URLs are on the manual-approval list";
        if (subject.Kind == ItemKind.Page && rules.UrlChange && subject.HasLiveVersion && subject.Url is not null && subject.LiveUrl is not null
            && !string.Equals(subject.Url, subject.LiveUrl, StringComparison.OrdinalIgnoreCase))
            return $"It changes the URL from {subject.LiveUrl} to {subject.Url}, which can break inbound links";
        if (subject.SchemaKey is not null && rules.SchemaKeys.Contains(subject.SchemaKey, StringComparer.OrdinalIgnoreCase))
            return $"{subject.SchemaKey} content is on the manual-approval list";
        if (subject.Url is not null)
            foreach (var p in rules.PathPrefixes)
            {
                var prefix = "/" + p.Trim('/');
                if (prefix == "/" ) continue;
                if (subject.Url.Equals(prefix, StringComparison.OrdinalIgnoreCase) || subject.Url.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                    return $"Pages under {prefix} are on the manual-approval list";
            }
        return null;
    }

    /// <summary>Deterministic sampling, so a re-run of the same version makes the same choice.</summary>
    public static bool IsSampled(string key, double rate)
    {
        if (rate <= 0) return false;
        if (rate >= 1) return true;
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var v = BitConverter.ToUInt32(h, 0) / (double)uint.MaxValue;
        return v < rate;
    }
}
