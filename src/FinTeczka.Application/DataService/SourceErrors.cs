namespace FinTeczka.Application.DataService;

/// <summary>Rozpoznawanie błędów źródeł danych - wspólne dla źródła danych i serwisów, które pytają dostawców wprost.</summary>
internal static class SourceErrors
{
    /// <summary>
    /// Dostawca chwilowo niedostępny (ograniczenie ruchu, błąd serwera, brak połączenia, przekroczony czas) - kolejne zapytania w tym przebiegu
    /// też by nie przeszły, a sam walor nie jest winny (bez długiej przerwy w pytaniu o niego).
    /// </summary>
    public static bool ProviderUnavailable(Exception ex) =>
        ex is HttpRequestException { StatusCode: null or System.Net.HttpStatusCode.TooManyRequests or >= System.Net.HttpStatusCode.InternalServerError }
            or TaskCanceledException or TimeoutException;
}
