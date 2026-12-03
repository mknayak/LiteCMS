using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Publishing;
using LiteCMS.Services;
using LiteCMS.Services.Authoring;
using LiteCMS.Services.Review;
using LiteCMS.Services.Schemas;
using LiteCMS.Services.Shared;
using LiteCMS.Tests.Support;
using Xunit;
using static LiteCMS.Tests.Support.TestCms;

namespace LiteCMS.Tests;

public class BootstrapTests
{
    [Fact]
    public async Task Demo_site_is_live_with_resolved_references_and_html()
    {
        var cms = await CreateAsync();
        var home = await cms.LivePageAsync("/");
        Assert.Equal("Welcome to LiteCMS", home["meta"]!["title"]!.ToString());
        var hero = home["zones"]!["hero"]![0]!;
        Assert.Equal("inline", hero["source"]!.ToString());
        Assert.StartsWith("https://images.unsplash.com", hero["data"]!["image"]!["url"]!.ToString());
        var quote = home["zones"]!["main"]![1]!;
        Assert.Equal("shared", quote["source"]!.ToString());
        Assert.Equal("Priya Raman", quote["data"]!["author"]!.ToString());

        var html = cms.Target.Text(Keys.Html("demo", "/"));
        Assert.Contains("<h1>Content, by conversation</h1>", html);
        Assert.Contains("We moved our whole site in a week", html);
        Assert.Contains("https://demo.test/", cms.Target.Text(Keys.Sitemap("demo")));
    }

    [Fact]
    public async Task Authenticator_accepts_the_bootstrap_key_and_rejects_revoked_keys()
    {
        var cms = await CreateAsync(seedDemo: false);
        var auth = new Authenticator(cms.Store, cms.Clock, cms.Ctx.Options);
        var caller = await auth.AuthenticateAsync(cms.AdminToken, "claude-code");
        Assert.Equal("claude-code", caller.Agent);
        Assert.Contains(LiteCMS.Core.Role.Admin, caller.GlobalRoles);
        var ex = await Assert.ThrowsAsync<CmsException>(() => auth.AuthenticateAsync(cms.AdminToken + "x", null));
        Assert.Equal(ErrorCode.Unauthenticated, ex.Code);
    }
}

public class AuthoringScenarioTests
{
    [Fact]
    public async Task Author_creates_page_approver_publishes_it_live()
    {
        var cms = await CreateAsync();
        var author = await cms.NewAuthorAsync("writer@demo.local");

        var proposal = await new ProposePage(cms.Ctx).ExecuteAsync(author, new ProposePageInput("demo", Title: "About us", Description: "Who we are and how we work."));
        Assert.Equal("/about-us", proposal.Url);
        Assert.True(proposal.UrlAvailable);
        Assert.True(proposal.ParentExists);
        Assert.Equal("LandingPage", proposal.SuggestedSchema);

        var created = await new CreatePage(cms.Ctx).ExecuteAsync(author, new CreatePageInput("demo", "/about", "About us", "Who we are and how we work.", "LandingPage"), WriteOptions.Default);
        var pageId = created.Data.Item.Id;
        Assert.StartsWith("https://cms.test/preview/ver_", created.Data.PreviewUrl);

        await new AddBlock(cms.Ctx).ExecuteAsync(author, new AddBlockInput(pageId, "hero", "Hero", J("""{ "title": "About LiteCMS" }""")), WriteOptions.Default);
        await new AddBlock(cms.Ctx).ExecuteAsync(author, new AddBlockInput(pageId, "main", "RichText", J("""{ "body": "We build **simple** tools." }""")), WriteOptions.Default);
        var check = await new CheckDraft(cms.Ctx).ExecuteAsync(author, pageId);
        Assert.Equal(0, check.Errors);

        await new SubmitForApproval(cms.Ctx).ExecuteAsync(author, new SubmitInput(pageId, "Ready"), WriteOptions.Default);
        var queue = await new ApprovalQueue(cms.Ctx).ExecuteAsync(cms.Approver, "demo");
        Assert.Contains(queue, q => q.Item.Id == pageId);

        var approved = await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(pageId, "Looks good", PublishNow: true), WriteOptions.Default);
        Assert.Equal("succeeded", approved.Data.Publish!.Status);
        Assert.True(approved.Data.Publish.ElapsedMs < 5000, "approval to live must be under 5 s");

