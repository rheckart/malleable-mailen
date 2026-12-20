using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mailien.Domain;
using Mailien.Server.Config;
using Mailien.Server.Http;
using Mailien.Server.Store;
using Stripe;
using Stripe.Checkout;

namespace Mailien.Server.Billing;

public interface IStripeGateway
{
    Task<string> CreateCustomerAsync(string email, Guid userId, CancellationToken ct = default);
    Task<string> CreateCheckoutSessionAsync(SessionCreateOptions options, CancellationToken ct = default);
    Task<string> CreatePortalSessionAsync(Stripe.BillingPortal.SessionCreateOptions options, CancellationToken ct = default);
}

public sealed class LiveStripeGateway : IStripeGateway
{
    private readonly StripeClient _client;

    public LiveStripeGateway(string secretKey)
    {
        _client = new StripeClient(secretKey);
    }

    public async Task<string> CreateCustomerAsync(string email, Guid userId, CancellationToken ct = default)
    {
        var svc = new CustomerService(_client);
        var customer = await svc.CreateAsync(new CustomerCreateOptions
        {
            Email = email,
            Metadata = new Dictionary<string, string>
            {
                ["app"] = "mailien",
                ["user_id"] = userId.ToString()
            }
        }, cancellationToken: ct);
        return customer.Id;
    }

    public async Task<string> CreateCheckoutSessionAsync(SessionCreateOptions options, CancellationToken ct = default)
    {
        var svc = new SessionService(_client);
        var session = await svc.CreateAsync(options, cancellationToken: ct);
        return session.Url;
    }

    public async Task<string> CreatePortalSessionAsync(Stripe.BillingPortal.SessionCreateOptions options, CancellationToken ct = default)
    {
        var svc = new Stripe.BillingPortal.SessionService(_client);
        var session = await svc.CreateAsync(options, cancellationToken: ct);
        return session.Url;
    }
}

public sealed class BillingEndpoints
{
    public const int MaxBillingBodyBytes = 4 * 1024;
    public const int MaxWebhookBodyBytes = 1 << 20;
    public const int WebhookToleranceSec = 300;

    private readonly ICloudStore _store;
    private readonly IStripeGateway _gateway;
    private readonly ServerConfig _config;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<BillingEndpoints> _logger;

    public BillingEndpoints(
        ICloudStore store,
        IStripeGateway gateway,
        ServerConfig config,
        TimeProvider timeProvider,
        ILogger<BillingEndpoints> logger)
    {
        _store = store;
        _gateway = gateway;
        _config = config;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public static Task HandleDisabledAsync(HttpContext ctx) =>
        HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status501NotImplemented, "billing_disabled",
            "Billing is disabled on self-hosted Mailien servers.");

    public async Task HandleCheckoutAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        var (ok, tooLarge, req) = await HttpJsonHelper.ReadJsonLimitedAsync<CheckoutRequest>(ctx.Request, MaxBillingBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
            return;
        }
        if (!ok || req is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
            return;
        }

        var priceId = req.Plan?.Trim() switch
        {
            "pro_monthly" => _config.StripePriceProMonthly,
            "pro_annual" => _config.StripePriceProAnnual,
            _ => null
        };
        if (priceId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_plan", "Plan must be 'pro_monthly' or 'pro_annual'.");
            return;
        }

