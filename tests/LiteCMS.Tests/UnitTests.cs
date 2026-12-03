using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Schema;
using LiteCMS.Search;
using LiteCMS.Services;
using LiteCMS.Workflow;
using Xunit;
using static LiteCMS.Tests.Support.TestCms;

namespace LiteCMS.Tests;

public class PathsTests
{
    [Fact]
    public void Urls_map_to_tree_paths_and_back()
    {
        Assert.Equal("/web/index", Paths.UrlToTreePath("/"));
        Assert.Equal("/web/products/cloud-x", Paths.UrlToTreePath("/Products/Cloud-X/?utm=1"));
        Assert.Equal("/", Paths.TreePathToUrl("/web/index"));
        Assert.Equal("/products/cloud-x", Paths.TreePathToUrl("/web/products/cloud-x"));
        Assert.Null(Paths.TreePathToUrl("/data/testimonial/acme"));
    }

    [Fact]
    public void Invalid_segments_are_explained_with_a_suggestion()
    {
        var problems = Paths.ValidateUrl("/about us");
        Assert.Single(problems);
        Assert.Contains("about-us", problems[0]);
        Assert.Empty(Paths.ValidateUrl("/products/cloud-x"));
        Assert.Equal("cafe-creme", Paths.Slugify("Café Crème!"));
    }
}

public class SchemaTests
{
    private static readonly SchemaDocument Page = SchemaDocument.Parse(StarterSchemas.All.Single(s => s.Key == "LandingPage").Json);
    private static readonly SchemaDocument Hero = SchemaDocument.Parse(StarterSchemas.All.Single(s => s.Key == "Hero").Json);

    [Fact]
    public void Lint_reports_every_problem()
    {
        var problems = SchemaDocument.Lint(J("""{ "type": "object", "required": ["x"], "properties": { "a": { "type": "strng" }, "list": { "type": "array" } } }"""));
        Assert.Contains(problems, p => p.Contains("unknown type 'strng'"));
        Assert.Contains(problems, p => p.Contains("arrays need an 'items'"));
        Assert.Contains(problems, p => p.Contains("'x' is not a declared property"));
    }

    [Fact]
    public void Validator_checks_required_lengths_refs_and_unknown_fields()
    {
        var errors = ContentValidator.Validate(Hero, J("""{ "subtitle": 5, "image": { "url": "x" }, "extra": true }"""));
        Assert.Contains(errors, e => e.Path == "$.title" && e.Message.Contains("required"));
        Assert.Contains(errors, e => e.Path == "$.subtitle" && e.Message.Contains("string"));
        Assert.Contains(errors, e => e.Path == "$.image" && e.Message.Contains("reference"));
        Assert.Contains(errors, e => e.Path == "$.extra");
        Assert.Empty(ContentValidator.Validate(Hero, J("""{ "title": "Hi", "image": { "ref": "itm_1" } }""")));
    }

    [Fact]
    public void Zones_enforce_allow_lists_max_and_block_shape()
    {
        var errors = ContentValidator.ValidateZones(Page, J("""
            { "zones": {
                "hero": [ { "id": "a", "type": "Hero", "inline": {} }, { "id": "b", "type": "Hero", "inline": {} } ],
                "main": [ { "id": "a", "type": "Promo", "inline": {} }, { "id": "c", "type": "RichText" } ],
                "footer": [] } }
            """));
        Assert.Contains(errors, e => e.Path == "$.zones.hero" && e.Message.Contains("at most 1"));
        Assert.Contains(errors, e => e.Message.Contains("'Promo' is not allowed in zone 'main'"));
        Assert.Contains(errors, e => e.Message.Contains("used twice"));
        Assert.Contains(errors, e => e.Path == "$.zones.main[1]" && e.Message.Contains("exactly one of"));
        Assert.Contains(errors, e => e.Message.Contains("zone 'footer' is not declared"));
    }

    [Fact]
    public void References_are_extracted_with_paths_and_block_kind()
    {
        var refs = ReferenceExtractor.Extract(J("""
            { "zones": { "main": [ { "id": "b1", "type": "Carousel", "ref": "itm_car" },
                                   { "id": "b2", "type": "Hero", "inline": { "image": { "ref": "itm_img", "pinned_version": "ver_9" } } } ] } }
            """));
        Assert.Equal(2, refs.Count);
        var block = refs.Single(r => r.ToItemId == "itm_car");
        Assert.True(block.IsBlock);
        Assert.Equal("/zones/main/0", block.JsonPath);
        var img = refs.Single(r => r.ToItemId == "itm_img");
        Assert.False(img.IsBlock);
        Assert.Equal("ver_9", img.PinnedVersionId);
        Assert.Equal("/zones/main/1/inline/image", img.JsonPath);
    }
}

