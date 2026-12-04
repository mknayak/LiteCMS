using static LiteCMS.Services.Events;
using System.Text.Json;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Workflow;

namespace LiteCMS.Services.Authoring;

public sealed record CheckResult(string ItemId, string VersionId, int Errors, int Warnings, IReadOnlyList<CheckFinding> Findings);

/// <summary>check_draft: runs the same checks an approver will see (schema, links, SEO, accessibility, policy).</summary>
public sealed class CheckDraft(CmsContext ctx)
{
    public async Task<CheckResult> ExecuteAsync(CallerContext caller, string itemOrVersion, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, itemOrVersion, Permission.ReadDrafts, i => i.LatestVersionId, ct, site);
        var findings = await DraftChecks.RunAsync(ctx, s, caller, item, version, strict: false, ct);
        return new CheckResult(item.Id, version.Id, findings.Count(f => f.Severity == Severity.Error), findings.Count(f => f.Severity == Severity.Warning), findings);
    }
}

public sealed record SubmitInput(string Item, string? Note = null, DateTimeOffset? PublishAt = null, DateTimeOffset? UnpublishAt = null, string? Site = null);

/// <summary>submit_for_approval: moves a draft to pending approval. Schema errors block submission; warnings travel with it.</summary>
public sealed class SubmitForApproval(CmsContext ctx)
{
    public Task<WriteResult<CheckResult>> ExecuteAsync(CallerContext caller, SubmitInput input, WriteOptions opts, CancellationToken ct = default) =>
        ExecuteAsync(caller, input, opts, allowAgentReview: true, ct);

    /// <summary>Bootstrap seeds demo content through the plain approval path (nothing to review yet, and no model may be configured).</summary>
    internal async Task<WriteResult<CheckResult>> ExecuteAsync(CallerContext caller, SubmitInput input, WriteOptions opts, bool allowAgentReview, CancellationToken ct)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, input.Item, Permission.SubmitForApproval, i => i.LatestVersionId, ct, input.Site);
        if (version.State != VersionState.Draft)
            throw CmsException.Conflict($"Version v{version.VersionNo} is {VersionWorkflow.Describe(version.State)}, not a draft.", "Edit the item to start a new draft.");
        if (input.PublishAt is { } pa && input.UnpublishAt is { } ua && ua <= pa)
            throw CmsException.Invalid("unpublish_at must be after publish_at.");

        var findings = await DraftChecks.RunAsync(ctx, s, caller, item, version, strict: false, ct);
        var errors = findings.Where(f => f.Severity == Severity.Error && f.Check is "schema" or "seo").ToList();
        if (errors.Count > 0)
            throw CmsException.Invalid($"{errors.Count} problem(s) must be fixed before submitting.", "Fix them with update_draft or set_seo, then submit again.",
                errors.Select(e => $"{e.Path}: {e.Message}").ToList());

        // Agent review: AI agents score the draft against its brief and the site's standards before any person sees it.
        var site = await s.Sites.GetAsync(item.SiteId, ct) ?? throw CmsException.NotFound("Site", item.SiteId);
        var review = allowAgentReview && ctx.ReviewPolicyFor(site).Enabled;
        if (review && Review.ContentBrief.Parse(version.Brief).MissingForReview() is { Count: > 0 } missing)
            throw CmsException.Invalid("AI review scores the draft against its brief, and the brief is incomplete.",
                "Ask the author what this is for, save it with set_brief (purpose, key points, audience, call to action, sources), then submit again.", missing);

        var evt = VersionWorkflow.Apply(version, review ? WorkflowAction.StartReview : WorkflowAction.Submit, caller.UserId, caller.Agent, input.Note, ctx.Clock.UtcNow);
        version.SubmittedBy = caller.UserId;
        version.SubmitNote = input.Note;
        version.PublishAt = input.PublishAt?.ToUniversalTime();
        version.UnpublishAt = input.UnpublishAt?.ToUniversalTime();
        await s.Versions.UpdateAsync(version, ct);
        await s.Versions.AddEventAsync(evt, ct);
        await DraftChecks.RecordAsync(ctx, s, version, "submit", findings, ct); // gate: checks run on every submission
        await s.Outbox.EnqueueAsync(OutboxKinds.VersionStateChanged, JsonSerializer.Serialize(new { version_id = version.Id, item_id = item.Id, site_id = item.SiteId }), ct);

        var warn = findings.Count(f => f.Severity != Severity.Info);
        var summary = review
            ? $"Submitted v{version.VersionNo} of {item.Path}. AI agents are reviewing it now (intent, then brand, policy and UI); get_review shows the result."
            : $"Submitted v{version.VersionNo} of {item.Path} for approval" + (warn > 0 ? $" with {warn} finding(s) for the approver." : ".");
        await Audit.WriteAsync(s, ctx, caller, "submit_for_approval", summary, item.SiteId, item.Id, version.Id, ct: ct);
        await Webhooks.WebhookQueue.EnqueueAsync(s, ctx.Clock, item.SiteId, WebhookEvents.VersionSubmitted, VersionEvent(item, version), ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<CheckResult>(summary, opts.DryRun,
            new CheckResult(item.Id, version.Id, findings.Count(f => f.Severity == Severity.Error), findings.Count(f => f.Severity == Severity.Warning), findings));
    }
}

