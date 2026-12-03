using static LiteCMS.Services.Events;
using System.Diagnostics;
using System.Text.Json;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;
using LiteCMS.Workflow;

namespace LiteCMS.Services.Review;

public sealed record QueueEntry(ItemSummary Item, VersionSummary Version, string SubmittedBy, double AgeHours, string Risk, int UsedOnLivePages,
    int? CheckErrors, int? CheckWarnings, string? WhyHere = null, ReviewView? AgentReview = null);

/// <summary>
/// approval_queue: pending submissions by site, age and risk (risk grows with reach: live pages affected).
/// With agent review on, only content the agents could not auto-approve lands here, each with why it needs a person.
/// </summary>
public sealed class ApprovalQueue(CmsContext ctx)
{
    public async Task<IReadOnlyList<QueueEntry>> ExecuteAsync(CallerContext caller, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var siteId = site is null ? null : (await Load.SiteAsync(s, caller, site, Permission.Approve, ct)).Id;
        var pending = await s.Versions.QueryAsync(new VersionQuery(siteId, [VersionState.PendingApproval, VersionState.Approved], Take: 200), ct);
        var list = new List<QueueEntry>();
        foreach (var v in pending)
        {
            if (!caller.Has(v.SiteId, Permission.Approve)) continue;
            var item = await s.Items.GetAsync(v.ItemId, ct);
            if (item is null) continue;
            var usedOn = (await s.References.ListLiveReferrersAsync([item.Id], ct)).Count;
            var risk = usedOn > 20 || item.Path == $"{Paths.WebRoot}/{Paths.HomeSlug}" ? "high" : usedOn > 0 || item.LiveVersionId is not null ? "medium" : "low";
            var run = await s.CheckRuns.GetLatestAsync(v.Id, ct);
            if (run is { Errors: > 0 } && risk == "low") risk = "medium";
            var review = await s.Reviews.GetLatestAsync(v.Id, ct);
            var why = review is { Outcome: ReviewOutcome.AwaitingApproval } ? review.Reason
                : review is null && v.State == VersionState.PendingApproval ? "Submitted for approval (agent review is off for this site)" : null;
            list.Add(new QueueEntry(await Shape.ItemAsync(s, item, ct, latest: v), Shape.Version(v), v.SubmittedBy ?? v.CreatedBy,
                Math.Round((ctx.Clock.UtcNow - v.UpdatedAt).TotalHours, 1), risk, usedOn, run?.Errors, run?.Warnings,
                why, review is null ? null : ReviewView.From(review, v)));
        }
        return list.OrderByDescending(e => e.Risk == "high").ThenByDescending(e => e.AgeHours).ToList();
    }
}

public sealed record AffectedPage(string ItemId, string? Url, string Title);
public sealed record SubmissionReview(
    ItemSummary Item, VersionSummary Version, string? LiveVersionId, IReadOnlyList<DiffEntry> Changes,
    IReadOnlyList<CheckFinding> Findings, IReadOnlyList<AffectedPage> AffectedLivePages, IReadOnlyList<Comment> Comments, string PreviewUrl,
    CheckRun? SubmittedChecks, ReviewView? AgentReview = null, ContentBrief? Brief = null);

/// <summary>review_submission: what changed against live, check results, and which live pages a change affects.</summary>
public sealed class ReviewSubmission(CmsContext ctx)
{
    public async Task<SubmissionReview> ExecuteAsync(CallerContext caller, string itemOrVersion, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, itemOrVersion, Permission.ReadDrafts, i => i.LatestVersionId, ct, site);
        var live = item.LiveVersionId is null ? null : await s.Versions.GetAsync(item.LiveVersionId, ct);
        var changes = JsonDiff.Compute(
            live is null ? new System.Text.Json.Nodes.JsonObject() : new System.Text.Json.Nodes.JsonObject { ["fields"] = Json.ParseObject(live.Fields), ["meta"] = Json.ParseObject(live.Meta) },
            new System.Text.Json.Nodes.JsonObject { ["fields"] = Json.ParseObject(version.Fields), ["meta"] = Json.ParseObject(version.Meta) });
        var findings = await DraftChecks.RunAsync(ctx, s, caller, item, version, strict: true, ct);
        var affected = new List<AffectedPage>();
        foreach (var id in await s.References.ListLiveReferrersAsync([item.Id], ct))
            if (await s.Items.GetAsync(id, ct) is { } p) affected.Add(new AffectedPage(p.Id, Paths.TreePathToUrl(p.Path), p.Name));
        var comments = await s.Comments.ListByVersionAsync(version.Id, ct);
        return new SubmissionReview(await Shape.ItemAsync(s, item, ct, latest: version), Shape.Version(version), item.LiveVersionId, changes, findings,
            affected, comments, ctx.Preview.UrlFor(version.Id), await s.CheckRuns.GetLatestAsync(version.Id, ct),
            await s.Reviews.GetLatestAsync(version.Id, ct) is { } rr ? ReviewView.From(rr, version) : null, ContentBrief.Parse(version.Brief));
    }
}

