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
        if (options.Background)
            return RunBackgroundModeAsync(options).GetAwaiter().GetResult();

        var services = new ServiceCollection();
        _ = services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        _ = services.AddStarlingEngine();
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
            string[] awArgs = DesktopLaunchOptions.FilterOutMailienFlags(args);
            using var bgCts = new CancellationTokenSource();

            if (!options.Demo && syncEngine is not null)
            {
                var bgSettings = settingsService;
                var bgState = workspaceState;
                var bgToken = bgCts.Token;
                _ = Task.Run(async () =>
                {
                    // Initial startup sync runs inside MailienShell.OnMount so the UI shows live
                    // "Syncing..." progress and refreshes immediately; this loop handles hourly ticks.
                    using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
                    while (!bgToken.IsCancellationRequested)
                    {
                        try
                        {
                            if (!await timer.WaitForNextTickAsync(bgToken).ConfigureAwait(false))
                                break;
                            _ = await bgSettings.SyncAllAccountsDetailedAsync(bgToken).ConfigureAwait(false);
                            bgState.RaiseDataChanged();
                        }
                        catch (OperationCanceledException) when (bgToken.IsCancellationRequested)
                        {
                            break;
                        }
                        catch
                        {
                            // Continue periodic background sync + rules even if one tick fails.
                        }
                    }
                }, bgToken);
            }

            _ = DesktopCoreServices.EnsureLinuxDisplayEnvironment();

            try
            {
                return AwAppBuilder.Create()
                    .UseAppId("mailien")
                    .UseDevToolsPanel()
                    .RunApplication(new MailienAwAuiApp(host), awArgs);
            }
            catch (PlatformNotSupportedException ex)
            {
                Console.Error.WriteLine($"Unable to initialize desktop display: {ex.Message}");
                Console.Error.WriteLine("Set WAYLAND_DISPLAY (e.g. wayland-1) or DISPLAY (e.g. :0), or run with --mcp / --background for headless mode.");
                return 1;
            }
            finally
            {
                bgCts.Cancel();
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

    static async Task<int> RunBackgroundModeAsync(DesktopLaunchOptions options)
    {
        var services = new ServiceCollection();
        _ = services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        DesktopCoreServices.RegisterCoreServices(services, options);

        await using var provider = services.BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var dataAdapter = provider.GetRequiredService<IMailienUiDataAdapter>();
        if (dataAdapter is LocalCoreUiDataAdapter localAdapter)
            await localAdapter.EnsureInitializedAsync(cts.Token).ConfigureAwait(false);

        var workspaceState = provider.GetRequiredService<WorkspaceStateService>();
        await workspaceState.LoadPersistedRevisionsAsync(cts.Token).ConfigureAwait(false);

        var settingsService = provider.GetRequiredService<LocalDesktopSettingsService>();
        await settingsService.LoadAndApplySavedAiConfigAsync(cts.Token).ConfigureAwait(false);

        Console.WriteLine("Mailien background sync & rule runner started (hourly interval). Press Ctrl+C to stop.");
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (!cts.Token.IsCancellationRequested)
        {
            try
            {
                var summary = await settingsService.SyncAllAccountsDetailedAsync(cts.Token).ConfigureAwait(false);
                Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {summary.Summary}");
            }
            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Background sync error: {ex.Message}");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException) when (cts.Token.IsCancellationRequested)
            {
                break;
            }
        }

        return 0;
    }

    static async Task<int> RunMcpModeAsync(DesktopLaunchOptions options)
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
