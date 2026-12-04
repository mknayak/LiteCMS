using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Workflow;

namespace LiteCMS.Services.Review;

// ───────────────────────────── Versioned rules and standards ─────────────────────────────

public sealed record ReviewConfigView(
    string Id, string Kind, int Version, string Status, JsonObject Body, string? Note, string ProposedBy, DateTimeOffset ProposedAt,
    string? ApprovedBy, DateTimeOffset? ApprovedAt, DateTimeOffset? ActivatedAt, DateTimeOffset? RetiredAt, string? DryRunId, string? RejectedReason,
    string NextStep)
{
    public static ReviewConfigView From(ReviewConfig c) => new(c.Id, Shape.Enum(c.Kind), c.Version, Shape.Enum(c.Status), Json.ParseObject(c.Body), c.Note,
        c.ProposedBy, c.ProposedAt, c.ApprovedBy, c.ApprovedAt, c.ActivatedAt, c.RetiredAt, c.DryRunId, c.RejectedReason, c.Status switch
        {
            ReviewConfigStatus.Draft when c.DryRunId is null => "Run a dry review (dry_run_review_config) to see what would change.",
            ReviewConfigStatus.Draft => "A different Admin approves it (approve_review_config) to make it active.",
            ReviewConfigStatus.Active => "Active. Insights compares it with the previous version; rollback_review_config restores that one.",
            _ => "Kept for the record.",
        });
}

public sealed record ReviewConfigList(string Site, IReadOnlyList<ReviewConfigView> Configs, JsonObject Effective);

/// <summary>review_configs: every version of a site's review rules and brand/policy standards, newest first, with what applies now.</summary>
public sealed class ListReviewConfigs(CmsContext ctx)
{
    public async Task<ReviewConfigList> ExecuteAsync(CallerContext caller, string site, string? kind = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageSites, ct);
        var k = kind is null ? (ReviewConfigKind?)null : ReviewAdminText.Kind(kind);
        var list = await s.ReviewConfigs.ListAsync(st.Id, k, 100, ct);
        var effective = new JsonObject { ["rules"] = ctx.ReviewPolicyFor(st).ToJson() };
        foreach (var kk in new[] { ReviewConfigKind.Brand, ReviewConfigKind.Policy })
            if (await s.ReviewConfigs.GetActiveAsync(st.Id, kk, ct) is { } a) effective[Shape.Enum(kk)] = new JsonObject { ["version"] = a.Version, ["id"] = a.Id };
        return new ReviewConfigList(st.Key, list.Select(ReviewConfigView.From).ToList(), effective);
    }
}

public sealed record ProposeReviewConfigInput(string Site, string Kind, JsonObject? Body = null, JsonObject? Patch = null, string? Note = null);

/// <summary>
/// propose_review_config (Admin): a draft version of the review rules, or of the brand or policy standards.
/// Rules take a policy body or a merge patch on the current rules. Standards take sources (guide, terms or policy text, or a stored item)
/// and are prepared by code into rules, terms, key facts and passages, which the Admin can edit before activation.
/// </summary>
public sealed class ProposeReviewConfig(CmsContext ctx)
{
    public async Task<WriteResult<ReviewConfigView>> ExecuteAsync(CallerContext caller, ProposeReviewConfigInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, input.Site, Permission.ManageSites, ct);
        var kind = ReviewAdminText.Kind(input.Kind);
        var existing = await s.ReviewConfigs.ListAsync(st.Id, kind, 500, ct);
        JsonObject body;
        if (kind == ReviewConfigKind.Rules)
        {
            var current = (await s.ReviewConfigs.GetActiveAsync(st.Id, kind, ct)) is { } a ? Json.ParseObject(a.Body) : ctx.ReviewPolicyFor(st).ToJson();
            var merged = input.Body?.DeepClone().AsObject() ?? current;
            if (input.Patch is not null) JsonMerge.Apply(merged, input.Patch);
            ReviewAdminText.CheckLimits(merged, ctx.Options.ReviewGuardrails);
            var parsed = ReviewPolicy.FromSettings(new JsonObject { ["review"] = merged }.ToJsonString(), ctx.Options.ReviewEnabledByDefault, ctx.Options.ReviewGuardrails);
            body = parsed.ToJson();
        }
        else
        {
            var baseBody = (await s.ReviewConfigs.GetActiveAsync(st.Id, kind, ct)) is { } a ? Json.ParseObject(a.Body) : new JsonObject();
            var given = input.Body?.DeepClone().AsObject() ?? baseBody;
            if (input.Patch is not null) JsonMerge.Apply(given, input.Patch);
            // Sources may name stored items: their text is copied in, so the version doesn't change when the item does.
            if (given["sources"] is JsonArray sources)
                foreach (var src in sources.OfType<JsonObject>())
                    if (string.IsNullOrWhiteSpace(src["text"]?.ToString()) && src["ref"]?.ToString() is { Length: > 0 } r)
                    {
                        var (name, text) = await ReviewAdminText.LoadAsync(s, st.Id, r, ct);
                        src["name"] ??= name;
                        src["text"] = text;
                    }
            var prepared = StandardsPreparer.Prepare(StandardsBody.FromJson(given) with
            {
                // Re-prepare from sources unless the Admin edited the prepared parts in this proposal.
                Rules = input.Patch?["rules"] is not null || input.Body?["rules"] is not null ? StandardsBody.FromJson(given).Rules : [],
                Passages = [],
            });
            body = prepared.ToJson();
        }
        var cfg = new ReviewConfig
        {
            SiteId = st.Id, Kind = kind, Version = existing.Count == 0 ? 1 : existing.Max(c => c.Version) + 1, Body = body.ToJsonString(),
            Note = input.Note?.Trim(), ProposedBy = caller.UserId, ProposedAt = ctx.Clock.UtcNow,
        };
        await s.ReviewConfigs.AddAsync(cfg, ct);
        var summary = $"Proposed {ReviewAdminText.Label(kind)} v{cfg.Version} for {st.Key}. Next: a dry run, then approval by a different Admin.";
        await Audit.WriteAsync(s, ctx, caller, "propose_review_config", summary, st.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ReviewConfigView>(summary, opts.DryRun, ReviewConfigView.From(cfg));
    }
}

