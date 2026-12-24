using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Mailien.Scripting.Api;

public sealed record EmailAddressView(string Name, string Email)
{
    public string Domain
    {
        get
        {
            var at = Email.LastIndexOf('@');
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
    public bool HasUserLabels => Mailien.Domain.UserLabelResolver.HasUserLabels(Labels);
}

public sealed record ThreadView(
    string Id,
    string Subject,
    int MessageCount,
    int UnreadCount,
    bool IsStarred,
    IReadOnlyList<string> Labels)
{
    public bool HasUserLabels => Mailien.Domain.UserLabelResolver.HasUserLabels(Labels);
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
            var at = Email.LastIndexOf('@');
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

public sealed class CalendarView
{
    private readonly IReadOnlyList<(string AttendeeEmail, DateTimeOffset Start, DateTimeOffset End)> _meetings;
    private readonly DateTimeOffset _now;

    public CalendarView(
        IReadOnlyList<(string AttendeeEmail, DateTimeOffset Start, DateTimeOffset End)> meetings,
        DateTimeOffset now)
    {
        _meetings = meetings;
        _now = now;
    }

    public bool HasMeetingWith(string email, TimeSpan next)
    {
        if (string.IsNullOrWhiteSpace(email) || next <= TimeSpan.Zero)
            return false;

        var endWindow = _now + next;
        foreach (var m in _meetings)
        {
            if (string.Equals(m.AttendeeEmail, email, StringComparison.OrdinalIgnoreCase) &&
                m.End >= _now && m.Start <= endWindow)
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

        var endWindow = _now + next;
        var count = 0;
        foreach (var m in _meetings)
        {
            if (m.End >= _now && m.Start <= endWindow)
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

    private SafeRegexHelper() { }

    public bool IsMatch(string input, string pattern, RegexOptions options = RegexOptions.IgnoreCase) =>
        Regex.IsMatch(input ?? string.Empty, pattern, options | RegexOptions.CultureInvariant, DefaultTimeout);

    public string MatchGroup(string input, string pattern, int group = 1, RegexOptions options = RegexOptions.IgnoreCase)
    {
        var m = Regex.Match(input ?? string.Empty, pattern, options | RegexOptions.CultureInvariant, DefaultTimeout);
        if (!m.Success || group < 0 || group >= m.Groups.Count)
            return string.Empty;
        return m.Groups[group].Value;
    }

    public IReadOnlyList<string> Matches(string input, string pattern, RegexOptions options = RegexOptions.IgnoreCase)
    {
        var matches = Regex.Matches(input ?? string.Empty, pattern, options | RegexOptions.CultureInvariant, DefaultTimeout);
        var list = new List<string>(matches.Count);
        foreach (Match m in matches)
            list.Add(m.Value);
        return list;
    }

    public string Replace(string input, string pattern, string replacement, RegexOptions options = RegexOptions.IgnoreCase) =>
        Regex.Replace(input ?? string.Empty, pattern, replacement ?? string.Empty, options | RegexOptions.CultureInvariant, DefaultTimeout);
}

public sealed record PlannedAction(string Type, IReadOnlyDictionary<string, object?> Params);

public sealed class ActionBuilder
{
    private readonly List<PlannedAction> _actions = [];

    public IReadOnlyList<PlannedAction> Actions => _actions;
    public bool HasActions => _actions.Count > 0;

    public ActionBuilder AddLabel(string label)
    {
        _actions.Add(new("label", new Dictionary<string, object?> { ["label"] = label }));
        return this;
    }

    public ActionBuilder RemoveLabel(string label)
    {
        _actions.Add(new("remove_label", new Dictionary<string, object?> { ["label"] = label }));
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
        _actions.Add(new("classify_labels", p));
        return this;
    }

    public ActionBuilder Archive()
    {
        _actions.Add(new("archive", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder Trash()
    {
        _actions.Add(new("trash", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder Star()
    {
        _actions.Add(new("star", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder MarkRead()
    {
        _actions.Add(new("mark_read", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder MarkUnread()
    {
        _actions.Add(new("mark_unread", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder Snooze(DateTimeOffset until)
    {
        _actions.Add(new("snooze", new Dictionary<string, object?> { ["until"] = until.ToString("O") }));
        return this;
    }

    public ActionBuilder Notify(string? title = null, string? body = null)
    {
        _actions.Add(new("notify", new Dictionary<string, object?> { ["title"] = title, ["body"] = body }));
        return this;
    }

    public ActionBuilder NotifyUrgent(string? title = null, string? body = null)
    {
        _actions.Add(new("notify_urgent", new Dictionary<string, object?> { ["title"] = title, ["body"] = body }));
        return this;
    }

    public ActionBuilder SuppressNotification()
    {
        _actions.Add(new("suppress_notification", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder AddScamScore(int points, string reason)
    {
        _actions.Add(new("add_scam_score", new Dictionary<string, object?> { ["points"] = points, ["reason"] = reason }));
        return this;
    }

    public ActionBuilder EscalateToAi()
    {
        _actions.Add(new("escalate_ai", new Dictionary<string, object?>()));
        return this;
    }

    public ActionBuilder EmitWebhook(string name, object? payload = null)
    {
        _actions.Add(new("webhook", new Dictionary<string, object?> { ["name"] = name, ["payload"] = payload }));
        return this;
    }
}

public sealed class ExtractBuilder
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    public ExtractBuilder Set(string key, object? value)
    {
        if (!string.IsNullOrWhiteSpace(key))
            _values[key] = value;
        return this;
    }

    public IReadOnlyDictionary<string, object?> Build() =>
        new Dictionary<string, object?>(_values, StringComparer.Ordinal);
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
    public SafeRegexHelper Regex => SafeRegexHelper.Instance;
}

public sealed class ScriptBudgetExceededException : Exception
{
    public ScriptBudgetExceededException(string message) : base(message) { }
}

public sealed class ScriptBudget
{
    public const int DefaultMaxTicks = 10_000;
    public const long DefaultMaxAllocatedBytes = 8 * 1024 * 1024;
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMilliseconds(500);

    private readonly Stopwatch _sw;
    private readonly long _startAllocatedBytes;
    private int _ticks;

    public int MaxTicks { get; }
    public TimeSpan Timeout { get; }
    public long MaxAllocatedBytes { get; }
    public int Ticks => _ticks;

    public ScriptBudget(
        int maxTicks = DefaultMaxTicks,
        TimeSpan? timeout = null,
        long maxAllocatedBytes = DefaultMaxAllocatedBytes)
    {
        MaxTicks = maxTicks;
        Timeout = timeout ?? DefaultTimeout;
        MaxAllocatedBytes = maxAllocatedBytes;
        _startAllocatedBytes = GC.GetAllocatedBytesForCurrentThread();
        _sw = Stopwatch.StartNew();
    }

    public void Tick()
    {
        if (++_ticks > MaxTicks)
            throw new ScriptBudgetExceededException($"Script exceeded maximum step budget ({MaxTicks} ticks).");

        if (_sw.Elapsed > Timeout)
            throw new ScriptBudgetExceededException($"Script exceeded maximum execution time ({Timeout.TotalMilliseconds:F0} ms).");

        var allocated = GC.GetAllocatedBytesForCurrentThread() - _startAllocatedBytes;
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
