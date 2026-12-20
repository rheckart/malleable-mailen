using Mailien.Scripting;

namespace Mailien.UI.Services;

public interface IMailienUiDataAdapter
{
    Task<IReadOnlyList<UiScopeItem>> GetScopesAsync(CancellationToken ct = default);
    Task<IReadOnlyList<UiThreadSummary>> QueryThreadsAsync(string query, string? sort = null, CancellationToken ct = default);
    Task<IReadOnlyList<UiMessageView>> GetThreadMessagesAsync(string threadId, bool allowRemoteImages = false, CancellationToken ct = default);
    Task<IReadOnlyList<UiLensCardView>> GetLensCardsAsync(string? threadId = null, IReadOnlyList<string>? namespaces = null, int limit = 20, CancellationToken ct = default);
    Task<IReadOnlyList<UiCalendarEventView>> GetCalendarEventsAsync(string mode = "month", CancellationToken ct = default);
    Task<IReadOnlyList<UiContactView>> GetContactsAsync(string? query = null, string? group = null, CancellationToken ct = default);
    Task<UiDossierView?> GetDossierAsync(string? senderEmail, CancellationToken ct = default);
    Task<IReadOnlyList<UiAnnotationRow>> QueryAnnotationsAsync(string @namespace, string? query = null, string? sortBy = null, CancellationToken ct = default);
    Task<IReadOnlyList<UiScamAlertView>> GetScamAlertsAsync(int minScore = 25, bool includeTrusted = false, CancellationToken ct = default);
    Task ApplyThreadActionAsync(string threadId, string action, string? value = null, CancellationToken ct = default);
    Task AllowRemoteImagesForSenderAsync(string senderEmail, CancellationToken ct = default);
    Task SetScamVerdictAsync(string messageId, string verdict, CancellationToken ct = default);
    Task SendMessageAsync(UiComposeDraft draft, CancellationToken ct = default);
    Task SaveContactAsync(UiContactView contact, CancellationToken ct = default);
    Task SaveCalendarEventAsync(UiCalendarEventView calendarEvent, CancellationToken ct = default);
    Task<IReadOnlyList<SimulationEmail>> GetSimulationSampleAsync(CancellationToken ct = default);
    Task<UiMailboxActionResult> ExecuteLensCardActionAsync(UiLensCardView card, string action, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken ct = default);
}
