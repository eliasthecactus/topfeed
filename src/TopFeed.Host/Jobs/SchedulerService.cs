using TopFeed.Infrastructure.Sync;

namespace TopFeed.Host.Jobs;

/// <summary>
/// Runs the sync cycle periodically. The orchestrator itself makes sure only one cycle runs at a time, also across
/// instances (PostgreSQL advisory lock), for scheduled and manual runs alike.
/// </summary>
public sealed class SchedulerService(SyncOrchestrator orchestrator, IConfiguration config, ILogger<SchedulerService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.GetValue("Scheduler:Enabled", true))
        {
            log.LogInformation("Scheduler disabled by configuration");
            return;
        }
        var interval = TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Scheduler:IntervalMinutes", 15)));
        await Task.Delay(TimeSpan.FromSeconds(config.GetValue("Scheduler:StartDelaySeconds", 10)), stoppingToken);

        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                var result = await orchestrator.RunAsync("scheduled", ct: stoppingToken);
                if (result.Status == "skipped") log.LogInformation("Scheduled run skipped: {Reason}", result.Summary);
                else log.LogInformation("Scheduled run {Status} (dry run: {Dry})", result.Status, result.DryRun);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Scheduled run failed");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
