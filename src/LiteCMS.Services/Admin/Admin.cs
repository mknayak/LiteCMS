using System.Text.Json.Nodes;
using Regex = System.Text.RegularExpressions.Regex;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Repository;

namespace LiteCMS.Services.Admin;

public sealed record SiteInput(string Key, string? Name = null, string[]? Domains = null, string[]? Locales = null, string? DefaultLocale = null, JsonObject? Settings = null);
public sealed record SiteResult(Site Site, IReadOnlyList<Group> Groups);

/// <summary>manage_site: creates a site (with /web and /data roots and default groups) or updates it.</summary>
public sealed class ManageSite(CmsContext ctx)
{
    public async Task<WriteResult<SiteResult>> CreateAsync(CallerContext caller, SiteInput input, WriteOptions opts, CancellationToken ct = default)
    {
        caller.RequireGlobal(Permission.ManageSites);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_site");
        if (!Regex.IsMatch(input.Key, "^[a-z0-9][a-z0-9-]{1,40}$")) throw CmsException.Invalid($"Site key '{input.Key}' is not valid.", "Use lower-case letters, digits and hyphens.");
        await using var s = await ctx.Store.OpenAsync(ct);
        if (await s.Sites.GetByKeyAsync(input.Key, ct) is not null) throw CmsException.Conflict($"Site '{input.Key}' already exists.");
        var now = ctx.Clock.UtcNow;
        var locales = input.Locales is { Length: > 0 } l ? l : ["en"];
        var site = new Site
        {
            Key = input.Key, Name = input.Name ?? input.Key, Domains = input.Domains ?? [], Locales = locales,
            DefaultLocale = input.DefaultLocale ?? locales[0], Settings = (input.Settings ?? new JsonObject()).ToJsonString(), CreatedAt = now,
        };
        await s.Sites.AddAsync(site, ct);
        var web = new Item { SiteId = site.Id, Kind = ItemKind.Folder, Slug = "web", Path = Paths.WebRoot, Name = "Web", CreatedBy = caller.UserId, CreatedAt = now };
        var data = new Item { SiteId = site.Id, Kind = ItemKind.Folder, Slug = "data", Path = Paths.DataRoot, Name = "Data", CreatedBy = caller.UserId, CreatedAt = now };
        await s.Items.AddAsync(web, ct);
        await s.Items.AddAsync(data, ct);
        await Channels.ChannelStore.EnsureWebAsync(s, site, now, ct);
        var groups = new List<Group>();
        foreach (var (role, label) in new[] { (Role.Author, "Authors"), (Role.Approver, "Approvers"), (Role.Developer, "Developers"), (Role.Admin, "Admins") })
        {
            var g = new Group { SiteId = site.Id, Name = $"{site.Name} {label}", Roles = [role] };
            await s.Identity.AddGroupAsync(g, ct);
            groups.Add(g);
        }
        var summary = $"Created site {site.Key} with /web and /data and groups {string.Join(", ", groups.Select(g => g.Name))}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_site", summary, site.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<SiteResult>(summary, opts.DryRun, new SiteResult(site, groups));
    }

    public async Task<WriteResult<SiteResult>> UpdateAsync(CallerContext caller, SiteInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Key, Permission.ManageSites, ct);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_site");
        if (input.Name is not null) site.Name = input.Name;
        if (input.Domains is not null) site.Domains = input.Domains;
        if (input.Locales is { Length: > 0 }) site.Locales = input.Locales;
        if (input.DefaultLocale is not null)
        {
            if (!site.Locales.Contains(input.DefaultLocale)) throw CmsException.Invalid("default_locale must be one of the site's locales.");
            site.DefaultLocale = input.DefaultLocale;
        }
        if (input.Settings is not null) site.Settings = JsonMerge.Apply(Json.ParseObject(site.Settings), input.Settings).ToJsonString();
        await s.Sites.UpdateAsync(site, ct);
        var summary = $"Updated site {site.Key}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_site", summary, site.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<SiteResult>(summary, opts.DryRun, new SiteResult(site, await s.Identity.ListGroupsAsync(site.Id, ct)));
    }
}

