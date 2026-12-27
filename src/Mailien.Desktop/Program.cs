using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Desktop;
using Mailien.Domain.Contracts;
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
        DesktopNotificationCoordinator? notificationCoordinator = null;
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

            notificationCoordinator = provider.GetRequiredService<DesktopNotificationCoordinator>();
            if (!options.Demo)
                notificationCoordinator.Attach();

            var host = new MailienAwAuiHost(provider, options);
            bool forceGpu = args.Any(arg => string.Equals(arg, "--gpu", StringComparison.OrdinalIgnoreCase));
            string[] awArgs = DesktopLaunchOptions.FilterOutMailienFlags(args);
            bool useSoftwareRenderer = !forceGpu
                && (awArgs.Any(arg => string.Equals(arg, "--software", StringComparison.OrdinalIgnoreCase))
                    || DesktopCoreServices.ShouldPreferSoftwareRendererOnLinux());
            if (useSoftwareRenderer && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AWAUI_RENDERER")))
                Environment.SetEnvironmentVariable("AWAUI_RENDERER", "software");
            using var bgCts = new CancellationTokenSource();
            Task? bgLoopTask = null;

            if (!options.Demo && syncEngine is not null)
            {
                var bgStore = provider.GetRequiredService<ILocalStore>();
                var bgJmap = provider.GetService<FastmailJmapProvider>();
                bgLoopTask = RunBackgroundSyncAndPushLoopAsync(
                    bgStore,
                    settingsService,
                    bgJmap,
                    workspaceState,
                    onSummary: null,
                    bgCts.Token);
            }

            _ = DesktopCoreServices.EnsureLinuxDisplayEnvironment();

            try
            {
                var appBuilder = AwAppBuilder.Create()
                    .UseAppId("mailien")
                    .ConfigureFonts(LinuxFontConfiguration.Configure)
                    .UseDevToolsPanel();
                if (useSoftwareRenderer)
                    appBuilder = appBuilder.UseSoftwareRenderer();
                return appBuilder.RunApplication(new MailienAwAuiApp(host), awArgs);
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
                if (bgLoopTask is not null)
                {
                    try
                    {
                        _ = bgLoopTask.Wait(TimeSpan.FromSeconds(2));
                    }
                    catch
                    {
                        // Shutdown path: ignore background cancellation/timeout exceptions.
                    }
                }
            }
        }
        finally
        {
            notificationCoordinator?.Detach();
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

        var desktopBridge = provider.GetRequiredService<LinuxDesktopBridge>();
        _ = await desktopBridge.TryConnectAsync(cts.Token).ConfigureAwait(false);

        var notificationCoordinator = provider.GetRequiredService<DesktopNotificationCoordinator>();
        if (!options.Demo)
            notificationCoordinator.Attach();

        try
        {
            var store = provider.GetRequiredService<ILocalStore>();
            var jmap = provider.GetService<FastmailJmapProvider>();
            Console.WriteLine("Mailien background sync & push runner started (30s mail poll + JMAP SSE push). Press Ctrl+C to stop.");
            await RunBackgroundSyncAndPushLoopAsync(
                store,
                settingsService,
                jmap,
                workspaceState,
                msg => Console.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] {msg}"),
                cts.Token).ConfigureAwait(false);
        }
        finally
        {
            notificationCoordinator.Detach();
        }

        return 0;
    }

    static async Task RunBackgroundSyncAndPushLoopAsync(
        ILocalStore store,
        LocalDesktopSettingsService settingsService,
        FastmailJmapProvider? jmapProvider,
        WorkspaceStateService workspaceState,
        Action<string>? onSummary,
        CancellationToken ct)
    {
        const int fullSyncEveryTicks = 30; // 30 * 30s = 15 minutes
        var activeWatchers = new Dictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        int tickCount = 0;

        async Task EnsureJmapWatchersAsync()
        {
            if (jmapProvider is null)
                return;

            IReadOnlyList<Mailien.Domain.AccountRecord> accounts;
            try
            {
                accounts = await store.GetAccountsAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return;
            }

            var eligibleIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var account in accounts)
            {
                if (!account.Enabled)
                    continue;
                string canonical = AccountSecretKeys.CanonicalizeMailProvider(account.Provider);
                if (canonical != AccountSecretKeys.FastmailJmap && !AccountSecretKeys.IsFastmailAccount(account))
                    continue;

                _ = eligibleIds.Add(account.Id);
                if (activeWatchers.ContainsKey(account.Id))
                    continue;

                var watcherCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                activeWatchers[account.Id] = watcherCts;
                var capturedAccount = account;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await jmapProvider.WatchStateChangesAsync(
                            capturedAccount,
                            async token =>
                            {
                                try
                                {
                                    string summary = await settingsService.SyncAccountMailOnlyAsync(capturedAccount.Id, token).ConfigureAwait(false);
                                    onSummary?.Invoke($"[SSE] {capturedAccount.Email}: {summary}");
                                    workspaceState.RaiseDataChanged();
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    Console.Error.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] SSE sync error for {capturedAccount.Email}: {ex.Message}");
                                }
                            },
                            watcherCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (watcherCts.IsCancellationRequested)
                    {
                    }
                }, watcherCts.Token);
            }

            foreach (string staleId in activeWatchers.Keys.Where(id => !eligibleIds.Contains(id)).ToList())
            {
                activeWatchers[staleId].Cancel();
                activeWatchers[staleId].Dispose();
                _ = activeWatchers.Remove(staleId);
            }
        }

        try
        {
            await EnsureJmapWatchersAsync().ConfigureAwait(false);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                        break;

                    tickCount++;
                    await EnsureJmapWatchersAsync().ConfigureAwait(false);

                    if (tickCount % fullSyncEveryTicks == 0)
                    {
                        var summary = await settingsService.SyncAllAccountsDetailedAsync(ct).ConfigureAwait(false);
                        onSummary?.Invoke(summary.Summary);
                        workspaceState.RaiseDataChanged();
                    }
                    else
                    {
                        var (_, newMessageCount) = await settingsService.PollAccountsMailAsync(ct).ConfigureAwait(false);
                        if (newMessageCount > 0)
                        {
                            onSummary?.Invoke($"Detected {newMessageCount} new message(s).");
                            workspaceState.RaiseDataChanged();
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[{DateTimeOffset.Now:HH:mm:ss}] Background sync error: {ex.Message}");
                }
            }
        }
        finally
        {
            foreach (var watcherCts in activeWatchers.Values)
            {
                watcherCts.Cancel();
                watcherCts.Dispose();
            }
            activeWatchers.Clear();
        }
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