public sealed record CommentInput(string Version, string Body, string? FieldPath = null);

public sealed class AddComment(CmsContext ctx)
{
    public async Task<WriteResult<Comment>> ExecuteAsync(CallerContext caller, CommentInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var v = await Load.VersionAsync(s, caller, input.Version, Permission.ReadDrafts, ct);
        var c = new Comment { VersionId = v.Id, FieldPath = input.FieldPath, AuthorId = caller.UserId, Body = input.Body.Trim(), CreatedAt = ctx.Clock.UtcNow };
        await s.Comments.AddAsync(c, ct);
        await Audit.WriteAsync(s, ctx, caller, "comment", $"Commented on v{v.VersionNo}{(input.FieldPath is null ? "" : $" at {input.FieldPath}")}.", v.SiteId, v.ItemId, v.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<Comment>("Comment added.", opts.DryRun, c);
    }
}

public sealed record ApproveInput(string Version, string? Comment = null, bool PublishNow = false, DateTimeOffset? PublishAt = null);
public sealed record ApproveResult(VersionSummary Version, PublishOutcome? Publish);

/// <summary>approve: separation of duties, strict checks (no references to unpublished content), optional schedule or immediate publish.</summary>
public sealed class Approve(CmsContext ctx)
{
    public async Task<WriteResult<ApproveResult>> ExecuteAsync(CallerContext caller, ApproveInput input, WriteOptions opts, CancellationToken ct = default)
    {
        string summary;
        ItemVersion version;
        Item item;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            (item, version) = await Load.TargetAsync(s, caller, input.Version, Permission.Approve, i => i.LatestVersionId, ct);
            ApprovalRules.EnsureCanApprove(version, caller.UserId);
            // Version binding: an agent review result (and so this approval) applies to one exact content version and brief.
            if (await s.Reviews.GetLatestAsync(version.Id, ct) is { Status: ReviewStatus.Completed } reviewed && reviewed.ReviewHash != ReviewHash.For(version))
                throw CmsException.Conflict($"v{version.VersionNo} changed after the AI review, so neither applies to what is there now.",
                    "Reject it so the author submits again; the review re-runs on the new content.");
            if (!opts.DryRun && (input.PublishNow || input.PublishAt is not null)) ctx.RequireStepUp(caller, "approve and publish");
            var findings = await DraftChecks.RunAsync(ctx, s, caller, item, version, strict: true, ct);
            var blocking = findings.Where(f => f.Severity == Severity.Error).ToList();
            if (blocking.Count > 0)
                throw CmsException.Invalid($"{blocking.Count} blocking problem(s); not approved.",
                    "Reject with these reasons, or publish the referenced items first.", blocking.Select(b => $"{b.Path}: {b.Message}").ToList());
            var evt = VersionWorkflow.Apply(version, WorkflowAction.Approve, caller.UserId, caller.Agent, input.Comment, ctx.Clock.UtcNow);
            version.ApprovedBy = caller.UserId;
            await DraftChecks.RecordAsync(ctx, s, version, "approve", findings, ct);
            if (input.PublishAt is not null) version.PublishAt = input.PublishAt.Value.ToUniversalTime();
            await s.Versions.UpdateAsync(version, ct);
            await s.Versions.AddEventAsync(evt, ct);
            if (!string.IsNullOrWhiteSpace(input.Comment))
                await s.Comments.AddAsync(new Comment { VersionId = version.Id, AuthorId = caller.UserId, Body = input.Comment!, CreatedAt = ctx.Clock.UtcNow, ResolvedAt = ctx.Clock.UtcNow }, ct);
            summary = $"Approved v{version.VersionNo} of {item.Path}" +
                      (version.PublishAt is { } at && !input.PublishNow ? $"; scheduled to publish at {at:u}." : ".");
            await Audit.WriteAsync(s, ctx, caller, "approve", summary, item.SiteId, item.Id, version.Id, ct: ct);
            await Webhooks.WebhookQueue.EnqueueAsync(s, ctx.Clock, item.SiteId, WebhookEvents.VersionApproved, VersionEvent(item, version), ct);
            if (opts.DryRun) return new WriteResult<ApproveResult>(summary, true, new ApproveResult(Shape.Version(version), null));
            await s.CommitAsync(ct);
        }
        PublishOutcome? outcome = null;
        if (input.PublishNow)
        {
            outcome = (await new Publish(ctx).ExecuteAsync(caller, new PublishInput([version.Id]), opts, ct)).Data;
            summary += " " + outcome.Summary;
        }
        return new WriteResult<ApproveResult>(summary, false, new ApproveResult(Shape.Version(version), outcome));
    }
}

