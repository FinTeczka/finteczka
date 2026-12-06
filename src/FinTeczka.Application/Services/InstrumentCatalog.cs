using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Services;

/// <summary>
/// Walory tak, jak widzi je użytkownik (Opis.txt pkt 32): baza główna z jego zmianami (<see cref="InstrumentOverride"/>) i jego prywatne
/// walory. Gdy wybrał inne źródło notowań (np. ten sam papier z innej giełdy), kursy i historia pochodzą z niego - przeliczone na walutę
/// waloru kursem NBP, żeby operacje, koszty i podatki liczyły się bez zmian. Bez zmian użytkownika - walory z bazy głównej wprost.
/// Własne kursy użytkownika (Opis.txt pkt 83, <see cref="OwnPrices"/>) nakładają się na historię i - gdy są nowsze od notowania - na kurs bieżący;
/// są zaszyfrowane jego kluczem, więc bez otwartych kluczy (inny oglądający, zadania w tle) zostają notowania.
/// </summary>
public sealed class InstrumentCatalog(IInstrumentRepository instruments, IInstrumentOverrideRepository overrides, IPriceHistoryRepository prices, FxService fx,
    SettingsService settings)
{
    public async Task<IReadOnlyList<Instrument>> GetAsync(Guid userId, IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        ids.Count == 0 ? [] : await ApplyAsync(userId, await instruments.GetByIdsAsync(ids, ct), ct);

    /// <summary>Walor w widoku użytkownika; null - nie istnieje albo jest prywatnym walorem innego użytkownika.</summary>
    public async Task<Instrument?> GetAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        (await GetAsync(userId, [id], ct)).FirstOrDefault(i => i.IsVisibleTo(userId));

    /// <summary>
    /// Katalog: baza główna i prywatne walory użytkownika (z <paramref name="othersPrivate"/> - także cudze, dla administratora).
    /// Prywatne kopie, które są tylko źródłem notowań czyjejś wersji waloru, nie są osobnymi pozycjami katalogu.
    /// </summary>
    public async Task<IReadOnlyList<Instrument>> GetVisibleAsync(Guid userId, bool othersPrivate = false, CancellationToken ct = default)
    {
        var quoteCopies = (await overrides.GetQuoteInstrumentIdsAsync(ct)).ToHashSet();
        return await ApplyAsync(userId, (await instruments.GetAllAsync(ct))
            .Where(i => (othersPrivate || i.IsVisibleTo(userId)) && !(i.OwnerUserId is not null && quoteCopies.Contains(i.Id))).ToList(), ct);
    }

    public Task<InstrumentOverride?> GetOverrideAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        overrides.GetAsync(userId, instrumentId, ct);

    /// <summary>Walor, którego notowania wyceniają walor użytkownika: źródło z jego wersji albo sam walor (w danych bazy, bez przeliczeń).</summary>
    public async Task<Instrument?> GetQuoteSourceAsync(Guid userId, Guid instrumentId, CancellationToken ct = default)
    {
        var instrument = await instruments.GetByIdAsync(instrumentId, ct);
        if (instrument is null || !instrument.IsVisibleTo(userId))
        {
            return null;
        }

        return await overrides.GetAsync(userId, instrumentId, ct) is { QuoteInstrumentId: { } sourceId }
               && await instruments.GetByIdAsync(sourceId, ct) is { } source && source.IsVisibleTo(userId)
            ? source
            : instrument;
    }

    /// <summary>Historia notowań w widoku użytkownika (klucz: walor użytkownika, ceny w jego walucie).</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<PricePoint>>> GetHistoriesAsync(Guid userId, IReadOnlyCollection<Guid> ids, DateOnly? from = null,
        CancellationToken ct = default)
    {
        var redirected = (await overrides.GetForUserAsync(userId, ct)).Where(o => o.QuoteInstrumentId is not null && ids.Contains(o.InstrumentId))
            .ToDictionary(o => o.InstrumentId, o => o.QuoteInstrumentId!.Value);
        var plain = ids.Where(id => !redirected.ContainsKey(id)).ToList();
        var result = plain.Count > 0 ? (await prices.GetForInstrumentsAsync(plain, from, ct)).ToDictionary(p => p.Key, p => p.Value) : [];
        if (redirected.Count == 0)
        {
            return await WithOwnPricesAsync(userId, ids, result, from, ct);
        }

        var all = (await instruments.GetByIdsAsync(redirected.Keys.Concat(redirected.Values).Distinct().ToList(), ct)).ToDictionary(i => i.Id);
        foreach (var (id, sourceId) in redirected)
        {
            if (!all.TryGetValue(id, out var instrument) || !all.TryGetValue(sourceId, out var source) || !source.IsVisibleTo(userId))
            {
                result[id] = await prices.GetAsync(id, from, null, ct);
                continue;
            }

            var points = await prices.GetAsync(sourceId, from, null, ct);
            result[id] = await ConvertAsync(points, id, source.Currency, instrument.Currency, ct);
        }

        return await WithOwnPricesAsync(userId, ids, result, from, ct);
    }

    /// <summary>Własne kursy w historiach - także walorów bez żadnych notowań (np. wpisanych tylko ręcznie).</summary>
    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<PricePoint>>> WithOwnPricesAsync(Guid userId, IReadOnlyCollection<Guid> ids,
        Dictionary<Guid, IReadOnlyList<PricePoint>> histories, DateOnly? from, CancellationToken ct)
    {
        var own = await settings.GetOwnPricesAsync(userId, ct);
        foreach (var (id, ownPrices) in own.Where(o => ids.Contains(o.Key)).ToList())
        {
            var merged = OwnPrices.Merge(id, histories.GetValueOrDefault(id) ?? [], ownPrices, from);
            if (merged.Count > 0)
            {
                histories[id] = merged;
            }
        }

        return histories;
    }

    public async Task<IReadOnlyList<PricePoint>> GetHistoryAsync(Guid userId, Guid id, DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default) =>
        (await GetHistoriesAsync(userId, [id], from, ct)).GetValueOrDefault(id)?.Where(p => to is null || p.Date <= to).ToList() ?? [];

    private async Task<IReadOnlyList<Instrument>> ApplyAsync(Guid userId, IReadOnlyList<Instrument> masters, CancellationToken ct)
    {
        var withOverrides = await ApplyOverridesAsync(userId, masters, ct);
        var own = await settings.GetOwnPricesAsync(userId, ct);
        if (own.Count == 0 || !withOverrides.Any(i => own.ContainsKey(i.Id)))
        {
            return withOverrides;
        }

        return withOverrides.Select(instrument =>
        {
            if (!own.TryGetValue(instrument.Id, out var prices)
                || OwnPrices.Current(prices, instrument.LastPrice, instrument.PreviousClose,
                    instrument.LastPriceTimeUtc is { } time ? DateOnly.FromDateTime(time) : null) is not { } current)
            {
                return instrument;
            }

            var view = ReferenceEquals(instrument, masters.FirstOrDefault(m => m.Id == instrument.Id)) ? instrument.CloneForView() : instrument;
            view.LastPrice = current.Price;
            view.PreviousClose = current.PreviousClose;
            view.LastPriceTimeUtc = current.Date.ToDateTime(new TimeOnly(16, 0), DateTimeKind.Utc);
            view.QuoteSource = "własny kurs";
            return view;
        }).ToList();
    }

    private async Task<IReadOnlyList<Instrument>> ApplyOverridesAsync(Guid userId, IReadOnlyList<Instrument> masters, CancellationToken ct)
    {
        var mine = (await overrides.GetForUserAsync(userId, ct)).ToDictionary(o => o.InstrumentId);
        if (mine.Count == 0 || !masters.Any(m => mine.ContainsKey(m.Id)))
        {
            return masters;
        }

        var sourceIds = masters.Select(m => mine.GetValueOrDefault(m.Id)?.QuoteInstrumentId).OfType<Guid>().Distinct().ToList();
        var sources = sourceIds.Count > 0 ? (await instruments.GetByIdsAsync(sourceIds, ct)).ToDictionary(i => i.Id) : [];
        IReadOnlyDictionary<string, decimal>? rates = null;
        var result = new List<Instrument>(masters.Count);
        foreach (var master in masters)
        {
            if (!mine.TryGetValue(master.Id, out var change))
            {
                result.Add(master);
                continue;
            }

            var view = master.CloneForView();
            change.ApplyTo(view);
            if (change.QuoteInstrumentId is { } sourceId && sources.TryGetValue(sourceId, out var source) && source.IsVisibleTo(userId))
            {
                decimal? factor = 1m;
                if (Currencies.Normalize(source.Currency) != Currencies.Normalize(master.Currency))
                {
                    rates ??= await fx.GetCurrentRatesAsync(ct);
                    factor = rates.TryGetValue(Currencies.Normalize(source.Currency), out var sourceRate)
                             && rates.TryGetValue(Currencies.Normalize(master.Currency), out var ownRate) && ownRate > 0
                        ? sourceRate / ownRate
                        : null;
                }

                CopyQuote(source, view, factor);
            }

            result.Add(view);
        }

        return result;
    }

    /// <summary>Notowanie ze źródła w walucie waloru (<paramref name="factor"/> null - brak kursu: bez ceny, wycena z ostatniej transakcji).</summary>
    private static void CopyQuote(Instrument source, Instrument view, decimal? factor)
    {
        decimal? Convert(decimal? price) => price is { } p && factor is { } f ? Math.Round(p * f, 6) : null;
        view.QuoteSymbol = source.QuoteSymbol;
        view.LastPrice = Convert(source.LastPrice);
        view.PreviousClose = Convert(source.PreviousClose);
        view.DayHigh = Convert(source.DayHigh);
        view.DayLow = Convert(source.DayLow);
        view.Volume = source.Volume;
        view.LastPriceTimeUtc = source.LastPriceTimeUtc;
        view.QuoteUpdatedAtUtc = source.QuoteUpdatedAtUtc;
        view.QuoteSource = source.QuoteSource;
        view.QuoteOrigin = source.QuoteOrigin;
        view.ExtendedPrice = Convert(source.ExtendedPrice);
        view.ExtendedPriceTimeUtc = source.ExtendedPriceTimeUtc;
        view.ExtendedSession = source.ExtendedSession;
        view.HistoryLoadedFrom = source.HistoryLoadedFrom;
        view.HistoryLoadedUntil = source.HistoryLoadedUntil;
    }

    /// <summary>Historia źródła w walucie waloru - kurs średni NBP z dnia notowania (albo ostatni wcześniejszy).</summary>
    private async Task<IReadOnlyList<PricePoint>> ConvertAsync(IReadOnlyList<PricePoint> points, Guid instrumentId, string sourceCurrency, string currency,
        CancellationToken ct)
    {
        var same = Currencies.Normalize(sourceCurrency) == Currencies.Normalize(currency);
        var table = same || points.Count == 0 ? null
            : await fx.GetTableAsync([sourceCurrency, currency], points.Min(p => p.Date).AddDays(-10), points.Max(p => p.Date), ensure: true, ct);
        decimal? Rate(string c, DateOnly d) => Currencies.IsPln(c) ? 1m : table!.GetRateOnOrBefore(c, d)?.Rate;
        var result = new List<PricePoint>(points.Count);
        foreach (var p in points)
        {
            decimal? factor = same ? 1m : Rate(sourceCurrency, p.Date) is { } from && Rate(currency, p.Date) is > 0 and var to ? from / to : null;
            if (factor is not { } f)
            {
                continue;
            }

            result.Add(new PricePoint
            {
                InstrumentId = instrumentId, Date = p.Date, Close = Math.Round(p.Close * f, 6), Volume = p.Volume, Origin = p.Origin,
                Open = p.Open is { } o ? Math.Round(o * f, 6) : null, High = p.High is { } h ? Math.Round(h * f, 6) : null, Low = p.Low is { } l ? Math.Round(l * f, 6) : null,
            });
        }

        return result;
    }
}
