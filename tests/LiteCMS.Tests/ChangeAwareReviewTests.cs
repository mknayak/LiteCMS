using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Schema;
using LiteCMS.Services;
using LiteCMS.Services.Admin;
using LiteCMS.Services.Authoring;
using LiteCMS.Services.Review;
using LiteCMS.Tests.Support;
using LiteCMS.Workflow;
using Xunit;
using static LiteCMS.Tests.Support.TestCms;

namespace LiteCMS.Tests;

/// <summary>Content formats at save: plain text by default, a small rich-text allowlist, safe links, no styling in content.</summary>
public class ContentFormatTests
{
    [Fact]
    public void Plain_text_refuses_markup()
    {
        Assert.Empty(ContentFormats.Check("plain", "Pricing from $12 — a < b and c > d."));
        Assert.Contains(ContentFormats.Check("plain", "Hello <b>world</b>"), p => p.Contains("plain text"));
        Assert.NotEmpty(ContentFormats.Check("plain", "<span style=\"color:red\">x</span>"));
    }

    [Theory]
    [InlineData("<p>Hi <strong>there</strong></p><ul><li>One</li></ul>", true)]
    [InlineData("## Heading\n\n- item\n\n[About](/about) and [docs](https://docs.example.com)", true)]
    [InlineData("<p><a href=\"https://example.com\">x</a></p>", true)]
    [InlineData("<p style=\"color:red\">x</p>", false)]
    [InlineData("<p class=\"big\">x</p>", false)]
    [InlineData("<a href=\"/x\" onclick=\"steal()\">x</a>", false)]
    [InlineData("<script>alert(1)</script>", false)]
    [InlineData("<iframe src=\"https://x\"></iframe>", false)]
    [InlineData("<img src=\"https://x/y.png\">", false)]
    [InlineData("<h1>Title</h1>", false)]
    [InlineData("# Title\n\nbody", false)]
    [InlineData("[x](javascript:alert(1))", false)]
    [InlineData("<a href=\"http://plain.example\">x</a>", false)]
    public void Rich_text_allows_only_the_listed_tags(string value, bool ok) =>
        Assert.Equal(ok, ContentFormats.Check("rich", value).Count == 0);

