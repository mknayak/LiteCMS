using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;
using LiteCMS.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace LiteCMS.MCP;

/// <summary>Which profile a tool class belongs to. Shared tools are listed for every signed-in role.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class ToolProfileAttribute(params Role[] roles) : Attribute
{
    public IReadOnlyList<Role> Roles { get; } = roles;
}

/// <summary>Maps tool names to the roles that see them. Built once from the tool classes.</summary>
public static class ToolCatalog
{
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<Role>> RolesByTool = Build();

    private static Dictionary<string, IReadOnlyList<Role>> Build()
    {
        var map = new Dictionary<string, IReadOnlyList<Role>>();
        foreach (var type in typeof(ToolCatalog).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            var roles = type.GetCustomAttribute<ToolProfileAttribute>()?.Roles ?? [];
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                if (m.GetCustomAttribute<McpServerToolAttribute>()?.Name is string name) map[name] = roles;
        }
        return map;
    }

    /// <summary>A caller sees a tool if any of their roles (on any site) is in the tool's profile; empty profile = everyone.</summary>
    public static bool Visible(string toolName, IReadOnlySet<Role> roles) =>
        !RolesByTool.TryGetValue(toolName, out var need) || need.Count == 0 || need.Any(roles.Contains);
}

/// <summary>
/// Base for tool classes: thin by convention — check input, call one use case, format the reply.
/// Authorisation is enforced again inside every use case; hiding tools is for convenience, not security.
/// </summary>
public abstract class ToolBase(IHttpContextAccessor http, IStore store)
{
    public const string CallerKey = "litecms.caller";

    protected CallerContext Caller =>
        http.HttpContext?.Items[CallerKey] as CallerContext ?? throw new McpException("Not signed in.");

    protected static WriteOptions Opts(bool dryRun, string? idempotencyKey) => new(dryRun, idempotencyKey);

    protected async Task<string> Read<T>(Func<CallerContext, Task<T>> run)
    {
        try { return Serialize(await run(Caller)); }
        catch (CmsException ex) { throw Error(ex); }
    }

    /// <summary>Runs a write with idempotency: the same key from the same user returns the first response.</summary>
    protected async Task<string> Write<T>(string action, bool dryRun, string? idempotencyKey, Func<CallerContext, WriteOptions, Task<T>> run)
    {
        var caller = Caller;
        if (!dryRun && !string.IsNullOrWhiteSpace(idempotencyKey))
        {
            await using var s = await store.OpenAsync();
            if (await s.Idempotency.GetAsync(caller.UserId, idempotencyKey) is string cached) return cached;
        }
        try
        {
            var json = Serialize(await run(caller, Opts(dryRun, idempotencyKey)));
            if (!dryRun && !string.IsNullOrWhiteSpace(idempotencyKey))
            {
                await using var s = await store.OpenAsync();
                await s.Idempotency.SaveAsync(caller.UserId, idempotencyKey, action, json);
                await s.CommitAsync();
            }
            return json;
        }
        catch (CmsException ex) { throw Error(ex); }
    }

    protected static JsonObject? Obj(JsonElement? e) =>
        e is null || e.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? null
        : JsonNode.Parse(e.Value.GetRawText()) as JsonObject ?? throw new McpException("Expected a JSON object.");

    protected static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json.Options);

    /// <summary>Errors say how to fix the problem; McpException text reaches the client verbatim.</summary>
    private static McpException Error(CmsException ex)
    {
        var msg = $"{ex.Code}: {ex.Message}";
        if (ex.Fix is not null) msg += $"\nFix: {ex.Fix}";
        if (ex.Details.Count > 0) msg += "\n- " + string.Join("\n- ", ex.Details);
        return new McpException(msg);
    }
}
