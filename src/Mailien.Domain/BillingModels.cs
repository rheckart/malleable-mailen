namespace Mailien.Domain;

public sealed record SubscriptionRecord(
    Guid UserId,
    string? StripeSubscriptionId,
    string? StripePriceId,
    string PlanTier,
    string Status,
    DateTimeOffset? CurrentPeriodStart,
    DateTimeOffset? CurrentPeriodEnd,
    bool CancelAtPeriodEnd,
    DateTimeOffset? GraceUntil,
    DateTimeOffset UpdatedAt);

public static class EntitlementEvaluator
{
    private static readonly TimeSpan ReadOnlyGraceAfterCancel = TimeSpan.FromDays(30);

    public static SubscriptionRecord SelfHostedSubscription(Guid userId) => new(
        UserId: userId,
        StripeSubscriptionId: null,
        StripePriceId: null,
        PlanTier: "self_hosted",
        Status: "active",
        CurrentPeriodStart: null,
        CurrentPeriodEnd: null,
        CancelAtPeriodEnd: false,
        GraceUntil: null,
        UpdatedAt: DateTimeOffset.MinValue);

    public static bool CanUseAi(SubscriptionRecord sub, DateTimeOffset now) => sub.Status switch
    {
        "active" or "trialing" => true,
        "past_due" => sub.GraceUntil is { } grace && now < grace,
        _ => false
    };

    public static bool CanWriteSync(SubscriptionRecord sub, DateTimeOffset now) =>
        CanUseAi(sub, now);

    public static bool CanReadSync(SubscriptionRecord sub, DateTimeOffset now)
    {
        if (CanWriteSync(sub, now))
            return true;

        if (sub.Status is "canceled" or "unpaid" or "past_due")
        {
            var anchor = LatestTimestamp(sub.GraceUntil, sub.CurrentPeriodEnd, sub.UpdatedAt == DateTimeOffset.MinValue ? null : sub.UpdatedAt);
            if (anchor is null)
                return false;

            return now < anchor.Value.Add(ReadOnlyGraceAfterCancel);
        }

        return false;
    }

    private static DateTimeOffset? LatestTimestamp(params DateTimeOffset?[] candidates)
    {
        DateTimeOffset? best = null;
        foreach (var t in candidates)
        {
            if (t is { } value && value != DateTimeOffset.MinValue && (best is null || value > best.Value))
                best = value;
        }
        return best;
    }
}