public sealed record DryRunInput(string ConfigId, IReadOnlyList<string>? Items = null, int Sample = 20);
public sealed record DryRunPage(string ItemId, string Path, string Name, string Active, string Draft, bool Changed, string Detail);
public sealed record DryRunResult(string Id, string ConfigId, int Pages, int Changed, IReadOnlyList<DryRunPage> Results,
    int ActivePromptTokens, int DraftPromptTokens, string Note);

/// <summary>
/// dry_run_review_config (Admin): runs a draft version beside the active one on recent pages (default 20, plus any picked) and shows
/// which results would change and the prompt size. Uses recorded scores and code checks only: a dry run spends no AI tokens.
/// </summary>
public sealed class DryRunReviewConfig(CmsContext ctx)
{
    public async Task<WriteResult<DryRunResult>> ExecuteAsync(CallerContext caller, DryRunInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var cfg = await s.ReviewConfigs.GetAsync(input.ConfigId, ct) ?? throw CmsException.NotFound("Review config", input.ConfigId, "review_configs lists them.");
        caller.Require(cfg.SiteId, Permission.ManageSites);
        if (cfg.Status != ReviewConfigStatus.Draft) throw CmsException.Conflict($"v{cfg.Version} is {Shape.Enum(cfg.Status)}; only drafts are dry-run.");
        var st = await s.Sites.GetAsync(cfg.SiteId, ct) ?? throw CmsException.NotFound("Site", cfg.SiteId);
        var active = await s.ReviewConfigs.GetActiveAsync(cfg.SiteId, cfg.Kind, ct);

        // The sample: pages with recent reviews first, then picked items.
        var runs = await s.Reviews.QueryAsync(new ReviewRunQuery(cfg.SiteId, Take: 400), ct);
        var latestByItem = runs.Where(r => r.Status == ReviewStatus.Completed && r.Outcome != ReviewOutcome.Superseded)
            .GroupBy(r => r.ItemId).Select(g => g.First()).Take(Math.Clamp(input.Sample, 1, 100)).ToList();
        var itemIds = latestByItem.Select(r => r.ItemId).Concat(input.Items ?? []).Distinct().ToList();
        var pages = new List<DryRunPage>();
        var activePolicy = ctx.ReviewPolicyFor(st);
        foreach (var id in itemIds)
        {
            var item = id.StartsWith("itm_", StringComparison.Ordinal) ? await s.Items.GetAsync(id, ct) : await Load.ItemByPathOrNullAsync(s, cfg.SiteId, id, ct);
            if (item is null || item.SiteId != cfg.SiteId) continue;
            var vid = item.LiveVersionId ?? item.LatestVersionId;
            var v = vid is null ? null : await s.Versions.GetAsync(vid, ct);
            if (v is null) continue;
            var run = latestByItem.FirstOrDefault(r => r.ItemId == item.Id);
            pages.Add(cfg.Kind == ReviewConfigKind.Rules
                ? RulesPage(item, v, run, activePolicy, ReviewPolicy.FromSettings(new JsonObject { ["review"] = Json.ParseObject(cfg.Body) }.ToJsonString(), true, ctx.Options.ReviewGuardrails))
                : StandardsPage(item, v, StandardsBody.Parse(active?.Body), StandardsBody.Parse(cfg.Body)));
        }
        int Prompt(string? body) => cfg.Kind == ReviewConfigKind.Rules ? 0 : StandardsBody.Parse(body).PromptTokens;
        var result = new DryRunResult("", cfg.Id, pages.Count, pages.Count(p => p.Changed), pages, Prompt(active?.Body), Prompt(cfg.Body),
            "Dry runs re-decide recorded scores under the draft and re-run code checks (terms, key facts). They spend no AI tokens.");
        var dry = new ReviewDryRun { SiteId = cfg.SiteId, ConfigId = cfg.Id, CreatedBy = caller.UserId, CreatedAt = ctx.Clock.UtcNow,
            Result = JsonSerializer.Serialize(result, Json.Options) };
        result = result with { Id = dry.Id };
        dry.Result = JsonSerializer.Serialize(result, Json.Options);
        await s.ReviewConfigs.AddDryRunAsync(dry, ct);
        cfg.DryRunId = dry.Id;
        await s.ReviewConfigs.UpdateAsync(cfg, ct);
        var summary = $"Dry run of {ReviewAdminText.Label(cfg.Kind)} v{cfg.Version}: {result.Changed} of {result.Pages} page(s) would get a different result.";
        await Audit.WriteAsync(s, ctx, caller, "dry_run_review_config", summary, cfg.SiteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<DryRunResult>(summary, opts.DryRun, result);
    }

    private static DryRunPage RulesPage(Item item, ItemVersion v, ReviewRun? run, ReviewPolicy active, ReviewPolicy draft)
    {
        if (run is null) return new(item.Id, item.Path, item.Name, "not reviewed yet", "not reviewed yet", false, "No recorded review to compare.");
        var dims = ReviewAdminText.Dimensions(run);
        var meta = PageMeta.Parse(v.Meta);
        var subject = new ReviewSubject(item.Kind, item.LiveVersionId is not null, meta.Url ?? Paths.TreePathToUrl(item.Path), meta.Url ?? Paths.TreePathToUrl(item.Path), null);
        ReviewDecision Under(ReviewPolicy p) => ReviewDecider.Decide(p, dims.Select(d => d with
        {
            Threshold = d.Score is null ? d.Threshold : p.ThresholdFor(d.Dimension),
            Skipped = d.Skipped || !p.IsOn(d.Dimension),
        }).ToList(), subject, run.Id);
        var a = Under(active);
        var d = Under(draft);
        var changed = a.Outcome != d.Outcome;
        return new(item.Id, item.Path, item.Name, Shape.Enum(a.Outcome), Shape.Enum(d.Outcome), changed, changed ? d.Reason : "Same result.");
    }

    private static DryRunPage StandardsPage(Item item, ItemVersion v, StandardsBody active, StandardsBody draft)
    {
        var text = ReviewText.Render(item, v);
        string Fails(StandardsBody b) => string.Join("; ", StandardsChecks.Terms(b, text).Where(c => !c.Passed).Select(c => c.Evidence));
        var claims = ChangeClassifier.ClaimSentences("", ReviewText.Strings(v), draft.Names);
        string Facts(StandardsBody b) => string.Join("; ", StandardsChecks.KeyFacts(b, claims, DateTimeOffset.UtcNow).Results.Where(r => !r.Passed).Select(r => r.Evidence));
        var af = string.Join(" ", Fails(active), Facts(active)).Trim();
        var df = string.Join(" ", Fails(draft), Facts(draft)).Trim();
        var changed = af != df;
        return new(item.Id, item.Path, item.Name, af.Length == 0 ? "passes code checks" : "fails code checks",
            df.Length == 0 ? "passes code checks" : "fails code checks", changed, changed ? (df.Length == 0 ? "Would now pass." : df) : "Same result.");
    }
}

public sealed record ConfigDecisionInput(string ConfigId, string? Reason = null);

/// <summary>approve_review_config (Admin): makes a draft active. Needs a dry run, and nobody activates their own change.</summary>
public sealed class ApproveReviewConfig(CmsContext ctx)
{
    public async Task<WriteResult<ReviewConfigView>> ExecuteAsync(CallerContext caller, ConfigDecisionInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var cfg = await s.ReviewConfigs.GetAsync(input.ConfigId, ct) ?? throw CmsException.NotFound("Review config", input.ConfigId);
        caller.Require(cfg.SiteId, Permission.ManageSites);
        if (cfg.Status != ReviewConfigStatus.Draft) throw CmsException.Conflict($"v{cfg.Version} is {Shape.Enum(cfg.Status)}; only drafts can be approved.");
        if (cfg.DryRunId is null) throw CmsException.Invalid("Run a dry review first.", "dry_run_review_config shows what this version would change.");
        var self = cfg.ProposedBy == caller.UserId;
        if (self && ctx.Options.ReviewGuardrails.RequireSecondAdmin)
            throw CmsException.Forbidden("You proposed this version, so a different Admin must approve it.", "Ask another Admin of this site.");
        if (!opts.DryRun) ctx.RequireStepUp(caller, "activate review settings");
        var now = ctx.Clock.UtcNow;
        await ReviewAdminText.ActivateAsync(s, ctx, cfg, now, ct);
        cfg.ApprovedBy = caller.UserId;
        cfg.ApprovedAt = now;
        await s.ReviewConfigs.UpdateAsync(cfg, ct);
        var summary = $"Activated {ReviewAdminText.Label(cfg.Kind)} v{cfg.Version} (proposed by {cfg.ProposedBy}); it applies from the next review.";
        // Self-approval is only possible where the deployment allows it (single-Admin installs); it is flagged for audit.
        await Audit.WriteAsync(s, ctx, caller, "approve_review_config", summary + (self ? " Approved by the proposer (second Admin not required by this deployment)." : ""),
            cfg.SiteId, flagged: self, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ReviewConfigView>(summary, opts.DryRun, ReviewConfigView.From(cfg));
    }
}

/// <summary>reject_review_config (Admin): closes a draft without activating it.</summary>
public sealed class RejectReviewConfig(CmsContext ctx)
{
    public async Task<WriteResult<ReviewConfigView>> ExecuteAsync(CallerContext caller, ConfigDecisionInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var cfg = await s.ReviewConfigs.GetAsync(input.ConfigId, ct) ?? throw CmsException.NotFound("Review config", input.ConfigId);
        caller.Require(cfg.SiteId, Permission.ManageSites);
        if (cfg.Status != ReviewConfigStatus.Draft) throw CmsException.Conflict($"v{cfg.Version} is {Shape.Enum(cfg.Status)}.");
        cfg.Status = ReviewConfigStatus.Rejected;
        cfg.RejectedReason = string.IsNullOrWhiteSpace(input.Reason) ? "Rejected." : input.Reason.Trim();
        await s.ReviewConfigs.UpdateAsync(cfg, ct);
        var summary = $"Rejected {ReviewAdminText.Label(cfg.Kind)} v{cfg.Version}: {cfg.RejectedReason}";
        await Audit.WriteAsync(s, ctx, caller, "reject_review_config", summary, cfg.SiteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ReviewConfigView>(summary, opts.DryRun, ReviewConfigView.From(cfg));
    }
}

/// <summary>rollback_review_config (Admin): one action restores the previous active version of the rules or a standards set. Audited.</summary>
public sealed class RollbackReviewConfig(CmsContext ctx)
{
    public async Task<WriteResult<ReviewConfigView>> ExecuteAsync(CallerContext caller, string site, string kind, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageSites, ct);
        var k = ReviewAdminText.Kind(kind);
        var active = await s.ReviewConfigs.GetActiveAsync(st.Id, k, ct) ?? throw CmsException.Conflict($"No {ReviewAdminText.Label(k)} version is active.");
        var previous = (await s.ReviewConfigs.ListAsync(st.Id, k, 500, ct))
            .Where(c => c.Status == ReviewConfigStatus.Retired && c.ActivatedAt is not null)
            .OrderByDescending(c => c.RetiredAt).ThenByDescending(c => c.Version).FirstOrDefault()
            ?? throw CmsException.Conflict($"v{active.Version} is the first active version; there is nothing to roll back to.",
                "Propose a new version instead.");
        if (!opts.DryRun) ctx.RequireStepUp(caller, "roll back review settings");
        await ReviewAdminText.ActivateAsync(s, ctx, previous, ctx.Clock.UtcNow, ct);
        var summary = $"Rolled {ReviewAdminText.Label(k)} back from v{active.Version} to v{previous.Version}.";
        await Audit.WriteAsync(s, ctx, caller, "rollback_review_config", summary, st.Id, flagged: true, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ReviewConfigView>(summary, opts.DryRun, ReviewConfigView.From(previous));
    }
}

public sealed record ReviewConfigExport(string Contract, string Site, DateTimeOffset ExportedAt, JsonObject Rules, JsonObject? Brand, JsonObject? Policy,
    JsonObject Versions, JsonObject Guardrails, string HowToImport);

/// <summary>
/// export_review_config (Admin): the active rules and standards as one JSON document, for keeping in git or copying to another site.
/// Importing is propose_review_config with each part as body: it goes through the same dry run and approval.
/// </summary>
public sealed class ExportReviewConfig(CmsContext ctx)
{
    public async Task<ReviewConfigExport> ExecuteAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageSites, ct);
        var rules = await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Rules, ct);
        var brand = await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Brand, ct);
        var policy = await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Policy, ct);
        static JsonObject? Body(ReviewConfig? c)
        {
            if (c is null) return null;
            var b = Json.ParseObject(c.Body);
            b.Remove("passages"); // re-prepared from the sources on import
            b.Remove("prompt_tokens");
            return b;
        }
        var g = ctx.Options.ReviewGuardrails;
        return new ReviewConfigExport("litecms.review-config/1", st.Key, ctx.Clock.UtcNow, rules is null ? ctx.ReviewPolicyFor(st).ToJson() : Json.ParseObject(rules.Body),
            Body(brand), Body(policy), new JsonObject { ["rules"] = rules?.Version, ["brand"] = brand?.Version, ["policy"] = policy?.Version },
            new JsonObject { ["min_threshold"] = g.MinThreshold, ["max_token_budget"] = g.MaxTokenBudget, ["require_second_admin"] = g.RequireSecondAdmin },
            "For each of rules, brand and policy: propose_review_config(site, kind, body), then dry_run_review_config and approve_review_config by a second Admin.");
    }
}

