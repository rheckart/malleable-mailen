using Mailien.UI.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Mailien.Mobile;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddMailienUiServices();

        return builder.Build();
    }
}
