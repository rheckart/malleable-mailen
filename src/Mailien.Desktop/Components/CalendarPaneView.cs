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

public sealed class CalendarPaneView : MailienWidgetBase
{
    private MailienAwAuiHost? _host;
    private string _mode = "month";
    private DateOnly _today = DateOnly.FromDateTime(DateTime.Now);
    private DateOnly _anchorDate = DateOnly.FromDateTime(DateTime.Now);
    private DateOnly _miniMonthDate = new(DateTime.Now.Year, DateTime.Now.Month, 1);

    private bool _deduplicate;
    private bool _dedupeLoaded;
    private bool _syncing;
    private IReadOnlyList<UiCalendarInfo> _calendars = [];
    private IReadOnlyList<UiCalendarEventView> _allEvents = [];
    private IReadOnlyList<UiCalendarEventView> _shownEvents = [];
    private int _duplicateCount;
    private HashSet<DateOnly> _miniMonthEventDates = [];
    private Dictionary<DateOnly, List<UiCalendarEventView>> _groupedByDate = [];
    private (DateTimeOffset Start, DateTimeOffset End)? _loadedRange;

    // Event create/edit/view modal state
    private int _dialogRevision;
    private bool _isDialogOpen;
    private bool _isNewEvent;
    private bool _editingReadOnly;
    private string? _editingEventId;
    private string _editCalendarId = string.Empty;
    private string _editTitle = string.Empty;
    private bool _editAllDay;
    private string _editStartDate = string.Empty;
    private string _editStartTime = "09:00";
    private string _editEndDate = string.Empty;
    private string _editEndTime = "10:00";
    private string _editLocation = string.Empty;
    private string _editAttendees = string.Empty;
    private string _editDescription = string.Empty;
    private string? _editRRule;
    private string? _editError;
    private bool _savingEvent;

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _today = DateOnly.FromDateTime(DateTime.Now);
        _anchorDate = _today;
        _miniMonthDate = new DateOnly(_anchorDate.Year, _anchorDate.Month, 1);
        _mode = CalendarViewHelper.NormalizeMode(WidgetHelpers.GetString(Props, "mode", "month"));
        _host.State.DataChanged += OnDataChanged;
        _host.State.Changed += OnStateChanged;
        _ = LoadAllAsync(_host, forceReloadRange: true);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.DataChanged -= OnDataChanged;
            _host.State.Changed -= OnStateChanged;
        }
    }

    protected override void OnPropsUpdated()
    {
        if (Props.TryGetValue("mode", out var rawMode) && rawMode is not null)
        {
            var next = CalendarViewHelper.NormalizeMode(rawMode.ToString());
            if (!string.Equals(_mode, next, StringComparison.Ordinal))
                _mode = next;
        }
        if (_host is not null)
            _ = LoadAllAsync(_host, forceReloadRange: true);
    }

    private void OnDataChanged()
    {
        if (_host is not null)
            _ = LoadAllAsync(_host, forceReloadRange: true);
    }

    private void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, Invalidate);

    private async Task LoadAllAsync(MailienAwAuiHost host, bool forceReloadRange)
    {
        var calendars = await host.Data.GetCalendarsAsync().ConfigureAwait(false);
        bool dedupe = _deduplicate;
        if (!_dedupeLoaded)
        {
            dedupe = await host.Data.GetCalendarDeduplicateAsync().ConfigureAwait(false);
            if (!dedupe && Props.TryGetValue("showDeduplicated", out var rawDedupe) && rawDedupe is bool propBool && propBool)
                dedupe = true;
            _dedupeLoaded = true;
        }

        var (rangeStart, rangeEnd) = ComputeEffectiveFetchRange();
        var events = _allEvents;
        if (forceReloadRange || _loadedRange is null || rangeStart < _loadedRange.Value.Start || rangeEnd > _loadedRange.Value.End)
        {
            events = await host.Data.GetCalendarEventsInRangeAsync(
                rangeStart,
                rangeEnd,
                includeHiddenCalendars: false,
                deduplicate: false).ConfigureAwait(false);
            _loadedRange = (rangeStart, rangeEnd);
        }

        MailienAwAuiHost.PostToUi(Root, () =>
        {
            _today = DateOnly.FromDateTime(DateTime.Now);
            _calendars = calendars;
            _deduplicate = dedupe;
            _allEvents = events;
            RecomputeDerivedViews();
            Invalidate();
        });
    }

    private (DateTimeOffset Start, DateTimeOffset End) ComputeEffectiveFetchRange()
    {
        var mainRange = CalendarViewHelper.ComputeQueryRange(_anchorDate, _mode);
        var miniRange = CalendarViewHelper.ComputeQueryRange(_miniMonthDate, "month");
        var start = mainRange.Start < miniRange.Start ? mainRange.Start : miniRange.Start;
        var end = mainRange.End > miniRange.End ? mainRange.End : miniRange.End;
        return (start, end);
    }

    private void RecomputeDerivedViews()
    {
        var calById = _calendars.ToDictionary(c => c.Id, StringComparer.Ordinal);
        var dedupeRes = CalendarViewHelper.ApplyDeduplication(_allEvents, calById, _deduplicate);
        _shownEvents = dedupeRes.Events;
        _duplicateCount = dedupeRes.DuplicateCount;

        var (rangeStart, rangeEnd) = ComputeEffectiveFetchRange();
        var startDate = DateOnly.FromDateTime(rangeStart.ToLocalTime().DateTime);
        var endDate = DateOnly.FromDateTime(rangeEnd.ToLocalTime().DateTime);
        _groupedByDate = CalendarViewHelper.GroupEventsByLocalDate(_shownEvents, startDate, endDate);
        _miniMonthEventDates = _groupedByDate.Keys.ToHashSet();
    }

    private void SetMode(string mode)
    {
        var norm = CalendarViewHelper.NormalizeMode(mode);
        if (string.Equals(_mode, norm, StringComparison.Ordinal))
            return;
        _mode = norm;
        if (_host is not null)
            _ = LoadAllAsync(_host, forceReloadRange: false);
        Invalidate();
    }

    private void SetAnchorDate(DateOnly date, bool switchToDay = false)
    {
        _anchorDate = date;
        _miniMonthDate = new DateOnly(date.Year, date.Month, 1);
        if (switchToDay)
            _mode = "day";
        if (_host is not null)
            _ = LoadAllAsync(_host, forceReloadRange: false);
        Invalidate();
    }

    private void StepPeriod(int delta)
    {
        SetAnchorDate(CalendarViewHelper.StepAnchor(_anchorDate, _mode, delta));
    }

    private void GoToday()
    {
        _today = DateOnly.FromDateTime(DateTime.Now);
        SetAnchorDate(_today);
    }

    private void StepMiniMonth(int delta)
    {
        _miniMonthDate = _miniMonthDate.AddMonths(delta);
        if (_host is not null)
            _ = LoadAllAsync(_host, forceReloadRange: false);
        Invalidate();
    }

    private void OnDedupeChanged(bool enabled)
    {
        _deduplicate = enabled;
        RecomputeDerivedViews();
        Invalidate();
        if (_host is not null)
            _ = _host.Data.SetCalendarDeduplicateAsync(enabled);
    }

    private void ToggleCalendarVisible(UiCalendarInfo cal)
    {
        if (_host is null)
            return;
        var next = !cal.IsVisible;
        _ = _host.RunUiAsync(Root, async () =>
        {
            await _host.Data.SetCalendarVisibleAsync(cal.Id, next).ConfigureAwait(false);
            await LoadAllAsync(_host, forceReloadRange: true).ConfigureAwait(false);
        }, Invalidate);
    }

    private void SyncNow()
    {
        if (_host is null || _syncing)
            return;
        _syncing = true;
        Invalidate();
        _ = RunSyncAsync(_host);
    }

    private async Task RunSyncAsync(MailienAwAuiHost host)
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
            _syncing = false;
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
        }
    }

    private void OpenNewEvent(DateOnly date, int startHour = 9, bool allDay = false)
    {
        var writable = _calendars.FirstOrDefault(c => c.IsDefault && !c.IsReadOnly)
                       ?? _calendars.FirstOrDefault(c => !c.IsReadOnly)
                       ?? _calendars.FirstOrDefault();

        _dialogRevision++;
        _isNewEvent = true;
        _editingReadOnly = false;
        _editingEventId = null;
        _editCalendarId = writable?.Id ?? string.Empty;
        _editTitle = string.Empty;
        _editAllDay = allDay;
        _editStartDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        _editStartTime = $"{Math.Clamp(startHour, 0, 23):00}:00";
        var endHour = Math.Min(23, startHour + 1);
        _editEndDate = (allDay ? date.AddDays(1) : date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        _editEndTime = startHour >= 23 ? "23:59" : $"{endHour:00}:00";
        _editLocation = string.Empty;
        _editAttendees = string.Empty;
        _editDescription = string.Empty;
        _editRRule = null;
        _editError = null;
        _isDialogOpen = true;
        Invalidate();
    }

    private void OpenEditEvent(UiCalendarEventView ev)
    {
        var cal = _calendars.FirstOrDefault(c => string.Equals(c.Id, ev.CalendarId, StringComparison.Ordinal));
        _dialogRevision++;
        _isNewEvent = false;
        _editingReadOnly = ev.IsReadOnly || (cal?.IsReadOnly ?? false);
        _editingEventId = ev.SourceEventId ?? ev.Id;
        _editCalendarId = ev.CalendarId;
        _editTitle = ev.Title;
        _editAllDay = ev.IsAllDay;

        if (ev.IsAllDay)
        {
            var sd = CalendarViewHelper.GetEventLocalStartDate(ev);
            var ed = CalendarViewHelper.GetEventLocalEndDate(ev, inclusive: false);
            _editStartDate = sd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _editEndDate = ed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _editStartTime = "00:00";
            _editEndTime = "00:00";
        }
        else
        {
            var ls = ev.Start.ToLocalTime();
            var le = ev.End.ToLocalTime();
            _editStartDate = ls.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _editStartTime = ls.ToString("HH:mm", CultureInfo.InvariantCulture);
            _editEndDate = le.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            _editEndTime = le.ToString("HH:mm", CultureInfo.InvariantCulture);
        }

        _editLocation = ev.Location ?? string.Empty;
        _editAttendees = string.Join(", ", ev.AttendeeEmails);
        _editDescription = ev.Description ?? string.Empty;
        _editRRule = ev.RRule;
        _editError = null;
        _isDialogOpen = true;
        Invalidate();
    }

    private void CloseDialog()
    {
        _isDialogOpen = false;
        _editError = null;
        Invalidate();
    }

    private void SaveEvent()
    {
        if (_host is null || _savingEvent || _editingReadOnly)
            return;

        if (string.IsNullOrWhiteSpace(_editTitle))
        {
            _editError = "Enter an event title.";
            Invalidate();
            return;
        }

        if (!DateOnly.TryParseExact(_editStartDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var sd))
        {
            _editError = "Start date must use yyyy-MM-dd format.";
            Invalidate();
            return;
        }

        if (!DateOnly.TryParseExact(_editEndDate.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ed))
        {
            _editError = "End date must use yyyy-MM-dd format.";
            Invalidate();
            return;
        }

        DateTimeOffset startDto;
        DateTimeOffset endDto;
        if (_editAllDay)
        {
            if (ed <= sd)
                ed = sd.AddDays(1);
            startDto = new DateTimeOffset(sd.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.Zero);
            endDto = new DateTimeOffset(ed.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), TimeSpan.Zero);
        }
        else
        {
            if (!TimeOnly.TryParseExact(_editStartTime.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var st)
                && !TimeOnly.TryParse(_editStartTime.Trim(), CultureInfo.InvariantCulture, out st))
            {
                _editError = "Start time must use HH:mm format.";
                Invalidate();
                return;
            }
            if (!TimeOnly.TryParseExact(_editEndTime.Trim(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var et)
                && !TimeOnly.TryParse(_editEndTime.Trim(), CultureInfo.InvariantCulture, out et))
            {
                _editError = "End time must use HH:mm format.";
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
                _editError = "End time must be after start time.";
                Invalidate();
                return;
            }
        }

        var attendees = _editAttendees
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var cal = _calendars.FirstOrDefault(c => string.Equals(c.Id, _editCalendarId, StringComparison.Ordinal))
                  ?? _calendars.FirstOrDefault(c => !c.IsReadOnly)
                  ?? _calendars.FirstOrDefault();

        var id = _isNewEvent ? string.Empty : (_editingEventId ?? string.Empty);
        var model = new UiCalendarEventView(
            Id: id,
            CalendarId: cal?.Id ?? _editCalendarId,
            CalendarName: cal?.Name ?? "Calendar",
            Title: _editTitle.Trim(),
            Start: startDto,
            End: endDto,
            IsAllDay: _editAllDay,
            AttendeeEmails: attendees,
            Location: string.IsNullOrWhiteSpace(_editLocation) ? null : _editLocation.Trim(),
            IsDuplicate: false,
            Description: string.IsNullOrWhiteSpace(_editDescription) ? null : _editDescription.Trim(),
            CalendarColor: cal?.Color,
            IsRecurring: !string.IsNullOrWhiteSpace(_editRRule),
            IsReadOnly: false,
            RRule: _editRRule,
            SourceEventId: string.IsNullOrWhiteSpace(id) ? null : id);

        _savingEvent = true;
        _editError = null;
        Invalidate();
        _ = SaveEventAsync(_host, model);
    }

    private async Task SaveEventAsync(MailienAwAuiHost host, UiCalendarEventView model)
    {
        try
        {
            await host.Data.SaveCalendarEventAsync(model).ConfigureAwait(false);
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _isDialogOpen = false;
                _savingEvent = false;
                host.State.RaiseDataChanged();
                host.ShowToast(_isNewEvent ? "Event created" : "Event updated", model.Title, ToastVariant.Success);
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _savingEvent = false;
                _editError = ex.Message;
                Invalidate();
            });
        }
    }

    private void DeleteEvent()
    {
        if (_host is null || _isNewEvent || _editingReadOnly || string.IsNullOrWhiteSpace(_editingEventId))
            return;

        var id = _editingEventId!;
        _savingEvent = true;
        Invalidate();
        _ = DeleteEventAsync(_host, id);
    }

    private async Task DeleteEventAsync(MailienAwAuiHost host, string eventId)
    {
        try
        {
            await host.Data.DeleteCalendarEventAsync(eventId).ConfigureAwait(false);
            await LoadAllAsync(host, forceReloadRange: true).ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _isDialogOpen = false;
                _savingEvent = false;
                host.State.RaiseDataChanged();
                host.ShowToast("Event deleted", null, ToastVariant.Info);
                Invalidate();
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _savingEvent = false;
                _editError = ex.Message;
                Invalidate();
            });
        }
    }

    private List<UiCalendarEventView> EventsForDate(DateOnly date) =>
        _groupedByDate.TryGetValue(date, out var list) ? list : [];

    protected override Node Build()
    {
        var host = _host ?? Use<MailienAwAuiHost>();
        var compact = host.State.IsMobile || WidgetHelpers.GetBool(Props, "compact", false);

        var mainNodes = new List<Node>
        {
            BuildToolbar(host),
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

        if (_isDialogOpen)
            rootChildren.Add(BuildEventDialog());

        return UiHelpers.Box("mln-aw-pane mln-aw-cal-pane", rootChildren);
    }

    private Node BuildCompactControlsRow()
    {
        var nodes = new List<Node>
        {
            UiHelpers.Btn("+ New Event", () => OpenNewEvent(_anchorDate, 9), ButtonVariant.Default, ButtonSize.Xs),
            BuildDedupeRow()
        };
        return UiHelpers.Box("mln-aw-cal-compact-controls", nodes);
    }

    private Node BuildSidebar()
    {
        var nodes = new List<Node>
        {
            UiHelpers.Btn("+ New Event", () => OpenNewEvent(_anchorDate, 9), ButtonVariant.Default, ButtonSize.Sm, className: "mln-aw-cal-new-btn"),
            BuildMiniMonth(),
            UiHelpers.Box("mln-aw-cal-sep"),
            BuildDedupeRow(),
            UiHelpers.Label("Calendars", "mln-aw-cal-sidebar-title"),
            BuildCalendarsList()
        };

        return UiHelpers.Box("mln-aw-cal-sidebar", nodes);
    }

    private Node BuildMiniMonth()
    {
        var header = UiHelpers.Box("mln-aw-cal-mini-head",
            UiHelpers.Label(_miniMonthDate.ToDateTime(TimeOnly.MinValue).ToString("MMM yyyy", CultureInfo.InvariantCulture), "mln-aw-cal-mini-title"),
            UiHelpers.Box("mln-aw-row",
                UiHelpers.Btn("<", () => StepMiniMonth(-1), ButtonVariant.Ghost, ButtonSize.Xs),
                UiHelpers.Btn(">", () => StepMiniMonth(1), ButtonVariant.Ghost, ButtonSize.Xs)));

        var dowRow = UiHelpers.Box("mln-aw-cal-mini-row",
            new[] { "S", "M", "T", "W", "T", "F", "S" }
                .Select(d => (Node)UiHelpers.Label(d, "mln-aw-cal-mini-dow"))
                .ToList());

        var cells = CalendarViewHelper.BuildMonthGrid(_miniMonthDate, DayOfWeek.Sunday, _today);
        var weekRows = new List<Node> { header, dowRow };

        for (var w = 0; w < 6; w++)
        {
            var rowCells = new List<Node>(7);
            for (var d = 0; d < 7; d++)
            {
                var cell = cells[w * 7 + d];
                var isSelected = cell.Date == _anchorDate;
                var hasEvents = _miniMonthEventDates.Contains(cell.Date);
                var cls = "mln-aw-cal-mini-cell";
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
                    Children = new NodeList(inner)
                });
            }
            weekRows.Add(UiHelpers.Box("mln-aw-cal-mini-row", rowCells));
        }

        return UiHelpers.Box("mln-aw-cal-mini", weekRows);
    }

    private Node BuildDedupeRow()
    {
        var rowChildren = new List<Node>
        {
            new Checkbox
            {
                Id = "cal-dedupe-check",
                Checked = _deduplicate,
                CheckedChanged = OnDedupeChanged
            },
            new Label
            {
                For = "cal-dedupe-check",
                Class = "mln-aw-cal-dedupe-label",
                Children = [new UIText("Deduplicate events")]
            }
        };

        if (_deduplicate && _duplicateCount > 0)
            rowChildren.Add(UiHelpers.Chip($"{_duplicateCount} hidden", BadgeVariant.Secondary, "mln-aw-cal-mini-badge"));

        return UiHelpers.Box("mln-aw-cal-dedupe-row", rowChildren);
    }

    private Node BuildCalendarsList()
    {
        if (_calendars.Count == 0)
            return UiHelpers.Box("mln-aw-empty", new UIText("No calendars synced yet."));

        var rows = new List<Node>(_calendars.Count);
        foreach (var cal in _calendars)
        {
            var color = CalendarViewHelper.SafeColor(cal.Color);
            var checkId = $"cal-vis-{Math.Abs(cal.Id.GetHashCode(StringComparison.Ordinal))}";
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

        return UiHelpers.Box("mln-aw-cal-list", rows);
    }

    private Node BuildToolbar(MailienAwAuiHost host)
    {
        var title = CalendarViewHelper.FormatHeaderTitle(_anchorDate, _mode);
        var modeButtons = CalendarViewHelper.AllModes
            .Select(m => (Node)UiHelpers.Btn(
                CalendarViewHelper.ModeDisplayLabel(m),
                () => SetMode(m),
                string.Equals(_mode, m, StringComparison.Ordinal) ? ButtonVariant.Default : ButtonVariant.Ghost,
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
                UiHelpers.Btn(_syncing ? "Syncing..." : "Sync", SyncNow, ButtonVariant.Ghost, ButtonSize.Xs, disabled: _syncing),
                UiHelpers.Box("mln-aw-cal-seg", modeButtons)));
    }

    private Node BuildActiveView(bool compact) => _mode switch
    {
        "day" => BuildDayView(compact),
        "workweek" => BuildWorkWeekView(),
        "week" => BuildWeekView(),
        "agenda" => BuildAgendaView(),
        _ => BuildMonthView()
    };

    private Node BuildMonthView()
    {
        var weekdayNames = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        var headerRow = UiHelpers.Box("mln-aw-cal-month-hdr-row",
            weekdayNames.Select(n => (Node)UiHelpers.Box("mln-aw-cal-month-hdr-cell", UiHelpers.Label(n, "mln-aw-cal-hdr-text"))).ToList());

        var gridCells = CalendarViewHelper.BuildMonthGrid(_anchorDate, DayOfWeek.Sunday, _today);
        var rows = new List<Node>(6);

        for (var w = 0; w < 6; w++)
        {
            var rowCells = new List<Node>(7);
            for (var d = 0; d < 7; d++)
            {
                var cell = gridCells[w * 7 + d];
                var dayEvents = EventsForDate(cell.Date);
                var cls = "mln-aw-cal-month-cell";
                if (!cell.InMonth) cls += " muted";
                if (cell.Date == _anchorDate) cls += " selected";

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
                    var moreCount = dayEvents.Count - maxChips;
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

    private Node BuildWorkWeekView()
    {
        var days = CalendarViewHelper.BuildWorkWeekDays(_anchorDate, _today);
        var hdrCells = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("Time", "mln-aw-cal-hdr-text"))
        };
        foreach (var d in days)
            hdrCells.Add(BuildColumnDayHeader(d, switchToDayOnClick: false));

        var bodyRows = new List<Node>();
        var anyAllDay = days.Any(d => EventsForDate(d.Date).Any(e => e.IsAllDay));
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
        var hours = CalendarViewHelper.ComputeWorkdayHours(timedInWeek, defaultStartHour: 8, defaultEndHour: 18);

        var hourRows = new List<Node>(hours.Length);
        foreach (var hour in hours)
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
                var targetHour = hour;
                cellChildren.Add(new UIButton
                {
                    Class = "mln-aw-cal-slot-add",
                    OnClick = _ => OpenNewEvent(targetDate, targetHour),
                    Children = [new UIText("+")]
                });

                var cls = d.IsToday ? "mln-aw-cal-hour-cell today" : "mln-aw-cal-hour-cell";
                slotCells.Add(UiHelpers.Box(cls, cellChildren));
            }

            hourRows.Add(UiHelpers.Box("mln-aw-cal-hour-row", slotCells));
        }

        return UiHelpers.Box("mln-aw-cal-workweek",
            UiHelpers.Box("mln-aw-cal-col-hdr-row", hdrCells),
            anyAllDay ? UiHelpers.Box("mln-aw-cal-allday-wrap", bodyRows) : UiHelpers.Box(),
            UiHelpers.Box("mln-aw-cal-scroll-body", hourRows));
    }

    private Node BuildWeekView()
    {
        var days = CalendarViewHelper.BuildWeekDays(_anchorDate, DayOfWeek.Sunday, _today);
        var hdrCells = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-gutter", UiHelpers.Label("Day", "mln-aw-cal-hdr-text"))
        };
        foreach (var d in days)
            hdrCells.Add(BuildColumnDayHeader(d, switchToDayOnClick: false));

        var anyAllDay = days.Any(d => EventsForDate(d.Date).Any(e => e.IsAllDay));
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
            var cardNodes = timed.Select(ev => BuildEventCard(ev, showTimeRange: true, showLocation: true)).ToList();
            var targetDate = d.Date;
            cardNodes.Add(UiHelpers.Btn("+ Add", () => OpenNewEvent(targetDate, 9), ButtonVariant.Ghost, ButtonSize.Xs, className: "mln-aw-cal-slot-add"));

            var cls = d.Date == _anchorDate ? "mln-aw-cal-week-col selected" : "mln-aw-cal-week-col";
            cols.Add(UiHelpers.Box(cls, cardNodes));
        }

        return UiHelpers.Box("mln-aw-cal-week",
            UiHelpers.Box("mln-aw-cal-col-hdr-row", hdrCells),
            allDayRow,
            UiHelpers.Box("mln-aw-cal-week-scroll",
                UiHelpers.Box("mln-aw-cal-week-cols", cols)));
    }

    private Node BuildDayView(bool compact)
    {
        var dayEvents = EventsForDate(_anchorDate);
        var allDayEvents = dayEvents.Where(e => e.IsAllDay).ToList();
        var timedEvents = dayEvents.Where(e => !e.IsAllDay).ToList();

        var subHdrChildren = new List<Node>
        {
            UiHelpers.Label(_anchorDate.ToDateTime(TimeOnly.MinValue).ToString("dddd, MMM d, yyyy", CultureInfo.InvariantCulture), "mln-aw-cal-subhdr-title")
        };
        if (_anchorDate == _today)
            subHdrChildren.Add(UiHelpers.Chip("Today", BadgeVariant.Default, "mln-aw-cal-mini-badge"));
        subHdrChildren.Add(UiHelpers.Btn("+ New Event", () => OpenNewEvent(_anchorDate, 9), ButtonVariant.Ghost, ButtonSize.Xs));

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
        for (var hour = 0; hour < 24; hour++)
        {
            var isWorkHour = hour is >= 8 and < 18;
            var hourEvents = timedEvents.Where(e => GetEffectiveStartHourForDate(e, _anchorDate) == hour).ToList();
            var contentNodes = new List<Node>();
            foreach (var ev in hourEvents)
                contentNodes.Add(BuildEventCard(ev, showTimeRange: true, showLocation: true));

            var targetDate = _anchorDate;
            var targetHour = hour;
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

        timelineNodes.Add(UiHelpers.Box("mln-aw-cal-scroll-body", hourRows));

        var splitChildren = new List<Node>
        {
            UiHelpers.Box("mln-aw-cal-day-main", timelineNodes)
        };

        if (!compact)
            splitChildren.Add(BuildDayDetailsPanel(dayEvents));

        return UiHelpers.Box("mln-aw-cal-day-split", splitChildren);
    }

    private Node BuildDayDetailsPanel(IReadOnlyList<UiCalendarEventView> dayEvents)
    {
        var bodyNodes = new List<Node>();
        if (dayEvents.Count == 0)
        {
            bodyNodes.Add(UiHelpers.Box("mln-aw-empty",
                UiHelpers.Label("No events scheduled for this day."),
                UiHelpers.Btn("+ New Event", () => OpenNewEvent(_anchorDate, 9), ButtonVariant.Default, ButtonSize.Xs)));
        }
        else
        {
            foreach (var ev in dayEvents)
            {
                var color = CalendarViewHelper.SafeColor(ev.CalendarColor);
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
                    Children = new NodeList(lines)
                });
            }
        }

        return UiHelpers.Box("mln-aw-cal-details",
            UiHelpers.Box("mln-aw-cal-subhdr",
                UiHelpers.Label("Day Details", "mln-aw-cal-subhdr-title"),
                dayEvents.Count > 0 ? UiHelpers.Chip(dayEvents.Count.ToString(CultureInfo.InvariantCulture), BadgeVariant.Secondary, "mln-aw-cal-mini-badge") : UiHelpers.Box()),
            UiHelpers.Box("mln-aw-cal-details-body", bodyNodes));
    }

    private Node BuildAgendaView()
    {
        var start = _anchorDate;
        var end = _anchorDate.AddDays(30);
        var grouped = CalendarViewHelper.GroupEventsByLocalDate(_shownEvents, start, end);
        var orderedDates = grouped.Keys.OrderBy(d => d).ToList();

        if (orderedDates.Count == 0)
        {
            return UiHelpers.Box("mln-aw-cal-scroll-body",
                UiHelpers.Box("mln-aw-empty",
                    UiHelpers.Label("No upcoming events in this range."),
                    UiHelpers.Btn("+ New Event", () => OpenNewEvent(_anchorDate, 9), ButtonVariant.Default, ButtonSize.Sm)));
        }

        var nodes = new List<Node>();
        foreach (var date in orderedDates)
        {
            var isToday = date == _today;
            var secChildren = new List<Node>
            {
                UiHelpers.Label(date.ToDateTime(TimeOnly.MinValue).ToString("dddd, MMM d, yyyy", CultureInfo.InvariantCulture), "mln-aw-cal-subhdr-title")
            };
            if (isToday)
                secChildren.Add(UiHelpers.Chip("Today", BadgeVariant.Default, "mln-aw-cal-mini-badge"));
            nodes.Add(UiHelpers.Box("mln-aw-cal-agenda-sec", secChildren));

            foreach (var ev in grouped[date])
            {
                var color = CalendarViewHelper.SafeColor(ev.CalendarColor);
                var badgeCls = isToday ? "mln-aw-cal-date-badge today" : "mln-aw-cal-date-badge";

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

        return UiHelpers.Box("mln-aw-cal-scroll-body mln-aw-cal-agenda-body", nodes);
    }

    private Node BuildColumnDayHeader(CalendarDayCell day, bool switchToDayOnClick)
    {
        var cls = "mln-aw-cal-col-hdr";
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

    private Node BuildEventChip(UiCalendarEventView ev, bool includeStartTime)
    {
        var color = CalendarViewHelper.SafeColor(ev.CalendarColor);
        var timePrefix = includeStartTime ? $"{CalendarViewHelper.FormatStartTimeShort(ev)} " : string.Empty;
        var recPrefix = ev.IsRecurring ? "↻ " : string.Empty;
        var text = $"{timePrefix}{recPrefix}{ev.Title}";

        return new UIButton
        {
            Class = "mln-aw-cal-chip",
            Style = $"border-left: 3px solid {color};",
            OnClick = _ => OpenEditEvent(ev),
            Children = [new UIText(text) { Class = "mln-aw-cal-chip-text" }]
        };
    }

    private Node BuildEventCard(UiCalendarEventView ev, bool showTimeRange, bool showLocation)
    {
        var color = CalendarViewHelper.SafeColor(ev.CalendarColor);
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
            Children = new NodeList(lines)
        };
    }

    private Node BuildEventDialog()
    {
        var eligibleCalendars = _calendars
            .Where(c => !c.IsReadOnly || string.Equals(c.Id, _editCalendarId, StringComparison.Ordinal))
            .ToList();

        var calOptions = new List<Node>(eligibleCalendars.Count + 1);
        foreach (var c in eligibleCalendars)
        {
            var label = $"{c.Name}{(string.IsNullOrWhiteSpace(c.AccountEmail) ? "" : $" ({c.AccountEmail})")}";
            calOptions.Add(new SelectItem
            {
                Value = c.Id,
                TextValue = label,
                Children = [new UIText(label)]
            });
        }

        if (!string.IsNullOrWhiteSpace(_editCalendarId)
            && !eligibleCalendars.Any(c => string.Equals(c.Id, _editCalendarId, StringComparison.Ordinal)))
        {
            calOptions.Insert(0, new SelectItem
            {
                Value = _editCalendarId,
                TextValue = _editCalendarId,
                Children = [new UIText(_editCalendarId)]
            });
        }

        var formNodes = new List<Node>
        {
            UiHelpers.Field("Title", new Input
            {
                Value = _editTitle,
                Placeholder = "Event title",
                Disabled = _editingReadOnly,
                ValueChanged = v => { _editTitle = v; }
            })
        };

        if (calOptions.Count > 0)
        {
            formNodes.Add(UiHelpers.Field("Calendar", new Select
            {
                Key = $"cal-ev-select-{_dialogRevision}",
                Value = _editCalendarId,
                Disabled = _editingReadOnly,
                ValueChanged = v => { _editCalendarId = v; Invalidate(); },
                Children =
                [
                    new SelectTrigger { Class = "w-full", Children = [new SelectValue { Placeholder = "Select calendar" }] },
                    new SelectContent { Children = new NodeList(calOptions) }
                ]
            }));
        }

        formNodes.Add(UiHelpers.Box("mln-aw-row",
            new Checkbox
            {
                Id = "cal-ev-allday",
                Checked = _editAllDay,
                Disabled = _editingReadOnly,
                CheckedChanged = v => { _editAllDay = v; Invalidate(); }
            },
            new Label { For = "cal-ev-allday", Children = [new UIText("All day event")] }));

        var dateFields = new List<Node>
        {
            UiHelpers.Field("Start Date", new Input
            {
                Value = _editStartDate,
                Placeholder = "yyyy-MM-dd",
                Disabled = _editingReadOnly,
                ValueChanged = v => { _editStartDate = v; }
            })
        };
        if (!_editAllDay)
        {
            dateFields.Add(UiHelpers.Field("Start Time", new Input
            {
                Value = _editStartTime,
                Placeholder = "HH:mm",
                Disabled = _editingReadOnly,
                ValueChanged = v => { _editStartTime = v; }
            }));
        }
        dateFields.Add(UiHelpers.Field("End Date", new Input
        {
            Value = _editEndDate,
            Placeholder = "yyyy-MM-dd",
            Disabled = _editingReadOnly,
            ValueChanged = v => { _editEndDate = v; }
        }));
        if (!_editAllDay)
        {
            dateFields.Add(UiHelpers.Field("End Time", new Input
            {
                Value = _editEndTime,
                Placeholder = "HH:mm",
                Disabled = _editingReadOnly,
                ValueChanged = v => { _editEndTime = v; }
            }));
        }
        formNodes.Add(UiHelpers.Box("mln-aw-grid-2", dateFields));

        formNodes.Add(UiHelpers.Field("Location", new Input
        {
            Value = _editLocation,
            Placeholder = "Location or meeting URL",
            Disabled = _editingReadOnly,
            ValueChanged = v => { _editLocation = v; }
        }));

        formNodes.Add(UiHelpers.Field("Attendees", new Input
        {
            Value = _editAttendees,
            Placeholder = "alice@example.com, bob@example.com",
            Disabled = _editingReadOnly,
            ValueChanged = v => { _editAttendees = v; }
        }));

        formNodes.Add(UiHelpers.Field("Description", new Textarea
        {
            Value = _editDescription,
            Rows = 4,
            Disabled = _editingReadOnly,
            ValueChanged = v => { _editDescription = v; }
        }));

        if (!string.IsNullOrWhiteSpace(_editError))
            formNodes.Add(UiHelpers.Box("mln-aw-error-box", new UIText(_editError)));

        var footerLeft = new List<Node>();
        if (!_isNewEvent && !_editingReadOnly)
            footerLeft.Add(UiHelpers.Btn("Delete", DeleteEvent, ButtonVariant.Destructive, ButtonSize.Sm, disabled: _savingEvent));

        var footerRight = new List<Node>
        {
            UiHelpers.Btn("Close", CloseDialog, ButtonVariant.Outline, ButtonSize.Sm, disabled: _savingEvent)
        };
        if (!_editingReadOnly)
            footerRight.Add(UiHelpers.Btn(_savingEvent ? "Saving..." : "Save", SaveEvent, ButtonVariant.Default, ButtonSize.Sm, disabled: _savingEvent));

        formNodes.Add(UiHelpers.Box("mln-aw-cal-dialog-footer",
            UiHelpers.Box("mln-aw-row", footerLeft),
            UiHelpers.Box("mln-aw-row", footerRight)));

        var titleText = _isNewEvent ? "New Event" : (_editingReadOnly ? "Event Details (Read-only)" : "Edit Event");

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
                                new DialogDescription { Children = [new UIText(_editingReadOnly ? "This calendar is read-only." : "Changes save to your local calendar store.")] }
                            ]
                        },
                        UiHelpers.Box("mln-aw-col mln-aw-dialog-scroll", formNodes)
                    ]
                }
            ]
        };
    }

    private static int GetEffectiveStartHourForDate(UiCalendarEventView ev, DateOnly date)
    {
        var startDate = CalendarViewHelper.GetEventLocalStartDate(ev);
        if (date > startDate)
            return 0;
        return ev.Start.ToLocalTime().Hour;
    }
}