public sealed record SectionInput(string Site, string ParentPath, string Slug, string Name);

/// <summary>create_section: creates a folder that authors can publish pages under (/web/...) or organise data in (/data/...).</summary>
public sealed class CreateSection(CmsContext ctx)
{
    public async Task<WriteResult<ItemSummary>> ExecuteAsync(CallerContext caller, SectionInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.CreateSections, ct);
        if (!Paths.IsValidSlug(input.Slug)) throw CmsException.Invalid($"Slug '{input.Slug}' is not valid.", $"Try '{Paths.Slugify(input.Slug)}'.");
        var parentPath = input.ParentPath is Paths.WebRoot or Paths.DataRoot || input.ParentPath.StartsWith(Paths.WebRoot + "/") || input.ParentPath.StartsWith(Paths.DataRoot + "/")
            ? input.ParentPath : Paths.UrlToTreePath(input.ParentPath);
        if (parentPath == $"{Paths.WebRoot}/{Paths.HomeSlug}") parentPath = Paths.WebRoot;
        var parent = await s.Items.GetByPathAsync(site.Id, parentPath, ct) ?? throw CmsException.NotFound("Parent", input.ParentPath);
        var path = $"{parent.Path}/{input.Slug}";
        if (await s.Items.GetByPathAsync(site.Id, path, ct) is not null) throw CmsException.Conflict($"{path} already exists.");
        var folder = new Item { SiteId = site.Id, Kind = ItemKind.Folder, ParentId = parent.Id, Slug = input.Slug, Path = path, Name = input.Name, CreatedBy = caller.UserId, CreatedAt = ctx.Clock.UtcNow };
        await s.Items.AddAsync(folder, ct);
        var summary = $"Created section {Paths.TreePathToUrl(path) ?? path}.";
        await Audit.WriteAsync(s, ctx, caller, "create_section", summary, site.Id, folder.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ItemSummary>(summary, opts.DryRun, await Shape.ItemAsync(s, folder, ct, site));
    }
}

/// <summary>manage_users: invite, deactivate, list. Deactivation revokes the user's API keys immediately.</summary>
public sealed class ManageUsers(CmsContext ctx)
{
    public async Task<IReadOnlyList<User>> ListAsync(CallerContext caller, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        RequireAnyAdmin(caller, await s.Sites.ListAsync(ct));
        return await s.Identity.ListUsersAsync(ct);
    }

