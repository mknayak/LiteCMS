using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Workflow;

namespace LiteCMS.Services.Review;

/// <summary>An agent review as clients see it. <see cref="Current"/> is false when the version has changed since (the result no longer applies).</summary>
public sealed record ReviewView(
    string RunId, string VersionId, int VersionNo, string Status, string Outcome, string? Reason, IReadOnlyList<DimensionView> Dimensions,
    string? Model, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string ReviewHash, bool Current,
    bool SpotCheck, string? SpotCheckVerdict, string? SpotCheckNote)
{
    public static ReviewView From(ReviewRun r, ItemVersion? v) => new(
        r.Id, r.VersionId, r.VersionNo, Shape.Enum(r.Status), Shape.Enum(r.Outcome), r.Reason, Parse(r.Dimensions), r.Model, r.StartedAt, r.FinishedAt,
        r.ReviewHash, v is not null && Review.ReviewHash.For(v) == r.ReviewHash, r.SpotCheck, r.SpotCheckVerdict, r.SpotCheckNote);

    private static IReadOnlyList<DimensionView> Parse(string json)
    {
        try { return JsonSerializer.Deserialize<List<DimensionView>>(json, Json.Options) ?? []; } catch (JsonException) { return []; }
    }
}

public sealed record ReviewStatusResult(
    ItemSummary Item, VersionSummary Version, string State, string StateLabel, ContentBrief Brief, IReadOnlyList<string> BriefMissing,
    bool ReviewEnabled, ReviewView? Latest, IReadOnlyList<ReviewView> History, string NextStep);

/// <summary>get_review: where a version stands in agent review, with every sub-check, its evidence and source.</summary>
public sealed class GetReview(CmsContext ctx)
{
    public async Task<ReviewStatusResult> ExecuteAsync(CallerContext caller, string itemOrVersion, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, itemOrVersion, Permission.ReadDrafts, i => i.LatestVersionId, ct, site);
        var st = await s.Sites.GetAsync(item.SiteId, ct) ?? throw CmsException.NotFound("Site", item.SiteId);
        var runs = await s.Reviews.ListByVersionAsync(version.Id, ct);
        var latest = runs.FirstOrDefault();
        var brief = ContentBrief.Parse(version.Brief);
        var enabled = ctx.ReviewPolicyFor(st).Enabled;
        var next = version.State switch
        {
            VersionState.Draft when enabled && brief.MissingForReview().Count > 0 => "Complete the brief with set_brief, then submit_for_approval.",
            VersionState.Draft => "Submit with submit_for_approval when it's ready.",
            VersionState.InReview => "AI agents are reviewing it. Check again in a few seconds.",
            VersionState.Returned => "Fix the failed checks (any edit starts a new draft), then submit again.",
            VersionState.PendingApproval => "Waiting for an Approver" + (latest?.Outcome == ReviewOutcome.AwaitingApproval && latest.Reason is not null ? $": {latest.Reason}." : "."),
            VersionState.Approved => version.PublishAt is { } at ? $"Approved; publishes at {at:u}." : "Approved; waiting to be published.",
            VersionState.Published => "Live.",
            _ => "Archived.",
        };
        return new ReviewStatusResult(await Shape.ItemAsync(s, item, ct, st, version), Shape.Version(version), Shape.State(version.State),
            Shape.StateLabel(version.State), brief, enabled ? brief.MissingForReview() : [], enabled,
            latest is null ? null : ReviewView.From(latest, version), runs.Skip(1).Take(5).Select(r => ReviewView.From(r, version)).ToList(), next);
    }
}

public sealed record SpotCheckEntry(ItemSummary Item, int VersionNo, ReviewView Review);
public sealed record SpotCheckList(IReadOnlyList<SpotCheckEntry> Open, IReadOnlyList<SpotCheckEntry> RecentAutoApproved, int Agreed, int Disagreed, double? DisagreementRate);

/// <summary>spot_checks: auto-approved drafts picked at random for a person to confirm, and how often people disagree with the agents.</summary>
public sealed class SpotChecks(CmsContext ctx)
{
    public async Task<SpotCheckList> ExecuteAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.Approve, ct);
        var open = await s.Reviews.QueryAsync(new ReviewRunQuery(st.Id, ReviewOutcome.AutoApproved, SpotCheckOpen: true, Take: 50), ct);
        var recent = await s.Reviews.QueryAsync(new ReviewRunQuery(st.Id, ReviewOutcome.AutoApproved, Take: 20), ct);
        var done = await s.Reviews.QueryAsync(new ReviewRunQuery(st.Id, ReviewOutcome.AutoApproved, SpotCheckOpen: false, Take: 500), ct);
        async Task<List<SpotCheckEntry>> Shape(IEnumerable<ReviewRun> runs)
        {
            var list = new List<SpotCheckEntry>();
            foreach (var r in runs)
                if (await s.Items.GetAsync(r.ItemId, ct) is { } item)
                    list.Add(new SpotCheckEntry(await Services.Shape.ItemAsync(s, item, ct, st), r.VersionNo, ReviewView.From(r, await s.Versions.GetAsync(r.VersionId, ct))));
            return list;
        }
        var agreed = done.Count(r => r.SpotCheckVerdict == "agree");
        var disagreed = done.Count(r => r.SpotCheckVerdict == "disagree");
        return new SpotCheckList(await Shape(open), await Shape(recent), agreed, disagreed,
            agreed + disagreed == 0 ? null : Math.Round((double)disagreed / (agreed + disagreed), 3));
    }
}

