using Mailien.AI;
using Mailien.Domain.Contracts;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mailien.UI.Services;

public static class MailienUiServiceCollectionExtensions
{
    public static IServiceCollection AddMailienUiServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_ => new StarterPackCatalog());
        services.TryAddSingleton<ConfigurableChatClient>();
        services.TryAddSingleton<IChatClient>(sp => sp.GetRequiredService<ConfigurableChatClient>());
        services.TryAddSingleton<ISettingsService, InMemorySettingsService>();
        services.TryAddSingleton<IMailienUiDataAdapter, InMemoryUiDataAdapter>();
        services.TryAddScoped(sp => new WorkspaceStateService(
            sp.GetService<StarterPackCatalog>(),
            sp.GetService<ILocalStore>()));
        services.TryAddScoped<KeymapService>();
        return services;
    }
}
