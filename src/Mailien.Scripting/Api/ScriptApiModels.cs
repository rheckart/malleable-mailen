using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Mailien.Scripting.Api;

public sealed record EmailAddressView(string Name, string Email)
{
    public string Domain
    {
        get
        {
            int at = Email.LastIndexOf('@');
            return at >= 0 && at < Email.Length - 1
                ? Email[(at + 1)..].Trim().ToLowerInvariant()
                : string.Empty;
        }
    }
}

public sealed record AttachmentView(string Filename, string MimeType, long SizeBytes)
{
    public string Ext => Path.GetExtension(Filename).ToLowerInvariant();
}

public sealed record MessageView(
    string Id,
    string ThreadId,
    string Subject,
    string BodyText,
    string Snippet,
    EmailAddressView From,
    IReadOnlyList<EmailAddressView> To,
    IReadOnlyList<EmailAddressView> Cc,
    DateTimeOffset Date,
    bool IsRead,
    bool IsStarred,
    bool HasListUnsubscribe,
    string AuthResults,
    IReadOnlyList<string> Labels,
    IReadOnlyList<AttachmentView> Attachments,
    IReadOnlyList<string> LinkHosts,
    int LocalScamScore)
{
    public string FromDomain => From.Domain;
    public string Text => BodyText;
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasUserLabels => Domain.UserLabelResolver.HasUserLabels(Labels);
}

public sealed record ThreadView(
    string Id,
    string Subject,
    int MessageCount,
    int UnreadCount,
    bool IsStarred,
    IReadOnlyList<string> Labels)
{
    public bool HasUserLabels => Domain.UserLabelResolver.HasUserLabels(Labels);
}

public sealed record SenderView(
    string Email,
    string DisplayName,
    bool InContacts,
    IReadOnlyList<string> Groups,
    bool HasSentReplyTo)
{
    public string Domain
    {
        get
        {
            int at = Email.LastIndexOf('@');
            return at >= 0 && at < Email.Length - 1
                ? Email[(at + 1)..].Trim().ToLowerInvariant()
                : string.Empty;
        }
    }

    public bool InGroup(string group) =>
        Groups.Any(g => string.Equals(g, group, StringComparison.OrdinalIgnoreCase));
}

public sealed record DomainIntelView(
    string Domain,
    int AgeDays,
    string Registrar,
    bool HasMxRecord,
    bool HasWebRecord,
    string EspHint);

public sealed class CalendarView(
    IReadOnlyList<(string AttendeeEmail, DateTimeOffset Start, DateTimeOffset End)> meetings,
    DateTimeOffset now)
{
    readonly IReadOnlyList<(string AttendeeEmail, DateTimeOffset Start, DateTimeOffset End)> meetings = meetings;
    readonly DateTimeOffset now = now;

    public bool HasMeetingWith(string email, TimeSpan next)
    {
        if (string.IsNullOrWhiteSpace(email) || next <= TimeSpan.Zero)
            return false;

        var endWindow = this.now + next;
        foreach (var (attendeeEmail, start, end) in this.meetings)
        {
            if (string.Equals(attendeeEmail, email, StringComparison.OrdinalIgnoreCase) &&
                end >= this.now && start <= endWindow)
            {
                return true;
            }
        }
        return false;
    }

    public int UpcomingCount(TimeSpan next)
    {
        if (next <= TimeSpan.Zero)
            return 0;

        var endWindow = this.now + next;
        int count = 0;
        foreach (var (_, start, end) in this.meetings)
        {
            if (end >= this.now && start <= endWindow)
                count++;
        }
        return count;
    }
}

public sealed record UserView(string Email, string DisplayName);