    [Theory]
    [InlineData("https://example.com/a", true)]
    [InlineData("/about", true)]
    [InlineData("#top", true)]
    [InlineData("mailto:hi@example.com", true)]
    [InlineData("http://example.com", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html;base64,xx", false)]
    [InlineData("//cdn.example.com/x", false)]
    public void Links_must_be_https_or_site_paths(string url, bool ok) => Assert.Equal(ok, ContentFormats.LinkProblem(url) is null);

    [Fact]
    public void Schemas_refuse_styling_fields_and_validate_formats_and_variants()
    {
        var lint = SchemaDocument.Lint(J("""{ "type": "object", "properties": { "style": { "type": "string" }, "body": { "type": "string", "x-format": "html" } } }"""));
        Assert.Contains(lint, p => p.Contains("x-variants"));
        Assert.Contains(lint, p => p.Contains("x-format"));
        Assert.Contains(SchemaDocument.Lint(J("""{ "type": "object", "x-variants": ["Dark Mode"] }""")), p => p.Contains("x-variants"));
        var doc = SchemaDocument.Parse("""{ "type": "object", "x-variants": ["default", "dark"], "properties": { "t": { "type": "string" } } }""");
        Assert.Equal(["default", "dark"], doc.Variants);
        Assert.Equal("plain", doc.Outline()["fields"]!["t"]!["format"]!.ToString());
    }

    [Fact]
    public async Task Saving_markup_in_a_plain_field_is_refused_with_a_fix_the_AI_can_act_on()
    {
        var cms = await CreateAsync();
        var ex = await Assert.ThrowsAsync<CmsException>(() => new AddBlock(cms.Ctx).ExecuteAsync(cms.Admin,
            new AddBlockInput("/", "main", "Testimonial", J("""{ "quote": "<span style='color:red'>Great</span>", "author": "Ana" }"""), Site: "demo"), WriteOptions.Default));
        Assert.Contains(ex.Details!, d => d.Contains("quote") && d.Contains("plain text"));

        var rich = await Assert.ThrowsAsync<CmsException>(() => new AddBlock(cms.Ctx).ExecuteAsync(cms.Admin,
            new AddBlockInput("/", "main", "RichText", J("""{ "body": "<p class='lead'>Hi</p>" }"""), Site: "demo"), WriteOptions.Default));
        Assert.Contains(rich.Details!, d => d.Contains("attributes"));

        await new AddBlock(cms.Ctx).ExecuteAsync(cms.Admin, new AddBlockInput("/", "main", "RichText", J("""{ "body": "<p>Allowed <strong>HTML</strong></p>" }"""), Site: "demo"), WriteOptions.Default);
    }

    [Fact]
    public async Task Blocks_pick_a_variant_instead_of_carrying_styles()
    {
        var cms = await CreateAsync();
        var fields = await HomeFieldsAsync(cms);
        var hero = fields["zones"]!["hero"]![0]!.AsObject();
        hero["style"] = "background:red";
        var styled = await Assert.ThrowsAsync<CmsException>(() => new UpdateDraft(cms.Ctx).ExecuteAsync(cms.Admin, new UpdateDraftInput("/", fields, Site: "demo"), WriteOptions.Default));
        Assert.Contains(styled.Details!, d => d.Contains("variant"));

        hero.Remove("style");
        hero["variant"] = "neon";
        var bad = await Assert.ThrowsAsync<CmsException>(() => new UpdateDraft(cms.Ctx).ExecuteAsync(cms.Admin, new UpdateDraftInput("/", fields, Site: "demo"), WriteOptions.Default));
        Assert.Contains(bad.Details!, d => d.Contains("dark"));

        hero["variant"] = "dark";
        await new UpdateDraft(cms.Ctx).ExecuteAsync(cms.Admin, new UpdateDraftInput("/", fields, Site: "demo"), WriteOptions.Default);
    }

    [Fact]
    public void Rich_text_renders_allowed_html_and_escapes_the_rest()
    {
        var html = HtmlRenderer.RichText("<p>Hi <strong>there</strong> <a href=\"https://ok.example\">ok</a> <script>x</script></p>");
        Assert.Contains("<strong>there</strong>", html);
        Assert.Contains("<a href=\"https://ok.example\">ok</a>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("<em>yes</em>", HtmlRenderer.RichText("Plain *yes* and <em>yes</em>"));
    }

    internal static async Task<JsonObject> HomeFieldsAsync(TestCms cms)
    {
        await using var s = await cms.Store.OpenAsync();
        var site = await s.Sites.GetByKeyAsync("demo");
        var home = await s.Items.GetByPathAsync(site!.Id, Paths.UrlToTreePath("/"));
        return Json.ParseObject((await s.Versions.GetAsync(home!.LatestVersionId!))!.Fields);
    }
}

/// <summary>The change classifier: what changed decides which checks run, on what.</summary>
public class ChangeClassifierTests
{
    private static ChangeSnapshot Snap(string body, string? title = "Home", string? desc = "Desc", string url = "/", string brief = "b",
        string? extraBlock = null, string heroTitle = "Welcome") =>
        new(J($$"""
            { "zones": { "hero": [ { "id": "b1", "type": "Hero", "inline": { "title": "{{heroTitle}}" } } ],
              "main": [ { "id": "b2", "type": "RichText", "inline": { "body": {{System.Text.Json.JsonSerializer.Serialize(body)}} } } {{extraBlock}} ] } }
            """), title, desc, url, brief);

    private const string Body = "LiteCMS lets authors build pages by talking to an AI. Pages are zones of blocks. Publishing is fast and safe.";

    [Fact]
    public void A_typo_fix_is_a_minor_edit_with_no_AI_checks()
    {
        var set = ChangeClassifier.Classify(Snap(Body), Snap(Body.Replace("talking", "chatting")), new ChangeRules());
        Assert.Equal([ChangeClass.MinorText], set.Classes);
        var plan = ChangeClassifier.Plan(set, new ReviewPolicy(true));
        Assert.False(plan.UsesAi);
        Assert.Contains(plan.Skipped, s => s.Check == "Brand");
    }

    [Fact]
    public void A_new_price_is_a_claim_checked_by_policy_on_the_changed_sentence_only()
    {
        var set = ChangeClassifier.Classify(Snap(Body), Snap(Body + " The Team plan costs $12 per author."), new ChangeRules());
        Assert.Contains(ChangeClass.TextWithClaim, set.Classes);
        Assert.Equal(["The Team plan costs $12 per author."], set.ClaimSentences);
        var plan = ChangeClassifier.Plan(set, new ReviewPolicy(true));
        Assert.Equal(ReviewScopeKind.Changed, plan.Policy);
        Assert.Equal(ReviewScopeKind.None, plan.Brand);
        Assert.Equal(ReviewScopeKind.None, plan.Intent);
        Assert.Equal(["block:b2"], plan.Units);
    }

    [Fact]
    public void Now_to_not_flips_meaning_and_counts_as_a_claim()
    {
        var set = ChangeClassifier.Classify(Snap("Exports are now supported."), Snap("Exports are not supported."), new ChangeRules());
        Assert.Contains(ChangeClass.TextWithClaim, set.Classes);
    }

    [Fact]
    public void Fixing_a_typo_next_to_a_number_is_not_a_new_claim()
    {
        var set = ChangeClassifier.Classify(Snap("Plans start at $12 per autor."), Snap("Plans start at $12 per author."), new ChangeRules());
        Assert.Equal([ChangeClass.MinorText], set.Classes);
    }

    [Fact]
    public void A_large_rewrite_gets_brand_and_policy_and_intent_when_most_of_the_page_changed()
    {
        var rewrite = string.Join(" ", Enumerable.Range(0, 60).Select(i => $"word{i}")) + ".";
        var set = ChangeClassifier.Classify(Snap(Body), Snap(rewrite), new ChangeRules());
        Assert.Contains(ChangeClass.LargerText, set.Classes);
        var plan = ChangeClassifier.Plan(set, new ReviewPolicy(true));
        Assert.Equal(ReviewScopeKind.Changed, plan.Brand);
        Assert.Equal(ReviewScopeKind.Changed, plan.Policy);
        Assert.Equal(ReviewScopeKind.Outline, plan.Intent);
    }

    [Fact]
    public void Many_small_edits_add_up_against_the_last_AI_reviewed_version()
    {
        var set = ChangeClassifier.Classify(Snap(Body), Snap(Body.Replace("fast", "quick")), new ChangeRules(), cumulativeWords: 40);
        Assert.Contains(ChangeClass.LargerText, set.Classes);
    }

    [Fact]
    public void Reorders_links_images_and_new_blocks_are_classified()
    {
        var reordered = new ChangeSnapshot(J($$"""
            { "zones": { "hero": [ { "id": "b1", "type": "Hero", "inline": { "title": "Welcome" } } ],
              "main": [ { "id": "b3", "type": "RichText", "inline": { "body": "Second" } }, { "id": "b2", "type": "RichText", "inline": { "body": {{System.Text.Json.JsonSerializer.Serialize(Body)}} } } ] } }
            """), "Home", "Desc", "/", "b");
        var withB3 = Snap(Body, extraBlock: """, { "id": "b3", "type": "RichText", "inline": { "body": "Second" } }""");
        Assert.Equal([ChangeClass.ReorderOrVariant], ChangeClassifier.Classify(withB3, reordered, new ChangeRules()).Classes);

        var added = ChangeClassifier.Classify(Snap(Body), withB3, new ChangeRules());
        Assert.Contains(ChangeClass.BlockAdded, added.Classes);
        Assert.Equal(ReviewScopeKind.Outline, ChangeClassifier.Plan(added, new ReviewPolicy(true)).Intent);

        var linked = ChangeClassifier.Classify(Snap(Body), Snap(Body + " See [docs](https://unknown.example/docs)."), new ChangeRules(AllowedDomains: ["litecms.dev"]));
        Assert.Contains(ChangeClass.LinkChange, linked.Classes);
        Assert.Equal(["https://unknown.example/docs"], linked.UnknownLinks);
        var allowed = ChangeClassifier.Classify(Snap(Body), Snap(Body + " See [docs](https://docs.litecms.dev)."), new ChangeRules(AllowedDomains: ["litecms.dev"]));
        Assert.Empty(allowed.UnknownLinks);
    }

    [Fact]
    public void New_pages_brief_changes_and_url_changes()
    {
        var fresh = ChangeClassifier.Classify(null, Snap(Body), new ChangeRules());
        Assert.Equal([ChangeClass.NewPage], fresh.Classes);
        Assert.Equal(ReviewScopeKind.Full, ChangeClassifier.Plan(fresh, new ReviewPolicy(true)).Intent);
        var brief = ChangeClassifier.Classify(Snap(Body), Snap(Body, brief: "other"), new ChangeRules());
        Assert.Equal(ReviewScopeKind.Full, ChangeClassifier.Plan(brief, new ReviewPolicy(true)).Intent);
        Assert.Contains(ChangeClass.UrlChange, ChangeClassifier.Classify(Snap(Body), Snap(Body, url: "/new"), new ChangeRules()).Classes);
    }

    [Fact]
    public void A_claim_is_checked_even_when_policy_is_switched_off()
    {
        var set = ChangeClassifier.Classify(Snap(Body), Snap(Body + " Uptime is 99.99%."), new ChangeRules());
        var plan = ChangeClassifier.Plan(set, new ReviewPolicy(true, Disabled: new HashSet<ReviewDimension> { ReviewDimension.Policy }));
        Assert.Equal(ReviewScopeKind.Changed, plan.Policy);
        Assert.NotEmpty(plan.Floors);
    }

    [Fact]
    public void Standards_are_prepared_by_code()
    {
        var body = StandardsPreparer.Prepare(StandardsBody.Empty with
        {
            Sources = [
                new StandardSource("Guide", "guide", "- Write in plain, direct sentences.\n- Say LiteCMS, not Lite CMS.\n- Never say world-class."),
                new StandardSource("Pricing sheet", "policy", "Team plan price: $12 per author per month (until 2030-01-01)\n\nThe Team plan includes unlimited pages."),
            ],
        });
        Assert.Contains(body.Rules, r => r.Contains("plain, direct"));
        Assert.Contains(body.PreferredTerms, t => t.Use == "LiteCMS" && t.Not == "Lite CMS");
        Assert.Contains("world-class", body.BannedTerms);
        var fact = Assert.Single(body.KeyFacts);
        Assert.Equal("$12", fact.Value);
        Assert.NotEmpty(body.Passages);

        var (results, uncovered) = StandardsChecks.KeyFacts(body, ["The Team plan price is $15 per author.", "The Team plan price is $12 per author.", "Exports are fast."], DateTimeOffset.UtcNow);
        Assert.False(results[0].Passed);
        Assert.True(results[1].Passed);
        Assert.Equal(["Exports are fast."], uncovered);
        Assert.Contains(StandardsChecks.Terms(body, "Lite CMS is world-class"), c => !c.Passed);
    }
}

/// <summary>The reviewer end to end with the classifier, standards, budgets and the Admin workflow.</summary>
public class ChangeAwareReviewTests
{
    private static async Task<(TestCms Cms, CallerContext Author, FakeReviewModel Model)> SetupAsync(JsonObject? policy = null)
    {
        var cms = await CreateAsync();
        var model = new FakeReviewModel();
        cms.Ctx.ReviewModel = model;
        await new SetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, new SetReviewPolicyInput("demo", policy ?? J("""{ "enabled": true, "spot_check_rate": 0 }""")), WriteOptions.Default);
        var author = await cms.NewAuthorAsync("writer@demo.local");
        return (cms, author, model);
    }

    private static async Task<ReviewRunResult> EditBodyAndReviewAsync(TestCms cms, CallerContext author, Func<string, string> edit)
    {
        var fields = await ContentFormatTests.HomeFieldsAsync(cms);
        var body = fields["zones"]!["main"]![0]!["inline"]!["body"]!;
        fields["zones"]!["main"]![0]!["inline"]!["body"] = edit(body.ToString());
        await new UpdateDraft(cms.Ctx).ExecuteAsync(author, new UpdateDraftInput("/", fields, Site: "demo"), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(author, new SubmitInput("/", Site: "demo"), WriteOptions.Default);
        return Assert.Single(await new AgentReviewer(cms.Ctx).RunPendingAsync());
    }

    private static async Task<ReviewRecord> RecordAsync(TestCms cms, string runId) => await new GetReviewRecord(cms.Ctx).ExecuteAsync(cms.Admin, runId);

    [Fact]
    public async Task A_minor_edit_publishes_with_no_AI_tokens()
    {
        var (cms, author, model) = await SetupAsync();
        var r = await EditBodyAndReviewAsync(cms, author, b => b.Replace("approver publishes", "Approver publishes"));
        Assert.Equal(ReviewOutcome.AutoApproved, r.Outcome);
        Assert.Empty(model.Requests);
        var rec = await RecordAsync(cms, r.RunId);
        Assert.False(rec.Scope["ai_used"]!.GetValue<bool>());
        Assert.Contains("Minor text edit", rec.Scope["summary"]!.ToString());
        Assert.Contains(rec.Scope["checks_skipped"]!.AsArray(), c => c!["check"]!.ToString() == "Brand");
        Assert.Contains(rec.Review.Dimensions, d => d.Dimension == "ui" && d.Passed);
    }

    [Fact]
    public async Task A_new_claim_runs_only_policy_on_the_changed_block()
    {
        var (cms, author, model) = await SetupAsync();
        var r = await EditBodyAndReviewAsync(cms, author, b => b + "\n\nThe Team plan costs $12 per author per month.");
        Assert.Equal(ReviewOutcome.AutoApproved, r.Outcome);
        var request = Assert.Single(model.Requests);
        Assert.Equal(ReviewDimension.Policy, request.Dimension);
        Assert.Contains("<changed_content", request.Prompt);
        Assert.Contains("$12 per author", request.Prompt);
        Assert.DoesNotContain("Tell the AI what you need", request.Prompt); // the unchanged hero is not sent, only its heading for context
    }

    [Fact]
    public async Task Key_facts_settle_a_claim_without_the_AI_and_fail_a_wrong_figure()
    {
        var (cms, author, model) = await SetupAsync();
        var second = await SecondAdminAsync(cms);
        await ActivateAsync(cms, second, "policy", J("""
            { "sources": [ { "name": "Pricing sheet", "kind": "policy", "text": "Team plan price: $12 per author per month\n\nThe Team plan includes unlimited pages and roles." } ] }
            """));

        var ok = await EditBodyAndReviewAsync(cms, author, b => b + "\n\nThe Team plan price is $12 per author per month.");
        Assert.Equal(ReviewOutcome.AutoApproved, ok.Outcome);
        Assert.Empty(model.Requests);
        var rec = await RecordAsync(cms, ok.RunId);
        Assert.Contains(rec.Review.Dimensions.Single(d => d.Dimension == "policy").Checks, c => c.Name.StartsWith("Key fact") && c.Passed);
        Assert.Equal(1, rec.Standards["policy"]!.GetValue<int>());

        var wrong = await EditBodyAndReviewAsync(cms, author, b => b.Replace("$12", "$9"));
        Assert.Equal(ReviewOutcome.Returned, wrong.Outcome);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_review_over_the_token_budget_goes_to_an_approver_before_spending()
    {
        var (cms, author, model) = await SetupAsync(J("""{ "enabled": true, "spot_check_rate": 0, "token_budget": 1000 }"""));
        var r = await EditBodyAndReviewAsync(cms, author, b => b + "\n\n" + string.Join(" ", Enumerable.Range(0, 400).Select(i => $"Sentence {i} adds words.")));
        Assert.Equal(ReviewOutcome.AwaitingApproval, r.Outcome);
        Assert.Contains("budget", r.Reason);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task Borderline_small_model_scores_are_rechecked_by_the_larger_model_and_reasoning_is_kept_for_fails()
    {
        var (cms, author, model) = await SetupAsync();
        model.Results[ReviewDimension.Brand] = new(82, [new ModelCheck("Tone of voice", false, "Slightly salesy.", Reasoning: "Uses three exclamation marks.")]);
        var r = await EditBodyAndReviewAsync(cms, author, b => string.Join(" ", Enumerable.Range(0, 50).Select(i => $"fresh{i}")) + ".");
        Assert.Equal(ReviewOutcome.Returned, r.Outcome);
        Assert.Contains(model.Requests, q => q.Dimension == ReviewDimension.Brand && q.Tier == ModelTier.Small);
        Assert.Contains(model.Requests, q => q.Dimension == ReviewDimension.Brand && q.Tier == ModelTier.Large);
        var rec = await RecordAsync(cms, r.RunId);
        var tone = rec.Review.Dimensions.Single(d => d.Dimension == "brand").Checks.Single(c => c.Name == "Tone of voice");
        Assert.Equal("Uses three exclamation marks.", tone.Reasoning);
    }

    [Fact]
    public async Task Rules_change_through_propose_dry_run_and_a_second_admins_approval_then_roll_back()
    {
        var (cms, author, _) = await SetupAsync();
        await EditBodyAndReviewAsync(cms, author, b => b + "\n\nThe Team plan costs $12 per author per month.");

        var draft = (await new ProposeReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin,
            new ProposeReviewConfigInput("demo", "rules", Patch: J("""{ "thresholds": { "policy": 95 } }"""), Note: "Stricter policy"), WriteOptions.Default)).Data;
        Assert.Equal("draft", draft.Status);
        var second = await SecondAdminAsync(cms);

        var noDry = await Assert.ThrowsAsync<CmsException>(() => new ApproveReviewConfig(cms.Ctx).ExecuteAsync(second, new ConfigDecisionInput(draft.Id), WriteOptions.Default));
        Assert.Contains("dry", noDry.Message, StringComparison.OrdinalIgnoreCase);

        var dry = (await new DryRunReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new DryRunInput(draft.Id), WriteOptions.Default)).Data;
        var page = Assert.Single(dry.Results);
        Assert.True(page.Changed); // 92 passed at 85, fails at 95
        Assert.Equal("returned", page.Draft);

        var own = await Assert.ThrowsAsync<CmsException>(() => new ApproveReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new ConfigDecisionInput(draft.Id), WriteOptions.Default));
        Assert.Contains("different Admin", own.Message);

        await new ApproveReviewConfig(cms.Ctx).ExecuteAsync(second, new ConfigDecisionInput(draft.Id), WriteOptions.Default);
        Assert.Equal(95, (await new GetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, "demo")).Policy["thresholds"]!["policy"]!.GetValue<int>());
        await Assert.ThrowsAsync<CmsException>(() => new SetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, new SetReviewPolicyInput("demo", J("""{ "thresholds": { "policy": 60 } }""")), WriteOptions.Default));

        var v3 = await ActivateAsync(cms, second, "rules", J("""{ "thresholds": { "policy": 90 } }"""));
        Assert.Equal(90, (await new GetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, "demo")).Policy["thresholds"]!["policy"]!.GetValue<int>());
        var back = await new RollbackReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, "demo", "rules", WriteOptions.Default);
        Assert.Equal(draft.Version, back.Data.Version);
        Assert.Equal(95, (await new GetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, "demo")).Policy["thresholds"]!["policy"]!.GetValue<int>());
        var list = await new ListReviewConfigs(cms.Ctx).ExecuteAsync(cms.Admin, "demo", "rules");
        Assert.Equal("retired", list.Configs.Single(c => c.Id == v3).Status);
    }

    [Fact]
    public async Task Admins_see_every_review_explained_and_can_ask_for_reasoning()
    {
        var (cms, author, model) = await SetupAsync();
        model.Results[ReviewDimension.Policy] = new(60, [new ModelCheck("Claim: Team plan costs $12", false, "No source.")]);
        var r = await EditBodyAndReviewAsync(cms, author, b => b + "\n\nThe Team plan costs $12 per author per month.");
        var rows = await new ListReviews(cms.Ctx).ExecuteAsync(cms.Admin, new ReviewListInput("demo", Outcome: "returned"));
        var row = Assert.Single(rows);
        Assert.Contains("Text edit with a claim", row.ChangeClasses);
        Assert.Equal(["policy"], row.FailedDimensions);
        Assert.Single(await new ListReviews(cms.Ctx).ExecuteAsync(cms.Admin, new ReviewListInput("demo", ChangeClass: "Text edit with a claim")));
        Assert.Empty(await new ListReviews(cms.Ctx).ExecuteAsync(cms.Admin, new ReviewListInput("demo", Dimension: "brand")));

        model.Results[ReviewDimension.Policy] = new(60, [new ModelCheck("Claim: Team plan costs $12", false, "No source.", Reasoning: "The draft states a price; no pricing source was provided.")]);
        var explained = await new ExplainReviewCheck(cms.Ctx).ExecuteAsync(cms.Approver, new ExplainInput(r.RunId, "policy", "Claim: Team plan costs $12"), WriteOptions.Default);
        Assert.Contains("no pricing source", explained.Data.Reasoning);
        var rec = await RecordAsync(cms, r.RunId);
        Assert.Equal("The draft states a price; no pricing source was provided.", rec.Review.Dimensions.Single(d => d.Dimension == "policy").Checks[0].Reasoning);
        Assert.True(rec.Scope["explain_tokens"]!.GetValue<int>() > 0);
        Assert.NotEmpty(rec.Timeline);
    }

    [Fact]
    public async Task Insights_raise_an_alert_when_people_disagree_with_spot_checks()
    {
        var (cms, author, _) = await SetupAsync(J("""{ "enabled": true, "spot_check_rate": 1 }"""));
        for (var i = 0; i < 5; i++)
        {
            var r = await EditBodyAndReviewAsync(cms, author, b => b.Replace("approver", i % 2 == 0 ? "Approver" : "approver"));
            await new RecordSpotCheck(cms.Ctx).ExecuteAsync(cms.Approver, new SpotCheckInput(r.RunId, i < 2 ? "disagree" : "agree", "Missed a tone issue"), WriteOptions.Default);
        }
        var insights = await new GetReviewInsights(cms.Ctx).ExecuteAsync(cms.Admin, "demo");
        Assert.Equal(5, insights.Reviews);
        Assert.Equal(1.0, insights.AiFreeShare);
        Assert.Contains(insights.ByChangeClass, c => c.Key == "Minor text edit");
        var alert = Assert.Single(insights.Alerts);
        Assert.Equal("spot_check_disagreement", alert.Kind);
        await new DismissReviewAlert(cms.Ctx).ExecuteAsync(cms.Admin, "demo", alert.Id, WriteOptions.Default);
        Assert.Empty((await new GetReviewInsights(cms.Ctx).ExecuteAsync(cms.Admin, "demo")).Alerts.Where(a => a.Id == alert.Id));
    }

    [Fact]
    public async Task Deployment_guardrails_bound_what_sites_can_propose_and_config_exports_for_git()
    {
        var (cms, _, _) = await SetupAsync();
        cms.Ctx.Options.ReviewGuardrails = new ReviewGuardrails(MinThreshold: 80, MaxTokenBudget: 20_000, RequireSecondAdmin: false);
        var low = await Assert.ThrowsAsync<CmsException>(() => new ProposeReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin,
            new ProposeReviewConfigInput("demo", "rules", Patch: J("""{ "thresholds": { "brand": 70 } }""")), WriteOptions.Default));
        Assert.Contains("80", low.Fix);
        await Assert.ThrowsAsync<CmsException>(() => new ProposeReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin,
            new ProposeReviewConfigInput("demo", "rules", Patch: J("""{ "token_budget": 50000 }""")), WriteOptions.Default));

        // A single-Admin deployment may let the proposer approve; it is flagged for audit.
        var draft = (await new ProposeReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new ProposeReviewConfigInput("demo", "rules", Patch: J("""{ "minor_edit_words": 12 }""")), WriteOptions.Default)).Data;
        await new DryRunReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new DryRunInput(draft.Id), WriteOptions.Default);
        await new ApproveReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new ConfigDecisionInput(draft.Id), WriteOptions.Default);

        var export = await new ExportReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, "demo");
        Assert.Equal(12, export.Rules["minor_edit_words"]!.GetValue<int>());
        Assert.Equal(1, export.Versions["rules"]!.GetValue<int>());
        Assert.False(export.Guardrails["require_second_admin"]!.GetValue<bool>());
    }

    private static async Task<CallerContext> SecondAdminAsync(TestCms cms)
    {
        const string email = "admin2@demo.local";
        await new ManageUsers(cms.Ctx).InviteAsync(cms.Admin, email, "Second admin", WriteOptions.Default);
        var admins = (await new ManageGroups(cms.Ctx).ListAsync(cms.Admin, "demo")).Single(g => g.Roles.Contains(Role.Admin));
        await new ManageGroups(cms.Ctx).UpdateAsync(cms.Admin, admins.Id, [email], null, null, WriteOptions.Default);
        return await cms.CallerAsync(email);
    }

    /// <summary>Proposes (as the main Admin), dry-runs and approves (as the second) a config. Returns its id.</summary>
    private static async Task<string> ActivateAsync(TestCms cms, CallerContext second, string kind, JsonObject patch)
    {
        var draft = (await new ProposeReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new ProposeReviewConfigInput("demo", kind, Patch: patch), WriteOptions.Default)).Data;
        await new DryRunReviewConfig(cms.Ctx).ExecuteAsync(cms.Admin, new DryRunInput(draft.Id), WriteOptions.Default);
        await new ApproveReviewConfig(cms.Ctx).ExecuteAsync(second, new ConfigDecisionInput(draft.Id), WriteOptions.Default);
        return draft.Id;
    }
}

