using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

public sealed record BenchmarkSeries(Guid InstrumentId, string Name, string Currency, IReadOnlyList<(DateOnly Date, double Index)> Points)
{
    public double TotalReturn => Points.Count < 2 ? 0 : Points[^1].Index / Points[0].Index - 1;
}

public sealed record PeriodReturn(int Year, int? Month, double Return)
{
    public string Label => Month is { } m ? $"{Year}-{m:00}" : Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

public sealed record PerformanceResult(
    PerformanceMetrics Metrics,
    IReadOnlyList<BenchmarkSeries> Benchmarks,
    IReadOnlyList<PeriodReturn> Monthly,
    IReadOnlyList<PeriodReturn> Yearly)
{
    /// <summary>XIRR po inflacji i po podatku Belki (rachunki zwykłe).</summary>
    public RealReturnMetrics Real { get; init; } = new();
}

public sealed class PerformanceRequest
{
    public required Guid ViewerId { get; init; }
    public required Guid OwnerId { get; init; }
    public IReadOnlyCollection<Guid>? AccountIds { get; init; }
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public IReadOnlyCollection<Guid>? BenchmarkInstrumentIds { get; init; }
}

/// <summary>Wskaźniki zysków i strat: TWR, MWR (XIRR), CAGR, maksymalne obsunięcie, zmienność, Sharpe, benchmarki.</summary>
public sealed class PerformanceService(
    AccessService access,
    ITransactionRepository transactions,
    TransactionReadCache txCache,
    IInstrumentRepository instruments,
    IPriceHistoryRepository prices,
    InstrumentCatalog instrumentCatalog,
    FxService fx,
    BondService bonds,
    ITaxLossRepository taxLosses,
    ITaxTreatyRateRepository treatyRates,
    SettingsService settings,
    AppEvents events,
    PerformanceHistoryCache historyCache,
    ITaxScheduleFactory taxScheduleFactory,
    IAppClock clock)
{
    private ConcurrentDictionary<string, (string Version, DateTime At, PortfolioData Context)> HistoryCache => historyCache.Entries;
    private static readonly TimeSpan HistoryCacheTtl = TimeSpan.FromMinutes(5);

    private static readonly PortfolioData EmptyContext = new([], [], new AccountCatalog([]), new HashSet<Guid>(), new Dictionary<Guid, Instrument>(),
        new Dictionary<Guid, PriceSeries>(), FxRateTable.Empty, (_, _, _) => null, [], TreatyRates.Defaults);
    private static readonly string[] DefaultBenchmarks = ["WIG20.WA", "ETFBW20TR.WA", "^GSPC", "WIG.WA"];

    public async Task<IReadOnlyList<DailyValue>> GetHistoryAsync(Guid viewerId, Guid ownerId, IReadOnlyCollection<Guid>? accountIds,
        CancellationToken ct = default) => (await LoadAsync(viewerId, ownerId, accountIds, ct)).History;


    /// <summary>Dane portfela z zakresu (historia wartości i to, z czego ją zbudowano) oraz wycinek historii z okresu żądania.</summary>
    internal async Task<(PortfolioData Data, IReadOnlyList<DailyValue> Slice)> GetSliceAsync(PerformanceRequest request, CancellationToken ct)
    {
        var data = await LoadAsync(request.ViewerId, request.OwnerId, request.AccountIds, ct);
        return (data, data.History.Count == 0 ? [] : Slice(data.History, request.From, request.To ?? clock.Today));
    }

    /// <summary>Wycena na dowolny dzień: cena z historii (dziś - bieżące notowanie), kursy NBP, obligacje skarbowe.</summary>
    internal ValuationSource Valuation(PortfolioData data)
    {
        var today = clock.Today;
        decimal? UnitPrice(Guid instrumentId, DateOnly date) =>
            (data.Prices.TryGetValue(instrumentId, out var series) ? series.OnOrBefore(date) : null)
            ?? (date >= today && data.Instruments.TryGetValue(instrumentId, out var i) ? i.LastPrice : null);
        return new ValuationSource(data.Instruments, data.Fx, UnitPrice, data.LotValue);
    }

    private async Task<PortfolioData> LoadAsync(Guid viewerId, Guid ownerId, IReadOnlyCollection<Guid>? accountIds, CancellationToken ct)
    {
        var visible = await access.GetVisibleAccountsAsync(viewerId, ownerId, ct);
        var scopeAccounts = accountIds is { Count: > 0 } ? visible.Where(a => accountIds.Contains(a.Id)).ToList() : visible.ToList();
        var key = $"{viewerId:N}:{ownerId:N}:{string.Join(',', scopeAccounts.Select(a => a.Id).Order())}";
        var version = $"{events.DataVersion}:{events.MarketVersion}:{clock.Today}";
        if (HistoryCache.TryGetValue(key, out var hit) && hit.Version == version && clock.UtcNow - hit.At < HistoryCacheTtl)
        {
            return hit.Context;
        }

        if (scopeAccounts.Count == 0)
        {
            return EmptyContext;
        }

        var catalog = new AccountCatalog(visible);
        var scope = scopeAccounts.Select(a => a.Id).ToHashSet();
        // Operacje wszystkich kont, a nie tylko z zakresu: papiery przeniesione na konto z zakresu (np. migracja U75 → U15) niosą koszt
        // i datę zakupu z konta źródłowego - bez jego zakupów FIFO zgubiłoby te partie. Zakres zawężają dopiero kalkulatory
        // (historia wartości, atrybucja, struktura, dochód, podatek).
        var txs = await txCache.GetByBrokerAccountsAsync(viewerId, ownerId, visible.Select(a => a.Id).ToList(), transactions, ct);
        if (!txs.Any(t => scope.Contains(t.BrokerAccountId) || t.CounterBrokerAccountId is { } c && scope.Contains(c)))
        {
            return EmptyContext;
        }

        var ids = txs.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        // Walory i notowania w widoku właściciela portfela (jego wersje walorów i źródła notowań).
        var instrumentMap = (await instrumentCatalog.GetAsync(ownerId, ids, ct)).ToDictionary(i => i.Id);
        // Partie poza portfelem (np. obligacje dzieci) - wszystkie wskaźniki i analizy bez nich (ich zakup to wypłata, wykup i kupony - wpłaty).
        txs = OutsidePortfolioLots.Apply(txs, new FifoEngine(catalog, instrumentMap, FxRateTable.Empty, ConversionMode.Valuation));
        var first = txs.Min(t => t.TradeDate);
        var today = clock.Today;
        var priceMap = (await instrumentCatalog.GetHistoriesAsync(ownerId, ids, first.AddDays(-10), ct))
            .ToDictionary(kv => kv.Key, kv => new PriceSeries(kv.Value));
        var currencies = visible.SelectMany(a => a.CashAccounts).Select(c => c.Currency).Concat(instrumentMap.Values.Select(i => i.Currency)).Distinct().ToList();
        var fxTable = await fx.GetTableAsync(currencies, first, today, ensure: true, ct);
        var valuator = await bonds.CreateLotValuatorAsync(instrumentMap, ct);

        var history = PortfolioHistoryBuilder.Build(new PortfolioHistoryRequest
        {
            Transactions = txs,
            Accounts = catalog,
            Instruments = instrumentMap,
            Scope = scope,
            Prices = priceMap,
            Fx = fxTable,
            LotUnitValue = valuator,
            To = today,
        });

        var context = new PortfolioData(history, txs, catalog, scope, instrumentMap, priceMap, fxTable, valuator,
            await taxLosses.GetByOwnerAsync(ownerId, ct),
            new TreatyRates(await treatyRates.GetAllAsync(ct), await settings.GetForeignTaxCreditLimitAsync(ownerId, ct)))
        {
            IkzeRelief = await settings.GetIkzeReliefAsync(ownerId, ct),
        };
        Remember(key, version, context);
        return context;
    }

    /// <summary>Zapamiętuje kontekst zakresu w miejsce poprzedniej wersji i usuwa wygasłe wpisy (także innych widzów i zakresów).</summary>
    private void Remember(string key, string version, PortfolioData context)
    {
        var now = clock.UtcNow;
        foreach (var entry in HistoryCache)
        {
            if (now - entry.Value.At >= HistoryCacheTtl)
            {
                // Usuwa tylko odczytany wpis - nie świeższy, zapisany w międzyczasie pod tym samym kluczem.
                HistoryCache.TryRemove(entry);
            }
        }

        HistoryCache[key] = (version, now, context);
    }

    public async Task<PerformanceResult> CalculateAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        var context = await LoadAsync(request.ViewerId, request.OwnerId, request.AccountIds, ct);
        var history = context.History;
        var today = clock.Today;
        if (history.Count == 0)
        {
            return new PerformanceResult(PerformanceMetrics.Empty(today), [], [], []);
        }

        var to = request.To ?? today;
        var slice = Slice(history, request.From, to);
        var metrics = PerformanceCalculator.Calculate(slice, await settings.GetRiskFreeRateAsync(ct));

        var benchmarks = new List<BenchmarkSeries>();
        // Domyślne wskaźniki porównawcze z katalogu - niezależnie od czyjejkolwiek listy obserwowanych.
        var benchmarkIds = request.BenchmarkInstrumentIds;
        if (benchmarkIds is null)
        {
            var found = new List<Guid>();
            foreach (var symbol in DefaultBenchmarks)
            {
                if (await instruments.GetByQuoteSymbolAsync(symbol, ct) is { } benchmark)
                {
                    found.Add(benchmark.Id);
                }
            }

            benchmarkIds = found;
        }

        foreach (var id in benchmarkIds)
        {
            var instrument = await instruments.GetByIdAsync(id, ct);
            if (instrument is null)
            {
                continue;
            }

            var series = new PriceSeries(await prices.GetAsync(id, metrics.From.AddDays(-10), to, ct));
            var start = series.OnOrBefore(metrics.From);
            // Pomijamy benchmarki bez historii obejmującej okres (np. indeksy GPW, których historię budujemy od zera).
            if (start is null or 0 || series.Count < 10)
            {
                continue;
            }

            var points = metrics.Series.Select(p => (p.Date, (double)((series.OnOrBefore(p.Date) ?? start.Value) / start.Value))).ToList();
            benchmarks.Add(new BenchmarkSeries(id, instrument.Symbol, instrument.Currency, points));
        }

        return new PerformanceResult(metrics, benchmarks, PeriodReturns(metrics.Series, monthly: true), PeriodReturns(metrics.Series, monthly: false))
        {
            Real = RealReturnCalculator.Calculate(slice, new PriceLevel(await bonds.GetCpiAsync(ct)), TaxSchedule(context, metrics.To)),
        };
    }

