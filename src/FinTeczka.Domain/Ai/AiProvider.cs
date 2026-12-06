namespace FinTeczka.Domain.Ai;

/// <summary>Dostawca modelu AI, do którego trafia analiza waloru - z kluczem API użytkownika (każdy ma własny).</summary>
public enum AiProvider
{
    /// <summary>Claude (Anthropic) - Messages API.</summary>
    Anthropic = 0,
    /// <summary>OpenAI - Chat Completions API.</summary>
    OpenAi = 1,
    /// <summary>Gemini (Google) - Gemini API (generateContent).</summary>
    Gemini = 2,
    /// <summary>Inny serwer zgodny z API OpenAI pod podanym adresem (OpenRouter, Mistral, DeepSeek, Groq, xAI, Ollama, LM Studio…).</summary>
    OpenAiCompatible = 3,
}

/// <summary>Dokładność analizy (wysiłek modelu Claude): szybsza i tańsza albo dokładniejsza - więcej myślenia i tokenów.</summary>
public enum AiEffort
{
    /// <summary>Wysiłek „high” - domyślnie.</summary>
    Thorough = 0,
    /// <summary>Wysiłek „medium”.</summary>
    Fast = 1,
}

public static class AiProviders
{
    public static string DisplayName(this AiEffort effort) => effort == AiEffort.Fast ? "Szybka (mniej tokenów)" : "Dokładna";

    /// <summary>Wartość parametru effort w Messages API.</summary>
    public static string ApiValue(this AiEffort effort) => effort == AiEffort.Fast ? "medium" : "high";

    public static IReadOnlyList<AiProvider> All { get; } = [AiProvider.Anthropic, AiProvider.OpenAi, AiProvider.Gemini, AiProvider.OpenAiCompatible];

    public static string DisplayName(this AiProvider provider) => provider switch
    {
        AiProvider.Anthropic => "Claude (Anthropic)",
        AiProvider.OpenAi => "OpenAI",
        AiProvider.Gemini => "Gemini (Google)",
        AiProvider.OpenAiCompatible => "Inny zgodny z OpenAI",
        _ => provider.ToString(),
    };

    /// <summary>
    /// Model proponowany po wyborze dostawcy - najlepszy ogólnie dostępny według dokumentacji dostawców (listopad 2026); listę modeli dostępnych
    /// dla klucza pobiera przycisk w Ustawieniach. Serwer zgodny z OpenAI nie ma domyślnego modelu.
    /// </summary>
    public static string DefaultModel(this AiProvider provider) => provider switch
    {
        AiProvider.Anthropic => "claude-opus-5-5",
        AiProvider.OpenAi => "gpt-6-astra",
        AiProvider.Gemini => "gemini-4-argon",
        _ => string.Empty,
    };

    /// <summary>Strona, na której dostawca wydaje klucze API (do podpowiedzi w Ustawieniach).</summary>
    public static string? KeyPage(this AiProvider provider) => provider switch
    {
        AiProvider.Anthropic => "https://platform.claude.com/settings/keys",
        AiProvider.OpenAi => "https://platform.openai.com/api-keys",
        AiProvider.Gemini => "https://aistudio.google.com/apikey",
        _ => null,
    };

    /// <summary>Czy dostawca wymaga klucza - serwer zgodny z OpenAI (np. Ollama w sieci domowej) może działać bez niego.</summary>
    public static bool RequiresKey(this AiProvider provider) => provider != AiProvider.OpenAiCompatible;
}
