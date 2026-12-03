using LiteCMS.Core;
using LiteCMS.Publishing;
using LiteCMS.Search;
using LiteCMS.Services;
using LiteCMS.Services.Authoring;
using LiteCMS.Services.Channels;
using LiteCMS.Services.Prompts;
using LiteCMS.Services.Review;
using LiteCMS.Services.Shared;
using LiteCMS.Tests.Support;
using Xunit;
using static LiteCMS.Tests.Support.TestCms;

namespace LiteCMS.Tests;

public class HybridSearchTests
{
    private static SearchHit Hit(string id) => new("site", id, "ver", ItemKind.Page, null, VersionState.Published, "/web/" + id, "$", id, "", 1);

    [Fact]
    public void Rank_fusion_rewards_items_found_by_both_queries()
    {
        var keyword = new[] { Hit("a"), Hit("b"), Hit("c") };
        var vector = new[] { Hit("c"), Hit("d"), Hit("a") };
        var merged = RankFusion.Merge([keyword, vector], take: 4);
        Assert.Equal("a", merged[0].ItemId);          // rank 1 + rank 3
        Assert.Equal("c", merged[1].ItemId);          // rank 3 + rank 1 (tie broken by insertion order)
        Assert.Equal(4, merged.Count);
        Assert.True(merged[0].Score > merged[2].Score);
    }

    [Fact]
    public async Task Semantic_mode_finds_meaning_that_shares_no_keyword()
    {
        var cms = await CreateAsync();
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/plans", "Plans", "Simple prices for every team", "LandingPage",
            J("""{ "zones": { "main": [ { "id": "b1", "type": "RichText", "inline": { "body": "Our prices are simple: one fee per site, billed monthly." } } ] } }""")), WriteOptions.Default)).Data;
        await cms.IndexAsync();

        var embedder = new FakeEmbedder();
        var vectors = new InMemoryVectorStore(cms.Search, embedder.ModelId);
        Assert.True(await new EmbeddingBackfill(vectors, embedder).RunOnceAsync(500) > 0);
        Assert.Equal(0, await new EmbeddingBackfill(vectors, embedder).RunOnceAsync(500)); // nothing left to embed
        var hybrid = new HybridSearchService(cms.Search, cms.Search, vectors, embedder);
        var scope = new SearchScope([page.Item.Site == "demo" ? (await SiteId(cms)) : ""], cms.Admin.UserId, [await SiteId(cms)], []);

        Assert.Empty(await hybrid.SearchAsync(scope, new SearchQuery("costs", Mode: SearchMode.Keyword)));
        var semantic = await hybrid.SearchAsync(scope, new SearchQuery("costs", Mode: SearchMode.Semantic));
        Assert.Equal(page.Item.Id, semantic[0].ItemId);
        var auto = await hybrid.SearchAsync(scope, new SearchQuery("costs"));
        Assert.Equal(page.Item.Id, auto[0].ItemId);
    }

    [Fact]
    public async Task Semantic_search_respects_draft_guardrails()
    {
        var cms = await CreateAsync();
        var alice = await cms.NewAuthorAsync("alice2@demo.local");
        var bob = await cms.NewAuthorAsync("bob2@demo.local");
        var draft = (await new CreatePage(cms.Ctx).ExecuteAsync(alice, new CreatePageInput("demo", "/pricing-draft", "Pricing", "Secret new prices", "LandingPage"), WriteOptions.Default)).Data.Item.Id;
        await cms.IndexAsync();
        var embedder = new FakeEmbedder();
        var vectors = new InMemoryVectorStore(cms.Search, embedder.ModelId);
        await new EmbeddingBackfill(vectors, embedder).RunOnceAsync(500);
        var hybrid = new HybridSearchService(cms.Search, cms.Search, vectors, embedder);
        var site = await SiteId(cms);

        Assert.Contains(await hybrid.SearchAsync(new SearchScope([site], alice.UserId, [], [site]), new SearchQuery("costs", Mode: SearchMode.Semantic)), h => h.ItemId == draft);
        Assert.DoesNotContain(await hybrid.SearchAsync(new SearchScope([site], bob.UserId, [], [site]), new SearchQuery("costs", Mode: SearchMode.Semantic)), h => h.ItemId == draft);
    }

    [Fact]
    public async Task Model_change_re_embeds_everything()
    {
        var cms = await CreateAsync();
        var v1 = new FakeEmbedder("fake-v1");
        var store = new InMemoryVectorStore(cms.Search, "fake-v2");
        var n = await new EmbeddingBackfill(store, v1).RunOnceAsync(500);
        Assert.True(n > 0);
        var v2 = new FakeEmbedder("fake-v2");
        Assert.Equal(n, await new EmbeddingBackfill(store, v2).RunOnceAsync(500));
    }

    private static async Task<string> SiteId(TestCms cms)
    {
        await using var s = await cms.Store.OpenAsync();
        return (await s.Sites.GetByKeyAsync("demo"))!.Id;
    }
}

