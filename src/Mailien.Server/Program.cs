using System.Text.Json;
using Mailien.AI;
using Mailien.Scripting;
using Mailien.Server;
using Mailien.Server.Ai;
using Mailien.Server.Auth;
using Mailien.Server.Billing;
using Mailien.Server.Config;
using Mailien.Server.HostedServices;
using Mailien.Server.Http;
using Mailien.Server.Mailer;
using Mailien.Server.Middleware;
using Mailien.Server.Packs;
using Mailien.Server.Store;
using Mailien.Server.Sync;
using Mailien.UI.Components;
using Mailien.UI.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

if (args.Contains("--healthcheck", StringComparer.Ordinal))
{
    return await RunHealthcheckAsync();
}

var builder = WebApplication.CreateBuilder(args);

var isTesting = builder.Environment.IsEnvironment("Testing");
var config = isTesting && Environment.GetEnvironmentVariable("DATABASE_URL") is null
    ? ServerConfig.LoadFromEnv(key => key switch
    {
        "SELF_HOSTED" => "true",
        "ALLOW_OPEN_REGISTRATION" => "true",
        "DATABASE_URL" => "Host=localhost;Database=test",
        _ => Environment.GetEnvironmentVariable(key)
    })
    : ServerConfig.Load();

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Logging.SetMinimumLevel(config.LogLevel);

if (!isTesting)
{
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.ListenAnyIP(config.Port);
    });
}

builder.Services.AddSingleton(config);
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<RoslynScriptCompiler>();
builder.Services.AddHttpClient();

if (!isTesting)
{
    var dataSource = NpgsqlDataSource.Create(config.DatabaseUrl);
    builder.Services.AddSingleton(dataSource);
    builder.Services.AddSingleton<ICloudStore, PostgresCloudStore>();
    builder.Services.AddHostedService<MaintenanceBackgroundService>();
}
else
{
    builder.Services.TryAddSingleton<ICloudStore, InMemoryCloudStore>();
}

builder.Services.AddPhase4Services(useInMemory: isTesting);

var enableWebUiRaw = (Environment.GetEnvironmentVariable("ENABLE_WEB_UI") ?? string.Empty).Trim();
var enableWebUi = enableWebUiRaw.Equals("true", StringComparison.OrdinalIgnoreCase)
    || enableWebUiRaw.Equals("1", StringComparison.Ordinal)
    || enableWebUiRaw.Equals("yes", StringComparison.OrdinalIgnoreCase);

if (enableWebUi)
{
    builder.Services.AddRazorComponents()
        .AddInteractiveServerComponents();
    builder.Services.AddMailienUiServices();
}

builder.Services.TryAddSingleton<IAuthMailer>(sp =>
{
    if (config.SmtpMode == ServerConfig.SmtpModeLog)
        return new LogAuthMailer(sp.GetRequiredService<ILogger<LogAuthMailer>>());

    return new SmtpAuthMailer(new SmtpOptions(
        config.SmtpHost, config.SmtpPort, config.SmtpUser, config.SmtpPass, config.SmtpFrom));
});

builder.Services.TryAddSingleton<IChatClient>(sp =>
{
    var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient("ai");
    httpClient.Timeout = TimeSpan.FromSeconds(25);
    var providers = new List<(string Name, IChatClient Client)>();

    if (!string.IsNullOrEmpty(config.GeminiApiKey))
        providers.Add(("gemini", new GeminiChatClient(httpClient, config.GeminiApiKey, config.GeminiModel, config.GeminiBaseUrl)));

    var hasOpenAiCompat = !string.IsNullOrEmpty(config.OpenRouterApiKey) ||
        (config.SelfHosted &&
         !string.IsNullOrEmpty(config.OpenRouterBaseUrl) &&
         !string.Equals(config.OpenRouterBaseUrl, ServerConfig.DefaultOpenRouterBaseUrl, StringComparison.OrdinalIgnoreCase) &&
         !string.IsNullOrEmpty(config.OpenRouterModel));

    if (hasOpenAiCompat)
        providers.Add(("openrouter", new OpenAiCompatibleChatClient(httpClient, config.OpenRouterApiKey, config.OpenRouterModel, config.OpenRouterBaseUrl, config.SelfHosted)));

    return new FallbackChatClient(providers);
});

