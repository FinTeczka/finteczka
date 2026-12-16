using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

public enum CalendarEventKind
{
    /// <summary>Ogłoszenie wyników.</summary>
    Earnings,
    /// <summary>Pierwszy dzień notowań bez prawa do dywidendy.</summary>
    ExDividend,
    /// <summary>Wypłata dywidendy.</summary>
    DividendPay,
}

/// <summary>Wydarzenie waloru posiadanego albo obserwowanego.</summary>
/// <param name="ExpectedGrossPln">Dywidenda brutto dla posiadanych akcji (ostatnia kwota na akcję × liczba akcji); null - brak akcji albo kwoty.</param>
public sealed record CalendarEvent(DateOnly Date, CalendarEventKind Kind, Instrument Instrument, bool Held, CorporateEvents Events, decimal? ExpectedGrossPln);

/// <summary>Walor w kalendarzu dywidend: dywidenda roczna na akcję, stopy dywidendy i najbliższa wypłata.</summary>
/// <param name="AnnualPerShare">Dywidenda roczna na akcję w walucie notowania.</param>
/// <param name="YieldOnCost">Stopa dywidendy od średniej ceny zakupu (ułamek).</param>
/// <param name="CurrentYield">Stopa dywidendy od bieżącego kursu (ułamek).</param>
/// <param name="ExpectedYearPln">Dywidendy brutto oczekiwane w 12 miesiącach dla posiadanych akcji.</param>
public sealed record DividendCalendarRow(
    Instrument Instrument,
    decimal Quantity,
    decimal? AnnualPerShare,
    decimal? YieldOnCost,
    decimal? CurrentYield,
    decimal ExpectedYearPln,
    DateOnly? NextExDate,
    DateOnly? NextPayDate,
    decimal? NextPerShare,
    decimal? NextGrossPln,
    bool NextAnnounced);

public sealed record DividendMonth(int Year, int Month, decimal GrossPln);

/// <summary>Kalendarz dywidend portfela: walory, prognoza na 12 miesięcy według dni ustalenia prawa i moment ostatniego odświeżenia danych.</summary>
public sealed record DividendCalendar(IReadOnlyList<DividendCalendarRow> Rows, IReadOnlyList<DividendMonth> Months, DateTime? UpdatedAtUtc)
{
    public decimal YearGrossPln => Months.Sum(m => m.GrossPln);
}

