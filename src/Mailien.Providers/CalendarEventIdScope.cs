namespace Mailien.Providers;

public static class CalendarEventIdScope
{
    public const string Separator = "::ev::";

    public static string Scope(string calendarId, string remoteEventId)
    {
        if (string.IsNullOrWhiteSpace(calendarId) || string.IsNullOrWhiteSpace(remoteEventId))
            return remoteEventId;

        var prefix = calendarId + Separator;
        if (remoteEventId.StartsWith(prefix, StringComparison.Ordinal))
            return remoteEventId;

        return prefix + remoteEventId;
    }

    public static string ExtractRemoteId(string calendarId, string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId))
            return eventId;

        if (!string.IsNullOrWhiteSpace(calendarId))
        {
            var prefix = calendarId + Separator;
            if (eventId.StartsWith(prefix, StringComparison.Ordinal))
                return eventId[prefix.Length..];
        }

        var idx = eventId.LastIndexOf(Separator, StringComparison.Ordinal);
        if (idx >= 0)
            return eventId[(idx + Separator.Length)..];

        return eventId;
    }
}
