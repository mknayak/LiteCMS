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
