using System.ComponentModel;
using System.Text.Json;
using LiteCMS.Core;
using LiteCMS.Repository;
using LiteCMS.Services;
using LiteCMS.Services.Admin;
using LiteCMS.Services.Review;
using LiteCMS.Services.Schemas;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace LiteCMS.MCP.Tools;

/// <summary>Approver profile. Nobody approves their own change, and the AI never approves without the approver's explicit call.</summary>
[McpServerToolType, ToolProfile(Role.Approver)]
public sealed class ApproverTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    private const string DryRun = "Validate and show what would happen without changing anything.";

    [McpServerTool(Name = "approval_queue", ReadOnly = true), Description("Pending (and approved-but-unpublished) submissions by site, age and risk.")]
    public Task<string> ApprovalQueue(string? site = null) => Read(c => new ApprovalQueue(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "review_submission", ReadOnly = true), Description("What changed against the live version, check results (strict), live pages affected, comments and a preview link. Summarise this for the approver.")]
    public Task<string> ReviewSubmission([Description("Version id, or item id/path (latest version).")] string item, string? site = null) =>
        Read(c => new ReviewSubmission(ctx).ExecuteAsync(c, item, site));

    [McpServerTool(Name = "comment"), Description("Adds a review comment on a field (JSON path) or the whole version.")]
    public Task<string> Comment(string version_id, string body, string? field_path = null, bool dry_run = false, string? idempotency_key = null) =>
        Write("comment", dry_run, idempotency_key, (c, o) => new AddComment(ctx).ExecuteAsync(c, new CommentInput(version_id, body, field_path), o));

    [McpServerTool(Name = "approve"), Description("Approves a version. Optionally publish immediately (publish_now) or schedule (publish_at, ISO 8601). Only call this when the human approver has explicitly said to approve.")]
    public Task<string> Approve([Description("Version id or item id.")] string version_id, string? comment = null, bool publish_now = false, DateTimeOffset? publish_at = null,
        [Description(DryRun)] bool dry_run = false, string? idempotency_key = null) =>
        Write("approve", dry_run, idempotency_key, (c, o) => new Approve(ctx).ExecuteAsync(c, new ApproveInput(version_id, comment, publish_now, publish_at), o));

    [McpServerTool(Name = "reject"), Description("Sends a version back to Draft with a reason and optional per-field comments ({ \"$.zones.main[0].inline.body\": \"too long\" }).")]
    public Task<string> Reject(string version_id, string reason, JsonElement? field_comments = null, [Description(DryRun)] bool dry_run = false, string? idempotency_key = null) =>
        Write("reject", dry_run, idempotency_key, (c, o) =>
        {
            var fc = Obj(field_comments)?.ToDictionary(k => k.Key, v => v.Value?.ToString() ?? "");
            return new Reject(ctx).ExecuteAsync(c, new RejectInput(version_id, reason, fc), o);
        });

    [McpServerTool(Name = "publish"), Description("Pushes approved versions live (batch within one site), or republishes already-live items (e.g. after move_page). Returns the publish time.")]
    public Task<string> Publish([Description("Version ids or item ids.")] string[] targets, string? site = null, [Description(DryRun)] bool dry_run = false, string? idempotency_key = null) =>
        Write("publish", dry_run, idempotency_key, (c, o) => new Publish(ctx).ExecuteAsync(c, new PublishInput(targets, site), o));

    [McpServerTool(Name = "unpublish"), Description("Takes an item down. Refused while live pages still use it.")]
    public Task<string> Unpublish(string item, string? reason = null, string? site = null, [Description(DryRun)] bool dry_run = false, string? idempotency_key = null) =>
        Write("unpublish", dry_run, idempotency_key, (c, o) => new Unpublish(ctx).ExecuteAsync(c, new UnpublishInput(item, reason, site), o));

    [McpServerTool(Name = "rollback"), Description("Makes an earlier published version live again (default: the previous one).")]
    public Task<string> Rollback(string item, [Description("Version id or 'v3'.")] string? to_version = null, string? site = null, [Description(DryRun)] bool dry_run = false, string? idempotency_key = null) =>
        Write("rollback", dry_run, idempotency_key, (c, o) => new Rollback(ctx).ExecuteAsync(c, new RollbackInput(item, to_version, site), o));

    [McpServerTool(Name = "publish_status", ReadOnly = true), Description("Recent publish jobs for a site, or one job by id.")]
    public Task<string> PublishStatus(string site, string? job_id = null) => Read(c => new PublishStatus(ctx).ExecuteAsync(c, site, job_id));
}