/// <summary>
/// Kalendarz spółek (Opis.txt pkt 61 i 68): terminy wyników z prognozami i dywidendy walorów ze źródła notowań. Dane są publiczne i wspólne -
/// zapisane w ustawieniu globalnym, odświeżane w zadaniach dziennych (walory w użyciu i obserwowane) oraz przy otwarciu karty waloru.
/// Gdy źródło notowań nie odpowiada, nie zna akcji albo nie ma jej najbliższych wyników, pytane jest źródło zapasowe (Eulerpool, kluczem
/// administratora) - jego dane uzupełniają tylko to, czego brakuje.
/// Prognoza dywidend: ostatnie kwoty na akcję powtórzone w kolejnym roku dla dziś posiadanych akcji - bez gwarancji spółki.
/// </summary>
public sealed class CorporateCalendarService(
    ISettingsRepository settings,
    IMarketDataSource source,
    IInstrumentRepository instruments,
    ITransactionRepository transactions,
    IWatchlistRepository watchlist,
    PortfolioService portfolio,
    CorporateEventsMisses misses,
    IAppClock clock)
{
    /// <summary>Wpis świeższy niż tyle nie jest pobierany ponownie.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromHours(20);

    /// <summary>
    /// Wpis do pobrania od nowa: starszy niż <see cref="Freshness"/> albo zapisany przez wersję sprzed zapisywania symbolu notowań (bez ceny docelowej
    /// i historii konsensusu z Eulerpool - pobiera się raz od razu, a nie dopiero po dobie).
    /// </summary>
    private static bool IsStale(CorporateEvents entry, DateTime nowUtc) => entry.QuoteSymbol is null || nowUtc - entry.UpdatedAtUtc > Freshness;
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    public static bool Supports(Instrument instrument) =>
        instrument.IsActive && instrument.Type is InstrumentType.Stock or InstrumentType.Etf && !string.IsNullOrWhiteSpace(instrument.QuoteSymbol);

    public async Task<IReadOnlyDictionary<Guid, CorporateEvents>> GetAllAsync(CancellationToken ct = default)
    {
        if (await settings.GetAsync(SettingKeys.CorporateCalendar, ct) is not { Length: > 0 } json)
        {
            return new Dictionary<Guid, CorporateEvents>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, CorporateEvents>>(json) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<Guid, CorporateEvents>();
        }
    }

    public async Task<CorporateEvents?> GetAsync(Guid instrumentId, CancellationToken ct = default) =>
        (await GetAllAsync(ct)).GetValueOrDefault(instrumentId);

    /// <summary>
    /// Zadanie dzienne: wydarzenia akcji i ETF-ów, które są w czyichś operacjach albo na liście obserwowanych. Limit zapytań u źródła
    /// przerywa przebieg - reszta w kolejnym. Zwraca liczbę odświeżonych walorów.
    /// </summary>
    public async Task<int> RefreshAsync(CancellationToken ct = default)
    {
        var used = (await transactions.GetInstrumentIdsInUseAsync(ct)).Concat(await watchlist.GetWatchedInstrumentIdsAsync(ct)).ToHashSet();
        var targets = (await instruments.GetAllAsync(ct)).Where(i => used.Contains(i.Id) && Supports(i)).ToList();
        var known = await GetAllAsync(ct);
        var now = clock.UtcNow;
        // Źródło danych pyta po kolei (źródło zapasowe uzupełnia braki, limit zapytań przerywa przebieg, stan źródeł w dzienniku).
        var stale = targets.Where(i => !known.TryGetValue(i.Id, out var entry) || IsStale(entry, now)).ToList();
        var byId = stale.ToDictionary(i => i.Id);
        var fetched = (await source.GetCorporateEventsAsync(stale, ct)).Where(e => byId.ContainsKey(e.Key))
            .ToDictionary(e => e.Key, e => KeepKnown(e.Value, known.GetValueOrDefault(e.Key), byId[e.Key]) with { UpdatedAtUtc = now });

        // Wpisy walorów, których nikt już nie ma i nie obserwuje, wypadają - zbiór nie rośnie bez końca.
        await SaveAsync(all => fetched.Count == 0 && all.Keys.All(used.Contains) ? null
            : all.Where(e => used.Contains(e.Key)).Concat(fetched).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => g.Last().Value), ct);
        return fetched.Count;
    }

    /// <summary>Wydarzenia jednego waloru na żądanie (karta waloru): pobierane, gdy ich nie ma albo są nieświeże; błędy źródła nie przerywają strony.</summary>
    public async Task<CorporateEvents?> EnsureAsync(Instrument instrument, CancellationToken ct = default)
    {
        var current = await GetAsync(instrument.Id, ct);
        if (!Supports(instrument) || (current is not null && !IsStale(current, clock.UtcNow)))
        {
            return current;
        }

        // Źródła przed chwilą nic nie zwróciły: kolejna próba po przerwie - także gdy stary wpis jest (zostaje), bo inaczej nieświeży wpis
        // waloru, którego źródła już nie znają, pytałby je przy każdym otwarciu karty.
        if (misses.IsRecent(instrument.Id, clock.UtcNow))
        {
            return current;
        }

        var events = await source.GetCorporateEventsAsync(instrument, ct);
        if (events is null)
        {
            misses.Remember(instrument.Id, clock.UtcNow);
            return current;
        }

        misses.Forget(instrument.Id);
        events = KeepKnown(events, current, instrument) with { UpdatedAtUtc = clock.UtcNow };
        await SaveAsync(all => new Dictionary<Guid, CorporateEvents>(all) { [instrument.Id] = events }, ct);
        return events;
    }

    /// <summary>
    /// Częściowa odpowiedź źródła (np. Yahoo dało kalendarz, a historia dywidend się nie pobrała) nie kasuje tego, co było: brakujące najbliższe
    /// wyniki i historię dywidend uzupełnia poprzedni wpis tego samego pochodzenia i tego samego symbolu notowań (po poprawie symbolu - albo we wpisie
    /// sprzed zapisywania symbolu - poprzedni wpis mógł dotyczyć innej spółki). Ceny docelowe analityków z poprzedniego wpisu przechodzą tylko wtedy,
    /// gdy mają zapisaną walutę waloru - wpisy sprzed zapisywania waluty mogły mieć ceny w innej walucie (np. przekierowany symbol w USD).
    /// Historia cen docelowych rośnie u nas (<see cref="CorporateEvents.WithTargetHistory"/>) - źródło podaje tylko kilka ostatnich punktów.
    /// </summary>
    private CorporateEvents KeepKnown(CorporateEvents fetched, CorporateEvents? previous, Instrument instrument)
    {
        fetched = fetched with { QuoteSymbol = instrument.QuoteSymbol };
        var known = previous is null || previous.Origin != fetched.Origin
                    || !string.Equals(previous.QuoteSymbol, instrument.QuoteSymbol, StringComparison.OrdinalIgnoreCase)
            ? null
            : (previous.HasAnalystTarget || previous.AnalystTargetHistory.Count > 0) && !previous.AnalystTargetsIn(instrument.Currency)
                ? previous.WithoutAnalystTargets()
                : previous;
        fetched = fetched.WithTargetHistory(known, clock.Today);
        return known is null ? fetched : fetched.Supplement(known, clock.Today) with { QuoteSymbol = instrument.QuoteSymbol };
    }

    /// <summary>
    /// Wyniki i dywidendy walorów posiadanych (portfel właściciela) i obserwowanych przez oglądającego w najbliższych
    /// <paramref name="days"/> dniach, od najbliższego.
    /// </summary>
    public async Task<IReadOnlyList<CalendarEvent>> GetUpcomingAsync(Guid viewerId, Guid ownerId, int days = 30, CancellationToken ct = default) =>
        await GetUpcomingAsync(viewerId, await portfolio.GetSnapshotAsync(viewerId, ownerId, ct), days, ownerId, ct);

    /// <summary>Jak wyżej, dla już policzonej migawki portfela (Pulpit ma ją pod ręką - bez drugiego przeliczenia).</summary>
    public async Task<IReadOnlyList<CalendarEvent>> GetUpcomingAsync(Guid viewerId, PortfolioSnapshot snapshot, int days = 30, Guid? ownerId = null,
        CancellationToken ct = default)
    {
        var all = await GetAllAsync(ct);
        if (all.Count == 0)
        {
            return [];
        }

        var today = clock.Today;
        var until = today.AddDays(days);
        var held = snapshot.Holdings.GroupBy(h => h.Instrument.Id).ToDictionary(g => g.Key, g => g.ToList());
        var watched = (await watchlist.GetByUserAsync(viewerId, ct)).Select(w => w.InstrumentId).Where(id => !held.ContainsKey(id)).ToHashSet();
        var catalog = watched.Count > 0 ? (await instruments.GetAllAsync(ct)).Where(i => watched.Contains(i.Id)).ToDictionary(i => i.Id) : [];
        var list = new List<CalendarEvent>();
        foreach (var (id, events) in all)
        {
            var holdings = held.GetValueOrDefault(id);
            var instrument = holdings?[0].Instrument ?? catalog.GetValueOrDefault(id);
            if (instrument is null)
            {
                continue;
            }

            void Add(DateOnly? date, CalendarEventKind kind, decimal? gross = null)
            {
                if (date is { } day && day >= today && day <= until)
                {
                    list.Add(new CalendarEvent(day, kind, instrument, holdings is not null, events, gross));
                }
            }

            var expected = holdings is not null && events.LastDividend is { } perShare ? MoneyMath.Round2(holdings.Sum(h => h.Quantity * perShare * Rate(h))) : (decimal?)null;
            Add(events.EarningsDate, CalendarEventKind.Earnings);
            Add(events.ExDividendDate, CalendarEventKind.ExDividend, expected);
            Add(events.DividendPayDate, CalendarEventKind.DividendPay, expected);
        }

        return list.OrderBy(e => e.Date).ThenBy(e => e.Instrument.Symbol, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Kalendarz dywidend posiadanych walorów (opcjonalnie tylko z wybranych kont).</summary>
    public async Task<DividendCalendar> GetDividendCalendarAsync(Guid viewerId, Guid ownerId, IReadOnlyCollection<Guid>? accountIds = null, CancellationToken ct = default)
    {
        var all = await GetAllAsync(ct);
        var today = clock.Today;
        var snapshot = await portfolio.GetSnapshotAsync(viewerId, ownerId, ct);
        var rows = new List<DividendCalendarRow>();
        var months = Enumerable.Range(0, 12).Select(i => today.AddMonths(i)).ToDictionary(d => (d.Year, d.Month), _ => 0m);
        DateTime? updated = null;
        foreach (var group in snapshot.Holdings.Where(h => accountIds is null || accountIds.Count == 0 || accountIds.Contains(h.BrokerAccountId)).GroupBy(h => h.Instrument.Id))
        {
            if (!all.TryGetValue(group.Key, out var events))
            {
                continue;
            }

            updated = updated is null || events.UpdatedAtUtc < updated ? events.UpdatedAtUtc : updated;
            var holdings = group.ToList();
            var quantity = holdings.Sum(h => h.Quantity);
            var rate = Rate(holdings[0]);
            var expected = events.ExpectedDividends(today);
            foreach (var payment in expected)
            {
                // Miesiąc po roku od dziś należy już do kolejnego okresu - prognoza obejmuje 12 pełnych miesięcy kalendarzowych od bieżącego.
                if (months.ContainsKey((payment.ExDate.Year, payment.ExDate.Month)))
                {
                    months[(payment.ExDate.Year, payment.ExDate.Month)] += quantity * payment.Amount * rate;
                }
            }

            var annual = events.AnnualDividend(today);
            if (annual is null && expected.Count == 0)
            {
                continue; // walor bez dywidend
            }

            var cost = holdings.Sum(h => h.CostInCurrency);
            var price = holdings[0].Price;
            var next = expected.Count > 0 ? expected[0] : null;
            var announced = next is not null && events.ExDividendDate == next.ExDate;
            rows.Add(new DividendCalendarRow(holdings[0].Instrument, quantity, annual,
                annual is { } a && cost > 0 && quantity > 0 ? a / (cost / quantity) : null,
                annual is { } b && price is > 0 ? b / price.Value : null,
                MoneyMath.Round2(expected.Sum(p => quantity * p.Amount * rate)),
                next?.ExDate, announced ? events.DividendPayDate : null, next?.Amount,
                next is null ? null : MoneyMath.Round2(quantity * next.Amount * rate), announced));
        }

        return new DividendCalendar(
            rows.OrderBy(r => r.NextExDate ?? DateOnly.MaxValue).ThenBy(r => r.Instrument.Symbol, StringComparer.OrdinalIgnoreCase).ToList(),
            months.OrderBy(m => m.Key).Select(m => new DividendMonth(m.Key.Year, m.Key.Month, MoneyMath.Round2(m.Value))).ToList(), updated);
    }

    /// <summary>Kurs waluty notowania do złotego z wyceny pozycji (dla waloru w złotych 1).</summary>
    private static decimal Rate(HoldingView holding) => holding.ValueInCurrency != 0 ? holding.ValuePln / holding.ValueInCurrency : 1m;

    /// <summary>Usuwa wydarzenia spółek pobrane z usługi danych (ręcznie przez administratora - <see cref="HubDataMaintenance"/>); wynik - liczba walorów.</summary>
    public async Task<int> RemoveHubDataAsync(CancellationToken ct = default)
    {
        var removed = 0;
        await SaveAsync(all =>
        {
            var kept = all.Where(p => p.Value.Origin != DataOrigin.Hub).ToDictionary(p => p.Key, p => p.Value);
            removed = all.Count - kept.Count;
            return removed == 0 ? null : kept;
        }, ct);
        return removed;
    }

    /// <summary>Odczyt, zmiana i zapis całego zbioru pod blokadą - zadanie dzienne i karta waloru nie nadpisują sobie wpisów. Null - bez zmian.</summary>
    private async Task SaveAsync(Func<IReadOnlyDictionary<Guid, CorporateEvents>, Dictionary<Guid, CorporateEvents>?> change, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct);
        try
        {
            if (change(await GetAllAsync(ct)) is { } updated)
            {
                await settings.SetAsync(SettingKeys.CorporateCalendar, JsonSerializer.Serialize(updated), ct);
            }
        }
        finally
        {
            WriteGate.Release();
        }
    }
}

/// <summary>
/// Walory, dla których żadne źródło nie zwróciło wydarzeń spółki - kolejna próba dopiero po <see cref="Cooldown"/>. Pamięć całego procesu
/// (serwis kalendarza żyje w obwodzie Blazor - pole w nim znikało po odświeżeniu strony), chroni limit zapytań Eulerpool.
/// </summary>
public sealed class CorporateEventsMisses
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromHours(6);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime> _misses = new();

    public bool IsRecent(Guid instrumentId, DateTime utcNow) =>
        _misses.TryGetValue(instrumentId, out var at) && utcNow - at < Cooldown;

    public void Remember(Guid instrumentId, DateTime utcNow)
    {
        _misses[instrumentId] = utcNow;
        foreach (var (id, at) in _misses)
        {
            if (utcNow - at >= Cooldown)
            {
                _misses.TryRemove(id, out _);
            }
        }
    }

    public void Forget(Guid instrumentId) => _misses.TryRemove(instrumentId, out _);
}
