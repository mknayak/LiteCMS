using System.Text.Json.Nodes;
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
public sealed record DimensionView(string Dimension, bool Passed, int? Score, int? Threshold, bool Skipped, string? Error, IReadOnlyList<ReviewCheck> Checks, string? Note = null)
{
    public static DimensionView From(DimensionResult d) =>
        new(JsonNamingPolicy.SnakeCaseLower.ConvertName(d.Dimension.ToString()), d.Passed, d.Score, d.Threshold, d.Skipped, d.Error, d.Checks, d.Note);
}

public sealed record ReviewRunResult(string RunId, string VersionId, ReviewOutcome Outcome, string? Reason, bool Published);

/// <summary>
/// Runs agent review on versions in review: intent first, then brand, policy and UI in parallel, then the decision rule.
/// Called by the Worker (and directly in tests). Holds no store session while a model is thinking.
/// </summary>
public sealed class AgentReviewer(CmsContext ctx)
{
    public string ModelName => ctx.ReviewModel.Name;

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
        IReadOnlyList<ReviewCheck> BrandRules, IReadOnlyList<ReviewCheck> PolicyRules, string? ForceApproverReason,
        ChangeSet Change, ReviewPlan Plan, ScopeLog Log, int UsedOnPages);

    /// <summary>What one review checked and why, and what it cost. Stored as review_run.scope.</summary>
    private sealed class ScopeLog
    {
        public JsonObject Json { get; } = new();
        public List<(string Check, string Scope, string Model)> Run { get; } = [];
        public List<(string Check, string Why)> Skipped { get; } = [];
        public ReviewUsage Usage { get; set; } = ReviewUsage.Zero;
        public int Estimated { get; set; }
        public void Add(ReviewUsage? u) { if (u is not null) lock (this) Usage += u; }
    }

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
            // Only failures since this round of review started count (a re-run starts afresh).
            var failed = (await claim.Reviews.ListByVersionAsync(cv.Id, ct)).Where(r => r.ReviewHash == hash0 && r.Status == ReviewStatus.Failed && r.StartedAt >= cv.UpdatedAt).ToList();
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
        var failures = (await s.Reviews.ListByVersionAsync(v.Id, ct)).Where(r => r.ReviewHash == run.ReviewHash && r.Status == ReviewStatus.Failed && r.StartedAt >= v.UpdatedAt).ToList();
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
        var fields = Json.ParseObject(v.Fields);
        var log = new ScopeLog();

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

        // Active standards (brand and policy) and the versions this review uses.
        var brandStd = await s.ReviewConfigs.GetActiveAsync(item.SiteId, ReviewConfigKind.Brand, ct);
        var policyStd = await s.ReviewConfigs.GetActiveAsync(item.SiteId, ReviewConfigKind.Policy, ct);
        var rulesCfg = await s.ReviewConfigs.GetActiveAsync(item.SiteId, ReviewConfigKind.Rules, ct);
        var std = StandardsBody.Merge(StandardsBody.Parse(brandStd?.Body), StandardsBody.Parse(policyStd?.Body));
        run.Standards = new JsonObject { ["rules"] = rulesCfg?.Version, ["brand"] = brandStd?.Version, ["policy"] = policyStd?.Version }.ToJsonString();
        if (std.Names.Count > 0 || std.Domains.Count > 0)
            policy = policy with
            {
                ProductNames = (policy.ProductNames ?? []).Concat(std.Names).Distinct().ToList(),
                AllowedLinkDomains = (policy.AllowedLinkDomains ?? []).Concat(std.Domains).Distinct().ToList(),
            };

        // Step 1: what changed? Compared with the live version; words also counted since the last AI-reviewed version.
        var isShared = item.Path.StartsWith(Paths.DataRoot + "/", StringComparison.Ordinal);
        var usedOn = isShared ? (await s.References.ListLiveReferrersAsync([item.Id], ct)).Count : 0;
        ChangeSet change;
        try
        {
            var live = item.LiveVersionId is { } lid && lid != v.Id ? await s.Versions.GetAsync(lid, ct) : null;
            var cumulative = 0;
            var lastAi = (await s.Reviews.QueryAsync(new ReviewRunQuery(item.SiteId, ReviewOutcome.AutoApproved, ItemId: item.Id, Take: 20), ct))
                .FirstOrDefault(r => r.VersionId != v.Id && UsedAi(r));
            if (lastAi is not null && live is not null && lastAi.VersionId != live.Id && await s.Versions.GetAsync(lastAi.VersionId, ct) is { } aiV)
                cumulative = ChangeClassifier.WordsBetween(Json.ParseObject(aiV.Fields), fields);
            change = ChangeClassifier.Classify(live is null ? null : Snapshot(item, live), Snapshot(item, v), policy.ChangeRules(site.Domains.FirstOrDefault()), isShared, cumulative);
            log.Json["baseline_version"] = live?.VersionNo;
            log.Json["cumulative_words"] = cumulative;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // When in doubt, check more: an unclassifiable change gets a full review.
            change = new ChangeSet(false, [new(ChangeClass.NewPage, "page", "classification failed: " + ex.Message)], 0, 0, ["*"], [], []);
        }
        var plan = ChangeClassifier.Plan(change, policy);

        // Code before AI: key facts settle claims they cover; passages are retrieved for the rest.
        var (factResults, uncovered) = StandardsChecks.KeyFacts(std, plan.ClaimSentences, now);
        foreach (var f in factResults)
            policyRules.Add(new ReviewCheck($"Key fact: {Shorten(f.Claim, 80)}", f.Passed, f.Evidence, f.Fact.Source, Deterministic: true));
        var allPassages = std.Passages.Concat(sources.SelectMany(x => StandardsPreparer.Split(x.Item1, x.Item2))).ToList();
        List<(string, string)> selected;
        if (plan.Policy == ReviewScopeKind.Changed)
        {
            var (passages, unsourced) = StandardsChecks.Retrieve(allPassages, uncovered);
            selected = passages.Select(x => (x.Source, x.Text)).ToList();
            // Code fails only claims that clearly need a source (figures, money, %, product names) when no passage matches them;
            // anything else is left to the scorer, which may pass well-established general knowledge.
            var hard = unsourced.Where(c => !policy.GeneralKnowledge || NeedsSource(c, policy.ProductNames ?? [])).ToList();
            unsourced = hard;
            if (allPassages.Count > 0)
                foreach (var claim in unsourced)
                    policyRules.Add(new ReviewCheck($"Claim: {Shorten(claim, 80)}", false,
                        "No passage in the site's policy sources matches this claim, so it can't be traced. Add a source or change the claim.", Deterministic: true));
            var needsAi = uncovered.Except(unsourced).Any() || (allPassages.Count == 0 && uncovered.Count > 0) || change.UnknownLinks.Count > 0
                          || change.Has(ChangeClass.LargerText) || change.Has(ChangeClass.BlockAdded);
            if (!needsAi)
            {
                plan = plan with { Policy = ReviewScopeKind.None, Skipped = [.. plan.Skipped, ("Policy", factResults.Count > 0
                    ? "every new claim was settled by the key-facts table or has no source" : "every new claim was settled by code")] };
            }
            uncovered = uncovered.Except(unsourced).ToList();
        }
        else if (plan.Policy == ReviewScopeKind.Full)
        {
            var total = sources.Sum(x => x.Item2.Length);
            selected = total <= 12_000 && std.Passages.Count == 0 ? sources
                : StandardsChecks.ForText(allPassages, ReviewText.Render(item, v, shared)).Select(x => (x.Source, x.Text)).ToList();
        }
        else selected = [];

        // Terms from the brand standards: code, never tokens.
        brandRules.AddRange(StandardsChecks.Terms(std, ReviewText.Render(item, v, shared)));

        var guide = std.Rules.Count > 0
            ? string.Join("\n", std.Rules.Select((r, i) => $"{i + 1}. {r}"))
            : policy.BrandGuide;
        var material = new ReviewMaterial(ReviewText.Render(item, v, shared), brief, guide, selected,
            $"{Shape.Kind(item.Kind)}{(schemaKey is null ? "" : ":" + schemaKey)}")
        {
            Outline = ReviewText.Outline(item, v),
            ChangedText = ReviewText.RenderChanged(item, v, plan.Units, shared),
            Claims = uncovered,
            ChangeSummary = change.Describe(),
            GeneralKnowledge = policy.GeneralKnowledge,
        };

        // Budget: estimate the AI calls this plan needs before spending anything.
        var estimate = 0;
        if (plan.Intent != ReviewScopeKind.None) estimate += ReviewPrompts.Intent(material, plan.Intent).EstimatedTokens;
        if (plan.Brand != ReviewScopeKind.None) estimate += ReviewPrompts.Brand(material, plan.Brand).EstimatedTokens;
        if (plan.Policy != ReviewScopeKind.None) estimate += ReviewPrompts.Policy(material, plan.Policy).EstimatedTokens;
        log.Estimated = estimate;
        if (forceApprover is null && estimate > policy.TokenBudget)
            forceApprover = $"This review would need about {estimate:N0} tokens, over the site's budget of {policy.TokenBudget:N0} per review, so a person must check it";

        log.Json["change_classes"] = new JsonArray(change.Findings.Select(f => (JsonNode)new JsonObject
        {
            ["class"] = Shape.Enum(f.Class), ["label"] = ChangeSet.Label(f.Class), ["unit"] = f.Unit, ["detail"] = f.Detail,
        }).ToArray());
        log.Json["summary"] = change.Describe();
        log.Json["words_changed"] = change.WordsChanged;
        log.Json["total_words"] = change.TotalWords;
        log.Json["claims"] = new JsonArray(plan.ClaimSentences.Select(c => (JsonNode)c!).ToArray());
        log.Json["unknown_links"] = new JsonArray(change.UnknownLinks.Select(c => (JsonNode)c!).ToArray());
        log.Json["units"] = new JsonArray(plan.Units.Select(c => (JsonNode)c!).ToArray());
        log.Json["floors"] = new JsonArray(plan.Floors.Select(c => (JsonNode)c!).ToArray());
        log.Json["key_facts"] = new JsonArray(factResults.Select(f => (JsonNode)new JsonObject { ["claim"] = f.Claim, ["fact"] = f.Fact.Fact, ["passed"] = f.Passed }).ToArray());
        log.Json["passages_sent"] = selected.Count;
        log.Json["budget"] = policy.TokenBudget;
        foreach (var sk in plan.Skipped) log.Skipped.Add(sk);

        return new Prepared(run, policy, material, ui, brandRules, policyRules, forceApprover, change, plan, log, usedOn);
    }

    private static bool UsedAi(ReviewRun r)
    {
        try { return Json.ParseObject(r.Scope)["ai_used"]?.GetValue<bool>() ?? true; } catch { return true; }
    }

    private static ChangeSnapshot Snapshot(Item item, ItemVersion v)
    {
        var meta = PageMeta.Parse(v.Meta);
        return new ChangeSnapshot(Json.ParseObject(v.Fields), meta.Title, meta.Description, meta.Url ?? Paths.TreePathToUrl(item.Path),
            Json.Hash(ContentBrief.Parse(v.Brief).ToJson()));
    }

    private static bool NeedsSource(string claim, IReadOnlyList<string> names) =>
        System.Text.RegularExpressions.Regex.IsMatch(claim, @"[$€£¥₹]|\d") ||
        names.Any(n => claim.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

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
        var plan = p.Plan;
        string Why(string check) => plan.Skipped.FirstOrDefault(x => x.Check == check).Why ?? "not needed for this change";
        static string ScopeName(ReviewScopeKind k) => k switch
        {
            ReviewScopeKind.Full => "whole page", ReviewScopeKind.Outline => "page outline and brief", ReviewScopeKind.Changed => "changed parts only", _ => "none",
        };

        DimensionResult intent;
        if (plan.Intent == ReviewScopeKind.None)
            intent = new DimensionResult(ReviewDimension.Intent, [], Skipped: true, Note: "AI check not needed: " + Why("Intent") + ".");
        else
        {
            intent = await ModelDimensionAsync(ReviewPrompts.Intent(p.Material, plan.Intent), p.Policy, [], p.Log, ScopeName(plan.Intent), ct);
            if (intent.Error is null && !intent.Passed)
            {
                // No point checking brand, policy and links on a draft that's about the wrong thing.
                const string why = "Not checked: intent failed.";
                p.Log.Skipped.Add(("Brand", "intent failed"));
                p.Log.Skipped.Add(("Policy", "intent failed"));
                return [intent,
                    new DimensionResult(ReviewDimension.Brand, [], Skipped: true, Note: why),
                    new DimensionResult(ReviewDimension.Policy, [], Skipped: true, Note: why),
                    p.Ui with { Skipped = true, Note = why }];
            }
        }
        static DimensionResult Off(ReviewDimension d) => new(d, [], Skipped: true, Note: "Switched off for this site.");
        Task<DimensionResult> Dim(ReviewDimension d, ReviewScopeKind scope, Func<ReviewModelRequest> request, IReadOnlyList<ReviewCheck> rules)
        {
            if (scope != ReviewScopeKind.None) return ModelDimensionAsync(request(), p.Policy, rules, p.Log, ScopeName(scope), ct);
            if (!p.Policy.IsOn(d) && rules.All(r => r.Passed)) return Task.FromResult(Off(d));
            // Code checks still count when the AI isn't needed.
            return Task.FromResult(new DimensionResult(d, rules, Note: "AI check not needed: " + Why(d.ToString()) + "."));
        }
        var brand = Dim(ReviewDimension.Brand, plan.Brand, () => ReviewPrompts.Brand(p.Material, plan.Brand), p.BrandRules);
        var policy = Dim(ReviewDimension.Policy, plan.Policy, () => ReviewPrompts.Policy(p.Material, plan.Policy), p.PolicyRules);
        await Task.WhenAll(brand, policy);
        return [intent, brand.Result, policy.Result, p.Policy.IsOn(ReviewDimension.UI) ? p.Ui : Off(ReviewDimension.UI)];
    }

    private async Task<DimensionResult> ModelDimensionAsync(ReviewModelRequest request, ReviewPolicy policy, IReadOnlyList<ReviewCheck> rules,
        ScopeLog log, string scope, CancellationToken ct)
    {
        var first = await ScoreOnceAsync(request, policy, rules, log, scope, ct);
        // Model by job: a borderline score from the small model is re-checked once by the larger one before the draft is returned.
        if (request.Tier == ModelTier.Small && first.Error is null && first.Score is int sc && first.Threshold is int th && sc < th && sc >= th - 5)
        {
            var second = await ScoreOnceAsync(request with { Tier = ModelTier.Large }, policy, rules, log, scope + ", re-checked by the larger model", ct);
            if (second.Error is null) return second with { Note = $"Borderline score {sc} from the small model; re-checked by the larger model." };
        }
        return first;
    }

    private async Task<DimensionResult> ScoreOnceAsync(ReviewModelRequest request, ReviewPolicy policy, IReadOnlyList<ReviewCheck> rules,
        ScopeLog log, string scope, CancellationToken ct)
    {
        var threshold = policy.ThresholdFor(request.Dimension);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ctx.Options.ReviewModelTimeout);
        try
        {
            var result = await ctx.ReviewModel.ScoreAsync(request, timeout.Token);
            log.Add(result.Usage);
            lock (log) log.Run.Add((request.Dimension.ToString(), scope, result.Model ?? ctx.ReviewModel.Name + (request.Tier == ModelTier.Small ? " (small)" : "")));
            var nearBand = threshold is int t && Math.Abs(result.Score - t) <= 5;
            var checks = result.Checks.Select(c => new ReviewCheck(c.Name, c.Passed, c.Evidence, c.Source,
                Reasoning: !c.Passed || nearBand ? c.Reasoning : null)).Concat(rules).ToList();
            return new DimensionResult(request.Dimension, checks, result.Score, threshold, Note: $"Scope: {scope}.");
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
            var log = p.Log;
            log.Json["ai_used"] = log.Run.Count > 0;
            log.Json["checks_run"] = new JsonArray(log.Run.Select(r => (JsonNode)new JsonObject { ["check"] = r.Check, ["scope"] = r.Scope, ["model"] = r.Model }).ToArray());
            log.Json["checks_skipped"] = new JsonArray(log.Skipped.DistinctBy(x => x.Check).Select(r => (JsonNode)new JsonObject { ["check"] = r.Check, ["why"] = r.Why }).ToArray());
            log.Json["estimated_tokens"] = log.Estimated;
            log.Json["tokens"] = new JsonObject { ["input"] = log.Usage.Input, ["output"] = log.Usage.Output, ["cache_read"] = log.Usage.CacheRead, ["cache_write"] = log.Usage.CacheWrite };
            run.Scope = log.Json.ToJsonString();
            run.Tokens = log.Usage.Total;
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
                live is null ? null : PageMeta.Parse(live.Meta).Url ?? Paths.TreePathToUrl(item.Path), schemaKey, p.UsedOnPages, p.Policy.SharedUsageLimit);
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