/// <summary>Developer profile: schemas, components, zones. The AI drafts JSON Schema; the developer promotes it.</summary>
[McpServerToolType, ToolProfile(Role.Developer)]
public sealed class DeveloperTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    [McpServerTool(Name = "save_schema_draft"), Description("Saves a JSON Schema (draft) for a page, content, component or media type, and shows its impact versus the current version. Extensions: x-zones (page zones: { zone: { allow: [components], max } }), x-ref (property holds a reference: { kind: media|page|content }), x-search (title|body|keyword|facet|none). Registering a component = saving a component schema; changing zones = saving the page schema.")]
    public Task<string> SaveSchemaDraft([Description("Site key; omit for a global schema (global admin).")] string? site, [Description("PascalCase key, e.g. Carousel.")] string key, string name,
        [Description("page, content, component or media.")] string kind, [Description("JSON Schema document.")] JsonElement json,
        bool dry_run = false, string? idempotency_key = null) =>
        Write("save_schema_draft", dry_run, idempotency_key, (c, o) => new SaveSchemaDraft(ctx).ExecuteAsync(c, new SaveSchemaInput(site, key, name, kind, Obj(json)!), o));

    [McpServerTool(Name = "promote_schema"), Description("Moves the latest schema draft to Active (immutable from then on). Breaking changes that affect existing items need accept_breaking.")]
    public Task<string> PromoteSchema(string? site, string key, bool accept_breaking = false, bool dry_run = false, string? idempotency_key = null) =>
        Write("promote_schema", dry_run, idempotency_key, (c, o) => new PromoteSchema(ctx).ExecuteAsync(c, new PromoteSchemaInput(site, key, accept_breaking), o));

    [McpServerTool(Name = "deprecate_schema"), Description("Blocks new items of a schema while existing ones stay published.")]
    public Task<string> DeprecateSchema(string? site, string key, bool dry_run = false, string? idempotency_key = null) =>
        Write("deprecate_schema", dry_run, idempotency_key, (c, o) => new DeprecateSchema(ctx).ExecuteAsync(c, site, key, o));

    [McpServerTool(Name = "schema_requests"), Description("Lists open schema/component requests from authors, or resolves one (pass request_id plus resolution).")]
    public Task<string> SchemaRequestsTool(string site, string? request_id = null, string? resolution = null, bool declined = false, bool include_closed = false, bool dry_run = false) =>
        request_id is null
            ? Read(c => new SchemaRequests(ctx).ListAsync(c, site, !include_closed))
            : Write("schema_requests", dry_run, null, (c, o) => new SchemaRequests(ctx).ResolveAsync(c, request_id, declined, resolution ?? "resolved", o));

    [McpServerTool(Name = "republish_site"), Description("Recompiles every live page and item of a site, e.g. after a schema change.")]
    public Task<string> RepublishSite(string site) => Write("republish_site", false, null, (c, _) => new RepublishSite(ctx).ExecuteAsync(c, site));
}

