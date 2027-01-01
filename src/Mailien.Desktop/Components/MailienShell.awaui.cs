using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.UI.Services;

namespace Mailien.Desktop.Components;

public partial class MailienShell : Component
{
    MailienAwAuiHost? host;
    IReadOnlyList<UiThreadSummary>? labelThreads;
    Element? lastPointerTarget;
    string? lastThemeSignature;
    bool syncing;
    int syncErrorCount;
    string? firstSyncError;
    bool errorStripDismissed;
    bool notifiedInitialSyncErrors;

    string SyncButtonLabel =>
        syncing
            ? "Syncing..."
            : syncErrorCount > 0
                ? $"Sync ({syncErrorCount}!)"
                : "Sync";

    string ErrorStripMessage =>
        string.IsNullOrWhiteSpace(firstSyncError)
            ? $"{syncErrorCount} account(s) failed to sync."
            : $"{syncErrorCount} account(s) failed to sync — {firstSyncError}";

    protected MailienAwAuiHost Host => host ?? Use<MailienAwAuiHost>();

    protected override void OnMount()
    {
        host = Use<MailienAwAuiHost>();
        host.State.Changed += OnStateChanged;
        host.State.DataChanged += OnDataChanged;
        host.LabelPromptRequested += OnLabelPromptRequested;
        host.DesktopBridge?.MailtoRequested += OnMailtoRequested;
        if (host.Notifications is { } notifications)
        {
            notifications.OtpCodeCopiedFromNotification += OnOtpCodeCopiedFromNotification;
            notifications.OtpCopiedAndTrashedFromNotification += OnOtpCopiedAndTrashedFromNotification;
            notifications.OpenThreadFromNotification += OnOpenThreadFromNotification;
        }
        DesktopScrollHelper.ConfigurePipeline(Root);
        if (Root is not null)
        {
            Root.Input.PreviewPointerDown += OnPreviewPointerDown;
            Root.Input.PreviewKeyDown += OnPreviewKeyDown;
        }
        ApplyThemeIfChanged();
        _ = RefreshSyncErrorsAsync(notifyOnInitialErrors: true);
        if (!host.Options.Demo && host.SyncEngine is not null && host.TryClaimStartupSync())
            SyncAll();
    }

    protected override void OnUnmount()
    {
        if (Root is not null)
        {
            Root.Input.PreviewPointerDown -= OnPreviewPointerDown;
            Root.Input.PreviewKeyDown -= OnPreviewKeyDown;
        }
        if (host is not null)
        {
            host.State.Changed -= OnStateChanged;
            host.State.DataChanged -= OnDataChanged;
            host.LabelPromptRequested -= OnLabelPromptRequested;
            host.DesktopBridge?.MailtoRequested -= OnMailtoRequested;
            if (host.Notifications is { } notifications)
            {
                notifications.OtpCodeCopiedFromNotification -= OnOtpCodeCopiedFromNotification;
                notifications.OtpCopiedAndTrashedFromNotification -= OnOtpCopiedAndTrashedFromNotification;
                notifications.OpenThreadFromNotification -= OnOpenThreadFromNotification;
            }
        }
    }

    void OnOtpCodeCopiedFromNotification(string code, string _)
    {
        if (string.IsNullOrWhiteSpace(code))
            return;
        MailienAwAuiHost.PostToUi(Root, () =>
            host?.ShowToast("Copied code", $"Copied {code}.", ToastVariant.Success));
    }

