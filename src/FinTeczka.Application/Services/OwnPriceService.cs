using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Services;

/// <summary>Kursy do ręcznej edycji przy walorze: czy zmiana trafia do historii walora, czy do własnych kursów, i własne kursy użytkownika.</summary>
/// <param name="EditsHistory">true - kurs zapisuje się w historii walora (administrator przy walorze z bazy głównej, autor przy walorze prywatnym).</param>
public sealed record OwnPriceView(bool EditsHistory, string Currency, IReadOnlyList<OwnPrice> OwnPrices);

/// <summary>
/// Ręczna edycja kursów (Opis.txt pkt 83): każdy może dodać albo zmienić kurs waloru na dowolny dzień - gdy nie ma go żadne źródło notowań
/// albo jest błędny. Administrator przy walorze z bazy głównej i autor walora prywatnego zmieniają historię walora (u administratora -
/// dla wszystkich); pozostali - tylko u siebie: własne kursy są ustawieniem zaszyfrowanym ich kluczem i nakłada je <see cref="InstrumentCatalog"/>.
/// </summary>
public sealed class OwnPriceService(
    IInstrumentRepository instruments,
    IPriceHistoryRepository prices,
    IUserRepository users,
    SettingsService settings,
    AppEvents events,
    IAppClock clock)
{
    /// <summary>Najwyżej tyle własnych kursów jednego waloru (ok. 20 lat sesji) - zapis w ustawieniu nie rośnie bez końca.</summary>
    public const int MaxPerInstrument = 5_000;

    public async Task<OwnPriceView> GetAsync(Guid userId, Guid instrumentId, CancellationToken ct = default)
    {
        var instrument = await VisibleAsync(userId, instrumentId, ct);
        var own = await settings.GetOwnPricesAsync(userId, ct);
        return new OwnPriceView(await EditsHistoryAsync(userId, instrument, ct), instrument.Currency, own.GetValueOrDefault(instrumentId) ?? []);
    }

    /// <summary>Dodaje albo zmienia kurs dnia - w historii walora (gdy wolno) albo we własnych kursach.</summary>
    public Task SaveAsync(Guid userId, Guid instrumentId, DateOnly date, decimal close, CancellationToken ct = default) =>
        SaveManyAsync(userId, date, new Dictionary<Guid, decimal> { [instrumentId] = close }, ct);

    /// <summary>
    /// Kursy wielu walorów na jeden dzień naraz (ekran „Kursy na dziś”): każdy w historii walora (gdy wolno) albo we własnych
    /// kursach - jednym zapisem ustawienia. Wynik: liczba zapisanych kursów.
    /// </summary>
    public Task<int> SaveManyAsync(Guid userId, DateOnly date, IReadOnlyDictionary<Guid, decimal> closes, CancellationToken ct = default) =>
        SaveDaysAsync(userId, new Dictionary<DateOnly, IReadOnlyDictionary<Guid, decimal>> { [date] = closes }, ct);

    /// <summary>
    /// Kursy z wielu dni naraz (plik kursów): jak <see cref="SaveManyAsync"/>, ale własne kursy wszystkich dni jednym zapisem ustawienia -
    /// zapis po dniu przepisywałby całe (zaszyfrowane) ustawienie setki razy. Wynik: liczba zapisanych kursów.
    /// </summary>
    public async Task<int> SaveDaysAsync(Guid userId, IReadOnlyDictionary<DateOnly, IReadOnlyDictionary<Guid, decimal>> days, CancellationToken ct = default)
    {
        if (days.Values.Any(closes => closes.Values.Any(close => close <= 0)))
        {
            throw new DomainException("Kurs musi być większy od zera.");
        }

        if (days.Keys.Any(date => date > clock.Today || date.Year < 1900))
        {
            throw new DomainException("Kurs można wpisać najwyżej na dzisiaj.");
        }

        var count = days.Values.Sum(closes => closes.Count);
        if (count == 0)
        {
            return 0;
        }

        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        Dictionary<Guid, IReadOnlyList<OwnPrice>>? own = null;
        var checkedInstruments = new Dictionary<Guid, (Instrument Instrument, bool EditsHistory)>();
        foreach (var (date, closes) in days.OrderBy(d => d.Key))
        {
            foreach (var (instrumentId, value) in closes)
            {
                if (!checkedInstruments.TryGetValue(instrumentId, out var target))
                {
                    var instrument = await VisibleAsync(userId, instrumentId, ct);
                    checkedInstruments[instrumentId] = target = (instrument, await EditsHistoryAsync(userId, instrument, ct));
                }

                var close = Math.Round(value, 6);
                if (target.EditsHistory)
                {
                    await SaveToHistoryAsync(target.Instrument, date, close, ct);
                    continue;
                }

                own ??= (await settings.GetOwnPricesAsync(userId, ct)).ToDictionary(p => p.Key, p => p.Value);
                own[instrumentId] = (own.GetValueOrDefault(instrumentId) ?? []).Where(p => p.Date != date).Append(new OwnPrice(date, close))
                    .OrderBy(p => p.Date).TakeLast(MaxPerInstrument).ToList();
            }
        }

        if (own is not null)
        {
            await settings.SetOwnPricesAsync(userId, own, ct);
        }

        events.RaiseMarketDataUpdated(); // wyceny i historie w pamięci podręcznej liczą się od nowa
        return count;
    }

    private async Task SaveToHistoryAsync(Instrument instrument, DateOnly date, decimal close, CancellationToken ct)
    {
        await prices.UpsertAsync([new PricePoint { InstrumentId = instrument.Id, Date = date, Close = close, Open = close, High = close, Low = close }], ct);
        // Kurs z ostatniego dnia notowań (albo nowszy) jest też kursem bieżącym - walor bez źródła notowań nie ma innego.
        if (instrument.LastPriceTimeUtc is not { } last || DateOnly.FromDateTime(last) <= date)
        {
            var before = await prices.GetAsync(instrument.Id, date.AddDays(-14), date.AddDays(-1), ct);
            decimal? previous = before.Count > 0 ? before[^1].Close : null;
            await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>>
            {
                [instrument.Id] = i =>
                {
                    i.LastPrice = close;
                    i.PreviousClose = previous ?? i.PreviousClose;
                    i.LastPriceTimeUtc = date.ToDateTime(new TimeOnly(16, 0), DateTimeKind.Utc);
                    i.QuoteOrigin = DataOrigin.Local;
                },
            }, ct);
        }
    }

    /// <summary>Usuwa własny kurs dnia - w widoku wraca notowanie. Historii walora się nie usuwa (zmienia się ją nowym kursem).</summary>
    public async Task DeleteAsync(Guid userId, Guid instrumentId, DateOnly date, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await VisibleAsync(userId, instrumentId, ct);
        var all = (await settings.GetOwnPricesAsync(userId, ct)).ToDictionary(p => p.Key, p => p.Value);
        if (all.GetValueOrDefault(instrumentId) is not { } list || list.All(p => p.Date != date))
        {
            return;
        }

        all[instrumentId] = list.Where(p => p.Date != date).ToList();
        await settings.SetOwnPricesAsync(userId, all, ct);
        events.RaiseMarketDataUpdated();
    }

    private async Task<Instrument> VisibleAsync(Guid userId, Guid instrumentId, CancellationToken ct) =>
        await instruments.GetByIdAsync(instrumentId, ct) is { } instrument && instrument.IsVisibleTo(userId)
            ? instrument
            : throw new AccessDeniedException("Walor nie istnieje albo jest prywatnym walorem innego użytkownika.");

    private async Task<bool> EditsHistoryAsync(Guid userId, Instrument instrument, CancellationToken ct) =>
        instrument.OwnerUserId == userId
        || (instrument.OwnerUserId is null && await users.GetByIdAsync(userId, ct) is { IsAdmin: true, IsActive: true, IsDemo: false });
}