builder.Services.AddSingleton(sp =>
{
    var cfg = sp.GetRequiredService<ServerConfig>();
    var tp = sp.GetRequiredService<TimeProvider>();
    return new Ed25519JwtService(cfg.JwtPrivateKey, cfg.AppBaseUrl, tp);
});

builder.Services.AddSingleton(sp =>
{
    var chat = sp.GetRequiredService<IChatClient>();
    return new ScamShieldAiAnalyzer(chat);
});

builder.Services.AddSingleton(sp =>
{
    var chat = sp.GetRequiredService<IChatClient>();
    var compiler = sp.GetRequiredService<RoslynScriptCompiler>();
    return new WorkspaceSculptorService(chat, compiler);
});

builder.Services.AddSingleton(sp =>
{
    var chat = sp.GetRequiredService<IChatClient>();
    var hasProvider = chat is not FallbackChatClient fb || fb.HasProvider;
    return new AuthEndpoints(
        sp.GetRequiredService<ICloudStore>(),
        sp.GetRequiredService<IAuthMailer>(),
        sp.GetRequiredService<Ed25519JwtService>(),
        sp.GetRequiredService<ServerConfig>(),
        hasProvider,
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<AuthEndpoints>>());
});

if (!config.SelfHosted)
{
    builder.Services.TryAddSingleton<IStripeGateway>(sp => new LiveStripeGateway(sp.GetRequiredService<ServerConfig>().StripeSecretKey));
    builder.Services.AddSingleton(sp => new BillingEndpoints(
        sp.GetRequiredService<ICloudStore>(),
        sp.GetRequiredService<IStripeGateway>(),
        sp.GetRequiredService<ServerConfig>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<BillingEndpoints>>()));
}

builder.Services.AddSingleton(sp => new SyncEndpoints(
    sp.GetRequiredService<ICloudStore>(),
    sp.GetRequiredService<ServerConfig>(),
    sp.GetRequiredService<TimeProvider>()));

builder.Services.AddSingleton(sp =>
{
    var chat = sp.GetRequiredService<IChatClient>();
    var hasProvider = chat is not FallbackChatClient fb || fb.HasProvider;
    return new AiEndpoints(
        sp.GetRequiredService<ICloudStore>(),
        sp.GetRequiredService<ScamShieldAiAnalyzer>(),
        sp.GetRequiredService<WorkspaceSculptorService>(),
        hasProvider,
        sp.GetRequiredService<ServerConfig>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<ILogger<AiEndpoints>>());
});

builder.Services.AddSingleton(sp => new PackEndpoints(
    sp.GetRequiredService<ICloudStore>(),
    sp.GetRequiredService<RoslynScriptCompiler>(),
    sp.GetRequiredService<AuthEndpoints>(),
    sp.GetRequiredService<ServerConfig>(),
    sp.GetRequiredService<TimeProvider>()));

var app = builder.Build();

app.UseMiddleware<PrivacySafeMiddleware>();

if (!isTesting)
{
    var store = app.Services.GetRequiredService<ICloudStore>();
    await store.PingAsync();
    await store.MigrateAsync();
    app.Logger.LogInformation("Database ready and migrations applied.");
}

var authEndpoints = app.Services.GetRequiredService<AuthEndpoints>();
var syncEndpoints = app.Services.GetRequiredService<SyncEndpoints>();
var aiEndpoints = app.Services.GetRequiredService<AiEndpoints>();
var packEndpoints = app.Services.GetRequiredService<PackEndpoints>();
var serverConfig = app.Services.GetRequiredService<ServerConfig>();
var billingEndpoints = app.Services.GetService<BillingEndpoints>();

// Health endpoints
app.MapGet("/healthz", (HttpContext ctx) =>
    serverConfig.SelfHosted
        ? HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { ok = true, self_hosted = true })
        : HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { ok = true }));

app.MapGet("/readyz", async (HttpContext ctx, ICloudStore store) =>
{
    try
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(2));
        await store.PingAsync(cts.Token);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { ok = true, db = "up" });
    }
    catch
    {
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status503ServiceUnavailable, new { ok = false, db = "down" });
    }
});

