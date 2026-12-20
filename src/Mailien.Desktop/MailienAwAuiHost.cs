using System;
using System.Threading.Tasks;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.AI;
using Mailien.Providers;
using Mailien.UI.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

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
    public ToastStore Toasts { get; } = new();

    public event Action<UiThreadSummary>? LabelPromptRequested;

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
    }

    public void RequestLabelPrompt(UiThreadSummary thread) => LabelPromptRequested?.Invoke(thread);

    public void ShowToast(string title, string? description = null, ToastVariant variant = ToastVariant.Info)
    {
        Toasts.Show(new ToastOptions
        {
            Title = title,
            Description = description,
            Variant = variant,
            Duration = 3200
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
