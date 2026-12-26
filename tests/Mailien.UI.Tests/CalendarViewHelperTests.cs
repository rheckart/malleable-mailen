using Mailien.UI.Services;
using Xunit;

namespace Mailien.UI.Tests;

public sealed class CalendarViewHelperTests
{
    [Fact]
    public void NormalizeMode_HandlesWorkdayAliasesAndDefaultsToMonth()
    {
        Assert.Equal("day", CalendarViewHelper.NormalizeMode("DAY"));
        Assert.Equal("workweek", CalendarViewHelper.NormalizeMode("workday"));
        Assert.Equal("workweek", CalendarViewHelper.NormalizeMode("workweek"));
        Assert.Equal("workweek", CalendarViewHelper.NormalizeMode("work-week"));
        Assert.Equal("workweek", CalendarViewHelper.NormalizeMode("work_week"));
        Assert.Equal("week", CalendarViewHelper.NormalizeMode("week"));
        Assert.Equal("agenda", CalendarViewHelper.NormalizeMode("agenda"));
        Assert.Equal("month", CalendarViewHelper.NormalizeMode("unknown"));
    }

    [Fact]
    public void BuildGrids_WorkWeek_Week_Month_AndStepAnchor_Work()
    {
        var anchor = new DateOnly(2026, 12, 25); // Friday
        var month = CalendarViewHelper.BuildMonthGrid(anchor, DayOfWeek.Sunday, anchor);
        Assert.Equal(42, month.Count);
        Assert.Contains(month, c => c.Date == anchor && c.InMonth && c.IsToday && c.IsAnchor);

        var workWeek = CalendarViewHelper.BuildWorkWeekDays(anchor, anchor);
        Assert.Equal(5, workWeek.Count);
        Assert.Equal(DayOfWeek.Monday, workWeek[0].Date.DayOfWeek);
        Assert.Equal(new DateOnly(2026, 12, 21), workWeek[0].Date);
        Assert.Equal(DayOfWeek.Friday, workWeek[4].Date.DayOfWeek);
        Assert.Equal(new DateOnly(2026, 12, 25), workWeek[4].Date);

        // Weekend anchor still maps to that week's Mon-Fri.
        var sundayWorkWeek = CalendarViewHelper.BuildWorkWeekDays(new DateOnly(2026, 12, 27));
        Assert.Equal(new DateOnly(2026, 12, 21), sundayWorkWeek[0].Date);

        var week = CalendarViewHelper.BuildWeekDays(anchor, DayOfWeek.Sunday, anchor);
        Assert.Equal(7, week.Count);
        Assert.Equal(DayOfWeek.Sunday, week[0].Date.DayOfWeek);
        Assert.Equal(DayOfWeek.Saturday, week[6].Date.DayOfWeek);

        Assert.Equal(new DateOnly(2027, 1, 1), CalendarViewHelper.StepAnchor(anchor, "workweek", 1));
        Assert.Equal(new DateOnly(2026, 12, 26), CalendarViewHelper.StepAnchor(anchor, "day", 1));
        Assert.Equal(new DateOnly(2027, 1, 25), CalendarViewHelper.StepAnchor(anchor, "month", 1));
        Assert.Equal("Dec 21 – 25, 2026", CalendarViewHelper.FormatHeaderTitle(anchor, "workweek"));
        Assert.Equal("December 2026", CalendarViewHelper.FormatHeaderTitle(anchor, "month"));
    }

    [Fact]
    public void ApplyDeduplication_PrefersWritableDefaultAndRicherEvent()
    {
        var start = new DateTimeOffset(2026, 12, 25, 14, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(1);

        var cals = new Dictionary<string, UiCalendarInfo>(StringComparer.Ordinal)
        {
            ["cal-ro"] = new("cal-ro", "a1", "a@x.com", "ReadOnly", "#aaa", IsDefault: false, IsReadOnly: true),
            ["cal-work"] = new("cal-work", "a1", "a@x.com", "Work", "#bbb", IsDefault: false, IsReadOnly: false),
            ["cal-def"] = new("cal-def", "a1", "a@x.com", "Personal", "#ccc", IsDefault: true, IsReadOnly: false)
        };

        var events = new List<UiCalendarEventView>
        {
            new("e1", "cal-ro", "ReadOnly", "Design   Sync", start, end, false, ["a@x.com"], Location: "Room 1", Description: "Rich", IsReadOnly: true),
            new("e2", "cal-work", "Work", "design sync", start, end, false, [], Location: null),
            new("e3", "cal-def", "Personal", "Design Sync", start, end, false, [], Location: null)
        };

        var kept = CalendarViewHelper.ApplyDeduplication(events, cals, filterDuplicates: true);
        Assert.Equal(2, kept.DuplicateCount);
        var winner = Assert.Single(kept.Events);
        Assert.Equal("e3", winner.Id);
        Assert.False(winner.IsDuplicate);

        var all = CalendarViewHelper.ApplyDeduplication(events, cals, filterDuplicates: false);
        Assert.Equal(3, all.Events.Count);
        Assert.Equal(2, all.Events.Count(e => e.IsDuplicate));
    }

    [Fact]
    public void GroupEventsByLocalDate_HandlesExclusiveAllDayEnd_AndComputeWorkdayHoursExpands()
    {
        var allDay = new UiCalendarEventView(
            "ad1", "cal1", "Personal", "Holiday",
            new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 12, 26, 0, 0, 0, TimeSpan.Zero),
            IsAllDay: true,
            []);

        var early = new UiCalendarEventView(
            "t1", "cal1", "Work", "Early Call",
            new DateTimeOffset(new DateTime(2026, 12, 25, 6, 30, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 25, 6, 30, 0))),
            new DateTimeOffset(new DateTime(2026, 12, 25, 7, 0, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 25, 7, 0, 0))),
            IsAllDay: false,
            []);

        var grouped = CalendarViewHelper.GroupEventsByLocalDate([allDay, early], new DateOnly(2026, 12, 24), new DateOnly(2026, 12, 27));
        Assert.True(grouped.ContainsKey(new DateOnly(2026, 12, 25)));
        Assert.False(grouped.ContainsKey(new DateOnly(2026, 12, 26)));
        Assert.Equal("ad1", grouped[new DateOnly(2026, 12, 25)][0].Id); // all-day sorted first

        int[] hours = CalendarViewHelper.ComputeWorkdayHours([early], defaultStartHour: 8, defaultEndHour: 18);
        Assert.Equal(6, hours[0]);
        Assert.Equal(18, hours[^1]);
    }
}