public class SubmissionCheckTests
{
    [Fact]
    public async Task Duplicates_check_warns_about_near_copies()
    {
        var cms = await CreateAsync();
        var copy = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/welcome", "Welcome to LiteCMS",
            "A headless CMS you author by talking to an AI. Pages are zones of blocks; publishing writes hashed JSON to the edge.", "LandingPage"), WriteOptions.Default)).Data;
        await cms.IndexAsync();
        var check = await new CheckDraft(cms.Ctx).ExecuteAsync(cms.Admin, copy.Item.Id);
        var dup = Assert.Single(check.Findings, f => f.Check == "duplicates");
        Assert.Contains("similar to an existing page at /", dup.Message);

        var similar = await new FindSimilar(cms.Ctx).ExecuteAsync(cms.Admin, new FindSimilarInput(Item: copy.Item.Id));
        Assert.Equal("/", similar[0].Url);
        Assert.True(similar[0].Similarity >= 0.6);
    }

    [Fact]
    public async Task Every_submission_records_its_checks_for_the_approver()
    {
        var cms = await CreateAsync();
        var page = (await new CreatePage(cms.Ctx).ExecuteAsync(cms.Admin, new CreatePageInput("demo", "/events", "Events",
            null, "LandingPage", J("""{ "zones": { "main": [ { "id": "b1", "type": "RichText", "inline": { "body": "Our synergy summit." } } ] } }""")), WriteOptions.Default)).Data.Item.Id;
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(cms.Admin, new SubmitInput(page), WriteOptions.Default);

        var queue = await new ApprovalQueue(cms.Ctx).ExecuteAsync(cms.Approver, "demo");
        var entry = queue.Single(q => q.Item.Id == page);
        Assert.True(entry.CheckWarnings >= 2); // missing description + banned term "synergy"
        var review = await new ReviewSubmission(cms.Ctx).ExecuteAsync(cms.Approver, page);
        Assert.NotNull(review.SubmittedChecks);
        Assert.Equal("submit", review.SubmittedChecks!.Trigger);
        Assert.Contains("synergy", review.SubmittedChecks.Findings);
    }
}

public class ChannelTests
{
    [Fact]
    public async Task Web_channel_mappings_change_how_components_render()
    {
        var cms = await CreateAsync();
        var channels = await new ListChannels(cms.Ctx).ExecuteAsync(cms.Approver, "demo");
        Assert.Equal("web", Assert.Single(channels).Key);
        Assert.Contains("Priya Raman", cms.Target.Text(Keys.Html("demo", "/")));

        await new RegisterChannel(cms.Ctx).ExecuteAsync(cms.Admin, new RegisterChannelInput("demo", "web", "Website", null,
            [new ComponentMapping("Testimonial", null, "hidden")]), WriteOptions.Default);
        await new LiteCMS.Services.Schemas.RepublishSite(cms.Ctx).ExecuteAsync(cms.Admin, "demo");
        Assert.DoesNotContain("Priya Raman", cms.Target.Text(Keys.Html("demo", "/")));
        Assert.Contains("Priya Raman", cms.Target.Text(Keys.Object("demo", (await cms.ManifestAsync()).Routes["en"]["/"].Hash))); // JSON unchanged

        var bad = await Assert.ThrowsAsync<CmsException>(() => new RegisterChannel(cms.Ctx).ExecuteAsync(cms.Admin,
            new RegisterChannelInput("demo", "web", "Website", null, [new ComponentMapping("Testimonial", "Slider3D", "hidden")]), WriteOptions.Default));
        Assert.Contains(bad.Details, d => d.Contains("not a built-in web renderer"));
    }

    [Fact]
    public async Task External_channel_gets_its_own_preview_link_and_contract_check()
    {
        var cms = await CreateAsync();
        await new RegisterChannel(cms.Ctx).ExecuteAsync(cms.Admin, new RegisterChannelInput("demo", "app", "Mobile app",
            "https://app-preview.test/render?src={json_url}&page={url}", [new ComponentMapping("Hero", "HeroCard", "generic")]), WriteOptions.Default);

        var preview = await new GetPreview(cms.Ctx).ExecuteAsync(cms.Admin, "/", "demo");
        Assert.Equal(2, preview.Channels.Count);
        var app = preview.Channels.Single(c => c.Channel == "app");
        Assert.StartsWith("https://app-preview.test/render?src=https%3A%2F%2Fcms.test%2Fpreview%2Fver_", app.Url);
        Assert.Contains("%2Fjson%3Fexp%3D", app.Url);
        Assert.EndsWith("&page=%2F", app.Url);

        var report = await new ValidateContract(cms.Ctx).ExecuteAsync(cms.Admin, "demo");
        Assert.Contains(report.Problems, p => p.Channel == "app" && p.Component == "Testimonial" && p.Severity == "error"); // live on / but unmapped
        Assert.DoesNotContain(report.Problems, p => p.Channel == "app" && p.Component == "Hero");
    }
}

public class PromptTemplateTests
{
    [Fact]
    public async Task Starters_follow_roles_and_only_count_usage()
    {
        var cms = await CreateAsync();
        var author = await cms.NewAuthorAsync("p@demo.local");
        var forAuthor = await new ListPromptTemplates(cms.Ctx).ExecuteAsync(author, "demo");
        Assert.Contains(forAuthor, p => p.Key == "create-page" && p.Starter);
        Assert.DoesNotContain(forAuthor, p => p.Key == "review-queue");
        Assert.Contains(await new ListPromptTemplates(cms.Ctx).ExecuteAsync(cms.Approver, "demo"), p => p.Key == "review-queue");

        var create = forAuthor.Single(p => p.Key == "create-page");
        var used = await new UsePromptTemplate(cms.Ctx).ExecuteAsync(author, create.Id, new Dictionary<string, string> { ["site"] = "demo" });
        Assert.Contains("new page on demo", used.Text);
        Assert.Empty(used.MissingPlaceholders);

        await new ManagePromptTemplates(cms.Ctx).UpsertAsync(cms.Admin, new PromptInput("demo", "launch-page", "Product launch page",
            "Create a launch page for {product} on {site}.", ["author"], Starter: true), WriteOptions.Default);
        Assert.Contains(await new ListPromptTemplates(cms.Ctx).ExecuteAsync(author, "demo"), p => p.Key == "launch-page" && p.Placeholders.Contains("product"));
        var usage = await new ManagePromptTemplates(cms.Ctx).UsageAsync(cms.Admin, "demo");
        Assert.Contains("uses = 1", usage[0].ToString());
    }
}
