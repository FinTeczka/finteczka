using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Licensing;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Transactions;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <param name="OutsidePortfolio">Partia poza portfelem (np. obligacje dziecka, Opis.txt pkt 37) - do wglądu, poza sumami portfela.</param>
/// <param name="HolderLabel">Dla kogo jest partia poza portfelem (np. „Dziecko X”).</param>
public sealed record BondHoldingView(
    Lot Lot,
    Instrument Instrument,
    TreasuryBondSeries? Series,
    string BrokerAccountName,
    BondValuation? Valuation,
    BondRedemptionQuote? EarlyRedemption,
    string? Problem,
    bool OutsidePortfolio = false,
    string? HolderLabel = null,
    AccountWrapper Wrapper = AccountWrapper.Standard)
{
    public decimal Quantity => Lot.Quantity;
    /// <summary>Czy od odsetek partii odchodzi podatek Belki - nie na IKE-Obligacje i innych rachunkach zwolnionych (kwoty „netto” są wtedy bez podatku).</summary>
    public bool Taxed => Wrapper.IsTaxable();
    public decimal PurchasePrice => Lot.UnitPrice;
    public decimal Cost => Lot.RemainingCost;
    public decimal Value => Valuation is null ? Lot.RemainingCost : MoneyMath.Round2(Valuation.Value * Lot.Quantity);
    public decimal Gain => Value - Cost;

    // Pola kolumn tabeli - do sortowania i filtrów w nagłówkach.
    public string Symbol => Instrument.Symbol;
    public DateTime PurchaseDate => Lot.OpenDate;
    public decimal? CurrentRatePercent => Valuation?.CurrentRatePercent;
    public decimal? UnitValue => Valuation?.Value;
    public decimal? RedemptionNet => EarlyRedemption?.NetProceeds;
    public DateTime? MaturityDate => Valuation?.MaturityDate.ToDateTime(TimeOnly.MinValue);
    /// <summary>Kolumna „Dla kogo”: „Moje” albo etykieta partii poza portfelem.</summary>
    public string Holder => !OutsidePortfolio ? MyHolder : string.IsNullOrWhiteSpace(HolderLabel) ? OutsideLotView.NoLabel : HolderLabel;

    /// <summary>Wypłacone kupony partii (COI, ROR, DOR) od zakupu - do stopy zwrotu.</summary>
    public decimal CouponsPaid => Valuation is null ? 0 : MoneyMath.Round2(Valuation.TotalCouponsPaid * Lot.Quantity);

    /// <summary>
    /// Średnia roczna stopa zwrotu od zakupu, przed podatkiem (ułamek): wartość i wypłacone kupony wobec kosztu. Obligacje kapitalizujące odsetki
    /// po pierwszym roku - z procentem składanym; z kuponem (kupony nie procentują) i w pierwszym roku - prosta, więc w pierwszym roku równa
    /// oprocentowaniu przy zakupie po 100 zł.
    /// </summary>
    public decimal? AnnualReturn
    {
        get
        {
            var days = Valuation is { } v ? v.Date.DayNumber - v.PurchaseDate.DayNumber : 0;
            if (Valuation is null || days <= 0 || Cost <= 0)
            {
                return null;
            }

            var growth = (double)((Value + CouponsPaid) / Cost);
            var years = days / 365.0;
            return (decimal)(TreasuryBondDefinition.For(Valuation.Type).Capitalized && days >= 365 ? Math.Pow(growth, 1 / years) - 1 : (growth - 1) / years);
        }
    }

    public const string MyHolder = "Moje";
}

/// <summary>Kurs obligacji skarbowej wyliczony z listu emisyjnego (Opis.txt pkt 50) - obligacje nie mają notowań.</summary>
/// <param name="Value">Wartość jednej obligacji dziś; null - brak parametrów serii.</param>
/// <param name="PreviousValue">Wartość wczoraj, pomniejszona o kupon wypłacony dziś - do zmiany dziennej (kupon nie jest stratą).</param>
/// <param name="Held">Seria jest w oglądanym portfelu albo w partiach poza portfelem.</param>
public sealed record BondUnitQuote(decimal? Value, decimal? PreviousValue, bool Held)
{
    /// <summary>Walor z wyliczonym kursem i zamknięciem z wczoraj - kopia do widoku, wspólny katalog zostaje bez zmian.</summary>
    public Instrument ApplyTo(Instrument instrument)
    {
        if (Value is null)
        {
            return instrument;
        }

        var view = instrument.CloneForView();
        (view.LastPrice, view.PreviousClose) = (Value, PreviousValue);
        return view;
    }
}

/// <summary>Nowa seria do porównania z posiadanymi obligacjami (wykup i nowa seria): kod serii i parametry z katalogu albo z oferty.</summary>
/// <param name="FromCurrentOffer">Parametry serii sprzedawanej dziś - oferty na miesiąc zakupu jeszcze nie ma.</param>
/// <param name="InstrumentId">Walor serii <paramref name="Series"/>, gdy jest już w katalogu - do odnośnika na jej stronę.</param>
public sealed record BondOffer(string Series, TreasuryBondType Type, decimal FirstPeriodRate, decimal Margin, decimal EarlyRedemptionFee, bool FromCurrentOffer,
    Guid? InstrumentId = null)
{
    /// <summary>Opłata za wcześniejszy wykup z serii, a gdy źródło jej nie podało - typowa dla rodzaju i miesiąca sprzedaży serii.</summary>
    public static BondOffer Of(string code, TreasuryBondType type, TreasuryBondSeries parameters, bool fromCurrentOffer) =>
        new(code, type, parameters.FirstPeriodRate, parameters.Margin,
            parameters.EarlyRedemptionFee > 0 ? parameters.EarlyRedemptionFee : new TreasuryBondSeries { Series = code, BondType = type }.StandardEarlyRedemptionFee,
            fromCurrentOffer, fromCurrentOffer ? null : parameters.InstrumentId);
}

/// <summary>Punkt wykresu wartości obligacji (Projected = prognoza przy zakładanej inflacji).</summary>
public sealed record BondChartPoint(DateOnly Date, decimal Value, bool Projected);

public sealed record BondChartSeries(string Name, IReadOnlyList<BondChartPoint> Points);

/// <summary>Warstwy wykresu wartości obligacji: każda seria osobno, a przy wielu seriach - serie połączone w grupy.</summary>
public enum BondChartGrouping
{
    /// <summary>Każda seria osobno (np. „EDO0435”).</summary>
    Series,
    /// <summary>Rodzaj i rok wykupu (np. „EDO 2035” - wszystkie serie EDO z wykupem w 2035 r.).</summary>
    TypeAndMaturityYear,
    /// <summary>Rodzaj obligacji (np. „EDO”).</summary>
    Type,
}

/// <param name="Series">Warstwy wykresu według <see cref="Grouping"/>, w kolejności nazw.</param>
public sealed record BondChartData(
    IReadOnlyList<BondChartSeries> Series,
    IReadOnlyList<BondChartPoint> Total,
    decimal AssumedInflationPercent,
    DateOnly Today)
{
    /// <summary>
    /// Najwięcej warstw wykresu. Każda warstwa to osobna barwa, pozycja legendy i wiersz dymka, a wykres rysuje element na każdy punkt
    /// każdej warstwy - kilkadziesiąt serii (zakup co miesiąc przez kilka lat) dawało wykres nieczytelny i liczony minutami.
    /// </summary>
    public const int MaxSeries = 10;

    /// <summary>Jak partie są połączone w warstwy <see cref="Series"/>.</summary>
    public BondChartGrouping Grouping { get; init; } = BondChartGrouping.Series;

    /// <summary>Liczba serii obligacji na wykresie - przy grupach więcej niż warstw.</summary>
    public int SeriesCount { get; init; }

    public static BondChartData Empty(DateOnly today) => new([], [], 0, today);
}