        UserRecord user;
        try
        {
            (user, _) = await _store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        string customerId;
        if (!string.IsNullOrEmpty(user.StripeCustomerId))
        {
            customerId = user.StripeCustomerId;
        }
        else
        {
            try
            {
                var createdId = await _gateway.CreateCustomerAsync(user.Email, user.Id, ctx.RequestAborted);
                customerId = await _store.SetUserStripeCustomerIdAsync(user.Id, createdId, ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Stripe create customer failed for {UserId}", user.Id);
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "billing_unavailable", "Unable to initialize Stripe customer.");
                return;
            }
        }

        var options = new SessionCreateOptions
        {
            Mode = "subscription",
            Customer = customerId,
            LineItems = [new SessionLineItemOptions { Price = priceId, Quantity = 1 }],
            AllowPromotionCodes = true,
            ClientReferenceId = user.Id.ToString(),
            Metadata = new Dictionary<string, string>
            {
                ["app"] = "mailien",
                ["user_id"] = user.Id.ToString()
            },
            SubscriptionData = new SessionSubscriptionDataOptions
            {
                Metadata = new Dictionary<string, string>
                {
                    ["app"] = "mailien",
                    ["user_id"] = user.Id.ToString()
                },
                Description = "Mailien Pro"
            },
            SuccessUrl = $"{_config.WebBaseUrl}/billing/success?session_id={{CHECKOUT_SESSION_ID}}",
            CancelUrl = $"{_config.WebBaseUrl}/billing/cancel"
        };

        if (_config.StripeManagedPayments)
        {
            options.AddExtraParam("managed_payments[enabled]", true);
        }
        else
        {
            options.AddExtraParam("managed_payments[enabled]", false);
            options.AutomaticTax = new SessionAutomaticTaxOptions { Enabled = true };
            options.CustomerUpdate = new SessionCustomerUpdateOptions { Address = "auto", Name = "auto" };
            options.TaxIdCollection = new SessionTaxIdCollectionOptions { Enabled = true };
        }

        string checkoutUrl;
        try
        {
            checkoutUrl = await _gateway.CreateCheckoutSessionAsync(options, ctx.RequestAborted);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stripe create checkout session failed for {UserId}", user.Id);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "billing_unavailable", "Unable to create Stripe checkout session.");
            return;
        }

        await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new Dictionary<string, string>
        {
            ["checkout_url"] = checkoutUrl
        });
    }

    public async Task HandlePortalAsync(HttpContext ctx)
    {
        var userId = HttpJsonHelper.GetUserId(ctx);
        if (userId is null)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
            return;
        }

        if (ctx.Request.ContentLength is not 0)
        {
            var (ok, tooLarge, _) = await HttpJsonHelper.ReadJsonLimitedAsync<Dictionary<string, object?>>(ctx.Request, MaxBillingBodyBytes, ctx.RequestAborted);
            if (tooLarge)
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Request body too large.");
                return;
            }
            if (!ok)
            {
                await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Invalid JSON payload.");
                return;
            }
        }

        UserRecord user;
        try
        {
            (user, _) = await _store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
        }
        catch (StoreException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status401Unauthorized, "unauthorized", "Account not active.");
            return;
        }

        if (string.IsNullOrEmpty(user.StripeCustomerId))
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "no_billing_account",
                "No active Stripe customer profile for this account.");
            return;
        }

        try
        {
            var portalUrl = await _gateway.CreatePortalSessionAsync(new Stripe.BillingPortal.SessionCreateOptions
            {
                Customer = user.StripeCustomerId,
                Configuration = _config.StripePortalConfigId,
                ReturnUrl = $"{_config.WebBaseUrl}/billing/done"
            }, ctx.RequestAborted);

            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new Dictionary<string, string>
            {
                ["portal_url"] = portalUrl
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stripe create portal session failed for {UserId}", user.Id);
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status502BadGateway, "billing_unavailable", "Unable to create Stripe billing portal session.");
        }
    }

    public async Task HandleWebhookAsync(HttpContext ctx)
    {
        var (ok, tooLarge, rawBytes) = await HttpJsonHelper.ReadRawLimitedAsync(ctx.Request, MaxWebhookBodyBytes, ctx.RequestAborted);
        if (tooLarge)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status413PayloadTooLarge, "payload_too_large", "Webhook body exceeds 1 MB limit.");
            return;
        }
        if (!ok)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_request", "Failed to read webhook body.");
            return;
        }

        var rawJson = Encoding.UTF8.GetString(rawBytes);
        var sigHeader = ctx.Request.Headers["Stripe-Signature"].ToString();

        Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(
                rawJson,
                sigHeader,
                _config.StripeWebhookSecret,
                tolerance: WebhookToleranceSec,
                throwOnApiVersionMismatch: false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Stripe webhook signature verification failed.");
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_signature", "Invalid Stripe webhook signature.");
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawJson);
        }
        catch (JsonException)
        {
            await HttpJsonHelper.WriteErrorAsync(ctx, StatusCodes.Status400BadRequest, "invalid_payload", "Malformed Stripe event payload.");
            return;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("data", out var dataElem) ||
                !dataElem.TryGetProperty("object", out var objElem))
            {
                await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { received = true, ignored = true });
                return;
            }

            if (!IsMailienScopedEvent(stripeEvent.Type, objElem))
            {
                await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { received = true, ignored = true });
                return;
            }

            var now = _timeProvider.GetUtcNow();
            await _store.ApplyStripeWebhookEventAsync(
                stripeEvent.Id,
                stripeEvent.Type,
                tx => ApplyEventAsync(tx, stripeEvent.Id, stripeEvent.Type, objElem, now, ctx.RequestAborted),
                ctx.RequestAborted);

            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { received = true });
        }
    }

    private bool IsMailienScopedEvent(string eventType, JsonElement obj)
    {
        if (GetMeta(obj, "app") == "mailien")
            return true;

        switch (eventType)
        {
            case "checkout.session.completed":
                if (obj.TryGetProperty("line_items", out var liObj) && liObj.TryGetProperty("data", out var liArr) && liArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var li in liArr.EnumerateArray())
                    {
                        var priceId = GetNestedString(li, "price", "id");
                        if (IsMailienPrice(priceId))
                            return true;
                    }
                }
                return false;

            case "customer.subscription.created":
            case "customer.subscription.updated":
            case "customer.subscription.deleted":
                if (obj.TryGetProperty("items", out var itemsObj) && itemsObj.TryGetProperty("data", out var itemsArr) && itemsArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in itemsArr.EnumerateArray())
                    {
                        if (IsMailienPrice(GetNestedString(item, "price", "id")) ||
                            IsMailienPrice(GetNestedString(item, "plan", "id")))
                            return true;
                    }
                }
                return false;

            case "invoice.paid":
            case "invoice.payment_failed":
                if (obj.TryGetProperty("parent", out var parent) &&
                    parent.TryGetProperty("subscription_details", out var subDet) &&
                    GetMeta(subDet, "app") == "mailien")
                    return true;

                if (obj.TryGetProperty("lines", out var linesObj) && linesObj.TryGetProperty("data", out var linesArr) && linesArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var line in linesArr.EnumerateArray())
                    {
                        if (GetMeta(line, "app") == "mailien")
                            return true;
                        var linePriceId = GetNestedString(line, "pricing", "price_details", "price");
                        if (IsMailienPrice(linePriceId))
                            return true;
                    }
                }
                return false;

            default:
                return false;
        }
    }

    private async Task ApplyEventAsync(
        IStripeTransaction tx,
        string eventId,
        string eventType,
        JsonElement obj,
        DateTimeOffset now,
        CancellationToken ct)
    {
        switch (eventType)
        {
            case "checkout.session.completed":
            {
                var customerId = GetStringOrId(obj, "customer");
                var subId = GetStringOrId(obj, "subscription");
                var uid = await ResolveUserIdAsync(tx, GetMeta(obj, "user_id"), GetString(obj, "client_reference_id"), customerId, subId, ct);
                if (uid is null)
                {
                    _logger.LogWarning("Stripe checkout.session.completed user unresolved for {EventId}", eventId);
                    return;
                }
                if (!string.IsNullOrEmpty(customerId))
                    await tx.LinkCustomerToUserAsync(uid.Value, customerId, ct);

                string? priceId = null;
                if (obj.TryGetProperty("line_items", out var liObj) && liObj.TryGetProperty("data", out var liArr) &&
                    liArr.ValueKind == JsonValueKind.Array && liArr.GetArrayLength() > 0)
                {
                    priceId = GetNestedString(liArr[0], "price", "id");
                }
                var planTier = PlanTierFromPrice(priceId);
                if (planTier == "free") planTier = "pro_monthly";
                await tx.ActivateCheckoutSubscriptionAsync(uid.Value, subId, planTier, priceId, now, ct);
                break;
            }

            case "customer.subscription.created":
            case "customer.subscription.updated":
            case "customer.subscription.deleted":
            {
                var subId = GetString(obj, "id");
                var customerId = GetStringOrId(obj, "customer");
                var uid = await ResolveUserIdAsync(tx, GetMeta(obj, "user_id"), null, customerId, subId, ct);
                if (uid is null)
                {
                    _logger.LogWarning("Stripe subscription event user unresolved for {EventId} ({EventType})", eventId, eventType);
                    return;
                }
                if (!string.IsNullOrEmpty(customerId))
                    await tx.LinkCustomerToUserAsync(uid.Value, customerId, ct);

                var (periodStart, periodEnd) = ExtractSubscriptionPeriod(obj);
                if (eventType == "customer.subscription.deleted")
                {
                    await tx.MarkSubscriptionCanceledAsync(uid.Value, subId, periodEnd, now, ct);
                    return;
                }

                var priceId = ExtractSubscriptionPriceId(obj);
                var planTier = PlanTierFromPrice(priceId);
                if (planTier == "free" && GetMeta(obj, "app") == "mailien")
                    planTier = "pro_monthly";

                var status = NormalizeSubStatus(GetString(obj, "status"));
                var cancelAtPeriodEnd = obj.TryGetProperty("cancel_at_period_end", out var cap) && cap.ValueKind == JsonValueKind.True;
                DateTimeOffset? graceUntil = null;
                if (status == "past_due")
                {
                    var baseTime = periodEnd is { } pe && pe > now ? pe : now;
                    graceUntil = baseTime.AddDays(7);
                }

                await tx.UpsertSubscriptionAsync(new SubscriptionRecord(
                    uid.Value, subId, priceId, planTier, status,
                    periodStart, periodEnd, cancelAtPeriodEnd, graceUntil, now), ct);
                break;
            }

            case "invoice.paid":
            case "invoice.payment_failed":
            {
                var customerId = GetStringOrId(obj, "customer");
                string? subId = null;
                string? metaUserId = GetMeta(obj, "user_id");
                if (obj.TryGetProperty("parent", out var parent) && parent.TryGetProperty("subscription_details", out var subDet))
                {
                    subId = GetStringOrId(subDet, "subscription");
                    metaUserId ??= GetMeta(subDet, "user_id");
                }
                if (string.IsNullOrEmpty(subId) && obj.TryGetProperty("lines", out var linesObj) &&
                    linesObj.TryGetProperty("data", out var linesArr) && linesArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var line in linesArr.EnumerateArray())
                    {
                        var candidate = GetNestedString(line, "parent", "subscription_item_details", "subscription");
                        if (!string.IsNullOrEmpty(candidate))
                        {
                            subId = candidate;
                            break;
                        }
                    }
                }

                var uid = await ResolveUserIdAsync(tx, metaUserId, null, customerId, subId, ct);
                if (uid is null)
                {
                    _logger.LogWarning("Stripe invoice event user unresolved for {EventId} ({EventType})", eventId, eventType);
                    return;
                }
                if (!string.IsNullOrEmpty(customerId))
                    await tx.LinkCustomerToUserAsync(uid.Value, customerId, ct);

                if (eventType == "invoice.payment_failed")
                {
                    await tx.MarkPaymentFailedAsync(uid.Value, subId, now, ct);
                    return;
                }

                var (pStart, pEnd) = ExtractInvoicePeriod(obj);
                await tx.MarkInvoicePaidAsync(uid.Value, subId, pStart, pEnd, now, ct);
                break;
            }
        }
    }

    private bool IsMailienPrice(string? priceId) =>
        !string.IsNullOrEmpty(priceId) &&
        (priceId == _config.StripePriceProMonthly || priceId == _config.StripePriceProAnnual);

    private string PlanTierFromPrice(string? priceId)
    {
        if (priceId == _config.StripePriceProMonthly) return "pro_monthly";
        if (priceId == _config.StripePriceProAnnual) return "pro_annual";
        return "free";
    }

    private static async Task<Guid?> ResolveUserIdAsync(
        IStripeTransaction tx,
        string? metaUserId,
        string? clientRefId,
        string? customerId,
        string? subId,
        CancellationToken ct)
    {
        foreach (var raw in new[] { metaUserId, clientRefId })
        {
            if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out var parsed) && parsed != Guid.Empty)
                return parsed;
        }
        if (!string.IsNullOrEmpty(customerId))
        {
            var found = await tx.FindUserIdByCustomerAsync(customerId, ct);
            if (found is not null) return found;
        }
        if (!string.IsNullOrEmpty(subId))
            return await tx.FindUserIdBySubscriptionAsync(subId, ct);
        return null;
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) ExtractSubscriptionPeriod(JsonElement sub)
    {
        long maxStart = 0;
        long minEnd = 0;
        if (sub.TryGetProperty("items", out var itemsObj) && itemsObj.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetProperty("current_period_start", out var s) && s.ValueKind == JsonValueKind.Number)
                {
                    var sv = s.GetInt64();
                    if (sv > maxStart) maxStart = sv;
                }
                if (item.TryGetProperty("current_period_end", out var e) && e.ValueKind == JsonValueKind.Number)
                {
                    var ev = e.GetInt64();
                    if (ev > 0 && (minEnd == 0 || ev < minEnd)) minEnd = ev;
                }
            }
        }
        return (FromUnix(maxStart), FromUnix(minEnd));
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) ExtractInvoicePeriod(JsonElement inv)
    {
        if (inv.TryGetProperty("lines", out var linesObj) && linesObj.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in arr.EnumerateArray())
            {
                if (line.TryGetProperty("period", out var period) &&
                    period.TryGetProperty("start", out var ps) && ps.ValueKind == JsonValueKind.Number &&
                    period.TryGetProperty("end", out var pe) && pe.ValueKind == JsonValueKind.Number &&
                    pe.GetInt64() > ps.GetInt64())
                {
                    return (FromUnix(ps.GetInt64()), FromUnix(pe.GetInt64()));
                }
            }
        }
        var pStart = inv.TryGetProperty("period_start", out var p1) && p1.ValueKind == JsonValueKind.Number ? p1.GetInt64() : 0;
        var pEnd = inv.TryGetProperty("period_end", out var p2) && p2.ValueKind == JsonValueKind.Number ? p2.GetInt64() : 0;
        return (FromUnix(pStart), FromUnix(pEnd));
    }

    private static string? ExtractSubscriptionPriceId(JsonElement sub)
    {
        if (sub.TryGetProperty("items", out var itemsObj) && itemsObj.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var p = GetNestedString(item, "price", "id") ?? GetNestedString(item, "plan", "id");
                if (!string.IsNullOrEmpty(p)) return p;
            }
        }
        return null;
    }

    private static string NormalizeSubStatus(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "active" => "active",
        "trialing" => "trialing",
        "past_due" => "past_due",
        "canceled" => "canceled",
        "unpaid" => "unpaid",
        _ => "inactive"
    };

    private static DateTimeOffset? FromUnix(long sec) =>
        sec > 0 ? DateTimeOffset.FromUnixTimeSeconds(sec) : null;

    private static string? GetMeta(JsonElement obj, string key) =>
        obj.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
        meta.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    private static string? GetString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static string? GetStringOrId(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var val)) return null;
        if (val.ValueKind == JsonValueKind.String) return val.GetString();
        if (val.ValueKind == JsonValueKind.Object && val.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
            return id.GetString();
        return null;
    }

    private static string? GetNestedString(JsonElement obj, params string[] path)
    {
        var cur = obj;
        foreach (var seg in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(seg, out cur))
                return null;
        }
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : null;
    }

    private sealed record CheckoutRequest(string? Plan);
}
