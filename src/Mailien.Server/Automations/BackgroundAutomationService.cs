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

public sealed class LoggingScheduledJobExecutor(ILogger<LoggingScheduledJobExecutor> logger) : IScheduledJobExecutor
{
    readonly ILogger<LoggingScheduledJobExecutor> logger = logger;

    public Task ExecuteAsync(ScheduledJobRecord job, CancellationToken ct = default)
    {
        // Privacy invariant: never log payload_json contents.
        if (this.logger.IsEnabled(LogLevel.Information))
            this.logger.LogInformation("Executed scheduled job {JobId} (kind={Kind}, run_at={RunAt})", job.Id, job.Kind, job.RunAt);
        return Task.CompletedTask;
    }
}

public sealed class BackgroundAutomationService(
    IPhase4Store store,
    IScheduledJobExecutor executor,
    TimeProvider timeProvider,
    ILogger<BackgroundAutomationService> logger,
    TimeSpan? pollInterval = null) : BackgroundService
{
    const int DefaultBatchSize = 50;
    static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(30);

    readonly IPhase4Store store = store;
    readonly IScheduledJobExecutor executor = executor;
    readonly TimeProvider timeProvider = timeProvider;
    readonly ILogger<BackgroundAutomationService> logger = logger;
    readonly TimeSpan pollInterval = pollInterval is { } pi && pi > TimeSpan.Zero ? pi : DefaultPollInterval;

    public static bool TryParseCron(string? expression, out CronExpression? parsed)
    {
        parsed = null;
        if (string.IsNullOrWhiteSpace(expression))
            return false;

        string trimmed = expression.Trim();
        string[] fields = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var format = fields.Length == 6 ? CronFormat.IncludeSeconds : CronFormat.Standard;
        return CronExpression.TryParse(trimmed, format, out parsed);
    }

    public static DateTimeOffset? GetNextCronOccurrence(string expression, DateTimeOffset fromUtc) =>
        !TryParseCron(expression, out var parsed) || parsed is null
            ? null
            : parsed.GetNextOccurrence(fromUtc.ToUniversalTime(), TimeZoneInfo.Utc, inclusive: false);

    public async Task<int> EnqueueDueCronRulesOnceAsync(
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken ct = default)
    {
        var startUtc = windowStart.ToUniversalTime();
        var endUtc = windowEnd.ToUniversalTime();
        if (endUtc <= startUtc)
            return 0;

        var automations = await this.store.ListEnabledServerAutomationsAsync(ct);
        int enqueued = 0;

        foreach (var automation in automations)
        {
            WorkspaceSpec spec;
            try
            {
                spec = WorkspaceSpecCodec.DeserializeYaml(automation.SpecYaml);
            }
            catch (Exception ex)
            {
                this.logger.LogWarning("Skipping invalid automation spec for user {UserId} ({ErrorType})",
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

                string payload = JsonSerializer.Serialize(new { rule_id = rule.Id, rule_name = rule.Name });
                if (await this.store.TryCreateCronDigestJobIfAbsentAsync(automation.UserId, runAt, rule.Id, payload, endUtc, ct))
                    enqueued++;
            }
        }

        return enqueued;
    }

    public async Task<int> ProcessDueJobsOnceAsync(CancellationToken ct = default)
    {
        var now = this.timeProvider.GetUtcNow();
        var jobs = await this.store.ClaimDueJobsAsync(now, DefaultBatchSize, ct);
        int processed = 0;

        foreach (var job in jobs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await this.executor.ExecuteAsync(job, ct);
                await this.store.CompleteJobAsync(job.Id, this.timeProvider.GetUtcNow(), ct);
                processed++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                string safeErr = $"{ex.GetType().Name}: {ex.Message}";
                this.logger.LogError("Scheduled job {JobId} (kind={Kind}) failed: {ErrorType}",
                    job.Id, job.Kind, ex.GetType().Name);
                await this.store.FailJobAsync(job.Id, safeErr, this.timeProvider.GetUtcNow(), ct);
                processed++;
            }
        }

        return processed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(this.pollInterval);
        var lastCronCheck = this.timeProvider.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;

                var now = this.timeProvider.GetUtcNow();
                _ = await EnqueueDueCronRulesOnceAsync(lastCronCheck, now, stoppingToken);
                lastCronCheck = now;

                _ = await ProcessDueJobsOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Background automation loop error.");
            }
        }
    }
}
