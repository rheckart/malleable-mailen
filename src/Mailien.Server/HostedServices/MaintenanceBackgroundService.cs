using Mailien.Server.Store;

namespace Mailien.Server.HostedServices;

public sealed class MaintenanceBackgroundService(
    ICloudStore store,
    TimeProvider timeProvider,
    ILogger<MaintenanceBackgroundService> logger) : BackgroundService
{
    readonly ICloudStore store = store;
    readonly TimeProvider timeProvider = timeProvider;
    readonly ILogger<MaintenanceBackgroundService> logger = logger;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var hourlyTimer = new PeriodicTimer(TimeSpan.FromHours(1));
        var lastDaily = this.timeProvider.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await hourlyTimer.WaitForNextTickAsync(stoppingToken))
                    break;

                var now = this.timeProvider.GetUtcNow();
                var (chDel, cacheDel) = await this.store.PurgeExpiredChallengesAndCacheAsync(now, stoppingToken);
                if ((chDel > 0 || cacheDel > 0) && this.logger.IsEnabled(LogLevel.Information))
                    this.logger.LogInformation("Hourly purge complete: challenges={Challenges}, verdict_cache={Cache}", chDel, cacheDel);

                if (now - lastDaily >= TimeSpan.FromHours(24))
                {
                    long evDel = await this.store.PurgeOldStripeEventsAsync(now, stoppingToken);
                    lastDaily = now;
                    if (evDel > 0 && this.logger.IsEnabled(LogLevel.Information))
                        this.logger.LogInformation("Daily purge complete: stripe_events={StripeEvents}", evDel);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Maintenance loop error.");
            }
        }
    }
}
