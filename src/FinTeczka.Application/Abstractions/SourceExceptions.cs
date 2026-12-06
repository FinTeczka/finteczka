using System.Net;

namespace FinTeczka.Application.Abstractions;

/// <summary>Źródło danych odrzuciło klucz API (odpowiedź 401 albo 403) - poprawia go administrator w Ustawieniach.</summary>
public sealed class ApiKeyRejectedException(string provider, HttpStatusCode status)
    : HttpRequestException($"{provider}: klucz odrzucony (odpowiedź {(int)status})", null, status)
{
    public string Provider { get; } = provider;
}

/// <summary>
/// Wyczerpany zapas zapytań w okresie limitu klucza (np. miesięcznym) - program przestaje pytać, zanim źródło zablokuje klucz do końca
/// okresu. Kod 429, więc przebiegi zadań kończą się jak po ograniczeniu ruchu u źródła.
/// </summary>
public sealed class ApiQuotaExhaustedException(string message) : HttpRequestException(message, null, HttpStatusCode.TooManyRequests);
