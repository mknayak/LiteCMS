using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Publishing;
using LiteCMS.Services;
using LiteCMS.Services.Admin;
using LiteCMS.Services.Authoring;
using LiteCMS.Services.Public;
using LiteCMS.Services.Review;
using LiteCMS.Services.Schemas;
using LiteCMS.Services.Shared;
using LiteCMS.Services.Webhooks;
using LiteCMS.Tests.Support;
using Xunit;
using static LiteCMS.Tests.Support.TestCms;

namespace LiteCMS.Tests;

public sealed class MultiSiteSchemaTests
{
    [Fact]
    public async Task Site_schemas_extend_global_ones_and_receive_new_global_versions()
    {
        var cms = await CreateAsync();
        // Global schemas need a global Developer.
        var devs = (await new ManageGroups(cms.Ctx).CreateAsync(cms.Admin, null, "Global Developers", ["developer"], WriteOptions.Default)).Data;
        await new ManageGroups(cms.Ctx).UpdateAsync(cms.Admin, devs.Id, ["admin@demo.local"], null, null, WriteOptions.Default);
        var a = await cms.CallerAsync("admin@demo.local");
        await new SaveSchemaDraft(cms.Ctx).ExecuteAsync(a, new SaveSchemaInput(null, "Article", "Article", "content",
            J("""{ "type": "object", "properties": { "title": { "type": "string", "maxLength": 120 }, "body": { "type": "string" } }, "required": ["title"] }""")), WriteOptions.Default);
        await new PromoteSchema(cms.Ctx).ExecuteAsync(a, new PromoteSchemaInput(null, "Article"), WriteOptions.Default);

        // A site adds a field; it can't redefine one of the base's.
        var bad = await Assert.ThrowsAsync<CmsException>(() => new SaveSchemaDraft(cms.Ctx).ExecuteAsync(a, new SaveSchemaInput("demo", "DemoArticle", "Demo article", "content",
            J("""{ "x-extends": "Article", "properties": { "title": { "type": "number" } } }""")), WriteOptions.Default));
        Assert.Contains(bad.Details!, d => d.Contains("already defined by Article"));
        await new SaveSchemaDraft(cms.Ctx).ExecuteAsync(a, new SaveSchemaInput("demo", "DemoArticle", "Demo article", "content",
            J("""{ "x-extends": "Article", "properties": { "region": { "type": "string", "enum": ["apac", "emea"] } }, "required": ["region"] }""")), WriteOptions.Default);
        await new PromoteSchema(cms.Ctx).ExecuteAsync(a, new PromoteSchemaInput("demo", "DemoArticle"), WriteOptions.Default);

        var info = await new GetSchema(cms.Ctx).ExecuteAsync(a, "demo", "DemoArticle");
        Assert.Equal("Article", info.Extends);
        var fields = info.Outline!["fields"]!.AsObject();
        Assert.True(fields.ContainsKey("title") && fields.ContainsKey("body") && fields.ContainsKey("region"));
        Assert.True(fields["region"]!["required"]!.GetValue<bool>());

        // New global version: rolled out to the site schema, keeping the site's additions.
        await new SaveSchemaDraft(cms.Ctx).ExecuteAsync(a, new SaveSchemaInput(null, "Article", "Article", "content",
            J("""{ "type": "object", "properties": { "title": { "type": "string", "maxLength": 120 }, "body": { "type": "string" }, "byline": { "type": "string" } }, "required": ["title"] }""")), WriteOptions.Default);
        var promoted = await new PromoteSchema(cms.Ctx).ExecuteAsync(a, new PromoteSchemaInput(null, "Article"), WriteOptions.Default);
        Assert.Contains("demo/DemoArticle v2", promoted.Summary);
        var after = (await new GetSchema(cms.Ctx).ExecuteAsync(a, "demo", "DemoArticle")).Outline!["fields"]!.AsObject();
        Assert.True(after.ContainsKey("byline") && after.ContainsKey("region"));

        var sites = await new ListSites(cms.Ctx).ExecuteAsync(a);
        var demo = sites.Single(s => s.Key == "demo");
        Assert.Contains("admin", demo.Roles);
        Assert.Equal(1, demo.ExtendedSchemas);
    }
}

