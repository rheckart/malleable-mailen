namespace Mailien.AI;

public sealed class AiNotConfiguredException : InvalidOperationException
{
    public AiNotConfiguredException(string message = "AI client is not configured. Open Settings -> AI Client to configure a provider.")
        : base(message) { }
}

public static class AiProviderKind
{
    public const string None = "none";
    public const string Gemini = "gemini";
    public const string OpenAi = "openai";
    public const string OpenRouter = "openrouter";
    public const string Anthropic = "anthropic";
    public const string Ollama = "ollama";
    public const string MailienCloud = "mailien_cloud";

    public static readonly IReadOnlyList<string> All =
    [
        None,
        Gemini,
        OpenAi,
        OpenRouter,
        Anthropic,
        Ollama,
        MailienCloud
    ];

    public static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return None;
        var norm = value.Trim().ToLowerInvariant();
        return All.Contains(norm) ? norm : None;
    }

    public static string DisplayName(string? provider) => Normalize(provider) switch
    {
        Gemini => "Google Gemini",
        OpenAi => "OpenAI",
        OpenRouter => "OpenRouter",
        Anthropic => "Anthropic (Claude)",
        Ollama => "Ollama (Local)",
        MailienCloud => "Mailien Cloud Pro",
        _ => "Disabled"
    };
}

public static class AiProviderDefaults
{
    public static string DefaultModel(string? provider) => AiProviderKind.Normalize(provider) switch
    {
        AiProviderKind.Gemini => "gemini-2.5-flash",
        AiProviderKind.OpenAi => "gpt-4.1-mini",
        AiProviderKind.OpenRouter => "google/gemini-2.5-flash",
        AiProviderKind.Anthropic => "claude-sonnet-4-20250514",
        AiProviderKind.Ollama => "qwen2.5:7b",
        AiProviderKind.MailienCloud => "google/gemini-2.5-flash",
        _ => string.Empty
    };

    public static string DefaultBaseUrl(string? provider) => AiProviderKind.Normalize(provider) switch
    {
        AiProviderKind.Gemini => "https://generativelanguage.googleapis.com/v1beta",
        AiProviderKind.OpenAi => "https://api.openai.com/v1",
        AiProviderKind.OpenRouter => "https://openrouter.ai/api/v1",
        AiProviderKind.Anthropic => "https://api.anthropic.com",
        AiProviderKind.Ollama => "http://localhost:11434/v1",
        AiProviderKind.MailienCloud => "https://mailien.caballus.tech/v1",
        _ => string.Empty
    };

    public static bool RequiresApiKey(string? provider) => AiProviderKind.Normalize(provider) switch
    {
        AiProviderKind.None => false,
        AiProviderKind.Ollama => false,
        _ => true
    };
}

public sealed record AiClientConfig(
    string Provider = AiProviderKind.None,
    string Model = "",
    string BaseUrl = "",
    bool Enabled = false,
    bool HasApiKey = false);

public sealed record AiConnectionTestResult(
    bool Ok,
    string Message,
    long LatencyMs);
