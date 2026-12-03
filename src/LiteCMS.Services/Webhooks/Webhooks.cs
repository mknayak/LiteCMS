using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LiteCMS.Core;
using LiteCMS.Identity;
using LiteCMS.Publishing;
using LiteCMS.Repository;
using LiteCMS.Services.Auth;

namespace LiteCMS.Services.Webhooks;

/// <summary>
/// Webhooks: a site Admin registers an HTTPS endpoint for some events; LiteCMS POSTs a JSON payload signed with
/// HMAC-SHA256 (Stripe-style header <c>X-LiteCMS-Signature: t=&lt;unix&gt;,v1=&lt;hex&gt;</c> over "t.body").
/// Deliveries are written in the same transaction as the change (an outbox), sent by the Worker, and retried with
/// back-off: 1 min, 5 min, 30 min, 2 h, 12 h, then dead. A hook pauses after 5 dead deliveries in a row.
/// </summary>
public static class WebhookQueue
{
    public static async Task EnqueueAsync(IStoreSession s, IClock clock, string siteId, string evt, JsonObject data, CancellationToken ct = default)
    {
        var hooks = await s.Webhooks.ListAsync(siteId, ct);
        if (hooks.Count == 0) return;
        var site = await s.Sites.GetAsync(siteId, ct);
        foreach (var h in hooks.Where(h => h.Active && (h.Events.Contains(evt) || h.Events.Contains("*") || evt == WebhookEvents.Ping)))
            await s.Webhooks.AddDeliveryAsync(NewDelivery(h, evt, site?.Key ?? siteId, data, clock.UtcNow), ct);
    }

    internal static WebhookDelivery NewDelivery(Webhook h, string evt, string siteKey, JsonObject data, DateTimeOffset now)
    {
        var d = new WebhookDelivery { WebhookId = h.Id, Event = evt, CreatedAt = now, NextAttemptAt = now };
        d.Payload = new JsonObject
        {
            ["id"] = d.Id, ["event"] = evt, ["site"] = siteKey, ["created_at"] = now.ToString("O"), ["data"] = data.DeepClone(),
        }.ToJsonString();
        return d;
    }
}

/// <summary>Signs and verifies payloads. Receivers should reject timestamps older than 5 minutes.</summary>
public static class WebhookSignature
{
    public static string Header(string secret, string body, DateTimeOffset at)
    {
        var t = at.ToUnixTimeSeconds();
        return $"t={t},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}")))}";
    }

    public static bool Verify(string secret, string body, string header, DateTimeOffset now, TimeSpan tolerance)
    {
        var parts = header.Split(',').Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0].Trim(), p => p[1].Trim());
        if (!parts.TryGetValue("t", out var ts) || !long.TryParse(ts, out var t) || !parts.TryGetValue("v1", out var sig)) return false;
        if (Math.Abs(now.ToUnixTimeSeconds() - t) > tolerance.TotalSeconds) return false;
        var expected = Header(secret, body, DateTimeOffset.FromUnixTimeSeconds(t)).Split("v1=")[1];
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(sig));
    }
}

/// <summary>
/// SSRF guard. Registration: https only (http only to localhost when the host allows it for development), no credentials
/// in the URL, no IP literals in private ranges. Delivery: the sender re-checks every resolved address at connect time,
/// so a hostname that later resolves to an internal address (DNS rebinding) is still refused. Redirects are not followed.
/// </summary>
public static class WebhookUrlGuard
{
    public static Uri Validate(string url, bool allowLocalHttp)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u)) throw CmsException.Invalid($"'{url}' is not an absolute URL.");
        if (!string.IsNullOrEmpty(u.UserInfo)) throw CmsException.Invalid("Webhook URLs can't contain credentials.", "Use the signing secret to authenticate LiteCMS.");
        if (!string.IsNullOrEmpty(u.Fragment)) throw CmsException.Invalid("Webhook URLs can't have a #fragment.");
        var local = u.IsLoopback || u.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase);
        if (u.Scheme == Uri.UriSchemeHttp && !(allowLocalHttp && local))
            throw CmsException.Invalid("Webhook URLs must use https.", allowLocalHttp ? "http is allowed for localhost only." : null);
        if (u.Scheme is not ("https" or "http")) throw CmsException.Invalid("Webhook URLs must use https.");
        if (!(allowLocalHttp && local))
        {
            if (local || u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase))
                throw CmsException.Invalid("Webhooks can't target local or internal hosts.");
            if (IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && !IsPublic(ip))
                throw CmsException.Invalid("Webhooks can't target private, loopback or link-local addresses.");
        }
        return u;
    }

    /// <summary>True for globally routable unicast addresses only.</summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast)) return false;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 10 || b[0] == 0 || b[0] == 127
                     || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                     || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 169 && b[1] == 254)               // link-local, cloud metadata
                     || (b[0] == 100 && b[1] >= 64 && b[1] <= 127) // carrier-grade NAT
                     || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                     || (b[0] == 198 && (b[1] == 18 || b[1] == 19)) // benchmarking
                     || b[0] >= 224);                               // multicast, reserved
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal) return false;
            var b = ip.GetAddressBytes();
            if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false; // documentation
            if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b) return false; // NAT64 can reach IPv4 internals
            return true;
        }
        return false;
    }
}