    /// <summary>Inflacja i stopa zwrotu przed i po podatku Belki - w latach, miesiącach albo narastająco (wykres).</summary>
    public async Task<IReadOnlyList<RealReturnPoint>> GetRealReturnSeriesAsync(PerformanceRequest request, RealReturnView view, CancellationToken ct = default)
    {
        var context = await LoadAsync(request.ViewerId, request.OwnerId, request.AccountIds, ct);
        if (context.History.Count == 0)
        {
            return [];
        }

        var slice = Slice(context.History, request.From, request.To ?? clock.Today);
        if (slice.Count < 2)
        {
            return [];
        }

        return RealReturnCalculator.Series(slice, new PriceLevel(await bonds.GetCpiAsync(ct)), TaxSchedule(context, slice[^1].Date), view);
    }

    /// <summary>Podatek Belki do zapłaty, gdyby w danym dniu sprzedać wszystko (z niezapłaconym podatkiem za poprzedni rok).</summary>
    internal decimal TaxLiability(PortfolioData context, DateOnly date) => TaxSchedule(context, date)?.Liability(date) ?? 0m;

    /// <summary>Podatek Belki rachunków zwykłych z zakresu - wycena z historii cen (dzisiaj: bieżące notowanie).</summary>
    private ITaxSchedule? TaxSchedule(PortfolioData context, DateOnly until) =>
        context.TaxSchedules.GetOrAdd(until, date =>
        {
            var valuation = Valuation(context);
            return taxScheduleFactory.Create(new TaxScheduleRequest(
                context.Transactions, context.Catalog, context.Instruments, context.Fx, valuation.Price, context.LotValue, date,
                context.DeclaredLosses, context.Treaties, context.Scope,
                context.IkzeRelief.IsActive ? context.IkzeRelief.Rate : null));
        });

