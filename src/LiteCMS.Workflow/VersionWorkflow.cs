using LiteCMS.Core;

namespace LiteCMS.Workflow;

public enum WorkflowAction { Submit, Withdraw, Approve, Reject, Publish, Unpublish, Rollback, Replace }

/// <summary>
/// Version state machine.
/// Draft → PendingApproval (submit) → Approved (approve) or Draft (reject) → Published (publish)
/// → Archived (unpublish, or replaced by a newer published version) → Published (rollback).
/// </summary>
public static class VersionWorkflow
{
    private static readonly Dictionary<(VersionState From, WorkflowAction Action), VersionState> Transitions = new()
    {
        [(VersionState.Draft, WorkflowAction.Submit)] = VersionState.PendingApproval,
        [(VersionState.PendingApproval, WorkflowAction.Withdraw)] = VersionState.Draft,
        [(VersionState.PendingApproval, WorkflowAction.Reject)] = VersionState.Draft,
        [(VersionState.PendingApproval, WorkflowAction.Approve)] = VersionState.Approved,
        [(VersionState.Approved, WorkflowAction.Reject)] = VersionState.Draft,
        [(VersionState.Approved, WorkflowAction.Publish)] = VersionState.Published,
        [(VersionState.Published, WorkflowAction.Unpublish)] = VersionState.Archived,
        [(VersionState.Published, WorkflowAction.Replace)] = VersionState.Archived,
        [(VersionState.Archived, WorkflowAction.Rollback)] = VersionState.Published,
    };

    public static bool CanApply(VersionState from, WorkflowAction action) => Transitions.ContainsKey((from, action));

    public static VersionState Next(VersionState from, WorkflowAction action)
    {
        if (Transitions.TryGetValue((from, action), out var to)) return to;
        var allowed = Transitions.Keys.Where(k => k.From == from).Select(k => k.Action.ToString().ToLowerInvariant()).ToList();
        throw CmsException.Conflict(
            $"Cannot {action.ToString().ToLowerInvariant()} a version that is {Describe(from)}.",
            allowed.Count == 0 ? null : $"From {Describe(from)} you can: {string.Join(", ", allowed)}.");
    }

    /// <summary>Applies a transition and returns the event to record.</summary>
    public static VersionEvent Apply(ItemVersion version, WorkflowAction action, string actorUserId, string? agent, string? comment, DateTimeOffset now)
    {
        var from = version.State;
        var to = Next(from, action);
        version.State = to;
        version.UpdatedAt = now;
        return new VersionEvent
        {
            VersionId = version.Id, FromState = from, ToState = to,
            ActorUserId = actorUserId, Agent = agent, Comment = comment, At = now,
        };
    }

    /// <summary>Drafts are edited in place; anything else is immutable content.</summary>
    public static bool IsEditable(VersionState state) => state == VersionState.Draft;

    public static string Describe(VersionState s) => s switch
    {
        VersionState.Draft => "a draft",
        VersionState.PendingApproval => "pending approval",
        VersionState.Approved => "approved",
        VersionState.Published => "published",
        VersionState.Archived => "archived",
        _ => s.ToString(),
    };
}

/// <summary>Separation of duties and per-section approval rules.</summary>
public static class ApprovalRules
{
    /// <summary>The approver of a version must differ from its author; AI never approves on its own behalf.</summary>
    public static void EnsureCanApprove(ItemVersion version, string approverUserId)
    {
        if (string.Equals(version.CreatedBy, approverUserId, StringComparison.Ordinal) ||
            string.Equals(version.SubmittedBy, approverUserId, StringComparison.Ordinal))
            throw CmsException.Forbidden("You can't approve your own change.", "Ask another approver on this site to review it.");
    }
}