public sealed record RejectInput(string Version, string Reason, IReadOnlyDictionary<string, string>? FieldComments = null);

/// <summary>reject: sends the version back to draft with reasons, as comments the author sees in my_work.</summary>
public sealed class Reject(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, RejectInput input, WriteOptions opts, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(input.Reason)) throw CmsException.Invalid("A rejection needs a reason the author can act on.");
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, input.Version, Permission.Approve, i => i.LatestVersionId, ct);
        var evt = VersionWorkflow.Apply(version, WorkflowAction.Reject, caller.UserId, caller.Agent, input.Reason, ctx.Clock.UtcNow);
        version.ApprovedBy = null;
        await s.Versions.UpdateAsync(version, ct);
        await s.Versions.AddEventAsync(evt, ct);
        await s.Comments.AddAsync(new Comment { VersionId = version.Id, AuthorId = caller.UserId, Body = input.Reason, CreatedAt = ctx.Clock.UtcNow }, ct);
        foreach (var (path, body) in input.FieldComments ?? new Dictionary<string, string>())
            await s.Comments.AddAsync(new Comment { VersionId = version.Id, FieldPath = path, AuthorId = caller.UserId, Body = body, CreatedAt = ctx.Clock.UtcNow }, ct);
        var summary = $"Rejected v{version.VersionNo} of {item.Path}: {input.Reason}";
        await Audit.WriteAsync(s, ctx, caller, "reject", summary, item.SiteId, item.Id, version.Id, ct: ct);
        await Webhooks.WebhookQueue.EnqueueAsync(s, ctx.Clock, item.SiteId, WebhookEvents.VersionRejected, VersionEvent(item, version, input.Reason), ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<VersionSummary>(summary, opts.DryRun, Shape.Version(version));
    }
}

public sealed record PublishInput(IReadOnlyList<string> Targets, string? Site = null);
public sealed record PublishOutcome(string Summary, string JobId, string Status, string? SnapshotId, int ObjectsWritten, int ObjectsReused,
    long ElapsedMs, IReadOnlyList<string> Published, string? Error);

/// <summary>
/// publish: pushes approved versions live (or recompiles already-live items, e.g. after a move).
/// The previous live version is archived; publishing just moves the live pointer.
/// </summary>
public sealed class Publish(CmsContext ctx)
{
    public async Task<WriteResult<PublishOutcome>> ExecuteAsync(CallerContext caller, PublishInput input, WriteOptions opts, CancellationToken ct = default)
    {
        if (input.Targets.Count == 0) throw CmsException.Invalid("Nothing to publish.", "Pass version ids (or item ids) of approved content.");
        var sw = Stopwatch.StartNew();
        string siteId;
        var itemIds = new List<string>();
        var labels = new List<string>();
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            string? site = null;
            foreach (var target in input.Targets)
            {
                var (item, version) = await Load.TargetAsync(s, caller, target, Permission.Publish, PickVersion, ct, input.Site);
                if (!opts.DryRun && itemIds.Count == 0 && labels.Count == 0) ctx.RequireStepUp(caller, "publish");
                site ??= item.SiteId;
                if (item.SiteId != site) throw CmsException.Invalid("A publish batch must stay within one site.");
                if (version.State == VersionState.Published && item.LiveVersionId == version.Id)
                {
                    itemIds.Add(item.Id);
                    labels.Add($"{item.Path} (republished)");
                    continue;
                }
                if (version.State == VersionState.PendingApproval)
                    throw CmsException.Conflict($"v{version.VersionNo} of {item.Path} is not approved yet.", "Run approve first (approve can publish_now).");
                await PublishFlow.MakeLiveAsync(ctx, s, caller, item, version, WorkflowAction.Publish, null, ct);
                itemIds.Add(item.Id);
                labels.Add($"{item.Path} v{version.VersionNo}");
            }
            siteId = site!;
            await Audit.WriteAsync(s, ctx, caller, "publish", $"Publishing {string.Join(", ", labels)}.", siteId, itemIds.Count == 1 ? itemIds[0] : null, ct: ct);
            if (opts.DryRun)
                return new WriteResult<PublishOutcome>($"Would publish {string.Join(", ", labels)}.", true,
                    new PublishOutcome("dry run", "", "dry_run", null, 0, 0, 0, labels, null));
            await s.CommitAsync(ct);
        }
        var job = await ctx.Publisher.PublishAsync(new PublishRequest(siteId, itemIds, false, caller.UserId), ct);
        return new WriteResult<PublishOutcome>(PublishFlow.Describe(job, labels, sw), false, PublishFlow.Outcome(job, labels, sw));
    }

    private static string? PickVersion(Item item) => item.LatestVersionId;
}

