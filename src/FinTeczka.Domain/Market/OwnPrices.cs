using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Market;

/// <summary>Własny kurs użytkownika na dzień (Opis.txt pkt 83) - zamknięcie w walucie waloru w jego widoku.</summary>
public sealed record OwnPrice(DateOnly Date, decimal Close);

/// <summary>
/// Własne kursy nałożone na notowania: dzień z własnym kursem ma jego zamknięcie (świeca płaska, bez wolumenu), dzień bez notowań zostaje dopisany.
/// Działa tylko w widoku autora - wspólna historia waloru się nie zmienia.
/// </summary>
public static class OwnPrices
{
    public static IReadOnlyList<PricePoint> Merge(Guid instrumentId, IReadOnlyList<PricePoint> history, IReadOnlyList<OwnPrice> own, DateOnly? from = null)
    {
        var applied = own.Where(p => from is null || p.Date >= from).ToList();
        if (applied.Count == 0)
        {
            return history;
        }

        var byDate = history.ToDictionary(p => p.Date);
        foreach (var price in applied)
        {
            byDate[price.Date] = new PricePoint
            {
                InstrumentId = instrumentId, Date = price.Date, Close = price.Close, Open = price.Close, High = price.Close, Low = price.Close,
            };
        }

        return byDate.Values.OrderBy(p => p.Date).ToList();
    }

    /// <summary>
    /// Kurs bieżący z własnych kursów: ostatni własny, o ile nie jest starszy od notowania (z dnia notowania - własny ma pierwszeństwo).
    /// Poprzednie zamknięcie: wcześniejszy własny kurs, a bez niego - notowanie sprzed własnego dnia. Null - zostaje notowanie.
    /// </summary>
    public static (decimal Price, decimal? PreviousClose, DateOnly Date)? Current(IReadOnlyList<OwnPrice> own, decimal? lastPrice, decimal? previousClose,
        DateOnly? lastPriceDate)
    {
        if (own.Count == 0)
        {
            return null;
        }

        var latest = own.MaxBy(p => p.Date)!;
        if (lastPriceDate is { } quoted && quoted > latest.Date)
        {
            return null;
        }

        var earlierOwn = own.Where(p => p.Date < latest.Date).MaxBy(p => p.Date)?.Close;
        var previous = earlierOwn ?? (lastPriceDate is { } date && date < latest.Date ? lastPrice : previousClose);
        return (latest.Close, previous, latest.Date);
    }
}
