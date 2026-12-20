using System;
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

    protected MailienAwAuiHost Host => _host ?? Use<MailienAwAuiHost>();

    protected override void OnMount()
    {
        _host = Use<MailienAwAuiHost>();
        _host.State.Changed += OnStateChanged;
        _host.LabelPromptRequested += OnLabelPromptRequested;
        UiHelpers.ApplyOmarchyTheme(Root, _host.State);
    }

    protected override void OnUnmount()
    {
        if (_host is not null)
        {
            _host.State.Changed -= OnStateChanged;
            _host.LabelPromptRequested -= OnLabelPromptRequested;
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
            var summary = await Host.Settings.SyncAllAccountsAsync().ConfigureAwait(false);
            MailienAwAuiHost.PostToUi(Root, () =>
            {
                Host.State.RaiseDataChanged();
                Host.ShowToast("Sync complete", summary, ToastVariant.Success);
            });
        }
        catch (Exception ex)
        {
            MailienAwAuiHost.PostToUi(Root, () =>
                Host.ShowToast("Sync failed", ex.Message, ToastVariant.Error));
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

        var ctrl = (e.Modifiers & KeyModifiers.Control) != 0;
        var shift = (e.Modifiers & KeyModifiers.Shift) != 0;
        var alt = (e.Modifiers & KeyModifiers.Alt) != 0;
        var meta = (e.Modifiers & KeyModifiers.Meta) != 0;

        var modalOpen = Host.State.IsSettingsOpen || Host.State.IsComposeOpen ||
                        Host.State.IsPackPickerOpen || Host.State.InspectedLens is not null ||
                        _labelThread is not null;
        if (modalOpen && !ctrl && !meta)
            return;

        var chord = KeymapService.NormalizeKeyChord(e.Key, ctrl, shift, alt, meta);
        if (!string.IsNullOrWhiteSpace(chord))
            _ = Host.Keymaps.TryDispatchKeyAsync(chord);
    }
}
