using System;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Desktop;
using Mailien.Providers;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Mailien.Desktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var options = DesktopLaunchOptions.ParseArgs(args);
        if (options.Mcp)
            return RunMcpModeAsync(options).GetAwaiter().GetResult();

        var services = new ServiceCollection();
        DesktopCoreServices.RegisterCoreServices(services, options);

        using var provider = services.BuildServiceProvider();
        var dataAdapter = provider.GetRequiredService<IMailienUiDataAdapter>();
        if (dataAdapter is LocalCoreUiDataAdapter localAdapter)
            localAdapter.EnsureInitializedAsync().GetAwaiter().GetResult();

        var workspaceState = provider.GetRequiredService<WorkspaceStateService>();
        workspaceState.LoadPersistedRevisionsAsync().GetAwaiter().GetResult();

        var settingsService = provider.GetRequiredService<LocalDesktopSettingsService>();
        settingsService.LoadAndApplySavedAiConfigAsync().GetAwaiter().GetResult();

        var themeWatcher = provider.GetRequiredService<OmarchyThemeWatcher>();
        themeWatcher.AttachToWorkspace(workspaceState);

        var syncEngine = provider.GetService<SyncEngine>();
        EventHandler<SyncEngineEventArgs>? onSyncEvent = null;
        if (syncEngine is not null)
        {
            onSyncEvent = (_, _) => workspaceState.RaiseDataChanged();
            syncEngine.DataChanged += onSyncEvent;
            syncEngine.SyncCompleted += onSyncEvent;
        }

        try
        {
            var desktopBridge = provider.GetRequiredService<LinuxDesktopBridge>();
            _ = desktopBridge.TryConnectAsync();

            var host = new MailienAwAuiHost(provider, options);
            var awArgs = DesktopLaunchOptions.FilterOutMailienFlags(args);

            if (!options.Demo && syncEngine is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await syncEngine.SyncAllAccountsAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Per-account failures are recorded and surfaced by SyncEngine.
                    }
                });
            }

            return AwAppBuilder.Create()
                .UseDevToolsPanel()
                .RunApplication(new MailienAwAuiApp(host), awArgs);
        }
        finally
        {
            if (syncEngine is not null && onSyncEvent is not null)
            {
                syncEngine.DataChanged -= onSyncEvent;
                syncEngine.SyncCompleted -= onSyncEvent;
            }
        }
    }

    private static async Task<int> RunMcpModeAsync(DesktopLaunchOptions options)
    {
        var services = new ServiceCollection();
        DesktopCoreServices.RegisterCoreServices(services, options);

        await using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var runner = provider.GetRequiredService<IMcpStdioRunner>();
        return await runner.RunAsync(Console.In, Console.Out, cts.Token);
    }
}
