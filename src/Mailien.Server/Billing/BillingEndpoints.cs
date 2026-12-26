using System.Text;
using System.Text.Json;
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

public sealed class LiveStripeGateway(string secretKey) : IStripeGateway
{
    readonly StripeClient client = new(secretKey);

    public async Task<string> CreateCustomerAsync(string email, Guid userId, CancellationToken ct = default)
    {
        var svc = new CustomerService(client);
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
        var svc = new SessionService(client);
        var session = await svc.CreateAsync(options, cancellationToken: ct);
        return session.Url;
    }

    public async Task<string> CreatePortalSessionAsync(Stripe.BillingPortal.SessionCreateOptions options, CancellationToken ct = default)
    {
        var svc = new Stripe.BillingPortal.SessionService(client);
        var session = await svc.CreateAsync(options, cancellationToken: ct);
        return session.Url;
    }
}

public sealed class BillingEndpoints(
    ICloudStore store,
    IStripeGateway gateway,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<BillingEndpoints> logger)
{
    public const int MaxBillingBodyBytes = 4 * 1024;
    public const int MaxWebhookBodyBytes = 1 << 20;
    public const int WebhookToleranceSec = 300;

    readonly ICloudStore store = store;
    readonly IStripeGateway gateway = gateway;
    readonly ServerConfig config = config;
    readonly TimeProvider timeProvider = timeProvider;
    readonly ILogger<BillingEndpoints> logger = logger;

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

        string? priceId = req.Plan?.Trim() switch
        {
            "pro_monthly" => this.config.StripePriceProMonthly,
            "pro_annual" => this.config.StripePriceProAnnual,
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
            (user, _) = await this.store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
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
                string createdId = await this.gateway.CreateCustomerAsync(user.Email, user.Id, ctx.RequestAborted);
                customerId = await this.store.SetUserStripeCustomerIdAsync(user.Id, createdId, ctx.RequestAborted);
            }
            catch (Exception ex)
            {
                this.logger.LogError(ex, "Stripe create customer failed for {UserId}", user.Id);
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
            SuccessUrl = $"{this.config.WebBaseUrl}/billing/success?session_id={{CHECKOUT_SESSION_ID}}",
            CancelUrl = $"{this.config.WebBaseUrl}/billing/cancel"
        };

        if (this.config.StripeManagedPayments)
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
            checkoutUrl = await this.gateway.CreateCheckoutSessionAsync(options, ctx.RequestAborted);
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Stripe create checkout session failed for {UserId}", user.Id);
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
            (user, _) = await this.store.GetUserAndSubscriptionAsync(userId.Value, ctx.RequestAborted);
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
            string portalUrl = await this.gateway.CreatePortalSessionAsync(new Stripe.BillingPortal.SessionCreateOptions
            {
                Customer = user.StripeCustomerId,
                Configuration = this.config.StripePortalConfigId,
                ReturnUrl = $"{this.config.WebBaseUrl}/billing/done"
            }, ctx.RequestAborted);

            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new Dictionary<string, string>
            {
                ["portal_url"] = portalUrl
            });
        }
        catch (Exception ex)
        {
            this.logger.LogError(ex, "Stripe create portal session failed for {UserId}", user.Id);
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

        string rawJson = Encoding.UTF8.GetString(rawBytes);
        string sigHeader = ctx.Request.Headers["Stripe-Signature"].ToString();

        Event stripeEvent;
        try
        {
            stripeEvent = EventUtility.ConstructEvent(
                rawJson,
                sigHeader,
                this.config.StripeWebhookSecret,
                tolerance: WebhookToleranceSec,
                throwOnApiVersionMismatch: false);
        }
        catch (Exception ex)
        {
            this.logger.LogWarning(ex, "Stripe webhook signature verification failed.");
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

            var now = this.timeProvider.GetUtcNow();
            _ = await this.store.ApplyStripeWebhookEventAsync(
                stripeEvent.Id,
                stripeEvent.Type,
                tx => ApplyEventAsync(tx, stripeEvent.Id, stripeEvent.Type, objElem, now, ctx.RequestAborted),
                ctx.RequestAborted);

            await HttpJsonHelper.WriteJsonAsync(ctx, StatusCodes.Status200OK, new { received = true });
        }
    }

    bool IsMailienScopedEvent(string eventType, JsonElement obj) =>
        GetMeta(obj, "app") == "mailien" || eventType switch
        {
            "checkout.session.completed" => IsMailienCheckoutEvent(obj),
            "customer.subscription.created" or "customer.subscription.updated" or "customer.subscription.deleted" => IsMailienSubscriptionEvent(obj),
            "invoice.paid" or "invoice.payment_failed" => IsMailienInvoiceEvent(obj),
            _ => false
        };

    bool IsMailienCheckoutEvent(JsonElement obj) =>
        TryGetDataArray(obj, "line_items", out var liArr)
        && liArr.EnumerateArray().Any(li => IsMailienPrice(GetNestedString(li, "price", "id")));

    bool IsMailienSubscriptionEvent(JsonElement obj) =>
        TryGetDataArray(obj, "items", out var itemsArr)
        && itemsArr.EnumerateArray().Any(item =>
            IsMailienPrice(GetNestedString(item, "price", "id"))
            || IsMailienPrice(GetNestedString(item, "plan", "id")));

    bool IsMailienInvoiceEvent(JsonElement obj)
    {
        if (obj.TryGetProperty("parent", out var parent)
            && parent.TryGetProperty("subscription_details", out var subDet)
            && GetMeta(subDet, "app") == "mailien")
        {
            return true;
        }

        return TryGetDataArray(obj, "lines", out var linesArr)
            && linesArr.EnumerateArray().Any(line =>
                GetMeta(line, "app") == "mailien"
                || IsMailienPrice(GetNestedString(line, "pricing", "price_details", "price")));
    }

    static bool TryGetDataArray(JsonElement obj, string propertyName, out JsonElement dataArray)
    {
        if (obj.TryGetProperty(propertyName, out var container)
            && container.TryGetProperty("data", out dataArray)
            && dataArray.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        dataArray = default;
        return false;
    }

    Task ApplyEventAsync(
        IStripeTransaction tx,
        string eventId,
        string eventType,
        JsonElement obj,
        DateTimeOffset now,
        CancellationToken ct) => eventType switch
        {
            "checkout.session.completed" => ApplyCheckoutCompletedAsync(tx, eventId, obj, now, ct),
            "customer.subscription.created" or "customer.subscription.updated" or "customer.subscription.deleted"
                => ApplySubscriptionEventAsync(tx, eventId, eventType, obj, now, ct),
            "invoice.paid" or "invoice.payment_failed"
                => ApplyInvoiceEventAsync(tx, eventId, eventType, obj, now, ct),
            _ => Task.CompletedTask
        };

    async Task ApplyCheckoutCompletedAsync(
        IStripeTransaction tx,
        string eventId,
        JsonElement obj,
        DateTimeOffset now,
        CancellationToken ct)
    {
        string? customerId = GetStringOrId(obj, "customer");
        string? subId = GetStringOrId(obj, "subscription");
        var uid = await ResolveUserIdAsync(tx, GetMeta(obj, "user_id"), GetString(obj, "client_reference_id"), customerId, subId, ct);
        if (uid is null)
        {
            this.logger.LogWarning("Stripe checkout.session.completed user unresolved for {EventId}", eventId);
            return;
        }
        if (!string.IsNullOrEmpty(customerId))
            await tx.LinkCustomerToUserAsync(uid.Value, customerId, ct);

        string? priceId = TryGetDataArray(obj, "line_items", out var liArr) && liArr.GetArrayLength() > 0
            ? GetNestedString(liArr[0], "price", "id")
            : null;
        string planTier = PlanTierFromPrice(priceId);
        if (planTier == "free")
            planTier = "pro_monthly";
        await tx.ActivateCheckoutSubscriptionAsync(uid.Value, subId, planTier, priceId, now, ct);
    }

    async Task ApplySubscriptionEventAsync(
        IStripeTransaction tx,
        string eventId,
        string eventType,
        JsonElement obj,
        DateTimeOffset now,
        CancellationToken ct)
    {
        string? subId = GetString(obj, "id");
        string? customerId = GetStringOrId(obj, "customer");
        var uid = await ResolveUserIdAsync(tx, GetMeta(obj, "user_id"), null, customerId, subId, ct);
        if (uid is null)
        {
            this.logger.LogWarning("Stripe subscription event user unresolved for {EventId} ({EventType})", eventId, eventType);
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

        string? priceId = ExtractSubscriptionPriceId(obj);
        string planTier = PlanTierFromPrice(priceId);
        if (planTier == "free" && GetMeta(obj, "app") == "mailien")
            planTier = "pro_monthly";

        string status = NormalizeSubStatus(GetString(obj, "status"));
        bool cancelAtPeriodEnd = obj.TryGetProperty("cancel_at_period_end", out var cap) && cap.ValueKind == JsonValueKind.True;
        DateTimeOffset? graceUntil = status == "past_due"
            ? (periodEnd is { } pe && pe > now ? pe : now).AddDays(7)
            : null;

        await tx.UpsertSubscriptionAsync(new SubscriptionRecord(
            uid.Value, subId, priceId, planTier, status,
            periodStart, periodEnd, cancelAtPeriodEnd, graceUntil, now), ct);
    }

    async Task ApplyInvoiceEventAsync(
        IStripeTransaction tx,
        string eventId,
        string eventType,
        JsonElement obj,
        DateTimeOffset now,
        CancellationToken ct)
    {
        string? customerId = GetStringOrId(obj, "customer");
        var (subId, metaUserId) = ExtractInvoiceSubscriptionContext(obj);
        var uid = await ResolveUserIdAsync(tx, metaUserId, null, customerId, subId, ct);
        if (uid is null)
        {
            this.logger.LogWarning("Stripe invoice event user unresolved for {EventId} ({EventType})", eventId, eventType);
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
    }

    static (string? SubId, string? MetaUserId) ExtractInvoiceSubscriptionContext(JsonElement obj)
    {
        string? subId = null;
        string? metaUserId = GetMeta(obj, "user_id");
        if (obj.TryGetProperty("parent", out var parent) && parent.TryGetProperty("subscription_details", out var subDet))
        {
            subId = GetStringOrId(subDet, "subscription");
            metaUserId ??= GetMeta(subDet, "user_id");
        }

        if (string.IsNullOrEmpty(subId) && TryGetDataArray(obj, "lines", out var linesArr))
        {
            subId = linesArr.EnumerateArray()
                .Select(line => GetNestedString(line, "parent", "subscription_item_details", "subscription"))
                .FirstOrDefault(candidate => !string.IsNullOrEmpty(candidate));
        }

        return (subId, metaUserId);
    }

    bool IsMailienPrice(string? priceId) =>
        !string.IsNullOrEmpty(priceId) &&
        (priceId == this.config.StripePriceProMonthly || priceId == this.config.StripePriceProAnnual);

    string PlanTierFromPrice(string? priceId)
    {
        if (priceId == this.config.StripePriceProMonthly) return "pro_monthly";
        return priceId == this.config.StripePriceProAnnual ? "pro_annual" : "free";
    }

    static async Task<Guid?> ResolveUserIdAsync(
        IStripeTransaction tx,
        string? metaUserId,
        string? clientRefId,
        string? customerId,
        string? subId,
        CancellationToken ct)
    {
        foreach (string? raw in new[] { metaUserId, clientRefId })
        {
            if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out var parsed) && parsed != Guid.Empty)
                return parsed;
        }
        if (!string.IsNullOrEmpty(customerId))
        {
            var found = await tx.FindUserIdByCustomerAsync(customerId, ct);
            if (found is not null) return found;
        }
        return !string.IsNullOrEmpty(subId) ? await tx.FindUserIdBySubscriptionAsync(subId, ct) : null;
    }

    static (DateTimeOffset? Start, DateTimeOffset? End) ExtractSubscriptionPeriod(JsonElement sub)
    {
        long maxStart = 0;
        long minEnd = 0;
        if (sub.TryGetProperty("items", out var itemsObj) && itemsObj.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetProperty("current_period_start", out var s) && s.ValueKind == JsonValueKind.Number)
                {
                    long sv = s.GetInt64();
                    if (sv > maxStart) maxStart = sv;
                }
                if (item.TryGetProperty("current_period_end", out var e) && e.ValueKind == JsonValueKind.Number)
                {
                    long ev = e.GetInt64();
                    if (ev > 0 && (minEnd == 0 || ev < minEnd)) minEnd = ev;
                }
            }
        }
        return (FromUnix(maxStart), FromUnix(minEnd));
    }

    static (DateTimeOffset? Start, DateTimeOffset? End) ExtractInvoicePeriod(JsonElement inv)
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
        long pStart = inv.TryGetProperty("period_start", out var p1) && p1.ValueKind == JsonValueKind.Number ? p1.GetInt64() : 0;
        long pEnd = inv.TryGetProperty("period_end", out var p2) && p2.ValueKind == JsonValueKind.Number ? p2.GetInt64() : 0;
        return (FromUnix(pStart), FromUnix(pEnd));
    }

    static string? ExtractSubscriptionPriceId(JsonElement sub)
    {
        if (sub.TryGetProperty("items", out var itemsObj) && itemsObj.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string? p = GetNestedString(item, "price", "id") ?? GetNestedString(item, "plan", "id");
                if (!string.IsNullOrEmpty(p)) return p;
            }
        }
        return null;
    }

    static string NormalizeSubStatus(string? s) => s?.Trim().ToLowerInvariant() switch
    {
        "active" => "active",
        "trialing" => "trialing",
        "past_due" => "past_due",
        "canceled" => "canceled",
        "unpaid" => "unpaid",
        _ => "inactive"
    };

    static DateTimeOffset? FromUnix(long sec) =>
        sec > 0 ? DateTimeOffset.FromUnixTimeSeconds(sec) : null;

    static string? GetMeta(JsonElement obj, string key) =>
        obj.TryGetProperty("metadata", out var meta) && meta.ValueKind == JsonValueKind.Object &&
        meta.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;

    static string? GetString(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    static string? GetStringOrId(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var val)) return null;
        if (val.ValueKind == JsonValueKind.String) return val.GetString();
        return val.ValueKind == JsonValueKind.Object && val.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
    }

    static string? GetNestedString(JsonElement obj, params string[] path)
    {
        var cur = obj;
        foreach (string seg in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(seg, out cur))
                return null;
        }
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : null;
    }

    sealed record CheckoutRequest(string? Plan);
}