public class ReviewPickupTests
{
    [Fact]
    public async Task A_submitted_content_item_is_picked_up_and_reviewed()
    {
        var cms = await CreateAsync();
        var model = new FakeReviewModel();
        cms.Ctx.ReviewModel = model;
        await new SetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, new SetReviewPolicyInput("demo", J("""{ "enabled": true, "spot_check_rate": 0 }""")), WriteOptions.Default);
        var author = await cms.NewAuthorAsync("w2@demo.local");
        var item = await new CreateItem(cms.Ctx).ExecuteAsync(author, new CreateItemInput("demo", "Testimonial", "Acme quote",
            J("""{ "quote": "LiteCMS cut our publishing time in half.", "author": "Ana" }"""),
            Brief: J("""{ "purpose": "Social proof", "key_points": ["Faster publishing"] }""")), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(author, new SubmitInput(item.Data.Item.Id), WriteOptions.Default);
        var r = Assert.Single(await new AgentReviewer(cms.Ctx).RunPendingAsync());
        Assert.NotEqual(ReviewOutcome.Pending, r.Outcome);
        var rec = await new GetReviewRecord(cms.Ctx).ExecuteAsync(cms.Admin, r.RunId);
        Assert.NotNull(rec.Scope["summary"]);
    }

    [Fact]
    public async Task An_unscored_draft_can_be_sent_back_through_review_once_the_key_works()
    {
        var cms = await CreateAsync();
        cms.Ctx.ReviewModel = new UnavailableReviewModel();
        await new SetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, new SetReviewPolicyInput("demo", J("""{ "enabled": true, "spot_check_rate": 0 }""")), WriteOptions.Default);
        var author = await cms.NewAuthorAsync("w3@demo.local");
        await new UpdateDraft(cms.Ctx).ExecuteAsync(author, new UpdateDraftInput("/", Description: "The Team plan costs $12 per author.", Site: "demo"), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(author, new SubmitInput("/", Site: "demo"), WriteOptions.Default);
        Assert.Equal(ReviewOutcome.AwaitingApproval, Assert.Single(await new AgentReviewer(cms.Ctx).RunPendingAsync()).Outcome);

        // Still no key: refused with the fix.
        var noKey = await Assert.ThrowsAsync<CmsException>(() => new RerunReview(cms.Ctx).ExecuteAsync(author, "/", WriteOptions.Default, "demo"));
        Assert.Contains("LITECMS_REVIEW_API_KEY", noKey.Fix);

        cms.Ctx.ReviewModel = new FakeReviewModel();
        await new RerunReview(cms.Ctx).ExecuteAsync(author, "/", WriteOptions.Default, "demo");
        Assert.Equal(ReviewOutcome.AutoApproved, Assert.Single(await new AgentReviewer(cms.Ctx).RunPendingAsync()).Outcome);
        // A scored version can't be re-run.
        await Assert.ThrowsAsync<CmsException>(() => new RerunReview(cms.Ctx).ExecuteAsync(author, "/", WriteOptions.Default, "demo"));
    }

