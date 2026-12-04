using System.ComponentModel;
using System.Text.Json;
using LiteCMS.Core;
using LiteCMS.Repository;
using LiteCMS.Services;
using LiteCMS.Services.Admin;
using LiteCMS.Services.Channels;
using LiteCMS.Services.Prompts;
using LiteCMS.Services.Review;
using LiteCMS.Services.Schemas;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace LiteCMS.MCP.Tools;

/// <summary>
/// Approver profile. Nobody approves their own change, and the AI client never approves without the approver's explicit call.
/// (Auto-approval is the review agents' decision under the site's policy, recorded as the AI Agent, never an approver's tool call.)
/// </summary>
[McpServerToolType, ToolProfile(Role.Approver)]
public sealed class ApproverTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    private const string DryRun = "Validate and show what would happen without changing anything.";

    [McpServerTool(Name = "approval_queue", ReadOnly = true), Description("Pending (and approved-but-unpublished) submissions by site, age and risk. With AI review on, these are only what the agents could not auto-approve; why_here says why (e.g. new URL, legal content, scorer unavailable) and agent_review has their findings.")]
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

    [McpServerTool(Name = "spot_checks", ReadOnly = true), Description("Auto-approved drafts picked at random for a person to confirm, recent auto-approvals, and how often people have disagreed with the agents.")]
    public Task<string> SpotChecks(string site) => Read(c => new SpotChecks(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "spot_check"), Description("Records whether you agree with an auto-approval (verdict agree|disagree; disagree needs a note on what the agents missed). Doesn't change what's live: unpublish or roll back separately if needed.")]
    public Task<string> SpotCheck([Description("Review run id from spot_checks.")] string review_id, string verdict, string? note = null,
        [Description(DryRun)] bool dry_run = false, string? idempotency_key = null) =>
        Write("spot_check", dry_run, idempotency_key, (c, o) => new RecordSpotCheck(ctx).ExecuteAsync(c, new SpotCheckInput(review_id, verdict, note), o));

    [McpServerTool(Name = "publish_status", ReadOnly = true), Description("Recent publish jobs for a site, or one job by id.")]
    public Task<string> PublishStatus(string site, string? job_id = null) => Read(c => new PublishStatus(ctx).ExecuteAsync(c, site, job_id));
}