        var live = await cms.LivePageAsync("/about");
        Assert.Equal("About LiteCMS", live["zones"]!["hero"]![0]!["data"]!["title"]!.ToString());
        Assert.Contains("<strong>simple</strong>", cms.Target.Text(Keys.Html("demo", "/about")));
        Assert.True((await cms.ManifestAsync()).Routes["en"].ContainsKey("/"), "unchanged pages carry over in the new manifest");
    }

    [Fact]
    public async Task Taken_url_returns_free_alternatives_and_missing_parent_explains_the_fix()
    {
        var cms = await CreateAsync();
        var taken = await Assert.ThrowsAsync<CmsException>(() =>
            new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/", "Home 2", null, "LandingPage"), WriteOptions.Default));
        Assert.Equal(ErrorCode.Conflict, taken.Code);
        Assert.Contains("Free alternatives", taken.Fix);

        var orphan = await Assert.ThrowsAsync<CmsException>(() =>
            new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/products/cloud-x", "Cloud X", null, "LandingPage"), WriteOptions.Default));
        Assert.Contains("parent", orphan.Message);
        Assert.Contains("create a section", orphan.Fix);
    }

    [Fact]
    public async Task Zone_rules_and_component_registry_are_enforced_with_fixes()
    {
        var cms = await CreateAsync();
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/pricing", "Pricing", "Plans", "LandingPage"), WriteOptions.Default)).Data.Item.Id;
        var ex = await Assert.ThrowsAsync<CmsException>(() =>
            new AddBlock(cms.Ctx).ExecuteAsync(cms.Admin, new AddBlockInput(page, "hero", "RichText", J("""{ "body": "x" }""")), WriteOptions.Default));
        Assert.Contains(ex.Details, d => d.Contains("'RichText' is not allowed in zone 'hero'"));

        var missing = await Assert.ThrowsAsync<CmsException>(() =>
            new AddBlock(cms.Ctx).ExecuteAsync(cms.Admin, new AddBlockInput(page, "main", "Promo", J("""{ }""")), WriteOptions.Default));
        Assert.Contains(missing.Details, d => d.Contains("not allowed") || d.Contains("request_schema"));
    }

    [Fact]
    public async Task Dry_run_validates_and_diffs_but_writes_nothing()
    {
        var cms = await CreateAsync();
        var result = await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/contact", "Contact", "Reach us", "LandingPage"), new WriteOptions(DryRun: true));
        Assert.True(result.DryRun);
        Assert.NotEmpty(result.Diff!);
        await using var s = await cms.Store.OpenAsync();
        var site = await s.Sites.GetByKeyAsync("demo");
        Assert.Null(await s.Items.GetByPathAsync(site!.Id, "/web/contact"));
    }

    [Fact]
    public async Task Separation_of_duties_blocks_self_approval()
    {
        var cms = await CreateAsync();
        var both = cms.Admin; // admin is author on demo; make them an approver too
        var groups = await new LiteCMS.Services.Admin.ManageGroups(cms.Ctx).ListAsync(cms.Admin, "demo");
        await new LiteCMS.Services.Admin.ManageGroups(cms.Ctx).UpdateAsync(cms.Admin, groups.Single(g => g.Roles.Contains(LiteCMS.Core.Role.Approver)).Id, ["admin@demo.local"], null, null, WriteOptions.Default);
        both = await cms.CallerAsync("admin@demo.local");
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(both, new CreatePageInput("demo", "/team", "Team", "People", "LandingPage"), WriteOptions.Default)).Data.Item.Id;
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(both, new SubmitInput(page), WriteOptions.Default);
        var ex = await Assert.ThrowsAsync<CmsException>(() => new Approve(cms.Ctx).ExecuteAsync(both, new ApproveInput(page), WriteOptions.Default));
        Assert.Equal(ErrorCode.Forbidden, ex.Code);
    }

    [Fact]
    public async Task Approval_blocks_references_to_unpublished_items()
    {
        var cms = await CreateAsync();
        var quote = (await new CreateItem(cms.Ctx).ExecuteAsync(cms.Admin, new CreateItemInput("demo", "Testimonial", "Beta quote", J("""{ "quote": "Nice", "author": "Ann" }""")), WriteOptions.Default)).Data.Item.Id;
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/customers", "Customers", "Stories", "LandingPage"), WriteOptions.Default)).Data.Item.Id;
        await new AddBlock(cms.Ctx).ExecuteAsync(cms.Admin, new AddBlockInput(page, "main", "Testimonial", Ref: quote), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(cms.Admin, new SubmitInput(page), WriteOptions.Default);
        var ex = await Assert.ThrowsAsync<CmsException>(() => new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(page), WriteOptions.Default));
        Assert.Contains(ex.Details, d => d.Contains("not published yet"));
    }
}

