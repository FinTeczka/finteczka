using System.Text.Json;
using FinTeczka.Domain.Ai;

namespace FinTeczka.Application.Abstractions;

/// <summary>Połączenie z dostawcą AI z ustawień użytkownika - klucz jest w pamięci tylko na czas zapytania.</summary>
public sealed record AiConnection(AiProvider Provider, string? ApiKey, string Model, string? BaseUrl = null, AiEffort Effort = AiEffort.Thorough);

/// <summary>
/// Zapytanie do modelu: instrukcja systemowa, treść (dane i zadanie) oraz schemat JSON odpowiedzi - wymuszany przez dostawcę, gdy to umie,
/// a w pozostałych przypadkach opisany w instrukcji. Limit tokenów odpowiedzi null - domyślny klienta dla dostawcy (Claude z myśleniem ma większy).
/// </summary>
public sealed record AiRequest(
    AiConnection Connection,
    string SystemPrompt,
    string UserPrompt,
    string SchemaName,
    JsonElement Schema,
    int? MaxOutputTokens = null);

/// <summary>Odpowiedź modelu: tekst (JSON w ustalonym formacie albo zwykły tekst), model, który odpowiedział, i zużyte tokeny.</summary>
public sealed record AiCompletion(string Text, string Model, int InputTokens, int OutputTokens);

public sealed record AiModelInfo(string Id, string? DisplayName);

public enum AiFailure
{
    /// <summary>Klucz odrzucony (401).</summary>
    InvalidKey,
    /// <summary>Klucz bez dostępu do modelu albo funkcji (403).</summary>
    NoAccess,
    /// <summary>Brak środków na koncie u dostawcy (402, wyczerpany limit kwoty).</summary>
    NoCredit,
    /// <summary>Nie ma takiego modelu albo nie jest dostępny dla klucza (404).</summary>
    ModelNotFound,
    /// <summary>Za dużo zapytań (429).</summary>
    RateLimited,
    /// <summary>Dostawca chwilowo przeciążony (529, 503).</summary>
    Overloaded,
    /// <summary>Model odmówił odpowiedzi (zasady bezpieczeństwa dostawcy).</summary>
    Refused,
    /// <summary>Odpowiedź ucięta na limicie długości.</summary>
    Truncated,
    /// <summary>Dostawca odrzucił zapytanie (400) - np. parametr nieobsługiwany przez wybrany model.</summary>
    BadRequest,
    ServerError,
    Network,
    Timeout,
    /// <summary>Odpowiedź w nieoczekiwanym formacie.</summary>
    InvalidResponse,
}

/// <summary>Błąd zapytania do dostawcy AI - komunikat po polsku do pokazania użytkownikowi, nigdy z kluczem API.</summary>
public sealed class AiClientException(AiFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public AiFailure Failure { get; } = failure;
}

/// <summary>Klient modeli AI (Claude, OpenAI, Gemini, serwery zgodne z OpenAI) - zapytania z kluczem użytkownika.</summary>
public interface IAiClient
{
    Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken ct = default);

    /// <summary>Modele dostępne dla klucza (do wyboru w Ustawieniach) - zarazem bezpłatne sprawdzenie klucza.</summary>
    Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(AiConnection connection, CancellationToken ct = default);
}

/// <summary>Zapisane analizy walorów przez AI (pytanie i odpowiedź szyfrowane kluczem profilu właściciela).</summary>
public interface IAiAnalysisRepository
{
    /// <summary>Analizy właściciela dla waloru - od najnowszej.</summary>
    Task<IReadOnlyList<AiAnalysis>> GetForInstrumentAsync(Guid ownerId, Guid instrumentId, CancellationToken ct = default);
    Task<AiAnalysis?> GetAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    /// <summary>Dodaje analizę i usuwa najstarsze analizy właściciela dla tego waloru ponad <paramref name="keepPerInstrument"/>.</summary>
    Task AddAsync(AiAnalysis analysis, int keepPerInstrument, CancellationToken ct = default);
    Task DeleteAsync(Guid ownerId, Guid id, CancellationToken ct = default);
    /// <summary>Usunięcie waloru z katalogu - analizy wszystkich użytkowników.</summary>
    Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Scalenie walorów - analizy przechodzą na walor docelowy.</summary>
    Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default);
}