// ───────────────────────────── Reviews, explained ─────────────────────────────

public sealed record ReviewRow(string RunId, ItemSummary Item, int VersionNo, string Outcome, string? Reason, IReadOnlyList<string> ChangeClasses,
    IReadOnlyList<string> FailedDimensions, string? Author, int Tokens, bool AiUsed, DateTimeOffset StartedAt, bool SpotCheck, string? SpotCheckVerdict);

public sealed record ReviewListInput(string Site, string? Outcome = null, string? ChangeClass = null, string? Dimension = null, string? Author = null,
    DateTimeOffset? Since = null, int Take = 100);

/// <summary>review_list (Admin): every review on the site, filterable by outcome, change class, failed dimension, author and date.</summary>
public sealed class ListReviews(CmsContext ctx)
{
    public async Task<IReadOnlyList<ReviewRow>> ExecuteAsync(CallerContext caller, ReviewListInput input, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, input.Site, Permission.ManageSites, ct);
        ReviewOutcome? outcome = input.Outcome is { Length: > 0 } o ? ReviewAdminText.Outcome(o) : null;
        var runs = await s.Reviews.QueryAsync(new ReviewRunQuery(st.Id, outcome, Take: 1000, Since: input.Since), ct);
        var rows = new List<ReviewRow>();
        foreach (var r in runs.Where(r => r.Status != ReviewStatus.Running))
        {
            var scope = ReviewAdminText.Scope(r);
            var classes = ReviewAdminText.Classes(scope);
            var failed = ReviewAdminText.Dimensions(r).Where(d => d.Error is null && !d.Skipped && !d.Passed).Select(d => d.Dimension.ToString().ToLowerInvariant()).ToList();
            if (input.ChangeClass is { Length: > 0 } cc && !classes.Contains(cc, StringComparer.OrdinalIgnoreCase)) continue;
            if (input.Dimension is { Length: > 0 } dm && !failed.Contains(dm.ToLowerInvariant())) continue;
            var v = await s.Versions.GetAsync(r.VersionId, ct);
            var author = v?.SubmittedBy ?? v?.CreatedBy;
            if (input.Author is { Length: > 0 } au && !string.Equals(author, au, StringComparison.OrdinalIgnoreCase)) continue;
            if (await s.Items.GetAsync(r.ItemId, ct) is not { } item) continue;
            rows.Add(new ReviewRow(r.Id, await Shape.ItemAsync(s, item, ct, st), r.VersionNo, Shape.Enum(r.Outcome), r.Reason, classes, failed, author,
                r.Tokens, scope["ai_used"]?.GetValue<bool>() ?? true, r.StartedAt, r.SpotCheck, r.SpotCheckVerdict));
            if (rows.Count >= Math.Clamp(input.Take, 1, 500)) break;
        }
        return rows;
    }
}

