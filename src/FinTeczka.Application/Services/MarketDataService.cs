using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.DataService;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

public sealed record QuoteRefreshResult(int Requested, int Updated, DateTime FinishedAtUtc, IReadOnlyList<string> Errors, int FromBackup = 0);

/// <summary>Pobieranie notowań (bieżących i historycznych) dla obserwowanych i posiadanych instrumentów.</summary>
public sealed class MarketDataService(
    IInstrumentRepository instruments,
    ITransactionRepository transactions,
    IPriceHistoryRepository prices,
    IBrokerAccountRepository accounts,
    IWatchlistRepository watchlists,
    IInstrumentOverrideRepository overrides,
    IUserRepository users,
    IMarketDataSource source,
    IBackupQuoteSource backup,
    SettingsService settings,
    AppEvents events,
    BackgroundSignals signals,
    IntradayQuoteCache intradayCache,
    IAppClock clock,
    ILogger<MarketDataService> logger)
{
    /// <summary>Głębokość historii notowań (wykresy 1M…Max, benchmarki); starsze transakcje przesuwają początek dalej wstecz.</summary>
    public const int HistoryYears = 10;

    /// <summary>Indeksy, waluty i surowce tworzone przy pierwszym uruchomieniu.</summary>
    public static readonly IReadOnlyList<(string QuoteSymbol, string Symbol, string Name, string Currency, InstrumentType Type)> DefaultWatchlist =
    [
        ("WIG20.WA", "WIG20", "WIG20", "PLN", InstrumentType.Index),
        ("WIG.WA", "WIG", "WIG", "PLN", InstrumentType.Index),
        ("MWIG40.WA", "mWIG40", "mWIG40", "PLN", InstrumentType.Index),
        ("SWIG80.WA", "sWIG80", "sWIG80", "PLN", InstrumentType.Index),
        // Yahoo nie udostępnia historii indeksów GPW - ETF na WIG20TR służy jako benchmark rynku polskiego.
        ("ETFBW20TR.WA", "WIG20TR ETF", "Beta ETF WIG20TR (benchmark)", "PLN", InstrumentType.Etf),
        ("^GSPC", "S&P 500", "S&P 500", "USD", InstrumentType.Index),
        ("^IXIC", "NASDAQ", "NASDAQ Composite", "USD", InstrumentType.Index),
        ("^DJI", "DJIA", "Dow Jones Industrial Average", "USD", InstrumentType.Index),
        ("^GDAXI", "DAX", "DAX", "EUR", InstrumentType.Index),
        ("^STOXX50E", "STOXX50", "EURO STOXX 50", "EUR", InstrumentType.Index),
        ("^FTSE", "FTSE", "FTSE 100", "GBP", InstrumentType.Index),
        ("^N225", "NIKKEI", "Nikkei 225", "JPY", InstrumentType.Index),
        ("USDPLN=X", "USD/PLN", "Dolar amerykański", "PLN", InstrumentType.Currency),
        ("EURPLN=X", "EUR/PLN", "Euro", "PLN", InstrumentType.Currency),
        ("GBPPLN=X", "GBP/PLN", "Funt brytyjski", "PLN", InstrumentType.Currency),
        ("CHFPLN=X", "CHF/PLN", "Frank szwajcarski", "PLN", InstrumentType.Currency),
        ("GC=F", "ZŁOTO", "Złoto (kontrakt)", "USD", InstrumentType.Commodity),
        ("BTC-USD", "BTC", "Bitcoin", "USD", InstrumentType.Crypto),
    ];

    /// <summary>
    /// Zasiewa listę domyślną tylko raz - instrument usunięty przez administratora albo ze zmienionym
    /// symbolem notowań nie wraca przy kolejnym starcie.
    /// </summary>
    public async Task EnsureDefaultWatchlistAsync(CancellationToken ct = default)
    {
        if (await settings.GetTimestampAsync(SettingKeys.DefaultWatchlistSeededUtc, ct) is not null)
        {
            return;
        }

        // Baza sprzed znacznika ma już listę domyślną - tylko zapisujemy znacznik.
        var existing = (await instruments.GetAllAsync(ct)).Select(i => i.QuoteSymbol).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seeded = DefaultWatchlist.Any(d => existing.Contains(d.QuoteSymbol));
        var order = 0;
        foreach (var (quoteSymbol, symbol, name, currency, type) in DefaultWatchlist)
        {
            order++;
            if (seeded || existing.Contains(quoteSymbol))
            {
                continue;
            }

            await instruments.AddAsync(new Instrument
            {
                QuoteSymbol = quoteSymbol,
                Symbol = symbol,
                Name = name,
                Currency = currency,
                Type = type,
                IsWatched = true,
                WatchOrder = order,
            }, ct);
        }

        await settings.SetTimestampAsync(SettingKeys.DefaultWatchlistSeededUtc, clock.UtcNow, ct);
    }

    /// <summary>
    /// Walor notowań kruszcu do wyceny ruchomości (Majątek): istniejący o tym symbolu notowań albo nowy - poza listą obserwowanych, odświeżany
    /// razem z innymi (<see cref="GetRefreshSetAsync"/>); nowy budzi odświeżanie notowań. Null - rodzaj ruchomości bez notowań.
    /// </summary>
    public async Task<Instrument?> EnsureMetalQuoteAsync(MovableKind kind, CancellationToken ct = default)
    {
        if (PreciousMetals.QuoteSymbol(kind) is not { } quoteSymbol)
        {
            return null;
        }

        if (await instruments.GetByQuoteSymbolAsync(quoteSymbol, ct) is { } existing)
        {
            return existing;
        }

        var (_, _, symbol, name) = PreciousMetals.Quotes.First(q => q.Kind == kind);
        var instrument = new Instrument { QuoteSymbol = quoteSymbol, Symbol = symbol, Name = name, Currency = PreciousMetals.Currency, Type = InstrumentType.Commodity };
        await instruments.AddAsync(instrument, ct);
        signals.RequestQuoteRefresh();
        return instrument;
    }

    /// <summary>Instrumenty do odświeżenia: obserwowane, posiadane w transakcjach i pary walut kont.</summary>
    public async Task<IReadOnlyList<Instrument>> GetRefreshSetAsync(CancellationToken ct = default)
    {
        var all = await instruments.GetAllAsync(ct);
        var inUse = (await transactions.GetInstrumentIdsInUseAsync(ct)).ToHashSet();
        // Obserwowane przez któregokolwiek użytkownika - jedno pobranie notowań dla wszystkich list - i źródła notowań z wersji walorów
        // użytkowników (np. ten sam papier z innej giełdy).
        var watched = (await watchlists.GetWatchedInstrumentIdsAsync(ct)).Concat(await overrides.GetQuoteInstrumentIdsAsync(ct)).ToHashSet();
        var currencies = (await accounts.GetAllAsync(ct)).SelectMany(a => a.CashAccounts).Select(c => c.Currency)
            .Concat(all.Where(i => inUse.Contains(i.Id)).Select(i => i.Currency))
            .Where(c => !Currencies.IsPln(c)).Distinct().ToHashSet();

        foreach (var currency in currencies)
        {
            var pair = $"{currency}PLN=X";
            if (all.All(i => i.QuoteSymbol != pair))
            {
                var instrument = new Instrument
                {
                    QuoteSymbol = pair,
                    Symbol = $"{currency}/PLN",
                    Name = $"{currency}/PLN",
                    Currency = Currencies.Pln,
                    Type = InstrumentType.Currency,
                };
                await instruments.AddAsync(instrument, ct);
                all = [.. all, instrument];
            }
        }

        // Opcja po terminie nie ma już notowań - wypada z odświeżania, historii i arkusza zapasowego. Kruszce wyceniają ruchomości w Majątku
        // (zaszyfrowane kluczem właściciela - zadanie w tle ich nie widzi), więc ich walory odświeżają się zawsze, gdy istnieją.
        var today = clock.Today;
        return all.Where(i => i.IsActive && !string.IsNullOrWhiteSpace(i.QuoteSymbol) && !i.IsExpiredOption(today)
                              && (i.IsWatched || watched.Contains(i.Id) || inUse.Contains(i.Id) || IsMetalQuote(i) || (i.Type == InstrumentType.Currency
                                  && currencies.Contains(i.QuoteSymbol![..Math.Min(3, i.QuoteSymbol.Length)]))))
            .ToList();
    }

    private static bool IsMetalQuote(Instrument instrument) =>
        PreciousMetals.Quotes.Any(q => string.Equals(q.QuoteSymbol, instrument.QuoteSymbol, StringComparison.OrdinalIgnoreCase));

    /// <summary>Pobiera bieżące notowania i zapisuje je (także jako punkt historii z dzisiejszą datą).</summary>
    public async Task<QuoteRefreshResult> RefreshQuotesAsync(CancellationToken ct = default)
    {
        if (!await signals.QuoteRefreshGate.WaitAsync(0, ct))
        {
            return new QuoteRefreshResult(0, 0, clock.UtcNow, ["Odświeżanie już trwa."]);
        }

        try
        {
            var set = await GetRefreshSetAsync(ct);
            var updated = new Dictionary<Guid, Action<Instrument>>();
            var points = new List<PricePoint>();

            void Apply(Instrument instrument, QuoteDto q, string? origin, DataOrigin dataOrigin)
            {
                var now = clock.UtcNow;
                var marketTime = q.MarketTime?.UtcDateTime;
                updated[instrument.Id] = i =>
                {
                    i.PreviousClose = q.PreviousClose ?? PreviousCloseWithout(i, marketTime);
                    i.LastPrice = q.Price;
                    i.DayHigh = q.DayHigh;
                    i.DayLow = q.DayLow;
                    i.Volume = q.Volume;
                    i.LastPriceTimeUtc = marketTime;
                    i.QuoteUpdatedAtUtc = now;
                    i.QuoteSource = origin;
                    i.QuoteOrigin = dataOrigin;
                };

                // Notowanie bez czasu sesji (arkusz zapasowy) trafia do historii tylko w dzień roboczy po zamknięciu rynku - inaczej piątkowa
                // cena zapisałaby się pod weekend, a wczorajsze zamknięcie (odświeżenie przed sesją) pod dzisiejszą datę.
                if (marketTime is null && !SessionClosedToday(instrument))
                {
                    return;
                }

                var marketDate = marketTime is { } mt
                    ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(mt, AppClock.ResolveZone()))
                    : clock.Today;
                points.Add(new PricePoint
                {
                    InstrumentId = instrument.Id, Date = marketDate, Close = q.Price, High = q.DayHigh, Low = q.DayLow, Volume = q.Volume, Origin = dataOrigin,
                });
            }

            // Źródło bez poprzedniego zamknięcia (zapas - Eulerpool): notowanie z nowszej sesji niż ostatni kurs - ten kurs jest poprzednim
            // zamknięciem; ta sama sesja albo bez czasu - dotychczasowe (inaczej zmiana dnia liczyłaby się od zamknięcia sprzed wielu dni).
            static decimal? PreviousCloseWithout(Instrument current, DateTime? marketTime) =>
                marketTime is { } time && current.LastPriceTimeUtc is { } last && current.LastPrice is > 0
                && DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(time, AppClock.ResolveZone()))
                > DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(last, DateTimeKind.Utc), AppClock.ResolveZone()))
                    ? current.LastPrice
                    : current.PreviousClose;

            bool SessionClosedToday(Instrument instrument)
            {
                var local = clock.LocalNow;
                if (instrument.Type == InstrumentType.Crypto)
                {
                    return true; // notowania całodobowe
                }

                // Zamknięcie sesji: Europa ok. 17:30, USA ok. 22:00 czasu polskiego.
                var closeHour = Currencies.Normalize(instrument.Currency) == Currencies.Usd ? 22.5 : 18.0;
                return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && local.TimeOfDay.TotalHours >= closeHour;
            }

            // Kursy ze źródła danych (łańcuch źródeł, odrzucanie nieprawdopodobnych cen, dziennik źródeł - LocalMarketDataSource).
            var batch = await source.GetQuotesAsync(set, ct);
            foreach (var instrument in set)
            {
                if (batch.Quotes.TryGetValue(instrument.Id, out var found))
                {
                    Apply(instrument, found.Quote, found.Origin, found.DataOrigin);
                }
            }

            if (updated.Count > 0)
            {
                await instruments.PatchAsync(updated, ct); // tylko pola notowań - bez nadpisywania zmian z importu czy edycji
                await prices.UpsertAsync(points, ct);
            }

            await settings.SetTimestampAsync(SettingKeys.LastQuoteRefreshUtc, clock.UtcNow, ct);
            await settings.SetLastBackupQuoteCountAsync(batch.FromBackupSheet, ct);
            events.RaiseMarketDataUpdated(quotesOnly: true);
            logger.LogInformation("Odświeżono notowania: {Updated}/{Requested}", updated.Count, set.Count);
            return new QuoteRefreshResult(set.Count, updated.Count, clock.UtcNow, batch.Errors, batch.FromBackupSheet);
        }
        finally
        {
            signals.QuoteRefreshGate.Release();
        }
    }

    public string BackupSourceName => backup.Name;

    /// <summary>Symbole, których lista do arkusza użyje bez formuły zapasowej (podpowiedź w edycji instrumentu).</summary>
    public string? DescribeBackupMapping(Instrument instrument) => backup.AutomaticMapping(instrument);

    /// <summary>Lista do wklejenia w arkusz źródła zapasowego - wszystkie odświeżane instrumenty.</summary>
    public async Task<string> BuildBackupTemplateAsync(char argumentSeparator, CancellationToken ct = default) =>
        backup.BuildTemplate(await GetRefreshSetAsync(ct), argumentSeparator);

    /// <summary>Strefa giełd amerykańskich - godziny notowań przed sesją i po sesji.</summary>
    private static readonly TimeZoneInfo? NewYork = TimeZoneInfo.TryFindSystemTimeZoneById("America/New_York", out var zone) ? zone : null;

    /// <summary>
    /// Czy trwają notowania pozasesyjne w USA: przed sesją 4:00-9:30 albo po sesji 16:00-20:00 czasu nowojorskiego (z kwadransem zapasu
    /// na ostatnie transakcje po sesji), w dni robocze.
    /// </summary>
    public static bool IsUsExtendedHours(DateTime utc)
    {
        if (NewYork is null)
        {
            return false;
        }

        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, NewYork);
        var hours = local.TimeOfDay.TotalHours;
        return local.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && (hours is >= 4 and < 9.5 || hours is >= 16 and < 20.25);
    }

    /// <summary>Akcje i ETF-y notowane w USA (symbol Yahoo bez sufiksu giełdy) - tylko one mają notowania pozasesyjne.</summary>
    public static bool HasUsExtendedHours(Instrument instrument) =>
        instrument.Type is InstrumentType.Stock or InstrumentType.Etf
        && Currencies.Normalize(instrument.Currency) == Currencies.Usd
        && instrument.QuoteSymbol is { Length: > 0 } symbol && symbol.IndexOfAny(['.', '=', '^']) < 0;

    /// <summary>
    /// Notowania pozasesyjne (pre-market / after-hours) walorów z USA - osobna informacja przy cenie. Wycena portfela, historia i wskaźniki
    /// zostają przy cenach sesji regularnej: obrót poza sesją jest mały, a indeksy i pozostałe giełdy takich notowań nie mają.
    /// Jedno zapytanie na walor, więc tylko w godzinach tych notowań.
    /// </summary>
    public async Task<int> RefreshExtendedHoursAsync(CancellationToken ct = default)
    {
        if (!IsUsExtendedHours(clock.UtcNow))
        {
            return 0;
        }

        var found = await source.GetExtendedQuotesAsync((await GetRefreshSetAsync(ct)).Where(HasUsExtendedHours).ToList(), ct);
        var patches = found.ToDictionary(f => f.Key, f => (Action<Instrument>)(i =>
            (i.ExtendedPrice, i.ExtendedPriceTimeUtc, i.ExtendedSession) = (f.Value.Price, f.Value.Time.UtcDateTime, f.Value.Session.ToDomain())));
        if (patches.Count > 0)
        {
            await instruments.PatchAsync(patches, ct);
            events.RaiseMarketDataUpdated(quotesOnly: true);
        }

        return patches.Count;
    }

    /// <summary>
    /// Sektory posiadanych i obserwowanych akcji, które go nie mają - z profilu spółki u źródła danych, po polsku. Uzupełniane są tylko
    /// puste pola: sektor wpisany ręcznie w katalogu zostaje. Do zakładki Wskaźniki → Struktura (ETF-y i obligacje grupują się same).
    /// </summary>
    public async Task<int> FillMissingSectorsAsync(CancellationToken ct = default)
    {
        var missing = (await GetRefreshSetAsync(ct))
            .Where(i => i.Type == InstrumentType.Stock && string.IsNullOrWhiteSpace(i.Sector) && !string.IsNullOrWhiteSpace(i.QuoteSymbol))
            .ToList();
        var patches = (await source.GetSectorsAsync(missing, ct)).ToDictionary(f => f.Key, f =>
        {
            var polish = InstrumentSectors.ToPolish(f.Value);
            // Tylko gdy pole wciąż puste - ręczna edycja w trakcie pobierania wygrywa.
            return (Action<Instrument>)(i => i.Sector = string.IsNullOrWhiteSpace(i.Sector) ? polish : i.Sector);
        });
        if (patches.Count > 0)
        {
            await instruments.PatchAsync(patches, ct);
            events.RaiseMarketDataUpdated();
        }

        return patches.Count;
    }

    public async Task<(int Requested, BackupQuoteReadout Readout)> CheckBackupSourceAsync(Guid adminId, string url, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        url = SettingsService.ValidateBackupQuoteSheetUrl(url);
        var set = await GetRefreshSetAsync(ct);
        return (set.Count, await backup.ReadAsync(url, set, ct));
    }

    /// <summary>Uzupełnia historię notowań instrumentu: od <paramref name="from"/>, od ostatniego notowania albo <see cref="HistoryYears"/> lat wstecz.</summary>
    public async Task<int> LoadHistoryAsync(Instrument instrument, DateOnly? from = null, CancellationToken ct = default) =>
        string.IsNullOrWhiteSpace(instrument.QuoteSymbol) ? 0 : await SaveHistoryAsync(await source.GetHistoryAsync(instrument, HistoryStart(instrument, from), ct), ct);

    /// <summary>
    /// Początek pobrania historii: od znacznika ciągłości pobranej historii (<see cref="Instrument.HistoryLoadedUntil"/>), nie od ostatniego punktu
    /// w bazie - odświeżanie notowań zapisuje dzisiejszą cenę, więc po kilkudniowej przerwie dni między nimi zostałyby pominięte na zawsze. Jawne
    /// „od” późniejsze niż znacznik też nie może przeskoczyć luki (zapisany po pobraniu znacznik = dziś oznacza ciągłą historię).
    /// </summary>
    private DateOnly HistoryStart(Instrument instrument, DateOnly? from)
    {
        var start = from ?? (instrument.HistoryLoadedUntil is { } loaded ? loaded.AddDays(-5) : clock.Today.AddYears(-HistoryYears));
        if (from is { } requested && instrument.HistoryLoadedUntil is { } loadedUntil && requested > loadedUntil)
        {
            start = loadedUntil.AddDays(-5);
        }

        return start;
    }

    /// <summary>
    /// Zapis pobranej historii: świece dostawcy oznaczają zakres od początku pobrania do dziś jako pobrany (znacznik ciągłości), same zamknięcia
    /// z zapasu - nie (dostawca uzupełni później pełne świece). Zwraca liczbę pobranych notowań.
    /// </summary>
    private async Task<int> SaveHistoryAsync(HistoryFetchResult result, CancellationToken ct)
    {
        var instrument = result.Instrument;
        if (result.PrimaryCount > 0)
        {
            await prices.UpsertAsync(result.Bars.Select(b => ToPoint(instrument.Id, b, result.DataOrigin)).ToList(), ct);
            // Pobrany ciągły zakres start..dziś - początek zapamiętany, żeby nie ściągać tej samej historii wstecz ponownie.
            var today = clock.Today;
            var loadedFrom = instrument.HistoryLoadedFrom is { } f && f <= result.From ? f : result.From;
            instrument.HistoryLoadedUntil = today;
            instrument.HistoryLoadedFrom = loadedFrom;
            await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>>
            {
                [instrument.Id] = i => (i.HistoryLoadedUntil, i.HistoryLoadedFrom) = (today, loadedFrom),
            }, ct);
        }

        if (result.BackupCloses.Count > 0)
        {
            await prices.UpsertAsync(result.BackupCloses.Select(b => new PricePoint { InstrumentId = instrument.Id, Date = b.Date, Close = b.Close }).ToList(), ct);
            // Jeśli dostawca podstawowy nie zwrócił nic, a ostatnie notowanie z zapasu jest sprzed ponad 60 dni (walor wycofany z giełdy,
            // np. przejęta spółka), oznaczamy zakres jako pobrany i uzupełniamy brakującą datę ostatniego notowania - inaczej EnsureHistoryAsync
            // pytałoby co 15 minut o 10 lat od nowa, a walor bez LastPriceTimeUtc trafiałby wciąż do zapytań o bieżący kurs.
            var latestBar = result.BackupCloses.MaxBy(b => b.Date)!;
            if (result.PrimaryCount == 0 && latestBar.Date < clock.Today.AddDays(-60))
            {
                var today = clock.Today;
                var loadedFrom = instrument.HistoryLoadedFrom is { } f && f <= result.From ? f : result.From;
                var lastTime = latestBar.Date.ToDateTime(new TimeOnly(16, 0), DateTimeKind.Utc);
                instrument.HistoryLoadedUntil = today;
                instrument.HistoryLoadedFrom = loadedFrom;
                instrument.LastPriceTimeUtc ??= lastTime;
                instrument.LastPrice ??= latestBar.Close;
                await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>>
                {
                    [instrument.Id] = i =>
                    {
                        (i.HistoryLoadedUntil, i.HistoryLoadedFrom) = (today, loadedFrom);
                        i.LastPriceTimeUtc ??= lastTime;
                        i.LastPrice ??= latestBar.Close;
                    },
                }, ct);
            }
        }

        return result.PrimaryCount + result.BackupCloses.Count;
    }

    private static PricePoint ToPoint(Guid instrumentId, BarDto b, DataOrigin origin) =>
        new() { InstrumentId = instrumentId, Date = b.Date, Close = b.Close, Open = b.Open, High = b.High, Low = b.Low, Volume = b.Volume, Origin = origin };

    /// <summary>
    /// Zadanie dzienne: zapychacze Yahoo zapisane w historii posiadanych i obserwowanych akcji i ETF-ów (płaska linia na wykresie) - źródło danych
    /// pyta o te dni ponownie, a dni wciąż puste uzupełnia zamknięciami z zapasu (<see cref="IMarketDataSource.RepairFillersAsync"/>). Zwraca
    /// liczbę uzupełnionych dni.
    /// </summary>
    public async Task<int> RepairFillersAsync(CancellationToken ct = default)
    {
        var repaired = 0;
        await foreach (var result in source.RepairFillersAsync(await GetRefreshSetAsync(ct), ct))
        {
            await prices.UpsertAsync(result.Bars.Select(b => ToPoint(result.Instrument.Id, b, result.DataOrigin)).ToList(), ct);
            repaired += result.Bars.Count;
        }

        if (repaired > 0)
        {
            events.RaiseMarketDataUpdated();
        }

        return repaired;
    }

    /// <summary>
    /// Uzupełnienie historii używanych instrumentów. <paramref name="onlyMissing"/> = tylko instrumenty,
    /// dla których historii jeszcze nie pobrano (np. świeżo zaimportowane) - wywoływane po każdym odświeżeniu notowań.
    /// </summary>
    public async Task<int> EnsureHistoryAsync(bool onlyMissing = false, CancellationToken ct = default)
    {
        var allTx = await transactions.GetByBrokerAccountsAsync((await accounts.GetAllAsync(ct)).Select(a => a.Id).ToList(), ct);
        var firstDates = allTx.Where(t => t.InstrumentId is not null).GroupBy(t => t.InstrumentId!.Value)
            .ToDictionary(g => g.Key, g => g.Min(t => t.TradeDate));
        DateOnly DesiredStart(Instrument i)
        {
            var start = clock.Today.AddYears(-HistoryYears);
            return firstDates.TryGetValue(i.Id, out var first) && first.AddDays(-7) < start ? first.AddDays(-7) : start;
        }

        // Brak historii albo pobrana od zbyt późnej daty (np. sprzed zmiany głębokości) - pobranie wstecz, jednorazowo.
        bool NeedsBackfill(Instrument i) => i.HistoryLoadedFrom is not { } from || from > DesiredStart(i).AddDays(7);

        var now = clock.UtcNow;
        var requests = new List<HistoryRequest>();
        foreach (var instrument in (await GetRefreshSetAsync(ct)).Where(i =>
                     !onlyMissing || (!i.IsLikelyDelisted(now) && (i.HistoryLoadedUntil is null || NeedsBackfill(i)))))
        {
            DateOnly? from = null;
            if (NeedsBackfill(instrument))
            {
                from = DesiredStart(instrument);
            }
            else if (instrument.HistoryLoadedUntil is { } loaded && loaded >= clock.Today)
            {
                continue;
            }

            requests.Add(new HistoryRequest(instrument, HistoryStart(instrument, from)));
        }

        // Źródło danych pobiera po kolei (przerwy, zapas po awarii, stan źródeł) - każdy wynik zapisany od razu.
        var total = 0;
        await foreach (var result in source.GetHistoriesAsync(requests, ct))
        {
            total += await SaveHistoryAsync(result, ct);
        }

        if (total > 0)
        {
            events.RaiseMarketDataUpdated();
        }

        return total;
    }

    /// <summary>
    /// Notowania waloru z ciągu dnia - wykresy „1D” (bieżąca sesja co 5 minut, z fazami przed i po sesji w USA) i „1T” (5 ostatnich sesji
    /// co 30 minut) - ze źródła notowań waloru (<paramref name="quoteSource"/>: sam walor albo źródło z wersji użytkownika). Null - walor bez
    /// notowań u dostawcy (obligacje skarbowe, wycena ręczna) albo dostawca chwilowo nie odpowiada; odpowiedź pamiętana przez minutę
    /// (<see cref="IntradayQuoteCache"/>).
    /// </summary>
    public async Task<IntradaySeries?> GetIntradayAsync(Instrument quoteSource, IntradayRange range, CancellationToken ct = default)
    {
        if (quoteSource.QuoteSymbol is not { Length: > 0 } symbol || quoteSource.Type == InstrumentType.TreasuryBond)
        {
            return null;
        }

        var now = clock.UtcNow;
        if (intradayCache.TryGet(symbol, range, now, out var cached))
        {
            return cached;
        }

        var series = await source.GetIntradayAsync(quoteSource, range.ToSpan(), ct) is { } sourced
            ? sourced.Response.ToSeries() with { Source = sourced.Origin, RefreshMinutes = sourced.RefreshMinutes }
            : null;

        if (range == IntradayRange.Week && series is { FirstSessionDate: { } firstDay })
        {
            series = await WithCloseBeforeFromHistoryAsync(quoteSource.Id, series, firstDay, ct);
        }

        intradayCache.Set(symbol, range, now, series);
        return series;
    }

    /// <summary>
    /// Kurs sprzed tygodnia (zamknięcie sesji przed pierwszą na wykresie „1T”) z historii dziennej - Yahoo podaje w tym zakresie dla części
    /// giełd (GPW, Tokio) zamknięcie pierwszej sesji, więc zmiana tygodnia pomijała jej ruch. Gdy historia nie sięga pierwszej sesji
    /// (nowy walor, zaległe pobieranie), zostaje wartość dostawcy - ostatnie zamknięcie sprzed luki byłoby starsze niż tydzień.
    /// </summary>
    private async Task<IntradaySeries> WithCloseBeforeFromHistoryAsync(Guid instrumentId, IntradaySeries series, DateOnly firstDay, CancellationToken ct)
    {
        var days = await prices.GetAsync(instrumentId, firstDay.AddDays(-14), firstDay, ct);
        return days.Any(d => d.Date == firstDay) && days.Where(d => d.Date < firstDay).MaxBy(d => d.Date) is { } before
            ? series with { PreviousClose = before.Close }
            : series;
    }

    public async Task<IReadOnlyList<PricePoint>> GetHistoryAsync(Guid instrumentId, DateOnly? from = null, CancellationToken ct = default)
    {
        var history = await prices.GetAsync(instrumentId, from, null, ct);
        if (history.Count < 2 && await instruments.GetByIdAsync(instrumentId, ct) is { QuoteSymbol: not null } instrument)
        {
            await LoadHistoryAsync(instrument, from ?? clock.Today.AddYears(-HistoryYears), ct);
            history = await prices.GetAsync(instrumentId, from, null, ct);
        }

        return history;
    }
}
