using Mailien.Server.Auth;
using Mailien.Server.Automations;
using Mailien.Server.Http;
using Mailien.Server.Jobs;
using Mailien.Server.Mcp;
using Mailien.Server.Store;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Mailien.Server;

public static class Phase4ServiceRegistration
{
    public static IServiceCollection AddPhase4Services(this IServiceCollection services, bool useInMemory)
    {
        if (useInMemory)
            services.TryAddSingleton<IPhase4Store, InMemoryPhase4Store>();
        else
            services.TryAddSingleton<IPhase4Store, PostgresPhase4Store>();

        services.TryAddSingleton<ServerRuleRunner>();
        services.TryAddSingleton<IScheduledJobExecutor, LoggingScheduledJobExecutor>();
        services.TryAddSingleton<BackgroundAutomationService>();

        if (!useInMemory)
            _ = services.AddHostedService(sp => sp.GetRequiredService<BackgroundAutomationService>());

        services.TryAddSingleton<AutomationEndpoints>();
        services.TryAddSingleton<JobEndpoints>();
        services.TryAddSingleton<RemoteMcpEndpoints>();
        return services;
    }

    public static WebApplication MapPhase4Endpoints(this WebApplication app, AuthEndpoints auth)
    {
        var automations = app.Services.GetRequiredService<AutomationEndpoints>();
        var jobs = app.Services.GetRequiredService<JobEndpoints>();
        var mcp = app.Services.GetRequiredService<RemoteMcpEndpoints>();

        static RequestDelegate RequireJwtAuth(AuthEndpoints authEndpoints, RequestDelegate handler) =>
            async ctx =>
            {
                var userId = authEndpoints.TryAuthenticateHeader(ctx);
                if (userId is null)
                {
                    await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized",
                        "Invalid or missing Bearer token.");
                    return;
                }
                ctx.Items[HttpJsonHelper.UserIdItemKey] = userId.Value;
                await handler(ctx);
            };

        // Server automations
        _ = app.MapGet("/v1/automations/spec", RequireJwtAuth(auth, automations.HandleGetSpecAsync));
        _ = app.MapPut("/v1/automations/spec", RequireJwtAuth(auth, automations.HandlePutSpecAsync));
        _ = app.MapPost("/v1/automations/evaluate", RequireJwtAuth(auth, automations.HandleEvaluateAsync));

        // Scheduled jobs
        _ = app.MapPost("/v1/jobs/schedule", RequireJwtAuth(auth, jobs.HandleScheduleJobAsync));
        _ = app.MapGet("/v1/jobs", RequireJwtAuth(auth, jobs.HandleListJobsAsync));
        _ = app.MapDelete("/v1/jobs/{id}", (HttpContext ctx, string id) =>
            RequireJwtAuth(auth, c => jobs.HandleDeleteJobAsync(c, id))(ctx));

        // Remote MCP token & audit management (Ed25519 JWT required)
        _ = app.MapPost("/v1/mcp/tokens", RequireJwtAuth(auth, mcp.HandleCreateTokenAsync));
        _ = app.MapGet("/v1/mcp/tokens", RequireJwtAuth(auth, mcp.HandleListTokensAsync));
        _ = app.MapDelete("/v1/mcp/tokens/{id}", (HttpContext ctx, string id) =>
            RequireJwtAuth(auth, c => mcp.HandleRevokeTokenAsync(c, id))(ctx));
        _ = app.MapGet("/v1/mcp/audit", RequireJwtAuth(auth, mcp.HandleListAuditAsync));

        // Streamable HTTP MCP endpoint (accepts mlm_ token OR Ed25519 JWT)
        _ = app.MapPost("/mcp", mcp.HandleMcpPostAsync);

        return app;
    }
}