public sealed record TimelineEntry(DateTimeOffset At, string What, string Who);
public sealed record ReviewRecord(ReviewView Review, ItemSummary Item, string? Author, JsonObject Scope, JsonObject Standards, int Tokens,
    IReadOnlyList<TimelineEntry> Timeline, IReadOnlyList<string> Actions);

/// <summary>
/// review_record (Admin or Approver): one review in full — outcome and why, change class and signals, checks run and skipped (with why),
/// every dimension's score and threshold, every check's evidence, source and reasoning, the config versions used, tokens and timeline.
/// </summary>
public sealed class GetReviewRecord(CmsContext ctx)
{
    public async Task<ReviewRecord> ExecuteAsync(CallerContext caller, string runId, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var run = await s.Reviews.GetAsync(runId, ct) ?? throw CmsException.NotFound("Review", runId, "review_list lists them.");
        ReviewAdminText.RequireReviewReader(caller, run.SiteId);
        var st = await s.Sites.GetAsync(run.SiteId, ct) ?? throw CmsException.NotFound("Site", run.SiteId);
        var item = await s.Items.GetAsync(run.ItemId, ct) ?? throw CmsException.NotFound("Item", run.ItemId);
        var v = await s.Versions.GetAsync(run.VersionId, ct);
        var events = v is null ? [] : await s.Versions.ListEventsAsync(v.Id, ct);
        var timeline = events.OrderBy(e => e.At).Select(e => new TimelineEntry(e.At, $"{(e.FromState is null ? "" : Shape.State(e.FromState.Value) + " → ")}{Shape.State(e.ToState)}" +
            (e.Comment is { Length: > 0 } c ? $": {c}" : ""), e.ActorUserId == ReviewActors.AiAgentUserId ? ReviewActors.AiAgentName : e.ActorUserId)).ToList();
        timeline.Add(new TimelineEntry(run.StartedAt, "AI review started", ReviewActors.AiAgentName));
        if (run.FinishedAt is { } f) timeline.Add(new TimelineEntry(f, $"AI review finished: {Shape.Enum(run.Outcome)}", ReviewActors.AiAgentName));
        if (run.SpotCheckAt is { } sc) timeline.Add(new TimelineEntry(sc, $"Spot check: {run.SpotCheckVerdict}", run.SpotCheckBy ?? ""));
        var actions = new List<string> { "explain_review_check", "open_page" };
        if (run.Outcome == ReviewOutcome.AutoApproved) actions.Add("spot_check");
        if (item.LiveVersionId is not null) actions.Add("rollback");
        return new ReviewRecord(ReviewView.From(run, v), await Shape.ItemAsync(s, item, ct, st), v?.SubmittedBy ?? v?.CreatedBy,
            ReviewAdminText.Scope(run), Json.ParseObject(run.Standards), run.Tokens, timeline.OrderBy(t => t.At).ToList(), actions);
    }
}

