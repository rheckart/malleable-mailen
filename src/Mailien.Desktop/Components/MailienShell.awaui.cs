using System;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.Shadcn;
using AwAUI.UI;
using Mailien.UI.Services;

namespace Mailien.Desktop.Components;

public partial class MailienShell : Component
{
    private MailienAwAuiHost? _host;
    private UiThreadSummary? _labelThread;
    private bool _syncing;
    private int _syncErrorCount;
    private string? _firstSyncError;
    private bool _errorStripDismissed;
    private bool _notifiedInitialSyncErrors;

    private string SyncButtonLabel =>
        _syncing
            ? "Syncing..."
            : _syncErrorCount > 0
                ? $"Sync ({_syncErrorCount}!)"
                : "Sync";

    private string ErrorStripMessage =>
        string.IsNullOrWhiteSpace(_firstSyncError)
            ? $"{_syncErrorCount} account(s) failed to sync."
            : $"{_syncErrorCount} account(s) failed to sync — {_firstSyncError}";

    protected MailienAwAuiHost Host => _host ?? Use<MailienAwAuiHost>();

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        _host.State.DataChanged += OnDataChanged;
        _host.LabelPromptRequested += OnLabelPromptRequested;
        if (_host.DesktopBridge is not null)
            _host.DesktopBridge.MailtoRequested += OnMailtoRequested;
        UiHelpers.ApplyOmarchyTheme(Root, _host.State);
        _ = RefreshSyncErrorsAsync(notifyOnInitialErrors: true);
        if (!_host.Options.Demo && _host.SyncEngine is not null && _host.TryClaimStartupSync())
            SyncAll();
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnStateChanged;
            _host.State.DataChanged -= OnDataChanged;
            _host.LabelPromptRequested -= OnLabelPromptRequested;
            if (_host.DesktopBridge is not null)
                _host.DesktopBridge.MailtoRequested -= OnMailtoRequested;
        }
    }

    private void OnMailtoRequested(string uri)
    {
        if (ComposeHtmlHelper.TryParseMailtoUri(uri, out var req) && req is not null)
        {
            MailienAwAuiHost.PostToUi(Root, () => _host?.State.OpenCompose(req));
        }
    }

    private void OnDataChanged()
    {
        _ = RefreshSyncErrorsAsync(notifyOnInitialErrors: false);
    }

    private void DismissErrorStrip()
    {
        _errorStripDismissed = true;
        Invalidate();
    }

    private async Task RefreshSyncErrorsAsync(bool notifyOnInitialErrors)
    {
        var host = _host;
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
                var previousCount = _syncErrorCount;
                _syncErrorCount = failing.Count;
                _firstSyncError = failing.FirstOrDefault()?.LastError;
                if (_syncErrorCount > previousCount)
                    _errorStripDismissed = false;

                if (notifyOnInitialErrors && !_notifiedInitialSyncErrors && _syncErrorCount > 0)
                {
                    _notifiedInitialSyncErrors = true;
                    var desc = string.IsNullOrWhiteSpace(_firstSyncError)
                        ? $"{_syncErrorCount} account(s) failed to sync."
                        : $"{_syncErrorCount} account(s) failed to sync. {_firstSyncError}";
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

    private void OnStateChanged()
    {
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            if (_host is not null)
                UiHelpers.ApplyOmarchyTheme(Root, _host.State);
            Invalidate();
        });
    }

    private void OnLabelPromptRequested(UiThreadSummary thread)
    {
        MailienAwAuiHost.PostToUi(Root, () =>
        {
            _labelThread = thread;
            Invalidate();
        });
    }

    private void CloseLabelPrompt()
    {
        _labelThread = null;
        Invalidate();
    }

    private void CloseSculptor() => Host.State.ToggleSculptor(false);

    private void ToggleBreakpoint()
    {
        Host.State.SetBreakpoint(Host.State.IsMobile ? "desktop" : "mobile");
    }

    private void SyncAll()
    {
        if (_syncing)
            return;
        _ = RunSyncAllAsync();
    }

    private async Task RunSyncAllAsync()
    {
        _syncing = true;
        Invalidate();
        try
        {
            var result = await Host.Settings.SyncAllAccountsDetailedAsync().ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                _syncErrorCount = result.FailedAccounts;
                _firstSyncError = result.FirstError;
                Host.State.RaiseDataChanged();
                if (result.Ok)
                {
                    Host.ShowToast("Sync complete", result.Summary, ToastVariant.Success);
                }
                else
                {
                    _errorStripDismissed = false;
                    var desc = string.IsNullOrWhiteSpace(result.FirstError)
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
                _errorStripDismissed = false;
                Host.ShowErrorToastWithLogsAction("Sync failed", ex.Message);
            });
        }
        finally
        {
            _syncing = false;
            MailienAwAuiHost.PostToUi(Root, Invalidate);
        }
    }

    private void HandleKeyDown(KeyEvent e)
    {
        if (string.Equals(e.Key, "Escape", StringComparison.Ordinal))
        {
            if (_labelThread is not null) { CloseLabelPrompt(); e.PreventDefault(); return; }
            if (Host.State.IsSettingsOpen) { Host.State.ToggleSettings(false); e.PreventDefault(); return; }
            if (Host.State.InspectedLens is not null) { Host.State.CloseLensInspector(); e.PreventDefault(); return; }
            if (Host.State.IsComposeOpen) { Host.State.ToggleCompose(false); e.PreventDefault(); return; }
            if (Host.State.IsPackPickerOpen) { Host.State.TogglePackPicker(false); e.PreventDefault(); return; }
            if (Host.State.IsSculptorOpen) { Host.State.ToggleSculptor(false); e.PreventDefault(); return; }
            return;
        }

        var isTextInput = e.Target is InputElement || Root?.FocusManager.FocusedElement is InputElement;
        if (isTextInput)
            return;

        var ctrl = (e.Modifiers & KeyModifiers.Control) != 0;
        var shift = (e.Modifiers & KeyModifiers.Shift) != 0;
        var alt = (e.Modifiers & KeyModifiers.Alt) != 0;
        var meta = (e.Modifiers & KeyModifiers.Meta) != 0;

        var modalOpen = Host.State.IsSettingsOpen || Host.State.IsComposeOpen ||
                        Host.State.IsPackPickerOpen || Host.State.IsSculptorOpen ||
                        Host.State.InspectedLens is not null ||
                        _labelThread is not null;
        if (modalOpen && !ctrl && !meta)
            return;

        var chord = KeymapService.NormalizeKeyChord(e.Key, ctrl, shift, alt, meta);
        if (!string.IsNullOrWhiteSpace(chord))
            _ = Host.Keymaps.TryDispatchKeyAsync(chord);
    }
}