public sealed class WidelySharedTests
{
    [Fact]
    public async Task Widely_shared_items_are_published_once_and_included_by_pages()
    {
        var cms = await CreateAsync();
        var a = cms.Admin;
        cms.PublishOptions.WidelySharedThreshold = 1; // "more than 1 page" for the test
        var hits = await new SearchContent(cms.Ctx).ExecuteAsync(a, new SearchContentInput("whole site", Site: "demo"));
        var quote = hits.Single(h => h.Schema == "Testimonial").ItemId;

        var team = (await new CreatePage(cms.Ctx).ExecuteAsync(a, new CreatePageInput("demo", "/team", "Team", "Who we are", "LandingPage",
            J($$"""{ "zones": { "main": [ { "id": "q", "type": "Testimonial", "ref": "{{quote}}" } ] } }""")), WriteOptions.Default)).Data.Item.Id;
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(a, new SubmitInput(team), WriteOptions.Default);
        await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(team, PublishNow: true), WriteOptions.Default);
        await cms.Compiler.PublishAsync(new PublishRequest((await SiteIdAsync(cms)), [], true, a.UserId));

        var home = await cms.LivePageAsync("/");
        var block = home["zones"]!["main"]!.AsArray().OfType<JsonObject>().Single(b => b["item_id"]?.ToString() == quote);
        Assert.Equal(quote, block["include"]!.ToString());
        Assert.Null(block["data"]?["quote"]);
        var homeHash = (await cms.ManifestAsync()).Routes["en"]["/"].Hash;
        Assert.Contains("data-include", cms.Target.Text(Keys.Html("demo", "/")));

        // Editing the item rewrites its object and fragment only; neither page is rebuilt.
        await new UpdateDraft(cms.Ctx).ExecuteAsync(a, new UpdateDraftInput(quote, J("""{ "quote": "One edit, every page." }""")), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(a, new SubmitInput(quote), WriteOptions.Default);
        var outcome = (await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(quote, PublishNow: true), WriteOptions.Default)).Data.Publish!;
        Assert.Equal(1, outcome.ObjectsWritten);
        Assert.Equal(homeHash, (await cms.ManifestAsync()).Routes["en"]["/"].Hash);
        Assert.Contains("One edit, every page.", cms.Target.Text(Keys.Fragment("demo", quote)));

        // Readers that want one call get the include filled in.
        var publicPage = await new PublicContent(cms.Store, cms.Target).GetPageAsync("demo", "/team", null, default);
        Assert.Equal("One edit, every page.", publicPage["zones"]!["main"]![0]!["data"]!["quote"]!.ToString());

        // Machine readers see the included text too: public search and llms-full.txt.
        var found = await new PublicContent(cms.Store, cms.Target).SearchAsync("demo", "every page", null, 10, default);
        Assert.Contains(found.OfType<JsonObject>(), r => r["url"]!.ToString() == "/team");
        Assert.Contains("One edit, every page.", cms.Target.Text(Keys.LlmsFullTxt("demo")));
    }

    private static async Task<string> SiteIdAsync(TestCms cms)
    {
        await using var s = await cms.Store.OpenAsync();
        return (await s.Sites.GetByKeyAsync("demo"))!.Id;
    }
}