    public async Task<WriteResult<User>> InviteAsync(CallerContext caller, string email, string name, WriteOptions opts, CancellationToken ct = default)
    {
        User user;
        string summary;
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            RequireAnyAdmin(caller, await s.Sites.ListAsync(ct));
            if (!Regex.IsMatch(email, @"^[^@\s]+@[^@\s]+\.[^@\s]+$")) throw CmsException.Invalid($"'{email}' is not an email address.");
            if (await s.Identity.GetUserByEmailAsync(email, ct) is { } existing)
                return new WriteResult<User>($"{email} already has an account.", opts.DryRun, existing);
            if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_users");
            user = new User { Email = email.Trim(), Name = name.Trim(), CreatedAt = ctx.Clock.UtcNow };
            await s.Identity.AddUserAsync(user, ct);
            summary = $"Invited {user.Email}: they'll get an email to set up a passkey or authenticator app. Add them to a group with manage_groups.";
            await Audit.WriteAsync(s, ctx, caller, "manage_users", $"Invited {user.Email}.", ct: ct);
            if (opts.DryRun) return new WriteResult<User>(summary, true, user);
            await s.CommitAsync(ct);
        }
        // Outside the transaction: the invite has its own.
        await ctx.Invites.SendInviteAsync(user.Id, caller.Email, ct);
        return new WriteResult<User>(summary, false, user);
    }

    public async Task<WriteResult<User>> SetActiveAsync(CallerContext caller, string email, bool active, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        RequireAnyAdmin(caller, await s.Sites.ListAsync(ct));
        var user = await s.Identity.GetUserByEmailAsync(email, ct) ?? throw CmsException.NotFound("User", email);
        if (user.Id == caller.UserId && !active) throw CmsException.Invalid("You can't deactivate yourself.");
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_users");
        user.Active = active;
        await s.Identity.UpdateUserAsync(user, ct);
        if (!active)
            foreach (var k in (await s.Identity.ListApiKeysAsync(user.Id, ct)).Where(k => k.RevokedAt is null))
            {
                k.RevokedAt = ctx.Clock.UtcNow;
                await s.Identity.UpdateApiKeyAsync(k, ct);
            }
        if (!active) await s.Auth.RevokeUserAsync(user.Id, ctx.Clock.UtcNow, ct);
        var summary = $"{(active ? "Reactivated" : "Deactivated")} {user.Email}{(active ? "" : "; their sign-ins and keys are revoked")}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_users", summary, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<User>(summary, opts.DryRun, user);
    }

    /// <summary>reset_2fa: for someone who lost their passkey and authenticator. Needs a reason; the user is emailed.</summary>
    public async Task<WriteResult<string>> ResetSignInAsync(CallerContext caller, string email, string reason, WriteOptions opts, CancellationToken ct = default)
    {
        await using (var s = await ctx.Store.OpenAsync(ct))
        {
            RequireAnyAdmin(caller, await s.Sites.ListAsync(ct));
            _ = await s.Identity.GetUserByEmailAsync(email, ct) ?? throw CmsException.NotFound("User", email);
        }
        if (string.IsNullOrWhiteSpace(reason)) throw CmsException.Invalid("A sign-in reset needs a reason.");
        var summary = $"Reset sign-in for {email}: passkeys, authenticator and recovery codes removed, sessions ended, new invite emailed.";
        if (opts.DryRun) return new WriteResult<string>("Would reset sign-in for " + email + ".", true, email);
        ctx.RequireStepUp(caller, "reset_2fa");
        await ctx.Invites.ResetAsync(caller, email, reason, ct);
        return new WriteResult<string>(summary, false, email);
    }

    internal static void RequireAnyAdmin(CallerContext caller, IEnumerable<Site> sites)
    {
        if (caller.HasGlobal(Permission.ManageIdentity)) return;
        if (sites.Any(st => caller.Has(st.Id, Permission.ManageIdentity))) return;
        throw CmsException.Forbidden("Managing users needs the Admin role.");
    }
}