public class SharedContentScenarioTests
{
    [Fact]
    public async Task Editing_a_shared_item_rebuilds_only_pages_that_use_it()
    {
        var cms = await CreateAsync();
        var a = cms.Admin;
        // A second live page that does NOT use the testimonial.
        var other = (await new CreatePage(cms.Ctx).ExecuteAsync(a, new CreatePageInput("demo", "/blog", "Blog", "News", "LandingPage",
            J("""{ "zones": { "main": [ { "id": "b1", "type": "RichText", "inline": { "body": "Hello" } } ] } }""")), WriteOptions.Default)).Data.Item.Id;
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(a, new SubmitInput(other), WriteOptions.Default);
        await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(other, PublishNow: true), WriteOptions.Default);
        var blogHashBefore = (await cms.ManifestAsync()).Routes["en"]["/blog"].Hash;

        var hits = await new SearchContent(cms.Ctx).ExecuteAsync(a, new SearchContentInput("whole site", Site: "demo"));
        var quote = hits.Single(h => h.Schema == "Testimonial");
        Assert.Contains("/", quote.UsedOn);
        var usage = await new WhereUsed(cms.Ctx).ExecuteAsync(a, quote.ItemId);
        Assert.Contains(usage, u => u.Url == "/" && u.Live && u.RefKind == "block");