public sealed class PublicMcpTests
{
    private static JsonObject Rpc(string method, JsonObject? p = null, int id = 1) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p ?? [] };

    [Fact]
    public async Task Public_mcp_serves_published_content_only()
    {
        var cms = await CreateAsync();
        var mcp = new PublicMcp(new PublicContent(cms.Store, cms.Target));
        var init = (await mcp.HandleAsync("demo", Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" })))!;
        Assert.Equal("2025-06-18", init["result"]!["protocolVersion"]!.ToString());
        Assert.Null(await mcp.HandleAsync("demo", new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }));
        var tools = (await mcp.HandleAsync("demo", Rpc("tools/list")))!["result"]!["tools"]!.AsArray();
        foreach (var t in tools) Assert.True(t!["annotations"]!["readOnlyHint"]!.GetValue<bool>());

        // A draft page is invisible.
        await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/secret-plan", "Secret plan", "Not yet", "LandingPage",
            J("""{ "zones": { "main": [ { "id": "b1", "type": "RichText", "inline": { "body": "Unreleased zebra project" } } ] } }""")), WriteOptions.Default);
        var list = await Call(mcp, "list_pages", []);
        Assert.Contains("\"/\"", list);
        Assert.DoesNotContain("secret-plan", list);
        Assert.DoesNotContain("zebra", await Call(mcp, "search", new JsonObject { ["query"] = "zebra" }));

        var page = JsonNode.Parse(await Call(mcp, "get_page", new JsonObject { ["url"] = "/" }))!;
        Assert.Equal("/", page["url"]!.ToString());
        var missing = (await mcp.HandleAsync("demo", Rpc("tools/call", new JsonObject { ["name"] = "get_page", ["arguments"] = new JsonObject { ["url"] = "/secret-plan" } })))!;
        Assert.True(missing["result"]!["isError"]!.GetValue<bool>());

        var llms = await Call(mcp, "get_llms_txt", []);
        Assert.StartsWith("# ", llms);
        Assert.Contains("](https://demo.test/", llms);

        // Sites can opt out.
        await new ManageSite(cms.Ctx).UpdateAsync(cms.Admin, new SiteInput("demo", Settings: J("""{ "public": { "mcp": false } }""")), WriteOptions.Default);
        Assert.NotNull((await mcp.HandleAsync("demo", Rpc("initialize")))!["error"]);
    }

    private static async Task<string> Call(PublicMcp mcp, string tool, JsonObject args)
    {
        var res = (await mcp.HandleAsync("demo", Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args })))!;
        Assert.False(res["result"]!["isError"]!.GetValue<bool>(), res.ToJsonString());
        return res["result"]!["content"]![0]!["text"]!.ToString();
    }
}

public sealed class WebhookTests
{
    private sealed class FakeSender : IWebhookSender
    {
        public Queue<int?> Responses { get; } = new();
        public List<(Uri Url, string Body, IReadOnlyDictionary<string, string> Headers)> Sent { get; } = [];
        public Task<(int? Status, string? Error)> SendAsync(Uri url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
        {
            Sent.Add((url, body, headers));
            var s = Responses.Count > 0 ? Responses.Dequeue() : 200;
            return Task.FromResult<(int?, string?)>((s, s is >= 200 and < 300 ? null : "HTTP " + s));
        }
    }