/// <summary>manage_groups: site-specific groups grant roles. Site admins manage their site's groups; global groups need a global admin.</summary>
public sealed class ManageGroups(CmsContext ctx)
{
    public async Task<IReadOnlyList<Group>> ListAsync(CallerContext caller, string? site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        if (site is null) { caller.RequireGlobal(Permission.ManageIdentity); return await s.Identity.ListGroupsAsync(null, ct); }
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageIdentity, ct);
        return await s.Identity.ListGroupsAsync(st.Id, ct);
    }

    public async Task<WriteResult<Group>> CreateAsync(CallerContext caller, string? site, string name, IReadOnlyList<string> roles, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        string? siteId = null;
        if (site is null) caller.RequireGlobal(Permission.ManageIdentity);
        else siteId = (await Load.SiteAsync(s, caller, site, Permission.ManageIdentity, ct)).Id;
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_groups");
        var g = new Group { SiteId = siteId, Name = name, Roles = ParseRoles(roles) };
        if (g.Roles.Contains(Role.Admin) && siteId is null && !caller.HasGlobal(Permission.ManageIdentity)) throw CmsException.Forbidden("Only a global admin can create global admin groups.");
        await s.Identity.AddGroupAsync(g, ct);
        var summary = $"Created group {name} with roles {string.Join(", ", g.Roles)}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_groups", summary, siteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<Group>(summary, opts.DryRun, g);
    }

    public async Task<WriteResult<Group>> UpdateAsync(CallerContext caller, string groupId, IReadOnlyList<string>? addMembers, IReadOnlyList<string>? removeMembers,
        IReadOnlyList<string>? roles, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var g = await s.Identity.GetGroupAsync(groupId, ct) ?? throw CmsException.NotFound("Group", groupId);
        if (g.SiteId is null) caller.RequireGlobal(Permission.ManageIdentity); else caller.Require(g.SiteId, Permission.ManageIdentity);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_groups");
        var members = g.MemberIds.ToHashSet();
        foreach (var email in addMembers ?? [])
            members.Add((await s.Identity.GetUserByEmailAsync(email, ct) ?? throw CmsException.NotFound("User", email, "Invite them first with manage_users.")).Id);
        foreach (var email in removeMembers ?? [])
            if (await s.Identity.GetUserByEmailAsync(email, ct) is { } u) members.Remove(u.Id);
        g.MemberIds = members.Order().ToArray();
        if (roles is not null) g.Roles = ParseRoles(roles);
        await s.Identity.UpdateGroupAsync(g, ct);
        var summary = $"Updated group {g.Name}: {g.MemberIds.Length} member(s), roles {string.Join(", ", g.Roles)}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_groups", summary, g.SiteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<Group>(summary, opts.DryRun, g);
    }

    private static Role[] ParseRoles(IEnumerable<string> roles) =>
        roles.Select(r => Enum.TryParse<Role>(r, true, out var role) ? role : throw CmsException.Invalid($"Unknown role '{r}'.", "Roles: visitor, author, approver, developer, admin."))
             .Distinct().ToArray();
}

public sealed record IssuedKey(string KeyId, string Token, string Note);

/// <summary>manage_api_keys: personal keys for MCP clients and service keys for CI/Worker. The token is shown once.</summary>
public sealed class ManageApiKeys(CmsContext ctx)
{
    /// <param name="kind">"service" (CI, Worker, delivery: one site, at most 90 days, can't publish) or "personal" (only where the host allows personal keys).</param>
    public async Task<WriteResult<IssuedKey>> IssueAsync(CallerContext caller, string email, string name, string? site, int days, WriteOptions opts,
        string kind = "service", CancellationToken ct = default)
    {
        var service = kind switch
        {
            "service" => true,
            "personal" => false,
            _ => throw CmsException.Invalid($"Unknown key kind '{kind}'.", "Use 'service' or 'personal'."),
        };
        if (!service && !ctx.Options.AllowPersonalApiKeys)
            throw CmsException.Invalid("Personal API keys are turned off.", "People connect MCP clients with OAuth sign-in; issue a service key for CI or the Worker.");
        if (service && site is null) throw CmsException.Invalid("A service key must be limited to one site.", "Pass site.");
        if (service && days > ctx.Options.ServiceKeyMaxDays)
            throw CmsException.Invalid($"Service keys last at most {ctx.Options.ServiceKeyMaxDays} days.", "Rotate the key before it expires.");
        await using var s = await ctx.Store.OpenAsync(ct);
        var user = await s.Identity.GetUserByEmailAsync(email, ct) ?? throw CmsException.NotFound("User", email);
        string? siteId = null;
        if (site is not null) siteId = (await Load.SiteAsync(s, site, ct)).Id;
        var selfService = user.Id == caller.UserId && !service;
        if (!selfService)
        {
            if (siteId is null) caller.RequireGlobal(Permission.ManageIdentity); else caller.Require(siteId, Permission.ManageIdentity);
        }
        if (caller.IsServiceKey) throw CmsException.Forbidden("A service key can't issue keys.");
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_api_keys");
        if (!user.Active) throw CmsException.Conflict($"{email} is deactivated.");
        var (token, prefix, hash) = ApiKeyTokens.Generate();
        var key = new ApiKey
        {
            UserId = user.Id, Name = name, Prefix = prefix, SecretHash = hash, SiteId = siteId, CreatedAt = ctx.Clock.UtcNow,
            Kind = service ? ApiKeyKind.Service : ApiKeyKind.Personal,
            ExpiresAt = ctx.Clock.UtcNow.AddDays(Math.Clamp(days, 1, service ? ctx.Options.ServiceKeyMaxDays : 365)),
        };
        await s.Identity.AddApiKeyAsync(key, ct);
        var summary = $"Issued {kind} key '{name}' for {email}{(siteId is null ? "" : $" (site {site} only)")}, expires {key.ExpiresAt:yyyy-MM-dd}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_api_keys", summary, siteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<IssuedKey>(summary, opts.DryRun, new IssuedKey(key.Id, opts.DryRun ? "(dry run: no key issued)" : token,
            "Store this token now; it can't be shown again. Use it as 'Authorization: Bearer <token>'."));
    }