public class WorkflowTests
{
    [Fact]
    public void State_machine_allows_only_designed_transitions()
    {
        Assert.Equal(VersionState.PendingApproval, VersionWorkflow.Next(VersionState.Draft, WorkflowAction.Submit));
        Assert.Equal(VersionState.Draft, VersionWorkflow.Next(VersionState.PendingApproval, WorkflowAction.Reject));
        Assert.Equal(VersionState.Published, VersionWorkflow.Next(VersionState.Archived, WorkflowAction.Rollback));
        var ex = Assert.Throws<CmsException>(() => VersionWorkflow.Next(VersionState.Draft, WorkflowAction.Publish));
        Assert.Contains("submit", ex.Fix);
    }

    [Fact]
    public void Nobody_approves_their_own_change()
    {
        var v = new ItemVersion { CreatedBy = "usr_a", SubmittedBy = "usr_a" };
        Assert.Throws<CmsException>(() => ApprovalRules.EnsureCanApprove(v, "usr_a"));
        ApprovalRules.EnsureCanApprove(v, "usr_b");
    }
}

public class CoreTests
{
    [Fact]
    public void Canonical_json_hash_ignores_key_order()
    {
        Assert.Equal(Json.Hash(J("""{ "a": 1, "b": { "y": 2, "x": [1, 2] } }""")), Json.Hash(J("""{ "b": { "x": [1, 2], "y": 2 }, "a": 1 }""")));
        Assert.NotEqual(Json.Hash(J("""{ "a": 1 }""")), Json.Hash(J("""{ "a": 2 }""")));
    }

    [Fact]
    public void Diff_is_field_level()
    {
        var diff = JsonDiff.Compute(J("""{ "title": "A", "tags": ["x"], "old": 1 }"""), J("""{ "title": "B", "tags": ["x", "y"], "new": 2 }"""));
        Assert.Contains(diff, d => d.Path == "/title" && d.Op == "replace");
        Assert.Contains(diff, d => d.Path == "/tags/1" && d.Op == "add");
        Assert.Contains(diff, d => d.Path == "/old" && d.Op == "remove");
        Assert.Contains(diff, d => d.Path == "/new" && d.Op == "add");
    }

    [Fact]
    public void Api_keys_round_trip_and_only_hash_is_kept()
    {
        var (token, prefix, hash) = ApiKeyTokens.Generate();
        Assert.True(ApiKeyTokens.TryParse(token, out var p, out var secret));
        Assert.Equal(prefix, p);
        Assert.True(ApiKeyTokens.Verify(secret, hash));
        Assert.False(ApiKeyTokens.Verify(secret + "x", hash));
        Assert.DoesNotContain(secret, hash);
    }

    [Fact]
    public void Preview_links_are_signed_and_expire()
    {
        var signer = new PreviewSigner(new CmsOptions { PreviewSigningKey = "k", AuthoringBaseUrl = "https://cms.test" });
        var now = DateTimeOffset.UtcNow;
        var url = new Uri(signer.UrlFor("ver_1", now));
        var q = System.Web.HttpUtility.ParseQueryString(url.Query);
        var exp = long.Parse(q["exp"]!);
        Assert.True(signer.Verify("ver_1", exp, q["sig"]!, now));
        Assert.False(signer.Verify("ver_2", exp, q["sig"]!, now));
        Assert.False(signer.Verify("ver_1", exp, q["sig"]!, now.AddMinutes(31)));
    }
}

public class RenderingTests
{
    [Fact]
    public void Markdown_escapes_html_and_unsafe_links()
    {
        var html = HtmlRenderer.Markdown("## Title\n\n<script>alert(1)</script> **bold** [x](javascript:alert(1)) [ok](/about)\n\n- one\n- two");
        Assert.Contains("<h2>Title</h2>", html);
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.Contains("href=\"#\"", html);
        Assert.Contains("href=\"/about\"", html);
        Assert.Contains("<ul><li>one</li><li>two</li></ul>", html);
    }

    [Fact]
    public void Chunker_uses_x_search_marks_and_one_chunk_per_block()
    {
        var page = J(StarterSchemas.All.Single(s => s.Key == "LandingPage").Json);
        var components = StarterSchemas.All.Where(s => s.Kind == "component").ToDictionary(s => s.Key, s => J(s.Json));
        var chunks = Chunker.Build("About us", J("""
            { "audience": "enterprise", "zones": { "hero": [ { "id": "b1", "type": "Hero", "inline": { "title": "Our Singapore office", "subtitle": "We moved downtown." } } ],
              "main": [ { "id": "b2", "type": "RichText", "inline": { "body": "## Story\nLong text about the team." } }, { "id": "b3", "type": "Testimonial", "ref": "itm_x" } ] } }
            """), page, components, "About us", "Who we are");
        Assert.Equal(3, chunks.Count); // page + two inline blocks; the shared block is indexed on its own item
        var hero = chunks.Single(c => c.JsonPath == "$.zones.hero[0]");
        Assert.StartsWith("About us › hero › Hero › Our Singapore office", hero.Title);
        Assert.Equal("enterprise", chunks.Single(c => c.JsonPath == "$").Facets["audience"]!.ToString());
        Assert.DoesNotContain("##", chunks.Single(c => c.JsonPath == "$.zones.main[0]").Body);
    }
}