public sealed class BondPurchaseInput
{
    public Guid BrokerAccountId { get; set; }
    public Guid? SecuritiesAccountId { get; set; }
    public Guid? CashAccountId { get; set; }
    public string Series { get; set; } = string.Empty;
    public int Quantity { get; set; } = 10;
    public DateOnly PurchaseDate { get; set; }
    public bool IsRollover { get; set; }
    /// <summary>
    /// Cena jednej obligacji przy zakupie w drodze zamiany z oferty (Opis.txt pkt 85 - bywa niższa niż zwykła cena zamiany serii);
    /// null - cena zamiany z katalogu serii.
    /// </summary>
    public decimal? RolloverPrice { get; set; }
    /// <summary>Zakup poza portfelem (np. dla dziecka, Opis.txt pkt 37) z etykietą <see cref="HolderLabel"/>.</summary>
    public bool OutsidePortfolio { get; set; }
    public string? HolderLabel { get; set; }
    /// <summary>Dopisuje przed zakupem wpłatę brakujących środków PLN na tym samym rachunku pieniężnym i z tą samą datą, żeby saldo nie zeszło na minus.</summary>
    public bool AddMissingCashDeposit { get; set; }
    /// <summary>Parametry serii spoza katalogu - podaje je tylko administrator (u pozostałych seria z obligacjeskarbowe.pl).</summary>
    public decimal? FirstPeriodRate { get; set; }
    public decimal? Margin { get; set; }
    public decimal? EarlyRedemptionFee { get; set; }
}

