using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Infrastructure.MarketData;

/// <summary>
/// Deterministyczny generator notowań (tryb offline/demo/testy) - "MarketData:Provider": "Synthetic".
/// Ceny wynikają z symbolu i daty, więc są powtarzalne między uruchomieniami.
/// </summary>
public sealed class SyntheticQuoteProvider(TimeProvider time) : IQuoteProvider
{
    public string Name => "Synthetic (offline)";

    public Task<IReadOnlyList<QuoteResult>> GetQuotesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct = default)
    {
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        var list = symbols.Select(s =>
        {
            var price = PriceAt(s, today);
            var prev = PriceAt(s, today.AddDays(-1));
            return new QuoteResult(s, price, prev, price * 1.01m, price * 0.99m, 100_000, CurrencyFor(s), time.GetUtcNow().UtcDateTime,
                s, s.EndsWith(".WA", StringComparison.OrdinalIgnoreCase) ? "WSE" : "NMS",
                s.StartsWith('^') || s.Contains("WIG", StringComparison.OrdinalIgnoreCase) ? "INDEX" : s.EndsWith("=X", StringComparison.Ordinal) ? "CURRENCY" : "EQUITY");
        }).ToList();
        return Task.FromResult<IReadOnlyList<QuoteResult>>(list);
    }

    public Task<IReadOnlyList<PriceBar>> GetHistoryAsync(string symbol, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var bars = new List<PriceBar>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                continue;
            }

            bars.Add(new PriceBar(d, PriceAt(symbol, d)));
        }

        return Task.FromResult<IReadOnlyList<PriceBar>>(bars);
    }

    /// <summary>Dane syntetyczne (praca offline) - bez notowań pozasesyjnych.</summary>
    public Task<ExtendedQuote?> GetExtendedHoursQuoteAsync(string symbol, CancellationToken ct = default) => Task.FromResult<ExtendedQuote?>(null);

    /// <summary>
    /// Sesje 9:00-17:00 czasu lokalnego - ostatnia co 5 minut albo 5 ostatnich co 30 minut - od ceny z poprzedniego dnia notowań do ceny
    /// z dnia, z falowaniem; dziś do bieżącej chwili, a przed 9:00 i w weekend - ostatnia sesja.
    /// </summary>
    public Task<IntradaySeries?> GetIntradayAsync(string symbol, IntradayRange range, CancellationToken ct = default)
    {
        static DateOnly Workday(DateOnly date)
        {
            while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                date = date.AddDays(-1);
            }

            return date;
        }

        var now = time.GetLocalNow().DateTime;
        var today = DateOnly.FromDateTime(now);
        var days = new List<DateOnly> { Workday(now.Hour < 9 ? today.AddDays(-1) : today) };
        while (range == IntradayRange.Week && days.Count < 5)
        {
            days.Insert(0, Workday(days[0].AddDays(-1)));
        }

        var minutes = range == IntradayRange.Week ? 30 : 5;
        var seed = symbol.Aggregate(17, (h, c) => unchecked(h * 31 + c));
        var previousClose = PriceAt(symbol, Workday(days[0].AddDays(-1)));
        var points = new List<IntradayPoint>();
        var last = previousClose;
        foreach (var day in days)
        {
            var (open, close) = (last, PriceAt(symbol, day));
            var (start, end) = (day.ToDateTime(new TimeOnly(9, 0)), day.ToDateTime(new TimeOnly(17, 0)));
            for (var t = start; t <= end && (day != today || t <= now); t = t.AddMinutes(minutes))
            {
                var progress = (t - start).TotalMinutes / (end - start).TotalMinutes;
                var price = Math.Round((decimal)(((double)open + (double)(close - open) * progress) * (1 + Math.Sin(progress * 12 + seed % 5) * 0.004)), 2);
                var (high, low) = (Math.Max(last, price) * 1.001m, Math.Min(last, price) * 0.999m);
                points.Add(new IntradayPoint(new DateTimeOffset(t, time.LocalTimeZone.GetUtcOffset(t)).UtcDateTime, price, null, last, Math.Round(high, 2), Math.Round(low, 2)));
                last = price;
            }
        }

        return Task.FromResult<IntradaySeries?>(new IntradaySeries(points, previousClose, CurrencyFor(symbol), days[0]));
    }

    public Task<InstrumentProfile?> GetProfileAsync(string symbol, CancellationToken ct = default) => Task.FromResult<InstrumentProfile?>(null);

    public Task<IReadOnlyList<StockSplit>> GetSplitsAsync(string symbol, DateOnly from, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StockSplit>>([]);

    public Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SymbolSearchResult>>([new SymbolSearchResult(query.ToUpperInvariant(), query, "NMS", "EQUITY")]);

    private static string CurrencyFor(string symbol) =>
        symbol.EndsWith(".WA", StringComparison.OrdinalIgnoreCase) || symbol.EndsWith("PLN=X", StringComparison.OrdinalIgnoreCase) ? "PLN"
        : symbol.EndsWith(".DE", StringComparison.OrdinalIgnoreCase) ? "EUR" : "USD";

    internal static decimal PriceAt(string symbol, DateOnly date)
    {
        var seed = symbol.Aggregate(17, (h, c) => unchecked(h * 31 + c));
        var basePrice = 20 + Math.Abs(seed % 480);
        var t = date.DayNumber / 30.0;
        var wave = Math.Sin(t + seed % 7) * 0.08 + Math.Sin(t / 7 + seed % 3) * 0.15;
        var trend = (date.DayNumber - 738000) * 0.0002;
        return Math.Round((decimal)(basePrice * (1 + wave + trend)), 2);
    }
}