    public async Task<IReadOnlyList<object>> ListAsync(CallerContext caller, string? email, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        string? userId = caller.UserId;
        if (email is not null)
        {
            var user = await s.Identity.GetUserByEmailAsync(email, ct) ?? throw CmsException.NotFound("User", email);
            if (user.Id != caller.UserId) ManageUsers.RequireAnyAdmin(caller, await s.Sites.ListAsync(ct));
            userId = user.Id;
        }
        return (await s.Identity.ListApiKeysAsync(userId, ct))
            .Select(k => (object)new { k.Id, k.Name, kind = k.Kind == ApiKeyKind.Service ? "service" : "personal", prefix = k.Prefix, k.SiteId, k.CreatedAt, k.ExpiresAt, k.RevokedAt, k.LastUsedAt }).ToList();
    }

    public async Task<WriteResult<string>> RevokeAsync(CallerContext caller, string keyId, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var key = (await s.Identity.ListApiKeysAsync(null, ct)).FirstOrDefault(k => k.Id == keyId) ?? throw CmsException.NotFound("API key", keyId);
        if (key.UserId != caller.UserId) ManageUsers.RequireAnyAdmin(caller, await s.Sites.ListAsync(ct));
        key.RevokedAt = ctx.Clock.UtcNow;
        await s.Identity.UpdateApiKeyAsync(key, ct);
        await Audit.WriteAsync(s, ctx, caller, "manage_api_keys", $"Revoked key {key.Name}.", key.SiteId, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<string>($"Revoked key '{key.Name}'.", opts.DryRun, key.Id);
    }
}

/// <summary>audit_log: searches all activity by user, agent, site or item. Admins see all; others see their own sites.</summary>
public sealed class AuditLog(CmsContext ctx)
{
    public async Task<IReadOnlyList<AuditEntry>> ExecuteAsync(CallerContext caller, string? site, string? userEmail, string? item, string? agent, int take, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        string? siteId = null;
        if (site is not null) siteId = (await Load.SiteAsync(s, caller, site, Permission.ViewAudit, ct)).Id;
        else caller.RequireGlobal(Permission.ManageIdentity);
        string? userId = null;
        if (userEmail is not null) userId = (await s.Identity.GetUserByEmailAsync(userEmail, ct))?.Id ?? throw CmsException.NotFound("User", userEmail);
        var isAdmin = siteId is null || caller.Has(siteId, Permission.ManageIdentity) || caller.Has(siteId, Permission.Approve) || caller.Has(siteId, Permission.ManageSchemas);
        if (!isAdmin) userId = caller.UserId; // authors see only their own actions
        return await s.Audit.QueryAsync(new AuditQuery(userId, siteId, item, agent, Math.Clamp(take, 1, 500)), ct);
    }
}