/// <summary>Sends one delivery. The host implementation pins resolved addresses and enforces <see cref="WebhookUrlGuard"/>.</summary>
public interface IWebhookSender
{
    Task<(int? Status, string? Error)> SendAsync(Uri url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct);
}

public sealed record WebhookInfo(string Id, string Url, IReadOnlyList<string> Events, bool Active, int FailureStreak, DateTimeOffset CreatedAt,
    string? Secret = null, IReadOnlyList<DeliveryInfo>? Recent = null);

public sealed record DeliveryInfo(string Id, string Event, string Status, int Attempts, int? LastStatusCode, string? LastError,
    DateTimeOffset CreatedAt, DateTimeOffset? DeliveredAt, DateTimeOffset? NextAttemptAt);

/// <summary>manage_webhooks: site Admins only; creating and changing secrets needs a recent step-up.</summary>
public sealed class ManageWebhooks(CmsContext ctx)
{
    public async Task<IReadOnlyList<WebhookInfo>> ListAsync(CallerContext caller, string site, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageIdentity, ct);
        var list = new List<WebhookInfo>();
        foreach (var h in await s.Webhooks.ListAsync(st.Id, ct))
            list.Add(Info(h, recent: (await s.Webhooks.ListDeliveriesAsync(h.Id, 5, ct)).Select(Info).ToList()));
        return list;
    }

    public async Task<WriteResult<WebhookInfo>> CreateAsync(CallerContext caller, string site, string url, IReadOnlyList<string> events, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var st = await Load.SiteAsync(s, caller, site, Permission.ManageIdentity, ct);
        var u = WebhookUrlGuard.Validate(url, ctx.Options.AllowLocalWebhooks);
        var ev = ParseEvents(events);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_webhooks");
        if ((await s.Webhooks.ListAsync(st.Id, ct)).Count >= 20) throw CmsException.Conflict("A site can have at most 20 webhooks.");
        var secret = "whsec_" + Secrets.Token(24);
        var hook = new Webhook { SiteId = st.Id, Url = u.ToString(), Events = ev, SecretProtected = ctx.Secrets.Protect(Encoding.UTF8.GetBytes(secret)),
            CreatedBy = caller.UserId, CreatedAt = ctx.Clock.UtcNow };
        await s.Webhooks.AddAsync(hook, ct);
        var summary = $"Added webhook {u.Host} for {string.Join(", ", ev)}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_webhooks", summary, st.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<WebhookInfo>(summary + " Store the signing secret now; it is shown once.", opts.DryRun,
            Info(hook, secret: opts.DryRun ? "(dry run)" : secret));
    }

    public async Task<WriteResult<WebhookInfo>> UpdateAsync(CallerContext caller, string webhookId, string? url, IReadOnlyList<string>? events, bool? active,
        WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (hook, st) = await LoadAsync(s, caller, webhookId, ct);
        if (url is not null) hook.Url = WebhookUrlGuard.Validate(url, ctx.Options.AllowLocalWebhooks).ToString();
        if (events is not null) hook.Events = ParseEvents(events);
        if (active is bool a) { hook.Active = a; if (a) hook.FailureStreak = 0; }
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_webhooks");
        await s.Webhooks.UpdateAsync(hook, ct);
        var summary = $"Updated webhook {new Uri(hook.Url).Host}: {(hook.Active ? "active" : "paused")}, events {string.Join(", ", hook.Events)}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_webhooks", summary, st.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<WebhookInfo>(summary, opts.DryRun, Info(hook));
    }

    public async Task<WriteResult<WebhookInfo>> RotateSecretAsync(CallerContext caller, string webhookId, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (hook, st) = await LoadAsync(s, caller, webhookId, ct);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_webhooks");
        var secret = "whsec_" + Secrets.Token(24);
        hook.SecretProtected = ctx.Secrets.Protect(Encoding.UTF8.GetBytes(secret));
        await s.Webhooks.UpdateAsync(hook, ct);
        await Audit.WriteAsync(s, ctx, caller, "manage_webhooks", $"Rotated the signing secret of webhook {new Uri(hook.Url).Host}.", st.Id, flagged: true, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<WebhookInfo>("New signing secret issued; the old one stops working now. Store it; it is shown once.", opts.DryRun,
            Info(hook, secret: opts.DryRun ? "(dry run)" : secret));
    }

    public async Task<WriteResult<string>> DeleteAsync(CallerContext caller, string webhookId, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (hook, st) = await LoadAsync(s, caller, webhookId, ct);
        if (!opts.DryRun) ctx.RequireStepUp(caller, "manage_webhooks");
        await s.Webhooks.DeleteAsync(hook.Id, ct);
        var summary = $"Deleted webhook {new Uri(hook.Url).Host}.";
        await Audit.WriteAsync(s, ctx, caller, "manage_webhooks", summary, st.Id, ct: ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<string>(summary, opts.DryRun, hook.Id);
    }

    public async Task<IReadOnlyList<DeliveryInfo>> DeliveriesAsync(CallerContext caller, string webhookId, int take = 20, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (hook, _) = await LoadAsync(s, caller, webhookId, ct);
        return (await s.Webhooks.ListDeliveriesAsync(hook.Id, Math.Clamp(take, 1, 100), ct)).Select(Info).ToList();
    }

    /// <summary>Queues a "ping" (test) or re-queues a failed/dead delivery now.</summary>
    public async Task<WriteResult<DeliveryInfo>> SendAsync(CallerContext caller, string webhookId, string? redeliverId, WriteOptions opts, CancellationToken ct = default)
    {
        await using var s = await ctx.Store.OpenAsync(ct);
        var (hook, st) = await LoadAsync(s, caller, webhookId, ct);
        WebhookDelivery d;
        if (redeliverId is not null)
        {
            var old = await s.Webhooks.GetDeliveryAsync(redeliverId, ct);
            if (old is null || old.WebhookId != hook.Id) throw CmsException.NotFound("Delivery", redeliverId);
            d = new WebhookDelivery { WebhookId = hook.Id, Event = old.Event, Payload = old.Payload, CreatedAt = ctx.Clock.UtcNow, NextAttemptAt = ctx.Clock.UtcNow };
        }
        else d = WebhookQueue.NewDelivery(hook, WebhookEvents.Ping, st.Key, new JsonObject { ["message"] = "Test delivery from LiteCMS." }, ctx.Clock.UtcNow);
        await s.Webhooks.AddDeliveryAsync(d, ct);
        if (!opts.DryRun) await s.CommitAsync(ct);
        return new WriteResult<DeliveryInfo>($"Queued {(redeliverId is null ? "a test ping" : "a redelivery")} to {new Uri(hook.Url).Host}; the Worker sends it within seconds.",
            opts.DryRun, Info(d));
    }

    private static async Task<(Webhook, Site)> LoadAsync(IStoreSession s, CallerContext caller, string id, CancellationToken ct)
    {
        var hook = await s.Webhooks.GetAsync(id, ct) ?? throw CmsException.NotFound("Webhook", id, "manage_webhooks action=list shows the ids.");
        var site = await s.Sites.GetAsync(hook.SiteId, ct) ?? throw CmsException.NotFound("Site", hook.SiteId);
        caller.Require(site.Id, Permission.ManageIdentity);
        return (hook, site);
    }

    private static string[] ParseEvents(IReadOnlyList<string> events)
    {
        if (events.Count == 0) throw CmsException.Invalid("Pick at least one event.", $"Events: {string.Join(", ", WebhookEvents.All)} (or * for all).");
        foreach (var e in events)
            if (e != "*" && !WebhookEvents.All.Contains(e)) throw CmsException.Invalid($"Unknown event '{e}'.", $"Events: {string.Join(", ", WebhookEvents.All)} (or *).");
        return events.Distinct().Order().ToArray();
    }

    private static WebhookInfo Info(Webhook h, string? secret = null, IReadOnlyList<DeliveryInfo>? recent = null) =>
        new(h.Id, h.Url, h.Events, h.Active, h.FailureStreak, h.CreatedAt, secret, recent);

    private static DeliveryInfo Info(WebhookDelivery d) =>
        new(d.Id, d.Event, d.Status.ToString().ToLowerInvariant(), d.Attempts, d.LastStatusCode, d.LastError, d.CreatedAt, d.DeliveredAt,
            d.Status == DeliveryStatus.Pending ? d.NextAttemptAt : null);
}

/// <summary>Worker side: leases due deliveries, sends them outside any transaction, records the outcome.</summary>
public sealed class WebhookDispatcher(IStore store, IClock clock, ISecretProtector secrets, IWebhookSender sender, bool allowLocalHttp = false)
{
    public static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(12)];
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    public async Task<int> RunDueAsync(int max = 20, CancellationToken ct = default)
    {
        List<(WebhookDelivery D, Webhook H)> batch = [];
        await using (var s = await store.OpenAsync(ct))
        {
            foreach (var d in await s.Webhooks.ClaimDueAsync(clock.UtcNow, max, ct))
            {
                var h = await s.Webhooks.GetAsync(d.WebhookId, ct);
                if (h is null) continue;
                if (!h.Active)
                {
                    d.Status = DeliveryStatus.Failed;
                    d.LastError = "Webhook is paused.";
                    await s.Webhooks.UpdateDeliveryAsync(d, ct);
                    continue;
                }
                d.NextAttemptAt = clock.UtcNow + Lease; // lease: another worker won't pick it up while we send
                await s.Webhooks.UpdateDeliveryAsync(d, ct);
                batch.Add((d, h));
            }
            await s.CommitAsync(ct);
        }

        foreach (var (d, h) in batch)
        {
            int? status = null;
            string? error;
            try
            {
                var url = WebhookUrlGuard.Validate(h.Url, allowLocalHttp);
                var secret = Encoding.UTF8.GetString(secrets.Unprotect(h.SecretProtected));
                var headers = new Dictionary<string, string>
                {
                    ["X-LiteCMS-Event"] = d.Event, ["X-LiteCMS-Delivery"] = d.Id,
                    ["X-LiteCMS-Signature"] = WebhookSignature.Header(secret, d.Payload, clock.UtcNow),
                };
                (status, error) = await sender.SendAsync(url, d.Payload, headers, ct);
            }
            catch (CmsException ex) { error = ex.Message; }
            catch (Exception ex) when (ex is not OperationCanceledException) { error = ex.Message; }

            await using var s = await store.OpenAsync(ct);
            var hook = await s.Webhooks.GetAsync(h.Id, ct);
            d.Attempts++;
            d.LastStatusCode = status;
            d.LastError = error is null ? null : error[..Math.Min(error.Length, 500)];
            if (status is >= 200 and < 300)
            {
                d.Status = DeliveryStatus.Succeeded;
                d.DeliveredAt = clock.UtcNow;
                if (hook is not null && hook.FailureStreak > 0) { hook.FailureStreak = 0; await s.Webhooks.UpdateAsync(hook, ct); }
            }
            else if (d.Attempts > Backoff.Length || status is 410)
            {
                d.Status = DeliveryStatus.Dead;
                if (hook is not null)
                {
                    hook.FailureStreak++;
                    if (hook.FailureStreak >= 5 || status is 410)
                    {
                        hook.Active = false;
                        await s.Audit.AddAsync(new AuditEntry { At = clock.UtcNow, UserId = hook.CreatedBy, SiteId = hook.SiteId, Agent = "worker", Action = "webhook_paused", Flagged = true,
                            Summary = $"Paused webhook {new Uri(hook.Url).Host} after repeated failures ({error ?? status?.ToString()})." }, ct);
                    }
                    await s.Webhooks.UpdateAsync(hook, ct);
                }
            }
            else d.NextAttemptAt = clock.UtcNow + Backoff[d.Attempts - 1];
            await s.Webhooks.UpdateDeliveryAsync(d, ct);
            await s.CommitAsync(ct);
        }
        return batch.Count;
    }
}