    [Theory]
    [InlineData("http://hooks.example.com/x")]
    [InlineData("https://localhost/x")]
    [InlineData("https://127.0.0.1/x")]
    [InlineData("https://10.1.2.3/x")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/x")]
    [InlineData("https://[fd00::1]/x")]
    [InlineData("https://user:pw@hooks.example.com/x")]
    [InlineData("https://metadata.internal/x")]
    public void Ssrf_guard_refuses_internal_targets(string url) =>
        Assert.Throws<CmsException>(() => WebhookUrlGuard.Validate(url, allowLocalHttp: false));

    [Fact]
    public void Ssrf_guard_allows_public_https_and_local_http_only_in_development()
    {
        WebhookUrlGuard.Validate("https://hooks.example.com/litecms", false);
        WebhookUrlGuard.Validate("http://localhost:8080/hook", true);
        Assert.False(WebhookUrlGuard.IsPublic(System.Net.IPAddress.Parse("100.64.0.1")));
        Assert.False(WebhookUrlGuard.IsPublic(System.Net.IPAddress.Parse("::ffff:192.168.1.1")));
        Assert.True(WebhookUrlGuard.IsPublic(System.Net.IPAddress.Parse("93.184.216.34")));
    }

    [Fact]
    public async Task Events_are_signed_retried_and_marked_dead()
    {
        var cms = await CreateAsync();
        var hooks = new ManageWebhooks(cms.Ctx);
        var created = await hooks.CreateAsync(cms.Admin, "demo", "https://hooks.example.com/litecms", ["*"], WriteOptions.Default);
        var secret = created.Data.Secret!;
        Assert.StartsWith("whsec_", secret);
        await Assert.ThrowsAsync<CmsException>(() => hooks.CreateAsync(cms.Admin, "demo", "https://hooks.example.com/x", ["page.deleted"], WriteOptions.Default));

        // Approving and publishing a change queues version.approved, item.published and site.published.
        var hits = await new SearchContent(cms.Ctx).ExecuteAsync(cms.Admin, new SearchContentInput("whole site", Site: "demo"));
        var quote = hits.Single(h => h.Schema == "Testimonial").ItemId;
        await new UpdateDraft(cms.Ctx).ExecuteAsync(cms.Admin, new UpdateDraftInput(quote, J("""{ "quote": "Hooks fire." }""")), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(cms.Admin, new SubmitInput(quote), WriteOptions.Default);
        await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(quote, PublishNow: true), WriteOptions.Default);

        var sender = new FakeSender();
        sender.Responses.Enqueue(500); // the first delivery fails once
        var dispatcher = new WebhookDispatcher(cms.Store, cms.Clock, cms.Ctx.Secrets, sender);
        Assert.Equal(4, await dispatcher.RunDueAsync());
        var events = sender.Sent.Select(x => x.Headers["X-LiteCMS-Event"]).ToList();
        Assert.Contains(WebhookEvents.VersionSubmitted, events);
        Assert.Contains(WebhookEvents.VersionApproved, events);
        Assert.Contains(WebhookEvents.ItemPublished, events);
        Assert.Contains(WebhookEvents.SitePublished, events);
        var first = sender.Sent[0];
        Assert.True(WebhookSignature.Verify(secret, first.Body, first.Headers["X-LiteCMS-Signature"], cms.Clock.UtcNow, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSignature.Verify("whsec_wrong", first.Body, first.Headers["X-LiteCMS-Signature"], cms.Clock.UtcNow, TimeSpan.FromMinutes(5)));
        Assert.False(WebhookSignature.Verify(secret, first.Body, first.Headers["X-LiteCMS-Signature"], cms.Clock.UtcNow.AddMinutes(10), TimeSpan.FromMinutes(5)));

        // The failed one retries after a minute (not before).
        Assert.Equal(0, await dispatcher.RunDueAsync());
        cms.Clock.Advance(TimeSpan.FromMinutes(2.5));
        Assert.Equal(1, await dispatcher.RunDueAsync());
        var deliveries = await hooks.DeliveriesAsync(cms.Admin, created.Data.Id);
        foreach (var d in deliveries) Assert.Equal("succeeded", d.Status);

        // A ping that always fails goes dead after 6 attempts.
        await hooks.SendAsync(cms.Admin, created.Data.Id, null, WriteOptions.Default);
        for (var i = 0; i < 6; i++) sender.Responses.Enqueue(503);
        for (var i = 0; i < 8; i++) { await dispatcher.RunDueAsync(); cms.Clock.Advance(TimeSpan.FromHours(13)); }
        var ping = (await hooks.DeliveriesAsync(cms.Admin, created.Data.Id)).First(d => d.Event == WebhookEvents.Ping);
        Assert.Equal("dead", ping.Status);
        Assert.Equal(6, ping.Attempts);
        Assert.Equal(1, (await hooks.ListAsync(cms.Admin, "demo")).Single().FailureStreak);

        // Redeliver queues a fresh copy.
        await hooks.SendAsync(cms.Admin, created.Data.Id, ping.Id, WriteOptions.Default);
        Assert.Equal(1, await dispatcher.RunDueAsync());
        Assert.Equal(0, (await hooks.ListAsync(cms.Admin, "demo")).Single().FailureStreak);
    }

    [Fact]
    public async Task Only_site_admins_manage_webhooks()
    {
        var cms = await CreateAsync();
        var author = await cms.NewAuthorAsync("writer@demo.local");
        await Assert.ThrowsAsync<CmsException>(() => new ManageWebhooks(cms.Ctx).ListAsync(author, "demo"));
    }
}
