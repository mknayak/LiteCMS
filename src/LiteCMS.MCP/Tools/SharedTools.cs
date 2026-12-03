using System.ComponentModel;
using LiteCMS.Core;
using LiteCMS.Repository;
using LiteCMS.Services;
using LiteCMS.Services.Channels;
using LiteCMS.Services.Prompts;
using LiteCMS.Services.Shared;
using ModelContextProtocol.Server;

namespace LiteCMS.MCP.Tools;

[McpServerToolType, ToolProfile]
public sealed class SharedTools(IHttpContextAccessor http, IStore store, CmsContext ctx) : ToolBase(http, store)
{
    [McpServerTool(Name = "whoami", ReadOnly = true), Description("Returns the signed-in user, their roles per site, and which LiteCMS tools they can use. Call this first.")]
    public Task<string> WhoAmI() => Read(async c =>
    {
        var me = await new WhoAmI(ctx).ExecuteAsync(c);
        var roles = c.AllRoles();
        return new { me, tools = ToolCatalog.RolesByTool.Keys.Where(t => ToolCatalog.Visible(t, roles)).Order().ToList() };
    });

    [McpServerTool(Name = "browse_hierarchy", ReadOnly = true), Description("Lists the content tree under a path (/web for pages, /data for reusable items), with each node's kind, URL and state.")]
    public Task<string> BrowseHierarchy(
        [Description("Site key, e.g. 'demo'.")] string site,
        [Description("Tree path or page URL. Default /web.")] string path = Paths.WebRoot,
        [Description("Levels to expand (0-4).")] int depth = 1,
        int skip = 0, int take = 50) =>
        Read(c => new BrowseHierarchy(ctx).ExecuteAsync(c, site, path, depth, skip, take));

    [McpServerTool(Name = "search_content", ReadOnly = true), Description("Searches pages and items you may see (drafts included where allowed). Hits point at the exact field (json_path) and say whether you can edit or reuse them. Use before creating something new.")]
    public Task<string> SearchContent(
        [Description("What to look for: words, an exact \"phrase\", or a code like SKU-2041.")] string query,
        [Description("Limit to one site.")] string? site = null,
        [Description("Limit to one schema key, e.g. Testimonial.")] string? schema = null,
        [Description("draft, in_review, returned, pending_approval, approved, published.")] string? state = null,
        [Description("Path or URL prefix, e.g. /products.")] string? path = null,
        [Description("page, content or media.")] string? kind = null,
        [Description("auto (hybrid: keyword + embeddings, default), keyword (exact terms, codes) or semantic (meaning).")] string mode = "auto",
        int take = 10) =>
        Read(c => new SearchContent(ctx).ExecuteAsync(c, new SearchContentInput(query, site, schema, state, path, kind, mode, take)));

    [McpServerTool(Name = "get_item", ReadOnly = true), Description("Returns an item or page with its latest and live versions. Set include_fields to get the field JSON and the schema outline.")]
    public Task<string> GetItem(
        [Description("Item id (itm_...), tree path (/data/...), or page URL (/about; needs site).")] string item,
        string? site = null,
        [Description("Include field JSON, meta and schema outline.")] bool include_fields = false,
        [Description("Show the live version's fields instead of the latest.")] bool live = false) =>
        Read(c => new GetItem(ctx).ExecuteAsync(c, item, site, include_fields, live));

    [McpServerTool(Name = "list_sites", ReadOnly = true), Description("Lists the sites you can work on: domains, locales, your roles, sign-in policy, and how many schemas each defines or extends from global ones.")]
    public Task<string> ListSites() => Read(c => new ListSites(ctx).ExecuteAsync(c));

    [McpServerTool(Name = "list_schemas", ReadOnly = true), Description("Lists schemas available on a site (page, content, component, media).")]
    public Task<string> ListSchemas(string site, [Description("page, content, component or media.")] string? kind = null) =>
        Read(c => new ListSchemas(ctx).ExecuteAsync(c, site, kind));

