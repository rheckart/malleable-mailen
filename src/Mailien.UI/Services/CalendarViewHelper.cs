using System.Globalization;
using System.Text.RegularExpressions;

namespace Mailien.UI.Services;

public sealed record CalendarDayCell(
    DateOnly Date,
    bool InMonth,
    bool IsToday,
    bool IsAnchor);

public sealed record CalendarDedupeResult(
    IReadOnlyList<UiCalendarEventView> Events,
    int DuplicateCount);

public static partial class CalendarViewHelper
{
    public const string SettingDeduplicateEvents = "calendar_dedupe_events";

    public static readonly IReadOnlyList<string> AllModes = ["day", "workweek", "week", "month", "agenda"];

    public static string NormalizeMode(string? mode)
    {
        var norm = (mode ?? string.Empty).Trim().ToLowerInvariant();
        return norm switch
        {
            "day" => "day",
            "workweek" or "workday" or "work_week" or "work-week" => "workweek",
            "week" => "week",
            "agenda" => "agenda",
            _ => "month"
        };
    }

    public static string ModeDisplayLabel(string mode) => NormalizeMode(mode) switch
    {
        "day" => "Day",
        "workweek" => "Work Week",
        "week" => "Week",
        "agenda" => "Agenda",
        _ => "Month"
    };

    public static (DateTimeOffset Start, DateTimeOffset End) ComputeQueryRange(DateOnly anchor, string mode)
    {
        var tz = TimeZoneInfo.Local;
        DateOnly startDate;
        DateOnly endDate;

        if (NormalizeMode(mode) == "agenda")
        {
            startDate = anchor;
            endDate = anchor.AddDays(31);
        }
        else
        {
            var firstOfMonth = new DateOnly(anchor.Year, anchor.Month, 1);
            startDate = firstOfMonth.AddDays(-14);
            endDate = firstOfMonth.AddDays(50);
        }

        return (ToLocalStartOfDay(startDate, tz), ToLocalStartOfDay(endDate, tz));
    }

    private static DateTimeOffset ToLocalStartOfDay(DateOnly date, TimeZoneInfo tz)
    {
        var dt = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(dt, tz.GetUtcOffset(dt));
    }

    public static DateOnly StepAnchor(DateOnly anchor, string mode, int delta)
    {
        if (delta == 0)
            return anchor;

        return NormalizeMode(mode) switch
        {
            "day" => anchor.AddDays(delta),
            "workweek" or "week" => anchor.AddDays(delta * 7),
            "agenda" => anchor.AddDays(delta * 30),
            _ => anchor.AddMonths(delta)
        };
    }

    public static string FormatHeaderTitle(DateOnly anchor, string mode, DayOfWeek firstDow = DayOfWeek.Sunday)
    {
        var norm = NormalizeMode(mode);
        if (norm == "day")
            return anchor.ToDateTime(TimeOnly.MinValue).ToString("dddd, MMM d, yyyy", CultureInfo.InvariantCulture);

        if (norm == "workweek")
        {
            var days = BuildWorkWeekDays(anchor);
            return FormatDateRange(days[0].Date, days[^1].Date);
        }

        if (norm == "week")
        {
            var days = BuildWeekDays(anchor, firstDow);
            return FormatDateRange(days[0].Date, days[^1].Date);
        }

        if (norm == "agenda")
            return FormatDateRange(anchor, anchor.AddDays(30));

        return anchor.ToDateTime(TimeOnly.MinValue).ToString("MMMM yyyy", CultureInfo.InvariantCulture);
    }

    public static string FormatDateRange(DateOnly start, DateOnly end)
    {
        if (start.Year == end.Year && start.Month == end.Month)
            return $"{start.ToDateTime(TimeOnly.MinValue):MMM} {start.Day} – {end.Day}, {start.Year}";
        if (start.Year == end.Year)
            return $"{start.ToDateTime(TimeOnly.MinValue):MMM d} – {end.ToDateTime(TimeOnly.MinValue):MMM d}, {start.Year}";
        return $"{start.ToDateTime(TimeOnly.MinValue):MMM d, yyyy} – {end.ToDateTime(TimeOnly.MinValue):MMM d, yyyy}";
    }

    public static IReadOnlyList<CalendarDayCell> BuildMonthGrid(
        DateOnly anchor,
        DayOfWeek firstDow = DayOfWeek.Sunday,
        DateOnly? today = null)
    {
        var effectiveToday = today ?? DateOnly.FromDateTime(DateTime.Now);
        var firstOfMonth = new DateOnly(anchor.Year, anchor.Month, 1);
        var offset = ((int)firstOfMonth.DayOfWeek - (int)firstDow + 7) % 7;
        var gridStart = firstOfMonth.AddDays(-offset);
        var cells = new List<CalendarDayCell>(42);

        for (var i = 0; i < 42; i++)
        {
            var d = gridStart.AddDays(i);
            cells.Add(new CalendarDayCell(
                Date: d,
                InMonth: d.Month == anchor.Month && d.Year == anchor.Year,
                IsToday: d == effectiveToday,
                IsAnchor: d == anchor));
        }

        return cells;
    }