public sealed record ExplainInput(string RunId, string Dimension, string Check);
public sealed record ExplainResult(string RunId, string Dimension, string Check, bool Passed, string Evidence, string Reasoning, int Tokens);

/// <summary>
/// explain_review_check (Admin or Approver): the full reasoning for one check, on demand. Re-runs only that check;
/// the reasoning is saved on the review and its tokens are recorded.
/// </summary>
public sealed class ExplainReviewCheck(CmsContext ctx)
{
    public async Task<WriteResult<ExplainResult>> ExecuteAsync(CallerContext caller, ExplainInput input, WriteOptions opts, CancellationToken ct = default)
    {
        ReviewRun run;
        ReviewCheck check;
        ReviewDimension dim;
        ReviewModelRequest request;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            run = await s.Reviews.GetAsync(input.RunId, ct) ?? throw CmsException.NotFound("Review", input.RunId);
            ReviewAdminText.RequireReviewReader(caller, run.SiteId);
            dim = Enum.TryParse<ReviewDimension>(input.Dimension, true, out var d) ? d : throw CmsException.Invalid("dimension must be intent, brand, policy or ui.");
            var dims = ReviewAdminText.Dimensions(run);
            check = dims.FirstOrDefault(x => x.Dimension == dim)?.Checks.FirstOrDefault(c => c.Name.Equals(input.Check, StringComparison.OrdinalIgnoreCase))
                ?? throw CmsException.NotFound("Check", input.Check, "review_record lists each dimension's checks.");
            if (check.Deterministic)
                return new WriteResult<ExplainResult>("Code checks explain themselves: the evidence is the full reason.", true,
                    new ExplainResult(run.Id, input.Dimension, check.Name, check.Passed, check.Evidence, check.Evidence, 0));
            var item = await s.Items.GetAsync(run.ItemId, ct) ?? throw CmsException.NotFound("Item", run.ItemId);
            var v = await s.Versions.GetAsync(run.VersionId, ct) ?? throw CmsException.NotFound("Version", run.VersionId);
            request = ReviewPrompts.Explain(dim, check, ContentBrief.Parse(v.Brief), ReviewText.Render(item, v));
        }
        ReviewModelResult result;
        try { result = await ctx.ReviewModel.ScoreAsync(request, ct); }
        catch (ReviewModelUnavailableException ex) { throw CmsException.Conflict("The AI scorer is unavailable: " + ex.Message, "Try again later."); }
        var reasoning = result.Checks.FirstOrDefault()?.Reasoning ?? result.Checks.FirstOrDefault()?.Evidence ?? result.Summary ?? "(no reasoning returned)";
        var tokens = result.Usage?.Total ?? request.EstimatedTokens;

