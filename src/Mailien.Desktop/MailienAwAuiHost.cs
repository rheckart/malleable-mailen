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

public sealed class MailienAwAuiHost
{
    public IServiceProvider Services { get; }
    public WorkspaceStateService State { get; }
    public KeymapService Keymaps { get; }
    public IMailienUiDataAdapter Data { get; }
    public ISettingsService Settings { get; }
    public SyncEngine? SyncEngine { get; }
    public ConfigurableChatClient? ConfigurableAi { get; }
    public IChatClient? ChatClient { get; }
    public OmarchyThemeWatcher? ThemeWatcher { get; }
    public LinuxDesktopBridge? DesktopBridge { get; }
    public DesktopLaunchOptions Options { get; }
    public EmailImageLoader ImageLoader { get; }
    public StarlingEmailRenderer StarlingRenderer { get; }
    public ToastStore Toasts { get; } = new();
    private int _startupSyncClaimed;

    public event Action<UiThreadSummary>? LabelPromptRequested;

    public bool TryClaimStartupSync() =>
        System.Threading.Interlocked.Exchange(ref _startupSyncClaimed, 1) == 0;

    public MailienAwAuiHost(IServiceProvider services, DesktopLaunchOptions options)
    {
        Services = services ?? throw new ArgumentNullException(nameof(services));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        State = services.GetRequiredService<WorkspaceStateService>();
        Keymaps = services.GetRequiredService<KeymapService>();
        Data = services.GetRequiredService<IMailienUiDataAdapter>();
        Settings = services.GetRequiredService<ISettingsService>();
        SyncEngine = services.GetService<SyncEngine>();
        ConfigurableAi = services.GetService<ConfigurableChatClient>();
        ChatClient = services.GetService<IChatClient>();
        ThemeWatcher = services.GetService<OmarchyThemeWatcher>();
        DesktopBridge = services.GetService<LinuxDesktopBridge>();
        ImageLoader = services.GetService<EmailImageLoader>() ?? new EmailImageLoader();
        StarlingRenderer = services.GetService<StarlingEmailRenderer>() ?? new StarlingEmailRenderer(services.GetService<StarlingEngine>());
    }

    public void RequestLabelPrompt(UiThreadSummary thread) => LabelPromptRequested?.Invoke(thread);

    public void ShowToast(
        string title,
        string? description = null,
        ToastVariant variant = ToastVariant.Info,
        string? actionLabel = null,
        Action? onAction = null,
        int durationMs = 3200,
        Node? content = null,
        bool closeButton = false)
    {
        Toasts.Show(new ToastOptions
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
    }

    public void ShowErrorToastWithLogsAction(string title, string? description = null)
    {
        var id = $"err-{Guid.NewGuid():N}";
        void OpenLogs()
        {
            Toasts.Dismiss(id);
            State.OpenSettings("logs");
        }

        var children = new List<Node> { new AwAUI.UI.Text(title) { Class = "mln-aw-toast-title" } };
        if (!string.IsNullOrWhiteSpace(description))
            children.Add(new AwAUI.UI.Text(description) { Class = "mln-aw-toast-desc" });
        children.Add(new AwAUI.UI.Text("Click to open Settings → Logs") { Class = "mln-aw-toast-hint" });

        var clickable = new Div
        {
            Class = "mln-aw-toast-click",
            OnClick = _ => OpenLogs(),
            Children = new NodeList(children)
        };

        Toasts.Show(new ToastOptions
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