    /// <summary>Wycinek historii od daty: dzień poprzedni jako stan otwarcia (bez przepływu).</summary>
    private static IReadOnlyList<DailyValue> Slice(IReadOnlyList<DailyValue> history, DateOnly? from, DateOnly to)
    {
        var inRange = history.Where(h => h.Date <= to).ToList();
        if (from is null || inRange.Count == 0 || from <= inRange[0].Date)
        {
            return inRange;
        }

        var opening = inRange.LastOrDefault(h => h.Date < from);
        var rest = inRange.Where(h => h.Date >= from).ToList();
        return opening is null ? rest : [opening with { NetFlow = 0 }, .. rest];
    }

    private static List<PeriodReturn> PeriodReturns(IReadOnlyList<PerformancePoint> series, bool monthly)
    {
        var result = new List<PeriodReturn>();
        if (series.Count < 2)
        {
            return result;
        }

        // Pierwszy punkt to stan otwarcia (przy From - dzień przed okresem): tylko początkowy poziom indeksu, nie osobny okres
        // („2025: 0,00%” w widoku od 1 stycznia).
        var groups = series.Skip(1).GroupBy(p => monthly ? (p.Date.Year, p.Date.Month) : (p.Date.Year, 0)).ToList();
        var previousEnd = series[0].TwrIndex;
        foreach (var g in groups)
        {
            var end = g.Last().TwrIndex;
            if (previousEnd > 0)
            {
                result.Add(new PeriodReturn(g.Key.Year, monthly ? g.Key.Item2 : null, end / previousEnd - 1));
            }

            previousEnd = end;
        }

        return result;
    }
}

