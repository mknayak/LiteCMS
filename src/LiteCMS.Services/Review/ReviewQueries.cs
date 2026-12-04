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
            VersionState.InReview => InReviewStep(version, latest, ctx.Clock.UtcNow),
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

    /// <summary>Says plainly when nothing is picking the review up, instead of "check again" forever.</summary>
    internal static string InReviewStep(ItemVersion version, ReviewRun? latest, DateTimeOffset now)
    {
        var waited = now - version.UpdatedAt;
        if (latest is { Status: ReviewStatus.Running }) return "AI agents are reviewing it now. Check again in a few seconds.";
        if (latest is { Status: ReviewStatus.Failed } && latest.VersionId == version.Id)
            return $"The last AI review attempt failed ({latest.Reason}). It retries automatically; after 3 failures an Approver takes over. You can also withdraw_submission.";
        if (waited > TimeSpan.FromMinutes(1) && (latest is null || latest.VersionId != version.Id || latest.FinishedAt < version.UpdatedAt))
            return $"Waiting for the AI review worker: nothing has picked this up for {(int)waited.TotalMinutes} min. The review worker isn't running " +
                   "(check the LiteCMS Worker, or that LiteCMS:Review:RunInMcpHost isn't false, and the host logs for \"Agent review\"). withdraw_submission takes it back to draft.";
        return "AI agents are reviewing it. Check again in a few seconds.";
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
        if (await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Rules, ct) is { } active)
            throw CmsException.Conflict($"{st.Key} manages its review rules through versions (v{active.Version} is active), so they can't be changed directly.",
                "Use propose_review_config with kind rules, run a dry run, and have a different Admin approve it.");
        if (!opts.DryRun) ctx.RequireStepUp(caller, "change agent review settings");
        var settings = Json.ParseObject(st.Settings);
        var before = ctx.ReviewPolicyFor(st).ToJson();
        var current = settings["review"] as JsonObject ?? before.DeepClone().AsObject();
        JsonMerge.Apply(current, input.Patch);
        ReviewAdminText.CheckLimits(current, ctx.Options.ReviewGuardrails);
        var parsed = ReviewPolicy.FromSettings(new JsonObject { ["review"] = current.DeepClone() }.ToJsonString(), ctx.Options.ReviewEnabledByDefault, ctx.Options.ReviewGuardrails);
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

/// <summary>
/// rerun_review: sends a version back through AI review when it went to an Approver only because scoring was unavailable
/// (no key, provider error, timeout) — for example after the review key was fixed. The author or an Approver can do it.
/// </summary>
public sealed class RerunReview(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, string itemOrVersion, WriteOptions opts, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, itemOrVersion, Permission.ReadDrafts, i => i.LatestVersionId, ct, site);
        if (!caller.Has(item.SiteId, Permission.SubmitForApproval) && !caller.Has(item.SiteId, Permission.Approve))
            throw CmsException.Forbidden("Only the author or an Approver can re-run AI review.");
        if (version.State != VersionState.PendingApproval)
            throw CmsException.Conflict($"v{version.VersionNo} is {VersionWorkflow.Describe(version.State)}; only a version waiting for an Approver can be re-reviewed.",
                version.State == VersionState.Draft ? "Submit it with submit_for_approval." : null);
        var st = await s.Sites.GetAsync(item.SiteId, ct) ?? throw CmsException.NotFound("Site", item.SiteId);
        if (!ctx.ReviewPolicyFor(st).Enabled) throw CmsException.Conflict("AI review is off for this site.");
        var latest = (await s.Reviews.ListByVersionAsync(version.Id, ct)).FirstOrDefault();
        var unscored = latest is not null && (latest.Status == ReviewStatus.Failed
            || ReviewAdminText.Dimensions(latest).Any(d => d.Error is not null) || latest.Reason?.StartsWith("AI review failed", StringComparison.Ordinal) == true);
        if (!unscored)
            throw CmsException.Conflict("This version was scored; it is waiting for an Approver because of the manual-approval list or its result.",
                "An Approver decides it with approve or reject. To change it, withdraw_submission and edit.");
        if (ctx.ReviewModel is UnavailableReviewModel)
            throw CmsException.Conflict("No AI review key is configured on the LiteCMS server, so a re-run would fail the same way.",
                "Set LITECMS_REVIEW_API_KEY (or STUDIO_ANTHROPIC_API_KEY) in LiteCMS's .env and restart the mcp and worker containers.");
        var evt = VersionWorkflow.Apply(version, WorkflowAction.StartReview, caller.UserId, caller.Agent, "AI review re-run", ctx.Clock.UtcNow);
        await s.Versions.UpdateAsync(version, ct);
        await s.Versions.AddEventAsync(evt, ct);
        var summary = $"Sent v{version.VersionNo} of {item.Path} back to AI review; get_review shows the result in a few seconds.";
        await Audit.WriteAsync(s, ctx, caller, "rerun_review", summary, item.SiteId, item.Id, version.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<VersionSummary>(summary, opts.DryRun, Shape.Version(version));
    }
}
