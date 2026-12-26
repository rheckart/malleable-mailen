namespace Mailien.Providers;

public static class CalendarEventIdScope
{
    public const string Separator = "::ev::";

    public static string Scope(string calendarId, string remoteEventId)
    {
        if (string.IsNullOrWhiteSpace(calendarId) || string.IsNullOrWhiteSpace(remoteEventId))
            return remoteEventId;

        string prefix = calendarId + Separator;
        return remoteEventId.StartsWith(prefix, StringComparison.Ordinal) ? remoteEventId : prefix + remoteEventId;
    }

    public static string ExtractRemoteId(string calendarId, string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return eventId;

        if (!string.IsNullOrWhiteSpace(calendarId))
        {
            string prefix = calendarId + Separator;
            if (eventId.StartsWith(prefix, StringComparison.Ordinal))
                return eventId[prefix.Length..];
        }

        int idx = eventId.LastIndexOf(Separator, StringComparison.Ordinal);
        return idx >= 0 ? eventId[(idx + Separator.Length)..] : eventId;
    }
}
