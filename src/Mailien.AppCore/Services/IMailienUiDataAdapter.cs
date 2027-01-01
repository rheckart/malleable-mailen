using Mailien.Scripting;

namespace Mailien.UI.Services;

public interface IMailienUiDataAdapter
{
    Task<IReadOnlyList<UiScopeItem>> GetScopesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<UiThreadSummary>> QueryThreadsAsync(string query, string? sort = null, CancellationToken ct = default);
    Task<IReadOnlyList<UiMessageView>> GetThreadMessagesAsync(string threadId, bool allowRemoteImages = false, CancellationToken ct = default);
    Task<IReadOnlyList<UiLensCardView>> GetLensCardsAsync(string? threadId = null, IReadOnlyList<string>? namespaces = null, int limit = 20, CancellationToken ct = default);
    Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsAsync(string mode = "month", CancellationToken ct = default);
    Task<IReadOnlyList<UiCalendarInfo>> GetCalendarsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UiCalendarInfo>>([]);
    Task SetCalendarVisibleAsync(string calendarId, bool isVisible, CancellationToken ct = default) =>
        Task.CompletedTask;
    Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsInRangeAsync(
        DateTimeOffset start,
        DateTimeOffset end,
        bool includeHiddenCalendars = false,
        bool deduplicate = false,
        CancellationToken ct = default) =>
        GetCalendarEventsAsync("month", ct);
    Task DeleteCalendarEventAsync(string eventId, CancellationToken ct = default) =>
        Task.CompletedTask;
    Task<bool> GetCalendarDeduplicateAsync(CancellationToken ct = default) =>
        Task.FromResult(false);
    Task SetCalendarDeduplicateAsync(bool enabled, CancellationToken ct = default) =>
        Task.CompletedTask;
    Task<IReadOnlyList<UiContactView>> GetContactsAsync(string? query = null, string? group = null, CancellationToken ct = default);
    Task<UiDossierView?> GetDossierAsync(string? senderEmail, CancellationToken ct = default);
    Task<IReadOnlyList<UiAnnotationRow>> QueryAnnotationsAsync(string @namespace, string? query = null, string? sortBy = null, CancellationToken ct = default);
    Task<IReadOnlyList<UiScamAlertView>> GetScamAlertsAsync(int minScore = 25, bool includeTrusted = false, CancellationToken ct = default);
    Task ApplyThreadActionAsync(string threadId, string action, string? value = null, CancellationToken ct = default);
    async Task ApplyThreadsActionAsync(IReadOnlyList<string> threadIds, string action, string? value = null, CancellationToken ct = default)
    {
        if (threadIds is null || threadIds.Count == 0)
            return;

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string threadId in threadIds)
        {
            if (!string.IsNullOrWhiteSpace(threadId) && seen.Add(threadId))
                await ApplyThreadActionAsync(threadId, action, value, ct).ConfigureAwait(false);
        }
    }
    Task AllowRemoteImagesForSenderAsync(string senderEmail, CancellationToken ct = default);
    Task SetScamVerdictAsync(string messageId, string verdict, CancellationToken ct = default);
    Task SendMessageAsync(UiComposeDraft draft, CancellationToken ct = default);
    Task<IReadOnlyList<UiSendIdentity>> GetSendIdentitiesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UiSendIdentity>>([]);
    Task<IReadOnlyList<UiDraftSummary>> GetDraftsAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<UiDraftSummary>>([]);
    Task<UiComposeDraft?> GetDraftAsync(string draftId, CancellationToken ct = default) =>
        Task.FromResult<UiComposeDraft?>(null);
    Task<string> SaveDraftAsync(UiComposeDraft draft, CancellationToken ct = default) =>
        Task.FromResult(draft.DraftId ?? $"draft-{Guid.NewGuid():N}");
    Task DeleteDraftAsync(string draftId, CancellationToken ct = default) =>
        Task.CompletedTask;
    Task SaveContactAsync(UiContactView contact, CancellationToken ct = default);
    Task SaveCalendarEventAsync(UiCalendarEventView calendarEvent, CancellationToken ct = default);
    Task<IReadOnlyList<SimulationEmail>> GetSimulationSampleAsync(CancellationToken ct = default);
    Task<UiMailboxActionResult> ExecuteLensCardActionAsync(UiLensCardView card, string action, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken ct = default);
}
