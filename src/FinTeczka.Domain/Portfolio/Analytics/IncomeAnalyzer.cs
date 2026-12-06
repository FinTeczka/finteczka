using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <param name="RentNetPln">Najem nieruchomości netto: przychody minus koszty i podatek (podatek od najmu jest też w <paramref name="TaxPln"/>).</param>
public sealed record IncomePeriod(int Year, int? Month, decimal DividendsNetPln, decimal InterestNetPln, decimal TaxPln, decimal RentNetPln = 0)
{
    public string Label => Month is { } m ? $"{Year}-{m:00}" : Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public decimal NetPln => DividendsNetPln + InterestNetPln + RentNetPln;
}

/// <summary>
/// Źródło dochodu (spółka, obligacja, odsetki od gotówki albo najem nieruchomości) w okresie i jego dochód na kolejne 12 miesięcy. Przy najmie
/// brutto to przychody minus koszty, a podatek - ryczałt od najmu.
/// </summary>
public sealed record IncomeSource(
    Guid? InstrumentId,
    string Name,
    string? Country,
    decimal GrossPln,
    decimal TaxPln,
    int Payments,
    DateOnly LastPayment)
{
    public decimal NetPln => GrossPln - TaxPln;
    /// <summary>Szacunek na 12 miesięcy: wypłaty z ostatnich 12 miesięcy na akcję × liczba akcji dziś.</summary>
    public decimal ForwardGrossPln { get; init; }
    public decimal ForwardNetPln { get; init; }
    /// <summary>Szacowana dywidenda roczna / koszt zakupu posiadanych akcji.</summary>
    public decimal? YieldOnCost { get; init; }
    /// <summary>Szacowana dywidenda roczna / bieżąca wartość posiadanych akcji.</summary>
    public decimal? CurrentYield { get; init; }
    public bool Held { get; init; }
}

public sealed record IncomeReport
{
    public IReadOnlyList<IncomePeriod> Monthly { get; init; } = [];
    public IReadOnlyList<IncomePeriod> Yearly { get; init; } = [];
    public IReadOnlyList<IncomeSource> Sources { get; init; } = [];
    public IReadOnlyList<(string Country, decimal GrossPln, decimal NetPln)> Countries { get; init; } = [];
    public decimal GrossPln { get; init; }
    public decimal TaxPln { get; init; }
    public decimal NetPln => GrossPln - TaxPln;
    public decimal DividendsNetPln { get; init; }
    public decimal InterestNetPln { get; init; }
    /// <summary>Najem nieruchomości netto w okresie (przychody minus koszty i podatek).</summary>
    public decimal RentNetPln { get; init; }
    /// <summary>Dochód netto z ostatnich 12 miesięcy (do końca okresu).</summary>
    public decimal TrailingNetPln { get; init; }
    public decimal ForwardGrossPln { get; init; }
    public decimal ForwardNetPln { get; init; }
    public decimal? YieldOnCost { get; init; }
    public decimal? CurrentYield { get; init; }
}

