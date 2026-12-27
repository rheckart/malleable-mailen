using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.UI.Services;
using Input = AwAUI.Shadcn.Input;
using Label = AwAUI.Shadcn.Label;
using UIButton = AwAUI.UI.Button;
using UIText = AwAUI.UI.Text;

namespace Mailien.Desktop.Components;

public sealed partial class CalendarPaneView : MailienWidgetBase
{
    static readonly string[] MiniWeekdayLetters = ["S", "M", "T", "W", "T", "F", "S"];

    MailienAwAuiHost? host;
    string mode = "month";
    DateOnly today = DateOnly.FromDateTime(DateTime.Now);
    DateOnly anchorDate = DateOnly.FromDateTime(DateTime.Now);
    DateOnly miniMonthDate = new(DateTime.Now.Year, DateTime.Now.Month, 1);

    bool deduplicate;
    bool dedupeLoaded;
    bool syncing;
    IReadOnlyList<UiCalendarInfo> calendars = [];
    IReadOnlyList<UiCalendarEventView> allEvents = [];
    IReadOnlyList<UiCalendarEventView> shownEvents = [];
    int duplicateCount;
    HashSet<DateOnly> miniMonthEventDates = [];
    Dictionary<DateOnly, List<UiCalendarEventView>> groupedByDate = [];
    (DateTimeOffset Start, DateTimeOffset End)? loadedRange;

