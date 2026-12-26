using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Mailien.Domain;

namespace Mailien.Providers;

public sealed record IcalAttendee(
    string Email,
    string Name = "",
    string PartStat = "NEEDS-ACTION",
    string Role = "REQ-PARTICIPANT",
    bool Rsvp = false);

public sealed record IcalEventData(
    string Uid,
    string CalendarId,
    string Title,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool IsAllDay = false,
    string? Description = null,
    string? Location = null,
    string? TimeZoneId = null,
    string? RRule = null,
    IReadOnlyList<DateTimeOffset>? ExDates = null,
    string? OrganizerEmail = null,
    string? OrganizerName = null,
    IReadOnlyList<IcalAttendee>? Attendees = null,
    string Status = "CONFIRMED",
    int Sequence = 0,
    string? Method = null,
    string? RawIcs = null);

public static partial class IcalCodec
{
    public static IReadOnlyList<string> UnfoldLines(string ics)
    {
        if (string.IsNullOrEmpty(ics))
            return [];

        var clean = ics.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        var unfolded = new StringBuilder(clean.Length);
        for (var i = 0; i < clean.Length; i++)
        {
            if (clean[i] == '\n' && i + 1 < clean.Length && (clean[i + 1] == ' ' || clean[i + 1] == '\t'))
            {
                i++;
                continue;
            }
            unfolded.Append(clean[i]);
        }

        var lines = new List<string>();
        foreach (var line in unfolded.ToString().Split('\n'))
        {
            if (line.Length > 0)
                lines.Add(line);
        }
        return lines;
    }

    public static string FoldLine(string line, int maxOctets = 75)
    {
        var clean = line.Replace("\r", string.Empty).Replace("\n", string.Empty);
        var bytes = Encoding.UTF8.GetBytes(clean);
        if (maxOctets < 4 || bytes.Length <= maxOctets)
            return clean;

        var sb = new StringBuilder(clean.Length + 16);
        var pos = 0;
        var first = true;
        while (pos < bytes.Length)
        {
            var limit = first ? maxOctets : maxOctets - 1;
            var take = Math.Min(limit, bytes.Length - pos);
            if (pos + take < bytes.Length)
            {
                // Avoid splitting a multi-byte UTF-8 sequence.
                while (take > 1 && (bytes[pos + take] & 0xC0) == 0x80)
                    take--;
            }
            if (!first)
                sb.Append("\r\n ");
            sb.Append(Encoding.UTF8.GetString(bytes, pos, take));
            pos += take;
            first = false;
        }
        return sb.ToString();
    }

