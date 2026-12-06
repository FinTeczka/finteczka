using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio.Analytics;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;

namespace FinTeczka.Application.Services;

/// <summary>Twój portfel na tle alternatyw z tymi samymi wpłatami i wypłatami.</summary>
public sealed record ComparisonResult(
    decimal PortfolioEndValue,
    double? PortfolioXirr,
    IReadOnlyList<(DateOnly Date, decimal Value)> PortfolioSeries,
    IReadOnlyList<(DateOnly Date, decimal Value)> InvestedSeries,
    IReadOnlyList<AlternativeResult> Alternatives);

public sealed record RiskReport(PerformanceMetrics Metrics, IReadOnlyList<RollingPoint> Rolling);

/// <summary>Zasada 3% / 4%: wydatki właściciela portfela (null - nie podane) i podatek Belki, gdyby dziś sprzedać wszystko.</summary>
public sealed record WithdrawalRuleResult(ExpensePlan? Plan, WithdrawalReport? Report, decimal TaxLiabilityPln);

/// <summary>Rebalansowanie: docelowe udziały właściciela (klasa → procent; puste - nie ustawiono) i plan dla bieżących kont.</summary>
public sealed record RebalanceReport(IReadOnlyDictionary<string, decimal> Targets, RebalancePlan? Plan)
{
    /// <summary>Posiadane fundusze i ETF-y z ich składem (Opis.txt pkt 66) - od największego.</summary>
    public IReadOnlyList<FundHolding> Funds { get; init; } = [];
}

/// <summary>Fundusz albo ETF w portfelu: wartość i skład podany przez właściciela (null - liczy się jako „ETF” / „Fundusz”).</summary>
public sealed record FundHolding(Domain.Instruments.Instrument Instrument, decimal ValuePln, IReadOnlyDictionary<string, decimal>? Composition);