// Public auth & webhook routes
app.MapPost("/v1/auth/start", authEndpoints.HandleStartAsync);
app.MapPost("/v1/auth/verify", authEndpoints.HandleVerifyAsync);
app.MapPost("/v1/auth/refresh", authEndpoints.HandleRefreshAsync);
app.MapPost("/v1/webhooks/stripe", (HttpContext ctx) =>
    billingEndpoints is not null ? billingEndpoints.HandleWebhookAsync(ctx) : BillingEndpoints.HandleDisabledAsync(ctx));

// Public pack listing/fetch (optional Bearer auth exposes private caller packs)
app.MapGet("/v1/packs", packEndpoints.HandleListPacksAsync);
app.MapGet("/v1/packs/{slug}", (HttpContext ctx, string slug) => packEndpoints.HandleGetPackAsync(ctx, slug));

// Authenticated routes helper
static RequestDelegate RequireAuth(AuthEndpoints auth, RequestDelegate handler) =>
    async ctx =>
    {
        var userId = auth.TryAuthenticateHeader(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Invalid or missing Bearer token.");
            return;
        }
        ctx.Items[HttpJsonHelper.UserIdItemKey] = userId.Value;
        await handler(ctx);
    };

app.MapPost("/v1/auth/logout", RequireAuth(authEndpoints, authEndpoints.HandleLogoutAsync));
app.MapGet("/v1/auth/me", RequireAuth(authEndpoints, authEndpoints.HandleMeAsync));

app.MapPost("/v1/billing/checkout", RequireAuth(authEndpoints, ctx =>
    billingEndpoints is not null ? billingEndpoints.HandleCheckoutAsync(ctx) : BillingEndpoints.HandleDisabledAsync(ctx)));
app.MapPost("/v1/billing/portal", RequireAuth(authEndpoints, ctx =>
    billingEndpoints is not null ? billingEndpoints.HandlePortalAsync(ctx) : BillingEndpoints.HandleDisabledAsync(ctx)));

app.MapPost("/v1/ai/scam-check", RequireAuth(authEndpoints, aiEndpoints.HandleScamCheckAsync));
app.MapPost("/v1/ai/sculpt", RequireAuth(authEndpoints, aiEndpoints.HandleSculptAsync));

app.MapGet("/v1/sync", RequireAuth(authEndpoints, syncEndpoints.HandleGetSyncAsync));
app.MapPost("/v1/sync", RequireAuth(authEndpoints, syncEndpoints.HandlePostSyncAsync));
app.MapDelete("/v1/sync", RequireAuth(authEndpoints, syncEndpoints.HandleDeleteSyncAsync));

app.MapPost("/v1/packs", RequireAuth(authEndpoints, packEndpoints.HandlePublishPackAsync));
app.MapDelete("/v1/packs/{slug}", (HttpContext ctx, string slug) =>
    RequireAuth(authEndpoints, c => packEndpoints.HandleDeletePackAsync(c, slug))(ctx));

app.MapPhase4Endpoints(authEndpoints);

if (enableWebUi)
{
    app.UseAntiforgery();
    app.MapStaticAssets();
    app.MapRazorComponents<WebUiRoot>()
        .AddInteractiveServerRenderMode();
}

// Fallback JSON 404
app.MapFallback((HttpContext ctx) =>
    HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "Endpoint not found."));

app.Run();
return 0;

static async Task<int> RunHealthcheckAsync()
{
    var portStr = Environment.GetEnvironmentVariable("PORT")?.Trim();
    if (string.IsNullOrEmpty(portStr))
        portStr = ServerConfig.DefaultPort.ToString();

    try
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var resp = await client.GetAsync($"http://127.0.0.1:{portStr}/healthz");
        if (!resp.IsSuccessStatusCode)
            return 1;
        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True ? 0 : 1;
    }
    catch
    {
        return 1;
    }
}

public partial class Program { }

[Route("/")]
internal sealed class WebUiRoot : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.AddMarkupContent(0, """
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <title>Mailien Web</title>
                <base href="/" />
                <link rel="stylesheet" href="_content/Mailien.UI/mailien.css" />
            </head>
            <body>
            """);
        builder.OpenComponent<MalleableShell>(1);
        builder.AddComponentRenderMode(RenderMode.InteractiveServer);
        builder.CloseComponent();
        builder.AddMarkupContent(2, """
                <script src="_framework/blazor.web.js"></script>
            </body>
            </html>
            """);
    }
}