/// <summary>
/// Dochód pasywny: dywidendy i odsetki (brutto, podatek, netto w PLN po kursie NBP z dnia wypłaty) w miesiącach, latach,
/// według spółek i krajów oraz szacunek na kolejne 12 miesięcy z wypłat na akcję z ostatnich 12 miesięcy; do tego najem nieruchomości
/// (szacunek na 12 miesięcy - najem netto z ostatnich 12 miesięcy).
/// </summary>
public static class IncomeAnalyzer
{
    /// <param name="rentals">Wpisy najmu nieruchomości właściciela (null - bez najmu, np. widok jednego konta albo udostępniony portfel).</param>
    public static IncomeReport Analyze(IReadOnlyList<Transaction> transactions, AccountCatalog accounts, ValuationSource valuation, ISet<Guid> scope,
        DateOnly from, DateOnly to, IReadOnlyList<RentalFlow>? rentals = null)
    {
        var upToEnd = transactions.Where(t => t.TradeDate <= to).ToList();
        var ledger = new FifoEngine(accounts, valuation.Instruments, valuation.Fx, ConversionMode.Valuation).Process(upToEnd);
        var held = QuantitiesAtIncome(upToEnd, accounts, scope);
        var income = ledger.Income.Where(i => scope.Contains(i.BrokerAccountId) && i.GrossPln is not null).ToList();
        var period = income.Where(i => DateOnly.FromDateTime(i.Date) >= from && DateOnly.FromDateTime(i.Date) <= to).ToList();

        var holdings = valuation.Holdings(ledger.OpenLots, to, l => scope.Contains(l.BrokerAccountId));
        var trailing = income.Where(i => DateOnly.FromDateTime(i.Date) > to.AddDays(-365)).ToList();
        var forward = new Dictionary<Guid, (decimal Gross, decimal Net)>();
        foreach (var group in trailing.Where(i => i.Type == TransactionType.Dividend && i.InstrumentId is { } id && holdings.ContainsKey(id)).GroupBy(i => i.InstrumentId!.Value))
        {
            var quantityNow = holdings[group.Key].Quantity;
            decimal gross = 0, net = 0;
            // Dywidenda na akcję raz na wypłatę spółki - każdy rachunek ma własną wypłatę tej samej dywidendy, więc najpierw suma wypłat
            // i akcji ze wszystkich rachunków z tego dnia, potem razy dzisiejsza łączna liczba akcji (nie N razy dla N rachunków).
            foreach (var payout in group.GroupBy(i => DateOnly.FromDateTime(i.Date)))
            {
                var quantity = payout.Sum(p => held.GetValueOrDefault(p.TransactionId));
                if (quantity > 0)
                {
                    gross += payout.Sum(p => p.GrossPln!.Value) / quantity * quantityNow;
                    net += payout.Sum(p => p.NetPln!.Value) / quantity * quantityNow;
                }
            }

            forward[group.Key] = (gross, net);
        }

        string Name(Guid? id) => id is { } i && valuation.Instruments.TryGetValue(i, out var instrument) ? instrument.Symbol : "Odsetki od gotówki";
        string? Country(Guid? id) => id is { } i && valuation.Instruments.TryGetValue(i, out var instrument)
            && Countries.Normalize(instrument.Country ?? (instrument.Isin is { Length: >= 2 } isin ? isin[..2] : null)) is { Length: > 0 } code
                ? Countries.PolishName(code)
                : null;

        var rent = rentals ?? [];
        var rentInPeriod = rent.Where(r => r.Date >= from && r.Date <= to).ToList();
        var rentTrailing = rent.Where(r => r.Date <= to && r.Date > to.AddDays(-365)).ToList();
        static decimal RentSum(IEnumerable<RentalFlow> flows, EstateEntryKind kind) => flows.Where(f => f.Kind == kind).Sum(f => f.AmountPln);
        static decimal RentGross(IReadOnlyCollection<RentalFlow> flows) => RentSum(flows, EstateEntryKind.Income) - RentSum(flows, EstateEntryKind.Cost);
        static decimal RentNet(IReadOnlyCollection<RentalFlow> flows) => RentGross(flows) - RentSum(flows, EstateEntryKind.Tax);

        var sources = period.GroupBy(i => i.InstrumentId)
            .Select(g =>
            {
                var f = g.Key is { } id ? forward.GetValueOrDefault(id) : default;
                var holding = g.Key is { } hid ? holdings.GetValueOrDefault(hid) : null;
                return new IncomeSource(g.Key, Name(g.Key), Country(g.Key), g.Sum(i => i.GrossPln!.Value), g.Sum(i => (i.TaxPln ?? 0) + (i.FeePln ?? 0)), g.Count(),
                    DateOnly.FromDateTime(g.Max(i => i.Date)))
                {
                    ForwardGrossPln = f.Gross,
                    ForwardNetPln = f.Net,
                    YieldOnCost = holding is { CostPln: > 0 } && f.Gross > 0 ? f.Gross / holding.CostPln : null,
                    CurrentYield = holding is not null && holding.ValuePln > 0 && f.Gross > 0 ? f.Gross / holding.ValuePln : null,
                    Held = holding is not null,
                };
            })
            .Concat(rentInPeriod.GroupBy(r => r.EstateId).Select(g =>
            {
                var flows = g.ToList();
                var trailingFlows = rentTrailing.Where(r => r.EstateId == g.Key).ToList();
                return new IncomeSource(null, $"Najem: {flows[0].EstateName}", Countries.PolishName("PL"), RentGross(flows),
                    RentSum(flows, EstateEntryKind.Tax), flows.Count(f => f.Kind == EstateEntryKind.Income), flows.Max(f => f.Date))
                {
                    ForwardGrossPln = RentGross(trailingFlows),
                    ForwardNetPln = RentNet(trailingFlows),
                    Held = trailingFlows.Count > 0,
                };
            }))
            .OrderByDescending(s => s.NetPln)
            .ToList();

        // Każdy miesiąc / rok okresu - także bez wypłat (ciągła oś wykresu).
        List<IncomePeriod> Periods(bool monthly)
        {
            var byKey = period.ToLookup(i => (i.Date.Year, Month: monthly ? i.Date.Month : 0));
            var rentByKey = rentInPeriod.ToLookup(r => (r.Date.Year, Month: monthly ? r.Date.Month : 0));
            var result = new List<IncomePeriod>();
            for (var d = new DateOnly(from.Year, monthly ? from.Month : 1, 1); d <= to; d = monthly ? d.AddMonths(1) : d.AddYears(1))
            {
                var g = byKey[(d.Year, monthly ? d.Month : 0)].ToList();
                var r = rentByKey[(d.Year, monthly ? d.Month : 0)].ToList();
                result.Add(new IncomePeriod(d.Year, monthly ? d.Month : null,
                    g.Where(i => i.Type == TransactionType.Dividend).Sum(i => i.NetPln!.Value),
                    g.Where(i => i.Type == TransactionType.Interest).Sum(i => i.NetPln!.Value),
                    g.Sum(i => (i.TaxPln ?? 0) + (i.FeePln ?? 0)) + RentSum(r, EstateEntryKind.Tax),
                    RentNet(r)));
            }

            return result;
        }

        var heldCost = holdings.Values.Where(h => forward.ContainsKey(h.InstrumentId)).Sum(h => h.CostPln);
        var heldValue = holdings.Values.Where(h => forward.ContainsKey(h.InstrumentId)).Sum(h => h.ValuePln);
        var forwardGross = forward.Values.Sum(f => f.Gross);
        return new IncomeReport
        {
            Monthly = Periods(monthly: true),
            Yearly = Periods(monthly: false),
            Sources = sources,
            Countries = sources.GroupBy(s => s.Country ?? (s.InstrumentId is null ? Name(null) : "Nieustalony")).Select(g => (g.Key, g.Sum(s => s.GrossPln), g.Sum(s => s.NetPln)))
                .OrderByDescending(c => c.Item3).ToList(),
            GrossPln = period.Sum(i => i.GrossPln!.Value) + RentGross(rentInPeriod),
            TaxPln = period.Sum(i => (i.TaxPln ?? 0) + (i.FeePln ?? 0)) + RentSum(rentInPeriod, EstateEntryKind.Tax),
            DividendsNetPln = period.Where(i => i.Type == TransactionType.Dividend).Sum(i => i.NetPln!.Value),
            InterestNetPln = period.Where(i => i.Type == TransactionType.Interest).Sum(i => i.NetPln!.Value),
            RentNetPln = RentNet(rentInPeriod),
            TrailingNetPln = trailing.Sum(i => i.NetPln!.Value) + RentNet(rentTrailing),
            // Stopy dywidendy niżej - z samych dywidend (najem ma własną stopę na stronie nieruchomości).
            ForwardGrossPln = forwardGross + RentGross(rentTrailing),
            ForwardNetPln = forward.Values.Sum(f => f.Net) + RentNet(rentTrailing),
            YieldOnCost = heldCost > 0 && forwardGross > 0 ? forwardGross / heldCost : null,
            CurrentYield = heldValue > 0 && forwardGross > 0 ? forwardGross / heldValue : null,
        };
    }

