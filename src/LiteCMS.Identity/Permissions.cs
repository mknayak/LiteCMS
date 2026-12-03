using System.Security.Cryptography;
using System.Text;
using LiteCMS.Core;

namespace LiteCMS.Identity;

public enum Permission
{
    ReadPublished,
    ReadDrafts,
    EditContent,
    SubmitForApproval,
    Approve,
    Publish,
    EmergencyPublishActions,
    ManageSchemas,
    RequestSchema,
    ManageComponents,
    CreateSections,
    ManageIdentity,
    ManageSites,
    ViewAudit,
}

/// <summary>The permission matrix from the design: role → permissions, granted per site through groups.</summary>
public static class RolePermissions
{
    private static readonly Dictionary<Role, HashSet<Permission>> Matrix = new()
    {
        [Role.Visitor] = [Permission.ReadPublished],
        [Role.Author] = [Permission.ReadPublished, Permission.ReadDrafts, Permission.EditContent, Permission.SubmitForApproval,
                         Permission.RequestSchema, Permission.ViewAudit],
        [Role.Approver] = [Permission.ReadPublished, Permission.ReadDrafts, Permission.Approve, Permission.Publish, Permission.ViewAudit],
        [Role.Developer] = [Permission.ReadPublished, Permission.ReadDrafts, Permission.ManageSchemas, Permission.ManageComponents,
                            Permission.ViewAudit],
        [Role.Admin] = [Permission.ReadPublished, Permission.ReadDrafts, Permission.EmergencyPublishActions, Permission.CreateSections,
                        Permission.ManageIdentity, Permission.ManageSites, Permission.ViewAudit],
    };

    public static bool Grants(Role role, Permission p) => Matrix[role].Contains(p);
}

/// <summary>
/// Who is calling: a signed-in human, optionally through an agent (MCP client name).
/// The AI acts on behalf of this human and never has more rights.
/// </summary>
public sealed class CallerContext
{
    public required string UserId { get; init; }
    public string Email { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>MCP client / agent name, recorded in the audit log.</summary>
    public string? Agent { get; init; }
    /// <summary>Roles that apply to every site (from global groups).</summary>
    public IReadOnlySet<Role> GlobalRoles { get; init; } = new HashSet<Role>();
    /// <summary>site id → roles.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<Role>> SiteRoles { get; init; } = new Dictionary<string, IReadOnlySet<Role>>();
    /// <summary>If the credential is restricted to one site.</summary>
    public string? RestrictedToSiteId { get; init; }
    /// <summary>How this caller signed in: oauth:passkey, oauth:email+totp, oauth:sso:entra, api_key:personal, api_key:service, system.</summary>
    public string AuthMethod { get; init; } = "unknown";
    /// <summary>Last passkey or TOTP check of the underlying sign-in session.</summary>
    public DateTimeOffset? StepUpAt { get; init; }
    /// <summary>Internal callers (bootstrap, scheduler, tests) and dev personal keys when configured.</summary>
    public bool StepUpExempt { get; init; }
    /// <summary>Service keys are for CI, the Worker and the delivery API: no admin or step-up actions.</summary>
    public bool IsServiceKey { get; init; }

    public IReadOnlySet<Role> RolesFor(string siteId)
    {
        if (RestrictedToSiteId is not null && RestrictedToSiteId != siteId) return new HashSet<Role>();
        var set = new HashSet<Role>(GlobalRoles);
        if (SiteRoles.TryGetValue(siteId, out var r)) set.UnionWith(r);
        return set;
    }

    /// <summary>All roles across sites (used to pick which MCP tools to list).</summary>
    public IReadOnlySet<Role> AllRoles()
    {
        var set = new HashSet<Role>(GlobalRoles);
        foreach (var r in SiteRoles.Values) set.UnionWith(r);
        return set;
    }

    public bool Has(string siteId, Permission p) => RolesFor(siteId).Any(r => RolePermissions.Grants(r, p));
    public bool HasGlobal(Permission p) => RestrictedToSiteId is null && GlobalRoles.Any(r => RolePermissions.Grants(r, p));

    public void Require(string siteId, Permission p)
    {
        if (!Has(siteId, p))
            throw CmsException.Forbidden(
                $"You don't have permission to {Describe(p)} on this site.",
                "Ask a site Admin to add you to a group with the right role.");
    }

    public void RequireGlobal(Permission p)
    {
        if (!HasGlobal(p))
            throw CmsException.Forbidden($"You don't have permission to {Describe(p)}.", "This needs a global Admin.");
    }

    /// <summary>
    /// Publish, rollback, emergency and admin actions need a passkey or TOTP check within <paramref name="window"/>.
    /// Service keys may never do them.
    /// </summary>
    public void RequireStepUp(DateTimeOffset now, TimeSpan window, string stepUpUrl, string action)
    {
        if (IsServiceKey) throw CmsException.Forbidden($"Service keys can't {action}.", "Sign in as a person to do this.");
        if (StepUpExempt) return;
        if (StepUpAt is { } at && now - at <= window) return;
        throw new CmsException(ErrorCode.StepUpRequired, $"To {action}, confirm it's you (passkey or authenticator code).",
            $"Open {stepUpUrl} in your browser, verify, then try again. The check lasts {window.TotalMinutes:0} minutes.");
    }

    /// <summary>Sites the caller holds any role on (the search scope).</summary>
    public IReadOnlyList<string> SiteIds(IEnumerable<string> allSiteIds) =>
        GlobalRoles.Count > 0 && RestrictedToSiteId is null
            ? allSiteIds.ToList()
            : SiteRoles.Keys.Where(s => RestrictedToSiteId is null || s == RestrictedToSiteId).ToList();

    private static string Describe(Permission p) => p switch
    {
        Permission.ReadDrafts => "read drafts",
        Permission.EditContent => "create or edit content",
        Permission.SubmitForApproval => "submit for approval",
        Permission.Approve => "approve or reject",
        Permission.Publish => "publish, unpublish or roll back",
        Permission.EmergencyPublishActions => "take emergency publish actions",
        Permission.ManageSchemas => "change schemas",
        Permission.RequestSchema => "request schemas",
        Permission.ManageComponents => "manage components and zones",
        Permission.CreateSections => "create sections",
        Permission.ManageIdentity => "manage users, groups and keys",
        Permission.ManageSites => "manage sites",
        Permission.ViewAudit => "view the audit log",
        _ => "read published content",
    };
}

/// <summary>Personal and service API keys: lcms_{prefix}_{secret}. Only a SHA-256 hash of the secret is stored.</summary>
public static class ApiKeyTokens
{
    public static (string Token, string Prefix, string SecretHash) Generate()
    {
        var prefix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var secret = Base64Url(RandomNumberGenerator.GetBytes(24));
        return ($"lcms_{prefix}_{secret}", prefix, Hash(secret));
    }

