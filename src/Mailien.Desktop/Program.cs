using System;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Desktop;
using Mailien.Providers;
using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Starling.Engine;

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
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddStarlingEngine();
        DesktopCoreServices.RegisterCoreServices(services, options);

        var provider = services.BuildServiceProvider();
        EventHandler<SyncEngineEventArgs>? onSyncEvent = null;
        SyncEngine? syncEngine = null;
        try
        {
            var dataAdapter = provider.GetRequiredService<IMailienUiDataAdapter>();
            if (dataAdapter is LocalCoreUiDataAdapter localAdapter)
                localAdapter.EnsureInitializedAsync().GetAwaiter().GetResult();

            var workspaceState = provider.GetRequiredService<WorkspaceStateService>();
            workspaceState.LoadPersistedRevisionsAsync().GetAwaiter().GetResult();

            var settingsService = provider.GetRequiredService<LocalDesktopSettingsService>();
            settingsService.LoadAndApplySavedAiConfigAsync().GetAwaiter().GetResult();

            var themeWatcher = provider.GetRequiredService<OmarchyThemeWatcher>();
            themeWatcher.AttachToWorkspace(workspaceState);

            syncEngine = provider.GetService<SyncEngine>();
            if (syncEngine is not null)
            {
                onSyncEvent = (_, _) => workspaceState.RaiseDataChanged();
                syncEngine.DataChanged += onSyncEvent;
                syncEngine.SyncCompleted += onSyncEvent;
            }

            var desktopBridge = provider.GetRequiredService<LinuxDesktopBridge>();
            _ = desktopBridge.TryConnectAsync();

            var host = new MailienAwAuiHost(provider, options);
            var awArgs = DesktopLaunchOptions.FilterOutMailienFlags(args);

            if (!options.Demo && syncEngine is not null)
            {
                var bgSyncEngine = syncEngine;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await bgSyncEngine.SyncAllAccountsAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Per-account failures are recorded and surfaced by SyncEngine.
                    }
                });
            }

            DesktopCoreServices.EnsureLinuxDisplayEnvironment();

            try
            {
                return AwAppBuilder.Create()
                    .UseDevToolsPanel()
                    .RunApplication(new MailienAwAuiApp(host), awArgs);
            }
            catch (PlatformNotSupportedException ex)
            {
                Console.Error.WriteLine($"Unable to initialize desktop display: {ex.Message}");
                Console.Error.WriteLine("Set WAYLAND_DISPLAY (e.g. wayland-1) or DISPLAY (e.g. :0), or run with --mcp for headless stdio mode.");
                return 1;
            }
        }
        finally
        {
            if (syncEngine is not null && onSyncEvent is not null)
            {
                syncEngine.DataChanged -= onSyncEvent;
                syncEngine.SyncCompleted -= onSyncEvent;
            }
            provider.DisposeAsync().AsTask().GetAwaiter().GetResult();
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
