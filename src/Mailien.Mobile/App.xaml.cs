using Mailien.UI.Services;

namespace Mailien.Mobile;

public partial class App : Application
{
    public App(WorkspaceStateService workspaceState)
    {
        InitializeComponent();
        workspaceState.SetBreakpoint("mobile");
    }

    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new MainPage());
}