    // Event create/edit/view modal state
    int dialogRevision;
    bool isDialogOpen;
    bool isNewEvent;
    bool editingReadOnly;
    string? editingEventId;
    string editCalendarId = string.Empty;
    string editTitle = string.Empty;
    bool editAllDay;
    string editStartDate = string.Empty;
    string editStartTime = "09:00";
    string editEndDate = string.Empty;
    string editEndTime = "10:00";
    string editLocation = string.Empty;
    string editAttendees = string.Empty;
    string editDescription = string.Empty;
    string? editRRule;
    string? editError;
    bool savingEvent;

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        today = DateOnly.FromDateTime(DateTime.Now);
        anchorDate = today;
        miniMonthDate = new DateOnly(anchorDate.Year, anchorDate.Month, 1);
        mode = CalendarViewHelper.NormalizeMode(WidgetHelpers.GetString(Props, "mode", "month"));
        host.State.DataChanged += OnDataChanged;
        host.State.Changed += OnStateChanged;
        _ = LoadAllAsync(host, forceReloadRange: true);
    }

    protected override void OnUnmount()
    {
        if (host is not null)
        {
            host.State.DataChanged -= OnDataChanged;
            host.State.Changed -= OnStateChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (Props.TryGetValue("mode", out object? rawMode) && rawMode is not null)
        {
            string next = CalendarViewHelper.NormalizeMode(rawMode.ToString());
            if (!string.Equals(mode, next, StringComparison.Ordinal))
                mode = next;
        }
        if (host is not null)
            _ = LoadAllAsync(host, forceReloadRange: true);
    }

    void OnDataChanged()
    {
        if (host is not null)
            _ = LoadAllAsync(host, forceReloadRange: true);
    }

    void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, Invalidate);

    async Task LoadAllAsync(MailienAwAuiHost host, bool forceReloadRange)
    {
        var calendars = await host.Data.GetCalendarsAsync().ConfigureAwait(false);
        bool dedupe = deduplicate;
        if (!dedupeLoaded)
        {
            dedupe = await host.Data.GetCalendarDeduplicateAsync().ConfigureAwait(false);
            if (!dedupe && Props.TryGetValue("showDeduplicated", out object? rawDedupe) && rawDedupe is bool propBool && propBool)
                dedupe = true;
            dedupeLoaded = true;
        }

        var (rangeStart, rangeEnd) = ComputeEffectiveFetchRange();
        var events = allEvents;
        if (forceReloadRange || loadedRange is null || rangeStart < loadedRange.Value.Start || rangeEnd > loadedRange.Value.End)
        {
            events = await host.Data.GetCalendarEventsInRangeAsync(
                rangeStart,
                rangeEnd,
                includeHiddenCalendars: false,
                deduplicate: false).ConfigureAwait(false);
            loadedRange = (rangeStart, rangeEnd);
        }

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            today = DateOnly.FromDateTime(DateTime.Now);
            this.calendars = calendars;
            deduplicate = dedupe;
            allEvents = events;
            RecomputeDerivedViews();
            Invalidate();
        });
    }

    (DateTimeOffset Start, DateTimeOffset End) ComputeEffectiveFetchRange()
    {
        var (rangeStart, rangeEnd) = CalendarViewHelper.ComputeQueryRange(anchorDate, mode);
        var (miniStart, miniEnd) = CalendarViewHelper.ComputeQueryRange(miniMonthDate, "month");
        var start = rangeStart < miniStart ? rangeStart : miniStart;
        var end = rangeEnd > miniEnd ? rangeEnd : miniEnd;
        return (start, end);
    }

    void RecomputeDerivedViews()
    {
        var calById = calendars.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var dedupeRes = CalendarViewHelper.ApplyDeduplication(allEvents, calById, deduplicate);
        shownEvents = dedupeRes.Events;
        duplicateCount = dedupeRes.DuplicateCount;

        var (rangeStart, rangeEnd) = ComputeEffectiveFetchRange();
        var startDate = DateOnly.FromDateTime(rangeStart.ToLocalTime().DateTime);
        var endDate = DateOnly.FromDateTime(rangeEnd.ToLocalTime().DateTime);
        groupedByDate = CalendarViewHelper.GroupEventsByLocalDate(shownEvents, startDate, endDate);
        miniMonthEventDates = [.. groupedByDate.Keys];
    }

    void SetMode(string mode)
    {
        string norm = CalendarViewHelper.NormalizeMode(mode);
        if (string.Equals(this.mode, norm, StringComparison.Ordinal))
            return;
        this.mode = norm;
        if (host is not null)
            _ = LoadAllAsync(host, forceReloadRange: false);
        Invalidate();
    }

    void SetAnchorDate(DateOnly date, bool switchToDay = false)
    {
        anchorDate = date;
        miniMonthDate = new DateOnly(date.Year, date.Month, 1);
        if (switchToDay)
            mode = "day";
        if (host is not null)
            _ = LoadAllAsync(host, forceReloadRange: false);
        Invalidate();
    }

    void StepPeriod(int delta) => SetAnchorDate(CalendarViewHelper.StepAnchor(anchorDate, mode, delta));

    void GoToday()
    {
        today = DateOnly.FromDateTime(DateTime.Now);
        SetAnchorDate(today);
    }

    void StepMiniMonth(int delta)
    {
        miniMonthDate = miniMonthDate.AddMonths(delta);
        if (host is not null)
            _ = LoadAllAsync(host, forceReloadRange: false);
        Invalidate();
    }

    void OnDedupeChanged(bool enabled)
    {
        deduplicate = enabled;
        RecomputeDerivedViews();
        Invalidate();
        if (host is not null)
            _ = host.Data.SetCalendarDeduplicateAsync(enabled);
    }

    void ToggleCalendarVisible(UiCalendarInfo cal)
    {
        if (host is null)
            return;
        bool next = !cal.IsVisible;
        _ = host.RunUiAsync(Root, async () =>
        {
            await host.Data.SetCalendarVisibleAsync(cal.Id, next).ConfigureAwait(false);
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
        }, Invalidate);
    }

    void SyncNow()
    {
        if (host is null || syncing)
            return;
        syncing = true;
        Invalidate();
        _ = RunSyncAsync(host);
    }

    async Task RunSyncAsync(MailienAwAuiHost host)
    {
        try
        {
            var result = await host.Settings.SyncAllAccountsDetailedAsync().ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                host.State.RaiseDataChanged();
                if (result.Ok)
                    host.ShowToast("Calendar synced", result.Summary, ToastVariant.Success);
                else
                    host.ShowErrorToastWithLogsAction("Sync error", result.FirstError ?? result.Summary);
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () => host.ShowErrorToastWithLogsAction("Sync failed", ex.Message));
        }
        finally
        {
            syncing = false;
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
        }
    }

    void OpenNewEvent(DateOnly date, int startHour = 9, bool allDay = false)
    {
        var writable = calendars.FirstOrDefault(c => c.IsDefault && !c.IsReadOnly)
                       ?? calendars.FirstOrDefault(c => !c.IsReadOnly)
                       ?? (calendars.Count > 0 ? calendars[0] : null);

        dialogRevision++;
        isNewEvent = true;
        editingReadOnly = false;
        editingEventId = null;
        editCalendarId = writable?.Id ?? string.Empty;
        editTitle = string.Empty;
        editAllDay = allDay;
        editStartDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        editStartTime = $"{Math.Clamp(startHour, 0, 23):00}:00";
        int endHour = Math.Min(23, startHour + 1);
        editEndDate = (allDay ? date.AddDays(1) : date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        editEndTime = startHour >= 23 ? "23:59" : $"{endHour:00}:00";
        editLocation = string.Empty;
        editAttendees = string.Empty;
        editDescription = string.Empty;
        editRRule = null;
        editError = null;
        isDialogOpen = true;
        Invalidate();
    }

    void OpenEditEvent(UiCalendarEventView ev)
    {
        var cal = calendars.FirstOrDefault(c => string.Equals(c.Id, ev.CalendarId, StringComparison.Ordinal));
        dialogRevision++;
        isNewEvent = false;
        editingReadOnly = ev.IsReadOnly || (cal?.IsReadOnly ?? false);
        editingEventId = ev.SourceEventId ?? ev.Id;
        editCalendarId = ev.CalendarId;
        editTitle = ev.Title;
        editAllDay = ev.IsAllDay;

        if (ev.IsAllDay)
        {
            var sd = CalendarViewHelper.GetEventLocalStartDate(ev);
            var ed = CalendarViewHelper.GetEventLocalEndDate(ev, inclusive: false);
            editStartDate = sd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            editEndDate = ed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            editStartTime = "00:00";
            editEndTime = "00:00";
        }
        else
        {
            var ls = ev.Start.ToLocalTime();
            var le = ev.End.ToLocalTime();
            editStartDate = ls.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            editStartTime = ls.ToString("HH:mm", CultureInfo.InvariantCulture);
            editEndDate = le.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            editEndTime = le.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        editLocation = ev.Location ?? string.Empty;
        editAttendees = string.Join(", ", ev.AttendeeEmails);
        editDescription = ev.Description ?? string.Empty;
        editRRule = ev.RRule;
        editError = null;
        isDialogOpen = true;
        Invalidate();
    }

    void CloseDialog()
    {
        isDialogOpen = false;
        editError = null;
        Invalidate();
    }

    void SaveEvent()
    {
        if (host is null || savingEvent || editingReadOnly)
            return;

        if (string.IsNullOrWhiteSpace(editTitle))
        {
            editError = "Enter an event title.";
            Invalidate();
            return;
        }

        if (!DateOnly.TryParseExact(editStartDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sd))
        {
            editError = "Start date must use yyyy-MM-dd format.";
            Invalidate();
            return;
        }

        if (!DateOnly.TryParseExact(editEndDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ed))
        {
            editError = "End date must use yyyy-MM-dd format.";
            Invalidate();
            return;
        }

        DateTimeOffset startDto;
        DateTimeOffset endDto;
        if (editAllDay)
        {
            if (ed <= sd)
                ed = sd.AddDays(1);
            startDto = new DateTimeOffset(sd.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.Zero);
            endDto = new DateTimeOffset(ed.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.Zero);
        }
        else
        {
            if (!TimeOnly.TryParseExact(editStartTime.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var st)
                && !TimeOnly.TryParse(editStartTime.Trim(), CultureInfo.InvariantCulture, out st))
            {
                editError = "Start time must use HH:mm format.";
                Invalidate();
                return;
            }
            if (!TimeOnly.TryParseExact(editEndTime.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var et)
                && !TimeOnly.TryParse(editEndTime.Trim(), CultureInfo.InvariantCulture, out et))
            {
                editError = "End time must use HH:mm format.";
                Invalidate();
                return;
            }

            var localTz = TimeZoneInfo.Local;
            var sDt = sd.ToDateTime(st, DateTimeKind.Unspecified);
            var eDt = ed.ToDateTime(et, DateTimeKind.Unspecified);
            startDto = new DateTimeOffset(sDt, localTz.GetUtcOffset(sDt));
            endDto = new DateTimeOffset(eDt, localTz.GetUtcOffset(eDt));
            if (endDto < startDto)
            {
                editError = "End time must be after start time.";
                Invalidate();
                return;
            }
        }

        var attendees = editAttendees
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cal = calendars.FirstOrDefault(c => string.Equals(c.Id, editCalendarId, StringComparison.Ordinal))
                  ?? calendars.FirstOrDefault(c => !c.IsReadOnly)
                  ?? (calendars.Count > 0 ? calendars[0] : null);

        string id = isNewEvent ? string.Empty : (editingEventId ?? string.Empty);
        var model = new UiCalendarEventView(
            Id: id,
            CalendarId: cal?.Id ?? editCalendarId,
            CalendarName: cal?.Name ?? "Calendar",
            Title: editTitle.Trim(),
            Start: startDto,
            End: endDto,
            IsAllDay: editAllDay,
            AttendeeEmails: attendees,
            Location: string.IsNullOrWhiteSpace(editLocation) ? null : editLocation.Trim(),
            IsDuplicate: false,
            Description: string.IsNullOrWhiteSpace(editDescription) ? null : editDescription.Trim(),
            CalendarColor: cal?.Color,
            IsRecurring: !string.IsNullOrWhiteSpace(editRRule),
            IsReadOnly: false,
            RRule: editRRule,
            SourceEventId: string.IsNullOrWhiteSpace(id) ? null : id);

        savingEvent = true;
        editError = null;
        Invalidate();
        _ = SaveEventAsync(host, model);
    }

    async Task SaveEventAsync(MailienAwAuiHost host, UiCalendarEventView model)
    {
        try
        {
            await host.Data.SaveCalendarEventAsync(model).ConfigureAwait(false);
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                isDialogOpen = false;
                savingEvent = false;
                host.State.RaiseDataChanged();
                host.ShowToast(isNewEvent ? "Event created" : "Event updated", model.Title, ToastVariant.Success);
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                savingEvent = false;
                editError = ex.Message;
                Invalidate();
            });
        }
    }

    void DeleteEvent()
    {
        if (host is null || isNewEvent || editingReadOnly || string.IsNullOrWhiteSpace(editingEventId))
            return;

        string id = editingEventId;
        savingEvent = true;
        Invalidate();
        _ = DeleteEventAsync(host, id);
    }

    async Task DeleteEventAsync(MailienAwAuiHost host, string eventId)
    {
        try
        {
            await host.Data.DeleteCalendarEventAsync(eventId).ConfigureAwait(false);
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                isDialogOpen = false;
                savingEvent = false;
                host.State.RaiseDataChanged();
                host.ShowToast("Event deleted", null, ToastVariant.Info);
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                savingEvent = false;
                editError = ex.Message;
                Invalidate();
            });
        }
    }

    List<UiCalendarEventView> EventsForDate(DateOnly date) =>
        groupedByDate.TryGetValue(date, out var list) ? list : [];

    protected override Node Build()
    {
        var host = this.host ?? Use<MailienAwAuiHost>();
        bool compact = host.State.IsMobile || WidgetHelpers.GetBool(Props, "compact", false);

        var mainNodes = new List<Node>
        {
            BuildToolbar(),
            BuildActiveView(compact)
        };

        if (compact)
            mainNodes.Insert(1, BuildCompactControlsRow());

        var shellChildren = new List<Node>();
        if (!compact)
            shellChildren.Add(BuildSidebar());
        shellChildren.Add(UiHelpers.Box("mln-aw-cal-main", mainNodes));

        var rootChildren = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-shell", shellChildren)
        };

        if (isDialogOpen)
            rootChildren.Add(BuildEventDialog());

        return UiHelpers.Box("mln-aw-pane mln-aw-cal-pane", rootChildren);
    }

    Div BuildCompactControlsRow()
    {
        var nodes = new List<Node>
        {
            UiHelpers.Btn("+ New Event", () => OpenNewEvent(anchorDate, 9), ButtonVariant.Default, ButtonSize.Xs),
            BuildDedupeRow()
        };
        return UiHelpers.Box("mln-aw-cal-compact-controls", nodes);
    }

    Div BuildSidebar()
    {
        var nodes = new List<Node>
        {
            UiHelpers.Btn("+ New Event", () => OpenNewEvent(anchorDate, 9), ButtonVariant.Default, ButtonSize.Sm, className: "mln-aw-cal-new-btn"),
            BuildMiniMonth(),
            UiHelpers.Box("mln-aw-cal-sep"),
            BuildDedupeRow(),
            UiHelpers.Label("Calendars", "mln-aw-cal-sidebar-title"),
            BuildCalendarsList()
        };

        return UiHelpers.ScrollBox("mln-aw-cal-sidebar", nodes);
    }

    Div BuildMiniMonth()
    {
        var header = UiHelpers.Box("mln-aw-cal-mini-head",
            UiHelpers.Label(miniMonthDate.ToDateTime(TimeOnly.MinValue).ToString("MMM yyyy", CultureInfo.InvariantCulture), "mln-aw-cal-mini-title"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("<", () => StepMiniMonth(-1), ButtonVariant.Ghost, ButtonSize.Xs),
                UiHelpers.Btn(">", () => StepMiniMonth(1), ButtonVariant.Ghost, ButtonSize.Xs)));

        var dowRow = UiHelpers.Box("mln-aw-cal-mini-row",
            MiniWeekdayLetters
                .Select(d => (Node)UiHelpers.Label(d, "mln-aw-cal-mini-dow"))
                .ToList());

        var cells = CalendarViewHelper.BuildMonthGrid(miniMonthDate, DayOfWeek.Sunday, today);
        var weekRows = new List<Node> { header, dowRow };

        for (int w = 0; w < 6; w++)
        {
            var rowCells = new List<Node>(7);
            for (int d = 0; d < 7; d++)
            {
                var cell = cells[(w * 7) + d];
                bool isSelected = cell.Date == anchorDate;
                bool hasEvents = miniMonthEventDates.Contains(cell.Date);
                string cls = "mln-aw-cal-mini-cell";
                if (!cell.InMonth) cls += " muted";
                if (cell.IsToday) cls += " today";
                if (isSelected) cls += " selected";

                var inner = new List<Node>
                {
                    UiHelpers.Label(cell.Date.Day.ToString(CultureInfo.InvariantCulture), "mln-aw-cal-mini-num")
                };
                if (hasEvents)
                    inner.Add(UiHelpers.Box("mln-aw-cal-mini-dot"));

                var targetDate = cell.Date;
                rowCells.Add(new UIButton
                {
                    Class = cls,
                    OnClick = _ => SetAnchorDate(targetDate),
                    Children = [.. inner]
                });
            }
            weekRows.Add(UiHelpers.Box("mln-aw-cal-mini-row", rowCells));
        }

        return UiHelpers.Box("mln-aw-cal-mini", weekRows);
    }

    Div BuildDedupeRow()
    {
        var rowChildren = new List<Node>
        {
            new Checkbox
            {
                Id = "cal-dedupe-check",
                Checked = deduplicate,
                CheckedChanged = OnDedupeChanged
            },
            new Label
            {
                For = "cal-dedupe-check",
                Class = "mln-aw-cal-dedupe-label",
                Children = [new UIText("Deduplicate events")]
            }
        };

        if (deduplicate && duplicateCount > 0)
            rowChildren.Add(UiHelpers.Chip($"{duplicateCount} hidden", BadgeVariant.Secondary, "mln-aw-cal-mini-badge"));

        return UiHelpers.Box("mln-aw-cal-dedupe-row", rowChildren);
    }

    Div BuildCalendarsList()
    {
        if (calendars.Count == 0)
            return UiHelpers.Box("mln-aw-empty", new UIText("No calendars synced yet."));

        var rows = new List<Node>(calendars.Count);
        foreach (var cal in calendars)
        {
            string color = CalendarViewHelper.SafeColor(cal.Color);
            string checkId = $"cal-vis-{Math.Abs(cal.Id.GetHashCode(StringComparison.Ordinal))}";
            var dot = new Div
            {
                Class = "mln-aw-cal-dot",
                Style = $"background-color:{color};opacity:{(cal.IsVisible ? "1" : "0.35")};"
            };

            var textCol = new List<Node>
            {
                UiHelpers.Label(cal.Name, cal.IsVisible ? "mln-aw-cal-item-name" : "mln-aw-cal-item-name muted")
            };
            if (!string.IsNullOrWhiteSpace(cal.AccountEmail))
                textCol.Add(UiHelpers.Label(cal.AccountEmail, "mln-aw-cal-item-acct"));

            var rowChildren = new List<Node>
            {
                new Checkbox
                {
                    Key = $"cal-check-{cal.Id}",
                    Id = checkId,
                    Checked = cal.IsVisible,
                    CheckedChanged = _ => ToggleCalendarVisible(cal)
                },
                dot,
                UiHelpers.Box("mln-aw-cal-item-meta", textCol)
            };

            if (cal.IsReadOnly)
                rowChildren.Add(UiHelpers.Chip("Read-only", BadgeVariant.Outline, "mln-aw-cal-mini-badge"));

            rows.Add(UiHelpers.Box("mln-aw-cal-item", rowChildren));
        }

        return UiHelpers.ScrollBox("mln-aw-cal-list", rows);
    }

    Div BuildToolbar()
    {
        string title = CalendarViewHelper.FormatHeaderTitle(anchorDate, mode);
        var modeButtons = CalendarViewHelper.AllModes
            .Select(m => (Node)UiHelpers.Btn(
                CalendarViewHelper.ModeDisplayLabel(m),
                () => SetMode(m),
                string.Equals(mode, m, StringComparison.Ordinal) ? ButtonVariant.Default : ButtonVariant.Ghost,
                ButtonSize.Xs,
                className: "mln-aw-cal-seg-btn"))
            .ToList();

        return UiHelpers.Box("mln-aw-cal-toolbar",
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("<", () => StepPeriod(-1), ButtonVariant.Outline, ButtonSize.Xs),
                UiHelpers.Btn("Today", GoToday, ButtonVariant.Outline, ButtonSize.Xs),
                UiHelpers.Btn(">", () => StepPeriod(1), ButtonVariant.Outline, ButtonSize.Xs),
                UiHelpers.Label(title, "mln-aw-cal-title")),
            UiHelpers.Box("mln-aw-cal-toolbar-right",
                UiHelpers.Btn(syncing ? "Syncing..." : "Sync", SyncNow, ButtonVariant.Ghost, ButtonSize.Xs, disabled: syncing),
                UiHelpers.Box("mln-aw-cal-seg", modeButtons)));
    }

    Div BuildActiveView(bool compact) => mode switch
    {
        "day" => BuildDayView(compact),
        "workweek" => BuildWorkWeekView(),
        "week" => BuildWeekView(),
        "agenda" => BuildAgendaView(),
        _ => BuildMonthView()
    };

    Div BuildMonthView()
    {
        string[] weekdayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
        var headerRow = UiHelpers.Box("mln-aw-cal-month-hdr-row",
            weekdayNames.Select(n => (Node)UiHelpers.Box("mln-aw-cal-month-hdr-cell", UiHelpers.Label(n, "mln-aw-cal-hdr-text"))).ToList());

        var gridCells = CalendarViewHelper.BuildMonthGrid(anchorDate, DayOfWeek.Sunday, today);
        var rows = new List<Node>(6);

        for (int w = 0; w < 6; w++)
        {
            var rowCells = new List<Node>(7);
            for (int d = 0; d < 7; d++)
            {
                var cell = gridCells[(w * 7) + d];
                var dayEvents = EventsForDate(cell.Date);
                string cls = "mln-aw-cal-month-cell";
                if (!cell.InMonth) cls += " muted";
                if (cell.Date == anchorDate) cls += " selected";

                var topBar = UiHelpers.Box("mln-aw-cal-cell-top",
                    UiHelpers.Label(
                        cell.Date.Day.ToString(CultureInfo.InvariantCulture),
                        cell.IsToday ? "mln-aw-cal-day-pill today" : "mln-aw-cal-day-pill"),
                    UiHelpers.Btn("+", () => OpenNewEvent(cell.Date, 9), ButtonVariant.Ghost, ButtonSize.Xs, className: "mln-aw-cal-cell-add"));

                var cellNodes = new List<Node> { topBar };
                const int maxChips = 3;
                foreach (var ev in dayEvents.Take(maxChips))
                    cellNodes.Add(BuildEventChip(ev, includeStartTime: !ev.IsAllDay));

                if (dayEvents.Count > maxChips)
                {
                    int moreCount = dayEvents.Count - maxChips;
                    var targetDate = cell.Date;
                    cellNodes.Add(new UIButton
                    {
                        Class = "mln-aw-cal-more-btn",
                        OnClick = _ => SetAnchorDate(targetDate, switchToDay: true),
                        Children = [new UIText($"+{moreCount} more")]
                    });
                }

                rowCells.Add(UiHelpers.Box(cls, cellNodes));
            }
            rows.Add(UiHelpers.Box("mln-aw-cal-month-row", rowCells));
        }

        return UiHelpers.Box("mln-aw-cal-month",
            headerRow,
            UiHelpers.Box("mln-aw-cal-month-grid", rows));
    }

    Div BuildWorkWeekView()
    {
        var days = CalendarViewHelper.BuildWorkWeekDays(anchorDate, today);
        var hdrCells = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("Time", "mln-aw-cal-hdr-text"))
        };
        foreach (var d in days)
            hdrCells.Add(BuildColumnDayHeader(d, switchToDayOnClick: false));

        var bodyRows = new List<Node>();
        bool anyAllDay = days.Any(d => EventsForDate(d.Date).Any(e => e.IsAllDay));
        if (anyAllDay)
        {
            var adCells = new List<Node>
            {
                UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("All Day", "mln-aw-cal-gutter-text"))
            };
            foreach (var d in days)
            {
                var adEvents = EventsForDate(d.Date).Where(e => e.IsAllDay).ToList();
                var chips = adEvents.Select(ev => BuildEventChip(ev, includeStartTime: false)).ToList();
                adCells.Add(UiHelpers.Box("mln-aw-cal-allday-cell", chips));
            }
            bodyRows.Add(UiHelpers.Box("mln-aw-cal-allday-row", adCells));
        }

        var timedInWeek = days
            .SelectMany(d => EventsForDate(d.Date).Where(e => !e.IsAllDay))
            .ToList();
        int[] hours = CalendarViewHelper.ComputeWorkdayHours(timedInWeek, defaultStartHour: 8, defaultEndHour: 18);

        var hourRows = new List<Node>(hours.Length);
        foreach (int hour in hours)
        {
            var slotCells = new List<Node>(6)
            {
                UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label($"{hour:00}:00", "mln-aw-cal-hour-label"))
            };

            foreach (var d in days)
            {
                var hourEvents = EventsForDate(d.Date)
                    .Where(e => !e.IsAllDay && GetEffectiveStartHourForDate(e, d.Date) == hour)
                    .ToList();

                var cellChildren = new List<Node>();
                foreach (var ev in hourEvents)
                    cellChildren.Add(BuildEventCard(ev, showTimeRange: true, showLocation: true));

                var targetDate = d.Date;
                int targetHour = hour;
                cellChildren.Add(new UIButton
                {
                    Class = "mln-aw-cal-slot-add",
                    OnClick = _ => OpenNewEvent(targetDate, targetHour),
                    Children = [new UIText("+")]
                });

                string cls = d.IsToday ? "mln-aw-cal-hour-cell today" : "mln-aw-cal-hour-cell";
                slotCells.Add(UiHelpers.Box(cls, cellChildren));
            }

            hourRows.Add(UiHelpers.Box("mln-aw-cal-hour-row", slotCells));
        }

        return UiHelpers.Box("mln-aw-cal-workweek",
            UiHelpers.Box("mln-aw-cal-col-hdr-row", hdrCells),
            anyAllDay ? UiHelpers.Box("mln-aw-cal-allday-wrap", bodyRows) : UiHelpers.Box(),
            UiHelpers.ScrollBox("mln-aw-cal-scroll-body", hourRows));
    }

    Div BuildWeekView()
    {
        var days = CalendarViewHelper.BuildWeekDays(anchorDate, DayOfWeek.Sunday, today);
        var hdrCells = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("Day", "mln-aw-cal-hdr-text"))
        };
        foreach (var d in days)
            hdrCells.Add(BuildColumnDayHeader(d, switchToDayOnClick: false));

        bool anyAllDay = days.Any(d => EventsForDate(d.Date).Any(e => e.IsAllDay));
        Node allDayRow = UiHelpers.Box();
        if (anyAllDay)
        {
            var adCells = new List<Node>
            {
                UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("All Day", "mln-aw-cal-gutter-text"))
            };
            foreach (var d in days)
            {
                var chips = EventsForDate(d.Date)
                    .Where(e => e.IsAllDay)
                    .Select(ev => BuildEventChip(ev, includeStartTime: false))
                    .ToList();
                adCells.Add(UiHelpers.Box("mln-aw-cal-allday-cell", chips));
            }
            allDayRow = UiHelpers.Box("mln-aw-cal-allday-row", adCells);
        }

        var cols = new List<Node>(8)
        {
            UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("Events", "mln-aw-cal-gutter-text"))
        };
        foreach (var d in days)
        {
            var timed = EventsForDate(d.Date).Where(e => !e.IsAllDay).ToList();
            var cardNodes = timed.Select(ev => (Node)BuildEventCard(ev, showTimeRange: true, showLocation: true)).ToList();
            var targetDate = d.Date;
            cardNodes.Add(UiHelpers.Btn("+ Add", () => OpenNewEvent(targetDate, 9), ButtonVariant.Ghost, ButtonSize.Xs, className: "mln-aw-cal-slot-add"));

            string cls = d.Date == anchorDate ? "mln-aw-cal-week-col selected" : "mln-aw-cal-week-col";
            cols.Add(UiHelpers.Box(cls, cardNodes));
        }

        return UiHelpers.Box("mln-aw-cal-week",
            UiHelpers.Box("mln-aw-cal-col-hdr-row", hdrCells),
            allDayRow,
            UiHelpers.ScrollBox("mln-aw-cal-week-scroll",
                UiHelpers.Box("mln-aw-cal-week-cols", cols)));
    }

    Div BuildDayView(bool compact)
    {
        var dayEvents = EventsForDate(anchorDate);
        var allDayEvents = dayEvents.Where(e => e.IsAllDay).ToList();
        var timedEvents = dayEvents.Where(e => !e.IsAllDay).ToList();

        var subHdrChildren = new List<Node>
        {
            UiHelpers.Label(anchorDate.ToDateTime(TimeOnly.MinValue).ToString("dddd, MMM d, yyyy", CultureInfo.InvariantCulture), "mln-aw-cal-subhdr-title")
        };
        if (anchorDate == today)
            subHdrChildren.Add(UiHelpers.Chip("Today", BadgeVariant.Default, "mln-aw-cal-mini-badge"));
        subHdrChildren.Add(UiHelpers.Btn("+ New Event", () => OpenNewEvent(anchorDate, 9), ButtonVariant.Ghost, ButtonSize.Xs));

        var timelineNodes = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-subhdr", subHdrChildren)
        };

        if (allDayEvents.Count > 0)
        {
            timelineNodes.Add(UiHelpers.Box("mln-aw-cal-day-allday",
                UiHelpers.Label("All Day", "mln-aw-cal-gutter-text"),
                UiHelpers.Box("mln-aw-row", allDayEvents.Select(ev => BuildEventChip(ev, includeStartTime: false)).ToList())));
        }

        var hourRows = new List<Node>(24);
        for (int hour = 0; hour < 24; hour++)
        {
            bool isWorkHour = hour is >= 8 and < 18;
            var hourEvents = timedEvents.Where(e => GetEffectiveStartHourForDate(e, anchorDate) == hour).ToList();
            var contentNodes = new List<Node>();
            foreach (var ev in hourEvents)
                contentNodes.Add(BuildEventCard(ev, showTimeRange: true, showLocation: true));

            var targetDate = anchorDate;
            int targetHour = hour;
            contentNodes.Add(new UIButton
            {
                Class = "mln-aw-cal-slot-add",
                OnClick = _ => OpenNewEvent(targetDate, targetHour),
                Children = [new UIText("+ Add event")]
            });

            hourRows.Add(UiHelpers.Box(isWorkHour ? "mln-aw-cal-day-hour work" : "mln-aw-cal-day-hour",
                UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label($"{hour:00}:00", "mln-aw-cal-hour-label")),
                UiHelpers.Box("mln-aw-cal-day-hour-body", contentNodes)));
        }

        timelineNodes.Add(UiHelpers.ScrollBox("mln-aw-cal-scroll-body", hourRows));

        var splitChildren = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-day-main", timelineNodes)
        };

        if (!compact)
            splitChildren.Add(BuildDayDetailsPanel(dayEvents));

        return UiHelpers.Box("mln-aw-cal-day-split", splitChildren);
    }

    Div BuildDayDetailsPanel(List<UiCalendarEventView> dayEvents)
    {
        var bodyNodes = new List<Node>();
        if (dayEvents.Count == 0)
        {
            bodyNodes.Add(UiHelpers.Box("mln-aw-empty",
                UiHelpers.Label("No events scheduled for this day."),
                UiHelpers.Btn("+ New Event", () => OpenNewEvent(anchorDate, 9), ButtonVariant.Default, ButtonSize.Xs)));
        }
        else
        {
            foreach (var ev in dayEvents)
            {
                string color = CalendarViewHelper.SafeColor(ev.CalendarColor);
                var lines = new List<Node>
                {
                    UiHelpers.Box("mln-aw-thread-top",
                        UiHelpers.Label(ev.Title, "mln-aw-thread-sender"),
                        UiHelpers.Btn(ev.IsReadOnly ? "View" : "Edit", () => OpenEditEvent(ev), ButtonVariant.Ghost, ButtonSize.Xs)),
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Label(CalendarViewHelper.FormatTimeRange(ev), "mln-aw-cal-time-mono"),
                        UiHelpers.Chip(ev.CalendarName, BadgeVariant.Outline, "mln-aw-cal-mini-badge"))
                };
                if (ev.IsRecurring)
                    lines.Add(UiHelpers.Label("↻ Recurring", "mln-aw-muted"));
                if (!string.IsNullOrWhiteSpace(ev.Location))
                    lines.Add(UiHelpers.Label($"Location: {ev.Location}", "mln-aw-muted"));
                if (ev.AttendeeEmails.Count > 0)
                    lines.Add(UiHelpers.Label($"Attendees: {string.Join(", ", ev.AttendeeEmails)}", "mln-aw-muted"));
                if (!string.IsNullOrWhiteSpace(ev.Description))
                    lines.Add(UiHelpers.Label(ev.Description, "mln-aw-cal-detail-desc"));

                bodyNodes.Add(new Div
                {
                    Class = "mln-aw-cal-detail-card",
                    Style = $"border-left: 3px solid {color};",
                    OnClick = _ => OpenEditEvent(ev),
                    Children = [.. lines]
                });
            }
        }

        return UiHelpers.Box("mln-aw-cal-details",
            UiHelpers.Box("mln-aw-cal-subhdr",
                UiHelpers.Label("Day Details", "mln-aw-cal-subhdr-title"),
                dayEvents.Count > 0 ? UiHelpers.Chip(dayEvents.Count.ToString(CultureInfo.InvariantCulture), BadgeVariant.Secondary, "mln-aw-cal-mini-badge") : UiHelpers.Box()),
            UiHelpers.ScrollBox("mln-aw-cal-details-body", bodyNodes));
    }

    Div BuildAgendaView()
    {
        var start = anchorDate;
        var end = anchorDate.AddDays(30);
        var grouped = CalendarViewHelper.GroupEventsByLocalDate(shownEvents, start, end);
        var orderedDates = grouped.Keys.OrderBy(d => d).ToList();

        if (orderedDates.Count == 0)
        {
            return UiHelpers.ScrollBox("mln-aw-cal-scroll-body",
                UiHelpers.Box("mln-aw-empty",
                    UiHelpers.Label("No upcoming events in this range."),
                    UiHelpers.Btn("+ New Event", () => OpenNewEvent(anchorDate, 9), ButtonVariant.Default, ButtonSize.Sm)));
        }

        var nodes = new List<Node>();
        foreach (var date in orderedDates)
        {
            bool isToday = date == today;
            var secChildren = new List<Node>
            {
                UiHelpers.Label(date.ToDateTime(TimeOnly.MinValue).ToString("dddd, MMM d, yyyy", CultureInfo.InvariantCulture), "mln-aw-cal-subhdr-title")
            };
            if (isToday)
                secChildren.Add(UiHelpers.Chip("Today", BadgeVariant.Default, "mln-aw-cal-mini-badge"));
            nodes.Add(UiHelpers.Box("mln-aw-cal-agenda-sec", secChildren));

            foreach (var ev in grouped[date])
            {
                string color = CalendarViewHelper.SafeColor(ev.CalendarColor);
                string badgeCls = isToday ? "mln-aw-cal-date-badge today" : "mln-aw-cal-date-badge";

                var metaChildren = new List<Node>
                {
                    UiHelpers.Box("mln-aw-row",
                        UiHelpers.Label(ev.Title, "mln-aw-thread-sender"),
                        UiHelpers.Chip(ev.CalendarName, BadgeVariant.Outline, "mln-aw-cal-mini-badge"),
                        ev.IsRecurring ? UiHelpers.Chip("↻ Recurring", BadgeVariant.Secondary, "mln-aw-cal-mini-badge") : UiHelpers.Box())
                };
                if (!string.IsNullOrWhiteSpace(ev.Location))
                    metaChildren.Add(UiHelpers.Label(ev.Location, "mln-aw-muted"));
                if (ev.AttendeeEmails.Count > 0)
                    metaChildren.Add(UiHelpers.Label(string.Join(", ", ev.AttendeeEmails), "mln-aw-cal-item-acct"));

                nodes.Add(new Div
                {
                    Class = "mln-aw-cal-agenda-card",
                    Style = $"border-left: 4px solid {color};",
                    OnClick = _ => OpenEditEvent(ev),
                    Children =
                    [
                        UiHelpers.Box(badgeCls,
                            UiHelpers.Label(date.ToDateTime(TimeOnly.MinValue).ToString("MMM", CultureInfo.InvariantCulture).ToUpperInvariant(), "mln-aw-cal-date-month"),
                            UiHelpers.Label(date.Day.ToString(CultureInfo.InvariantCulture), "mln-aw-cal-date-day")),
                        UiHelpers.Label(CalendarViewHelper.FormatTimeRange(ev), "mln-aw-cal-agenda-time"),
                        UiHelpers.Box("mln-aw-cal-agenda-meta", metaChildren)
                    ]
                });
            }
        }

        return UiHelpers.ScrollBox("mln-aw-cal-scroll-body mln-aw-cal-agenda-body", nodes);
    }

    UIButton BuildColumnDayHeader(CalendarDayCell day, bool switchToDayOnClick)
    {
        string cls = "mln-aw-cal-col-hdr";
        if (day.IsAnchor) cls += " selected";
        var targetDate = day.Date;
        return new UIButton
        {
            Class = cls,
            OnClick = _ => SetAnchorDate(targetDate, switchToDayOnClick),
            Children =
            [
                UiHelpers.Label(day.Date.ToDateTime(TimeOnly.MinValue).ToString("ddd", CultureInfo.InvariantCulture), day.IsToday ? "mln-aw-cal-dow today" : "mln-aw-cal-dow"),
                UiHelpers.Label(day.Date.Day.ToString(CultureInfo.InvariantCulture), day.IsToday ? "mln-aw-cal-day-pill today" : "mln-aw-cal-day-pill")
            ]
        };
    }

    UIButton BuildEventChip(UiCalendarEventView ev, bool includeStartTime)
    {
        string color = CalendarViewHelper.SafeColor(ev.CalendarColor);
        string timePrefix = includeStartTime ? $"{CalendarViewHelper.FormatStartTimeShort(ev)} " : string.Empty;
        string recPrefix = ev.IsRecurring ? "↻ " : string.Empty;
        string text = $"{timePrefix}{recPrefix}{ev.Title}";

        return new UIButton
        {
            Class = "mln-aw-cal-chip",
            Style = $"border-left: 3px solid {color};",
            OnClick = _ => OpenEditEvent(ev),
            Children = [new UIText(text) { Class = "mln-aw-cal-chip-text" }]
        };
    }

    UIButton BuildEventCard(UiCalendarEventView ev, bool showTimeRange, bool showLocation)
    {
        string color = CalendarViewHelper.SafeColor(ev.CalendarColor);
        var lines = new List<Node>();
        if (showTimeRange)
        {
            lines.Add(UiHelpers.Box("mln-aw-thread-top",
                UiHelpers.Label(CalendarViewHelper.FormatTimeRange(ev), "mln-aw-cal-time-mono"),
                ev.IsRecurring ? UiHelpers.Label("↻", "mln-aw-muted") : UiHelpers.Box()));
        }
        lines.Add(UiHelpers.Label(ev.Title, "mln-aw-cal-card-title"));
        if (showLocation && !string.IsNullOrWhiteSpace(ev.Location))
            lines.Add(UiHelpers.Label(ev.Location, "mln-aw-cal-item-acct"));

        return new UIButton
        {
            Class = "mln-aw-cal-event-card",
            Style = $"border-left: 3px solid {color};",
            OnClick = _ => OpenEditEvent(ev),
            Children = [.. lines]
        };
    }

    Dialog BuildEventDialog()
    {
        var eligibleCalendars = calendars
            .Where(c => !c.IsReadOnly || string.Equals(c.Id, editCalendarId, StringComparison.Ordinal))
            .ToList();

        var calOptions = new List<Node>(eligibleCalendars.Count + 1);
        foreach (var c in eligibleCalendars)
        {
            string label = $"{c.Name}{(string.IsNullOrWhiteSpace(c.AccountEmail) ? "" : $" ({c.AccountEmail})")}";
            calOptions.Add(new SelectItem
            {
                Key = $"cal-opt-{c.Id}",
                Value = c.Id,
                TextValue = label,
                Children = [new UIText(label)]
            });
        }

        if (!string.IsNullOrWhiteSpace(editCalendarId)
            && !eligibleCalendars.Any(c => string.Equals(c.Id, editCalendarId, StringComparison.Ordinal)))
        {
            calOptions.Insert(0, new SelectItem
            {
                Value = editCalendarId,
                TextValue = editCalendarId,
                Children = [new UIText(editCalendarId)]
            });
        }

        var formNodes = new List<Node>
        {
            UiHelpers.Field("Title", new Input
            {
                Value = editTitle,
                Placeholder = "Event title",
                Disabled = editingReadOnly,
                ValueChanged = v => editTitle = v            })
        };

        if (calOptions.Count > 0)
        {
            formNodes.Add(UiHelpers.Field("Calendar", new Select
            {
                Key = $"cal-ev-select-{dialogRevision}",
                Value = editCalendarId,
                Disabled = editingReadOnly,
                ValueChanged = v => { editCalendarId = v; Invalidate(); },
                Children =
                [
                    new SelectTrigger { Class = "w-full", Children = [new SelectValue { Placeholder = "Select calendar" }] },
                    new SelectContent { Children = [.. calOptions] }
                ]
            }));
        }

        formNodes.Add(UiHelpers.Box("mln-aw-row",
            new Checkbox
            {
                Id = "cal-ev-allday",
                Checked = editAllDay,
                Disabled = editingReadOnly,
                CheckedChanged = v => { editAllDay = v; Invalidate(); }
            },
            new Label { For = "cal-ev-allday", Children = [new UIText("All day event")] }));

        var dateFields = new List<Node>
        {
            UiHelpers.Field("Start Date", new Input
            {
                Value = editStartDate,
                Placeholder = "yyyy-MM-dd",
                Disabled = editingReadOnly,
                ValueChanged = v => editStartDate = v            })
        };
        if (!editAllDay)
        {
            dateFields.Add(UiHelpers.Field("Start Time", new Input
            {
                Value = editStartTime,
                Placeholder = "HH:mm",
                Disabled = editingReadOnly,
                ValueChanged = v => editStartTime = v
            }));
        }
        dateFields.Add(UiHelpers.Field("End Date", new Input
        {
            Value = editEndDate,
            Placeholder = "yyyy-MM-dd",
            Disabled = editingReadOnly,
            ValueChanged = v => editEndDate = v
        }));
        if (!editAllDay)
        {
            dateFields.Add(UiHelpers.Field("End Time", new Input
            {
                Value = editEndTime,
                Placeholder = "HH:mm",
                Disabled = editingReadOnly,
                ValueChanged = v => editEndTime = v
            }));
        }
        formNodes.Add(UiHelpers.Box("mln-aw-grid-2", dateFields));

        formNodes.Add(UiHelpers.Field("Location", new Input
        {
            Value = editLocation,
            Placeholder = "Location or meeting URL",
            Disabled = editingReadOnly,
            ValueChanged = v => editLocation = v
        }));

        formNodes.Add(UiHelpers.Field("Attendees", new Input
        {
            Value = editAttendees,
            Placeholder = "alice@example.com, bob@example.com",
            Disabled = editingReadOnly,
            ValueChanged = v => editAttendees = v
        }));

        formNodes.Add(UiHelpers.Field("Description", new Textarea
        {
            Value = editDescription,
            Rows = 4,
            Disabled = editingReadOnly,
            ValueChanged = v => editDescription = v
        }));

        if (!string.IsNullOrWhiteSpace(editError))
            formNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(editError)));

        var footerLeft = new List<Node>();
        if (!isNewEvent && !editingReadOnly)
            footerLeft.Add(UiHelpers.Btn("Delete", DeleteEvent, ButtonVariant.Destructive, ButtonSize.Sm, disabled: savingEvent));

        var footerRight = new List<Node>
        {
            UiHelpers.Btn("Close", CloseDialog, ButtonVariant.Outline, ButtonSize.Sm, disabled: savingEvent)
        };
        if (!editingReadOnly)
            footerRight.Add(UiHelpers.Btn(savingEvent ? "Saving..." : "Save", SaveEvent, ButtonVariant.Default, ButtonSize.Sm, disabled: savingEvent));

        formNodes.Add(UiHelpers.Box("mln-aw-cal-dialog-footer",
            UiHelpers.Box("mln-aw-row", footerLeft),
            UiHelpers.Box("mln-aw-row", footerRight)));

        string titleText = isNewEvent ? "New Event" : (editingReadOnly ? "Event Details (Read-only)" : "Edit Event");

        return new Dialog
        {
            Open = true,
            OpenChanged = open => { if (!open) CloseDialog(); },
            Children =
            [
                new DialogContent
                {
                    Size = DialogSize.Lg,
                    Children =
                    [
                        new DialogHeader
                        {
                            Children =
                            [
                                new DialogTitle { Children = [new UIText(titleText)] },
                                new DialogDescription { Children = [new UIText(editingReadOnly ? "This calendar is read-only." : "Changes save to your local calendar store.")] }
                            ]
                        },
                        UiHelpers.ScrollBox("mln-aw-col mln-aw-dialog-scroll", formNodes)
                    ]
                }
            ]
        };
    }

    static int GetEffectiveStartHourForDate(UiCalendarEventView ev, DateOnly date)
    {
        var startDate = CalendarViewHelper.GetEventLocalStartDate(ev);
        return date > startDate ? 0 : ev.Start.ToLocalTime().Hour;
    }
}