    public static bool TryParse(string token, out string prefix, out string secret)
    {
        prefix = secret = "";
        var parts = token.Split('_', 3);
        if (parts.Length != 3 || parts[0] != "lcms" || parts[1].Length != 12) return false;
        prefix = parts[1];
        secret = parts[2];
        return secret.Length > 0;
    }

    public static bool Verify(string secret, string storedHash) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Hash(secret)), Encoding.ASCII.GetBytes(storedHash));

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

public static class CallerFactory
{
    /// <summary>A trusted internal caller (bootstrap, scheduler, tests): no step-up needed.</summary>
    public static CallerContext System(User user, IEnumerable<Group> groups, string? agent) =>
        Build(user, groups, agent, null, authMethod: "system", stepUpExempt: true);

    /// <summary>Builds a caller from a user and their groups.</summary>
    public static CallerContext Build(User user, IEnumerable<Group> groups, string? agent, string? restrictedToSiteId = null,
        string authMethod = "unknown", DateTimeOffset? stepUpAt = null, bool stepUpExempt = false, bool isServiceKey = false,
        Func<string, bool>? siteAllowed = null)
    {
        var global = new HashSet<Role>();
        var perSite = new Dictionary<string, HashSet<Role>>();
        foreach (var g in groups)
        {
            if (g.SiteId is null) global.UnionWith(g.Roles);
            else if (siteAllowed is not null && !siteAllowed(g.SiteId)) continue; // site sign-in policy not met
            else
            {
                if (!perSite.TryGetValue(g.SiteId, out var set)) perSite[g.SiteId] = set = [];
                set.UnionWith(g.Roles);
            }
        }
        return new CallerContext
        {
            UserId = user.Id, Email = user.Email, Name = user.Name, Agent = agent,
            GlobalRoles = global,
            SiteRoles = perSite.ToDictionary(k => k.Key, v => (IReadOnlySet<Role>)v.Value),
            RestrictedToSiteId = restrictedToSiteId,
            AuthMethod = authMethod, StepUpAt = stepUpAt, StepUpExempt = stepUpExempt, IsServiceKey = isServiceKey,
        };
    }
}