/// <summary>
/// Obligacje skarbowe. Katalog serii jest wspólny dla wszystkich użytkowników (z niego liczona jest wycena, wykup i kupony
/// każdego posiadacza): brakujące serie dopisują zakup i import (z obligacjeskarbowe.pl; parametry wpisane przy zakupie - tylko od
/// administratora) oraz bieżąca oferta, zmieniać i usuwać - tylko administrator.
/// </summary>
public sealed class BondService(
    IBondSeriesRepository seriesRepository,
    IInflationRepository inflationRepository,
    IInflationProvider inflationProvider,
    IBondOfferProvider offerProvider,
    IInstrumentRepository instruments,
    ITransactionRepository transactions,
    TransactionReadCache txCache,
    IUserRepository users,
    AccessService access,
    TransactionService transactionService,
    SettingsService settings,
    AppEvents events,
    LogoService logos,
    IAppClock clock,
    ILogger<BondService> logger)
{
    public Task<IReadOnlyList<TreasuryBondSeries>> GetSeriesAsync(CancellationToken ct = default) => seriesRepository.GetAllAsync(ct);

    public async Task<CpiTable> GetCpiTableAsync(CancellationToken ct = default) => new(await inflationRepository.GetAllAsync(ct));

    public async Task<IReadOnlyList<InflationRate>> GetCpiAsync(CancellationToken ct = default) =>
        (await inflationRepository.GetAllAsync(ct)).OrderByDescending(r => r.Year).ThenByDescending(r => r.Month).ToList();

    /// <summary>Górna granica oprocentowania i marży - chroni wycenę wszystkich posiadaczy serii przed literówką (np. 655 zamiast 6,55).</summary>
    private const decimal MaxRatePercent = 30m;

    /// <summary>Ręczne dodanie lub zmiana serii w katalogu - tylko administrator, bo zmiana działa u wszystkich posiadaczy.</summary>
    public async Task SaveSeriesAsync(Guid userId, TreasuryBondSeries series, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, userId, ct);
        // Inny kod to inna seria: przemianowany wiersz katalogu zabrałby parametry partiom starej serii u wszystkich posiadaczy.
        var current = (await seriesRepository.GetAllAsync(ct)).FirstOrDefault(s => s.Id == series.Id);
        if (current is not null && !current.Series.Equals((series.Series ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException($"Kodu serii {current.Series} nie można zmienić - to byłaby inna seria. Dodaj nową serię " +
                                      "(nieużywaną w transakcjach starą można usunąć).");
        }

        await StoreSeriesAsync(series, ct);
    }

    /// <summary>Walidacja i zapis serii (z instrumentem) - bez sprawdzania uprawnień; ścieżki automatyczne dopisują nią tylko brakujące serie.</summary>
    private async Task StoreSeriesAsync(TreasuryBondSeries series, CancellationToken ct)
    {
        if (!TreasuryBondSeries.TryParse(series.Series, out var type, out _))
        {
            throw new DomainException("Nieprawidłowy kod serii (oczekiwano np. EDO0435, COI1029).");
        }

        if (series.FirstPeriodRate <= 0)
        {
            throw new DomainException("Podaj oprocentowanie pierwszego okresu.");
        }

        var def = TreasuryBondDefinition.For(type);
        if (def.InflationIndexed && series.Margin <= 0)
        {
            throw new DomainException("Podaj marżę - od drugiego okresu oprocentowanie obligacji indeksowanych to inflacja plus marża.");
        }

        if (series.FirstPeriodRate > MaxRatePercent || series.Margin > MaxRatePercent)
        {
            throw new DomainException($"Oprocentowanie i marża nie mogą przekraczać {MaxRatePercent:0}%.");
        }

        series.Series = series.Series.Trim().ToUpperInvariant();
        series.BondType = type;
        series.UpdatedAtUtc = clock.UtcNow;
        var existing = await seriesRepository.GetBySeriesAsync(series.Series, ct);
        if (existing is not null && existing.Id != series.Id)
        {
            series.Id = existing.Id;
        }

        var instrument = await EnsureInstrumentAsync(series, ct);
        series.InstrumentId = instrument.Id;
        await seriesRepository.UpsertAsync(series, ct);
        events.RaiseMarketDataUpdated();
    }

    public async Task DeleteSeriesAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, userId, ct);
        var series = (await seriesRepository.GetAllAsync(ct)).FirstOrDefault(s => s.Id == id) ?? throw new DomainException("Seria nie istnieje.");
        if (series.InstrumentId is { } iid && await transactions.AnyForInstrumentAsync(iid, ct))
        {
            throw new DomainException("Seria jest używana w transakcjach.");
        }

        await seriesRepository.DeleteAsync(id, ct);
    }

    /// <summary>Odświeża CPI z GUS (codziennie) - zwraca opis źródła.</summary>
    public async Task<string> RefreshCpiAsync(CancellationToken ct = default)
    {
        var result = await inflationProvider.GetCpiAsync(ct);
        if (result.Rates.Count > 0)
        {
            await inflationRepository.UpsertAsync(result.Rates, ct);
            await settings.SetTimestampAsync(SettingKeys.LastCpiRefreshUtc, clock.UtcNow, ct);
            events.RaiseMarketDataUpdated();
        }

        return result.Source;
    }

    /// <summary>
    /// Pobiera parametry serii z bieżącej oferty: dopisuje brakujące do katalogu i uzupełnia serie zapisane bez parametrów, gdy źródło było
    /// niedostępne (spoza bieżącej oferty - z ich kart). Zwraca liczbę serii dodanych i uzupełnionych.
    /// </summary>
    public async Task<int> RefreshOfferAsync(CancellationToken ct = default)
    {
        IReadOnlyList<TreasuryBondSeries> offer;
        try
        {
            offer = await offerProvider.GetCurrentOfferAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się pobrać oferty obligacji");
            return 0;
        }

        var changed = 0;
        foreach (var s in offer)
        {
            var existing = await seriesRepository.GetBySeriesAsync(s.Series, ct);
            if (existing is null)
            {
                await StoreSeriesAsync(s, ct);
                changed++;
            }
            else if (await CompleteSeriesAsync(existing, s, ct))
            {
                changed++;
            }
        }

        // Serie bez oprocentowania I okresu spoza oferty - z kart serii: bez żadnych parametrów (np. zakup sprzed miesiąca przy niedostępnym
        // źródle) i z samą marżą (zapisane, zanim parser czytał stopę z opisu albo nagłówka starszych kart); przy niedostępnym źródle następna
        // próba przy kolejnym odświeżeniu. Uzupełnionych serii karty już nie pobieramy.
        foreach (var incomplete in (await seriesRepository.GetAllAsync(ct)).Where(s => s.FirstPeriodRate <= 0))
        {
            TreasuryBondSeries? found;
            try
            {
                found = await offerProvider.GetSeriesAsync(incomplete.Series, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Nie udało się pobrać parametrów serii {Series}", incomplete.Series);
                break;
            }

            if (found is not null && await CompleteSeriesAsync(incomplete, found, ct))
            {
                changed++;
            }
        }

        return changed;
    }

    /// <summary>
    /// Uzupełnia serię katalogu bez oprocentowania I okresu (zapisaną przez zakup albo import, gdy źródło było niedostępne albo nie podawało
    /// parametrów) tym, co źródło podaje teraz. Taką serię zapisują tylko ścieżki automatyczne - administrator zapisuje wyłącznie serie
    /// z oprocentowaniem - więc dane źródła nie nadpisują niczego wpisanego ręcznie. False, gdy źródło nie dodaje nic nowego.
    /// </summary>
    private async Task<bool> CompleteSeriesAsync(TreasuryBondSeries series, TreasuryBondSeries found, CancellationToken ct)
    {
        if (series.FirstPeriodRate > 0 || found.FirstPeriodRate <= 0 && (found.Margin <= 0 || found.Margin == series.Margin))
        {
            return false;
        }

        (series.FirstPeriodRate, series.Margin, series.Source) = (found.FirstPeriodRate, found.Margin, found.Source);
        if (found.EarlyRedemptionFee > 0)
        {
            series.EarlyRedemptionFee = found.EarlyRedemptionFee;
        }

        series.UpdatedAtUtc = clock.UtcNow;
        await seriesRepository.UpsertAsync(series, ct);
        events.RaiseMarketDataUpdated();
        return true;
    }

    /// <summary>Wycena jednostki obligacji danej serii (instrumentu) kupionej w dniu <paramref name="purchase"/>.</summary>
    public async Task<Func<Guid, DateOnly, DateOnly, decimal?>> CreateLotValuatorAsync(IReadOnlyDictionary<Guid, Instrument> instrumentMap,
        CancellationToken ct = default)
    {
        var cpi = await GetCpiTableAsync(ct);
        var series = (await seriesRepository.GetAllAsync(ct)).ToDictionary(s => s.Series, StringComparer.OrdinalIgnoreCase);
        // Wyceniacz trafia do kontekstu w statycznej pamięci PerformanceService i bywa wołany z kilku obwodów naraz - słownik współbieżny.
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<(Guid, DateOnly, DateOnly), decimal?>();
        return (instrumentId, purchase, date) => cache.GetOrAdd((instrumentId, purchase, date), _ =>
            instrumentMap.TryGetValue(instrumentId, out var instrument) && series.TryGetValue(instrument.Symbol, out var s) && s.FirstPeriodRate > 0
                && date >= purchase
                ? TreasuryBondCalculator.Value(s.ToParameters(), purchase, date, cpi).Value
                : null);
    }

    /// <summary>
    /// Kursy obligacji do katalogu instrumentów: wartość jednej obligacji dziś i wczoraj. Seria posiadana - średnio dla partii z portfela
    /// (gdy ich nie ma - partii poza portfelem), każda liczona od swojego dnia zakupu; nieposiadana - obligacja kupiona w pierwszym dniu
    /// sprzedaży serii.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, BondUnitQuote>> GetUnitQuotesAsync(Guid viewerId, Guid ownerId, IReadOnlyCollection<Instrument> bonds,
        CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, BondUnitQuote>();
        if (bonds.Count == 0)
        {
            return result;
        }

        var today = clock.Today;
        var cpi = await GetCpiTableAsync(ct);
        var series = (await seriesRepository.GetAllAsync(ct)).ToDictionary(s => s.Series, StringComparer.OrdinalIgnoreCase);
        var held = (await GetHoldingsAsync(viewerId, ownerId, ct)).ToLookup(h => h.Instrument.Id);
        foreach (var bond in bonds)
        {
            var lots = held[bond.Id].ToList();
            if (lots.Count == 0)
            {
                var unit = series.TryGetValue(bond.Symbol, out var s) ? UnitValues(s, s.SaleMonth, today, cpi) : null;
                result[bond.Id] = new BondUnitQuote(unit?.Value, unit?.Previous, Held: false);
                continue;
            }

            var own = lots.Where(l => !l.OutsidePortfolio).ToList();
            decimal quantity = 0, value = 0, previous = 0;
            foreach (var lot in own.Count > 0 ? own : lots)
            {
                if (lot.Series is not null && UnitValues(lot.Series, DateOnly.FromDateTime(lot.Lot.OpenDate), today, cpi) is { } unit)
                {
                    quantity += lot.Quantity;
                    value += unit.Value * lot.Quantity;
                    previous += unit.Previous * lot.Quantity;
                }
            }

            result[bond.Id] = quantity > 0
                ? new BondUnitQuote(Math.Round(value / quantity, 4), Math.Round(previous / quantity, 4), Held: true)
                : new BondUnitQuote(null, null, Held: true);
        }

        return result;
    }

    /// <summary>Wartość jednej obligacji dziś i wczoraj (bez kuponu wypłaconego dziś); null - brak parametrów serii albo seria jeszcze niesprzedawana.</summary>
    private static (decimal Value, decimal Previous)? UnitValues(TreasuryBondSeries series, DateOnly purchase, DateOnly today, CpiTable cpi)
    {
        if (series.FirstPeriodRate <= 0 || purchase == default || purchase > today)
        {
            return null;
        }

        try
        {
            var now = TreasuryBondCalculator.Value(series.ToParameters(), purchase, today, cpi);
            var before = TreasuryBondCalculator.Value(series.ToParameters(), purchase, today.AddDays(-1), cpi);
            return (now.Value, before.Value - (now.TotalCouponsPaid - before.TotalCouponsPaid));
        }
        catch (DomainException)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<BondHoldingView>> GetHoldingsAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default) =>
        GetHoldingsAsync(viewerId, ownerId, null, ct);

    /// <param name="asOf">Stan partii na dzień (np. wykup z datą wsteczną) - FIFO tylko z operacji do tego dnia i wycena na ten dzień.</param>
    private async Task<IReadOnlyList<BondHoldingView>> GetHoldingsAsync(Guid viewerId, Guid ownerId, DateOnly? asOf, CancellationToken ct)
    {
        var accounts = await access.GetVisibleAccountsAsync(viewerId, ownerId, ct);
        if (accounts.Count == 0)
        {
            return [];
        }

        var catalog = new AccountCatalog(accounts);
        var txs = await txCache.GetByBrokerAccountsAsync(viewerId, ownerId, accounts.Select(a => a.Id).ToList(), transactions, ct);
        var instrumentIds = txs.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        var instrumentMap = (await instruments.GetByIdsAsync(instrumentIds, ct)).ToDictionary(i => i.Id);
        var bondIds = instrumentMap.Values.Where(i => i.Type == InstrumentType.TreasuryBond).Select(i => i.Id).ToHashSet();
        if (bondIds.Count == 0)
        {
            return [];
        }

        var ledger = new FifoEngine(catalog, instrumentMap, FxRateTable.Empty, ConversionMode.Valuation)
            .Process(txs.Where(t => (t.InstrumentId is { } id && bondIds.Contains(id) || t.InstrumentId is null) && (asOf is null || t.TradeDate <= asOf)));
        var cpi = await GetCpiTableAsync(ct);
        var series = (await seriesRepository.GetAllAsync(ct)).ToDictionary(s => s.Series, StringComparer.OrdinalIgnoreCase);
        var today = asOf ?? clock.Today;
        var outside = OutsidePortfolioLots.Acquisitions(txs);

        var result = new List<BondHoldingView>();
        foreach (var lot in ledger.OpenLots.Where(l => bondIds.Contains(l.InstrumentId)).OrderBy(l => l.OpenDate))
        {
            var instrument = instrumentMap[lot.InstrumentId];
            var accountName = catalog.BrokerAccounts.TryGetValue(lot.BrokerAccountId, out var ba) ? ba.Name : "?";
            var holder = outside.GetValueOrDefault(lot.OpenTransactionId);
            var wrapper = ba?.Wrapper ?? AccountWrapper.Standard;
            if (!series.TryGetValue(instrument.Symbol, out var s) || s.FirstPeriodRate <= 0)
            {
                result.Add(new BondHoldingView(lot, instrument, null, accountName, null, null,
                    $"Brak parametrów serii {instrument.Symbol} - uzupełnij oprocentowanie i marżę w katalogu serii.", holder is not null, holder?.HolderLabel, wrapper));
                continue;
            }

            try
            {
                var purchase = DateOnly.FromDateTime(lot.OpenDate);
                var valuation = TreasuryBondCalculator.Value(s.ToParameters(), purchase, today, cpi);
                var quote = TreasuryBondCalculator.QuoteRedemption(valuation, lot.Quantity, lot.UnitPrice > 0 ? lot.UnitPrice : s.Nominal,
                    s.EarlyRedemptionFee, wrapper.IsTaxable());
                result.Add(new BondHoldingView(lot, instrument, s, accountName, valuation, quote,
                    valuation.Warnings.Count > 0 ? string.Join(" ", valuation.Warnings) : null, holder is not null, holder?.HolderLabel, wrapper));
            }
            catch (DomainException ex)
            {
                result.Add(new BondHoldingView(lot, instrument, s, accountName, null, null, ex.Message, holder is not null, holder?.HolderLabel, wrapper));
            }
        }

        return result;
    }

    /// <summary>Parametry serii z katalogu albo ze źródła - bez zapisu i bez tworzenia waloru (do porównań z obligacjami).</summary>
    public async Task<TreasuryBondSeries?> FindSeriesAsync(string code, CancellationToken ct = default)
    {
        code = code.Trim().ToUpperInvariant();
        if (await seriesRepository.GetBySeriesAsync(code, ct) is { } known)
        {
            return known;
        }

        try
        {
            return await offerProvider.GetSeriesAsync(code, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Seria {Series}", code);
            return null;
        }
    }

    /// <summary>
    /// Seria danego rodzaju sprzedawana w miesiącu <paramref name="saleDate"/> - z katalogu albo z oferty, bez zapisu (np. do porównania wykupu
    /// i zakupu nowej serii). Dla miesiąca, którego oferty jeszcze nie ma, parametry serii sprzedawanej dziś
    /// (<see cref="BondOffer.FromCurrentOffer"/>) - oprocentowanie kolejnych serii ogłasza Ministerstwo Finansów co miesiąc. Null - źródło nie zna serii.
    /// </summary>
    public async Task<BondOffer?> FindOfferAsync(TreasuryBondType type, DateOnly saleDate, CancellationToken ct = default)
    {
        var code = TreasuryBondSeries.SeriesCodeFor(type, saleDate);
        if (await FindSeriesAsync(code, ct) is { FirstPeriodRate: > 0 } series)
        {
            return BondOffer.Of(code, type, series, fromCurrentOffer: false);
        }

        var today = clock.Today;
        var current = TreasuryBondSeries.SeriesCodeFor(type, today);
        return saleDate > today && current != code && await FindSeriesAsync(current, ct) is { FirstPeriodRate: > 0 } now
            ? BondOffer.Of(code, type, now, fromCurrentOffer: true)
            : null;
    }

    /// <summary>Domyślna zakładana inflacja do prognoz: ostatni opublikowany odczyt CPI r/r.</summary>
    public async Task<decimal> GetDefaultAssumedInflationAsync(CancellationToken ct = default) =>
        (await GetCpiTableAsync(ct)).LatestInflationPercent ?? 3m;

    /// <summary>
    /// Wykres wartości posiadanych obligacji w czasie: od pierwszego zakupu do najpóźniejszego wykupu,
    /// z prognozą (po dniu dzisiejszym) przy stałej zakładanej inflacji. Opcjonalnie tylko jedna seria (instrument). Bez partii poza portfelem
    /// (np. obligacji dzieci) - jak pozycja w portfelu.
    /// </summary>
    public async Task<BondChartData> GetChartAsync(Guid viewerId, Guid ownerId, decimal? assumedInflationPercent = null,
        Guid? instrumentId = null, CancellationToken ct = default) =>
        await GetChartAsync((await GetHoldingsAsync(viewerId, ownerId, ct))
                .Where(h => !h.OutsidePortfolio && (instrumentId is null || h.Instrument.Id == instrumentId)).ToList(),
            assumedInflationPercent, ct);

    /// <summary>Wykres z partii już pobranych przez <see cref="GetHoldingsAsync(Guid, Guid, CancellationToken)"/> - bez drugiego przebiegu FIFO.</summary>
    public async Task<BondChartData> GetChartAsync(IReadOnlyList<BondHoldingView> allHoldings, decimal? assumedInflationPercent = null,
        CancellationToken ct = default)
    {
        var today = clock.Today;
        var holdings = allHoldings.Where(h => h.Series is not null && h.Valuation is not null).ToList();
        if (holdings.Count == 0)
        {
            return BondChartData.Empty(today);
        }

        var assumed = assumedInflationPercent ?? await GetDefaultAssumedInflationAsync(ct);
        var horizon = holdings.Max(h => h.Valuation!.MaturityDate);
        var cpi = (await GetCpiTableAsync(ct)).WithProjection(100m + assumed, horizon);
        var start = holdings.Min(h => DateOnly.FromDateTime(h.Lot.OpenDate));
        var dates = SampleDates(start, horizon, today);

        // Wartość partii tylko w dniach wykresu - dzienny szereg każdej partii to kilka tysięcy wyliczeń na partię.
        var (grouping, key) = ChartGrouping(holdings);
        var layers = new SortedDictionary<string, decimal[]>(StringComparer.Ordinal);
        var total = new decimal[dates.Count];
        foreach (var h in holdings)
        {
            var units = TreasuryBondCalculator.ValuesAt(h.Series!.ToParameters(), DateOnly.FromDateTime(h.Lot.OpenDate), dates, cpi);
            var name = key(h);
            if (!layers.TryGetValue(name, out var values))
            {
                layers[name] = values = new decimal[dates.Count];
            }

            for (var i = 0; i < dates.Count; i++)
            {
                if (units[i] is { } unit) // przed zakupem i po wykupie partia nie istnieje
                {
                    var value = MoneyMath.Round2(unit * h.Quantity);
                    values[i] += value;
                    total[i] += value;
                }
            }
        }

        return new BondChartData(
            layers.Select(layer => new BondChartSeries(layer.Key, dates.Select((d, i) => new BondChartPoint(d, layer.Value[i], d > today)).ToList())).ToList(),
            dates.Select((d, i) => new BondChartPoint(d, total[i], d > today)).ToList(), assumed, today)
        {
            Grouping = grouping,
            SeriesCount = holdings.Select(h => h.Instrument.Id).Distinct().Count(),
        };
    }

    /// <summary>
    /// Warstwy wykresu: serie osobno, dopóki mieszczą się w <see cref="BondChartData.MaxSeries"/>; inaczej rodzaj z rokiem wykupu
    /// (np. „EDO 2035”), a gdy i tych grup jest za dużo - sam rodzaj.
    /// </summary>
    private static (BondChartGrouping Grouping, Func<BondHoldingView, string> Key) ChartGrouping(IReadOnlyList<BondHoldingView> holdings)
    {
        (BondChartGrouping Grouping, Func<BondHoldingView, string> Key)[] levels =
        [
            (BondChartGrouping.Series, h => h.Instrument.Symbol),
            (BondChartGrouping.TypeAndMaturityYear, h => $"{TreasuryBondDefinition.For(h.Valuation!.Type).Code} {h.Valuation.MaturityDate.Year}"),
            (BondChartGrouping.Type, h => TreasuryBondDefinition.For(h.Valuation!.Type).Code),
        ];
        return levels.FirstOrDefault(level => holdings.Select(level.Key).Distinct().Count() <= BondChartData.MaxSeries, levels[^1]);
    }

    /// <summary>Daty próbkowania: co tydzień (przy długich okresach co 2 tygodnie) + dziś i koniec zakresu.</summary>
    private static List<DateOnly> SampleDates(DateOnly start, DateOnly end, DateOnly today)
    {
        var step = end.DayNumber - start.DayNumber > 3650 ? 14 : 7;
        var list = new List<DateOnly>();
        for (var d = start; d < end; d = d.AddDays(step))
        {
            list.Add(d);
        }

        list.Add(end);
        if (today > start && today < end)
        {
            list.Add(today);
        }

        return list.Distinct().Order().ToList();
    }

    /// <summary>Bieżące salda domyślnych rachunków pieniężnych PLN własnych kont użytkownika (do wykrywania niedoboru środków w oknie zakupu obligacji).</summary>
    public async Task<IReadOnlyDictionary<Guid, decimal>> GetPlnCashBalancesAsync(Guid userId, CancellationToken ct = default)
    {
        var owned = await access.GetOwnAccountsAsync(userId, ct);
        if (owned.Count == 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var ledger = await RunCashLedgerAsync(owned, ct);
        var balances = new Dictionary<Guid, decimal>();
        foreach (var account in owned.Where(a => !a.IsArchived))
        {
            if (DefaultPlnCashAccount(account) is { } cash)
            {
                balances[account.Id] = ledger.CashBalance(cash.Id);
            }
        }

        return balances;
    }

    private static CashAccount? DefaultPlnCashAccount(BrokerAccount account) =>
        account.CashAccounts.FirstOrDefault(c => c.Currency == Currencies.Pln && !c.IsArchived)
        ?? account.CashAccounts.FirstOrDefault(c => c.Currency == Currencies.Pln);

    private async Task<LedgerResult> RunCashLedgerAsync(IReadOnlyCollection<BrokerAccount> owned, CancellationToken ct)
    {
        var catalog = new AccountCatalog(owned);
        var txs = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var instrumentIds = txs.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        var instrumentMap = instrumentIds.Count == 0
            ? new Dictionary<Guid, Instrument>()
            : (await instruments.GetByIdsAsync(instrumentIds, ct)).ToDictionary(i => i.Id);
        return new FifoEngine(catalog, instrumentMap, FxRateTable.Empty, ConversionMode.Valuation).Process(txs);
    }

    public async Task<OperationResult<Transaction>> PurchaseAsync(Guid userId, BondPurchaseInput input, CancellationToken ct = default)
    {
        if (input.Quantity <= 0)
        {
            throw new DomainException("Liczba obligacji musi być dodatnia.");
        }

        var code = input.Series.Trim().ToUpperInvariant();
        if (!TreasuryBondSeries.TryParse(code, out var type, out _))
        {
            throw new DomainException("Nieprawidłowy kod serii (np. EDO0435).");
        }

        // Prawo do konta przed dopisaniem serii do wspólnego katalogu - odrzucony zakup nie może go zmieniać.
        var account = await access.GetEditableAsync(userId, input.BrokerAccountId, ct);
        // Zakup poza portfelem sprawdzony przed zapisem - inaczej zostałby w portfelu z komunikatem o błędzie.
        var holderLabel = input.OutsidePortfolio ? TransactionService.NormalizeHolderLabel(input.HolderLabel) : null;
        if (input.OutsidePortfolio && TransactionService.OutsideAccountRefusal(account) is { } refusal)
        {
            throw new DomainException(refusal);
        }
        var series = await seriesRepository.GetBySeriesAsync(code, ct);
        string? warning = null;
        if (series is null && await AdminGuard.IsAdminAsync(users, userId, ct))
        {
            if (input.FirstPeriodRate is not > 0)
            {
                throw new DomainException($"Seria {code} nie jest w katalogu - podaj oprocentowanie pierwszego okresu i marżę.");
            }

            series = new TreasuryBondSeries
            {
                Series = code,
                BondType = type,
                FirstPeriodRate = input.FirstPeriodRate.Value,
                Margin = input.Margin ?? 0,
                Source = "Ręcznie",
            };
            series.EarlyRedemptionFee = input.EarlyRedemptionFee ?? series.StandardEarlyRedemptionFee;
            await StoreSeriesAsync(series, ct);
        }
        else if (series is null || series.FirstPeriodRate <= 0)
        {
            // Katalog serii jest wspólny, a oferta nie nadpisuje serii już w nim zapisanych - parametry wpisane przez użytkownika zmieniłyby
            // wycenę u wszystkich posiadaczy serii. Seria z obligacjeskarbowe.pl (także seria zapisana bez parametrów - uzupełniana, gdy źródło
            // już je podaje), a gdy źródło nie zna jej parametrów - do uzupełnienia przez administratora.
            var (_, missing, awaitsSource) = await EnsureSeriesAsync(code, ct);
            if (missing is not null)
            {
                warning = awaitsSource ? missing
                    : $"Seria {code}: obligacjeskarbowe.pl nie podaje kompletu parametrów - wycena tych obligacji będzie niepełna, dopóki " +
                      "administrator nie uzupełni serii (katalog serii jest wspólny dla wszystkich użytkowników).";
            }

            series = await seriesRepository.GetBySeriesAsync(code, ct) ?? throw new DomainException($"Nie udało się dodać serii {code} do katalogu.");
        }

        var instrument = await EnsureInstrumentAsync(series, ct);
        var cash = input.CashAccountId ?? DefaultPlnCashAccount(account)?.Id
            ?? throw new DomainException("Konto nie ma rachunku pieniężnego w PLN.");
        if (!account.CashAccounts.Any(c => c.Id == cash))
        {
            throw new DomainException("Wskazany rachunek pieniężny nie należy do wybranego konta.");
        }

        var securities = input.SecuritiesAccountId ?? account.SecuritiesAccounts.FirstOrDefault()?.Id
            ?? throw new DomainException("Konto nie ma rachunku papierów wartościowych.");
        if (!account.SecuritiesAccounts.Any(s => s.Id == securities))
        {
            throw new DomainException("Wskazany rachunek papierów wartościowych nie należy do wybranego konta.");
        }

        if (input.IsRollover && input.RolloverPrice is { } offered && (offered <= 0 || offered > series.Nominal))
        {
            throw new DomainException($"Cena przy zamianie musi być większa od zera i nie większa niż wartość nominalna ({series.Nominal:0.##} zł).");
        }

        var price = input.IsRollover ? Math.Round(input.RolloverPrice ?? series.RolloverPrice, 2) : series.Nominal;

        Guid? createdDepositId = null;
        if (input.AddMissingCashDeposit)
        {
            var owned = await access.GetOwnAccountsAsync(account.OwnerUserId, ct);
            var currentBalance = (await RunCashLedgerAsync(owned, ct)).CashBalance(cash);
            var missing = MoneyMath.Round2(input.Quantity * price - Math.Max(0m, currentBalance));
            if (missing > 0)
            {
                var deposit = await transactionService.CreateAsync(userId, new TransactionInput
                {
                    Type = TransactionType.Deposit,
                    BrokerAccountId = account.Id,
                    CashAccountId = cash,
                    Date = input.PurchaseDate.ToDateTime(TimeOnly.MinValue),
                    GrossAmount = missing,
                    Note = $"Wpłata na zakup obligacji {code}",
                }, ct);
                createdDepositId = deposit.Value.Id;
            }
        }

        OperationResult<Transaction> result;
        try
        {
            result = await transactionService.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Buy,
                BrokerAccountId = account.Id,
                CashAccountId = cash,
                SecuritiesAccountId = securities,
                InstrumentId = instrument.Id,
                Date = input.PurchaseDate.ToDateTime(TimeOnly.MinValue),
                Quantity = input.Quantity,
                Price = price,
                Note = input.IsRollover ? "Zakup w drodze zamiany" : null,
            }, ct);
            if (input.OutsidePortfolio)
            {
                await transactionService.SetOutsidePortfolioAsync(userId, result.Value.Id, true, holderLabel, ct);
            }
        }
        catch when (createdDepositId is { } depId)
        {
            try
            {
                await transactionService.DeleteAsync(userId, depId, ct: CancellationToken.None);
            }
            catch (Exception cleanupEx)
            {
                logger.LogWarning(cleanupEx, "Nie udało się cofnąć pomocniczej wpłaty {DepositId} po błędzie zakupu obligacji", depId);
            }

            throw;
        }

        return warning is null ? result : result with { Warnings = [.. result.Warnings, warning] };
    }

    /// <summary>
    /// Wycena wykupu wskazanej liczby obligacji na dzień - FIFO po partiach (albo tylko ze wskazanej partii <paramref name="lotId"/>), dokładnie
    /// tak, jak zaksięguje ją <see cref="RedeemAsync"/> (podgląd w oknie wykupu po zmianie liczby albo daty).
    /// </summary>
    /// <param name="lotId">Partia (operacja nabycia) z wiersza tabeli: wykup tylko z niej - np. obligacje dziecka obok własnych tej samej serii.</param>
    public async Task<BondRedemptionQuote> QuoteRedeemAsync(Guid userId, Guid securitiesAccountId, Guid instrumentId, decimal quantity, DateOnly date,
        Guid? lotId = null, CancellationToken ct = default)
    {
        // Partie na dzień wykupu (także z datą wsteczną) - nie kupione później ani nie sprzedane wcześniej.
        var holdings = (await GetHoldingsAsync(userId, userId, date, ct))
            .Where(h => h.Lot.SecuritiesAccountId == securitiesAccountId && h.Instrument.Id == instrumentId && (lotId is null || h.Lot.OpenTransactionId == lotId))
            .OrderBy(h => h.Lot.OpenDate).ToList();
        if (lotId is not null && holdings.Sum(h => h.Quantity) < quantity && quantity > 0)
        {
            throw new DomainException(holdings.Count == 0
                ? $"Tej partii nie ma na rachunku w dniu wykupu ({date:dd.MM.yyyy})."
                : $"Ta partia ma {holdings.Sum(h => h.Quantity):0.##} szt. - wykup innych partii zapisz osobno, z ich wierszy.");
        }

        if (holdings.Sum(h => h.Quantity) < quantity || quantity <= 0)
        {
            throw new DomainException("Nieprawidłowa liczba obligacji do wykupu.");
        }

        var cpi = await GetCpiTableAsync(ct);
        decimal gross = 0, interest = 0, fee = 0, taxable = 0, tax = 0, left = quantity;
        var isEarly = false;
        foreach (var h in holdings)
        {
            if (left <= 0)
            {
                break;
            }

            if (h.Series is null)
            {
                throw new DomainException(h.Problem ?? "Brak parametrów serii.");
            }

            var take = Math.Min(left, h.Quantity);
            var valuation = TreasuryBondCalculator.Value(h.Series.ToParameters(), DateOnly.FromDateTime(h.Lot.OpenDate), date, cpi);
            // Stopa oszacowana z nieaktualnego CPI zostałaby w księdze na stałe - wykup dopiero z właściwym odczytem (albo ręcznie z kwotą z PKO).
            if (valuation.Periods.Any(p => p.IsRateEstimated))
            {
                throw new DomainException($"Brak odczytu CPI potrzebnego do stopy {h.Series.Series} - wykup policzyłby się ze stopy szacunkowej. "
                                          + "Odśwież CPI (GUS) albo zapisz wykup ręcznie z kwotą z rozliczenia PKO.");
            }

            var quote = TreasuryBondCalculator.QuoteRedemption(valuation, take, h.PurchasePrice > 0 ? h.PurchasePrice : h.Series.Nominal,
                h.Series.EarlyRedemptionFee, h.Taxed);
            gross += quote.GrossValue;
            interest += quote.Interest;
            fee += quote.Fee;
            taxable += quote.TaxableIncome;
            tax += quote.Tax;
            isEarly |= quote.IsEarly;
            left -= take;
        }

        return new BondRedemptionQuote(quantity, gross, interest, fee, taxable, tax, gross - fee - tax, isEarly);
    }

    /// <summary>Wykup (przedterminowy lub w terminie) wskazanej liczby obligacji - FIFO po partiach albo ze wskazanej partii.</summary>
    /// <param name="lotId">Partia (operacja nabycia) do wykupu - zapisana we wskazaniu partii (<see cref="Transaction.LotKey"/>).</param>
    public async Task<OperationResult<Transaction>> RedeemAsync(Guid userId, Guid brokerAccountId, Guid securitiesAccountId, Guid instrumentId,
        decimal quantity, DateOnly date, Guid? cashAccountId, Guid? lotId = null, CancellationToken ct = default)
    {
        var quote = await QuoteRedeemAsync(userId, securitiesAccountId, instrumentId, quantity, date, lotId, ct);
        var account = await access.GetEditableAsync(userId, brokerAccountId, ct);
        var cash = cashAccountId ?? account.CashAccounts.FirstOrDefault(c => c.Currency == Currencies.Pln)?.Id
            ?? throw new DomainException("Konto nie ma rachunku pieniężnego w PLN - dodaj go, aby zaksięgować wykup.");
        return await transactionService.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Redemption,
            BrokerAccountId = brokerAccountId,
            CashAccountId = cash,
            SecuritiesAccountId = securitiesAccountId,
            InstrumentId = instrumentId,
            Date = date.ToDateTime(TimeOnly.MinValue),
            Quantity = quantity,
            Price = quantity == 0 ? 0 : Math.Round(quote.GrossValue / quantity, 4),
            GrossAmount = quote.GrossValue,
            Fee = quote.Fee,
            Tax = quote.Tax,
            Note = "Wykup obligacji (wyliczony automatycznie)",
            LotKey = lotId is { } lot ? LotKeys.ForAcquisition(lot) : null,
        }, ct);
    }

    /// <summary>Kupon zapisany z importu (data księgowania PKO) albo ręcznie może mieć datę inną niż rocznica - tolerancja przy szukaniu duplikatu.</summary>
    private const int CouponDateToleranceDays = 7;

    /// <summary>
    /// Księguje należne, a niezaksięgowane kupony obligacji COI (odsetki wypłacane co roku) - dla każdej partii, także już wykupionej,
    /// od liczby obligacji, które partia miała w dniu wypłaty kuponu (zakup minus zbycia sprzed tego dnia).
    /// </summary>
    /// <summary>Księgowanie kuponów użytkownika po kolei - dwa równoległe wywołania (dwie karty) sprawdzałyby istniejące kupony przed zapisem drugiego.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> CouponLocks = new();

    public async Task<int> BookCouponsAsync(Guid userId, CancellationToken ct = default)
    {
        var gate = CouponLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await BookCouponsCoreAsync(userId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<int> BookCouponsCoreAsync(Guid userId, CancellationToken ct)
    {
        var owned = await access.GetOwnAccountsAsync(userId, ct);
        var txs = await transactions.GetByBrokerAccountsAsync(owned.Select(a => a.Id).ToList(), ct);
        var instrumentIds = txs.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        var instrumentMap = (await instruments.GetByIdsAsync(instrumentIds, ct)).ToDictionary(i => i.Id);
        var series = (await seriesRepository.GetAllAsync(ct)).ToDictionary(s => s.Series, StringComparer.OrdinalIgnoreCase);
        var coiIds = instrumentMap.Values.Where(i => i.Type == InstrumentType.TreasuryBond && series.TryGetValue(i.Symbol, out var s)
                                                      && s.BondType == TreasuryBondType.Coi && s.FirstPeriodRate > 0).Select(i => i.Id).ToHashSet();
        if (coiIds.Count == 0)
        {
            return 0;
        }

        var ledger = new FifoEngine(new AccountCatalog(owned), instrumentMap, FxRateTable.Empty, ConversionMode.Valuation)
            .Process(txs.Where(t => t.InstrumentId is { } id && coiIds.Contains(id) || t.InstrumentId is null));
        // Partie zakupu: liczba pierwotna i zbycia (wykupy) z datami - otwarte z OpenLots, zamknięte tylko z rozliczeń FIFO.
        var lots = new Dictionary<(Guid Account, Guid Instrument, Guid? Buy, DateOnly Purchase), (decimal Original, List<(DateOnly Date, decimal Quantity)> Disposals)>();
        foreach (var lot in ledger.OpenLots.Where(l => coiIds.Contains(l.InstrumentId)))
        {
            lots[(lot.BrokerAccountId, lot.InstrumentId, lot.OpenTransactionId, DateOnly.FromDateTime(lot.OpenDate))] = (lot.OriginalQuantity, []);
        }

        foreach (var sold in ledger.Realized.Where(r => coiIds.Contains(r.InstrumentId) && r.BuyDate is not null))
        {
            var key = (sold.BrokerAccountId, sold.InstrumentId, sold.BuyTransactionId, DateOnly.FromDateTime(sold.BuyDate!.Value));
            var entry = lots.TryGetValue(key, out var found) ? found : (Original: 0m, Disposals: new List<(DateOnly, decimal)>());
            var closed = !ledger.OpenLots.Any(l => (l.BrokerAccountId, l.InstrumentId, (Guid?)l.OpenTransactionId, DateOnly.FromDateTime(l.OpenDate)) == key);
            entry.Disposals.Add((DateOnly.FromDateTime(sold.SellDate), sold.Quantity));
            lots[key] = closed ? (entry.Original + sold.Quantity, entry.Disposals) : entry;
        }

        var cpi = await GetCpiTableAsync(ct);
        var due = new Dictionary<(Guid Account, Guid Instrument, DateOnly Date), (decimal Gross, int Period)>();
        foreach (var ((account, instrumentId, _, purchase), (original, disposals)) in lots)
        {
            BondValuation valuation;
            try
            {
                valuation = TreasuryBondCalculator.Value(series[instrumentMap[instrumentId].Symbol].ToParameters(), purchase, clock.Today, cpi);
            }
            catch (DomainException)
            {
                continue;
            }

            foreach (var coupon in valuation.PaidCoupons)
            {
                // Kupon ze stopą szacunkową (brak CPI) nie jest księgowany - zaksięgowany raz, nie zostałby poprawiony; trafi przy kolejnym wywołaniu.
                if (valuation.Periods.FirstOrDefault(p => p.Number == coupon.PeriodNumber) is { IsRateEstimated: true })
                {
                    continue;
                }

                var quantity = original - disposals.Where(d => d.Date < coupon.PaymentDate).Sum(d => d.Quantity);
                if (quantity > 0)
                {
                    var key = (account, instrumentId, coupon.PaymentDate);
                    var current = due.GetValueOrDefault(key);
                    due[key] = (current.Gross + coupon.Amount * quantity, coupon.PeriodNumber);
                }
            }
        }

        // Kupony już zaksięgowane: każda operacja odsetek pokrywa jeden należny kupon - najpierw z tą samą datą, potem najbliższy
        // w granicach tolerancji (import z datą księgowania). Inaczej kupon partii kupionej kilka dni wcześniej „pokrywał” kupon
        // drugiej partii tej samej serii i ten nigdy nie powstawał.
        // Przy wykupie COI w terminie z importu PKO odsetki ostatniego (4.) okresu są wliczone w kwotę wykupu (brutto powyżej nominału,
        // bez opłaty za przedterminowy wykup) - taki wykup pokrywa kupon ostatniego okresu, żeby nie księgować go drugi raz.
        var coiPeriods = TreasuryBondDefinition.For(TreasuryBondType.Coi).PeriodCount;
        var bookedDates = txs.Where(t => t.Type == TransactionType.Interest && t.InstrumentId is { } id && coiIds.Contains(id))
            .GroupBy(t => (t.BrokerAccountId, t.InstrumentId!.Value))
            .ToDictionary(g => g.Key, g => g.Select(t => t.TradeDate).ToList());
        var maturityRedemptionDates = txs.Where(t => t.Type == TransactionType.Redemption && t.Fee == 0 && t.Quantity > 0
                && t.InstrumentId is { } id && coiIds.Contains(id)
                && t.GrossAmount > t.Quantity * series[instrumentMap[id].Symbol].Nominal + 0.005m)
            .GroupBy(t => (t.BrokerAccountId, t.InstrumentId!.Value))
            .ToDictionary(g => g.Key, g => g.Select(t => t.TradeDate).ToList());

        static bool TakeDate(Dictionary<(Guid Account, Guid Instrument), List<DateOnly>> pool, (Guid Account, Guid Instrument, DateOnly Date) key, bool exactOnly)
        {
            if (!pool.TryGetValue((key.Account, key.Instrument), out var dates))
            {
                return false;
            }

            if (exactOnly)
            {
                return dates.Remove(key.Date);
            }

            if (dates.Where(d => Math.Abs(d.DayNumber - key.Date.DayNumber) <= CouponDateToleranceDays)
                    .OrderBy(d => Math.Abs(d.DayNumber - key.Date.DayNumber)).Cast<DateOnly?>().FirstOrDefault() is not { } nearest)
            {
                return false;
            }

            dates.Remove(nearest);
            return true;
        }

        var covered = due.Where(kv => TakeDate(bookedDates, kv.Key, exactOnly: true)
                || kv.Value.Period == coiPeriods && TakeDate(maturityRedemptionDates, kv.Key, exactOnly: true))
            .Select(kv => kv.Key).ToHashSet();
        foreach (var (key, value) in due.Where(kv => !covered.Contains(kv.Key)).OrderBy(kv => kv.Key.Date))
        {
            if (TakeDate(bookedDates, key, exactOnly: false)
                || value.Period == coiPeriods && TakeDate(maturityRedemptionDates, key, exactOnly: false))
            {
                covered.Add(key);
            }
        }

        var booked = 0;
        foreach (var ((accountId, instrumentId, date), (grossRaw, period)) in due.OrderBy(d => d.Key.Date))
        {
            var account = owned.First(a => a.Id == accountId);
            var plnCash = account.CashAccounts.FirstOrDefault(c => c.Currency == Currencies.Pln);
            if (covered.Contains((accountId, instrumentId, date)) || plnCash is null)
            {
                continue;
            }

            var gross = MoneyMath.Round2(grossRaw);
            await transactionService.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Interest,
                BrokerAccountId = accountId,
                CashAccountId = plnCash.Id,
                InstrumentId = instrumentId,
                Date = date.ToDateTime(TimeOnly.MinValue),
                GrossAmount = gross,
                // Kupon na IKE-Obligacje (rachunek zwolniony z podatku od zysków) wpływa w całości - art. 21 ust. 1 pkt 58a ustawy o PIT.
                Tax = account.IsTaxable ? MoneyMath.Round2(gross * TreasuryBondCalculator.BelkaTaxRate) : 0m,
                Note = $"Kupon {instrumentMap[instrumentId].Symbol}, okres {period}",
            }, ct);
            booked++;
        }

        return booked;
    }

    /// <summary>
    /// Seria i instrument dla obligacji z importu. Brakującą serię - a także zapisaną wcześniej bez oprocentowania pierwszego okresu - pobiera
    /// z obligacjeskarbowe.pl; jeśli źródło nie podaje oprocentowania pierwszego okresu albo jest niedostępne, seria trafia do
    /// katalogu z tym, co wiadomo, a zwracane ostrzeżenie prosi o uzupełnienie parametrów albo zapowiada, że uzupełnią się same, gdy źródło
    /// znów zadziała (wycena partii wskaże brak).
    /// </summary>
    public async Task<(Instrument Instrument, string? Warning)> EnsureSeriesForImportAsync(string code, CancellationToken ct = default)
    {
        var (instrument, warning, _) = await EnsureSeriesAsync(code, ct);
        return (instrument, warning);
    }

    /// <returns>Instrument, ostrzeżenie o brakujących parametrach i czy brakuje ich tylko dlatego, że źródło było niedostępne.</returns>
    private async Task<(Instrument Instrument, string? Warning, bool AwaitsSource)> EnsureSeriesAsync(string code, CancellationToken ct)
    {
        code = code.Trim().ToUpperInvariant();
        if (!TreasuryBondSeries.TryParse(code, out var type, out _))
        {
            throw new DomainException($"Nieprawidłowy kod serii obligacji: {code}.");
        }

        var series = await seriesRepository.GetBySeriesAsync(code, ct);
        TreasuryBondSeries? found = null;
        var unavailable = false;
        if (series is null || series.FirstPeriodRate <= 0)
        {
            try
            {
                found = await offerProvider.GetSeriesAsync(code, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                unavailable = true;
                logger.LogDebug(ex, "Seria {Series}", code);
            }
        }

        if (series is null)
        {
            series = found ?? new TreasuryBondSeries { Series = code, BondType = type, Source = "Import - uzupełnij parametry" };
            if (found is null)
            {
                series.EarlyRedemptionFee = series.StandardEarlyRedemptionFee;
            }

            series.Series = code;
            series.BondType = type;
            series.UpdatedAtUtc = clock.UtcNow;
            var instrument = await EnsureInstrumentAsync(series, ct);
            series.InstrumentId = instrument.Id;
            await seriesRepository.UpsertAsync(series, ct);
        }
        else if (found is not null)
        {
            await CompleteSeriesAsync(series, found, ct);
        }

        // Marża przy serii bez oprocentowania I okresu jest zawsze ze źródła - strona serii jest znana, tylko nie podaje oprocentowania.
        string? warning = null;
        var awaitsSource = false;
        if (series.FirstPeriodRate <= 0 && series.Margin > 0)
        {
            warning = $"Seria {code}: obligacjeskarbowe.pl nie podaje oprocentowania pierwszego okresu (marża {series.Margin.ToString("0.00", CultureInfo.GetCultureInfo("pl-PL"))}%) - uzupełnij je w Obligacje skarbowe → Serie (list emisyjny serii).";
        }
        else if (series.FirstPeriodRate <= 0 && unavailable)
        {
            awaitsSource = true;
            warning = $"Seria {code}: obligacjeskarbowe.pl jest chwilowo niedostępne - parametry serii uzupełnią się same przy codziennym " +
                      "odświeżeniu oferty albo przy kolejnym imporcie lub zakupie tej serii; do tego czasu te obligacje są wyceniane po koszcie.";
        }
        else if (series.FirstPeriodRate <= 0)
        {
            warning = $"Seria {code}: brak parametrów (oprocentowanie I okresu, marża) - uzupełnij je w Obligacje skarbowe → Serie.";
        }
        else if (TreasuryBondDefinition.For(series.BondType).InflationIndexed && series.Margin <= 0)
        {
            warning = $"Seria {code}: brak marży - od drugiego okresu wycena liczyłaby samą inflację; uzupełnij marżę w Obligacje skarbowe → Serie.";
        }

        return (await EnsureInstrumentAsync(series, ct), warning, awaitsSource);
    }

    private async Task<Instrument> EnsureInstrumentAsync(TreasuryBondSeries series, CancellationToken ct)
    {
        var existing = await instruments.GetBySymbolAsync(series.Series, null, ct);
        if (existing is not null && existing.Type == InstrumentType.TreasuryBond)
        {
            return existing;
        }

        var def = TreasuryBondDefinition.For(series.BondType);
        var instrument = new Instrument
        {
            Symbol = series.Series,
            Name = $"Obligacje {def.Name}",
            Currency = Currencies.Pln,
            Type = InstrumentType.TreasuryBond,
            Country = "PL",
            Exchange = "PKO BP",
        };
        await instruments.AddAsync(instrument, ct);
        await logos.EnsureLogoAsync(instrument, ct: ct);
        return instrument;
    }
}
