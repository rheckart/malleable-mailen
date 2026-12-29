using Mailien.Desktop;
using Mailien.Providers;
using Mailien.UI.Services;

namespace Mailien.Mobile;

public sealed partial class App : Application
{
    readonly WorkspaceStateService workspaceState;
    readonly IMailienUiDataAdapter dataAdapter;
    readonly LocalDesktopSettingsService settingsService;
    readonly SyncEngine syncEngine;
    int initialized;
    int syncInFlight;

    public App(
        WorkspaceStateService workspaceState,
        IMailienUiDataAdapter dataAdapter,
        LocalDesktopSettingsService settingsService,
        SyncEngine syncEngine)
    {
        this.workspaceState = workspaceState ?? throw new ArgumentNullException(nameof(workspaceState));
        this.dataAdapter = dataAdapter ?? throw new ArgumentNullException(nameof(dataAdapter));
        this.settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        this.syncEngine = syncEngine ?? throw new ArgumentNullException(nameof(syncEngine));

        InitializeComponent();
        this.workspaceState.SetBreakpoint("mobile");
        this.syncEngine.DataChanged += (_, _) => this.workspaceState.RaiseDataChanged();
        _ = InitializeRuntimeAsync();
    }

    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new MainPage());

    protected override void OnResume()
    {
        base.OnResume();
        if (Volatile.Read(ref initialized) == 1)
            _ = RunBackgroundSyncAsync();
    }

    async Task InitializeRuntimeAsync()
    {
        try
        {
            if (this.dataAdapter is LocalCoreUiDataAdapter localAdapter)
                await localAdapter.EnsureInitializedAsync().ConfigureAwait(false);

            await this.workspaceState.LoadPersistedRevisionsAsync().ConfigureAwait(false);
            await this.settingsService.LoadAndApplySavedAiConfigAsync().ConfigureAwait(false);
            this.workspaceState.SetBreakpoint("mobile");
            this.workspaceState.RaiseDataChanged();
            _ = Interlocked.Exchange(ref initialized, 1);

            await RunBackgroundSyncAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.workspaceState.Notify($"Startup warning: {ex.Message}");
        }
    }

    async Task RunBackgroundSyncAsync()
    {
        if (Interlocked.CompareExchange(ref syncInFlight, 1, 0) != 0)
            return;

        try
        {
            var accounts = await this.settingsService.GetAccountsAsync().ConfigureAwait(false);
            var cloudStatus = await this.settingsService.GetCloudSyncStatusAsync().ConfigureAwait(false);
            if (accounts.Any(a => a.Enabled) || cloudStatus.Configured)
            {
                _ = await this.settingsService.SyncAllAccountsDetailedAsync().ConfigureAwait(false);
                this.workspaceState.RaiseDataChanged();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"[Mailien.Mobile] Background sync failed: {ex.Message}");
        }
        finally
        {
            _ = Interlocked.Exchange(ref syncInFlight, 0);
        }
    }
}
