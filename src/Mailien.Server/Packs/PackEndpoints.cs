using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Scripting;
using Mailien.Server.Auth;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Store;
using Mailien.Specs;

namespace Mailien.Server.Packs;

public sealed class PackEndpoints
{
    public const int MaxPackBodyBytes = 256 * 1024;

    private readonly ICloudStore _store;
    private readonly RoslynScriptCompiler _compiler;
    private readonly AuthEndpoints _auth;
    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;

    public PackEndpoints(
        ICloudStore store,
        RoslynScriptCompiler compiler,
        AuthEndpoints auth,
        ServerConfig config,
        TimeProvider timeProvider)
    {
        _store = store;
        _compiler = compiler;
        _auth = auth;
        _config = config;
        _timeProvider = timeProvider;
    }

    public async Task HandleListPacksAsync(HttpContext ctx)
    {
        var viewerId = _auth.TryAuthenticateHeader(ctx);
        var query = ctx.Request.Query["q"].ToString();
        var tag = ctx.Request.Query["tag"].ToString();
        var packs = await _store.ListPacksAsync(query, tag, viewerId, ctx.RequestAborted);
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new
        {
            packs = packs.Select(ToSummaryDto).ToList()
        });
    }

    public async Task HandleGetPackAsync(HttpContext ctx, string slug)
    {
        var viewerId = _auth.TryAuthenticateHeader(ctx);
        var pack = await _store.GetPackBySlugAsync(slug.Trim().ToLowerInvariant(), viewerId, incrementDownloads: true, ctx.RequestAborted);
        if (pack is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", "Pack not found.");
            return;
        }
        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, ToDetailDto(pack));
    }

    public async Task HandlePublishPackAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        SubscriptionRecord sub;
        try
        {
            (_, sub) = await _store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        var now = _timeProvider.GetUtcNow();
        if (_config.SelfHosted)
            sub = EntitlementEvaluator.SelfHostedSubscription(userId.Value);

        if (!EntitlementEvaluator.CanWriteSync(sub, now))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status402PaymentRequired, "subscription_inactive",
                "Active Mailien Pro subscription required to publish packs.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<PublishPackRequest>(ctx.Request, MaxPackBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Pack payload exceeds 256 KB limit.");
            return;
        }
        if (!ok || req is null || string.IsNullOrWhiteSpace(req.SpecYaml))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "'spec_yaml' is required.");
            return;
        }

        WorkspaceSpec spec;
        try
        {
            spec = WorkspaceSpecCodec.DeserializeYaml(req.SpecYaml);
        }
        catch (Exception ex)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_spec", $"Invalid YAML spec: {ex.Message}");
            return;
        }

        if (!string.IsNullOrWhiteSpace(req.Slug))
            spec.Metadata.Slug = req.Slug.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(req.Visibility))
        {
            var vis = req.Visibility.Trim().ToLowerInvariant();
            if (vis is not ("public" or "private"))
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request",
                    "visibility must be 'public' or 'private'.");
                return;
            }
        }

        if (string.IsNullOrWhiteSpace(spec.Metadata.Slug))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_spec",
                "Pack slug is required (either in request body or metadata.slug).");
            return;
        }

        var validation = WorkspaceSpecValidator.Validate(spec);
        if (!validation.IsValid)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status400BadRequest, new
            {
                error = new ApiErrorBody("invalid_spec", "Workspace spec failed schema validation."),
                diagnostics = validation.Errors.Select(e => new { code = e.Code, path = e.Path, message = e.Message }).ToList()
            });
            return;
        }

        var security = _compiler.AnalyzeWorkspaceSpec(spec);
        if (!security.IsValid)
        {
            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status422UnprocessableEntity, new
            {
                error = new ApiErrorBody("pack_security_violation", "Pack failed Roslyn sandbox security or capability checks."),
                diagnostics = security.Diagnostics.Select(d => new { code = d.Code, message = d.Message, line = d.Line, column = d.Column }).ToList()
            });
            return;
        }

        var canonicalYaml = WorkspaceSpecCodec.SerializeYaml(spec);
        var sha256 = WorkspaceSpecCodec.ComputeSha256Hex(canonicalYaml);
        var visibility = string.IsNullOrWhiteSpace(req.Visibility) ? "public" : req.Visibility.Trim().ToLowerInvariant();
        var name = string.IsNullOrWhiteSpace(spec.Metadata.Name) ? spec.Metadata.Slug : spec.Metadata.Name.Trim();
        var version = string.IsNullOrWhiteSpace(spec.Metadata.Version) ? "1.0.0" : spec.Metadata.Version.Trim();

        try
        {
            var (pack, created) = await _store.UpsertPackAsync(
                userId.Value, spec.Metadata.Slug, name, spec.Metadata.Description ?? string.Empty,
                version, visibility, spec.Metadata.Tags ?? [], canonicalYaml, security.Capabilities,
                sha256, now, ctx.RequestAborted);

            await HttpJsonHelper.WriteJsonAsync(ctx, created ? StatusCodes.Status201Created : StatusCodes.Status200OK, ToDetailDto(pack));
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.Forbidden)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "forbidden", ex.Message);
        }
    }

    public async Task HandleDeletePackAsync(HttpContext ctx, string slug)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        try
        {
            await _store.DeletePackAsync(slug.Trim().ToLowerInvariant(), userId.Value, ctx.RequestAborted);
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.NotFound)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status404NotFound, "not_found", ex.Message);
        }
        catch (StoreException ex) when (ex.Kind == StoreErrorKind.Forbidden)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status403Forbidden, "forbidden", ex.Message);
        }
    }

    private static object ToSummaryDto(PackRecord p) => new
    {
        slug = p.Slug,
        name = p.Name,
        description = p.Description,
        version = p.Version,
        visibility = p.Visibility,
        tags = p.Tags,
        capabilities = p.Capabilities,
        sha256 = p.Sha256,
        downloads = p.Downloads,
        created_at = p.CreatedAt.ToUnixTimeSeconds(),
        updated_at = p.UpdatedAt.ToUnixTimeSeconds()
    };

    private static object ToDetailDto(PackRecord p) => new
    {
        slug = p.Slug,
        name = p.Name,
        description = p.Description,
        version = p.Version,
        visibility = p.Visibility,
        tags = p.Tags,
        spec_yaml = p.SpecYaml,
        capabilities = p.Capabilities,
        sha256 = p.Sha256,
        downloads = p.Downloads,
        created_at = p.CreatedAt.ToUnixTimeSeconds(),
        updated_at = p.UpdatedAt.ToUnixTimeSeconds()
    };

    private sealed record PublishPackRequest(
        string? Slug,
        string? Visibility,
        [property: JsonPropertyName("spec_yaml")] string? SpecYaml);
}
