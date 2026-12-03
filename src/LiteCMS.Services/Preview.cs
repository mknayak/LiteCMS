using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LiteCMS.Contracts;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;

namespace LiteCMS.Services;

/// <summary>Signed, expiring preview links (30 minutes by default). Served noindex by the authoring host.</summary>
public sealed class PreviewSigner(CmsOptions options)
{
    public string UrlFor(string versionId, DateTimeOffset? now = null) => Url(versionId, "", now);

    /// <summary>Signed link to the draft's channel-neutral JSON, for external channels' preview renderers.</summary>
    public string JsonUrlFor(string versionId, DateTimeOffset? now = null) => Url(versionId, "/json", now);

    private string Url(string versionId, string suffix, DateTimeOffset? now)
    {
        var exp = (now ?? DateTimeOffset.UtcNow).Add(options.PreviewLifetime).ToUnixTimeSeconds();
        return $"{options.AuthoringBaseUrl.TrimEnd('/')}/preview/{versionId}{suffix}?exp={exp}&sig={Sign(versionId, exp)}";
    }

    public bool Verify(string versionId, long exp, string sig, DateTimeOffset now) =>
        exp >= now.ToUnixTimeSeconds()
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(versionId, exp)), Encoding.ASCII.GetBytes(sig ?? ""));

    private string Sign(string versionId, long exp)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.PreviewSigningKey), Encoding.UTF8.GetBytes($"{versionId}:{exp}"));
        return Convert.ToBase64String(mac, 0, 18).Replace('+', '-').Replace('/', '_');
    }
}

public sealed record ChannelPreview(string Channel, string Name, bool BuiltIn, string Url, string JsonUrl);
public sealed record PreviewLink(string VersionId, string Url, string JsonUrl, DateTimeOffset ExpiresAt, IReadOnlyList<ChannelPreview> Channels, string Note);
public sealed record PreviewRender(string Html, PublishedPage Page);

/// <summary>get_preview: a signed link that renders this version (with the latest drafts of anything it references).</summary>
public sealed class GetPreview(CmsContext ctx)
{
    public async Task<PreviewLink> ExecuteAsync(CallerContext caller, string itemOrVersion, string? site = null, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (item, version) = await Load.TargetAsync(s, caller, itemOrVersion, Permission.ReadDrafts, i => i.LatestVersionId, ct, site);
        var siteObj = await Load.SiteAsync(s, item.SiteId, ct);
        var now = ctx.Clock.UtcNow;
        var html = ctx.Preview.UrlFor(version.Id, now);
        var json = ctx.Preview.JsonUrlFor(version.Id, now);
        await Channels.ChannelStore.EnsureWebAsync(s, siteObj, now, ct);
        var channels = new List<ChannelPreview>();
        foreach (var c in await s.Channels.ListAsync(siteObj.Id, ct))
        {
            var url = c.BuiltIn || c.PreviewUrlPattern is null ? html
                : c.PreviewUrlPattern.Replace("{json_url}", Uri.EscapeDataString(json)).Replace("{version}", version.Id)
                    .Replace("{url}", Uri.EscapeDataString(Paths.TreePathToUrl(item.Path) ?? item.Path)).Replace("{site}", siteObj.Key);
            channels.Add(new ChannelPreview(c.Key, c.Name, c.BuiltIn, url, json));
        }
        await s.CommitAsync(ct);
        return new PreviewLink(version.Id, html, json, now.Add(ctx.Options.PreviewLifetime), channels,
            "Links are signed and expire in 30 minutes. Studio shows desktop and mobile renders and screenshots in its side panel.");
    }

    /// <summary>Renders a version for the preview endpoint. The caller has already verified the signature.</summary>
    public async Task<PreviewRender?> RenderAsync(string versionId, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var version = await s.Versions.GetAsync(versionId, ct);
        if (version is null) return null;
        var item = await s.Items.GetAsync(version.ItemId, ct);
        var site = item is null ? null : await s.Sites.GetAsync(item.SiteId, ct);
        if (item is null || site is null) return null;
        var resolver = new ReferenceResolver(s, preview: true);
        PublishedPage page;
        if (item.Kind == ItemKind.Page) page = await PageBuilder.BuildPageAsync(site, item, version, resolver, ct);
        else
        {
            var published = await PageBuilder.BuildItemAsync(site, item, version, resolver, ct);
            page = new PublishedPage
            {
                Site = site.Key, Url = item.Path, Locale = version.Locale, ItemId = item.Id, VersionId = version.Id, Schema = published.Schema,
                Meta = new PublishedMeta { Title = item.Name },
                Zones = new() { ["main"] = [new PublishedBlock { Id = "preview", Type = published.Schema, Source = "shared", ItemId = item.Id, Data = published.Data }] },
            };
        }
        return new PreviewRender(HtmlRenderer.Render(page, site, preview: true, renderers: await HtmlRenderer.LoadWebMapAsync(s, site.Id, ct)), page);
    }
}