        await using var w = await ctx.Store.OpenAsync(ct);
        var fresh = await w.Reviews.GetAsync(run.Id, ct) ?? run;
        var views = ReviewAdminText.Views(fresh).Select(dv => dv.Dimension.Equals(dim.ToString(), StringComparison.OrdinalIgnoreCase)
            ? dv with { Checks = dv.Checks.Select(c => c.Name == check.Name ? c with { Reasoning = reasoning, ExplainedBy = caller.UserId } : c).ToList() }
            : dv).ToList();
        fresh.Dimensions = JsonSerializer.Serialize(views, Json.Options);
        fresh.Tokens += tokens;
        var scope = ReviewAdminText.Scope(fresh);
        scope["explain_tokens"] = (scope["explain_tokens"]?.GetValue<int>() ?? 0) + tokens;
        fresh.Scope = scope.ToJsonString();
        await w.Reviews.UpdateAsync(fresh, ct);
        var summary = $"Explained {dim} · {check.Name} ({tokens:N0} tokens).";
        await Audit.WriteAsync(w, ctx, caller, "explain_review_check", summary, fresh.SiteId, fresh.ItemId, fresh.VersionId, ct: ct);
        if (!opts.DryRun) await w.CommitAsync(ct);
        return new WriteResult<ExplainResult>(summary, opts.DryRun, new ExplainResult(run.Id, dim.ToString().ToLowerInvariant(), check.Name, check.Passed, check.Evidence, reasoning, tokens));
    }
}

// ───────────────────────────── Insights and alerts ─────────────────────────────

public sealed record RateRow(string Key, int Reviews, int Returned, double ReturnRate);
public sealed record AlertView(string Id, string Kind, double Measure, double Threshold, string Detail, IReadOnlyList<string> RunIds, string? ConfigId, DateTimeOffset CreatedAt);
public sealed record ReviewInsights(string Site, int Days, int Reviews, IReadOnlyDictionary<string, int> Outcomes, double AiFreeShare,
    double AvgTokens, int TokensThisMonth, int OverBudget, IReadOnlyList<RateRow> ByChangeClass, IReadOnlyList<RateRow> ByDimension,
    double? SpotCheckDisagreement, int SpotChecks, IReadOnlyList<AlertView> Alerts);

/// <summary>
/// review_insights (Admin): return rate per change class and dimension, spot-check disagreement, tokens per review and per month,
/// and drift alerts (disagreement over 10% on the last 20 spot checks, a class's return rate doubling within a week of an activation,
/// or more than 5% of reviews over budget). New alerts are saved so they can be dismissed.
/// </summary>
public sealed class GetReviewInsights(CmsContext ctx)
{
    public async Task<ReviewInsights> ExecuteAsync(CallerContext caller, string site, int days = 30, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageSites, ct);
        var now = ctx.Clock.UtcNow;
        var since = now.AddDays(-Math.Clamp(days, 1, 365));
        var runs = (await s.Reviews.QueryAsync(new ReviewRunQuery(st.Id, Take: 5000, Since: since.AddDays(-30)), ct))
            .Where(r => r.Status == ReviewStatus.Completed && r.Outcome != ReviewOutcome.Superseded).ToList();
        var window = runs.Where(r => r.StartedAt >= since).ToList();
        var policy = ctx.ReviewPolicyFor(st);
        var scopes = window.ToDictionary(r => r.Id, ReviewAdminText.Scope);

        var byClass = window.SelectMany(r => ReviewAdminText.Classes(scopes[r.Id]).Select(c => (c, r)))
            .GroupBy(x => x.c).Select(g => Rate(g.Key, g.Select(x => x.r))).OrderByDescending(x => x.Reviews).ToList();
        var byDim = new[] { "intent", "brand", "policy", "ui" }.Select(d => new RateRow(d,
            window.Count(r => ReviewAdminText.Dimensions(r).Any(x => x.Dimension.ToString().Equals(d, StringComparison.OrdinalIgnoreCase) && !x.Skipped)),
            window.Count(r => ReviewAdminText.Dimensions(r).Any(x => x.Dimension.ToString().Equals(d, StringComparison.OrdinalIgnoreCase) && x.Error is null && !x.Skipped && !x.Passed)), 0))
            .Select(x => x with { ReturnRate = x.Reviews == 0 ? 0 : Math.Round((double)x.Returned / x.Reviews, 3) }).ToList();

