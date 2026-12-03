using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LiteCMS.Services;

namespace LiteCMS.Worker;

/// <summary>Indexes saved versions for authoring search. Polls quickly while there is work, backs off when idle.</summary>
public sealed class OutboxWorker(OutboxProcessor processor, ILogger<OutboxWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idle = TimeSpan.FromMilliseconds(250);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var n = await processor.ProcessBatchAsync(100, stoppingToken);
                if (n > 0) { log.LogInformation("Indexed {Count} outbox message(s)", n); idle = TimeSpan.FromMilliseconds(250); continue; }
                idle = TimeSpan.FromMilliseconds(Math.Min(idle.TotalMilliseconds * 2, 2000));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Outbox batch failed; retrying");
                idle = TimeSpan.FromSeconds(5);
            }
            await Task.Delay(idle, stoppingToken);
        }
    }
}

/// <summary>Applies due publish_at / unpublish_at schedules every 15 seconds.</summary>
public sealed class ScheduleWorker(ScheduledPublisher scheduler, ILogger<ScheduleWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                var n = await scheduler.RunDueAsync(stoppingToken);
                if (n > 0) log.LogInformation("Applied {Count} scheduled change(s)", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Scheduled publish failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Embeds new or re-indexed chunks in the background (and re-embeds everything after a model change).</summary>
public sealed class EmbeddingWorker(IServiceProvider services, ILogger<EmbeddingWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backfill = services.GetService(typeof(LiteCMS.Search.EmbeddingBackfill)) as LiteCMS.Search.EmbeddingBackfill;
        if (backfill is null)
        {
            log.LogWarning("Embeddings are off (no model files found). Run scripts/download-model.sh to enable semantic search.");
            return;
        }
        var delay = TimeSpan.FromMilliseconds(500);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var n = await backfill.RunOnceAsync(32, stoppingToken);
                if (n > 0) { log.LogInformation("Embedded {Count} chunk(s)", n); delay = TimeSpan.FromMilliseconds(100); continue; }
                delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 3000));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Embedding batch failed; retrying");
                delay = TimeSpan.FromSeconds(10);
            }
            await Task.Delay(delay, stoppingToken);
        }
    }
}

/// <summary>Hourly: removes expired sign-in challenges, sessions, codes and tokens (tokens are kept a week after expiry so reuse is still detected).</summary>
public sealed class AuthHousekeepingWorker(LiteCMS.Repository.IStore store, LiteCMS.Core.IClock clock, ILogger<AuthHousekeepingWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await using var s = await store.OpenAsync(stoppingToken);
                var n = await s.Auth.PurgeExpiredAsync(clock.UtcNow, stoppingToken);
                await s.CommitAsync(stoppingToken);
                if (n > 0) log.LogInformation("Purged {Count} expired sign-in record(s)", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Sign-in housekeeping failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>Sends due webhook deliveries every 5 seconds.</summary>
public sealed class WebhookWorker(LiteCMS.Services.Webhooks.WebhookDispatcher dispatcher, ILogger<WebhookWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                var n = await dispatcher.RunDueAsync(20, stoppingToken);
                if (n > 0) log.LogInformation("Sent {Count} webhook delivery attempt(s)", n);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Webhook delivery failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

/// <summary>
/// HTTP sender for webhooks with an SSRF guard at connect time: every address the host name resolves to must be public
/// (unless local http is allowed for development), and the socket connects to that checked address, so DNS rebinding
/// can't switch it to an internal one. No redirects, no proxy, no cookies, 10 s timeout, response body ignored.
/// </summary>
public sealed class SafeWebhookSender : LiteCMS.Services.Webhooks.IWebhookSender, IDisposable
{
    private readonly HttpClient _http;

    public SafeWebhookSender(bool allowLocal)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                var addresses = System.Net.IPAddress.TryParse(host, out var literal) ? [literal] : await System.Net.Dns.GetHostAddressesAsync(host, ct);
                var local = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || addresses.All(System.Net.IPAddress.IsLoopback);
                var allowed = addresses.Where(a => LiteCMS.Services.Webhooks.WebhookUrlGuard.IsPublic(a) || (allowLocal && local && System.Net.IPAddress.IsLoopback(a))).ToList();
                if (allowed.Count == 0) throw new HttpRequestException($"Refused: {host} resolves only to private or reserved addresses.");
                var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(allowed[0], context.DnsEndPoint.Port, ct);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            },
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("LiteCMS-Webhooks/0.3");
    }

    public async Task<(int? Status, string? Error)> SendAsync(Uri url, string body, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        try
        {
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)res.StatusCode;
            return (code, code is >= 200 and < 300 ? null : $"HTTP {code}{(code is >= 300 and < 400 ? " (redirects are not followed)" : "")}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return (null, "Timed out after 10 s."); }
        catch (HttpRequestException ex) { return (null, ex.Message); }
    }

    public void Dispose() => _http.Dispose();
}