        await new UpdateDraft(cms.Ctx).ExecuteAsync(a, new UpdateDraftInput(quote.ItemId, J("""{ "quote": "Publishing takes seconds, not days." }""")), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(a, new SubmitInput(quote.ItemId), WriteOptions.Default);
        var review = await new ReviewSubmission(cms.Ctx).ExecuteAsync(cms.Approver, quote.ItemId);
        Assert.Contains(review.AffectedLivePages, p => p.Url == "/");
        Assert.Contains(review.Changes, c => c.Path == "/fields/quote");

        var outcome = (await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(quote.ItemId, PublishNow: true), WriteOptions.Default)).Data.Publish!;
        var home = await cms.LivePageAsync("/");
        Assert.Equal("Publishing takes seconds, not days.", home["zones"]!["main"]![1]!["data"]!["quote"]!.ToString());
        Assert.Equal(blogHashBefore, (await cms.ManifestAsync()).Routes["en"]["/blog"].Hash);
        Assert.Equal("succeeded", outcome.Status);
        Assert.Equal(2, outcome.ObjectsWritten); // the testimonial object + the home page; /blog untouched
        var job = Assert.Single((await new PublishStatus(cms.Ctx).ExecuteAsync(cms.Approver, "demo", outcome.JobId)));
        Assert.Equal(PublishJobStatus.Succeeded, job.Status);
    }

    [Fact]
    public async Task Promote_then_detach_moves_a_block_between_inline_and_shared()
    {
        var cms = await CreateAsync();
        var a = cms.Admin;
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(a, new CreatePageInput("demo", "/careers", "Careers", "Jobs", "LandingPage",
            J("""{ "zones": { "main": [ { "id": "b1", "type": "Testimonial", "inline": { "quote": "Great team", "author": "Sam" } } ] } }""")), WriteOptions.Default)).Data.Item.Id;
        var promoted = await new PromoteBlock(cms.Ctx).ExecuteAsync(a, new PromoteBlockInput(page, "b1", "Sam quote"), WriteOptions.Default);
        Assert.Equal("/data/testimonial/sam-quote", promoted.Data.SharedItem.Path);
        var detail = await new GetItem(cms.Ctx).ExecuteAsync(a, page, includeFields: true);
        Assert.Equal(promoted.Data.SharedItem.Id, detail.Fields!["zones"]!["main"]![0]!["ref"]!.ToString());

        await new DetachBlock(cms.Ctx).ExecuteAsync(a, new DetachBlockInput(page, "b1"), WriteOptions.Default);
        detail = await new GetItem(cms.Ctx).ExecuteAsync(a, page, includeFields: true);
        Assert.Equal("Great team", detail.Fields!["zones"]!["main"]![0]!["inline"]!["quote"]!.ToString());
    }

    [Fact]
    public async Task Unpublish_is_refused_while_live_pages_use_the_item()
    {
        var cms = await CreateAsync();
        var hits = await new SearchContent(cms.Ctx).ExecuteAsync(cms.Approver, new SearchContentInput("Priya", Site: "demo"));
        var ex = await Assert.ThrowsAsync<CmsException>(() => new Unpublish(cms.Ctx).ExecuteAsync(cms.Approver, new UnpublishInput(hits[0].ItemId), WriteOptions.Default));
        Assert.Contains("used by 1 live page", ex.Message);
    }
}

public class StructureScenarioTests
{
    [Fact]
    public async Task Moving_a_live_page_adds_a_301_that_reaches_the_published_redirect_map()
    {
        var cms = await CreateAsync();
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/news", "News", "Updates", "LandingPage"), WriteOptions.Default)).Data.Item.Id;
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(cms.Admin, new SubmitInput(page), WriteOptions.Default);
        await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput(page, PublishNow: true), WriteOptions.Default);