        var checkedRuns = runs.Where(r => r.SpotCheckVerdict is not null).OrderByDescending(r => r.SpotCheckAt).Take(20).ToList();
        double? disagreement = checkedRuns.Count == 0 ? null : Math.Round((double)checkedRuns.Count(r => r.SpotCheckVerdict == "disagree") / checkedRuns.Count, 3);
        var overBudget = window.Where(r => r.Tokens > policy.TokenBudget || (scopes[r.Id]["estimated_tokens"]?.GetValue<int>() ?? 0) > policy.TokenBudget).ToList();
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);

        // Alerts.
        var open = await s.ReviewConfigs.ListAlertsAsync(st.Id, openOnly: true, ct);
        var activeRules = await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Rules, ct);
        var fresh = new List<ReviewAlert>();
        void Raise(string kind, double measure, double threshold, string detail, IEnumerable<ReviewRun> behind, string? configId = null)
        {
            if (open.Any(a => a.Kind == kind && a.ConfigId == configId)) return;
            fresh.Add(new ReviewAlert { SiteId = st.Id, Kind = kind, Measure = measure, Threshold = threshold, Detail = detail, ConfigId = configId,
                RunIds = JsonSerializer.Serialize(behind.Select(r => r.Id).Take(50)), CreatedAt = now });
        }
        if (checkedRuns.Count >= 5 && disagreement > 0.10)
            Raise("spot_check_disagreement", disagreement.Value, 0.10,
                $"People disagreed with {disagreement:P0} of the last {checkedRuns.Count} spot checks. Look at what the agents missed; consider stricter rules or a rollback.",
                checkedRuns.Where(r => r.SpotCheckVerdict == "disagree"));
        if (window.Count >= 20 && overBudget.Count > window.Count * 0.05)
            Raise("over_budget", Math.Round((double)overBudget.Count / window.Count, 3), 0.05,
                $"{overBudget.Count} of {window.Count} reviews went over the {policy.TokenBudget:N0}-token budget.", overBudget);
        foreach (var cfg in new[] { activeRules, await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Brand, ct), await s.ReviewConfigs.GetActiveAsync(st.Id, ReviewConfigKind.Policy, ct) })
        {
            if (cfg?.ActivatedAt is not { } at || now - at > TimeSpan.FromDays(7)) continue;
            var before = runs.Where(r => r.StartedAt < at && r.StartedAt >= at.AddDays(-30)).ToList();
            var after = runs.Where(r => r.StartedAt >= at).ToList();
            foreach (var cls in after.SelectMany(r => ReviewAdminText.Classes(ReviewAdminText.Scope(r))).Distinct())
            {
                var b = Rate(cls, before.Where(r => ReviewAdminText.Classes(ReviewAdminText.Scope(r)).Contains(cls)));
                var a = Rate(cls, after.Where(r => ReviewAdminText.Classes(ReviewAdminText.Scope(r)).Contains(cls)));
                if (a.Reviews >= 5 && b.Reviews >= 5 && b.ReturnRate > 0 && a.ReturnRate >= 2 * b.ReturnRate)
                    Raise("return_rate_jump", a.ReturnRate, 2 * b.ReturnRate,
                        $"Returns for \"{cls}\" went from {b.ReturnRate:P0} to {a.ReturnRate:P0} since {ReviewAdminText.Label(cfg.Kind)} v{cfg.Version} was activated.",
                        after.Where(r => r.Outcome == ReviewOutcome.Returned), cfg.Id);
            }
        }
        foreach (var a in fresh) await s.ReviewConfigs.AddAlertAsync(a, ct);
        if (fresh.Count > 0) await s.CommitAsync(ct);
        var alerts = open.Concat(fresh).OrderByDescending(a => a.CreatedAt).Select(a => new AlertView(a.Id, a.Kind, a.Measure, a.Threshold, a.Detail,
            JsonSerializer.Deserialize<List<string>>(a.RunIds) ?? [], a.ConfigId, a.CreatedAt)).ToList();

        return new ReviewInsights(st.Key, days, window.Count,
            window.GroupBy(r => Shape.Enum(r.Outcome)).ToDictionary(g => g.Key, g => g.Count()),
            window.Count == 0 ? 0 : Math.Round((double)window.Count(r => !(scopes[r.Id]["ai_used"]?.GetValue<bool>() ?? true)) / window.Count, 3),
            window.Count == 0 ? 0 : Math.Round(window.Average(r => r.Tokens), 0),
            runs.Where(r => r.StartedAt >= monthStart).Sum(r => r.Tokens), overBudget.Count, byClass, byDim, disagreement, checkedRuns.Count, alerts);
    }

    private static RateRow Rate(string key, IEnumerable<ReviewRun> runs)
    {
        var list = runs.ToList();
        var returned = list.Count(r => r.Outcome == ReviewOutcome.Returned);
        return new RateRow(key, list.Count, returned, list.Count == 0 ? 0 : Math.Round((double)returned / list.Count, 3));
    }
}

/// <summary>dismiss_review_alert (Admin).</summary>
public sealed class DismissReviewAlert(CmsContext ctx)
{
    public async Task<WriteResult<string>> ExecuteAsync(CallerContext caller, string site, string alertId, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageSites, ct);
        var alert = (await s.ReviewConfigs.ListAlertsAsync(st.Id, openOnly: true, ct)).FirstOrDefault(a => a.Id == alertId)
            ?? throw CmsException.NotFound("Alert", alertId, "review_insights lists open alerts.");
        alert.DismissedBy = caller.UserId;
        alert.DismissedAt = ctx.Clock.UtcNow;
        await s.ReviewConfigs.UpdateAlertAsync(alert, ct);
        await Audit.WriteAsync(s, ctx, caller, "dismiss_review_alert", $"Dismissed alert: {alert.Detail}", st.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<string>("Alert dismissed.", opts.DryRun, alert.Id);
    }
}

