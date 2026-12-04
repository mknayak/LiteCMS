using LiteCMS.Services.Review;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace LiteCMS.Hosting;

/// <summary>
/// Runs agent review on submitted drafts. Polls every 2 seconds while there is work and backs off when idle.
/// Safe to run in more than one host: a version is claimed before any model is called.
/// </summary>
public sealed class ReviewWorker(AgentReviewer reviewer, ILogger<ReviewWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("Agent review worker started: reviewing submitted drafts (scorer: {Model}).", reviewer.ModelName);
        var idle = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var done = await reviewer.RunPendingAsync(3, stoppingToken);
                foreach (var r in done)
                    log.LogInformation("Agent review of {Version}: {Outcome} ({Reason})", r.VersionId, r.Outcome, r.Reason);
                idle = done.Count > 0 ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromMilliseconds(Math.Min(idle.TotalMilliseconds * 2, 2000));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Agent review failed; retrying");
                idle = TimeSpan.FromSeconds(5);
            }
            await Task.Delay(idle, stoppingToken);
        }
    }
}