public sealed class SafeRegexHelper
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(100);
    public static readonly SafeRegexHelper Instance = new();

    SafeRegexHelper() { }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as instance members for Roslyn rule/extractor script API compatibility (ctx.Regex.IsMatch/MatchGroup/Matches/Replace).")]
    public bool IsMatch(string input, string pattern, RegexOptions options = RegexOptions.IgnoreCase) =>
        Regex.IsMatch(input ?? string.Empty, pattern, options | RegexOptions.CultureInvariant, DefaultTimeout);

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as instance members for Roslyn rule/extractor script API compatibility (ctx.Regex.IsMatch/MatchGroup/Matches/Replace).")]
    public string MatchGroup(string input, string pattern, int group = 1, RegexOptions options = RegexOptions.IgnoreCase)
    {
        var m = Regex.Match(input ?? string.Empty, pattern, options | RegexOptions.CultureInvariant, DefaultTimeout);
        return !m.Success || group < 0 || group >= m.Groups.Count ? string.Empty : m.Groups[group].Value;
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as instance members for Roslyn rule/extractor script API compatibility (ctx.Regex.IsMatch/MatchGroup/Matches/Replace).")]
    public IReadOnlyList<string> Matches(string input, string pattern, RegexOptions options = RegexOptions.IgnoreCase)
    {
        var matches = Regex.Matches(input ?? string.Empty, pattern, options | RegexOptions.CultureInvariant, DefaultTimeout);
        var list = new List<string>(matches.Count);
        foreach (Match m in matches)
            list.Add(m.Value);
        return list;
    }

    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as instance members for Roslyn rule/extractor script API compatibility (ctx.Regex.IsMatch/MatchGroup/Matches/Replace).")]
    public string Replace(string input, string pattern, string replacement, RegexOptions options = RegexOptions.IgnoreCase) =>
        Regex.Replace(input ?? string.Empty, pattern, replacement ?? string.Empty, options | RegexOptions.CultureInvariant, DefaultTimeout);
}

public sealed record PlannedAction(string Type, IReadOnlyDictionary<string, object?> Params);

public sealed class ActionBuilder
{
    readonly List<PlannedAction> actions = [];

    public IReadOnlyList<PlannedAction> Actions => actions;
    public bool HasActions => actions.Count > 0;

    public ActionBuilder AddLabel(string label)
    {
        actions.Add(new("label", new Dictionary<string, object?> { ["label"] = label }));
        return this;
    }

    public ActionBuilder RemoveLabel(string label)
    {
        actions.Add(new("remove_label", new Dictionary<string, object?> { ["label"] = label }));
        return this;
    }

    public ActionBuilder ClassifyLabels(
        string? decisionModel = null,
        double? confidenceThreshold = null,
        bool fallbackToChatClient = true,
        bool onlyExistingUserLabels = true,
        bool keepInInbox = true)
    {
        var p = new Dictionary<string, object?>
        {
            ["fallbackToChatClient"] = fallbackToChatClient,
            ["onlyExistingUserLabels"] = onlyExistingUserLabels,
            ["keepInInbox"] = keepInInbox
        };
        if (!string.IsNullOrWhiteSpace(decisionModel))
            p["decisionModel"] = decisionModel.Trim();
        if (confidenceThreshold.HasValue)
            p["confidenceThreshold"] = confidenceThreshold.Value;
        actions.Add(new("classify_labels", p));
        return this;
    }