// ───────────────────────────── Helpers ─────────────────────────────

internal static class ReviewAdminText
{
    /// <summary>Approvers (who act on reviews) and Admins (who run the review process) can read review records.</summary>
    public static void RequireReviewReader(CallerContext caller, string siteId)
    {
        if (!caller.Has(siteId, Permission.ManageSites) && !caller.HasGlobal(Permission.ManageSites)) caller.Require(siteId, Permission.Approve);
    }

    public static ReviewConfigKind Kind(string kind) => kind.Trim().ToLowerInvariant() switch
    {
        "rules" => ReviewConfigKind.Rules, "brand" => ReviewConfigKind.Brand, "policy" => ReviewConfigKind.Policy,
        _ => throw CmsException.Invalid($"Unknown kind '{kind}'.", "Use rules, brand or policy."),
    };

    public static string Label(ReviewConfigKind k) => k switch
    {
        ReviewConfigKind.Rules => "review rules", ReviewConfigKind.Brand => "brand standards", _ => "policy standards",
    };

    public static ReviewOutcome Outcome(string o) => Enum.GetValues<ReviewOutcome>().FirstOrDefault(x => Shape.Enum(x) == o.Trim().ToLowerInvariant(), ReviewOutcome.Pending) is var r && Shape.Enum(r) == o.Trim().ToLowerInvariant()
        ? r : throw CmsException.Invalid($"Unknown outcome '{o}'.", "Use auto_approved, awaiting_approval, returned or superseded.");

    /// <summary>Refuses values past the deployment's guardrails (rather than silently clamping them).</summary>
    public static void CheckLimits(JsonObject body, ReviewGuardrails g)
    {
        var t = body["thresholds"] as JsonObject;
        foreach (var k in new[] { "intent", "brand", "policy" })
            if (int.TryParse(t?[k]?.ToString(), out var v) && v < g.MinThreshold)
                throw CmsException.Invalid($"The {k} threshold of {v} is too low to trust an auto-approval.", $"This deployment allows {g.MinThreshold}–100; 85–95 is typical.");
        if (int.TryParse(body["token_budget"]?.ToString(), out var b) && b > g.MaxTokenBudget)
            throw CmsException.Invalid($"A budget of {b:N0} tokens per review is over this deployment's limit of {g.MaxTokenBudget:N0}.", "Lower it, or ask whoever deploys LiteCMS to raise LiteCMS:Review:Guardrails:MaxTokenBudget.");
    }

    public static JsonObject Scope(ReviewRun r)
    {
        try { return Json.ParseObject(string.IsNullOrWhiteSpace(r.Scope) ? "{}" : r.Scope); } catch { return new JsonObject(); }
    }

    public static List<string> Classes(JsonObject scope) =>
        (scope["change_classes"] as JsonArray ?? []).OfType<JsonObject>().Select(c => c["label"]?.ToString() ?? "").Where(c => c.Length > 0).Distinct().ToList();

    public static List<DimensionView> Views(ReviewRun r)
    {
        try { return JsonSerializer.Deserialize<List<DimensionView>>(r.Dimensions, Json.Options) ?? []; } catch (JsonException) { return []; }
    }

    public static List<DimensionResult> Dimensions(ReviewRun r) =>
        Views(r).Select(v => new DimensionResult(Enum.TryParse<ReviewDimension>(v.Dimension, true, out var d) ? d : ReviewDimension.UI,
            v.Checks, v.Score, v.Threshold, v.Skipped, v.Error, v.Note)).ToList();

    public static async Task ActivateAsync(IStoreSession s, CmsContext ctx, ReviewConfig cfg, DateTimeOffset now, CancellationToken ct)
    {
        if (await s.ReviewConfigs.GetActiveAsync(cfg.SiteId, cfg.Kind, ct) is { } current && current.Id != cfg.Id)
        {
            current.Status = ReviewConfigStatus.Retired;
            current.RetiredAt = now;
            await s.ReviewConfigs.UpdateAsync(current, ct);
        }
        cfg.Status = ReviewConfigStatus.Active;
        cfg.ActivatedAt = now;
        cfg.RetiredAt = null;
        await s.ReviewConfigs.UpdateAsync(cfg, ct);
        if (cfg.Kind == ReviewConfigKind.Rules)
        {
            // The active rules are also written to the site settings, so every review reads them without a query.
            var st = await s.Sites.GetAsync(cfg.SiteId, ct) ?? throw CmsException.NotFound("Site", cfg.SiteId);
            var settings = Json.ParseObject(st.Settings);
            settings["review"] = Json.ParseObject(cfg.Body);
            st.Settings = settings.ToJsonString();
            await s.Sites.UpdateAsync(st, ct);
        }
    }

    public static async Task<(string Name, string Text)> LoadAsync(IStoreSession s, string siteId, string reference, CancellationToken ct)
    {
        var item = reference.StartsWith("itm_", StringComparison.Ordinal) ? await s.Items.GetAsync(reference, ct) : await Load.ItemByPathOrNullAsync(s, siteId, reference, ct);
        if (item is null || item.SiteId != siteId) throw CmsException.NotFound("Source", reference, "Pass the text, or an item id or path on this site.");
        var vid = item.LiveVersionId ?? item.LatestVersionId;
        var v = vid is null ? null : await s.Versions.GetAsync(vid, ct);
        return (item.Name, v is null ? "" : ReviewText.Strings(v));
    }
}
