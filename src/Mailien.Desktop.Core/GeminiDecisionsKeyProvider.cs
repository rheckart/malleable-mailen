namespace Mailien.Desktop;

/// <summary>
/// Thread-safe holder for the Gemini Decisions API key on Desktop.
/// Resolution order:
/// 1. Dedicated Gemini Decisions API key saved in ISecretStore (ai_api_key:gemini_decisions)
/// 2. Saved Google Gemini AI Client key in ISecretStore (ai_api_key:gemini)
/// 3. GOOGLE_GEMINI_API_KEY or GEMINI_API_KEY environment variable
/// </summary>
public sealed class GeminiDecisionsKeyProvider
{
    private readonly Lock _lock = new();
    private string? _dedicatedKey;
    private string? _geminiAiKey;

    public void SetDedicatedKey(string? key)
    {
        lock (_lock)
            _dedicatedKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    public void SetGeminiAiKey(string? key)
    {
        lock (_lock)
            _geminiAiKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    public bool HasDedicatedKey
    {
        get
        {
            lock (_lock)
                return !string.IsNullOrEmpty(_dedicatedKey);
        }
    }

    public string? GetEffectiveApiKey()
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(_dedicatedKey))
                return _dedicatedKey;
            if (!string.IsNullOrEmpty(_geminiAiKey))
                return _geminiAiKey;
        }

        var env = Environment.GetEnvironmentVariable("GOOGLE_GEMINI_API_KEY");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();

        env = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public (bool HasDedicatedKey, bool HasEffectiveKey, string Source) GetStatus()
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(_dedicatedKey))
                return (true, true, "dedicated");
            if (!string.IsNullOrEmpty(_geminiAiKey))
                return (false, true, "gemini_ai");
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GOOGLE_GEMINI_API_KEY")) ||
            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY")))
        {
            return (false, true, "env");
        }

        return (false, false, "none");
    }
}
