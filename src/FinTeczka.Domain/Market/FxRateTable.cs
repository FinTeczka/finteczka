using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Market;

/// <summary>Dostęp do kursów walut (PLN za 1 jednostkę) - używany przez kalkulatory domenowe.</summary>
public interface IFxRateLookup
{
    /// <summary>Kurs z danego dnia albo z ostatniej publikacji przed nim (wycena).</summary>
    FxQuote? GetRateOnOrBefore(string currency, DateOnly date);

    /// <summary>
    /// Kurs z ostatniego dnia roboczego poprzedzającego <paramref name="date"/>
    /// (art. 11a ust. 1 ustawy o PIT - przeliczenie przychodów i kosztów), wyznaczanego kalendarzem
    /// <see cref="HolidayCalendars.IsNbpTaxRateDay"/>. Null, gdy kursu z tego dnia brak w danych
    /// (luka w pobranych kursach) - zamiast po cichu brać kurs sprzed kilku dni.
    /// </summary>
    FxQuote? GetRateBefore(string currency, DateOnly date);
}

public readonly record struct FxQuote(string Currency, DateOnly Date, decimal Rate);

/// <summary>Kursy w pamięci, posortowane per waluta - wyszukiwanie binarne.</summary>
public sealed class FxRateTable : IFxRateLookup
{
    /// <summary>Ile dni wstecz szukamy kursu (długie weekendy, święta).</summary>
    public const int MaxLookbackDays = 14;

    private readonly Dictionary<string, (DateOnly[] Dates, decimal[] Rates)> _series;

    public FxRateTable(IEnumerable<FxRate> rates)
    {
        _series = rates
            .GroupBy(r => Common.Currencies.Normalize(r.Currency))
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var ordered = g.GroupBy(r => r.Date).Select(x => x.First()).OrderBy(r => r.Date).ToArray();
                    return (ordered.Select(r => r.Date).ToArray(), ordered.Select(r => r.Rate).ToArray());
                });
    }

    public static FxRateTable Empty { get; } = new([]);

    public IEnumerable<string> AvailableCurrencies => _series.Keys;

    public FxQuote? GetRateOnOrBefore(string currency, DateOnly date) => Find(currency, date, inclusive: true);

    public FxQuote? GetRateBefore(string currency, DateOnly date) => Find(currency, date, inclusive: false);

    public FxQuote? Latest(string currency)
    {
        var c = Common.Currencies.Normalize(currency);
        if (c == Common.Currencies.Pln)
        {
            return new FxQuote(c, DateOnly.FromDateTime(DateTime.Today), 1m);
        }

        return _series.TryGetValue(c, out var s) && s.Dates.Length > 0
            ? new FxQuote(c, s.Dates[^1], s.Rates[^1])
            : null;
    }

    private FxQuote? Find(string currency, DateOnly date, bool inclusive)
    {
        var c = Common.Currencies.Normalize(currency);
        if (c == Common.Currencies.Pln)
        {
            return new FxQuote(c, inclusive ? date : date.AddDays(-1), 1m);
        }

        if (!_series.TryGetValue(c, out var s) || s.Dates.Length == 0)
        {
            return null;
        }

        var target = inclusive ? date : LastTaxRateDay(date);
        var idx = Array.BinarySearch(s.Dates, target);
        if (!inclusive)
        {
            // Podatki: kurs dokładnie z dnia wyznaczonego kalendarzem, niezależnie od innych zapisanych dni - brak go
            // w danych (luka w pobranych kursach) daje null zamiast kursu sprzed kilku dni.
            return idx >= 0 ? new FxQuote(c, target, s.Rates[idx]) : null;
        }

        if (idx < 0)
        {
            idx = ~idx - 1;
        }

        if (idx < 0)
        {
            return null;
        }

        var found = s.Dates[idx];
        return target.DayNumber - found.DayNumber > MaxLookbackDays ? null : new FxQuote(c, found, s.Rates[idx]);
    }

    /// <summary>Ostatni dzień przed <paramref name="date"/>, z którego kurs NBP służy do przeliczeń podatkowych.</summary>
    private static DateOnly LastTaxRateDay(DateOnly date)
    {
        var d = date.AddDays(-1);
        while (!HolidayCalendars.IsNbpTaxRateDay(d))
        {
            d = d.AddDays(-1);
        }

        return d;
    }
}
