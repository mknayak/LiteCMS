using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteCMS.Contracts;
using LiteCMS.Core;
using LiteCMS.Repository;

namespace LiteCMS.Publishing;

/// <summary>
/// The only bridge between authoring and delivery.
/// 1. Work out the rebuild set: changed items plus live pages that reference them (up to depth 3).
/// 2. Build channel-neutral JSON; write an object only if its content hash is new.
/// 3. Write a new manifest (carrying over unchanged entries), redirects, sitemap and visitor search index.
/// 4. Switch the live pointer; purge only what changed.
/// Publishes of one site are serialised with a database lock.
/// </summary>
public sealed class PublishCompiler(IStore store, IPublishTarget target, IClock clock, PublishingOptions options) : IPublisher
{
    public async Task<PublishJob> PublishAsync(PublishRequest request, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var job = new PublishJob
        {
            SiteId = request.SiteId, RequestedBy = request.RequestedBy, ItemIds = request.ItemIds.Distinct().ToArray(),
            FullRebuild = request.FullRebuild, Status = PublishJobStatus.Running, CreatedAt = clock.UtcNow, StartedAt = clock.UtcNow,
        };
        try
        {
            await using var s = await store.OpenAsync(ct);
            await s.Publishing.AcquireSiteLockAsync(request.SiteId, ct);
            var site = await s.Sites.GetAsync(request.SiteId, ct) ?? throw CmsException.NotFound("Site", request.SiteId);
            await s.Publishing.AddJobAsync(job, ct);

            var previous = request.FullRebuild ? null : await ReadLiveManifestAsync(site.Key, ct);
            var resolver = new ReferenceResolver(s, preview: false, options.MaxReferenceDepth);

            // ---- 1. Rebuild set
            HashSet<string> rebuild;
            if (request.FullRebuild || previous is null)
            {
                var live = await s.Versions.ListLiveAsync(site.Id, null, ct);
                rebuild = live.Select(v => v.ItemId).ToHashSet();
                rebuild.UnionWith(request.ItemIds);
                if (previous is not null) rebuild.UnionWith(AllItemIds(previous));
                previous = null;
            }
            else
            {
                rebuild = request.ItemIds.ToHashSet();
                var frontier = rebuild.ToList();
                for (var depth = 0; depth < options.MaxReferenceDepth && frontier.Count > 0; depth++)
                {
                    var referrers = await s.References.ListLiveReferrersAsync(frontier, ct);
                    // Also pages whose previous build embedded these items (covers items that were just unpublished).
                    var fromDeps = previous.Dependencies.Where(d => d.Value.Any(frontier.Contains)).Select(d => d.Key);
                    frontier = referrers.Concat(fromDeps).Where(rebuild.Add).ToList();
                }
            }
            await resolver.WarmAsync(rebuild, ct);

            // ---- 2. Build objects
            var manifest = new Manifest
            {
                Site = site.Key, Snapshot = Ids.New("snap"), CreatedAt = clock.UtcNow,
                Routes = previous?.Routes.ToDictionary(k => k.Key, v => new Dictionary<string, ManifestEntry>(v.Value)) ?? new(),
                Items = previous is null ? new() : new Dictionary<string, string>(previous.Items),
                Dependencies = previous is null ? new() : new Dictionary<string, string[]>(previous.Dependencies),
            };
            var changedKeys = new List<string>();
            var written = 0;
            var reused = 0;

            foreach (var itemId in rebuild)
            {
                // Drop the item's previous entries; re-add below if it is still live.
                foreach (var (locale, routes) in manifest.Routes)
                    foreach (var url in routes.Where(r => r.Value.ItemId == itemId).Select(r => r.Key).ToList())
                    {
                        routes.Remove(url);
                        changedKeys.Add(Keys.Html(site.Key, url));
                    }
                manifest.Items.Remove(itemId);
                manifest.Dependencies.Remove(itemId);

                var item = await resolver.ItemAsync(itemId, ct);
                if (item is null || item.ArchivedAt is not null || item.LiveVersionId is null) continue;
                var version = await resolver.VersionAsync(item.LiveVersionId, ct);
                if (version is null) continue;

                if (item.Kind == ItemKind.Page)
                {
                    resolver.ResetPage();
                    var page = await PageBuilder.BuildPageAsync(site, item, version, resolver, ct);
                    var (bytes, hash) = PageBuilder.Serialize(page);
                    if (await WriteObjectAsync(site.Key, hash, bytes, ct)) written++; else reused++;
                    if (!manifest.Routes.TryGetValue(page.Locale, out var routes)) manifest.Routes[page.Locale] = routes = new();
                    routes[page.Url] = new ManifestEntry(hash, item.Id, version.Id, page.Meta.Title);
                    if (resolver.Dependencies.Count > 0) manifest.Dependencies[item.Id] = resolver.Dependencies.Order().ToArray();
                    if (options.RenderHtml)
                    {
                        var html = HtmlRenderer.Render(page, site, options.PublicBaseUrl);
                        var key = Keys.Html(site.Key, page.Url);
                        await target.WriteAsync(key, Encoding.UTF8.GetBytes(html), "text/html; charset=utf-8", ct);
                        changedKeys.Add(key);
                    }
                }
                else if (item.Kind is ItemKind.Content or ItemKind.Media)
                {
                    var published = await PageBuilder.BuildItemAsync(site, item, version, resolver, ct);
                    var (bytes, hash) = PageBuilder.Serialize(published);
                    if (await WriteObjectAsync(site.Key, hash, bytes, ct)) written++; else reused++;
                    manifest.Items[item.Id] = hash;
                }
            }

            // Remove HTML for pages that are no longer in the manifest.
            var liveHtml = manifest.Routes.SelectMany(r => r.Value.Keys).Select(u => Keys.Html(site.Key, u)).ToHashSet();
            foreach (var key in changedKeys.Where(k => !liveHtml.Contains(k)).Distinct().ToList())
                await target.DeleteAsync(key, ct);

            // ---- 3. Redirects, sitemap, visitor search index, manifest
            var redirectRoutes = await s.Routes.ListAsync(site.Id, RouteKind.Redirect, ct);
            manifest.Redirects.AddRange(redirectRoutes.Where(r => r.RedirectTo is not null)
                .Select(r => new Redirect(r.Path, r.RedirectTo!, r.StatusCode)));
            await target.WriteAsync(Keys.Redirects(site.Key), JsonSerializer.SerializeToUtf8Bytes(manifest.Redirects, Json.Options), "application/json", ct);
            await target.WriteAsync(Keys.Sitemap(site.Key), Encoding.UTF8.GetBytes(Sitemap(site, manifest)), "application/xml", ct);
            await target.WriteAsync(Keys.SearchIndex(site.Key), JsonSerializer.SerializeToUtf8Bytes(SearchIndex(manifest), Json.Options), "application/json", ct);

            var manifestKey = Keys.Manifest(site.Key, manifest.Snapshot);
            await target.WriteAsync(manifestKey, JsonSerializer.SerializeToUtf8Bytes(manifest, Json.Options), "application/json", ct);

            // ---- 4. Atomic switch
            var pointer = new LivePointer(manifest.Snapshot, manifestKey, clock.UtcNow);
            await target.WriteAsync(Keys.Live(site.Key), JsonSerializer.SerializeToUtf8Bytes(pointer, Json.Options), "application/json", ct);
            changedKeys.Add(Keys.Live(site.Key));
            await target.PurgeAsync(changedKeys.Distinct().ToList(), ct);

            await s.Publishing.AddSnapshotAsync(new Snapshot { Id = manifest.Snapshot, SiteId = site.Id, ManifestKey = manifestKey, CreatedAt = clock.UtcNow }, ct);
            await s.Publishing.SetLiveAsync(site.Id, manifest.Snapshot, ct);
            job.Status = PublishJobStatus.Succeeded;
            job.SnapshotId = manifest.Snapshot;
            job.PagesWritten = written;
            job.ObjectsReused = reused;
            job.FinishedAt = clock.UtcNow;
            await s.Publishing.UpdateJobAsync(job, ct);
            await s.CommitAsync(ct);
            return job;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            job.Status = PublishJobStatus.Failed;
            job.Error = ex.Message;
            job.FinishedAt = clock.UtcNow;
            try
            {
                await using var s2 = await store.OpenAsync(CancellationToken.None);
                if (await s2.Publishing.GetJobAsync(job.Id) is null) await s2.Publishing.AddJobAsync(job);
                else await s2.Publishing.UpdateJobAsync(job);
                await s2.CommitAsync();
            }
            catch { /* recording the failure must not hide the original error */ }
            return job;
        }
        finally
        {
            sw.Stop();
        }
    }