/// <summary>withdraw_submission: pulls a pending submission back to draft.</summary>
public sealed class WithdrawSubmission(CmsContext ctx)
{
    public async Task<WriteResult<VersionSummary>> ExecuteAsync(CallerContext caller, string itemOrVersion, WriteOptions opts, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, itemOrVersion, Permission.SubmitForApproval, i => i.LatestVersionId, ct, site);
        var evt = VersionWorkflow.Apply(version, WorkflowAction.Withdraw, caller.UserId, caller.Agent, "withdrawn", ctx.Clock.UtcNow);
        await s.Versions.UpdateAsync(version, ct);
        await s.Versions.AddEventAsync(evt, ct);
        var summary = $"Withdrew v{version.VersionNo} of {item.Path}; it is a draft again.";
        await Audit.WriteAsync(s, ctx, caller, "withdraw_submission", summary, item.SiteId, item.Id, version.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<VersionSummary>(summary, opts.DryRun, Shape.Version(version));
    }
}

public sealed record RequestSchemaInput(string Site, string Summary, string? Detail = null);

/// <summary>request_schema: authors never get schemas created for them; they file a request to the site's developers.</summary>
public sealed class RequestSchema(CmsContext ctx)
{
    public async Task<WriteResult<SchemaRequest>> ExecuteAsync(CallerContext caller, RequestSchemaInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.RequestSchema, ct);
        var req = new SchemaRequest { SiteId = site.Id, RequestedBy = caller.UserId, Summary = input.Summary.Trim(), Detail = input.Detail, CreatedAt = ctx.Clock.UtcNow };
        await s.SchemaRequests.AddAsync(req, ct);
        var summary = $"Filed schema request {req.Id}: {req.Summary}";
        await Audit.WriteAsync(s, ctx, caller, "request_schema", summary, site.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<SchemaRequest>(summary, opts.DryRun, req);
    }
}

public sealed record WorkEntry(ItemSummary Item, VersionSummary Version, IReadOnlyList<string> Comments);
public sealed record MyWorkResult(IReadOnlyList<WorkEntry> Drafts, IReadOnlyList<WorkEntry> Pending, IReadOnlyList<WorkEntry> Rejected,
    IReadOnlyList<WorkEntry>? InReview = null, IReadOnlyList<WorkEntry>? ReturnedByAgent = null);

/// <summary>my_work: the author's drafts, pending submissions, rejections and drafts returned by the AI Agent, with comments.</summary>
public sealed class MyWork(CmsContext ctx)
{
    public async Task<MyWorkResult> ExecuteAsync(CallerContext caller, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var siteId = site is null ? null : (await Load.SiteAsync(s, site, ct)).Id;
        var mine = await s.Versions.QueryAsync(new VersionQuery(siteId,
            [VersionState.Draft, VersionState.PendingApproval, VersionState.InReview, VersionState.Returned], caller.UserId, Take: 100), ct);
        var drafts = new List<WorkEntry>();
        var pending = new List<WorkEntry>();
        var rejected = new List<WorkEntry>();
        var inReview = new List<WorkEntry>();
        var returned = new List<WorkEntry>();
        foreach (var v in mine)
        {
            var item = await s.Items.GetAsync(v.ItemId, ct);
            if (item is null || item.ArchivedAt is not null || !caller.Has(item.SiteId, Permission.ReadDrafts)) continue;
            if (v.State == VersionState.Returned && item.LatestVersionId != v.Id) continue; // already superseded by a newer draft
            var events = await s.Versions.ListEventsAsync(v.Id, ct);
            var comments = (await s.Comments.ListByVersionAsync(v.Id, ct)).Where(c => c.ResolvedAt is null)
                .Select(c => c.FieldPath is null ? c.Body : $"{c.FieldPath}: {c.Body}").ToList();
            var entry = new WorkEntry(await Shape.ItemAsync(s, item, ct, latest: v), Shape.Version(v), comments);
            if (v.State == VersionState.PendingApproval) pending.Add(entry);
            else if (v.State == VersionState.InReview) inReview.Add(entry);
            else if (v.State == VersionState.Returned) returned.Add(entry);
            else if (events.LastOrDefault() is { FromState: VersionState.PendingApproval or VersionState.Approved, ToState: VersionState.Draft } last
                     && last.ActorUserId != caller.UserId) rejected.Add(entry);
            else drafts.Add(entry);
        }
        return new MyWorkResult(drafts, pending, rejected, inReview, returned);
    }
}