public sealed record SpotCheckInput(string RunId, string Verdict, string? Note = null);

/// <summary>spot_check: a person confirms (agree) or disputes (disagree) an auto-approval. Disagreement feeds threshold tuning.</summary>
public sealed class RecordSpotCheck(CmsContext ctx)
{
    public async Task<WriteResult<ReviewView>> ExecuteAsync(CallerContext caller, SpotCheckInput input, WriteOptions opts, CancellationToken ct = default)
    {
        var verdict = input.Verdict.Trim().ToLowerInvariant();
        if (verdict is not ("agree" or "disagree")) throw CmsException.Invalid("verdict must be agree or disagree.");
        if (verdict == "disagree" && string.IsNullOrWhiteSpace(input.Note))
            throw CmsException.Invalid("Say what the agents missed.", "Pass a note, e.g. \"Pricing claim is out of date\". If it's wrong live, also unpublish or roll back.");
        await using var s = await ctx.Store.OpenAsync(ct);
        var run = await s.Reviews.GetAsync(input.RunId, ct) ?? throw CmsException.NotFound("Review", input.RunId, "spot_checks lists them.");
        caller.Require(run.SiteId, Permission.Approve);
        if (run.Outcome != ReviewOutcome.AutoApproved) throw CmsException.Conflict("Only auto-approved reviews take spot checks.");
        run.SpotCheck = true;
        run.SpotCheckVerdict = verdict;
        run.SpotCheckNote = input.Note?.Trim();
        run.SpotCheckBy = caller.UserId;
        run.SpotCheckAt = ctx.Clock.UtcNow;
        await s.Reviews.UpdateAsync(run, ct);
        var summary = $"Spot check on v{run.VersionNo}: {verdict}" + (input.Note is { Length: > 0 } n ? $" ({n.Trim()})." : ".");
        await Audit.WriteAsync(s, ctx, caller, "spot_check", summary, run.SiteId, run.ItemId, run.VersionId, flagged: verdict == "disagree", ct: ct);
        var view = ReviewView.From(run, await s.Versions.GetAsync(run.VersionId, ct));
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ReviewView>(summary, opts.DryRun, view);
    }
}

public sealed record ReviewPolicyResult(string Site, bool ExplicitlySet, JsonObject Policy, bool ModelConfigured, string Model);

/// <summary>get_review_policy: the agent review settings that apply to a site.</summary>
public sealed class GetReviewPolicy(CmsContext ctx)
{
    public async Task<ReviewPolicyResult> ExecuteAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadDrafts, ct);
        return new ReviewPolicyResult(st.Key, Json.ParseObject(st.Settings)["review"] is JsonObject, ctx.ReviewPolicyFor(st).ToJson(),
            ctx.ReviewModel is not UnavailableReviewModel, ctx.ReviewModel.Name);
    }
}

public sealed record SetReviewPolicyInput(string Site, JsonObject Patch);

/// <summary>set_review_policy (Admin): turns agent review on or off and sets thresholds, the manual-approval list, spot-check rate, brand guide and policy sources.</summary>
public sealed class SetReviewPolicy(CmsContext ctx)
{
    public async Task<WriteResult<ReviewPolicyResult>> ExecuteAsync(CallerContext caller, SetReviewPolicyInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, input.Site, Permission.ManageSites, ct);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "change agent review settings");
        var settings = Json.ParseObject(st.Settings);
        var before = ctx.ReviewPolicyFor(st).ToJson();
        var current = settings["review"] as JsonObject ?? before.DeepClone().AsObject();
        JsonMerge.Apply(current, input.Patch);
        var parsed = ReviewPolicy.FromSettings(new JsonObject { ["review"] = current.DeepClone() }.ToJsonString(), ctx.Options.ReviewEnabledByDefault);
        foreach (var (k, v) in new[] { ("intent", parsed.IntentThreshold), ("brand", parsed.BrandThreshold), ("policy", parsed.PolicyThreshold) })
            if (v < 50) throw CmsException.Invalid($"The {k} threshold of {v} is too low to trust an auto-approval.", "Use 50–100; 85–95 is typical.");
        settings["review"] = parsed.ToJson();
        st.Settings = settings.ToJsonString();
        await s.Sites.UpdateAsync(st, ct);
        var diff = JsonDiff.Compute(before, parsed.ToJson());
        var summary = $"Agent review on {st.Key} is {(parsed.Enabled ? "on" : "off")}; thresholds intent {parsed.IntentThreshold}, brand {parsed.BrandThreshold}, policy {parsed.PolicyThreshold}.";
        await Audit.WriteAsync(s, ctx, caller, "set_review_policy", summary, st.Id, diff: diff, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ReviewPolicyResult>(summary, opts.DryRun,
            new ReviewPolicyResult(st.Key, true, parsed.ToJson(), ctx.ReviewModel is not UnavailableReviewModel, ctx.ReviewModel.Name), diff);
    }
}