    public async Task<Manifest?> ReadLiveManifestAsync(string siteKey, CancellationToken ct)
    {
        var live = await target.ReadAsync(Keys.Live(siteKey), ct);
        if (live is null) return null;
        var pointer = JsonSerializer.Deserialize<LivePointer>(live, Json.Options);
        if (pointer is null) return null;
        var bytes = await target.ReadAsync(pointer.ManifestKey, ct);
        return bytes is null ? null : JsonSerializer.Deserialize<Manifest>(bytes, Json.Options);
    }

    private async Task<bool> WriteObjectAsync(string site, string hash, byte[] bytes, CancellationToken ct)
    {
        var key = Keys.Object(site, hash);
        if (await target.ExistsAsync(key, ct)) return false;
        await target.WriteAsync(key, bytes, "application/json", ct);
        return true;
    }

    private static IEnumerable<string> AllItemIds(Manifest m) =>
        m.Routes.SelectMany(r => r.Value.Values.Select(e => e.ItemId)).Concat(m.Items.Keys);

    private string Sitemap(Site site, Manifest m)
    {
        var baseUrl = (options.PublicBaseUrl ?? (site.Domains.Length > 0 ? $"https://{site.Domains[0]}" : "")).TrimEnd('/');
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
        if (m.Routes.TryGetValue(site.DefaultLocale, out var routes))
            foreach (var url in routes.Keys.Order(StringComparer.Ordinal))
                sb.Append("  <url><loc>").Append(SecurityElement.Escape(baseUrl + url)).Append("</loc></url>\n");
        return sb.Append("</urlset>\n").ToString();
    }

    private static JsonArray SearchIndex(Manifest m)
    {
        var arr = new JsonArray();
        foreach (var (locale, routes) in m.Routes)
            foreach (var (url, e) in routes)
                arr.Add(new JsonObject { ["url"] = url, ["locale"] = locale, ["title"] = e.Title, ["hash"] = e.Hash });
        return arr;
    }
}