    public static IReadOnlyList<IcalEventData> ParseEvents(string ics, string calendarId = "")
    {
        var lines = UnfoldLines(ics);
        var events = new List<IcalEventData>();
        var inEvent = false;
        var nestedDepth = 0;
        string? calMethod = null;

        var uid = string.Empty;
        var title = string.Empty;
        string? description = null;
        string? location = null;
        string? rrule = null;
        string? tzId = null;
        var status = "CONFIRMED";
        var sequence = 0;
        DateTimeOffset start = default;
        DateTimeOffset end = default;
        var hasStart = false;
        var hasEnd = false;
        var isAllDay = false;
        TimeSpan? duration = null;
        string? organizerEmail = null;
        string? organizerName = null;
        var attendees = new List<IcalAttendee>();
        var exDates = new List<DateTimeOffset>();

        void ResetEvent()
        {
            nestedDepth = 0;
            uid = string.Empty;
            title = string.Empty;
            description = null;
            location = null;
            rrule = null;
            tzId = null;
            status = "CONFIRMED";
            sequence = 0;
            start = default;
            end = default;
            hasStart = false;
            hasEnd = false;
            isAllDay = false;
            duration = null;
            organizerEmail = null;
            organizerName = null;
            attendees = [];
            exDates = [];
        }

        foreach (var line in lines)
        {
            var cl = ParseContentLine(line);
            if (!cl.Valid)
                continue;

            if (!inEvent)
            {
                if (cl.Name == "METHOD")
                    calMethod = cl.Value.Trim().ToUpperInvariant();
                else if (cl.Name == "BEGIN" && cl.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                {
                    inEvent = true;
                    ResetEvent();
                }
                continue;
            }

            if (cl.Name == "BEGIN")
            {
                nestedDepth++;
                continue;
            }

            if (cl.Name == "END")
            {
                if (nestedDepth > 0)
                {
                    nestedDepth--;
                    continue;
                }

                if (!cl.Value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (hasStart)
                {
                    var effectiveEnd = hasEnd
                        ? end
                        : duration.HasValue
                            ? start + duration.Value
                            : isAllDay ? start.AddDays(1) : start.AddHours(1);
                    if (effectiveEnd < start)
                        effectiveEnd = isAllDay ? start.AddDays(1) : start.AddHours(1);

                    events.Add(new IcalEventData(
                        Uid: string.IsNullOrWhiteSpace(uid) ? Guid.NewGuid().ToString("N") : uid,
                        CalendarId: calendarId,
                        Title: title,
                        Start: start,
                        End: effectiveEnd,
                        IsAllDay: isAllDay,
                        Description: description,
                        Location: location,
                        TimeZoneId: tzId,
                        RRule: rrule,
                        ExDates: exDates,
                        OrganizerEmail: organizerEmail,
                        OrganizerName: organizerName,
                        Attendees: attendees,
                        Status: status,
                        Sequence: sequence,
                        Method: calMethod,
                        RawIcs: ics));
                }
                inEvent = false;
                continue;
            }

            if (nestedDepth > 0)
                continue;

            switch (cl.Name)
            {
                case "UID":
                    uid = cl.Value.Trim();
                    break;
                case "SUMMARY":
                    title = UnescapeText(cl.Value);
                    break;
                case "DESCRIPTION":
                    description = UnescapeText(cl.Value);
                    break;
                case "LOCATION":
                    location = UnescapeText(cl.Value);
                    break;
                case "RRULE":
                    rrule = cl.Value.Trim();
                    break;
                case "STATUS":
                    status = cl.Value.Trim().ToUpperInvariant();
                    break;
                case "SEQUENCE":
                    if (int.TryParse(cl.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seq))
                        sequence = seq;
                    break;
                case "DTSTART":
                {
                    var paramTz = cl.Params.GetValueOrDefault("TZID");
                    var forceDate = string.Equals(cl.Params.GetValueOrDefault("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase);
                    if (TryParseIcalDateTime(cl.Value, paramTz, forceDate, out var dt, out var dateOnly))
                    {
                        start = dt;
                        hasStart = true;
                        isAllDay = dateOnly;
                        tzId = paramTz ?? tzId;
                    }
                    break;
                }
                case "DTEND":
                {
                    var paramTz = cl.Params.GetValueOrDefault("TZID");
                    var forceDate = string.Equals(cl.Params.GetValueOrDefault("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase);
                    if (TryParseIcalDateTime(cl.Value, paramTz, forceDate, out var dt, out _))
                    {
                        end = dt;
                        hasEnd = true;
                    }
                    break;
                }
                case "DURATION":
                    if (TryParseIsoDuration(cl.Value, out var dur))
                        duration = dur;
                    break;
                case "EXDATE":
                {
                    var paramTz = cl.Params.GetValueOrDefault("TZID");
                    var forceDate = string.Equals(cl.Params.GetValueOrDefault("VALUE"), "DATE", StringComparison.OrdinalIgnoreCase);
                    foreach (var tok in cl.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (TryParseIcalDateTime(tok, paramTz, forceDate, out var exDt, out _))
                            exDates.Add(exDt);
                    }
                    break;
                }
                case "ORGANIZER":
                    organizerEmail = StripMailto(cl.Value);
                    organizerName = cl.Params.GetValueOrDefault("CN");
                    break;
                case "ATTENDEE":
                {
                    var email = StripMailto(cl.Value);
                    if (!string.IsNullOrWhiteSpace(email))
                    {
                        attendees.Add(new IcalAttendee(
                            Email: email,
                            Name: cl.Params.GetValueOrDefault("CN") ?? string.Empty,
                            PartStat: (cl.Params.GetValueOrDefault("PARTSTAT") ?? "NEEDS-ACTION").ToUpperInvariant(),
                            Role: (cl.Params.GetValueOrDefault("ROLE") ?? "REQ-PARTICIPANT").ToUpperInvariant(),
                            Rsvp: string.Equals(cl.Params.GetValueOrDefault("RSVP"), "TRUE", StringComparison.OrdinalIgnoreCase)));
                    }
                    break;
                }
            }
        }

        return events;
    }

    public static IReadOnlyList<CalendarEventRecord> ParseCalendarEvents(string ics, string calendarId = "") =>
        ParseEvents(ics, calendarId).Select(ToCalendarEventRecord).ToList();

    public static CalendarEventRecord ToCalendarEventRecord(IcalEventData ev) =>
        new(
            Id: ev.Uid,
            CalendarId: ev.CalendarId,
            Title: ev.Title,
            Start: ev.Start,
            End: ev.End,
            AttendeeEmails: (ev.Attendees ?? []).Select(a => a.Email).ToList(),
            IsAllDay: ev.IsAllDay,
            Location: ev.Location,
            Description: ev.Description,
            RRule: ev.RRule);

    public static string SerializeEvent(IcalEventData ev)
    {
        ArgumentNullException.ThrowIfNull(ev);

        var sb = new StringBuilder();
        AppendLine(sb, "BEGIN:VCALENDAR");
        AppendLine(sb, "VERSION:2.0");
        AppendLine(sb, "PRODID:-//Mailien//Calendar//EN");
        AppendLine(sb, "CALSCALE:GREGORIAN");
        if (!string.IsNullOrWhiteSpace(ev.Method))
            AppendLine(sb, $"METHOD:{ev.Method.Trim().ToUpperInvariant()}");
        AppendLine(sb, "BEGIN:VEVENT");
        AppendLine(sb, $"UID:{EscapeText(string.IsNullOrWhiteSpace(ev.Uid) ? Guid.NewGuid().ToString("N") : ev.Uid)}");
        AppendLine(sb, $"DTSTAMP:{DateTimeOffset.UtcNow:yyyyMMdd'T'HHmmss'Z'}");

        if (ev.IsAllDay)
        {
            AppendLine(sb, $"DTSTART;VALUE=DATE:{ev.Start:yyyyMMdd}");
            AppendLine(sb, $"DTEND;VALUE=DATE:{ev.End:yyyyMMdd}");
        }
        else
        {
            AppendLine(sb, $"DTSTART:{ev.Start.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
            AppendLine(sb, $"DTEND:{ev.End.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}");
        }

        AppendLine(sb, $"SUMMARY:{EscapeText(ev.Title)}");
        if (!string.IsNullOrEmpty(ev.Description))
            AppendLine(sb, $"DESCRIPTION:{EscapeText(ev.Description)}");
        if (!string.IsNullOrEmpty(ev.Location))
            AppendLine(sb, $"LOCATION:{EscapeText(ev.Location)}");
        if (!string.IsNullOrWhiteSpace(ev.RRule))
        {
            var r = ev.RRule.Trim();
            if (r.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                r = r[6..].Trim();
            AppendLine(sb, $"RRULE:{r}");
        }
        if (ev.ExDates is { Count: > 0 })
        {
            var formatted = ev.IsAllDay
                ? string.Join(',', ev.ExDates.Select(d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture)))
                : string.Join(',', ev.ExDates.Select(d => d.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)));
            AppendLine(sb, ev.IsAllDay ? $"EXDATE;VALUE=DATE:{formatted}" : $"EXDATE:{formatted}");
        }
        if (!string.IsNullOrWhiteSpace(ev.Status))
            AppendLine(sb, $"STATUS:{ev.Status.Trim().ToUpperInvariant()}");
        if (ev.Sequence > 0)
            AppendLine(sb, $"SEQUENCE:{ev.Sequence}");

        if (!string.IsNullOrWhiteSpace(ev.OrganizerEmail))
        {
            var cn = !string.IsNullOrWhiteSpace(ev.OrganizerName)
                ? $";CN={QuoteParamIfNeeded(ev.OrganizerName)}"
                : string.Empty;
            AppendLine(sb, $"ORGANIZER{cn}:mailto:{ev.OrganizerEmail.Trim()}");
        }

        if (ev.Attendees is { Count: > 0 })
        {
            foreach (var att in ev.Attendees)
            {
                var p = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(att.Name))
                    p.Append($";CN={QuoteParamIfNeeded(att.Name)}");
                if (!string.IsNullOrWhiteSpace(att.Role))
                    p.Append($";ROLE={att.Role.Trim().ToUpperInvariant()}");
                if (!string.IsNullOrWhiteSpace(att.PartStat))
                    p.Append($";PARTSTAT={att.PartStat.Trim().ToUpperInvariant()}");
                if (att.Rsvp)
                    p.Append(";RSVP=TRUE");
                AppendLine(sb, $"ATTENDEE{p}:mailto:{att.Email.Trim()}");
            }
        }

        AppendLine(sb, "END:VEVENT");
        AppendLine(sb, "END:VCALENDAR");
        return sb.ToString();
    }

    public static string SerializeCalendarEvent(
        CalendarEventRecord ev,
        string? rrule = null,
        string? description = null,
        string? location = null,
        string? organizerEmail = null)
    {
        ArgumentNullException.ThrowIfNull(ev);
        var attendees = ev.AttendeeEmails
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => new IcalAttendee(e))
            .ToList();
        return SerializeEvent(new IcalEventData(
            Uid: ev.Id,
            CalendarId: ev.CalendarId,
            Title: ev.Title,
            Start: ev.Start,
            End: ev.End,
            IsAllDay: ev.IsAllDay,
            Description: description,
            Location: location,
            RRule: rrule,
            OrganizerEmail: organizerEmail,
            Attendees: attendees));
    }

    public static IReadOnlyList<CalendarEventRecord> ExpandRecurrence(
        IcalEventData ev,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd,
        int maxOccurrences = 500)
    {
        ArgumentNullException.ThrowIfNull(ev);
        if (rangeEnd < rangeStart || maxOccurrences <= 0)
            return [];

        if (string.IsNullOrWhiteSpace(ev.RRule))
        {
            if (ev.End >= rangeStart && ev.Start <= rangeEnd)
                return [ToCalendarEventRecord(ev)];
            return [];
        }

        var rule = ParseRRule(ev.RRule, ev.Start.Offset);
        if (!rule.Valid)
        {
            return ev.End >= rangeStart && ev.Start <= rangeEnd
                ? [ToCalendarEventRecord(ev)]
                : [];
        }

        var duration = ev.End - ev.Start;
        var exInstants = new HashSet<DateTimeOffset>();
        var exDates = new HashSet<DateOnly>();
        if (ev.ExDates is not null)
        {
            foreach (var ex in ev.ExDates)
            {
                if (ev.IsAllDay)
                    exDates.Add(DateOnly.FromDateTime(ex.Date));
                else
                    exInstants.Add(ex.ToUniversalTime());
            }
        }

        var timeOfDay = ev.Start.TimeOfDay;
        var startOffset = ev.Start.Offset;
        var startDate = DateOnly.FromDateTime(ev.Start.DateTime);
        var results = new List<CalendarEventRecord>();
        var emitted = 0;

        bool TryEmit(DateOnly date)
        {
            var occStart = ev.IsAllDay
                ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero)
                : new DateTimeOffset(date.ToDateTime(TimeOnly.FromTimeSpan(timeOfDay)), startOffset);

            if (occStart < ev.Start)
                return true;

            if (rule.HasUntil)
            {
                if (rule.UntilIsDateOnly && date > rule.UntilDate)
                    return false;
                if (!rule.UntilIsDateOnly && occStart.ToUniversalTime() > rule.UntilUtc)
                    return false;
            }

            if (rule.Count > 0 && emitted >= rule.Count)
                return false;

            emitted++;
            var excluded = ev.IsAllDay
                ? exDates.Contains(date)
                : exInstants.Contains(occStart.ToUniversalTime());
            if (excluded)
                return true;

            var occEnd = occStart + duration;
            if (occEnd >= rangeStart && occStart <= rangeEnd)
            {
                var occId = occStart == ev.Start
                    ? ev.Uid
                    : $"{ev.Uid}::{occStart.ToUniversalTime():yyyyMMdd'T'HHmmss'Z'}";
                results.Add(new CalendarEventRecord(
                    Id: occId,
                    CalendarId: ev.CalendarId,
                    Title: ev.Title,
                    Start: occStart,
                    End: occEnd,
                    AttendeeEmails: (ev.Attendees ?? []).Select(a => a.Email).ToList(),
                    IsAllDay: ev.IsAllDay,
                    Location: ev.Location,
                    Description: ev.Description,
                    RRule: ev.RRule));
            }

            return results.Count < maxOccurrences && occStart <= rangeEnd;
        }

        const int maxIterations = 2000;
        if (rule.Freq == "DAILY")
        {
            for (var i = 0; i < maxIterations; i++)
            {
                var d = startDate.AddDays(i * rule.Interval);
                if (!TryEmit(d))
                    break;
            }
        }
        else if (rule.Freq == "WEEKLY")
        {
            var weekDays = rule.ByDay.Count > 0
                ? rule.ByDay.Select(b => b.DayOfWeek).Distinct().ToList()
                : [startDate.DayOfWeek];
            var weekStart = StartOfWeek(startDate, rule.WeekStart);
            for (var w = 0; w < maxIterations; w++)
            {
                var curWeek = weekStart.AddDays(w * 7 * rule.Interval);
                var dates = new List<DateOnly>(7);
                for (var d = 0; d < 7; d++)
                {
                    var cand = curWeek.AddDays(d);
                    if (weekDays.Contains(cand.DayOfWeek))
                        dates.Add(cand);
                }
                dates.Sort();
                var keepGoing = true;
                foreach (var d in dates)
                {
                    if (!TryEmit(d))
                    {
                        keepGoing = false;
                        break;
                    }
                }
                if (!keepGoing || curWeek.ToDateTime(TimeOnly.MinValue) > rangeEnd.Date.AddDays(7))
                    break;
            }
        }
        else if (rule.Freq == "MONTHLY")
        {
            for (var m = 0; m < maxIterations; m++)
            {
                var baseMonth = new DateOnly(startDate.Year, startDate.Month, 1).AddMonths(m * rule.Interval);
                var candidates = new List<DateOnly>();
                if (rule.ByDay.Count > 0)
                {
                    candidates.AddRange(MatchByDayInMonth(baseMonth.Year, baseMonth.Month, rule.ByDay));
                }
                else if (rule.ByMonthDay.Count > 0)
                {
                    candidates.AddRange(MatchMonthDays(baseMonth.Year, baseMonth.Month, rule.ByMonthDay));
                }
                else
                {
                    var dim = DateTime.DaysInMonth(baseMonth.Year, baseMonth.Month);
                    if (startDate.Day <= dim)
                        candidates.Add(new DateOnly(baseMonth.Year, baseMonth.Month, startDate.Day));
                }
                candidates.Sort();
                var keepGoing = true;
                foreach (var d in candidates.Distinct())
                {
                    if (!TryEmit(d))
                    {
                        keepGoing = false;
                        break;
                    }
                }
                if (!keepGoing || baseMonth.ToDateTime(TimeOnly.MinValue) > rangeEnd.Date.AddMonths(1))
                    break;
            }
        }
        else if (rule.Freq == "YEARLY")
        {
            for (var y = 0; y < maxIterations; y++)
            {
                var year = startDate.Year + y * rule.Interval;
                if (year > 9999)
                    break;
                var months = rule.ByMonth.Count > 0 ? rule.ByMonth : [startDate.Month];
                var candidates = new List<DateOnly>();
                foreach (var month in months)
                {
                    if (rule.ByDay.Count > 0)
                        candidates.AddRange(MatchByDayInMonth(year, month, rule.ByDay));
                    else if (rule.ByMonthDay.Count > 0)
                        candidates.AddRange(MatchMonthDays(year, month, rule.ByMonthDay));
                    else
                    {
                        var dim = DateTime.DaysInMonth(year, month);
                        if (startDate.Day <= dim)
                            candidates.Add(new DateOnly(year, month, startDate.Day));
                    }
                }
                candidates.Sort();
                var keepGoing = true;
                foreach (var d in candidates.Distinct())
                {
                    if (!TryEmit(d))
                    {
                        keepGoing = false;
                        break;
                    }
                }
                if (!keepGoing || year > rangeEnd.Year + 1)
                    break;
            }
        }

        return results;
    }

    public static string BuildRsvpReply(
        IcalEventData invite,
        string attendeeEmail,
        string attendeeName,
        string partStat)
    {
        ArgumentNullException.ThrowIfNull(invite);
        ArgumentException.ThrowIfNullOrWhiteSpace(attendeeEmail);

        var normStat = partStat.Trim().ToUpperInvariant() switch
        {
            "ACCEPTED" or "ACCEPT" => "ACCEPTED",
            "DECLINED" or "DECLINE" => "DECLINED",
            "TENTATIVE" or "MAYBE" => "TENTATIVE",
            _ => throw new ArgumentException($"Unsupported RSVP status '{partStat}'.", nameof(partStat))
        };

        var reply = invite with
        {
            Method = "REPLY",
            Status = "CONFIRMED",
            Attendees = [new IcalAttendee(attendeeEmail.Trim(), attendeeName.Trim(), normStat, "REQ-PARTICIPANT", Rsvp: false)],
            RRule = null,
            ExDates = null
        };
        return SerializeEvent(reply);
    }

    public static bool TryParseIcalDateTime(
        string raw,
        string? tzId,
        bool forceDateOnly,
        out DateTimeOffset result,
        out bool isDateOnly)
    {
        result = default;
        isDateOnly = false;
        var s = raw.Trim();
        if (s.Length == 0)
            return false;

        if (forceDateOnly || (s.Length == 8 && s.All(char.IsAsciiDigit)))
        {
            if (DateTime.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                result = new DateTimeOffset(d, TimeSpan.Zero);
                isDateOnly = true;
                return true;
            }
            return false;
        }

        if (s.EndsWith('Z'))
        {
            if (DateTime.TryParseExact(s, ["yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmm'Z'"],
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc))
            {
                result = new DateTimeOffset(utc, TimeSpan.Zero);
                return true;
            }
        }

        if (DateTime.TryParseExact(s, ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            var tz = ResolveTimeZone(tzId);
            if (tz is not null)
            {
                result = new DateTimeOffset(local, tz.GetUtcOffset(local));
                return true;
            }
            result = new DateTimeOffset(local, TimeSpan.Zero);
            return true;
        }

        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out result);
    }

    private static TimeZoneInfo? ResolveTimeZone(string? tzId)
    {
        if (string.IsNullOrWhiteSpace(tzId))
            return null;
        var trimmed = tzId.Trim();
        if (trimmed.Equals("UTC", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("GMT", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Z", StringComparison.OrdinalIgnoreCase))
            return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(trimmed);
        }
        catch (TimeZoneNotFoundException)
        {
            return null;
        }
        catch (InvalidTimeZoneException)
        {
            return null;
        }
    }

    private static bool TryParseIsoDuration(string raw, out TimeSpan duration)
    {
        duration = default;
        var m = IsoDurationRegex().Match(raw.Trim());
        if (!m.Success)
            return false;
        var any = false;
        for (var g = 2; g <= 7; g++)
        {
            if (m.Groups[g].Success && m.Groups[g].Length > 0)
            {
                any = true;
                break;
            }
        }
        if (!any)
            return false;

        var sign = m.Groups[1].Value == "-" ? -1 : 1;
        long Parse(int idx) => m.Groups[idx].Success && long.TryParse(m.Groups[idx].Value, out var v) ? v : 0;
        var totalSecs = (Parse(2) * 7 + Parse(3)) * 86400 + Parse(4) * 3600 + Parse(5) * 60 + Parse(6);
        duration = TimeSpan.FromSeconds(sign * totalSecs);
        return true;
    }

    private static DateOnly StartOfWeek(DateOnly date, DayOfWeek weekStart)
    {
        var diff = (7 + (date.DayOfWeek - weekStart)) % 7;
        return date.AddDays(-diff);
    }

    private static IReadOnlyList<DateOnly> MatchByDayInMonth(int year, int month, IReadOnlyList<ByDayRule> specs)
    {
        var dim = DateTime.DaysInMonth(year, month);
        var result = new List<DateOnly>();
        foreach (var spec in specs)
        {
            var matching = new List<DateOnly>();
            for (var day = 1; day <= dim; day++)
            {
                var d = new DateOnly(year, month, day);
                if (d.DayOfWeek == spec.DayOfWeek)
                    matching.Add(d);
            }
            if (spec.Nth == 0)
                result.AddRange(matching);
            else if (spec.Nth > 0 && spec.Nth <= matching.Count)
                result.Add(matching[spec.Nth - 1]);
            else if (spec.Nth < 0)
            {
                var idx = matching.Count + spec.Nth;
                if (idx >= 0 && idx < matching.Count)
                    result.Add(matching[idx]);
            }
        }
        result.Sort();
        return result.Distinct().ToList();
    }

    private static IReadOnlyList<DateOnly> MatchMonthDays(int year, int month, IReadOnlyList<int> monthDays)
    {
        var dim = DateTime.DaysInMonth(year, month);
        var result = new List<DateOnly>();
        foreach (var md in monthDays)
        {
            var day = md > 0 ? md : dim + 1 + md;
            if (day >= 1 && day <= dim)
                result.Add(new DateOnly(year, month, day));
        }
        result.Sort();
        return result.Distinct().ToList();
    }

    private static ParsedRRule ParseRRule(string rruleStr, TimeSpan defaultOffset)
    {
        var clean = rruleStr.Trim();
        if (clean.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
            clean = clean[6..].Trim();

        var rule = new ParsedRRule();
        foreach (var part in clean.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = part[..eq].Trim().ToUpperInvariant();
            var val = part[(eq + 1)..].Trim();
            switch (key)
            {
                case "FREQ":
                    rule.Freq = val.ToUpperInvariant();
                    break;
                case "INTERVAL":
                    if (int.TryParse(val, out var iv))
                        rule.Interval = Math.Max(1, iv);
                    break;
                case "COUNT":
                    if (int.TryParse(val, out var cnt))
                        rule.Count = Math.Max(0, cnt);
                    break;
                case "WKST":
                    if (TryParseDayToken(val, out var ws))
                        rule.WeekStart = ws;
                    break;
                case "UNTIL":
                    if (TryParseIcalDateTime(val, null, false, out var untilDt, out var dateOnly))
                    {
                        rule.HasUntil = true;
                        rule.UntilIsDateOnly = dateOnly;
                        rule.UntilDate = DateOnly.FromDateTime(untilDt.Date);
                        rule.UntilUtc = untilDt.ToOffset(defaultOffset).ToUniversalTime();
                    }
                    break;
                case "BYDAY":
                    foreach (var tok in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        var m = ByDayRegex().Match(tok);
                        if (m.Success && TryParseDayToken(m.Groups[2].Value, out var dow))
                        {
                            var nth = m.Groups[1].Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
                            rule.ByDay.Add(new ByDayRule(nth, dow));
                        }
                    }
                    break;
                case "BYMONTH":
                    foreach (var tok in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (int.TryParse(tok, out var mo) && mo is >= 1 and <= 12)
                            rule.ByMonth.Add(mo);
                    }
                    rule.ByMonth.Sort();
                    break;
                case "BYMONTHDAY":
                    foreach (var tok in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (int.TryParse(tok, out var md) && md is not 0 and >= -31 and <= 31)
                            rule.ByMonthDay.Add(md);
                    }
                    break;
            }
        }

        rule.Valid = rule.Freq is "DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY";
        return rule;
    }

    private static bool TryParseDayToken(string token, out DayOfWeek dow)
    {
        switch (token.Trim().ToUpperInvariant())
        {
            case "MO": dow = DayOfWeek.Monday; return true;
            case "TU": dow = DayOfWeek.Tuesday; return true;
            case "WE": dow = DayOfWeek.Wednesday; return true;
            case "TH": dow = DayOfWeek.Thursday; return true;
            case "FR": dow = DayOfWeek.Friday; return true;
            case "SA": dow = DayOfWeek.Saturday; return true;
            case "SU": dow = DayOfWeek.Sunday; return true;
            default: dow = DayOfWeek.Monday; return false;
        }
    }

    private static void AppendLine(StringBuilder sb, string line)
    {
        sb.Append(FoldLine(line));
        sb.Append("\r\n");
    }

    private static string EscapeText(string s) =>
        s.Replace("\\", "\\\\")
         .Replace("\r\n", "\\n")
         .Replace("\r", "\\n")
         .Replace("\n", "\\n")
         .Replace(";", "\\;")
         .Replace(",", "\\,");

    private static string UnescapeText(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                var next = s[i + 1];
                if (next is 'n' or 'N') { sb.Append('\n'); i++; continue; }
                if (next is '\\' or ';' or ',') { sb.Append(next); i++; continue; }
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static string StripMailto(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
            ? trimmed[7..].Trim()
            : trimmed;
    }

    private static string QuoteParamIfNeeded(string s)
    {
        if (s.IndexOfAny([':', ';', ',', '"']) >= 0)
            return "\"" + s.Replace("^", "^^").Replace("\n", "^n").Replace("\"", "^'") + "\"";
        return s;
    }

    private static string UnquoteParam(string s)
    {
        var trimmed = s.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            trimmed = trimmed[1..^1];
        return trimmed.Replace("^^", "^").Replace("^n", "\n").Replace("^'", "\"");
    }

    private static ContentLine ParseContentLine(string line)
    {
        var inQuotes = false;
        var colon = -1;
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '"') inQuotes = !inQuotes;
            else if (line[i] == ':' && !inQuotes) { colon = i; break; }
        }
        if (colon <= 0)
            return default;

        var propPart = line[..colon];
        var value = line[(colon + 1)..];
        var segments = new List<string>();
        var cur = new StringBuilder();
        inQuotes = false;
        for (var i = 0; i < propPart.Length; i++)
        {
            var c = propPart[i];
            if (c == '"') { inQuotes = !inQuotes; cur.Append(c); }
            else if (c == ';' && !inQuotes) { segments.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        segments.Add(cur.ToString());
        if (segments.Count == 0 || string.IsNullOrWhiteSpace(segments[0]))
            return default;

        var name = segments[0].Trim().ToUpperInvariant();
        var prms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < segments.Count; i++)
        {
            var eq = segments[i].IndexOf('=');
            if (eq > 0)
                prms[segments[i][..eq].Trim().ToUpperInvariant()] = UnquoteParam(segments[i][(eq + 1)..]);
        }
        return new ContentLine(true, name, prms, value);
    }

    private readonly record struct ContentLine(bool Valid, string Name, Dictionary<string, string> Params, string Value);
    private readonly record struct ByDayRule(int Nth, DayOfWeek DayOfWeek);

    private sealed class ParsedRRule
    {
        public bool Valid { get; set; }
        public string Freq { get; set; } = string.Empty;
        public int Interval { get; set; } = 1;
        public int Count { get; set; }
        public bool HasUntil { get; set; }
        public bool UntilIsDateOnly { get; set; }
        public DateOnly UntilDate { get; set; }
        public DateTimeOffset UntilUtc { get; set; }
        public DayOfWeek WeekStart { get; set; } = DayOfWeek.Monday;
        public List<ByDayRule> ByDay { get; } = [];
        public List<int> ByMonth { get; } = [];
        public List<int> ByMonthDay { get; } = [];
    }

    [GeneratedRegex(@"^([+-])?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IsoDurationRegex();

    [GeneratedRegex(@"^([+-]?\d+)?(MO|TU|WE|TH|FR|SA|SU)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ByDayRegex();
}
