using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Desktop.Components;
using Mailien.Providers;
using Mailien.UI.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Starling.Engine;

namespace Mailien.Desktop;

public sealed class MailienAwAuiHost(IServiceProvider services, DesktopLaunchOptions options)
{
    public IServiceProvider Services { get; } = services ?? throw new ArgumentNullException(nameof(services));
    public WorkspaceStateService State { get; } = services.GetRequiredService<WorkspaceStateService>();
    public KeymapService Keymaps { get; } = services.GetRequiredService<KeymapService>();
    public IMailienUiDataAdapter Data { get; } = services.GetRequiredService<IMailienUiDataAdapter>();
    public ISettingsService Settings { get; } = services.GetRequiredService<ISettingsService>();
    public SyncEngine? SyncEngine { get; } = services.GetService<SyncEngine>();
    public ConfigurableChatClient? ConfigurableAi { get; } = services.GetService<ConfigurableChatClient>();
    public IChatClient? ChatClient { get; } = services.GetService<IChatClient>();
    public OmarchyThemeWatcher? ThemeWatcher { get; } = services.GetService<OmarchyThemeWatcher>();
    public LinuxDesktopBridge? DesktopBridge { get; } = services.GetService<LinuxDesktopBridge>();
    public DesktopNotificationCoordinator? Notifications { get; } = services.GetService<DesktopNotificationCoordinator>();
    public DesktopLaunchOptions Options { get; } = options ?? throw new ArgumentNullException(nameof(options));
    public EmailImageLoader ImageLoader { get; } = services.GetService<EmailImageLoader>() ?? new EmailImageLoader();
    public StarlingEmailRenderer StarlingRenderer { get; } = services.GetService<StarlingEmailRenderer>() ?? new StarlingEmailRenderer(services.GetService<StarlingEngine>());
    public ToastStore Toasts { get; } = new();
    int startupSyncClaimed;

    public event Action<UiThreadSummary>? LabelPromptRequested;

    public bool TryClaimStartupSync() =>
        System.Threading.Interlocked.Exchange(ref startupSyncClaimed, 1) == 0;

    public void RequestLabelPrompt(UiThreadSummary thread) => LabelPromptRequested?.Invoke(thread);

    public void ShowToast(
        string title,
        string? description = null,
        ToastVariant variant = ToastVariant.Info,
        string? actionLabel = null,
        Action? onAction = null,
        int durationMs = 3200,
        Node? content = null,
        bool closeButton = false) => _ = Toasts.Show(new ToastOptions
        {
            Title = title,
            Description = description,
            Variant = variant,
            ActionLabel = actionLabel,
            OnAction = onAction,
            Duration = durationMs,
            Content = content,
            CloseButton = closeButton
        });

    public void ShowErrorToastWithLogsAction(string title, string? description = null)
    {
        string id = $"err-{Guid.NewGuid():N}";
        void OpenLogs()
        {
            _ = Toasts.Dismiss(id);
            State.OpenSettings("logs");
        }

        var children = new List<Node> { new Text(title) { Class = "mln-aw-toast-title" } };
        if (!string.IsNullOrWhiteSpace(description))
            children.Add(new Text(description) { Class = "mln-aw-toast-desc" });
        children.Add(new Text("Click to open Settings → Logs") { Class = "mln-aw-toast-hint" });

        var clickable = new Div
        {
            Class = "mln-aw-toast-click",
            OnClick = _ => OpenLogs(),
            Children = [.. children]
        };

        _ = Toasts.Show(new ToastOptions
        {
            Id = id,
            Title = title,
            Description = description,
            Content = clickable,
            ActionLabel = "View Logs",
            OnAction = OpenLogs,
            Variant = ToastVariant.Error,
            CloseButton = true,
            Duration = 9000
        });
    }

    public static void PostToUi(UIRoot? root, Action action)
    {
        var dispatcher = root?.Host?.Dispatcher ?? Reactive.DefaultDispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    public async Task RunUiAsync(UIRoot? root, Func<Task> work, Action onComplete)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            PostToUi(root, () => ShowToast("Action failed", ex.Message, ToastVariant.Error));
        }
        finally
        {
            PostToUi(root, onComplete);
        }
    }
}