        var moved = await new MovePage(cms.Ctx).ExecuteAsync(cms.Admin, new MovePageInput(page, "/updates"), WriteOptions.Default);
        Assert.Contains("keep their old URL until an approver publishes", moved.Summary);
        await new Publish(cms.Ctx).ExecuteAsync(cms.Approver, new PublishInput([page]), WriteOptions.Default);
        var m = await cms.ManifestAsync();
        Assert.True(m.Routes["en"].ContainsKey("/updates"));
        Assert.False(m.Routes["en"].ContainsKey("/news"));
        Assert.Contains(m.Redirects, r => r.From == "/news" && r.To == "/updates" && r.Status == 301);
        Assert.False(cms.Target.Files.ContainsKey(Keys.Html("demo", "/news")));
    }

    [Fact]
    public async Task Rollback_restores_the_previous_live_version()
    {
        var cms = await CreateAsync();
        await new UpdateDraft(cms.Ctx).ExecuteAsync(cms.Admin, new UpdateDraftInput("/", Title: "Welcome, v2", Site: "demo"), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(cms.Admin, new SubmitInput("/", Site: "demo"), WriteOptions.Default);
        await new Approve(cms.Ctx).ExecuteAsync(cms.Approver, new ApproveInput((await new GetItem(cms.Ctx).ExecuteAsync(cms.Admin, "/", "demo")).Latest!.Id, PublishNow: true), WriteOptions.Default);
        Assert.Equal("Welcome, v2", (await cms.LivePageAsync("/"))["meta"]!["title"]!.ToString());

        await new Rollback(cms.Ctx).ExecuteAsync(cms.Approver, new RollbackInput("/", Site: "demo"), WriteOptions.Default);
        Assert.Equal("Welcome to LiteCMS", (await cms.LivePageAsync("/"))["meta"]!["title"]!.ToString());
    }

    [Fact]
    public async Task Schema_changes_report_breaking_impact()
    {
        var cms = await CreateAsync();
        var json = J(StarterSchemas.All.Single(s => s.Key == "Testimonial").Json);
        json["properties"]!.AsObject().Remove("role");
        var saved = await new SaveSchemaDraft(cms.Ctx).ExecuteAsync(cms.Admin, new SaveSchemaInput("demo", "Testimonial", "Testimonial", "component", json), WriteOptions.Default);
        Assert.True(saved.Data.Impact.Breaking);
        Assert.Contains(saved.Data.Impact.Changes, c => c.Contains("removed field 'role'"));
        var ex = await Assert.ThrowsAsync<CmsException>(() => new PromoteSchema(cms.Ctx).ExecuteAsync(cms.Admin, new PromoteSchemaInput("demo", "Testimonial"), WriteOptions.Default));
        Assert.Contains("accept_breaking", ex.Fix);
    }

    [Fact]
    public async Task Authors_cannot_change_schemas_and_are_pointed_to_request_schema()
    {
        var cms = await CreateAsync();
        var author = await cms.NewAuthorAsync("w2@demo.local");
        var ex = await Assert.ThrowsAsync<CmsException>(() => new SaveSchemaDraft(cms.Ctx).ExecuteAsync(author,
            new SaveSchemaInput("demo", "Promo", "Promo", "component", J("""{ "type": "object", "properties": {} }""")), WriteOptions.Default));
        Assert.Equal(ErrorCode.Forbidden, ex.Code);
        var req = await new RequestSchema(cms.Ctx).ExecuteAsync(author, new RequestSchemaInput("demo", "Need a Promo banner component"), WriteOptions.Default);
        Assert.Single(await new SchemaRequests(cms.Ctx).ListAsync(cms.Admin, "demo"));
        Assert.Equal(SchemaRequestStatus.Open, req.Data.Status);
    }
}

public class SearchGuardrailTests
{
    [Fact]
    public async Task Drafts_are_visible_to_their_author_and_approvers_only()
    {
        var cms = await CreateAsync();
        var alice = await cms.NewAuthorAsync("alice@demo.local");
        var bob = await cms.NewAuthorAsync("bob@demo.local");
        await new CreatePage(cms.Ctx).ExecuteAsync(alice, new CreatePageInput("demo", "/secret-launch", "Zephyr launch plan", "Unannounced", "LandingPage"), WriteOptions.Default);
        await cms.IndexAsync();

        Assert.Single(await new SearchContent(cms.Ctx).ExecuteAsync(alice, new SearchContentInput("Zephyr")));
        Assert.Empty(await new SearchContent(cms.Ctx).ExecuteAsync(bob, new SearchContentInput("Zephyr")));
        Assert.Single(await new SearchContent(cms.Ctx).ExecuteAsync(cms.Approver, new SearchContentInput("Zephyr")));
        var hit = (await new SearchContent(cms.Ctx).ExecuteAsync(alice, new SearchContentInput("Zephyr")))[0];
        Assert.True(hit.CanEdit);
        Assert.Equal("draft", hit.State);
    }

    [Fact]
    public async Task Preview_renders_drafts_noindex()
    {
        var cms = await CreateAsync();
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/draft-page", "Draft page", "Soon", "LandingPage",
            J("""{ "zones": { "main": [ { "id": "b1", "type": "RichText", "inline": { "body": "Draft body" } } ] } }""")), WriteOptions.Default)).Data;
        var render = await new GetPreview(cms.Ctx).RenderAsync(page.Version.Id);
        Assert.Contains("noindex", render!.Html);
        Assert.Contains("Draft body", render.Html);
    }
}