public sealed record UnpublishInput(string Item, string? Reason = null, string? Site = null, bool Force = false);

/// <summary>unpublish: takes an item down. Refused while live pages still reference it, unless an Admin forces it.</summary>
public sealed class Unpublish(CmsContext ctx)
{
    public async Task<WriteResult<PublishOutcome>> ExecuteAsync(CallerContext caller, UnpublishInput input, WriteOptions opts, bool emergency = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        Item item;
        string label;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            item = await Load.ItemAsync(s, caller, input.Item, emergency ? Permission.EmergencyPublishActions : Permission.Publish, ct, input.Site);
            if (!opts.DryRun) ctx.RequireStepUp(caller, emergency ? "emergency action" : "unpublish");
            if (item.LiveVersionId is null) throw CmsException.Conflict($"{item.Path} is not published.");
            if (emergency && string.IsNullOrWhiteSpace(input.Reason)) throw CmsException.Invalid("Emergency actions need a reason.");
            var referrers = (await s.References.ListLiveReferrersAsync([item.Id], ct)).Where(r => r != item.Id).ToList();
            if (referrers.Count > 0 && !(input.Force && emergency))
            {
                var names = (await s.Items.GetManyAsync(referrers, ct)).Select(i => Paths.TreePathToUrl(i.Path) ?? i.Path).Take(10);
                throw CmsException.Conflict($"{item.Path} is used by {referrers.Count} live page(s): {string.Join(", ", names)}.",
                    "Remove it from those pages (and publish them) first; only an Admin can force this.");
            }
            var live = await s.Versions.GetAsync(item.LiveVersionId, ct) ?? throw CmsException.NotFound("Version", item.LiveVersionId);
            var evt = VersionWorkflow.Apply(live, WorkflowAction.Unpublish, caller.UserId, caller.Agent, input.Reason, ctx.Clock.UtcNow);
            live.UnpublishAt = null;
            await s.Versions.UpdateAsync(live, ct);
            await s.Versions.AddEventAsync(evt, ct);
            item.LiveVersionId = null;
            await s.Items.UpdateAsync(item, ct);
            label = $"{item.Path} unpublished";
            await Audit.WriteAsync(s, ctx, caller, emergency ? "emergency_unpublish" : "unpublish", $"Unpublished {item.Path}. {input.Reason}".Trim(),
                item.SiteId, item.Id, live.Id, flagged: emergency, ct: ct);
            if (opts.DryRun) return new WriteResult<PublishOutcome>($"Would unpublish {item.Path}.", true, new PublishOutcome("dry run", "", "dry_run", null, 0, 0, 0, [label], null));
            await s.CommitAsync(ct);
        }
        var job = await ctx.Publisher.PublishAsync(new PublishRequest(item.SiteId, [item.Id], false, caller.UserId), ct);
        return new WriteResult<PublishOutcome>(PublishFlow.Describe(job, [label], sw), false, PublishFlow.Outcome(job, [label], sw));
    }
}

public sealed record RollbackInput(string Item, string? ToVersion = null, string? Site = null);

