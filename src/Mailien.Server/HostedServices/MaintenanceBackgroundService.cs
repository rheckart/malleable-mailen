using Mailien.Server.Store;

namespace Mailien.Server.HostedServices;

public sealed class MaintenanceBackgroundService : BackgroundService
{
    private readonly ICloudStore _store;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<MaintenanceBackgroundService> _logger;

    public MaintenanceBackgroundService(
        ICloudStore store,
        TimeProvider timeProvider,
        ILogger<MaintenanceBackgroundService> logger)
    {
        _store = store;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var hourlyTimer = new PeriodicTimer(TimeSpan.FromHours(1));
        var lastDaily = _timeProvider.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await hourlyTimer.WaitForNextTickAsync(stoppingToken))
                    break;

                var now = _timeProvider.GetUtcNow();
                var (chDel, cacheDel) = await _store.PurgeExpiredChallengesAndCacheAsync(now, stoppingToken);
                if (chDel > 0 || cacheDel > 0)
                    _logger.LogInformation("Hourly purge complete: challenges={Challenges}, verdict_cache={Cache}", chDel, cacheDel);

                if (now - lastDaily >= TimeSpan.FromHours(24))
                {
                    var evDel = await _store.PurgeOldStripeEventsAsync(now, stoppingToken);
                    lastDaily = now;
                    if (evDel > 0)
                        _logger.LogInformation("Daily purge complete: stripe_events={StripeEvents}", evDel);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Maintenance loop error.");
            }
        }
    }
}