    [McpServerTool(Name = "get_schema", ReadOnly = true), Description("Shows a schema's fields (type, required, limits) and, for page schemas, its zones and which components each allows.")]
    public Task<string> GetSchema(string site, [Description("Schema key, e.g. LandingPage.")] string key, [Description("Include the raw JSON Schema.")] bool include_json = false) =>
        Read(c => new GetSchema(ctx).ExecuteAsync(c, site, key, include_json));

    [McpServerTool(Name = "search_components", ReadOnly = true), Description("Finds registered components and the page zones that allow them. Use it instead of guessing component names.")]
    public Task<string> SearchComponents(string site, string? query = null, [Description("Only zones of this page schema.")] string? page_schema = null, string? zone = null) =>
        Read(c => new SearchComponents(ctx).ExecuteAsync(c, site, query, page_schema, zone));

    [McpServerTool(Name = "where_used", ReadOnly = true), Description("Lists pages and items that reference an item, and whether that use is live.")]
    public Task<string> WhereUsed(string item, string? site = null) => Read(c => new WhereUsed(ctx).ExecuteAsync(c, item, site));

    // Shared, not Author-only: approvers re-run the checks during review (links can break after submission),
    // and Studio fills its Checks panel with it. Reading drafts is still checked in the use case.
    [McpServerTool(Name = "check_draft", ReadOnly = true), Description("Runs the checks an approver will see: schema validity, links, SEO, accessibility, brand policy. Works on drafts and on versions waiting for approval.")]
    public Task<string> CheckDraft(string item, string? site = null) => Read(c => new LiteCMS.Services.Authoring.CheckDraft(ctx).ExecuteAsync(c, item, site));

    [McpServerTool(Name = "get_preview", ReadOnly = true), Description("Returns a signed preview link (valid 30 minutes) that renders a version with the built-in web channel, including drafts of anything it references.")]
    public Task<string> GetPreview([Description("Item id/path/URL (latest version) or a version id (ver_...).")] string item, string? site = null) =>
        Read(c => new GetPreview(ctx).ExecuteAsync(c, item, site));

    [McpServerTool(Name = "diff_versions", ReadOnly = true), Description("Field-level diff between two versions of the same item.")]
    public Task<string> DiffVersions(string from_version, string to_version) => Read(c => new DiffVersions(ctx).ExecuteAsync(c, from_version, to_version));

    [McpServerTool(Name = "find_similar", ReadOnly = true), Description("Finds near-duplicate or reusable items for a text or an existing item, with a similarity score. Call it before creating something new.")]
    public Task<string> FindSimilar([Description("Text of what you are about to create.")] string? text = null,
        [Description("Or an existing item id/path/URL to compare.")] string? item = null, string? site = null, string? schema = null, int take = 5) =>
        Read(c => new FindSimilar(ctx).ExecuteAsync(c, new FindSimilarInput(text, item, site, schema, take)));

    [McpServerTool(Name = "list_channels", ReadOnly = true), Description("Channels that render this site's JSON (web built in), with how each renders every component.")]
    public Task<string> ListChannels(string site) => Read(c => new ListChannels(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "list_prompt_templates", ReadOnly = true), Description("Starter prompts and common prompt templates for your roles on a site (placeholders in {braces}).")]
    public Task<string> ListPromptTemplates(string? site = null) => Read(c => new ListPromptTemplates(ctx).ExecuteAsync(c, site));

    [McpServerTool(Name = "use_prompt_template"), Description("Fills a prompt template's placeholders and returns the text to act on. Only a usage counter is recorded.")]
    public Task<string> UsePromptTemplate(string id, [Description("Placeholder values, e.g. { \"site\": \"demo\" }.")] System.Text.Json.JsonElement? args = null) =>
        Read(c => new UsePromptTemplate(ctx).ExecuteAsync(c, id,
            Obj(args)?.ToDictionary(k => k.Key, v => v.Value?.ToString() ?? "") ?? new Dictionary<string, string>()));

    [McpServerTool(Name = "get_activity", ReadOnly = true), Description("Your own recent actions (audit trail).")]
    public Task<string> GetActivity(int take = 30) => Read(c => new GetActivity(ctx).ExecuteAsync(c, take));
}