/// <summary>rollback: makes an earlier published version live again (versions are immutable, so this only moves a pointer).</summary>
public sealed class Rollback(CmsContext ctx)
{
    public async Task<WriteResult<PublishOutcome>> ExecuteAsync(CallerContext caller, RollbackInput input, WriteOptions opts, bool emergency = false, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        Item item;
        string label;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            item = await Load.ItemAsync(s, caller, input.Item, emergency ? Permission.EmergencyPublishActions : Permission.Publish, ct, input.Site);
            if (!opts.DryRun) ctx.RequireStepUp(caller, emergency ? "emergency action" : "rollback");
            var versions = await s.Versions.ListByItemAsync(item.Id, ct);
            ItemVersion? target;
            if (input.ToVersion is not null)
                target = versions.FirstOrDefault(v => v.Id == input.ToVersion || $"v{v.VersionNo}" == input.ToVersion)
                         ?? throw CmsException.NotFound("Version", input.ToVersion, $"Versions: {string.Join(", ", versions.Select(v => $"v{v.VersionNo} ({Shape.State(v.State)})"))}.");
            else
            {
                // The most recent archived version that was published before.
                target = null;
                foreach (var v in versions.Where(v => v.State == VersionState.Archived).OrderByDescending(v => v.VersionNo))
                    if ((await s.Versions.ListEventsAsync(v.Id, ct)).Any(e => e.ToState == VersionState.Published)) { target = v; break; }
                if (target is null) throw CmsException.Conflict("There is no earlier published version to roll back to.");
            }
            if (target.State != VersionState.Archived)
                throw CmsException.Conflict($"v{target.VersionNo} is {VersionWorkflow.Describe(target.State)}; only archived versions can be rolled back to.");
            await PublishFlow.MakeLiveAsync(ctx, s, caller, item, target, WorkflowAction.Rollback, "rollback", ct);
            label = $"{item.Path} rolled back to v{target.VersionNo}";
            await Audit.WriteAsync(s, ctx, caller, "rollback", label, item.SiteId, item.Id, target.Id, flagged: emergency, ct: ct);
            if (opts.DryRun) return new WriteResult<PublishOutcome>($"Would roll back {item.Path} to v{target.VersionNo}.", true, new PublishOutcome("dry run", "", "dry_run", null, 0, 0, 0, [label], null));
            await s.CommitAsync(ct);
        }
        var job = await ctx.Publisher.PublishAsync(new PublishRequest(item.SiteId, [item.Id], false, caller.UserId), ct);
        return new WriteResult<PublishOutcome>(PublishFlow.Describe(job, [label], sw), false, PublishFlow.Outcome(job, [label], sw));
    }
}

/// <summary>publish_status: tracks publish jobs from compile to live switch.</summary>
public sealed class PublishStatus(CmsContext ctx)
{
    public async Task<IReadOnlyList<PublishJob>> ExecuteAsync(CallerContext caller, string site, string? jobId = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadDrafts, ct);
        if (jobId is not null) return (await s.Publishing.GetJobAsync(jobId, ct)) is { } j && j.SiteId == st.Id ? [j] : [];
        return await s.Publishing.ListJobsAsync(st.Id, 10, ct);
    }
}

internal static class PublishFlow
{
    /// <summary>Moves the live pointer to <paramref name="version"/> and archives the previous live version.</summary>
    public static async Task MakeLiveAsync(CmsContext ctx, IStoreSession s, CallerContext caller, Item item, ItemVersion version,
        WorkflowAction action, string? comment, CancellationToken ct)
    {
        var now = ctx.Clock.UtcNow;
        if (item.LiveVersionId is not null && item.LiveVersionId != version.Id)
        {
            var previous = await s.Versions.GetAsync(item.LiveVersionId, ct);
            if (previous is not null && previous.State == VersionState.Published)
            {
                var pe = VersionWorkflow.Apply(previous, WorkflowAction.Replace, caller.UserId, caller.Agent, $"replaced by v{version.VersionNo}", now);
                await s.Versions.UpdateAsync(previous, ct);
                await s.Versions.AddEventAsync(pe, ct);
            }
        }
        var evt = VersionWorkflow.Apply(version, action, caller.UserId, caller.Agent, comment, now);
        version.PublishAt = null;
        await s.Versions.UpdateAsync(version, ct);
        await s.Versions.AddEventAsync(evt, ct);
        item.LiveVersionId = version.Id;
        await s.Items.UpdateAsync(item, ct);
        await s.References.PruneInactiveAsync(item.Id, ct);
        await s.Outbox.EnqueueAsync(OutboxKinds.VersionStateChanged, JsonSerializer.Serialize(new { version_id = version.Id, item_id = item.Id, site_id = item.SiteId }), ct);
    }

    public static PublishOutcome Outcome(PublishJob job, IReadOnlyList<string> labels, Stopwatch sw) =>
        new(Describe(job, labels, sw), job.Id, Shape.JobStatus(job.Status), job.SnapshotId, job.PagesWritten, job.ObjectsReused, sw.ElapsedMilliseconds, labels, job.Error);

    public static string Describe(PublishJob job, IReadOnlyList<string> labels, Stopwatch sw) =>
        job.Status == PublishJobStatus.Succeeded
            ? $"Live in {sw.ElapsedMilliseconds} ms: {string.Join(", ", labels)} ({job.PagesWritten} object(s) written, {job.ObjectsReused} reused)."
            : $"Publish job {job.Id} failed: {job.Error}. The content is marked published; run publish again to retry.";
}
