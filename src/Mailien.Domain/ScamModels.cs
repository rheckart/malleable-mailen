using System.Text.Json.Serialization;

namespace Mailien.Domain;

public sealed record ScamContext
{
    [JsonPropertyName("from_name")]
    public string FromName { get; init; } = string.Empty;

    [JsonPropertyName("from_email")]
    public string FromEmail { get; init; } = string.Empty;

    [JsonPropertyName("reply_to")]
    public string ReplyTo { get; init; } = string.Empty;

    [JsonPropertyName("return_path")]
    public string ReturnPath { get; init; } = string.Empty;

    [JsonPropertyName("auth_results")]
    public string AuthResults { get; init; } = string.Empty;

    [JsonPropertyName("subject")]
    public string Subject { get; init; } = string.Empty;

    [JsonPropertyName("is_established_correspondent")]
    public bool IsEstablishedCorrespondent { get; init; }

    [JsonPropertyName("known_contact_emails_for_display_name")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? KnownContactEmailsForDisplayName { get; init; }

    [JsonPropertyName("local_heuristic_score")]
    public int LocalHeuristicScore { get; init; }

    [JsonPropertyName("local_heuristic_flags")]
    public IReadOnlyList<string> LocalHeuristicFlags { get; init; } = [];

    [JsonPropertyName("link_hosts")]
    public IReadOnlyList<string> LinkHosts { get; init; } = [];

    [JsonPropertyName("body_text")]
    public string BodyText { get; init; } = string.Empty;
}

public sealed record AiVerdict(
    [property: JsonPropertyName("verdict")] string Verdict,
    [property: JsonPropertyName("confidence")] double Confidence,
    [property: JsonPropertyName("red_flags")] IReadOnlyList<string> RedFlags,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("model")] string Model);

public sealed record AiUsageMonthlyRecord(
    Guid UserId,
    string PeriodYm,
    int RequestsCount,
    long InputTokens,
    long OutputTokens,
    long EstimatedCostMicroUsd,
    DateTimeOffset UpdatedAt);
