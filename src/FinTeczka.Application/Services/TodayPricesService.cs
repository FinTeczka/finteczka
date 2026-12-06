using FinTeczka.Application.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Services;

/// <summary>
/// Wiersz ekranu „Kursy na dziś”: walor w portfelu (łączna ilość), kurs w widoku użytkownika i dzień tego kursu oraz kurs wpisany przez
/// użytkownika na wybrany dzień (<see cref="OwnPrice"/> - null, gdy go nie ma).
/// </summary>
public sealed record TodayPriceRow(Guid InstrumentId, string Symbol, string Name, string Currency, decimal Quantity, decimal? LastPrice, DateOnly? LastPriceDate)
{
    public decimal? OwnPrice { get; init; }
}

/// <summary>
/// Kursy na dziś: kursy posiadanych walorów na jeden dzień wpisywane naraz - dla walorów, których kursy nie przychodzą ze źródła notowań.
/// Zapis jak przy kursie wpisanym przy walorze (<see cref="OwnPriceService.SaveManyAsync"/>). Obligacje skarbowe i waluty wycenia aplikacja -
/// poza listą.
/// </summary>
public sealed class TodayPricesService(PortfolioService portfolio, InstrumentCatalog catalog, SettingsService settings, OwnPriceService ownPrices)
{
    public async Task<IReadOnlyList<TodayPriceRow>> GetAsync(Guid userId, DateOnly date, CancellationToken ct = default)
    {
        var snapshot = await portfolio.GetSnapshotAsync(userId, userId, ct);
        var held = snapshot.Holdings.Where(h => h.Quantity != 0 && h.Instrument.Type is not (InstrumentType.TreasuryBond or InstrumentType.Currency))
            .GroupBy(h => h.Instrument.Id).ToDictionary(g => g.Key, g => g.Sum(h => h.Quantity));
        if (held.Count == 0)
        {
            return [];
        }

        var own = await settings.GetOwnPricesAsync(userId, ct);
        return (await catalog.GetAsync(userId, held.Keys.ToList(), ct))
            .Select(i => new TodayPriceRow(i.Id, i.Symbol, i.Name, i.Currency, held[i.Id], i.LastPrice,
                i.LastPriceTimeUtc is { } time ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(time, AppClock.ResolveZone())) : null)
            {
                OwnPrice = own.GetValueOrDefault(i.Id)?.FirstOrDefault(p => p.Date == date)?.Close,
            })
            .OrderBy(r => r.Symbol, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Zapis wpisanych kursów (walor → kurs) na dzień; wynik - liczba zapisanych.</summary>
    public Task<int> SaveAsync(Guid userId, DateOnly date, IReadOnlyDictionary<Guid, decimal> prices, CancellationToken ct = default) =>
        ownPrices.SaveManyAsync(userId, date, prices, ct);
}
