using System.Text.Json;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;
using LiteCMS.Schema;
using LiteCMS.Search;
using LiteCMS.Workflow;
using static LiteCMS.Services.Events;

namespace LiteCMS.Services.Review;

/// <summary>A dimension as stored in review_run.dimensions and returned to clients.</summary>
public sealed record DimensionView(string Dimension, bool Passed, int? Score, int? Threshold, bool Skipped, string? Error, IReadOnlyList<ReviewCheck> Checks)
{
    public static DimensionView From(DimensionResult d) =>
        new(JsonNamingPolicy.SnakeCaseLower.ConvertName(d.Dimension.ToString()), d.Passed, d.Score, d.Threshold, d.Skipped, d.Error, d.Checks);
}

public sealed record ReviewRunResult(string RunId, string VersionId, ReviewOutcome Outcome, string? Reason, bool Published);

/// <summary>
/// Runs agent review on versions in review: intent first, then brand, policy and UI in parallel, then the decision rule.
/// Called by the Worker (and directly in tests). Holds no store session while a model is thinking.
/// </summary>
public sealed class AgentReviewer(CmsContext ctx)
{
    public static CallerContext AgentCaller(string siteId) => new()
    {
        UserId = ReviewActors.AiAgentUserId, Name = ReviewActors.AiAgentName, Agent = ReviewActors.Agent, AuthMethod = "system", StepUpExempt = true,
        SiteRoles = new Dictionary<string, IReadOnlySet<Role>> { [siteId] = new HashSet<Role> { Role.Approver } },
    };

