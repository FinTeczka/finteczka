using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using System.Text.RegularExpressions;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Wynik wczytania historii notowań z pliku.</summary>
public sealed record HistoryImportResult(int Count, DateOnly From, DateOnly To);

/// <summary>
/// Sprawdzenie pliku z historią notowań przed zapisem. <see cref="NeedsConfirmation"/> - nie było z czym porównać albo ceny transakcji
/// budzą wątpliwość: administrator musi potwierdzić, że plik dotyczy tego waloru (historia jest wspólna dla wszystkich).
/// </summary>
public sealed record HistoryFileCheck(int Count, DateOnly From, DateOnly To, decimal FirstClose, decimal LastClose, bool NeedsConfirmation, string Message);

/// <summary>Wynik scalenia duplikatu z walorem docelowym.</summary>
public sealed record InstrumentMergeResult(int Transactions, int PricePoints, IReadOnlyList<string> FilledFields);

public sealed record InstrumentSearchItem(string QuoteSymbol, string Symbol, string Name, string? Exchange, string? Type, Guid? ExistingId,
    string? ExchangeCode = null);

public sealed class InstrumentInput
{
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Isin { get; set; }
    public string? Exchange { get; set; }
    public string Currency { get; set; } = Currencies.Pln;
    public InstrumentType Type { get; set; } = InstrumentType.Stock;
    public string? QuoteSymbol { get; set; }
    public string? Country { get; set; }
    public string? Sector { get; set; }
    public string? Website { get; set; }
    /// <summary>Na domyślnej liście obserwowanych (kopiowanej nowym użytkownikom) - ustawia administrator.</summary>
    public bool IsWatched { get; set; }
    /// <summary>False - walor oznaczony jako wycofany z giełdy (nie są dla niego pobierane bieżące notowania, historia ani kalendarz).</summary>
    public bool IsActive { get; set; } = true;
    /// <summary>Formuła do arkusza Google (zapasowe źródło cen) albo sam symbol Google Finance, np. LON:NTSX.</summary>
    public string? BackupQuoteFormula { get; set; }
    /// <summary>
    /// Wartość nominalna jednej obligacji (tylko rodzaj „Obligacje”) - kurs z Catalyst w procentach nominału staje się ceną sztuki. Dane bazy
    /// głównej: we własnej wersji użytkownika bez zmian.
    /// </summary>
    public decimal? NominalValue { get; set; }

    // --- Warunki opcji (tylko rodzaj „Opcja”) - dane bazy głównej, jak nominał ---
    public string? UnderlyingSymbol { get; set; }
    public Guid? UnderlyingInstrumentId { get; set; }
    public OptionRight? OptionRight { get; set; }
    public decimal? StrikePrice { get; set; }
    public DateOnly? ExpiryDate { get; set; }
    /// <summary>Akcje na kontrakt; puste - 100.</summary>
    public decimal? ContractMultiplier { get; set; }
}