/// <summary>Admin profile: sites, sections, users, groups, keys, audit, emergencies.</summary>
[McpServerToolType, ToolProfile(Role.Admin)]
public sealed class AdminTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    [McpServerTool(Name = "manage_site"), Description("Creates a site (action=create; adds /web, /data and default Authors/Approvers/Developers/Admins groups) or updates one (action=update). settings is merged: { layout: { nav, footer }, theme: { accent }, policy: { banned_terms } }.")]
    public Task<string> ManageSite([Description("create or update")] string action, string key, string? name = null, string[]? domains = null, string[]? locales = null,
        string? default_locale = null, JsonElement? settings = null, bool dry_run = false, string? idempotency_key = null) =>
        Write("manage_site", dry_run, idempotency_key, (c, o) =>
        {
            var input = new SiteInput(key, name, domains, locales, default_locale, Obj(settings));
            return action switch
            {
                "create" => new ManageSite(ctx).CreateAsync(c, input, o),
                "update" => new ManageSite(ctx).UpdateAsync(c, input, o),
                _ => throw new McpException("action must be create or update."),
            };
        });

    [McpServerTool(Name = "create_section"), Description("Creates a top-level section (folder) authors can publish under, e.g. parent /web, slug products.")]
    public Task<string> CreateSection(string site, [Description("Parent tree path (/web, /data) or URL.")] string parent, string slug, string name, bool dry_run = false, string? idempotency_key = null) =>
        Write("create_section", dry_run, idempotency_key, (c, o) => new CreateSection(ctx).ExecuteAsync(c, new SectionInput(site, parent, slug, name), o));

    [McpServerTool(Name = "manage_users"), Description("action=list | invite (email, name) | deactivate (email; revokes keys) | reactivate (email).")]
    public Task<string> ManageUsers(string action, string? email = null, string? name = null, bool dry_run = false, string? idempotency_key = null) =>
        action == "list"
            ? Read(c => new ManageUsers(ctx).ListAsync(c))
            : Write("manage_users", dry_run, idempotency_key, (c, o) => action switch
            {
                "invite" => new ManageUsers(ctx).InviteAsync(c, email ?? throw new McpException("email is required."), name ?? email, o),
                "deactivate" => new ManageUsers(ctx).SetActiveAsync(c, email ?? throw new McpException("email is required."), false, o),
                "reactivate" => new ManageUsers(ctx).SetActiveAsync(c, email ?? throw new McpException("email is required."), true, o),
                _ => throw new McpException("action must be list, invite, deactivate or reactivate."),
            });

    [McpServerTool(Name = "manage_groups"), Description("action=list (site) | create (site, name, roles) | update (group_id, add_members, remove_members by email, roles). Roles: author, approver, developer, admin, visitor.")]
    public Task<string> ManageGroups(string action, string? site = null, string? group_id = null, string? name = null, string[]? roles = null,
        string[]? add_members = null, string[]? remove_members = null, bool dry_run = false, string? idempotency_key = null) =>
        action == "list"
            ? Read(c => new ManageGroups(ctx).ListAsync(c, site))
            : Write("manage_groups", dry_run, idempotency_key, (c, o) => action switch
            {
                "create" => new ManageGroups(ctx).CreateAsync(c, site, name ?? throw new McpException("name is required."), roles ?? [], o),
                "update" => new ManageGroups(ctx).UpdateAsync(c, group_id ?? throw new McpException("group_id is required."), add_members, remove_members, roles, o),
                _ => throw new McpException("action must be list, create or update."),
            });

    [McpServerTool(Name = "manage_api_keys"), Description("action=issue (email, name, optional site, days) | list (optional email) | revoke (key_id). Issued tokens are shown once.")]
    public Task<string> ManageApiKeys(string action, string? email = null, string? name = null, string? site = null, int days = 30, string? key_id = null, bool dry_run = false) =>
        action == "list"
            ? Read(c => new ManageApiKeys(ctx).ListAsync(c, email))
            : Write("manage_api_keys", dry_run, null, (c, o) => action switch
            {
                "issue" => (Task<object>)Box(new ManageApiKeys(ctx).IssueAsync(c, email ?? c.Email, name ?? "mcp", site, days, o)),
                "revoke" => Box(new ManageApiKeys(ctx).RevokeAsync(c, key_id ?? throw new McpException("key_id is required."), o)),
                _ => throw new McpException("action must be issue, list or revoke."),
            });

    [McpServerTool(Name = "audit_log", ReadOnly = true), Description("Searches activity by site, user email, item or agent.")]
    public Task<string> AuditLog(string? site = null, string? user_email = null, string? item = null, string? agent = null, int take = 50) =>
        Read(c => new AuditLog(ctx).ExecuteAsync(c, site, user_email, item, agent, take));

    [McpServerTool(Name = "emergency_unpublish", Destructive = true), Description("Takes content down during an incident, even if live pages use it (force). Always flagged in the audit log; needs a reason.")]
    public Task<string> EmergencyUnpublish(string item, string reason, string? site = null, bool force = false) =>
        Write("emergency_unpublish", false, null, (c, o) => new Unpublish(ctx).ExecuteAsync(c, new UnpublishInput(item, reason, site, force), o, emergency: true));

    [McpServerTool(Name = "emergency_rollback", Destructive = true), Description("Rolls a page back during an incident. Always flagged in the audit log.")]
    public Task<string> EmergencyRollback(string item, string? to_version = null, string? site = null) =>
        Write("emergency_rollback", false, null, (c, o) => new Rollback(ctx).ExecuteAsync(c, new RollbackInput(item, to_version, site), o, emergency: true));

    private static async Task<object> Box<T>(Task<T> t) => (await t)!;
}