    /// <summary>Reviews up to <paramref name="max"/> versions waiting in review, oldest first.</summary>
    public async Task<IReadOnlyList<ReviewRunResult>> RunPendingAsync(int max = 5, CancellationToken ct = default)
    {
        List<string> ids;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            var now = ctx.Clock.UtcNow;
            foreach (var stale in await s.Reviews.ListStaleAsync(now - ctx.Options.ReviewStaleAfter, ct))
            {
                stale.Status = ReviewStatus.Failed;
                stale.FinishedAt = now;
                stale.Reason = "The review did not finish (the worker stopped); it will run again.";
                await s.Reviews.UpdateAsync(stale, ct);
            }
            ids = (await s.Versions.QueryAsync(new VersionQuery(States: [VersionState.InReview], Take: 200), ct))
                .OrderBy(v => v.UpdatedAt).Select(v => v.Id).ToList();
            await s.CommitAsync(ct);
        }
        var results = new List<ReviewRunResult>();
        foreach (var id in ids)
        {
            if (results.Count >= max) break;
            if (await RunAsync(id, ct) is { } r) results.Add(r);
        }
        return results;
    }

    private sealed record Prepared(ReviewRun Run, ReviewPolicy Policy, ReviewMaterial Material, DimensionResult Ui,
        IReadOnlyList<ReviewCheck> BrandRules, IReadOnlyList<ReviewCheck> PolicyRules, string? ForceApproverReason);

    /// <summary>Reviews one version if it is in review and nobody else is on it. Returns null when there was nothing to do.</summary>
    public async Task<ReviewRunResult?> RunAsync(string versionId, CancellationToken ct = default)
    {
        var prepared = await PrepareAsync(versionId, ct);
        if (prepared is null) return null;
        try
        {
            var dims = prepared.ForceApproverReason is not null ? [] : await ScoreAsync(prepared, ct);
            return await ApplyAsync(prepared, dims, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await using var s = await ctx.Store.OpenAsync(CancellationToken.None);
            var run = prepared.Run;
            run.Status = ReviewStatus.Failed;
            run.FinishedAt = ctx.Clock.UtcNow;
            run.Reason = "Review failed: " + ex.Message;
            await s.Reviews.UpdateAsync(run, CancellationToken.None);
            await s.CommitAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<Prepared?> PrepareAsync(string versionId, CancellationToken ct)
    {
        ReviewRun run;
        await using (var claim = await ctx.Store.OpenAsync(ct))
        {
            var cv = await claim.Versions.GetAsync(versionId, ct);
            if (cv is null || cv.State != VersionState.InReview) return null;
            var hash0 = ReviewHash.For(cv);
            var now0 = ctx.Clock.UtcNow;
            var failed = (await claim.Reviews.ListByVersionAsync(cv.Id, ct)).Where(r => r.ReviewHash == hash0 && r.Status == ReviewStatus.Failed).ToList();
            if (failed.Count < ctx.Options.ReviewMaxAttempts && failed.FirstOrDefault() is { FinishedAt: { } last } && now0 - last < ctx.Options.ReviewRetryBackoff) return null;
            run = new ReviewRun
            {
                VersionId = cv.Id, ItemId = cv.ItemId, SiteId = cv.SiteId, VersionNo = cv.VersionNo, ReviewHash = hash0,
                StartedAt = now0, Model = ctx.ReviewModel.Name,
            };
            if (!await claim.Reviews.TryStartAsync(run, ct)) return null; // another worker has it
            await claim.CommitAsync(ct);
        }
        try
        {
            return await GatherAsync(run, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await using var s = await ctx.Store.OpenAsync(CancellationToken.None);
            run.Status = ReviewStatus.Failed;
            run.FinishedAt = ctx.Clock.UtcNow;
            run.Reason = "Couldn't prepare the review: " + ex.Message;
            await s.Reviews.UpdateAsync(run, CancellationToken.None);
            await s.CommitAsync(CancellationToken.None);
            return null;
        }
    }

    /// <summary>Reads everything the scorers need. The run is already claimed; this writes nothing.</summary>
    private async Task<Prepared?> GatherAsync(ReviewRun run, CancellationToken ct)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var versionId = run.VersionId;
        var v = await s.Versions.GetAsync(versionId, ct);
        if (v is null) return null;
        var item = await s.Items.GetAsync(v.ItemId, ct) ?? throw CmsException.NotFound("Item", v.ItemId);
        var site = await s.Sites.GetAsync(item.SiteId, ct) ?? throw CmsException.NotFound("Site", item.SiteId);
        var policy = ReviewPolicy.FromSettings(site.Settings, ctx.Options.ReviewEnabledByDefault);
        var now = ctx.Clock.UtcNow;

        // Retry policy: a failed run backs off (checked when claiming); after a few failures a person takes over.
        var failures = (await s.Reviews.ListByVersionAsync(v.Id, ct)).Where(r => r.ReviewHash == run.ReviewHash && r.Status == ReviewStatus.Failed).ToList();
        string? forceApprover = failures.Count >= ctx.Options.ReviewMaxAttempts
            ? $"AI review failed {failures.Count} times ({failures[0].Reason}), so a person must check it"
            : null;

        var agent = AgentCaller(item.SiteId);
        var findings = await DraftChecks.RunAsync(ctx, s, agent, item, v, strict: true, ct);
        var brief = ContentBrief.Parse(v.Brief);

        // Shared items a page uses: their text is part of what visitors will read.
        var shared = new Dictionary<string, string>();
        foreach (var r in ReferenceExtractor.Extract(Json.ParseObject(v.Fields)).Where(r => r.IsBlock))
            if (await s.Items.GetAsync(r.ToItemId, ct) is { } target && (target.LiveVersionId ?? target.LatestVersionId) is string tv
                && await s.Versions.GetAsync(r.PinnedVersionId ?? tv, ct) is { } sv)
                shared[r.ToItemId] = $"(shared: {target.Name})\n" + ReviewText.Strings(sv);

        var sources = new List<(string, string)>();
        foreach (var src in (brief.Sources ?? []).Concat(policy.Sources).Distinct(StringComparer.OrdinalIgnoreCase).Take(12))
            sources.Add(await LoadSourceAsync(s, item.SiteId, src, ct));

        var schemaKey = item.SchemaId is null ? null : (await s.Schemas.GetAsync(item.SchemaId, ct))?.Key;
        var material = new ReviewMaterial(ReviewText.Render(item, v, shared), brief, policy.BrandGuide, sources,
            $"{Shape.Kind(item.Kind)}{(schemaKey is null ? "" : ":" + schemaKey)}");

        var ui = UiDimension(findings);
        var brandRules = new List<ReviewCheck>();
        var banned = findings.Where(f => f.Check == "policy").ToList();
        brandRules.Add(new ReviewCheck("Banned words", banned.Count == 0,
            banned.Count == 0 ? "None of the site's banned terms are used." : string.Join(" ", banned.Select(b => $"{b.Message} ({b.Path})").Distinct().Take(5)),
            Path: banned.FirstOrDefault()?.Path, Deterministic: true));

        var policyRules = new List<ReviewCheck>();
        if (brief.EmbargoUntil is { } emb && emb > now && (v.PublishAt is null || v.PublishAt < emb))
            policyRules.Add(new ReviewCheck("Embargo", false, $"The brief embargoes this until {emb:u}; set publish_at to that time or later.", Deterministic: true));
        else policyRules.Add(new ReviewCheck("Embargo", true, brief.EmbargoUntil is null ? "No embargo." : $"Publishes after the embargo ({brief.EmbargoUntil:u}).", Deterministic: true));
        if (brief.ExpiresAt is { } exp && exp <= now)
            policyRules.Add(new ReviewCheck("Expiry", false, $"The brief says this content expired at {exp:u}.", Deterministic: true));
        foreach (var dup in findings.Where(f => f.Check == "duplicates" && f.Severity == Severity.Warning).Take(3))
            policyRules.Add(new ReviewCheck("Overlap with live content", true, dup.Message, Deterministic: true));

        return new Prepared(run, policy, material, ui, brandRules, policyRules, forceApprover);
    }

    private async Task<(string, string)> LoadSourceAsync(IStoreSession s, string siteId, string reference, CancellationToken ct)
    {
        Item? item = null;
        if (reference.StartsWith("itm_", StringComparison.Ordinal)) item = await s.Items.GetAsync(reference, ct);
        else if (reference.StartsWith('/'))
        {
            var isTree = reference.StartsWith(Paths.WebRoot + "/", StringComparison.Ordinal) || reference.StartsWith(Paths.DataRoot + "/", StringComparison.Ordinal);
            try { item = await s.Items.GetByPathAsync(siteId, isTree ? reference : Paths.UrlToTreePath(reference), ct); } catch (CmsException) { }
        }
        if (item is null || item.SiteId != siteId)
            return (reference, "(This source is not stored in LiteCMS, so its text could not be read. Claims that rely on it cannot be traced.)");
        var vid = item.LiveVersionId ?? item.LatestVersionId;
        var v = vid is null ? null : await s.Versions.GetAsync(vid, ct);
        if (v is null) return (item.Name, "(empty)");
        var text = ReviewText.Strings(v);
        return (item.Name + (item.LiveVersionId is null ? " (unpublished draft)" : ""), text.Length <= 8000 ? text : text[..8000] + "…");
    }

    private static DimensionResult UiDimension(IReadOnlyList<CheckFinding> findings)
    {
        (string Check, string Name, string Ok)[] rules =
        [
            ("schema", "Schema and required fields", "Every field matches the schema."),
            ("links", "Links and references", "Every link and shared item points at published content."),
            ("seo", "SEO and metadata", "Title and meta description are present and within limits."),
            ("accessibility", "Accessibility (WCAG)", "Images have alt text and heading levels don't skip."),
        ];
        var checks = rules.Select(r =>
        {
            var bad = findings.Where(f => f.Check == r.Check && f.Severity is Severity.Error or Severity.Warning).ToList();
            return new ReviewCheck(r.Name, bad.Count == 0, bad.Count == 0 ? r.Ok : string.Join(" ", bad.Select(b => b.Message).Distinct().Take(4)),
                Path: bad.FirstOrDefault()?.Path, Deterministic: true);
        }).ToList();
        return new DimensionResult(ReviewDimension.UI, checks);
    }

    private async Task<IReadOnlyList<DimensionResult>> ScoreAsync(Prepared p, CancellationToken ct)
    {
        var intent = await ModelDimensionAsync(ReviewPrompts.Intent(p.Material), p.Policy, [], ct);
        if (intent.Error is null && !intent.Passed)
        {
            // No point checking brand, policy and links on a draft that's about the wrong thing.
            return [intent,
                new DimensionResult(ReviewDimension.Brand, [], Skipped: true),
                new DimensionResult(ReviewDimension.Policy, [], Skipped: true),
                p.Ui with { Skipped = true }];
        }
        var brand = ModelDimensionAsync(ReviewPrompts.Brand(p.Material), p.Policy, p.BrandRules, ct);
        var policy = ModelDimensionAsync(ReviewPrompts.Policy(p.Material), p.Policy, p.PolicyRules, ct);
        await Task.WhenAll(brand, policy);
        return [intent, brand.Result, policy.Result, p.Ui];
    }

    private async Task<DimensionResult> ModelDimensionAsync(ReviewModelRequest request, ReviewPolicy policy, IReadOnlyList<ReviewCheck> rules, CancellationToken ct)
    {
        var threshold = policy.ThresholdFor(request.Dimension);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ctx.Options.ReviewModelTimeout);
        try
        {
            var result = await ctx.ReviewModel.ScoreAsync(request, timeout.Token);
            var checks = result.Checks.Select(c => new ReviewCheck(c.Name, c.Passed, c.Evidence, c.Source)).Concat(rules).ToList();
            return new DimensionResult(request.Dimension, checks, result.Score, threshold);
        }
        catch (ReviewModelUnavailableException ex)
        {
            return new DimensionResult(request.Dimension, rules, null, threshold, Error: ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DimensionResult(request.Dimension, rules, null, threshold, Error: $"the scorer took longer than {ctx.Options.ReviewModelTimeout.TotalSeconds:0}s");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DimensionResult(request.Dimension, rules, null, threshold, Error: "the scorer failed: " + ex.Message);
        }
    }

    private async Task<ReviewRunResult> ApplyAsync(Prepared p, IReadOnlyList<DimensionResult> dims, CancellationToken ct)
    {
        var run = p.Run;
        var now = ctx.Clock.UtcNow;
        bool publishNow = false;
        Item item;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            var v = await s.Versions.GetAsync(run.VersionId, ct) ?? throw CmsException.NotFound("Version", run.VersionId);
            item = await s.Items.GetAsync(v.ItemId, ct) ?? throw CmsException.NotFound("Item", v.ItemId);
            run.Dimensions = JsonSerializer.Serialize(dims.Select(DimensionView.From), Json.Options);
            run.FinishedAt = now;
            run.Status = ReviewStatus.Completed;

            // Version binding: the result applies only to the exact content and brief it was run on.
            if (v.State != VersionState.InReview || ReviewHash.For(v) != run.ReviewHash)
            {
                run.Outcome = ReviewOutcome.Superseded;
                run.Reason = $"The version changed ({VersionWorkflow.Describe(v.State)}) while the review ran; this result was discarded.";
                await s.Reviews.UpdateAsync(run, ct);
                await s.CommitAsync(ct);
                return new ReviewRunResult(run.Id, v.Id, run.Outcome, run.Reason, false);
            }

            var meta = PageMeta.Parse(v.Meta);
            var live = item.LiveVersionId is null ? null : await s.Versions.GetAsync(item.LiveVersionId, ct);
            var schemaKey = item.SchemaId is null ? null : (await s.Schemas.GetAsync(item.SchemaId, ct))?.Key;
            var subject = new ReviewSubject(item.Kind, item.LiveVersionId is not null, meta.Url ?? Paths.TreePathToUrl(item.Path),
                live is null ? null : PageMeta.Parse(live.Meta).Url ?? Paths.TreePathToUrl(item.Path), schemaKey);
            var decision = p.ForceApproverReason is not null
                ? new ReviewDecision(ReviewOutcome.AwaitingApproval, WorkflowAction.RouteToApprover, p.ForceApproverReason, false)
                : ReviewDecider.Decide(p.Policy, dims, subject, v.Id + run.ReviewHash);

            var agent = AgentCaller(item.SiteId);
            var evt = VersionWorkflow.Apply(v, decision.Action, agent.UserId, agent.Agent, decision.Reason, now);
            run.Outcome = decision.Outcome;
            run.Reason = decision.Reason;
            run.SpotCheck = decision.SpotCheck;
            string summary;
            var eventSaved = false;

            switch (decision.Outcome)
            {
                case ReviewOutcome.Returned:
                    // Reasons travel as comments, so my_work and Studio show them like an approver's.
                    await s.Comments.AddAsync(new Comment { VersionId = v.Id, AuthorId = agent.UserId, Body = $"Returned by the AI Agent: {decision.Reason}.", CreatedAt = now }, ct);
                    foreach (var f in dims.SelectMany(d => d.Failures.Select(c => (d.Dimension, c))).Take(20))
                        await s.Comments.AddAsync(new Comment { VersionId = v.Id, FieldPath = f.c.Path, AuthorId = agent.UserId,
                            Body = $"{f.Dimension} · {f.c.Name}: {f.c.Evidence}", CreatedAt = now }, ct);
                    foreach (var d in dims.Where(d => d.BelowThreshold))
                        await s.Comments.AddAsync(new Comment { VersionId = v.Id, AuthorId = agent.UserId,
                            Body = $"{d.Dimension}: scored {d.Score}, needs {d.Threshold}.", CreatedAt = now }, ct);
                    summary = $"Returned v{v.VersionNo} of {item.Path} to the author: {decision.Reason}.";
                    await Webhooks.WebhookQueue.EnqueueAsync(s, ctx.Clock, item.SiteId, WebhookEvents.VersionReturned, VersionEvent(item, v, decision.Reason), ct);
                    break;
                case ReviewOutcome.AutoApproved:
                    v.ApprovedBy = agent.UserId;
                    summary = $"Auto-approved v{v.VersionNo} of {item.Path}: every check passed.";
                    await Webhooks.WebhookQueue.EnqueueAsync(s, ctx.Clock, item.SiteId, WebhookEvents.VersionAutoApproved, VersionEvent(item, v), ct);
                    if (v.PublishAt is null || v.PublishAt <= now)
                    {
                        await s.Versions.UpdateAsync(v, ct);
                        await s.Versions.AddEventAsync(evt, ct);
                        await PublishFlow.MakeLiveAsync(ctx, s, agent, item, v, WorkflowAction.Publish, "auto-approved by the AI Agent", ct);
                        publishNow = true;
                        eventSaved = true;
                    }
                    else summary += $" Scheduled to publish at {v.PublishAt:u}.";
                    break;
                default:
                    summary = $"v{v.VersionNo} of {item.Path} passed AI review and waits for an Approver: {decision.Reason}.";
                    break;
            }
            if (!eventSaved)
            {
                await s.Versions.UpdateAsync(v, ct);
                await s.Versions.AddEventAsync(evt, ct);
            }
            await s.Reviews.UpdateAsync(run, ct);
            await s.Outbox.EnqueueAsync(OutboxKinds.VersionStateChanged, JsonSerializer.Serialize(new { version_id = v.Id, item_id = item.Id, site_id = item.SiteId }), ct);
            await Audit.WriteAsync(s, ctx, agent, "agent_review", summary, item.SiteId, item.Id, v.Id, ct: ct);
            await s.CommitAsync(ct);
        }
        if (publishNow) await ctx.Publisher.PublishAsync(new PublishRequest(item.SiteId, [item.Id], false, ReviewActors.AiAgentUserId), ct);
        return new ReviewRunResult(run.Id, run.VersionId, run.Outcome, run.Reason, publishNow);
    }
}