/// <summary>Wraps the publisher: every successful publish tells subscribed webhooks what went live or came down.</summary>
public sealed class WebhookPublisher(IPublisher inner, IStore store, IClock clock) : IPublisher
{
    public async Task<PublishJob> PublishAsync(PublishRequest request, CancellationToken ct = default)
    {
        var job = await inner.PublishAsync(request, ct);
        if (job.Status != PublishJobStatus.Succeeded) return job;
        try
        {
            await using var s = await store.OpenAsync(ct);
            if ((await s.Webhooks.ListAsync(request.SiteId, ct)).Count == 0) return job;
            var items = new JsonArray();
            foreach (var it in await s.Items.GetManyAsync(request.ItemIds.ToList(), ct))
            {
                var live = it.LiveVersionId is not null && it.ArchivedAt is null;
                var data = new JsonObject { ["item_id"] = it.Id, ["path"] = it.Path, ["url"] = Paths.TreePathToUrl(it.Path), ["kind"] = it.Kind.ToString().ToLowerInvariant(),
                    ["version_id"] = it.LiveVersionId, ["snapshot"] = job.SnapshotId };
                items.Add(data.DeepClone());
                await WebhookQueue.EnqueueAsync(s, clock, request.SiteId, live ? WebhookEvents.ItemPublished : WebhookEvents.ItemUnpublished, data, ct);
            }
            await WebhookQueue.EnqueueAsync(s, clock, request.SiteId, WebhookEvents.SitePublished, new JsonObject
            {
                ["snapshot"] = job.SnapshotId, ["full_rebuild"] = request.FullRebuild, ["pages_written"] = job.PagesWritten, ["items"] = items,
            }, ct);
            await s.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* notifications never fail a publish */ _ = ex; }
        return job;
    }
}
