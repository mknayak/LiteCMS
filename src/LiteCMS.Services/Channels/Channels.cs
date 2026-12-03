using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;

namespace LiteCMS.Services.Channels;

public sealed record ComponentMapping(string Component, string? Renderer, string Fallback);
public sealed record ChannelInfo(string Id, string Key, string Name, bool BuiltIn, string? PreviewUrlPattern, IReadOnlyList<ComponentMapping> Components);

/// <summary>Channels render the same published JSON in their own way. v1 ships the built-in web channel.</summary>
internal static class ChannelStore
{
    public const string WebKey = "web";

    /// <summary>Every site has the built-in web channel; created on demand for sites made before Phase 2.</summary>
    public static async Task<Channel> EnsureWebAsync(IStoreSession s, Site site, DateTimeOffset now, CancellationToken ct)
    {
        var web = await s.Channels.GetByKeyAsync(site.Id, WebKey, ct);
        if (web is not null) return web;
        web = new Channel { Id = $"chn_web_{site.Id}", SiteId = site.Id, Key = WebKey, Name = "Website (built-in renderer)", BuiltIn = true, CreatedAt = now };
        await s.Channels.AddAsync(web, ct);
        return web;
    }

    public static async Task<ChannelInfo> InfoAsync(IStoreSession s, Channel c, CancellationToken ct) =>
        new(c.Id, c.Key, c.Name, c.BuiltIn, c.PreviewUrlPattern,
            (await s.Channels.ListComponentsAsync(c.Id, ct)).Select(m => new ComponentMapping(m.ComponentKey, m.RendererRef, m.Fallback)).ToList());
}

public sealed class ListChannels(CmsContext ctx)
{
    public async Task<IReadOnlyList<ChannelInfo>> ExecuteAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ReadPublished, ct);
        await ChannelStore.EnsureWebAsync(s, st, ctx.Clock.UtcNow, ct);
        var list = new List<ChannelInfo>();
        foreach (var c in await s.Channels.ListAsync(st.Id, ct)) list.Add(await ChannelStore.InfoAsync(s, c, ct));
        await s.CommitAsync(ct);
        return list;
    }
}

public sealed record RegisterChannelInput(string Site, string Key, string Name, string? PreviewUrlPattern, IReadOnlyList<ComponentMapping>? Components);

