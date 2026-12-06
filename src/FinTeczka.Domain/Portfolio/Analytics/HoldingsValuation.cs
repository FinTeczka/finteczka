using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Posiadany instrument wyceniony na dzień (z partii FIFO).</summary>
public sealed record HoldingValue(Guid InstrumentId, decimal Quantity, decimal ValueInCurrency, decimal FxRate, decimal CostPln)
{
    public decimal ValuePln => ValueInCurrency * FxRate;
}

/// <summary>Dane do wyceny portfela na dowolny dzień: ceny z historii, kursy NBP, wartość obligacji skarbowych.</summary>
public sealed class ValuationSource(
    IReadOnlyDictionary<Guid, Instrument> instruments,
    IFxRateLookup fx,
    Func<Guid, DateOnly, decimal?> unitPrice,
    Func<Guid, DateOnly, DateOnly, decimal?>? lotValue)
{
    public IReadOnlyDictionary<Guid, Instrument> Instruments => instruments;
    public IFxRateLookup Fx => fx;

    /// <summary>Kurs waluty w PLN na dzień (ostatnia publikacja NBP do tego dnia); PLN = 1.</summary>
    public decimal Rate(string currency, DateOnly date) => Currencies.IsPln(currency) ? 1m : fx.GetRateOnOrBefore(currency, date)?.Rate ?? 0m;

    /// <summary>Cena instrumentu w jego walucie na dzień (ostatnie notowanie do tej daty; null - brak notowań).</summary>
    public decimal? Price(Guid instrumentId, DateOnly date) => unitPrice(instrumentId, date);

    /// <summary>
    /// Wartość jednej sztuki partii w walucie instrumentu: obligacja - z daty zakupu, opcja po terminie - 0, inne - cena z dnia albo cena zakupu.
    /// </summary>
    public decimal UnitValue(Lot lot, DateOnly date) =>
        (instruments.TryGetValue(lot.InstrumentId, out var i) && i.Type == InstrumentType.TreasuryBond && lotValue is not null
            ? lotValue(lot.InstrumentId, DateOnly.FromDateTime(lot.OpenDate), date)
            : i is not null && i.IsExpiredOption(date) ? 0m
            : unitPrice(lot.InstrumentId, date)) ?? lot.UnitPrice;

    /// <summary>Posiadane instrumenty z partii (tylko rachunki z zakresu) wycenione na dzień; wystawione opcje - z ujemną liczbą i wartością.</summary>
    public IReadOnlyDictionary<Guid, HoldingValue> Holdings(IEnumerable<Lot> lots, DateOnly date, Func<Lot, bool> inScope)
    {
        var result = new Dictionary<Guid, HoldingValue>();
        foreach (var group in lots.Where(l => l.Quantity != 0 && inScope(l)).GroupBy(l => l.InstrumentId))
        {
            var currency = instruments.TryGetValue(group.Key, out var instrument) ? instrument.Currency : group.First().PriceCurrency;
            var value = group.Sum(l => l.Quantity * UnitValue(l, date));
            result[group.Key] = new HoldingValue(group.Key, group.Sum(l => l.Quantity), value, Rate(currency, date), group.Sum(l => l.RemainingCostPln ?? 0));
        }

        return result;
    }
}
