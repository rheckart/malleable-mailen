using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mailien.UI.Services;

public static class MailienUiServiceCollectionExtensions
{
    public static IServiceCollection AddMailienUiServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_ => new StarterPackCatalog());
        services.TryAddSingleton<IMailienUiDataAdapter, InMemoryUiDataAdapter>();
        services.TryAddScoped<WorkspaceStateService>();
        services.TryAddScoped<KeymapService>();
        return services;
    }
}