    public static IReadOnlyList<CalendarDayCell> BuildWeekDays(
        DateOnly anchor,
        DayOfWeek firstDow = DayOfWeek.Sunday,
        DateOnly? today = null)
    {
        var effectiveToday = today ?? DateOnly.FromDateTime(DateTime.Now);
        var offset = ((int)anchor.DayOfWeek - (int)firstDow + 7) % 7;
        var start = anchor.AddDays(-offset);
        var days = new List<CalendarDayCell>(7);

        for (var i = 0; i < 7; i++)
        {
            var d = start.AddDays(i);
            days.Add(new CalendarDayCell(
                Date: d,
                InMonth: d.Month == anchor.Month && d.Year == anchor.Year,
                IsToday: d == effectiveToday,
                IsAnchor: d == anchor));
        }

        return days;
    }

    public static IReadOnlyList<CalendarDayCell> BuildWorkWeekDays(
        DateOnly anchor,
        DateOnly? today = null)
    {
        var effectiveToday = today ?? DateOnly.FromDateTime(DateTime.Now);
        var diff = ((int)anchor.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        var monday = anchor.AddDays(-diff);
        var days = new List<CalendarDayCell>(5);

        for (var i = 0; i < 5; i++)
        {
            var d = monday.AddDays(i);
            days.Add(new CalendarDayCell(
                Date: d,
                InMonth: d.Month == anchor.Month && d.Year == anchor.Year,
                IsToday: d == effectiveToday,
                IsAnchor: d == anchor));
        }

        return days;
    }

    public static string BuildDedupeKey(UiCalendarEventView ev)
    {
        var normTitle = WhitespaceRegex().Replace(ev.Title ?? string.Empty, " ").Trim().ToLowerInvariant();
        if (ev.IsAllDay)
        {
            var sDate = GetEventLocalStartDate(ev);
            var eDate = GetEventLocalEndDate(ev, inclusive: false);
            return $"A|{normTitle}|{sDate:yyyy-MM-dd}|{eDate:yyyy-MM-dd}";
        }

        var startMin = ev.Start.ToUnixTimeSeconds() / 60L;
        var endMin = ev.End.ToUnixTimeSeconds() / 60L;
        return $"T|{normTitle}|{startMin}|{endMin}";
    }

    public static int ScoreEventForDedupe(UiCalendarEventView ev, UiCalendarInfo? cal)
    {
        var score = 0;
        var isReadOnly = cal?.IsReadOnly ?? ev.IsReadOnly;
        if (!isReadOnly)
            score += 100;
        if (cal?.IsDefault == true)
            score += 40;
        if (!string.IsNullOrWhiteSpace(ev.Location))
            score += 5;
        if (!string.IsNullOrWhiteSpace(ev.Description))
            score += 5;
        if (ev.AttendeeEmails.Count > 0)
            score += 5;
        return score;
    }

    public static CalendarDedupeResult ApplyDeduplication(
        IReadOnlyList<UiCalendarEventView> events,
        IReadOnlyDictionary<string, UiCalendarInfo> calendars,
        bool filterDuplicates)
    {
        if (events.Count == 0)
            return new CalendarDedupeResult([], 0);

        var bestIndexByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var bestScoreByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        var marked = new List<UiCalendarEventView>(events.Count);

        foreach (var raw in events)
        {
            var ev = raw with { IsDuplicate = false };
            var key = BuildDedupeKey(ev);
            calendars.TryGetValue(ev.CalendarId, out var cal);
            var score = ScoreEventForDedupe(ev, cal);

            if (!bestIndexByKey.TryGetValue(key, out var existingIdx))
            {
                bestIndexByKey[key] = marked.Count;
                bestScoreByKey[key] = score;
                marked.Add(ev);
                continue;
            }

            var curScore = bestScoreByKey[key];
            var cur = marked[existingIdx];
            var tieBetter = score == curScore &&
                            (!string.Equals(ev.CalendarId, cur.CalendarId, StringComparison.Ordinal)
                                ? string.CompareOrdinal(ev.CalendarId, cur.CalendarId) < 0
                                : string.CompareOrdinal(ev.Id, cur.Id) < 0);

            if (score > curScore || tieBetter)
            {
                marked[existingIdx] = cur with { IsDuplicate = true };
                bestIndexByKey[key] = marked.Count;
                bestScoreByKey[key] = score;
                marked.Add(ev);
            }
            else
            {
                marked.Add(ev with { IsDuplicate = true });
            }
        }

        var duplicateCount = marked.Count(e => e.IsDuplicate);
        IEnumerable<UiCalendarEventView> output = filterDuplicates ? marked.Where(e => !e.IsDuplicate) : marked;
        var sorted = output
            .OrderBy(e => e.Start)
            .ThenBy(e => e.End)
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CalendarDedupeResult(sorted, duplicateCount);
    }

    public static Dictionary<DateOnly, List<UiCalendarEventView>> GroupEventsByLocalDate(
        IReadOnlyList<UiCalendarEventView> events,
        DateOnly rangeStart,
        DateOnly rangeEnd)
    {
        var map = new Dictionary<DateOnly, List<UiCalendarEventView>>();

        foreach (var ev in events)
        {
            var sDate = GetEventLocalStartDate(ev);
            var eDate = GetEventLocalEndDate(ev, inclusive: true);
            if (eDate < sDate)
                eDate = sDate;

            var clampedStart = sDate < rangeStart ? rangeStart : sDate;
            var clampedEnd = eDate > rangeEnd ? rangeEnd : eDate;
            if (clampedEnd < clampedStart)
                continue;

            for (var d = clampedStart; d <= clampedEnd; d = d.AddDays(1))
            {
                if (!map.TryGetValue(d, out var list))
                {
                    list = [];
                    map[d] = list;
                }
                list.Add(ev);
            }
        }

        foreach (var list in map.Values)
        {
            list.Sort((a, b) =>
            {
                if (a.IsAllDay != b.IsAllDay)
                    return a.IsAllDay ? -1 : 1;
                var startCmp = a.Start.CompareTo(b.Start);
                return startCmp != 0 ? startCmp : string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
            });
        }

        return map;
    }

    public static int[] ComputeWorkdayHours(
        IEnumerable<UiCalendarEventView> timedEvents,
        int defaultStartHour = 8,
        int defaultEndHour = 18)
    {
        var minHour = Math.Clamp(defaultStartHour, 0, 23);
        var maxHour = Math.Clamp(defaultEndHour, minHour, 23);

        foreach (var ev in timedEvents)
        {
            if (ev.IsAllDay)
                continue;
            var localStart = ev.Start.ToLocalTime();
            var localEnd = ev.End.ToLocalTime();
            if (localStart.Hour < minHour)
                minHour = localStart.Hour;
            var endHour = localEnd.Date > localStart.Date
                ? 23
                : (localEnd.Minute > 0 ? localEnd.Hour : Math.Max(localStart.Hour, localEnd.Hour - 1));
            if (endHour > maxHour)
                maxHour = Math.Clamp(endHour, 0, 23);
        }

        var hours = new int[maxHour - minHour + 1];
        for (var i = 0; i < hours.Length; i++)
            hours[i] = minHour + i;
        return hours;
    }

    public static DateOnly GetEventLocalStartDate(UiCalendarEventView ev)
    {
        if (ev.IsAllDay)
        {
            // All-day events are frequently stored as UTC midnight; preserve calendar date without timezone shift.
            var utc = ev.Start.UtcDateTime;
            if (utc.TimeOfDay == TimeSpan.Zero)
                return DateOnly.FromDateTime(utc);
        }
        return DateOnly.FromDateTime(ev.Start.ToLocalTime().DateTime);
    }

    public static DateOnly GetEventLocalEndDate(UiCalendarEventView ev, bool inclusive)
    {
        var startDate = GetEventLocalStartDate(ev);
        if (ev.IsAllDay)
        {
            var utcEnd = ev.End.UtcDateTime;
            DateOnly rawEndDate;
            if (utcEnd.TimeOfDay == TimeSpan.Zero)
            {
                rawEndDate = DateOnly.FromDateTime(utcEnd);
                if (inclusive && rawEndDate > startDate)
                    return rawEndDate.AddDays(-1);
                return rawEndDate < startDate ? startDate : rawEndDate;
            }
            rawEndDate = DateOnly.FromDateTime(ev.End.ToLocalTime().DateTime);
            if (inclusive && ev.End.ToLocalTime().TimeOfDay == TimeSpan.Zero && rawEndDate > startDate)
                return rawEndDate.AddDays(-1);
            return rawEndDate < startDate ? startDate : rawEndDate;
        }

        var localEnd = ev.End.ToLocalTime();
        var endDate = DateOnly.FromDateTime(localEnd.DateTime);
        if (inclusive && localEnd.TimeOfDay == TimeSpan.Zero && endDate > startDate)
            return endDate.AddDays(-1);
        return endDate < startDate ? startDate : endDate;
    }

    public static string SafeColor(string? hex, string fallback = "#7ab89d")
    {
        if (!string.IsNullOrWhiteSpace(hex))
        {
            var trimmed = hex.Trim();
            if (HexColorRegex().IsMatch(trimmed))
                return trimmed;
        }
        return fallback;
    }

    public static string FormatTimeRange(UiCalendarEventView ev)
    {
        if (ev.IsAllDay)
            return "All Day";
        var s = ev.Start.ToLocalTime();
        var e = ev.End.ToLocalTime();
        return $"{s:HH:mm} – {e:HH:mm}";
    }

    public static string FormatStartTimeShort(UiCalendarEventView ev)
    {
        if (ev.IsAllDay)
            return string.Empty;
        return ev.Start.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();
}