    void OnOtpCopiedAndTrashedFromNotification(string code, string threadId) =>
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (host is null)
                return;
            if (!string.IsNullOrWhiteSpace(threadId)
                && string.Equals(host.State.SelectedThreadId, threadId, StringComparison.Ordinal))
            {
                host.State.SelectThread(null);
            }
            host.State.RaiseDataChanged();
            string desc = string.IsNullOrWhiteSpace(code)
                ? "Moved email to Trash."
                : $"Copied {code} and moved email to Trash.";
            host.ShowToast("Copied & deleted", desc, ToastVariant.Success);
        });

    void OnOpenThreadFromNotification(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return;
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (host is null)
                return;
            if (!string.IsNullOrWhiteSpace(host.State.SearchQuery))
                host.State.SetSearchQuery(string.Empty);
            if (host.State.ActiveSpec.Perspectives.Count > 0)
                _ = host.State.SelectPerspectiveByIndex(1);
            host.State.SelectThread(threadId);
            host.State.RaiseDataChanged();
        });
    }

    void OnMailtoRequested(string uri)
    {
        if (ComposeHtmlHelper.TryParseMailtoUri(uri, out var req) && req is not null)
        {
            MailienAwAuiHost.PostToUi(Root, () => host?.State.OpenCompose(req));
        }
    }

    void OnDataChanged() => _ = RefreshSyncErrorsAsync(notifyOnInitialErrors: false);

    void DismissErrorStrip()
    {
        errorStripDismissed = true;
        Invalidate();
    }

    async Task RefreshSyncErrorsAsync(bool notifyOnInitialErrors)
    {
        var host = this.host;
        if (host is null)
            return;

        try
        {
            var accounts = await host.Settings.GetAccountsAsync().ConfigureAwait(false);
            var failing = accounts
                .Where(a => a.Enabled && !string.IsNullOrWhiteSpace(a.LastError))
                .ToList();

            MailienAwAuiHost.PostToUi(Root, () =>
            {
                int previousCount = syncErrorCount;
                syncErrorCount = failing.Count;
                firstSyncError = failing.FirstOrDefault()?.LastError;
                if (syncErrorCount > previousCount)
                    errorStripDismissed = false;

                if (notifyOnInitialErrors && !notifiedInitialSyncErrors && syncErrorCount > 0)
                {
                    notifiedInitialSyncErrors = true;
                    string desc = string.IsNullOrWhiteSpace(firstSyncError)
                        ? $"{syncErrorCount} account(s) failed to sync."
                        : $"{syncErrorCount} account(s) failed to sync. {firstSyncError}";
                    host.ShowErrorToastWithLogsAction("Sync errors detected", desc);
                }

                Invalidate();
            });
        }
        catch
        {
            // Keep UI responsive even if startup diagnostics probe fails.
        }
    }

    void OnPreviewPointerDown(PointerEvent e) => lastPointerTarget = e.Target;

    void OnPreviewKeyDown(KeyEvent e)
    {
        if (DesktopScrollHelper.TryHandlePageKey(Root, e, lastPointerTarget))
            return;

        if (!e.DefaultPrevented && ShouldHandleUnfocusedShellKey(e))
            HandleKeyDown(e);
    }

    bool ShouldHandleUnfocusedShellKey(KeyEvent e) =>
        !HasShellRootAncestor(e.Target) && Root?.Overlay?.LayerOf(e.Target) is null;

    static bool HasShellRootAncestor(Element? element)
    {
        var cur = element;
        while (cur is not null)
        {
            if ((cur.ClassName ?? string.Empty).Contains("mln-aw-root", StringComparison.Ordinal))
                return true;
            cur = cur.Parent;
        }
        return false;
    }

    static void HandleWheel(WheelEvent e) => DesktopScrollHelper.HandleWheel(e);

    void ApplyThemeIfChanged()
    {
        if (host is null || Root is null)
            return;

        var tokens = host.State.EffectiveThemeTokens;
        var sb = new System.Text.StringBuilder(host.State.ThemePalette.Mode ?? string.Empty);
        foreach (var (k, v) in tokens.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            _ = sb.Append('|').Append(k).Append('=').Append(v);
        string sig = sb.ToString();
        if (string.Equals(lastThemeSignature, sig, StringComparison.Ordinal))
            return;

        lastThemeSignature = sig;
        UiHelpers.ApplyOmarchyTheme(Root, host.State);
    }

    void OnStateChanged() => MailienAwAuiHost.PostToUi(Root, () =>
                                  {
                                      ApplyThemeIfChanged();
                                      Invalidate();
                                  });

    void OnLabelPromptRequested(IReadOnlyList<UiThreadSummary> threads) => MailienAwAuiHost.PostToUi(Root, () =>
                                                                {
                                                                    labelThreads = threads;
                                                                    Invalidate();
                                                                });

    void CloseLabelPrompt()
    {
        labelThreads = null;
        Invalidate();
    }

    void CloseSculptor() => Host.State.ToggleSculptor(false);

    void ToggleBreakpoint() => Host.State.SetBreakpoint(Host.State.IsMobile ? "desktop" : "mobile");

    void SyncAll()
    {
        if (syncing)
            return;
        _ = RunSyncAllAsync();
    }

    async Task RunSyncAllAsync()
    {
        syncing = true;
        Invalidate();
        try
        {
            var result = await Host.Settings.SyncAllAccountsDetailedAsync().ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                syncErrorCount = result.FailedAccounts;
                firstSyncError = result.FirstError;
                Host.State.RaiseDataChanged();
                if (result.Ok)
                {
                    Host.ShowToast("Sync complete", result.Summary, ToastVariant.Success);
                }
                else
                {
                    errorStripDismissed = false;
                    string desc = string.IsNullOrWhiteSpace(result.FirstError)
                        ? result.Summary
                        : $"{result.Summary} {result.FirstError}";
                    Host.ShowErrorToastWithLogsAction("Sync error", desc);
                }
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                errorStripDismissed = false;
                Host.ShowErrorToastWithLogsAction("Sync failed", ex.Message);
            });
        }
        finally
        {
            syncing = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    void HandleKeyDown(KeyEvent e)
    {
        if (e.DefaultPrevented || e.IsComposing)
            return;

        if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
        {
            if (labelThreads is { Count: > 0 }) { CloseLabelPrompt(); e.PreventDefault(); return; }
            if (Host.State.IsSettingsOpen) { Host.State.ToggleSettings(false); e.PreventDefault(); return; }
            if (Host.State.InspectedLens is not null) { Host.State.CloseLensInspector(); e.PreventDefault(); return; }
            if (Host.State.IsComposeOpen) { Host.State.ToggleCompose(false); e.PreventDefault(); return; }
            if (Host.State.IsPackPickerOpen) { Host.State.TogglePackPicker(false); e.PreventDefault(); return; }
            if (Host.State.IsSculptorOpen) { Host.State.ToggleSculptor(false); e.PreventDefault(); return; }
            if (Host.State.ClearMultiSelection()) { e.PreventDefault(); return; }
            return;
        }

        bool isTextInput = e.Target is InputElement
            || Root?.FocusManager.FocusedElement is InputElement
            || Root?.Input.ActiveTextInputElement is not null;
        if (isTextInput)
            return;

        bool ctrl = (e.Modifiers & KeyModifiers.Control) != 0;
        bool shift = (e.Modifiers & KeyModifiers.Shift) != 0;
        bool alt = (e.Modifiers & KeyModifiers.Alt) != 0;
        bool meta = (e.Modifiers & KeyModifiers.Meta) != 0;

        bool modalOpen = Host.State.IsSettingsOpen || Host.State.IsComposeOpen ||
                        Host.State.IsPackPickerOpen || Host.State.IsSculptorOpen ||
                        Host.State.InspectedLens is not null ||
                        labelThreads is { Count: > 0 };
        bool popupOpen = Root is not null && (Root.IsScrollLockActive || Root.IsPointerBlockingActive);
        if ((modalOpen || popupOpen) && !ctrl && !meta)
            return;

        string chord = KeymapService.NormalizeKeyChord(e.Key, ctrl, shift, alt, meta);
        if (!string.IsNullOrWhiteSpace(chord))
        {
            var dispatchTask = Host.Keymaps.TryDispatchKeyAsync(chord);
            if (dispatchTask.IsCompletedSuccessfully && dispatchTask.Result)
                e.PreventDefault();
        }
    }
}