/// <summary>Analizy portfela: porównanie z alternatywami, dochód pasywny, wkład walorów, ryzyko w czasie, struktura i ekspozycja.</summary>
public sealed class PortfolioAnalyticsService(
    PerformanceService performance,
    AccessService access,
    InstrumentService instrumentService,
    IInstrumentRepository instruments,
    IPriceHistoryRepository prices,
    MarketDataService marketData,
    FxService fx,
    BondService bonds,
    SettingsService settings,
    IEstateRepository estates,
    PortfolioService portfolio,
    IMarketDataSource source,
    FundProfileService fundProfiles,
    IAppClock clock)
{
    /// <summary>ETF-y akumulujące dywidendy (stopa całkowita) - te same wpłaty zainwestowane w szeroki rynek.</summary>
    public static readonly IReadOnlyList<(string QuoteSymbol, string Name)> EtfAlternatives =
    [
        ("CSPX.L", "S&P 500 (iShares, akumulujący)"),
        ("IWDA.L", "MSCI World (iShares, akumulujący)"),
        ("ETFBW20TR.WA", "WIG20TR (Beta ETF)"),
    ];

    /// <summary>Marża obligacji indeksowanych inflacją (jak EDO) w porównaniu.</summary>
    public const decimal InflationBondMargin = 0.0125m;

    public async Task<ComparisonResult> CompareAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        var (_, slice) = await performance.GetSliceAsync(request, ct);
        if (slice.Count < 2)
        {
            return new ComparisonResult(0, null, [], [], []);
        }

        var start = slice[0].Date;
        var end = slice[^1].Date;
        var monthEnds = slice.Where((h, i) => i == slice.Count - 1 || slice[i + 1].Date.Month != h.Date.Month || slice[i + 1].Date.Year != h.Date.Year).ToList();
        var monthEndDates = monthEnds.Select(h => h.Date).ToHashSet();
        decimal invested = slice[0].Value - slice[0].NetFlow;
        var investedSeries = new List<(DateOnly, decimal)>();
        foreach (var day in slice)
        {
            invested += day.NetFlow;
            if (monthEndDates.Contains(day.Date))
            {
                investedSeries.Add((day.Date, invested));
            }
        }

        var portfolioFlows = slice.Where(h => h.NetFlow != 0).Select(h => (h.Date, -h.NetFlow)).ToList();
        if (slice[0].Value - slice[0].NetFlow > 0)
        {
            portfolioFlows.Add((start, -(slice[0].Value - slice[0].NetFlow)));
        }

        portfolioFlows.Add((end, slice[^1].Value));

        var alternatives = new List<AlternativeResult>();
        foreach (var (quoteSymbol, name) in EtfAlternatives)
        {
            alternatives.Add(await EtfAlternativeAsync(request.OwnerId, quoteSymbol, name, slice, start, end, ct));
        }

        var level = new PriceLevel(await bonds.GetCpiAsync(ct));
        if (level.At(start) is { } startLevel && startLevel > 0)
        {
            decimal? Indexed(DateOnly date, decimal margin) => level.At(date) is { } l
                ? l / startLevel * (decimal)Math.Pow(1 + (double)margin, (date.DayNumber - start.DayNumber) / 365.0)
                : null;
            alternatives.Add(AlternativeSimulator.Simulate($"Obligacje indeksowane inflacją (CPI + {InflationBondMargin * 100:0.##}%, wzorcowe)", slice,
                d => Indexed(d, InflationBondMargin)));
            alternatives.Add(AlternativeSimulator.Simulate("Inflacja (sama siła nabywcza wpłat)", slice, d => Indexed(d, 0)));
        }

        return new ComparisonResult(slice[^1].Value, Xirr.Calculate(portfolioFlows), monthEnds.Select(h => (h.Date, h.Value)).ToList(), investedSeries,
            alternatives);
    }

    /// <summary>ETF z katalogu (dodawany i uzupełniany o historię na żądanie), cena przeliczona na PLN kursem NBP.</summary>
    private async Task<AlternativeResult> EtfAlternativeAsync(Guid userId, string quoteSymbol, string name, IReadOnlyList<DailyValue> slice, DateOnly start,
        DateOnly end, CancellationToken ct)
    {
        try
        {
            var instrument = await instruments.GetByQuoteSymbolAsync(quoteSymbol, ct) ?? await instrumentService.GetOrCreateFromQuoteSymbolAsync(quoteSymbol, ct);
            if (instrument.HistoryLoadedFrom is not { } loadedFrom || loadedFrom > start.AddDays(-7))
            {
                await marketData.LoadHistoryAsync(instrument, start.AddDays(-10), ct);
            }
            else if (instrument.HistoryLoadedUntil is not { } until || until < clock.Today.AddDays(-3))
            {
                await marketData.LoadHistoryAsync(instrument, null, ct);
            }

            var history = await prices.GetAsync(instrument.Id, start.AddDays(-10), end, ct);
            if (history.Count == 0)
            {
                return new AlternativeResult { Name = name };
            }

            var series = new PriceSeries(history);
            var rates = await fx.GetTableAsync([instrument.Currency], start.AddDays(-10), end, ensure: true, ct);
            decimal? Pln(DateOnly date) => series.OnOrBefore(date) is { } close
                ? close * (Domain.Common.Currencies.IsPln(instrument.Currency) ? 1m : rates.GetRateOnOrBefore(instrument.Currency, date)?.Rate ?? 0m)
                : null;
            return AlternativeSimulator.Simulate(name, slice, Pln, history.Min(p => p.Date));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new AlternativeResult { Name = name };
        }
    }

    public async Task<IncomeReport> GetIncomeAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        var (data, slice) = await performance.GetSliceAsync(request, ct);
        if (slice.Count < 2)
        {
            return new IncomeReport();
        }

        // Wycinek zaczyna się od dnia otwarcia (dzień przed From) - jego wypłaty należą do poprzedniego okresu.
        var from = request.From is { } f && f > slice[0].Date ? f : slice[0].Date;
        // Najem nieruchomości - tylko w widoku całego własnego portfela: nieruchomości nie należą do kont ani do udostępnienia.
        var rentals = request.AccountIds is null && request.ViewerId == request.OwnerId
            ? EstateCalculator.RentalFlows(await estates.GetEstatesAsync(request.OwnerId, ct),
                RentalTax.EffectiveEntries(await estates.GetEntriesAsync(request.OwnerId, ct), await settings.GetRentalTaxSettingsAsync(request.OwnerId, ct)))
            : null;
        return IncomeAnalyzer.Analyze(data.Transactions, data.Catalog, performance.Valuation(data), data.Scope, from, slice[^1].Date, rentals);
    }

    public async Task<AttributionReport> GetAttributionAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        var (data, slice) = await performance.GetSliceAsync(request, ct);
        return AttributionCalculator.Calculate(data.Transactions, data.Catalog, performance.Valuation(data), data.Scope, slice);
    }

    public async Task<RiskReport> GetRiskAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        var (data, slice) = await performance.GetSliceAsync(request, ct);
        var riskFree = await settings.GetRiskFreeRateAsync(ct);
        var metrics = PerformanceCalculator.Calculate(slice, riskFree);
        // Ruchome okno 12 miesięcy z całej historii, punkty tylko z okresu - przy okresie 1R okno sięga roku wcześniej (z samego okresu byłby
        // najwyżej jeden punkt, bez wykresu).
        IReadOnlyList<RollingPoint> rolling = slice.Count == 0
            ? []
            : RiskCalculator.Rolling(PerformanceCalculator.Calculate(data.History, riskFree).Series)
                .Where(p => p.Date >= slice[0].Date && p.Date <= slice[^1].Date).ToList();
        return new RiskReport(metrics, rolling);
    }

    /// <summary>Zasada 3% / 4% na wydatkach właściciela portfela (widz udostępnionego portfela widzi je bez edycji).</summary>
    public async Task<WithdrawalRuleResult> GetWithdrawalRuleAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        if (request.ViewerId != request.OwnerId)
        {
            await access.GetVisibleAccountsAsync(request.ViewerId, request.OwnerId, ct); // brak udostępnienia - AccessDeniedException
        }

        var plan = await settings.GetExpensePlanAsync(request.OwnerId, ct);
        if (plan is null)
        {
            return new WithdrawalRuleResult(null, null, 0);
        }

        var (data, slice) = await performance.GetSliceAsync(request, ct);
        var report = WithdrawalRuleCalculator.Calculate(plan, new PriceLevel(await bonds.GetCpiAsync(ct)), data.History, slice, clock.Today);
        var tax = slice.Count > 0 ? performance.TaxLiability(data, slice[^1].Date) : 0;
        return new WithdrawalRuleResult(plan, report, tax);
    }

    /// <summary>Zapisuje wydatki zalogowanego użytkownika (dla jego własnego portfela).</summary>
    public Task SaveExpensePlanAsync(Guid userId, ExpensePlan plan, CancellationToken ct = default) =>
        settings.SetExpensePlanAsync(userId, plan, clock.Today.Year, ct);

    /// <summary>
    /// Rebalansowanie do docelowej struktury właściciela portfela (Opis.txt pkt 57) dla kont z żądania: plan zakupów z dopłaty albo ze sprzedażą
    /// i szacunkiem podatku. Bez zapisanych celów - sam słownik celów (pusty).
    /// </summary>
    public async Task<RebalanceReport> GetRebalanceAsync(PerformanceRequest request, decimal contribution, bool withSales, CancellationToken ct = default)
    {
        // Migawka sprawdza dostęp widza do portfela właściciela (brak udostępnienia - AccessDeniedException).
        var snapshot = await portfolio.GetSnapshotAsync(request.ViewerId, request.OwnerId, ct);
        var targets = await settings.GetTargetAllocationAsync(request.OwnerId, ct);
        var compositions = await settings.GetFundCompositionsAsync(request.OwnerId, ct);
        var accounts = snapshot.Accounts.Where(a => request.AccountIds is null || request.AccountIds.Contains(a.Account.Id)).ToList();
        var funds = accounts.SelectMany(a => a.Holdings).Where(h => h.Quantity > 0 && AllocationClasses.CanSplit(h.Instrument.Type))
            .GroupBy(h => h.Instrument.Id)
            .Select(g => new FundHolding(g.First().Instrument, g.Sum(h => h.ValuePln), compositions.GetValueOrDefault(g.Key)))
            .OrderByDescending(f => f.ValuePln).ToList();
        if (targets.Count == 0)
        {
            return new RebalanceReport(targets, null) { Funds = funds };
        }

        // Opcje poza strukturą - to zakład na cenę innego waloru, a nie jego część (wystawione mają wartość ujemną).
        var holdings = accounts.SelectMany(a => a.Holdings).Where(h => h.Quantity > 0 && !h.Instrument.Type.IsOutsideAllocation()).Select(h =>
        {
            // Koszt partii w złotych: część kosztu pozycji według kosztu partii w jej walucie; wartość - według liczby sztuk.
            var cost = h.Lots.Sum(l => l.RemainingCost);
            return new RebalanceHolding(h.Symbol, h.AccountLabel, AllocationClasses.Key(h.Instrument.Type), h.ValuePln, h.Wrapper == AccountWrapper.Standard,
                h.Lots.Select(l => new RebalanceLot(h.ValuePln * l.Quantity / h.Quantity, cost > 0 ? h.CostPln * l.RemainingCost / cost : h.CostPln * l.Quantity / h.Quantity))
                    .ToList())
            {
                Composition = AllocationClasses.CanSplit(h.Instrument.Type) ? compositions.GetValueOrDefault(h.Instrument.Id) : null,
                InstrumentId = h.Instrument.Id,
            };
        }).ToList();
        return new RebalanceReport(targets, Rebalancer.Plan(holdings, accounts.Sum(a => a.CashPln), targets, Math.Max(0m, contribution), withSales)) { Funds = funds };
    }

    /// <summary>
    /// Skład funduszu albo ETF-u w portfelu zalogowanego użytkownika (Opis.txt pkt 66): klasy składników razem 100%; pusty słownik usuwa
    /// skład - walor liczy się wtedy jako „ETF” albo „Fundusz”.
    /// </summary>
    public async Task SaveFundCompositionAsync(Guid userId, Guid instrumentId, IReadOnlyDictionary<string, decimal> composition, CancellationToken ct = default)
    {
        var parts = composition.Where(c => c.Value != 0).ToDictionary(c => c.Key, c => Math.Round(c.Value, 2));
        if (parts.Keys.Any(k => !AllocationClasses.Components.Contains(k)) || parts.Values.Any(v => v is < 0 or > 100))
        {
            throw new DomainException("Udział składnika funduszu - od 0% do 100%.");
        }

        if (parts.Count > 0 && Math.Abs(parts.Values.Sum() - 100m) > 0.01m)
        {
            throw new DomainException($"Składniki funduszu muszą dawać razem 100% (teraz {parts.Values.Sum():0.##}%).");
        }

        if (parts.Count > 0 && (await instruments.GetByIdAsync(instrumentId, ct) is not { } instrument || !AllocationClasses.CanSplit(instrument.Type)))
        {
            throw new DomainException("Skład można podać tylko funduszowi albo ETF-owi.");
        }

        await settings.SetFundCompositionAsync(userId, instrumentId, parts, ct);
    }

    /// <summary>Skład funduszu podpowiadany przez źródło notowań (do sprawdzenia i zapisania przez użytkownika); null - źródło go nie zna.</summary>
    public async Task<IReadOnlyDictionary<string, decimal>?> SuggestFundCompositionAsync(Guid instrumentId, CancellationToken ct = default)
    {
        if (await instruments.GetByIdAsync(instrumentId, ct) is not { QuoteSymbol.Length: > 0 } instrument || !AllocationClasses.CanSplit(instrument.Type))
        {
            return null;
        }

        try
        {
            return await source.GetFundCompositionAsync(instrument, ct);
        }
        catch (HttpRequestException)
        {
            return null; // limit zapytań albo brak sieci - skład można wpisać ręcznie
        }
    }

    /// <summary>Docelowe udziały klas aktywów zalogowanego użytkownika (dla jego portfela): razem 100%; pusty słownik usuwa plan.</summary>
    public async Task SaveTargetAllocationAsync(Guid userId, IReadOnlyDictionary<string, decimal> targets, CancellationToken ct = default)
    {
        if (targets.Keys.Any(k => !AllocationClasses.All.Contains(k)) || targets.Values.Any(v => v is < 0 or > 100))
        {
            throw new DomainException("Udział klasy aktywów - od 0% do 100%.");
        }

        if (targets.Count > 0 && Math.Abs(targets.Values.Sum() - 100m) > 0.01m)
        {
            throw new DomainException($"Docelowe udziały muszą dawać razem 100% (teraz {targets.Values.Sum():0.##}%).");
        }

        await settings.SetTargetAllocationAsync(userId, targets.ToDictionary(t => t.Key, t => Math.Round(t.Value, 2)), ct);
    }

    public async Task<ExposureReport> GetExposureAsync(PerformanceRequest request, CancellationToken ct = default)
    {
        var (data, slice) = await performance.GetSliceAsync(request, ct);
        return slice.Count < 2
            ? new ExposureReport()
            : ExposureCalculator.Calculate(data.Transactions, data.Catalog, performance.Valuation(data), data.Scope, slice[0].Date, slice[^1].Date,
                await fundProfiles.GetForOwnerAsync(request.OwnerId, ct));
    }
}