/// <summary>
/// register_channel: a channel, its preview URL pattern ({url}, {version}, {json_url}, {site}) and how it renders each component,
/// with a fallback. For the built-in web channel only component mappings can change.
/// </summary>
public sealed class RegisterChannel(CmsContext ctx)
{
    public async Task<WriteResult<ChannelInfo>> ExecuteAsync(CallerContext caller, RegisterChannelInput input, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var site = await Load.SiteAsync(s, caller, input.Site, Permission.ManageComponents, ct);
        if (!System.Text.RegularExpressions.Regex.IsMatch(input.Key, "^[a-z][a-z0-9-]{1,30}$"))
            throw CmsException.Invalid($"Channel key '{input.Key}' is not valid.", "Use lower-case letters, digits and hyphens, e.g. app, email.");
        await ChannelStore.EnsureWebAsync(s, site, ctx.Clock.UtcNow, ct);
        var channel = await s.Channels.GetByKeyAsync(site.Id, input.Key, ct);
        var isNew = channel is null;
        if (channel is null)
        {
            if (string.IsNullOrWhiteSpace(input.PreviewUrlPattern))
                throw CmsException.Invalid("An external channel needs a preview_url_pattern.",
                    "e.g. https://preview.example.com/render?src={json_url} — {json_url} is a signed link to the draft JSON.");
            channel = new Channel { SiteId = site.Id, Key = input.Key, Name = input.Name, PreviewUrlPattern = input.PreviewUrlPattern, CreatedAt = ctx.Clock.UtcNow };
            await s.Channels.AddAsync(channel, ct);
        }
        else
        {
            channel.Name = input.Name;
            if (!channel.BuiltIn && input.PreviewUrlPattern is not null) channel.PreviewUrlPattern = input.PreviewUrlPattern;
            else if (channel.BuiltIn && input.PreviewUrlPattern is not null)
                throw CmsException.Invalid("The built-in web channel previews through LiteCMS itself; it has no preview_url_pattern.");
            await s.Channels.UpdateAsync(channel, ct);
        }

        if (input.Components is not null)
        {
            var components = (await s.Schemas.ListAsync(site.Id, SchemaKind.Component, ct)).Select(c => c.Key).ToHashSet();
            var problems = new List<string>();
            foreach (var m in input.Components)
            {
                if (!components.Contains(m.Component)) problems.Add($"'{m.Component}' is not a registered component.");
                if (channel.BuiltIn)
                {
                    if (m.Renderer is not null && !HtmlRenderer.BuiltInRenderers.Contains(m.Renderer))
                        problems.Add($"'{m.Renderer}' is not a built-in web renderer; use one of {string.Join(", ", HtmlRenderer.BuiltInRenderers)}.");
                    if (!HtmlRenderer.BuiltInRenderers.Contains(m.Fallback))
                        problems.Add($"Fallback '{m.Fallback}' for {m.Component} must be one of {string.Join(", ", HtmlRenderer.BuiltInRenderers)}.");
                }
                else if (string.IsNullOrWhiteSpace(m.Fallback)) problems.Add($"{m.Component} needs a fallback (e.g. hidden, generic, first-item).");
            }
            if (problems.Count > 0) throw CmsException.Invalid("Component mappings are not valid.", "Fix the listed mappings.", problems);
            await s.Channels.SetComponentsAsync(channel.Id, input.Components.Select(m => new ChannelComponent(channel.Id, m.Component, m.Renderer, m.Fallback)).ToList(), ct);
        }
        var summary = $"{(isNew ? "Registered" : "Updated")} channel {channel.Key}" + (input.Components is null ? "." : $" with {input.Components.Count} component mapping(s).");
        await Audit.WriteAsync(s, ctx, caller, "register_channel", summary, site.Id, ct: ct);
        var info = await ChannelStore.InfoAsync(s, channel, ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<ChannelInfo>(summary, opts.DryRun, info);
    }
}

public sealed record ContractProblem(string Channel, string Component, string Severity, string Message);
public sealed record ContractReport(int Channels, int Components, IReadOnlyList<ContractProblem> Problems);

/// <summary>
/// validate_contract: every component a page zone allows must be renderable (renderer or fallback) by every channel,
/// and live pages must only use components the channels know.
/// </summary>
public sealed class ValidateContract(CmsContext ctx)
{
    public async Task<ContractReport> ExecuteAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageComponents, ct);
        await ChannelStore.EnsureWebAsync(s, st, ctx.Clock.UtcNow, ct);
        var writer = new ContentWriter(ctx, s);
        var allowed = new HashSet<string>();
        foreach (var ps in (await s.Schemas.ListAsync(st.Id, SchemaKind.Page, ct)).Where(p => p.CurrentVersionId is not null))
            foreach (var z in (await writer.SchemaAsync(ps.Id, ct)).Doc.Zones.Values) allowed.UnionWith(z.Allow);
        var registered = (await writer.ComponentsAsync(st.Id, ct)).Keys.ToHashSet();
        var used = new HashSet<string>();
        foreach (var v in await s.Versions.ListLiveAsync(st.Id, ItemKind.Page, ct))
            foreach (var (_, _, block) in LiteCMS.Schema.Zones.Blocks(Json.ParseObject(v.Fields)))
                if (block["type"]?.ToString() is string t) used.Add(t);

        var problems = new List<ContractProblem>();
        foreach (var a in allowed.Where(a => !registered.Contains(a)))
            problems.Add(new("*", a, "error", "Allowed in a zone but not registered as a component."));
        var channels = await s.Channels.ListAsync(st.Id, ct);
        foreach (var c in channels)
        {
            var map = (await s.Channels.ListComponentsAsync(c.Id, ct)).ToDictionary(m => m.ComponentKey);
            foreach (var comp in allowed.Union(used).Where(registered.Contains).Order())
            {
                if (map.TryGetValue(comp, out var m))
                {
                    if (m.RendererRef is null)
                        problems.Add(new(c.Key, comp, "warning", $"No renderer; uses fallback '{m.Fallback}'."));
                    continue;
                }
                if (c.BuiltIn)
                {
                    if (!HtmlRenderer.BuiltInRenderers.Contains(comp))
                        problems.Add(new(c.Key, comp, "warning", "No dedicated renderer; the generic fallback is used."));
                }
                else problems.Add(new(c.Key, comp, used.Contains(comp) ? "error" : "warning",
                    used.Contains(comp) ? "Used on live pages but this channel declares no renderer or fallback." : "No renderer or fallback declared."));
            }
        }
        await s.CommitAsync(ct);
        return new ContractReport(channels.Count, registered.Count, problems);
    }
}
