using System.Reflection;
using Xunit;

namespace LiteCMS.Architecture.Tests;

/// <summary>Enforces the dependency rules from the design doc on compiled assemblies.</summary>
public class DependencyRules
{
    private static readonly string[] All =
    [
        "LiteCMS.Core", "LiteCMS.Contracts", "LiteCMS.Repository", "LiteCMS.Schema", "LiteCMS.Workflow", "LiteCMS.Identity",
        "LiteCMS.Search.Core", "LiteCMS.Publishing", "LiteCMS.Services", "LiteCMS.Repository.PostgreSql", "LiteCMS.Search.Db",
        "LiteCMS.Publishing.FileSystem",
    ];

    private static HashSet<string> RefsOf(string assembly) =>
        Assembly.Load(assembly).GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("LiteCMS.")).ToHashSet();

    [Fact]
    public void Core_depends_on_nothing() => Assert.Empty(RefsOf("LiteCMS.Core"));

    [Theory]
    [InlineData("LiteCMS.Repository")]
    [InlineData("LiteCMS.Schema")]
    [InlineData("LiteCMS.Workflow")]
    [InlineData("LiteCMS.Identity")]
    [InlineData("LiteCMS.Search.Core")]
    public void Inner_libraries_depend_only_on_core(string assembly) =>
        Assert.True(RefsOf(assembly).IsSubsetOf(["LiteCMS.Core"]), $"{assembly} → {string.Join(", ", RefsOf(assembly))}");

    [Theory]
    [InlineData("LiteCMS.Services")]
    [InlineData("LiteCMS.Publishing")]
    public void Services_and_publishing_never_reference_implementations(string assembly)
    {
        var refs = RefsOf(assembly);
        Assert.DoesNotContain("LiteCMS.Repository.PostgreSql", refs);
        Assert.DoesNotContain("LiteCMS.Search.Db", refs);
        Assert.DoesNotContain("LiteCMS.Publishing.FileSystem", refs);
    }

    [Fact]
    public void No_library_references_a_database_driver_or_mcp_sdk()
    {
        foreach (var a in All)
        {
            var refs = Assembly.Load(a).GetReferencedAssemblies().Select(r => r.Name!).ToList();
            Assert.DoesNotContain(refs, r => r.StartsWith("Npgsql") || r.StartsWith("ModelContextProtocol"));
        }
    }

    [Fact]
    public void Search_vector_depends_only_on_core_and_search_core()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "LiteCMS.Search.Vector.dll");
        if (!File.Exists(path)) return; // not referenced by this test build
        var refs = Assembly.LoadFrom(path).GetReferencedAssemblies().Select(a => a.Name!).Where(n => n.StartsWith("LiteCMS.")).ToHashSet();
        Assert.True(refs.IsSubsetOf(["LiteCMS.Core", "LiteCMS.Search.Core"]), string.Join(", ", refs));
    }

    [Fact]
    public void AI_provider_stays_outside_the_libraries()
    {
        // The review model is chosen by hosts; no library may depend on a provider implementation.
        foreach (var a in All) Assert.DoesNotContain("LiteCMS.AI", RefsOf(a));
        var path = Path.Combine(AppContext.BaseDirectory, "LiteCMS.AI.dll");
        if (!File.Exists(path)) return;
        var refs = Assembly.LoadFrom(path).GetReferencedAssemblies().Select(a => a.Name!).ToList();
        Assert.DoesNotContain(refs, r => r.StartsWith("Npgsql") || r.StartsWith("ModelContextProtocol") || r == "LiteCMS.Repository.PostgreSql");
    }

    [Fact]
    public void Workflow_and_identity_never_call_services()
    {
        Assert.DoesNotContain("LiteCMS.Services", RefsOf("LiteCMS.Workflow"));
        Assert.DoesNotContain("LiteCMS.Services", RefsOf("LiteCMS.Identity"));
    }
}
