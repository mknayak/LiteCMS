using System.ComponentModel;
using System.Text.Json;
using LiteCMS.Core;
using LiteCMS.Repository;
using LiteCMS.Services;
using LiteCMS.Services.Authoring;
using LiteCMS.Services.Review;
using ModelContextProtocol.Server;

namespace LiteCMS.MCP.Tools;

/// <summary>
/// Author profile. Flow for a new page: propose_page → confirm with the user → create_page (with a brief) → get_preview → submit_for_approval
/// → get_review. With agent review on, AI agents score the draft; it publishes by itself, comes back as returned with reasons, or goes to an Approver.
/// Every write takes dry_run and idempotency_key and returns a one-line summary plus a diff.
/// </summary>
[McpServerToolType, ToolProfile(Role.Author)]
public sealed class AuthorTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    private const string DryRun = "Validate and show the diff without saving.";
    private const string Idem = "Optional key; repeating a call with the same key returns the first result.";
    private const string Brief = "What the author asked for, so AI review can score intent: { \"audience\": \"...\", \"purpose\": \"what the reader should know or do\", \"key_points\": [\"...\"], \"call_to_action\": \"...\", \"length_and_format\": \"...\", \"sources\": [\"itm_... or /data/... of approved source documents\"], \"embargo_until\": \"ISO 8601\", \"expires_at\": \"ISO 8601\" }. Fill it from the conversation; ask only for what's missing.";

    [McpServerTool(Name = "propose_page", ReadOnly = true), Description("From a brief, proposes URL, parent, page schema and zones, and checks that the URL is free (with alternatives if not). Writes nothing. Ask the user to confirm URL, title and description before create_page.")]
    public Task<string> ProposePage(string site,
        [Description("Desired URL, e.g. /products/cloud-x. Derived from title if omitted.")] string? url = null,
        string? title = null,
        [Description("Meta description, 160 characters or fewer.")] string? description = null,
        [Description("Preferred page schema key.")] string? schema = null) =>
        Read(c => new ProposePage(ctx).ExecuteAsync(c, new ProposePageInput(site, url, title, description, schema)));

    [McpServerTool(Name = "create_page"), Description("Creates a page as a Draft from a confirmed proposal. fields holds page fields and zones: { \"zones\": { \"main\": [ { \"id\": \"b1\", \"type\": \"RichText\", \"inline\": { \"body\": \"...\" } }, { \"id\": \"b2\", \"type\": \"Testimonial\", \"ref\": \"itm_...\" } ] } }. Validates against the schema, zones and component registry.")]
    public Task<string> CreatePage(string site, string url, string title, string description,
        [Description("Page schema key from propose_page.")] string schema,
        [Description("Page fields and zones (JSON object).")] JsonElement? fields = null,
        string? locale = null,
        [Description(Brief)] JsonElement? brief = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("create_page", dry_run, idempotency_key, (c, o) => new CreatePage(ctx).ExecuteAsync(c, new CreatePageInput(site, url, title, description, schema, Obj(fields), locale, Obj(brief)), o));

    [McpServerTool(Name = "propose_content", ReadOnly = true), Description("For reusable content under Data: lists fitting schemas, where the item would live, and similar existing items to reuse instead. Writes nothing.")]
    public Task<string> ProposeContent(string site, string? schema = null, [Description("Working name of the item.")] string? name = null) =>
        Read(c => new ProposeContent(ctx).ExecuteAsync(c, new ProposeContentInput(site, schema, name)));

    [McpServerTool(Name = "create_item"), Description("Creates a reusable content item, shared component instance (e.g. a Carousel used on several pages) or media item as a Draft under /data/{schema}/. Reference it from pages with { \"ref\": \"itm_...\" }.")]
    public Task<string> CreateItem(string site, [Description("Content, component or media schema key.")] string schema, string name,
        [Description("Field data (JSON object).")] JsonElement fields, string? slug = null, string? locale = null,
        [Description(Brief)] JsonElement? brief = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("create_item", dry_run, idempotency_key, (c, o) => new CreateItem(ctx).ExecuteAsync(c, new CreateItemInput(site, schema, name, Obj(fields)!, slug, locale, Obj(brief)), o));

    [McpServerTool(Name = "update_draft"), Description("Applies a JSON merge patch to the item's draft (null deletes a field; arrays are replaced whole). Starts a new draft if the item is published. Use the block tools for zone changes.")]
    public Task<string> UpdateDraft([Description("Item id, tree path or page URL.")] string item,
        [Description("Merge patch for fields.")] JsonElement? fields = null, string? title = null, string? description = null, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("update_draft", dry_run, idempotency_key, (c, o) => new UpdateDraft(ctx).ExecuteAsync(c, new UpdateDraftInput(item, Obj(fields), title, description, site), o));

    [McpServerTool(Name = "add_block"), Description("Adds a block to a page zone: inline data that belongs to this page only, or ref to a shared item. Checks that the zone allows the component. Use search_components to find allowed components.")]
    public Task<string> AddBlock(string item, string zone, [Description("Component key, e.g. Carousel.")] string type,
        [Description("Inline block data (JSON object).")] JsonElement? inline = null, [Description("Shared item id.")] string? @ref = null,
        [Description("0-based index; default end of zone.")] int? position = null, [Description("Insert after this block id.")] string? after = null,
        string? site = null, [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("add_block", dry_run, idempotency_key, (c, o) => new AddBlock(ctx).ExecuteAsync(c, new AddBlockInput(item, zone, type, Obj(inline), @ref, position, after, site), o));

    [McpServerTool(Name = "move_block"), Description("Reorders a block within its zone or moves it to another zone.")]
    public Task<string> MoveBlock(string item, string block_id, string? to_zone = null, int? position = null, string? after = null, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("move_block", dry_run, idempotency_key, (c, o) => new MoveBlock(ctx).ExecuteAsync(c, new MoveBlockInput(item, block_id, to_zone, position, after, site), o));

    [McpServerTool(Name = "remove_block"), Description("Removes a block from a page. A shared item it pointed at is not changed.")]
    public Task<string> RemoveBlock(string item, string block_id, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("remove_block", dry_run, idempotency_key, (c, o) => new RemoveBlock(ctx).ExecuteAsync(c, new RemoveBlockInput(item, block_id, site), o));

    [McpServerTool(Name = "promote_block"), Description("Turns an inline block into a shared item under Data and references it, so other pages can reuse it.")]
    public Task<string> PromoteBlock(string item, string block_id, [Description("Name for the shared item.")] string name, string? slug = null, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("promote_block", dry_run, idempotency_key, (c, o) => new PromoteBlock(ctx).ExecuteAsync(c, new PromoteBlockInput(item, block_id, name, slug, site), o));

    [McpServerTool(Name = "detach_block"), Description("Copies a shared item into the page as an inline block; later edits to the shared item no longer affect this page.")]
    public Task<string> DetachBlock(string item, string block_id, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("detach_block", dry_run, idempotency_key, (c, o) => new DetachBlock(ctx).ExecuteAsync(c, new DetachBlockInput(item, block_id, site), o));

    [McpServerTool(Name = "move_page"), Description("Changes a page's URL and parent (descendants move with it) and creates 301 redirects from the old URLs.")]
    public Task<string> MovePage(string item, string new_url, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("move_page", dry_run, idempotency_key, (c, o) => new MovePage(ctx).ExecuteAsync(c, new MovePageInput(item, new_url, site), o));

    [McpServerTool(Name = "set_seo"), Description("Sets title tag, meta description, Open Graph tags (keys like og:image) and structured_data (JSON-LD) on a page draft.")]
    public Task<string> SetSeo(string item, string? title = null, string? description = null,
        [Description("Merge patch for SEO data, e.g. { \"og:image\": \"https://...\", \"structured_data\": { ... } }.")] JsonElement? seo = null,
        string? site = null, [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("set_seo", dry_run, idempotency_key, (c, o) => new SetSeo(ctx).ExecuteAsync(c, new SetSeoInput(item, title, description, Obj(seo), site), o));

    [McpServerTool(Name = "set_brief"), Description("Saves or updates the brief on the item's draft (merge patch: null removes a field, lists replace whole). AI review scores intent against it, so it needs at least purpose and key_points. Editing a submitted or published item starts a new draft.")]
    public Task<string> SetBrief([Description("Item id, tree path or page URL.")] string item, [Description(Brief)] JsonElement brief, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("set_brief", dry_run, idempotency_key, (c, o) => new SetBrief(ctx).ExecuteAsync(c, new SetBriefInput(item, Obj(brief)!, site), o));

    [McpServerTool(Name = "get_review", ReadOnly = true), Description("Where the item stands in AI review: state (in_review, returned, pending_approval, approved, published), every sub-check per dimension (intent, brand, policy, UI) with evidence and source, why it went to an Approver, and the next step. After a return, fix each failed check, then submit again.")]
    public Task<string> GetReview([Description("Item id, tree path, page URL or version id.")] string item, string? site = null) =>
        Read(c => new GetReview(ctx).ExecuteAsync(c, item, site));

    [McpServerTool(Name = "submit_for_approval"), Description("Submits the draft with a note and an optional publish/unpublish schedule (ISO 8601). Schema and SEO errors block submission. With AI review on (the default for most sites), the brief must have purpose and key_points; AI agents then score the draft and it auto-publishes, comes back Returned (by AI Agent) with reasons, or goes to an Approver. Call get_review a few seconds later for the result.")]
    public Task<string> SubmitForApproval(string item, string? note = null, DateTimeOffset? publish_at = null, DateTimeOffset? unpublish_at = null, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("submit_for_approval", dry_run, idempotency_key, (c, o) => new SubmitForApproval(ctx).ExecuteAsync(c, new SubmitInput(item, note, publish_at, unpublish_at, site), o));

    [McpServerTool(Name = "withdraw_submission"), Description("Pulls a pending submission (or one in AI review) back to Draft so it can be edited.")]
    public Task<string> WithdrawSubmission(string item, string? site = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("withdraw_submission", dry_run, idempotency_key, (c, o) => new WithdrawSubmission(ctx).ExecuteAsync(c, item, o, site));

    [McpServerTool(Name = "rerun_review"), Description("Re-runs AI review on a version that went to an Approver only because AI scoring was unavailable (no key, provider error, timeout), e.g. after the review key was fixed. Works for the author or an Approver.")]
    public Task<string> RerunReview(string item, string? site = null, [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("rerun_review", dry_run, idempotency_key, (c, o) => new RerunReview(ctx).ExecuteAsync(c, item, o, site));

    [McpServerTool(Name = "request_schema"), Description("Files a request to the site's developers when no schema, component or zone fits. The AI must not try to create schemas for authors.")]
    public Task<string> RequestSchema(string site, [Description("What is missing, in one line.")] string summary, [Description("Example content, fields needed, where it should be allowed.")] string? detail = null,
        [Description(DryRun)] bool dry_run = false, [Description(Idem)] string? idempotency_key = null) =>
        Write("request_schema", dry_run, idempotency_key, (c, o) => new RequestSchema(ctx).ExecuteAsync(c, new RequestSchemaInput(site, summary, detail), o));

    [McpServerTool(Name = "my_work", ReadOnly = true), Description("Lists your drafts, items in AI review, drafts Returned (by AI Agent) and rejections with their reasons, and pending submissions. Use it to resume work in a new chat.")]
    public Task<string> MyWork(string? site = null) => Read(c => new MyWork(ctx).ExecuteAsync(c, site));
}