/// <summary>Dane portfela z zakresu kont: historia wartości i to, z czego ją zbudowano (transakcje, ceny, kursy, wycena obligacji).</summary>
internal sealed record PortfolioData(
    IReadOnlyList<DailyValue> History,
    IReadOnlyList<Transaction> Transactions,
    AccountCatalog Catalog,
    ISet<Guid> Scope,
    IReadOnlyDictionary<Guid, Instrument> Instruments,
    IReadOnlyDictionary<Guid, PriceSeries> Prices,
    IFxRateLookup Fx,
    Func<Guid, DateOnly, DateOnly, decimal?> LotValue,
    IReadOnlyList<TaxLoss> DeclaredLosses,
    TreatyRates Treaties)
{
    /// <summary>Harmonogramy podatku według dnia końca (podatek należny na dzień liczony raz; null w wydaniu bez modułu Plus).</summary>
    public ConcurrentDictionary<DateOnly, ITaxSchedule?> TaxSchedules { get; } = new();

    /// <summary>Stawki PIT właściciela do ulgi IKZE (ustawienie użytkownika: domyślna i wyjątki dla lat).</summary>
    public IkzeReliefPlan IkzeRelief { get; init; } = IkzeReliefPlan.None;
}

/// <summary>
/// Pamięć kontekstów historii wyników (<see cref="PerformanceService"/>) - jedna na proces (singleton), a nie statyczna: kontekst według zakresu
/// (widz:właściciel:konta), tylko w ostatniej wersji danych i notowań; nowa wersja zastępuje starą, a wpisy wygasłe są usuwane przy zapisie,
/// więc słownik nie rośnie z każdym odświeżeniem notowań.
/// </summary>
public sealed class PerformanceHistoryCache
{
    internal ConcurrentDictionary<string, (string Version, DateTime At, PortfolioData Context)> Entries { get; } = new();

    /// <summary>Usuwa konteksty, w których użytkownik jest widzem albo właścicielem (zmiana jego kluczy danych - wylogowanie, udostępnienie).</summary>
    public void Forget(Guid userId)
    {
        var id = userId.ToString("N");
        foreach (var key in Entries.Keys.Where(k => k.Split(':') is [var viewer, var owner, ..] && (viewer == id || owner == id)))
        {
            Entries.TryRemove(key, out _);
        }
    }

    /// <summary>Liczba zapamiętanych kontekstów widza dla portfela właściciela (wszystkie zakresy kont) - do testów.</summary>
    internal int Count(Guid viewerId, Guid ownerId) =>
        Entries.Keys.Count(k => k.StartsWith($"{viewerId:N}:{ownerId:N}:", StringComparison.Ordinal));
}
