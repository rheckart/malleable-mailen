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
    readonly Lock syncLock = new();
    string? dedicatedKey;
    string? geminiAiKey;

    public void SetDedicatedKey(string? key)
    {
        lock (syncLock)
            dedicatedKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    public void SetGeminiAiKey(string? key)
    {
        lock (syncLock)
            geminiAiKey = string.IsNullOrWhiteSpace(key) ? null : key.Trim();
    }

    public bool HasDedicatedKey
    {
        get
        {
            lock (syncLock)
                return !string.IsNullOrEmpty(dedicatedKey);
        }
    }

    public string? GetEffectiveApiKey()
    {
        lock (syncLock)
        {
            if (!string.IsNullOrEmpty(dedicatedKey))
                return dedicatedKey;
            if (!string.IsNullOrEmpty(geminiAiKey))
                return geminiAiKey;
        }

        string? env = Environment.GetEnvironmentVariable("GOOGLE_GEMINI_API_KEY");
        if (!string.IsNullOrWhiteSpace(env))
            return env.Trim();

        env = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    public (bool HasDedicatedKey, bool HasEffectiveKey, string Source) GetStatus()
    {
        lock (syncLock)
        {
            if (!string.IsNullOrEmpty(dedicatedKey))
                return (true, true, "dedicated");
            if (!string.IsNullOrEmpty(geminiAiKey))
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