/// <summary>
/// Katalog instrumentów (tickerów) wspólny dla wszystkich użytkowników: dodawać może każdy (np. z wyszukiwarki przy operacji),
/// zmieniać i usuwać - tylko administrator, bo zmiana (np. symbolu notowań) działa u wszystkich.
/// </summary>
public sealed class InstrumentService(
    IInstrumentRepository instruments,
    IUserRepository users,
    IWatchlistRepository watchlist,
    ITransactionRepository transactions,
    IPriceHistoryRepository prices,
    ILogoRepository logoRepository,
    IValuationRepository valuations,
    IInstrumentOverrideRepository overrides,
    IAiAnalysisRepository aiAnalyses,
    ISettingsRepository settings,
    InstrumentCatalog catalog,
    IMarketDataSource source,
    LogoService logos,
    AppEvents events,
    BackgroundSignals signals,
    IAppClock clock,
    ILogger<InstrumentService> logger)
{
    public Task<IReadOnlyList<Instrument>> GetAllAsync(CancellationToken ct = default) => instruments.GetAllAsync(ct);

    public Task<Instrument?> GetAsync(Guid id, CancellationToken ct = default) => instruments.GetByIdAsync(id, ct);

    public Task<IReadOnlyList<Instrument>> SearchLocalAsync(string text, int max = 20, CancellationToken ct = default) =>
        instruments.SearchAsync(text, max, ct);

    /// <summary>Katalog użytkownika: baza główna z jego zmianami i jego prywatne walory (administrator - także prywatne innych).</summary>
    public async Task<IReadOnlyList<Instrument>> GetVisibleAsync(Guid userId, CancellationToken ct = default) =>
        await catalog.GetVisibleAsync(userId, othersPrivate: await users.GetByIdAsync(userId, ct) is { IsAdmin: true, IsActive: true }, ct);

    /// <summary>Walor w widoku użytkownika (z jego zmianami); null - nie istnieje albo jest prywatny innego użytkownika.</summary>
    public Task<Instrument?> GetForUserAsync(Guid userId, Guid id, CancellationToken ct = default) => catalog.GetAsync(userId, id, ct);

    public Task<InstrumentOverride?> GetUserVersionAsync(Guid userId, Guid id, CancellationToken ct = default) => overrides.GetAsync(userId, id, ct);

    public Task<IReadOnlyList<InstrumentOverride>> GetUserVersionsAsync(Guid userId, CancellationToken ct = default) => overrides.GetForUserAsync(userId, ct);

    /// <summary>
    /// Formularz własnej wersji: dane, jakie użytkownik widzi; przy prywatnej kopii z własnymi notowaniami - jej waluta i formuła zapasowa
    /// (widok waloru zostaje w walucie bazy głównej).
    /// </summary>
    public async Task<InstrumentInput> GetUserVersionInputAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var view = await catalog.GetAsync(userId, id, ct) ?? throw new DomainException("Instrument nie istnieje.");
        var input = ToInput(view);
        if (await overrides.GetAsync(userId, id, ct) is { QuoteInstrumentId: { } sourceId }
            && await instruments.GetByIdAsync(sourceId, ct) is { } copy && copy.OwnerUserId == userId && view.OwnerUserId is null)
        {
            (input.Currency, input.BackupQuoteFormula) = (copy.Currency, copy.BackupQuoteFormula);
        }

        return input;
    }

    /// <summary>Wyszukiwanie w katalogu użytkownika (bez cudzych walorów prywatnych), nazwy z jego wersji.</summary>
    public async Task<IReadOnlyList<Instrument>> SearchLocalAsync(Guid userId, string text, int max = 20, CancellationToken ct = default)
    {
        var found = await instruments.SearchAsync(text, max, userId, ct);
        var views = (await catalog.GetAsync(userId, found.Select(i => i.Id).ToList(), ct)).ToDictionary(i => i.Id);
        return found.Select(i => views.GetValueOrDefault(i.Id) ?? i).ToList();
    }

    /// <summary>Wyszukiwanie u dostawcy notowań, z oznaczeniem instrumentów już obecnych w katalogu.</summary>
    public async Task<IReadOnlyList<InstrumentSearchItem>> SearchOnlineAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
        {
            return [];
        }

        IReadOnlyList<SymbolSearchResult> found;
        try
        {
            found = await source.SearchAsync(query.Trim(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Wyszukiwanie instrumentów nie powiodło się");
            found = [];
        }

        var result = new List<InstrumentSearchItem>();
        foreach (var f in found)
        {
            var existing = await instruments.GetByQuoteSymbolAsync(f.Symbol, ct);
            result.Add(new InstrumentSearchItem(f.Symbol, DisplaySymbol(f.Symbol), f.Name, f.ExchangeDisplay ?? f.Exchange, f.Type, existing?.Id, f.Exchange));
        }

        return result;
    }

    /// <summary>Zwraca instrument z katalogu lub tworzy go na podstawie notowania u dostawcy.</summary>
    public async Task<Instrument> GetOrCreateFromQuoteSymbolAsync(string quoteSymbol, CancellationToken ct = default)
    {
        quoteSymbol = quoteSymbol.Trim().ToUpperInvariant();
        var existing = await instruments.GetByQuoteSymbolAsync(quoteSymbol, ct);
        if (existing is not null)
        {
            return existing;
        }

        var quote = await source.LookupAsync(quoteSymbol, ct) ?? throw new DomainException($"Nie znaleziono notowań dla symbolu {quoteSymbol}.");

        // Opcja: warunki z symbolu OCC (Yahoo: AAPL250117C00200000), symbol i nazwa - z warunków, kraj - instrumentu bazowego.
        var option = OptionContract.TryParseOcc(quoteSymbol, OptionContract.DefaultMultiplier, out var contract) ? contract : null;
        var type = option is not null ? InstrumentType.Option : MapType(quote.InstrumentType);
        var underlying = option is null ? null : await instruments.GetByQuoteSymbolAsync(option.Underlying, ct);
        var instrument = new Instrument
        {
            Symbol = DisplaySymbol(quoteSymbol),
            Name = string.IsNullOrWhiteSpace(quote.Name) ? DisplaySymbol(quoteSymbol) : quote.Name!,
            QuoteSymbol = quoteSymbol,
            Currency = Currencies.Normalize(quote.Currency),
            Exchange = quote.Exchange,
            Type = type,
            Country = GuessCountry(quote.Exchange, type),
            LastPrice = quote.Price,
            PreviousClose = quote.PreviousClose,
            DayHigh = quote.DayHigh,
            DayLow = quote.DayLow,
            Volume = quote.Volume,
            LastPriceTimeUtc = quote.MarketTimeUtc,
            QuoteUpdatedAtUtc = clock.UtcNow,
        };
        if (option is not null)
        {
            SetOptionTerms(instrument, option, underlying);
        }

        await instruments.AddAsync(instrument, ct);
        await TryEnsureLogoAsync(instrument, ct);
        events.RaiseMarketDataUpdated();
        signals.RequestQuoteRefresh();
        return instrument;
    }

    /// <summary>
    /// Warunki opcji w walorze: symbol jak w raportach IB, nazwa po polsku, instrument bazowy (walor z katalogu, gdy jest - także jego kraj
    /// do PIT/ZG).
    /// </summary>
    public static void SetOptionTerms(Instrument instrument, OptionContract option, Instrument? underlying)
    {
        instrument.Type = InstrumentType.Option;
        instrument.Symbol = option.IbSymbol;
        instrument.Name = option.DisplayName;
        (instrument.UnderlyingSymbol, instrument.OptionRight, instrument.StrikePrice, instrument.ExpiryDate, instrument.ContractMultiplier) =
            (option.Underlying, option.Right, option.Strike, option.Expiry, option.Multiplier);
        instrument.UnderlyingInstrumentId = underlying?.Id;
        instrument.Country = underlying?.Country ?? instrument.Country;
    }

    /// <summary>
    /// Walor dodany ręcznie (spoza wyszukiwarki notowań): u administratora - do bazy głównej, u pozostałych - prywatny (widzi go tylko autor;
    /// administrator może go przenieść do bazy głównej albo scalić z walorem z Yahoo).
    /// </summary>
    public async Task<Instrument> CreateManualAsync(Guid userId, InstrumentInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        Validate(input);
        var isAdmin = await users.GetByIdAsync(userId, ct) is { IsAdmin: true, IsActive: true };
        if (!isAdmin)
        {
            input.IsWatched = false; // domyślną listę obserwowanych ustala administrator
        }

        if (!string.IsNullOrWhiteSpace(input.QuoteSymbol) && await instruments.GetByQuoteSymbolAsync(input.QuoteSymbol.Trim(), userId, ct) is not null)
        {
            throw new DomainException("Instrument o tym symbolu notowań już istnieje.");
        }

        var instrument = new Instrument { CreatedByUserId = userId, OwnerUserId = isAdmin ? null : userId };
        Apply(instrument, input);
        await instruments.AddAsync(instrument, ct);
        await TryEnsureLogoAsync(instrument, ct);
        events.RaiseMarketDataUpdated();
        return instrument;
    }

    /// <summary>Zmiana waloru w bazie (wszyscy widzą zmianę): baza główna - administrator, walor prywatny - jego właściciel.</summary>
    public async Task<Instrument> UpdateAsync(Guid userId, Guid id, InstrumentInput input, CancellationToken ct = default)
    {
        var instrument = await instruments.GetByIdAsync(id, ct) ?? throw new DomainException("Instrument nie istnieje.");
        await EnsureCanChangeAsync(userId, instrument, ct);
        Validate(input);
        if (instrument.OwnerUserId is not null)
        {
            input.IsWatched = false;
        }

        var websiteChanged = instrument.Website != input.Website;
        var quoteSymbol = instrument.QuoteSymbol;
        var wasActive = instrument.IsActive;
        var factor = instrument.PercentOfNominalFactor;
        Apply(instrument, input);
        instrument.NeedsReview = false; // poprawiony przez administratora
        // Poprawiony nominał obligacji notowanej w procentach nominału (np. 100 zamiast 1000): kursy policzone starym nominałem - w skali nowego.
        var rescale = factor is { } before && instrument.PercentOfNominalFactor is { } after && after != before && instrument.QuoteSymbol == quoteSymbol
            ? after / before
            : (decimal?)null;
        if (rescale is { } k)
        {
            (instrument.LastPrice, instrument.PreviousClose, instrument.DayHigh, instrument.DayLow) =
                (instrument.LastPrice * k, instrument.PreviousClose * k, instrument.DayHigh * k, instrument.DayLow * k);
        }

        await instruments.UpdateAsync(instrument, ct);
        if (rescale is { } scale)
        {
            await prices.UpsertAsync((await prices.GetAsync(instrument.Id, ct: ct)).Select(p => new PricePoint
            {
                InstrumentId = p.InstrumentId, Date = p.Date, Close = p.Close * scale, Open = p.Open * scale, High = p.High * scale, Low = p.Low * scale,
                Volume = p.Volume, Origin = p.Origin,
            }).ToList(), ct);
        }
        if (websiteChanged)
        {
            await TryEnsureLogoAsync(instrument, ct, force: true);
        }

        if (instrument.QuoteSymbol != quoteSymbol)
        {
            // Notowania starego symbolu (inny walor, waluta albo kalendarz giełdy) nie mogą zostać w dniach, których nowy symbol nie ma.
            if (quoteSymbol is not null)
            {
                await prices.DeleteForInstrumentAsync(instrument.Id, ct);
            }

            signals.RequestQuoteRefresh(); // nowy symbol notowań - kurs i historia od razu, nie przy kolejnym cyklu odświeżania
        }
        else if (!wasActive && instrument.IsActive && !string.IsNullOrWhiteSpace(instrument.QuoteSymbol))
        {
            signals.RequestQuoteRefresh(); // reaktywowany walor (odznaczono „Wycofany z giełdy”) - kurs od razu
        }

        events.RaiseMarketDataUpdated();
        return instrument;
    }

    /// <summary>
    /// Historia notowań z pliku CSV (np. stooq) - dla instrumentów, których historii nie ma w Yahoo (indeksy GPW). Dalsze dni
    /// dopisuje odświeżanie notowań. Historia waloru z bazy głównej jest wspólna dla wszystkich - wczytuje ją administrator; walor prywatny - też autor.
    /// </summary>
    /// <summary>Sprawdza plik bez zapisu (podgląd przed wczytaniem); plik innego waloru - wyjątek z opisem różnicy.</summary>
    public async Task<HistoryFileCheck> CheckHistoryAsync(Guid userId, Guid instrumentId, string csv, CancellationToken ct = default)
    {
        var instrument = await instruments.GetByIdAsync(instrumentId, ct) ?? throw new DomainException("Instrument nie istnieje.");
        await EnsureCanChangeAsync(userId, instrument, ct);
        var bars = PriceHistoryCsv.Parse(csv);
        return await CheckFileAsync(instrument, bars, ct);
    }

    /// <param name="confirmed">Administrator potwierdził, że plik dotyczy waloru - wymagane, gdy sprawdzenie nie miało punktu odniesienia.</param>
    public async Task<HistoryImportResult> ImportHistoryAsync(Guid userId, Guid instrumentId, string csv, bool confirmed = false, CancellationToken ct = default)
    {
        var instrument = await instruments.GetByIdAsync(instrumentId, ct) ?? throw new DomainException("Instrument nie istnieje.");
        await EnsureCanChangeAsync(userId, instrument, ct);
        var bars = PriceHistoryCsv.Parse(csv);
        var last = bars[^1];
        var check = await CheckFileAsync(instrument, bars, ct);
        if (check.NeedsConfirmation && !confirmed)
        {
            throw new DomainException($"{check.Message} Potwierdź, że plik dotyczy {instrument.Symbol}.");
        }

        await prices.UpsertAsync(bars.Select(b => new PricePoint
        {
            InstrumentId = instrument.Id,
            Date = b.Date,
            Close = b.Close,
            Open = b.Open,
            High = b.High,
            Low = b.Low,
            Volume = b.Volume,
        }).ToList(), ct);
        var from = bars[0].Date;
        await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>>
        {
            [instrument.Id] = i => i.HistoryLoadedFrom = i.HistoryLoadedFrom is { } f && f <= from ? f : from,
        }, ct);
        logger.LogInformation("Wczytano historię {Symbol} z pliku: {Count} notowań {From}-{To} ({Check})", instrument.Symbol, bars.Count, from, last.Date,
            check.NeedsConfirmation ? "potwierdzone przez administratora: " + check.Message : check.Message);
        events.RaiseMarketDataUpdated();
        return new HistoryImportResult(bars.Count, from, last.Date);
    }

    private const decimal MaxHistoryDeviation = 0.25m;
    private const int MaxHistoryReferenceDays = 14;

    /// <summary>
    /// Plik innego waloru (np. WIG zamiast WIG20) nadpisałby wspólną historię. Najpierw porównanie z zapisanymi notowaniami i bieżącym kursem
    /// (różnica - plik odrzucony), bez nich - z cenami transakcji kupna i sprzedaży tego waloru (różnica albo brak transakcji blisko dat
    /// z pliku - potrzebne potwierdzenie administratora).
    /// </summary>
    private async Task<HistoryFileCheck> CheckFileAsync(Instrument instrument, IReadOnlyList<PriceBar> bars, CancellationToken ct)
    {
        HistoryFileCheck Result(bool confirm, string message) => new(bars.Count, bars[0].Date, bars[^1].Date, bars[0].Close, bars[^1].Close, confirm, message);
        if (EnsureFileMatches(instrument, bars, await prices.GetAsync(instrument.Id, ct: ct)) is { } checkedAgainst)
        {
            return Result(false, $"Zgodny z {checkedAgainst}.");
        }

        // Ceny z transakcji: po ostatnim splicie (wcześniejsze nie pasują do skorygowanych zamknięć), w walucie waloru.
        var operations = await transactions.GetByInstrumentAsync(instrument.Id, ct);
        var lastSplit = operations.Where(t => t.Type == TransactionType.Split).Select(t => t.TradeDate).DefaultIfEmpty(DateOnly.MinValue).Max();
        var ratios = operations
            .Where(t => t.Type is TransactionType.Buy or TransactionType.Sell && t.Price > 0 && t.TradeDate > lastSplit
                        && (t.PriceCurrency is null || Currencies.Normalize(t.PriceCurrency) == Currencies.Normalize(instrument.Currency)))
            .Select(t => (Trade: t, Nearest: Nearest(bars, t.TradeDate)))
            .Where(x => x.Nearest.Days <= MaxHistoryReferenceDays)
            .Select(x => x.Nearest.Bar.Close / x.Trade.Price)
            .Order().ToList();
        var pl = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
        if (ratios.Count == 0)
        {
            return Result(true, $"Brak punktu odniesienia: {instrument.Symbol} nie ma zapisanej historii z tego okresu, bieżącego kursu ani transakcji "
                                + $"kupna lub sprzedaży blisko dat z pliku - nie da się sprawdzić, czy plik dotyczy {instrument.Symbol} ({instrument.Name}, {instrument.Currency}).");
        }

        var deviation = Math.Abs(ratios[ratios.Count / 2] - 1);
        return deviation <= MaxHistoryDeviation
            ? Result(false, $"Zgodny z cenami {ratios.Count} transakcji kupna i sprzedaży (typowa różnica {deviation.ToString("P0", pl)}).")
            : Result(true, $"Zamknięcia w pliku różnią się od cen {ratios.Count} transakcji kupna i sprzedaży {instrument.Symbol} typowo o {deviation.ToString("P0", pl)} - "
                           + "plik może dotyczyć innego waloru lub innej waluty (albo ceny sprzed nieodnotowanego splitu nie są skorygowane).");
    }

    /// <summary>Opis tego, z czym plik porównano (null - nie było z czym); plik niezgodny z zapisanymi notowaniami lub bieżącym kursem - wyjątek.</summary>
    private static string? EnsureFileMatches(Instrument instrument, IReadOnlyList<PriceBar> bars, IReadOnlyList<PricePoint> stored)
    {
        var pl = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
        var known = stored.Where(p => p.Close > 0).ToDictionary(p => p.Date, p => p.Close);
        var ratios = bars.Where(b => known.ContainsKey(b.Date)).Select(b => b.Close / known[b.Date]).Order().ToList();
        if (ratios.Count > 0 && ratios[ratios.Count / 2] is var median && (median < 1 / (1 + MaxHistoryDeviation) || median > 1 + MaxHistoryDeviation))
        {
            throw new DomainException($"Plik nie pasuje do {instrument.Symbol}: w {ratios.Count} dniach zapisanych już w historii zamknięcia "
                                      + $"z pliku różnią się od nich typowo o {Math.Abs(median - 1).ToString("P0", pl)}.");
        }

        var checkedAgainst = ratios.Count > 0 ? $"historią zapisaną w {ratios.Count} dniach" : null;
        var references = new List<(DateOnly Date, decimal Close, string Label)>();
        if (ratios.Count == 0 && known.Count > 0)
        {
            var nearest = known.MinBy(k => Nearest(bars, k.Key).Days);
            references.Add((nearest.Key, nearest.Value, "zapisane notowanie"));
        }

        if (instrument.LastPrice is > 0 and var price && instrument.LastPriceTimeUtc is { } quoted)
        {
            references.Add((DateOnly.FromDateTime(quoted), price, "bieżący kurs"));
        }

        foreach (var (date, close, label) in references)
        {
            var (days, bar) = Nearest(bars, date);
            if (days > MaxHistoryReferenceDays)
            {
                continue;
            }

            if (Math.Abs(bar.Close / close - 1) > MaxHistoryDeviation)
            {
                throw new DomainException($"Plik nie pasuje do {instrument.Symbol}: zamknięcie w pliku to {bar.Close.ToString("N2", pl)} "
                                          + $"({bar.Date:dd.MM.yyyy}), a {label} {close.ToString("N2", pl)} ({date:dd.MM.yyyy}).");
            }

            checkedAgainst ??= label == "bieżący kurs" ? $"bieżącym kursem ({date:dd.MM.yyyy})" : $"zapisanym notowaniem z {date:dd.MM.yyyy}";
        }

        return checkedAgainst;
    }

    /// <summary>Świeca z pliku najbliższa dacie (świece posortowane po dacie) i odległość w dniach.</summary>
    private static (int Days, PriceBar Bar) Nearest(IReadOnlyList<PriceBar> bars, DateOnly date)
    {
        int lo = 0, hi = bars.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (bars[mid].Date < date)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        var bar = lo > 0 && date.DayNumber - bars[lo - 1].Date.DayNumber < Math.Abs(bars[lo].Date.DayNumber - date.DayNumber) ? bars[lo - 1] : bars[lo];
        return (Math.Abs(bar.Date.DayNumber - date.DayNumber), bar);
    }

    public async Task DeleteAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        var instrument = await instruments.GetByIdAsync(id, ct) ?? throw new DomainException("Instrument nie istnieje.");
        await EnsureCanChangeAsync(userId, instrument, ct);
        if (await transactions.AnyForInstrumentAsync(id, ct))
        {
            throw new DomainException("Instrument jest używany w transakcjach - nie można go usunąć.");
        }

        await prices.DeleteForInstrumentAsync(id, ct);
        await watchlist.DeleteByInstrumentAsync(id, ct);
        await valuations.DeleteForInstrumentAsync(id, ct);
        await overrides.DeleteForInstrumentAsync(id, ct);
        await aiAnalyses.DeleteForInstrumentAsync(id, ct);
        await logoRepository.DeleteAsync(id, ct);
        await instruments.DeleteAsync(id, ct);
        events.RaiseMarketDataUpdated();
    }

    /// <summary>
    /// Własna wersja waloru z bazy głównej (Opis.txt pkt 32): zmienione pola zapisują się tylko u użytkownika, niezmienione idą za bazą
    /// główną. Inny symbol notowań z Yahoo - walor tego symbolu (z bazy głównej) staje się źródłem kursów, przeliczanych na walutę waloru;
    /// symbol spoza Yahoo albo inna waluta - prywatna kopia z własnymi notowaniami. Walor prywatny użytkownik zmienia wprost.
    /// </summary>
    public async Task<Instrument> SaveUserVersionAsync(Guid userId, Guid id, InstrumentInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var master = await instruments.GetByIdAsync(id, ct) is { } found && found.IsVisibleTo(userId) ? found : throw new DomainException("Instrument nie istnieje.");
        if (master.OwnerUserId == userId)
        {
            return await UpdateAsync(userId, id, input, ct);
        }

        if (master.Type == InstrumentType.TreasuryBond)
        {
            throw new DomainException("Obligacje skarbowe wycenia list emisyjny - nie mają własnych wersji.");
        }

        Validate(input);
        static string? Changed(string? value, string? baseValue)
        {
            var v = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            return string.Equals(v, baseValue, StringComparison.Ordinal) ? null : v;
        }

        var existing = await overrides.GetAsync(userId, id, ct);
        var change = existing ?? new InstrumentOverride { UserId = userId, InstrumentId = id };
        change.Symbol = Changed(input.Symbol?.Trim().ToUpperInvariant(), master.Symbol);
        change.Name = Changed(input.Name, master.Name);
        change.Isin = Changed(input.Isin?.Trim().ToUpperInvariant(), master.Isin);
        change.Exchange = Changed(input.Exchange, master.Exchange);
        change.Type = input.Type == master.Type ? null : input.Type;
        change.Country = Changed(Domain.Common.Countries.Normalize(input.Country), master.Country);
        change.Sector = Changed(input.Sector, master.Sector);
        change.Website = Changed(input.Website, master.Website);
        change.QuoteInstrumentId = await QuoteSourceForAsync(userId, master, input, existing?.QuoteInstrumentId, ct);
        change.UpdatedAtUtc = clock.UtcNow;
        if (change.IsEmpty)
        {
            await overrides.DeleteAsync(userId, id, ct);
        }
        else
        {
            await overrides.UpsertAsync(change, ct);
        }

        events.RaisePortfolioChanged(userId);
        events.RaiseMarketDataUpdated();
        return await catalog.GetAsync(userId, id, ct) ?? master;
    }

    /// <summary>Powrót do danych z bazy głównej (prywatna kopia z własnymi notowaniami znika, jeśli nic jej nie używa).</summary>
    public async Task ResetUserVersionAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (await overrides.GetAsync(userId, id, ct) is not { } existing)
        {
            return;
        }

        await overrides.DeleteAsync(userId, id, ct);
        await DropPrivateCopyAsync(userId, existing.QuoteInstrumentId, ct);
        events.RaisePortfolioChanged(userId);
        events.RaiseMarketDataUpdated();
    }

    /// <summary>Administrator przenosi walor prywatny użytkownika do bazy głównej (widzą go wszyscy).</summary>
    public async Task PromoteAsync(Guid adminId, Guid id, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var instrument = await instruments.GetByIdAsync(id, ct) ?? throw new DomainException("Instrument nie istnieje.");
        if (instrument.OwnerUserId is null)
        {
            return;
        }

        await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [id] = i => (i.OwnerUserId, i.NeedsReview) = (null, false) }, ct);
        events.RaiseMarketDataUpdated();
    }

    /// <summary>
    /// Źródło notowań dla wersji użytkownika: null - jak w bazie głównej (ten sam symbol, waluta i formuła zapasowa); inny symbol znany Yahoo -
    /// walor tego symbolu z bazy głównej; inaczej prywatna kopia użytkownika (dotychczasowa albo nowa) z jego symbolem, walutą i formułą.
    /// </summary>
    private async Task<Guid?> QuoteSourceForAsync(Guid userId, Instrument master, InstrumentInput input, Guid? currentSourceId, CancellationToken ct)
    {
        var symbol = string.IsNullOrWhiteSpace(input.QuoteSymbol) ? null : input.QuoteSymbol.Trim().ToUpperInvariant();
        var currency = Currencies.Normalize(input.Currency);
        var current = currentSourceId is { } sourceId ? await instruments.GetByIdAsync(sourceId, ct) : null;
        if (symbol == master.QuoteSymbol && currency == Currencies.Normalize(master.Currency)
            && NormalizeBackupFormula(input.BackupQuoteFormula) == master.BackupQuoteFormula)
        {
            await DropPrivateCopyAsync(userId, currentSourceId, ct);
            return null;
        }

        if (symbol is not null)
        {
            try
            {
                var listed = await GetOrCreateFromQuoteSymbolAsync(symbol, ct); // ten sam papier z innej giełdy - kursy z Yahoo dla wszystkich
                if (listed.Id != master.Id)
                {
                    await DropPrivateCopyAsync(userId, currentSourceId, ct);
                    signals.RequestQuoteRefresh();
                    return listed.Id;
                }
            }
            catch (DomainException)
            {
                // Yahoo nie zna symbolu - prywatna kopia z własnymi notowaniami.
            }
        }

        var copy = current is { } c && c.OwnerUserId == userId ? c : new Instrument { OwnerUserId = userId, CreatedByUserId = userId };
        var isNew = copy != current;
        Apply(copy, input);
        (copy.IsWatched, copy.NeedsReview) = (false, false);
        if (isNew)
        {
            await instruments.AddAsync(copy, ct);
        }
        else
        {
            await instruments.UpdateAsync(copy, ct);
        }

        signals.RequestQuoteRefresh();
        return copy.Id;
    }

    /// <summary>Usuwa prywatną kopię użytkownika z notowaniami, jeśli nie używa jej żadna operacja.</summary>
    private async Task DropPrivateCopyAsync(Guid userId, Guid? instrumentId, CancellationToken ct)
    {
        if (instrumentId is { } id && await instruments.GetByIdAsync(id, ct) is { } copy && copy.OwnerUserId == userId
            && !await transactions.AnyForInstrumentAsync(id, ct))
        {
            await prices.DeleteForInstrumentAsync(id, ct);
            await valuations.DeleteForInstrumentAsync(id, ct);
            await aiAnalyses.DeleteForInstrumentAsync(id, ct);
            await instruments.DeleteAsync(id, ct);
        }
    }

    /// <summary>Zmiany w bazie: walor prywatny - jego właściciel (nie konto demo) albo administrator; baza główna - tylko administrator.</summary>
    private async Task EnsureCanChangeAsync(Guid userId, Instrument instrument, CancellationToken ct)
    {
        if (instrument.OwnerUserId == userId)
        {
            await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
            return;
        }

        await AdminGuard.EnsureAsync(users, userId, ct);
    }

    /// <summary>Administrator potwierdza wpis ręczny bez zmian.</summary>
    public async Task MarkReviewedAsync(Guid adminId, Guid id, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [id] = i => i.NeedsReview = false }, ct);
        events.RaiseMarketDataUpdated();
    }

    /// <summary>
    /// Scala duplikat (np. ręczny „CDR” z „CDR.WA” z wyszukiwarki) z walorem docelowym: operacje wszystkich użytkowników, obserwowanie
    /// i brakujące dni historii notowań przechodzą na walor docelowy, jego puste pola (ISIN, kraj, sektor, strona, symbol notowań)
    /// uzupełniają się z duplikatu, a duplikat znika z katalogu. Tylko administrator; waluty muszą być te same - ceny w operacjach
    /// są w walucie waloru.
    /// </summary>
    public async Task<InstrumentMergeResult> MergeAsync(Guid adminId, Guid sourceId, Guid targetId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (sourceId == targetId)
        {
            throw new DomainException("Wybierz inny walor docelowy.");
        }

        var source = await instruments.GetByIdAsync(sourceId, ct) ?? throw new DomainException("Scalany walor nie istnieje.");
        var target = await instruments.GetByIdAsync(targetId, ct) ?? throw new DomainException("Walor docelowy nie istnieje.");
        if (source.Type == InstrumentType.TreasuryBond || target.Type == InstrumentType.TreasuryBond)
        {
            throw new DomainException("Obligacji skarbowych nie scala się - każda seria ma własny wpis w katalogu serii.");
        }

        if (Currencies.Normalize(source.Currency) != Currencies.Normalize(target.Currency))
        {
            throw new DomainException($"{source.Symbol} jest w {source.Currency}, a {target.Symbol} w {target.Currency} - ceny w operacjach są w walucie waloru, "
                                      + "więc scalenie zmieniłoby ich wartość. Popraw najpierw walutę w edycji waloru.");
        }

        // Operacje wszystkich użytkowników waloru źródłowego trafiają na docelowy - prywatny walor jednej osoby byłby dla pozostałych
        // niewidoczny (strona, sprzedaż, obserwowane), a jego właściciel zmieniałby wycenę ich pozycji.
        if (target.OwnerUserId is { } targetOwner && targetOwner != source.OwnerUserId)
        {
            throw new DomainException($"{target.Symbol} to prywatny walor użytkownika - scalać można do waloru z bazy głównej albo prywatny walor tej samej osoby. "
                                      + "Najpierw przenieś go do bazy głównej.");
        }

        var moved = await transactions.ReassignInstrumentAsync(source.Id, target.Id, ct);
        await watchlist.ReassignInstrumentAsync(source.Id, target.Id, ct);
        await valuations.ReassignInstrumentAsync(source.Id, target.Id, ct);
        await overrides.ReassignInstrumentAsync(source.Id, target.Id, ct);
        await aiAnalyses.ReassignInstrumentAsync(source.Id, target.Id, ct);

        // Historia: dni, których walor docelowy nie ma (np. starsze notowania wczytane z pliku do duplikatu).
        var known = (await prices.GetAsync(target.Id, ct: ct)).Select(p => p.Date).ToHashSet();
        var missing = (await prices.GetAsync(source.Id, ct: ct)).Where(p => !known.Contains(p.Date))
            .Select(p => new PricePoint
            {
                InstrumentId = target.Id, Date = p.Date, Close = p.Close, Open = p.Open, High = p.High, Low = p.Low, Volume = p.Volume, Origin = p.Origin,
            })
            .ToList();
        if (missing.Count > 0)
        {
            await prices.UpsertAsync(missing, ct);
        }

        var filled = new List<string>();
        var fill = new List<Action<Instrument>>();
        void Fill(string label, string? from, string? current, Action<Instrument, string> set)
        {
            if (string.IsNullOrWhiteSpace(current) && !string.IsNullOrWhiteSpace(from))
            {
                filled.Add(label);
                fill.Add(i => set(i, from));
            }
        }

        Fill("ISIN", source.Isin, target.Isin, (i, v) => i.Isin = v);
        Fill("kraj", source.Country, target.Country, (i, v) => i.Country = v);
        Fill("sektor", source.Sector, target.Sector, (i, v) => i.Sector = v);
        Fill("strona", source.Website, target.Website, (i, v) => i.Website = v);
        Fill("giełda", source.Exchange, target.Exchange, (i, v) => i.Exchange = v);
        Fill("symbol notowań", source.QuoteSymbol, target.QuoteSymbol, (i, v) => i.QuoteSymbol = v);
        if (target.NominalValue is null && source.NominalValue is { } nominal)
        {
            filled.Add("wartość nominalna");
            fill.Add(i => i.NominalValue = nominal);
        }

        if (target.Type == InstrumentType.Option && target.Option is null && source.Option is not null)
        {
            filled.Add("warunki opcji");
            fill.Add(i => CopyOptionTerms(source, i));
        }

        // Opcje na scalany walor - na walor docelowy (klucz obcy wyzerowałby odwołanie przy usunięciu duplikatu).
        var options = (await instruments.GetAllAsync(ct)).Where(i => i.UnderlyingInstrumentId == source.Id).ToDictionary(i => i.Id,
            Action<Instrument> (_) => i => i.UnderlyingInstrumentId = target.Id);
        if (options.Count > 0)
        {
            await instruments.PatchAsync(options, ct);
        }

        var keepWatched = source.IsWatched && !target.IsWatched;

        // Dane publiczne kluczowane walorem (składy funduszy, wyniki i dywidendy, sprawdzenia ISIN) przechodzą na walor docelowy, gdy ten
        // ich nie ma. Ustawienia użytkowników (zaszyfrowane ich kluczami) przechodzą przy odczycie przez alias (InstrumentKeyedData).
        var merge = new Dictionary<Guid, Guid> { [source.Id] = target.Id };
        foreach (var key in InstrumentKeyedData.GlobalKeys)
        {
            if (await settings.GetAsync(key, ct) is { Length: > 0 } json && InstrumentKeyedData.RewriteJson(json, merge, existing: null) is { } rewritten)
            {
                await settings.SetAsync(key, rewritten, ct);
            }
        }

        await prices.DeleteForInstrumentAsync(source.Id, ct);
        await logoRepository.DeleteAsync(source.Id, ct);
        await instruments.DeleteAsync(source.Id, ct);
        await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>>
        {
            [target.Id] = i =>
            {
                fill.ForEach(f => f(i));
                i.NeedsReview = false;
                if (keepWatched)
                {
                    i.IsWatched = true;
                    i.WatchOrder = source.WatchOrder;
                }
            },
        }, ct);

        var merged = await instruments.GetByIdAsync(target.Id, ct);
        if (merged is not null && await logoRepository.GetSourceAsync(merged.Id, ct) is null)
        {
            await TryEnsureLogoAsync(merged, ct);
        }

        if (filled.Contains("symbol notowań"))
        {
            signals.RequestQuoteRefresh();
        }

        logger.LogInformation("Scalono {Source} ({SourceId}) z {Target} ({TargetId}): {Count} operacji, {Prices} notowań", source.Symbol, source.Id,
            target.Symbol, target.Id, moved, missing.Count);
        events.RaiseMarketDataUpdated(); // operacje wielu użytkowników - wyceny i wyliczenia w pamięci podręcznej liczą się od nowa
        return new InstrumentMergeResult(moved, missing.Count, filled);
    }

    public async Task RefreshLogoAsync(Guid id, CancellationToken ct = default)
    {
        var instrument = await instruments.GetByIdAsync(id, ct) ?? throw new DomainException("Instrument nie istnieje.");
        await logos.EnsureLogoAsync(instrument, force: true, ct);
        events.RaiseMarketDataUpdated();
    }

    private async Task TryEnsureLogoAsync(Instrument instrument, CancellationToken ct, bool force = false)
    {
        try
        {
            await logos.EnsureLogoAsync(instrument, force, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Nie udało się pobrać logo {Symbol}", instrument.Symbol);
        }
    }

    private static void Validate(InstrumentInput input)
    {
        // Opcja bez symbolu dostaje symbol z warunków (jak w raportach Interactive Brokers).
        if (string.IsNullOrWhiteSpace(input.Symbol) && input.Type != InstrumentType.Option)
        {
            throw new DomainException("Symbol jest wymagany.");
        }
    }

    private static void Apply(Instrument i, InstrumentInput input)
    {
        var backupFormula = NormalizeBackupFormula(input.BackupQuoteFormula);
        var option = OptionTerms(input);
        i.Symbol = string.IsNullOrWhiteSpace(input.Symbol) && option is not null ? option.IbSymbol : input.Symbol.Trim().ToUpperInvariant();
        i.Name = !string.IsNullOrWhiteSpace(input.Name) ? input.Name.Trim() : option?.DisplayName ?? i.Symbol;
        var isin = string.IsNullOrWhiteSpace(input.Isin) ? null : input.Isin.Trim().ToUpperInvariant();
        if (isin is not null && isin != i.Isin && !Isin.IsValid(isin))
        {
            throw new DomainException($"ISIN „{isin}” jest nieprawidłowy - 12 znaków: 2 litery kraju, 9 liter lub cyfr i cyfra kontrolna.");
        }

        i.Isin = isin;
        i.Exchange = string.IsNullOrWhiteSpace(input.Exchange) ? null : input.Exchange.Trim().ToUpperInvariant();
        i.Currency = Currencies.Normalize(input.Currency);
        i.Type = input.Type;
        var quoteSymbol = string.IsNullOrWhiteSpace(input.QuoteSymbol) ? null : input.QuoteSymbol.Trim().ToUpperInvariant();
        if (quoteSymbol != i.QuoteSymbol)
        {
            // Inny symbol notowań to inne dane - historia do pobrania od nowa (nadpisze notowania z tych samych dni).
            i.HistoryLoadedUntil = null;
            i.HistoryLoadedFrom = null;
            i.QuoteSource = null;
            i.LastPrice = null;
            i.PreviousClose = null;
            i.LastPriceTimeUtc = null;
            i.QuoteUpdatedAtUtc = null;
        }

        i.QuoteSymbol = quoteSymbol;
        // Bez kraju w formularzu - z prefiksu ISIN, ale nie u kwitu z Londynu (prefiks to kraj depozytariusza, np. US przy GDR Samsunga).
        i.Country = Domain.Common.Countries.Normalize(input.Country)
                    ?? (i.Isin is { Length: >= 2 } code && !DepositaryReceipts.IsLikelyLondonReceipt(i) ? Domain.Common.Countries.Normalize(code[..2]) : null);
        i.Sector = string.IsNullOrWhiteSpace(input.Sector) ? null : input.Sector.Trim();
        i.Website = string.IsNullOrWhiteSpace(input.Website) ? null : input.Website.Trim();
        i.IsWatched = input.IsWatched; // domyślna lista obserwowanych dla nowych użytkowników
        i.IsActive = input.IsActive;
        i.BackupQuoteFormula = backupFormula;
        var nominal = input.Type == InstrumentType.Bond && input.NominalValue is > 0 ? input.NominalValue : null;
        if (nominal > InstrumentLimits.MaxNominalValue)
        {
            throw new DomainException($"Wartość nominalna obligacji może wynosić najwyżej {InstrumentLimits.MaxNominalValue:N0}.");
        }

        i.NominalValue = nominal;
        (i.UnderlyingSymbol, i.OptionRight, i.StrikePrice, i.ExpiryDate, i.ContractMultiplier) =
            (option?.Underlying, option?.Right, option?.Strike, option?.Expiry, option?.Multiplier);
        i.UnderlyingInstrumentId = option is null ? null : input.UnderlyingInstrumentId;
    }

    /// <summary>Warunki opcji z formularza (null - walor innego rodzaju); niepełne albo błędne - wyjątek z opisem dla użytkownika.</summary>
    private static OptionContract? OptionTerms(InstrumentInput input)
    {
        if (input.Type != InstrumentType.Option)
        {
            return null;
        }

        var underlying = input.UnderlyingSymbol?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(underlying))
        {
            throw new DomainException("Podaj instrument bazowy opcji (symbol, np. AAPL).");
        }

        if (underlying.Length > InstrumentLimits.UnderlyingSymbolLength)
        {
            throw new DomainException($"Symbol instrumentu bazowego może mieć najwyżej {InstrumentLimits.UnderlyingSymbolLength} znaki.");
        }

        if (input.OptionRight is not { } right)
        {
            throw new DomainException("Wybierz rodzaj opcji: kupna (call) albo sprzedaży (put).");
        }

        if (input.StrikePrice is not > 0)
        {
            throw new DomainException("Podaj cenę wykonania opcji (większą od zera).");
        }

        if (input.StrikePrice >= 100_000_000m)
        {
            throw new DomainException("Cena wykonania opcji może wynosić najwyżej 99 999 999.");
        }

        if (input.ExpiryDate is not { } expiry)
        {
            throw new DomainException("Podaj termin wygaśnięcia opcji.");
        }

        var multiplier = input.ContractMultiplier is > 0 and var m ? m : OptionContract.DefaultMultiplier;
        return multiplier > InstrumentLimits.MaxContractMultiplier
            ? throw new DomainException($"Mnożnik kontraktu może wynosić najwyżej {InstrumentLimits.MaxContractMultiplier:N0} akcji.")
            : new OptionContract(underlying, right, input.StrikePrice.Value, expiry, multiplier);
    }

    private static void CopyOptionTerms(Instrument from, Instrument to) =>
        (to.UnderlyingSymbol, to.UnderlyingInstrumentId, to.OptionRight, to.StrikePrice, to.ExpiryDate, to.ContractMultiplier) =
        (from.UnderlyingSymbol, from.UnderlyingInstrumentId, from.OptionRight, from.StrikePrice, from.ExpiryDate, from.ContractMultiplier);

    /// <summary>Formuła zapasowa: „=…” bez zmian, sam symbol Google (GIEŁDA:SYMBOL) → =GOOGLEFINANCE("GIEŁDA:SYMBOL").</summary>
    internal static string? NormalizeBackupFormula(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v))
        {
            return null;
        }

        if (v.Length > InstrumentLimits.BackupQuoteFormulaLength)
        {
            throw new DomainException($"Formuła zapasowa może mieć najwyżej {InstrumentLimits.BackupQuoteFormulaLength} znaków.");
        }

        if (v.StartsWith('='))
        {
            return v;
        }

        return Regex.IsMatch(v, @"^[A-Za-z]+:[A-Za-z0-9.\-]+$")
            ? $"=GOOGLEFINANCE(\"{v.ToUpperInvariant()}\")"
            : throw new DomainException("Formuła zapasowa musi zaczynać się od „=” albo być symbolem Google w postaci GIEŁDA:SYMBOL (np. LON:NTSX).");
    }

    public static InstrumentInput ToInput(Instrument i) => new()
    {
        Symbol = i.Symbol,
        Name = i.Name,
        Isin = i.Isin,
        Exchange = i.Exchange,
        Currency = i.Currency,
        Type = i.Type,
        QuoteSymbol = i.QuoteSymbol,
        Country = i.Country,
        Sector = i.Sector,
        Website = i.Website,
        IsWatched = i.IsWatched,
        IsActive = i.IsActive,
        BackupQuoteFormula = i.BackupQuoteFormula,
        NominalValue = i.NominalValue,
        UnderlyingSymbol = i.UnderlyingSymbol,
        UnderlyingInstrumentId = i.UnderlyingInstrumentId,
        OptionRight = i.OptionRight,
        StrikePrice = i.StrikePrice,
        ExpiryDate = i.ExpiryDate,
        ContractMultiplier = i.ContractMultiplier,
    };

    /// <summary>Symbol prezentowany użytkownikowi: bez sufiksu giełdy Yahoo i znaku ^ indeksów.</summary>
    public static string DisplaySymbol(string quoteSymbol)
    {
        var s = quoteSymbol.Trim().ToUpperInvariant();
        if (s.EndsWith("=X", StringComparison.Ordinal))
        {
            s = s[..^2];
            return s.Length == 6 ? $"{s[..3]}/{s[3..]}" : s;
        }

        s = s.TrimStart('^');
        var dot = s.LastIndexOf('.');
        return dot > 0 && s.Length - dot <= 3 ? s[..dot] : s;
    }

    public static InstrumentType MapType(string? providerType) => (providerType ?? string.Empty).ToUpperInvariant() switch
    {
        "EQUITY" => InstrumentType.Stock,
        "ETF" => InstrumentType.Etf,
        "INDEX" => InstrumentType.Index,
        "MUTUALFUND" => InstrumentType.Fund,
        "CRYPTOCURRENCY" => InstrumentType.Crypto,
        "OPTION" => InstrumentType.Option,
        "CURRENCY" => InstrumentType.Currency,
        "FUTURE" or "COMMODITY" => InstrumentType.Commodity,
        _ => InstrumentType.Other,
    };

    /// <summary>Kraj notowań jako domyślny kraj emitenta - użytkownik może go poprawić (ważne dla PIT/ZG).</summary>
    public static string? GuessCountry(string? exchange, InstrumentType type)
    {
        if (type is InstrumentType.Index or InstrumentType.Currency or InstrumentType.Crypto or InstrumentType.Commodity)
        {
            return null;
        }

        return (exchange ?? string.Empty).ToUpperInvariant() switch
        {
            "WSE" or "WAR" => "PL",
            "NMS" or "NGM" or "NCM" or "NYQ" or "ASE" or "PCX" or "BTS" or "NASDAQ" or "NYSE" => "US",
            "GER" or "FRA" or "ETR" or "STU" or "MUN" or "BER" or "HAM" or "DUS" => "DE",
            "PAR" => "FR",
            "AMS" => "NL",
            // Bez IOB: londyński segment kwitów depozytowych (GDR) - same spółki spoza Wielkiej Brytanii (np. Samsung - Korea Płd.).
            "LSE" => "GB",
            "MIL" => "IT",
            "MCE" => "ES",
            "VIE" => "AT",
            "BRU" => "BE",
            "LIS" => "PT",
            "EBS" or "SWX" => "CH",
            "TOR" or "VAN" => "CA",
            "TYO" or "JPX" => "JP",
            "HKG" => "HK",
            "PRA" => "CZ",
            _ => null,
        };
    }
}