    public ActionBuilder Archive()
    {
        actions.Add(new("archive", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder Trash()
    {
        actions.Add(new("trash", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder Star()
    {
        actions.Add(new("star", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder MarkRead()
    {
        actions.Add(new("mark_read", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder MarkUnread()
    {
        actions.Add(new("mark_unread", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder Snooze(DateTimeOffset until)
    {
        actions.Add(new("snooze", new Dictionary<string, object?> { ["until"] = until.ToString("O") }));
        return this;
    }

    public ActionBuilder Notify(string? title = null, string? body = null)
    {
        actions.Add(new("notify", new Dictionary<string, object?> { ["title"] = title, ["body"] = body }));
        return this;
    }

    public ActionBuilder NotifyUrgent(string? title = null, string? body = null)
    {
        actions.Add(new("notify_urgent", new Dictionary<string, object?> { ["title"] = title, ["body"] = body }));
        return this;
    }

    public ActionBuilder SuppressNotification()
    {
        actions.Add(new("suppress_notification", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder AddScamScore(int points, string reason)
    {
        actions.Add(new("add_scam_score", new Dictionary<string, object?> { ["points"] = points, ["reason"] = reason }));
        return this;
    }

    public ActionBuilder EscalateToAi()
    {
        actions.Add(new("escalate_ai", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder EmitWebhook(string name, object? payload = null)
    {
        actions.Add(new("webhook", new Dictionary<string, object?> { ["name"] = name, ["payload"] = payload }));
        return this;
    }
}

public sealed class ExtractBuilder
{
    readonly Dictionary<string, object?> values = [with(StringComparer.Ordinal)];

    public ExtractBuilder Set(string key, object? value)
    {
        if (!string.IsNullOrWhiteSpace(key))
            values[key] = value;
        return this;
    }

    public IReadOnlyDictionary<string, object?> Build() =>
        new Dictionary<string, object?>(values, StringComparer.Ordinal);
}

public sealed class RuleContext
{
    public required MessageView Message { get; init; }
    public required ThreadView Thread { get; init; }
    public required SenderView Sender { get; init; }
    public required DomainIntelView Domain { get; init; }
    public required CalendarView Calendar { get; init; }
    public required UserView Me { get; init; }
    public required DateTimeOffset Now { get; init; }
    public ActionBuilder Actions { get; } = new();
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property on RuleContext so Roslyn scripts can access ctx.Regex.")]
    public SafeRegexHelper Regex => SafeRegexHelper.Instance;
}

public sealed class ExtractorContext
{
    public required MessageView Message { get; init; }
    public required ThreadView Thread { get; init; }
    public required SenderView Sender { get; init; }
    public required DomainIntelView Domain { get; init; }
    public required DateTimeOffset Now { get; init; }
    public ExtractBuilder Extract { get; } = new();
    [SuppressMessage("Performance", "CA1822:Mark members as static", Justification = "Exposed as an instance property on ExtractorContext so Roslyn scripts can access ctx.Regex.")]
    public SafeRegexHelper Regex => SafeRegexHelper.Instance;
}

public sealed class ScriptBudgetExceededException(string message) : Exception(message)
{
}

public sealed class ScriptBudget(
    int maxTicks = ScriptBudget.DefaultMaxTicks,
    TimeSpan? timeout = null,
    long maxAllocatedBytes = ScriptBudget.DefaultMaxAllocatedBytes)
{
    public const int DefaultMaxTicks = 10_000;
    public const long DefaultMaxAllocatedBytes = 8 * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(500);

    readonly Stopwatch sw = Stopwatch.StartNew();
    readonly long startAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();

    public int MaxTicks { get; } = maxTicks;
    public TimeSpan Timeout { get; } = timeout ?? DefaultTimeout;
    public long MaxAllocatedBytes { get; } = maxAllocatedBytes;
    public int Ticks { get; private set; }

    public void Tick()
    {
        if (++Ticks > MaxTicks)
            throw new ScriptBudgetExceededException($"Script exceeded maximum step budget ({MaxTicks} ticks).");

        if (sw.Elapsed > Timeout)
            throw new ScriptBudgetExceededException($"Script exceeded maximum execution time ({Timeout.TotalMilliseconds:F0} ms).");

        long allocated = GC.GetAllocatedBytesForCurrentThread() - startAllocatedBytes;
        if (allocated > MaxAllocatedBytes)
            throw new ScriptBudgetExceededException($"Script exceeded maximum memory allocation budget ({MaxAllocatedBytes} bytes).");
    }
}

public interface IMailienCompiledRule
{
    bool Execute(RuleContext ctx, ScriptBudget budget);
}

public interface IMailienCompiledExtractor
{
    IReadOnlyDictionary<string, object?> Execute(ExtractorContext ctx, ScriptBudget budget);
}
