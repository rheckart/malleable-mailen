using System.Text.Json;
using Cronos;
using Mailien.Domain;
using Mailien.Server.Store;
using Mailien.Specs;

namespace Mailien.Server.Automations;

public interface IScheduledJobExecutor
{
    Task ExecuteAsync(ScheduledJobRecord job, CancellationToken ct = default);
}

public sealed class LoggingScheduledJobExecutor : IScheduledJobExecutor
{
    private readonly ILogger<LoggingScheduledJobExecutor> _logger;

    public LoggingScheduledJobExecutor(ILogger<LoggingScheduledJobExecutor> logger)
    {
        _logger = logger;
    }

    public Task ExecuteAsync(ScheduledJobRecord job, CancellationToken ct = default)
    {
        // Privacy invariant: never log payload_json contents.
        _logger.LogInformation("Executed scheduled job {JobId} (kind={Kind}, run_at={RunAt})", job.Id, job.Kind, job.RunAt);
        return Task.CompletedTask;
    }
}

public sealed class BackgroundAutomationService : BackgroundService
{
    private const int DefaultBatchSize = 50;
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(30);

    private readonly IPhase4Store _store;
    private readonly IScheduledJobExecutor _executor;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BackgroundAutomationService> _logger;
    private readonly TimeSpan _pollInterval;

    public BackgroundAutomationService(
        IPhase4Store store,
        IScheduledJobExecutor executor,
        TimeProvider timeProvider,
        ILogger<BackgroundAutomationService> logger,
        TimeSpan? pollInterval = null)
    {
        _store = store;
        _executor = executor;
        _timeProvider = timeProvider;
        _logger = logger;
        _pollInterval = pollInterval is { } pi && pi > TimeSpan.Zero ? pi : DefaultPollInterval;
    }

    public static bool TryParseCron(string? expression, out CronExpression? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        var trimmed = expression.Trim();
        var fields = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var format = fields.Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard;
        return CronExpression.TryParse(trimmed, format, out parsed);
    }

    public static DateTimeOffset? GetNextCronOccurrence(string expression, DateTimeOffset fromUtc)
    {
        if (!TryParseCron(expression, out var parsed) || parsed is null)
            return null;

        return parsed.GetNextOccurrence(fromUtc.ToUniversalTime(), TimeZoneInfo.Utc, inclusive: false);
    }

    public async Task<int> EnqueueDueCronRulesOnceAsync(
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken ct = default)
    {
        var startUtc = windowStart.ToUniversalTime();
        var endUtc = windowEnd.ToUniversalTime();
        if (endUtc <= startUtc)
            return 0;

        var automations = await _store.ListEnabledServerAutomationsAsync(ct);
        var enqueued = 0;

        foreach (var automation in automations)
        {
            WorkspaceSpec spec;
            try
            {
                spec = WorkspaceSpecCodec.DeserializeYaml(automation.SpecYaml);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Skipping invalid automation spec for user {UserId} ({ErrorType})",
                    automation.UserId, ex.GetType().Name);
                continue;
            }

            foreach (var rule in spec.Rules)
            {
                if (!rule.Enabled ||
                    !string.Equals(rule.On, "schedule.cron", StringComparison.OrdinalIgnoreCase) ||
                    !ServerRuleRunner.IsServerTarget(rule.RunOn) ||
                    !TryParseCron(rule.Schedule, out var cron) ||
                    cron is null)
                {
                    continue;
                }

                var next = cron.GetNextOccurrence(startUtc, TimeZoneInfo.Utc, inclusive: false);
                if (next is not { } runAt || runAt > endUtc)
                    continue;

                var payload = JsonSerializer.Serialize(new { rule_id = rule.Id, rule_name = rule.Name });
                if (await _store.TryCreateCronDigestJobIfAbsentAsync(automation.UserId, runAt, rule.Id, payload, endUtc, ct))
                    enqueued++;
            }
        }

        return enqueued;
    }

    public async Task<int> ProcessDueJobsOnceAsync(CancellationToken ct = default)
    {
        var now = _timeProvider.GetUtcNow();
        var jobs = await _store.ClaimDueJobsAsync(now, DefaultBatchSize, ct);
        var processed = 0;

        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await _executor.ExecuteAsync(job, ct);
                await _store.CompleteJobAsync(job.Id, _timeProvider.GetUtcNow(), ct);
                processed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                var safeErr = $"{ex.GetType().Name}: {ex.Message}";
                _logger.LogError("Scheduled job {JobId} (kind={Kind}) failed: {ErrorType}",
                    job.Id, job.Kind, ex.GetType().Name);
                await _store.FailJobAsync(job.Id, safeErr, _timeProvider.GetUtcNow(), ct);
                processed++;
            }
        }

        return processed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        var lastCronCheck = _timeProvider.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;

                var now = _timeProvider.GetUtcNow();
                await EnqueueDueCronRulesOnceAsync(lastCronCheck, now, stoppingToken);
                lastCronCheck = now;

                await ProcessDueJobsOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background automation loop error.");
            }
        }
    }
}