    /// <summary>
    /// Liczba akcji spółki na rachunkach konta w chwili wypłaty dywidendy (identyfikator operacji → liczba) - w dzisiejszych jednostkach:
    /// split po wypłacie mnoży też liczbę akcji z dnia wypłaty, bo dywidenda na akcję mnożona jest przez dzisiejszą liczbę akcji.
    /// </summary>
    private static Dictionary<Guid, decimal> QuantitiesAtIncome(IReadOnlyList<Transaction> transactions, AccountCatalog accounts, ISet<Guid> scope)
    {
        var quantities = new Dictionary<(Guid Securities, Guid Instrument), decimal>();
        var splitFactors = new Dictionary<(Guid Securities, Guid Instrument), decimal>(); // iloczyn splitów do danej chwili
        var atPayout = new List<(Guid TransactionId, (Guid Securities, Guid Instrument) Key, decimal Quantity, decimal Factor)>();
        bool InScope(Guid? securities) => securities is { } s && accounts.SecuritiesAccounts.TryGetValue(s, out var a) && scope.Contains(a.BrokerAccountId);
        void Add(Guid? securities, Guid? instrument, decimal delta)
        {
            if (InScope(securities) && instrument is { } i)
            {
                var key = (securities!.Value, i);
                quantities[key] = quantities.GetValueOrDefault(key) + delta;
            }
        }

        foreach (var t in FifoEngine.Order(transactions))
        {
            switch (t.Type)
            {
                case TransactionType.Dividend when t.InstrumentId is { } instrument:
                    atPayout.Add((t.Id, default, 0, 1)); // wypłata bez akcji w zakresie też ma wpis (0)
                    foreach (var q in quantities.Where(q => q.Key.Instrument == instrument
                                 && accounts.SecuritiesAccounts.TryGetValue(q.Key.Securities, out var s) && s.BrokerAccountId == t.BrokerAccountId))
                    {
                        atPayout.Add((t.Id, q.Key, q.Value, splitFactors.GetValueOrDefault(q.Key, 1m)));
                    }

                    break;
                case TransactionType.Split when t.InstrumentId is { } instrument && t.SplitRatio is { } ratio && t.SecuritiesAccountId is { } sec:
                    quantities[(sec, instrument)] = quantities.GetValueOrDefault((sec, instrument)) * ratio;
                    splitFactors[(sec, instrument)] = splitFactors.GetValueOrDefault((sec, instrument), 1m) * ratio;
                    break;
                case TransactionType.Conversion when t.RelatedInstrumentId is { } old && t.SecuritiesAccountId is { } sec:
                    // Otrzymane akcje tą samą regułą co w FIFO - zamiana automatyczna z parytetu, nie z liczby z chwili jej dodania.
                    var converted = quantities.GetValueOrDefault((sec, old));
                    quantities[(sec, old)] = 0;
                    Add(sec, t.InstrumentId, FifoEngine.ReceivedShares(t, converted));
                    break;
                case TransactionType.SecurityTransfer:
                    Add(t.SecuritiesAccountId, t.InstrumentId, -t.Quantity);
                    Add(t.CounterSecuritiesAccountId, t.InstrumentId, t.Quantity);
                    break;
                default:
                    if (t.QuantityEffect != 0)
                    {
                        Add(t.SecuritiesAccountId, t.InstrumentId, t.QuantityEffect);
                    }

                    break;
            }
        }

        return atPayout.GroupBy(p => p.TransactionId).ToDictionary(
            g => g.Key,
            g => g.Sum(p => p.Quantity * splitFactors.GetValueOrDefault(p.Key, 1m) / p.Factor));
    }
}
