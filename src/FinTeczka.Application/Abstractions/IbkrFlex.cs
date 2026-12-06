using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Flex Web Service Interactive Brokers: raport Flex Query na żądanie z tokenem
/// (https://www.interactivebrokers.com/docs/web-api/flex-web-service/introduction).
/// </summary>
public interface IIbkrFlexClient
{
    /// <summary>
    /// Zleca wygenerowanie raportu zapytania i czeka na plik (XML). Bez okresu raport obejmuje okres zapisany w zapytaniu; z okresem - podane
    /// dni (usługa przyjmuje najwyżej <see cref="FlexPeriod.MaxDays"/> dni w jednym raporcie).
    /// </summary>
    /// <exception cref="IbkrFlexException">Usługa odmówiła albo raport nie powstał na czas.</exception>
    Task<byte[]> DownloadAsync(string token, string queryId, FlexPeriod? period = null, CancellationToken ct = default);
}

/// <summary>Okres raportu Flex: dni od - do włącznie.</summary>
public sealed record FlexPeriod(DateOnly From, DateOnly To)
{
    /// <summary>Najdłuższy okres jednego raportu (jak „Custom Date Range” w Client Portal).</summary>
    public const int MaxDays = 365;

    public int Days => To.DayNumber - From.DayNumber + 1;

    /// <summary>
    /// Zakres pocięty na raporty: po roku kalendarzowym, a rok przestępny (366 dni) w dwóch częściach - kolejne części przylegają do siebie,
    /// więc razem dają ciągłą historię.
    /// </summary>
    public static IReadOnlyList<FlexPeriod> Split(DateOnly from, DateOnly to)
    {
        var parts = new List<FlexPeriod>();
        for (var start = from; start <= to;)
        {
            var end = new[] { to, new DateOnly(start.Year, 12, 31), start.AddDays(MaxDays - 1) }.Min();
            parts.Add(new FlexPeriod(start, end));
            start = end.AddDays(1);
        }

        return parts;
    }
}

/// <summary>Odmowa albo błąd usługi Flex - komunikat dla użytkownika (bez tokenu) i kod błędu usługi, gdy go podała.</summary>
public sealed class IbkrFlexException(string message, int? code = null, bool permanent = false) : DomainException(message)
{
    public int? Code { get; } = code;

    /// <summary>Ponowienie nic nie da bez zmiany ustawień (token wygasł albo jest błędny, zły numer zapytania, ograniczenie adresów IP).</summary>
    public bool IsPermanent { get; } = permanent;
}