/// <summary>Developer profile: schemas, components, zones. The AI drafts JSON Schema; the developer promotes it.</summary>
[McpServerToolType, ToolProfile(Role.Developer)]
public sealed class DeveloperTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    [McpServerTool(Name = "save_schema_draft"), Description("Saves a JSON Schema (draft) for a page, content, component or media type, and shows its impact versus the current version. Extensions: x-zones (page zones: { zone: { allow: [components], max } }), x-ref (property holds a reference: { kind: media|page|content }), x-search (title|body|keyword|facet|none). Registering a component = saving a component schema; changing zones = saving the page schema. Multi-site: a site schema can start with \"x-extends\": \"<GlobalKey>\" to add fields/zones to a global schema; promoting the global schema later rolls it out to every site that extends it.")]
    public Task<string> SaveSchemaDraft([Description("Site key; omit for a global schema (global admin).")] string? site, [Description("PascalCase key, e.g. Carousel.")] string key, string name,
        [Description("page, content, component or media.")] string kind, [Description("JSON Schema document.")] JsonElement json,
        bool dry_run = false, string? idempotency_key = null) =>
        Write("save_schema_draft", dry_run, idempotency_key, (c, o) => new SaveSchemaDraft(ctx).ExecuteAsync(c, new SaveSchemaInput(site, key, name, kind, Obj(json)!), o));

    [McpServerTool(Name = "promote_schema"), Description("Moves the latest schema draft to Active (immutable from then on). Breaking changes that affect existing items need accept_breaking. Promoting a global schema also re-applies it to site schemas that extend it.")]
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

    [McpServerTool(Name = "register_channel"), Description("Registers or updates a channel: preview_url_pattern with {json_url}, {url}, {version}, {site}, and component mappings [{ component, renderer, fallback }]. For the built-in web channel, renderers/fallbacks are Hero, RichText, Carousel, Testimonial, generic or hidden.")]
    public Task<string> RegisterChannel(string site, [Description("web, app, email, ...")] string key, string name, string? preview_url_pattern = null,
        [Description("[{ \"component\": \"Gallery\", \"renderer\": \"Carousel\", \"fallback\": \"generic\" }]")] JsonElement? components = null,
        bool dry_run = false, string? idempotency_key = null) =>
        Write("register_channel", dry_run, idempotency_key, (c, o) =>
        {
            List<ComponentMapping>? maps = null;
            if (components is { ValueKind: JsonValueKind.Array } arr)
                maps = arr.EnumerateArray().Select(e => new ComponentMapping(
                    e.GetProperty("component").GetString()!,
                    e.TryGetProperty("renderer", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null,
                    e.TryGetProperty("fallback", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString()! : "generic")).ToList();
            return new RegisterChannel(ctx).ExecuteAsync(c, new RegisterChannelInput(site, key, name, preview_url_pattern, maps), o);
        });

    [McpServerTool(Name = "validate_contract", ReadOnly = true), Description("Checks that every component allowed in a zone, or used on a live page, can be rendered (renderer or fallback) by every channel.")]
    public Task<string> ValidateContract(string site) => Read(c => new ValidateContract(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "republish_site"), Description("Recompiles every live page and item of a site, e.g. after a schema change.")]
    public Task<string> RepublishSite(string site) => Write("republish_site", false, null, (c, _) => new RepublishSite(ctx).ExecuteAsync(c, site));
}

/// <summary>Admin profile: sites, sections, users, groups, keys, audit, emergencies.</summary>
[McpServerToolType, ToolProfile(Role.Admin)]
public sealed class AdminTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    [McpServerTool(Name = "get_review_policy", ReadOnly = true), Description("The AI review settings that apply to a site: on/off, thresholds per dimension, manual-approval list, spot-check rate, brand guide, policy sources, and whether a review model is configured.")]
    public Task<string> GetReviewPolicy(string site) => Read(c => new GetReviewPolicy(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "set_review_policy"), Description("Changes a site's AI review settings (merge patch): { \"enabled\": true, \"thresholds\": { \"intent\": 90, \"brand\": 85, \"policy\": 85 }, \"manual_approval\": { \"new_url\": true, \"url_change\": true, \"schemas\": [\"LegalPage\"], \"paths\": [\"/legal\"] }, \"spot_check_rate\": 0.05, \"brand_guide\": \"...\", \"policy_sources\": [\"/data/...\"] }. Content on the manual-approval list always needs an Approver.")]
    public Task<string> SetReviewPolicy(string site, [Description("Merge patch for the review settings.")] JsonElement patch, bool dry_run = false, string? idempotency_key = null) =>
        Write("set_review_policy", dry_run, idempotency_key, (c, o) => new SetReviewPolicy(ctx).ExecuteAsync(c, new SetReviewPolicyInput(site, Obj(patch)!), o));

    [McpServerTool(Name = "review_configs", ReadOnly = true), Description("Every version of the site's agent review rules and brand/policy standards (draft, active, retired, rejected), newest first, with what applies now. kind: rules, brand or policy (omit for all).")]
    public Task<string> ReviewConfigs(string site, string? kind = null) => Read(c => new ListReviewConfigs(ctx).ExecuteAsync(c, site, kind));

    [McpServerTool(Name = "propose_review_config"), Description("Proposes a new version (a draft) of the review rules or the brand/policy standards. kind=rules: body is the full rules JSON, or patch merges into the current rules (thresholds, manual_approval, minor_edit_words, token_budget, shared_usage_limit, allowed_link_domains, product_names, dimensions, spot_check_rate). kind=brand|policy: body/patch with sources [{ name, kind: guide|terms|policy, text } or { ref: \"/data/...\" }] are prepared by code into numbered rules, preferred_terms [{use, not}], banned_terms, key_facts [{fact, value, unit, valid_until, source, match}] and ~300-word passages; you can also write rules, terms, names, domains and key_facts directly. A draft needs a dry run, then a different Admin's approval.")]
    public Task<string> ProposeReviewConfig(string site, [Description("rules, brand or policy")] string kind, JsonElement? body = null, JsonElement? patch = null, string? note = null,
        bool dry_run = false, string? idempotency_key = null) =>
        Write("propose_review_config", dry_run, idempotency_key, (c, o) => new ProposeReviewConfig(ctx).ExecuteAsync(c, new ProposeReviewConfigInput(site, kind, Obj(body), Obj(patch), note), o));

    [McpServerTool(Name = "dry_run_review_config"), Description("Runs a draft review config beside the active one on recent pages (default 20, plus any item ids or paths you list) and shows which results would change and the prompt size. Uses recorded scores and code checks: no AI tokens. Required before approval.")]
    public Task<string> DryRunReviewConfig(string config_id, string[]? items = null, int sample = 20, string? idempotency_key = null) =>
        Write("dry_run_review_config", false, idempotency_key, (c, o) => new DryRunReviewConfig(ctx).ExecuteAsync(c, new DryRunInput(config_id, items, sample), o));

    [McpServerTool(Name = "approve_review_config"), Description("Activates a draft review config after its dry run. A different Admin from the one who proposed it must approve; needs a recent sign-in (step-up). Earlier reviews keep the version they used.")]
    public Task<string> ApproveReviewConfig(string config_id, bool dry_run = false, string? idempotency_key = null) =>
        Write("approve_review_config", dry_run, idempotency_key, (c, o) => new ApproveReviewConfig(ctx).ExecuteAsync(c, new ConfigDecisionInput(config_id), o));

    [McpServerTool(Name = "reject_review_config"), Description("Closes a draft review config without activating it.")]
    public Task<string> RejectReviewConfig(string config_id, string? reason = null, bool dry_run = false, string? idempotency_key = null) =>
        Write("reject_review_config", dry_run, idempotency_key, (c, o) => new RejectReviewConfig(ctx).ExecuteAsync(c, new ConfigDecisionInput(config_id, reason), o));

    [McpServerTool(Name = "rollback_review_config"), Description("Restores the previously active version of the review rules or a standards set (kind: rules, brand or policy). One action, audited; needs step-up.")]
    public Task<string> RollbackReviewConfig(string site, string kind, bool dry_run = false, string? idempotency_key = null) =>
        Write("rollback_review_config", dry_run, idempotency_key, (c, o) => new RollbackReviewConfig(ctx).ExecuteAsync(c, site, kind, o));

    [McpServerTool(Name = "export_review_config", ReadOnly = true), Description("The site's active review rules and brand/policy standards as one JSON document (plus the deployment's guardrails), for keeping in git or copying to another site. To import, call propose_review_config with each part as body; it then needs a dry run and a second Admin's approval like any change.")]
    public Task<string> ExportReviewConfig(string site) => Read(c => new ExportReviewConfig(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "review_list", ReadOnly = true), Description("Every agent review on the site, newest first: outcome, change classes, failed dimensions, author, tokens and whether AI was used. Filters: outcome (auto_approved, awaiting_approval, returned, superseded), change_class (e.g. \"Text edit with a claim\"), dimension (intent, brand, policy, ui: failed), author (user id), since (ISO date).")]
    public Task<string> ReviewList(string site, string? outcome = null, string? change_class = null, string? dimension = null, string? author = null,
        DateTimeOffset? since = null, int take = 100) =>
        Read(c => new ListReviews(ctx).ExecuteAsync(c, new ReviewListInput(site, outcome, change_class, dimension, author, since, take)));

    [McpServerTool(Name = "review_insights", ReadOnly = true), Description("Agent review health over the last N days: outcomes, AI-free share, tokens per review and this month, return rate per change class and dimension, spot-check disagreement, and open alerts (disagreement over 10%, return rate doubling after an activation, reviews over budget).")]
    public Task<string> ReviewInsights(string site, int days = 30) => Read(c => new GetReviewInsights(ctx).ExecuteAsync(c, site, days));

    [McpServerTool(Name = "dismiss_review_alert"), Description("Dismisses an open review alert after you've looked at it.")]
    public Task<string> DismissReviewAlert(string site, string alert_id, string? idempotency_key = null) =>
        Write("dismiss_review_alert", false, idempotency_key, (c, o) => new DismissReviewAlert(ctx).ExecuteAsync(c, site, alert_id, o));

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

    [McpServerTool(Name = "manage_users"), Description("action=list | invite (email, name; emails an enrolment link) | deactivate (email; ends sign-ins, revokes keys) | reactivate (email) | reset_2fa (email, reason; removes passkeys/authenticator, emails a new invite). Writes need a recent passkey or authenticator check.")]
    public Task<string> ManageUsers(string action, string? email = null, string? name = null, string? reason = null, bool dry_run = false, string? idempotency_key = null) =>
        action == "list"
            ? Read(c => new ManageUsers(ctx).ListAsync(c))
            : Write("manage_users", dry_run, idempotency_key, (c, o) => action switch
            {
                "invite" => (Task<object>)Box(new ManageUsers(ctx).InviteAsync(c, email ?? throw new McpException("email is required."), name ?? email, o)),
                "deactivate" => Box(new ManageUsers(ctx).SetActiveAsync(c, email ?? throw new McpException("email is required."), false, o)),
                "reactivate" => Box(new ManageUsers(ctx).SetActiveAsync(c, email ?? throw new McpException("email is required."), true, o)),
                "reset_2fa" => Box(new ManageUsers(ctx).ResetSignInAsync(c, email ?? throw new McpException("email is required."), reason ?? "", o)),
                _ => throw new McpException("action must be list, invite, deactivate, reactivate or reset_2fa."),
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

    [McpServerTool(Name = "manage_api_keys"), Description("action=issue (email, name, site, days ≤ 90, kind=service) | list (optional email) | revoke (key_id). Service keys are for CI, the Worker and delivery: one site, no publishing. People sign in with OAuth instead of keys. Issued tokens are shown once.")]
    public Task<string> ManageApiKeys(string action, string? email = null, string? name = null, string? site = null, int days = 90, string? key_id = null,
        [Description("service (default) or personal (only where the host allows personal keys).")] string kind = "service", bool dry_run = false) =>
        action == "list"
            ? Read(c => new ManageApiKeys(ctx).ListAsync(c, email))
            : Write("manage_api_keys", dry_run, null, (c, o) => action switch
            {
                "issue" => (Task<object>)Box(new ManageApiKeys(ctx).IssueAsync(c, email ?? c.Email, name ?? "ci", site, days, o, kind)),
                "revoke" => Box(new ManageApiKeys(ctx).RevokeAsync(c, key_id ?? throw new McpException("key_id is required."), o)),
                _ => throw new McpException("action must be issue, list or revoke."),
            });

    [McpServerTool(Name = "manage_prompt_templates"), Description("action=upsert (key, title, body with {placeholders}, roles, starter, sort, active) or usage (counts only). Omit site for built-in templates (global admin).")]
    public Task<string> ManagePromptTemplates(string action, string? site = null, string? key = null, string? title = null, string? body = null,
        string[]? roles = null, bool starter = false, int sort = 100, bool active = true, bool dry_run = false) =>
        action == "usage"
            ? Read(c => new ManagePromptTemplates(ctx).UsageAsync(c, site))
            : action == "upsert"
                ? Write("manage_prompt_templates", dry_run, null, (c, o) => new ManagePromptTemplates(ctx).UpsertAsync(c,
                    new PromptInput(site, key ?? throw new McpException("key is required."), title ?? key, body ?? throw new McpException("body is required."), roles, starter, sort, active), o))
                : throw new McpException("action must be upsert or usage.");

    [McpServerTool(Name = "audit_log", ReadOnly = true), Description("Searches activity by site, user email, item or agent.")]
    public Task<string> AuditLog(string? site = null, string? user_email = null, string? item = null, string? agent = null, int take = 50) =>
        Read(c => new AuditLog(ctx).ExecuteAsync(c, site, user_email, item, agent, take));

    [McpServerTool(Name = "emergency_unpublish", Destructive = true), Description("Takes content down during an incident, even if live pages use it (force). Always flagged in the audit log; needs a reason.")]
    public Task<string> EmergencyUnpublish(string item, string reason, string? site = null, bool force = false) =>
        Write("emergency_unpublish", false, null, (c, o) => new Unpublish(ctx).ExecuteAsync(c, new UnpublishInput(item, reason, site, force), o, emergency: true));

    [McpServerTool(Name = "emergency_rollback", Destructive = true), Description("Rolls a page back during an incident. Always flagged in the audit log.")]
    public Task<string> EmergencyRollback(string item, string? to_version = null, string? site = null) =>
        Write("emergency_rollback", false, null, (c, o) => new Rollback(ctx).ExecuteAsync(c, new RollbackInput(item, to_version, site), o, emergency: true));

    [McpServerTool(Name = "manage_webhooks"), Description("Webhooks for a site (Admin). action=list (site) | create (site, url, events) | update (webhook_id, url?, events?, active?) | delete (webhook_id) | rotate_secret (webhook_id) | deliveries (webhook_id) | test (webhook_id: sends a ping) | redeliver (webhook_id, delivery_id). Events: site.published, item.published, item.unpublished, version.submitted, version.approved, version.rejected, schema.promoted, or *. HTTPS only; payloads are signed (X-LiteCMS-Signature: t=…,v1=HMAC-SHA256 of \"t.body\"); the secret is shown once. Retries: 1 min, 5 min, 30 min, 2 h, 12 h.")]
    public Task<string> ManageWebhooks(string action, string? site = null, string? webhook_id = null, string? url = null, string[]? events = null, bool? active = null,
        string? delivery_id = null, bool dry_run = false) =>
        action is "list" or "deliveries"
            ? Read(c => action == "list"
                ? Box(new LiteCMS.Services.Webhooks.ManageWebhooks(ctx).ListAsync(c, site ?? throw new McpException("site is required.")))
                : Box(new LiteCMS.Services.Webhooks.ManageWebhooks(ctx).DeliveriesAsync(c, webhook_id ?? throw new McpException("webhook_id is required."))))
            : Write("manage_webhooks", dry_run, null, (c, o) =>
            {
                var w = new LiteCMS.Services.Webhooks.ManageWebhooks(ctx);
                string Id() => webhook_id ?? throw new McpException("webhook_id is required.");
                return action switch
                {
                    "create" => Box(w.CreateAsync(c, site ?? throw new McpException("site is required."), url ?? throw new McpException("url is required."), events ?? [], o)),
                    "update" => Box(w.UpdateAsync(c, Id(), url, events, active, o)),
                    "delete" => Box(w.DeleteAsync(c, Id(), o)),
                    "rotate_secret" => Box(w.RotateSecretAsync(c, Id(), o)),
                    "test" => Box(w.SendAsync(c, Id(), null, o)),
                    "redeliver" => Box(w.SendAsync(c, Id(), delivery_id ?? throw new McpException("delivery_id is required."), o)),
                    _ => throw new McpException("action must be list, create, update, delete, rotate_secret, deliveries, test or redeliver."),
                };
            });

    private static async Task<object> Box<T>(Task<T> t) => (await t)!;
}

/// <summary>Review records: Approvers act on reviews and Admins run the review process, so both read them.</summary>
[McpServerToolType, ToolProfile(Role.Approver, Role.Admin)]
public sealed class ReviewRecordTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    [McpServerTool(Name = "review_record", ReadOnly = true), Description("One agent review in full: outcome and why, change class and signals, checks run and skipped (with why), each dimension's score, threshold and model, each check's evidence, source and reasoning, the rules/standards versions used, tokens and timeline. run_id from review_list, get_review or the approval queue.")]
    public Task<string> ReviewRecord(string run_id) => Read(c => new GetReviewRecord(ctx).ExecuteAsync(c, run_id));

    [McpServerTool(Name = "explain_review_check"), Description("Gets the full reasoning for one model-scored check of a review (re-runs only that check; its tokens are recorded on the review). Code checks already explain themselves.")]
    public Task<string> ExplainReviewCheck(string run_id, [Description("intent, brand or policy")] string dimension, [Description("The check's name as review_record shows it.")] string check,
        string? idempotency_key = null) =>
        Write("explain_review_check", false, idempotency_key, (c, o) => new ExplainReviewCheck(ctx).ExecuteAsync(c, new ExplainInput(run_id, dimension, check), o));

}
