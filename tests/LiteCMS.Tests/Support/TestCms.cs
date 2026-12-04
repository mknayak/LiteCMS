using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Contracts;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Services;
using LiteCMS.Services.Admin;

namespace LiteCMS.Tests.Support;

/// <summary>A complete LiteCMS over in-memory adapters, seeded with the demo site.</summary>
public sealed class TestCms
{
    public InMemoryStore Store { get; } = new();
    public InMemorySearch Search { get; } = new();
    public MemoryPublishTarget Target { get; } = new();
    public TestClock Clock { get; } = new();
    public PublishCompiler Compiler { get; }
    public PublishingOptions PublishOptions { get; } = new() { PublicBaseUrl = "https://demo.test" };
    public CmsContext Ctx { get; }
    public CallerContext Admin { get; private set; } = null!;
    public CallerContext Approver { get; private set; } = null!;
    public string AdminToken { get; private set; } = "";

    private TestCms(bool reviewByDefault)
    {
        Compiler = new PublishCompiler(Store, Target, Clock, PublishOptions);
        Ctx = new CmsContext(Store, Clock, Compiler, Search, Search, new CmsOptions
        {
            AuthoringBaseUrl = "https://cms.test", PreviewSigningKey = "test-key", AllowPersonalApiKeys = true, ReviewEnabledByDefault = reviewByDefault,
        });
    }

    public static async Task<TestCms> CreateAsync(bool seedDemo = true, bool reviewByDefault = false)
    {
        var cms = new TestCms(reviewByDefault);
        var result = await new Bootstrap(cms.Ctx).RunAsync("admin@demo.local", "Admin", seedDemo);
        cms.AdminToken = result.AdminToken!;
        cms.Admin = await cms.CallerAsync("admin@demo.local");
        if (seedDemo) cms.Approver = await cms.CallerAsync("approver@demo.local");
        await cms.IndexAsync();
        return cms;
    }

    public async Task<CallerContext> CallerAsync(string email)
    {
        await using var s = await Store.OpenAsync();
        var user = await s.Identity.GetUserByEmailAsync(email) ?? throw new InvalidOperationException(email);
        return CallerFactory.System(user, await s.Identity.ListGroupsForUserAsync(user.Id), "test");
    }

    /// <summary>Creates a user who is only an Author on the demo site.</summary>
    public async Task<CallerContext> NewAuthorAsync(string email)
    {
        await new ManageUsers(Ctx).InviteAsync(Admin, email, email, WriteOptions.Default);
        var groups = await new ManageGroups(Ctx).ListAsync(Admin, "demo");
        var authors = groups.Single(g => g.Roles.Contains(Role.Author));
        await new ManageGroups(Ctx).UpdateAsync(Admin, authors.Id, [email], null, null, WriteOptions.Default);
        return await CallerAsync(email);
    }

    public Task<int> IndexAsync() => new OutboxProcessor(Store, Search).ProcessBatchAsync(1000);

    public async Task<Manifest> ManifestAsync(string site = "demo") =>
        await Compiler.ReadLiveManifestAsync(site, CancellationToken.None) ?? throw new InvalidOperationException("site not published");

    public async Task<JsonObject> LivePageAsync(string url, string site = "demo")
    {
        var m = await ManifestAsync(site);
        var entry = m.Routes["en"][url];
        return JsonNode.Parse(Target.Text(Keys.Object(site, entry.Hash)))!.AsObject();
    }

    public static JsonObject J(string json) => JsonNode.Parse(json)!.AsObject();
}