    [Fact]
    public void General_knowledge_may_pass_without_a_source_but_organisation_claims_never_do()
    {
        var m = new ReviewMaterial("draft", new ContentBrief(), null, [], "page");
        var lenient = ReviewPrompts.Policy(m).System;
        Assert.Contains("General knowledge", lenient);
        Assert.Contains("Never use this for claims", lenient);
        var strict = ReviewPrompts.Policy(m with { GeneralKnowledge = false }).System;
        Assert.DoesNotContain("General knowledge", strict);
        Assert.False(ReviewPolicy.FromSettings("""{ "review": { "general_knowledge": false } }""", true).GeneralKnowledge);
        Assert.True(ReviewPolicy.FromSettings("""{ "review": { } }""", true).GeneralKnowledge);
    }

    [Fact]
    public async Task get_review_says_when_no_worker_has_picked_a_draft_up()
    {
        var cms = await CreateAsync();
        cms.Ctx.ReviewModel = new FakeReviewModel();
        await new SetReviewPolicy(cms.Ctx).ExecuteAsync(cms.Admin, new SetReviewPolicyInput("demo", J("""{ "enabled": true }""")), WriteOptions.Default);
        await new UpdateDraft(cms.Ctx).ExecuteAsync(cms.Admin, new UpdateDraftInput("/", Description: "Waiting.", Site: "demo"), WriteOptions.Default);
        await new SubmitForApproval(cms.Ctx).ExecuteAsync(cms.Admin, new SubmitInput("/", Site: "demo"), WriteOptions.Default);
        Assert.Contains("Check again", (await new GetReview(cms.Ctx).ExecuteAsync(cms.Admin, "/", "demo")).NextStep);
        cms.Clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Contains("worker isn't running", (await new GetReview(cms.Ctx).ExecuteAsync(cms.Admin, "/", "demo")).NextStep);
    }
}
