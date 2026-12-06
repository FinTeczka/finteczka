using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Wynik jednego waloru w okresie (PLN) i jego składniki.</summary>
public sealed record AttributionLine(Guid? InstrumentId, string Name)
{
    /// <summary>Zysk w okresie: wartość końcowa - początkowa - zakupy netto + dywidendy - podatki (+ wynik pochodnych).</summary>
    public decimal ProfitPln { get; init; }
    /// <summary>Zmiana ceny (w walucie waloru, przeliczona kursem z końca okresu) - przed podatkiem pobranym przy sprzedaży albo wykupie.</summary>
    public decimal PricePln { get; init; }
    /// <summary>Wpływ zmiany kursu waluty waloru wobec PLN.</summary>
    public decimal FxPln { get; init; }
    /// <summary>Dywidendy i odsetki brutto (po potrąconych opłatach).</summary>
    public decimal IncomePln { get; init; }
    /// <summary>
    /// Podatki pobrane w operacjach waloru w okresie (ujemne): u źródła od dywidend i odsetek, przy wykupie albo sprzedaży (wykup obligacji
    /// skarbowych - od odsetek z całego czasu oszczędzania, choć naliczanych przez lata) i zaksięgowane osobno; zwrot podatku dodatni.
    /// </summary>
    public decimal TaxPln { get; init; }
    public decimal StartValuePln { get; init; }
    public decimal EndValuePln { get; init; }
    /// <summary>Zakupy minus sprzedaże w okresie.</summary>
    public decimal NetPurchasesPln { get; init; }
    public bool Held { get; init; }
    /// <summary>Wkład w stopę zwrotu portfela (punkty procentowe, ułamek: 0.012 = 1,2 pp).</summary>
    public double? Contribution { get; init; }
    /// <summary>Udział w zysku portfela w okresie (ułamek; strata waloru - ujemny).</summary>
    public double? ShareOfProfit { get; init; }
}

public sealed record AttributionReport(IReadOnlyList<AttributionLine> Lines, AttributionLine Other, decimal TotalProfitPln, decimal CapitalBasePln)
{
    /// <summary>Dzień, z którego wyceny liczy się wynik: walory posiadane wcześniej wchodzą do okresu po wartości z tego dnia, nie po cenie zakupu.</summary>
    public DateOnly? ValuedFrom { get; init; }
}

/// <summary>
/// Wkład walorów w wynik portfela w okresie - liczony od wyceny na początku okresu, a nie od ceny zakupu. Zysk waloru to zmiana ceny,
/// efekt kursowy, dywidendy i odsetki brutto oraz podatki pobrane w jego operacjach (osobno - podatek przy wykupie obligacji dotyczy odsetek
/// z wielu lat, a obciąża okres wykupu). Dla waloru w walucie obcej zysk w PLN dzieli się dokładnie na zmianę ceny
/// (w walucie, po kursie końcowym) i efekt kursowy: kapitał początkowy × zmiana kursu + każdy zakup × zmiana kursu od dnia zakupu.
/// Wkład w pp = zysk waloru / kapitał portfela ważony czasem (jak w metodzie Dietza) - wkłady sumują się do stopy portfela.
/// Pozostałość (gotówka i jej kurs, odsetki od gotówki, opłaty rachunku) - osobna pozycja.
/// </summary>
public static class AttributionCalculator
{
    public static AttributionReport Calculate(IReadOnlyList<Transaction> transactions, AccountCatalog accounts, ValuationSource valuation, ISet<Guid> scope,
        IReadOnlyList<DailyValue> history)
    {
        var empty = new AttributionLine(null, "Gotówka, odsetki i opłaty");
        if (history.Count < 2)
        {
            return new AttributionReport([], empty, 0, 0);
        }

        var first = history[0];
        var last = history[^1];
        var startValue = first.Value - first.NetFlow;
        // Punkt otwarcia (dzień przed okresem) - stan na koniec dnia; od początku historii - przed pierwszym dniem.
        var opening = startValue > 0;
        bool InPeriod(Transaction t) => (opening ? t.TradeDate > first.Date : t.TradeDate >= first.Date) && t.TradeDate <= last.Date;
        bool InScope(Lot l) => scope.Contains(l.BrokerAccountId);
        bool ScopeSecurities(Guid? securities) => securities is { } s && accounts.SecuritiesAccounts.TryGetValue(s, out var a) && scope.Contains(a.BrokerAccountId);

        var engine = new FifoEngine(accounts, valuation.Instruments, valuation.Fx, ConversionMode.Valuation);
        var startHoldings = valuation.Holdings(engine.Process(transactions.Where(t => opening ? t.TradeDate <= first.Date : t.TradeDate < first.Date)).OpenLots,
            first.Date, InScope);
        var endLedger = engine.Process(transactions.Where(t => t.TradeDate <= last.Date));
        var endHoldings = valuation.Holdings(endLedger.OpenLots, last.Date, InScope);

        var flows = new Dictionary<Guid, (decimal Pln, decimal Ccy)>();
        var income = new Dictionary<Guid, decimal>();
        // Podatki waloru w złotych (ujemne): od dywidend i odsetek oraz - osobno - pobrane przy sprzedaży i wykupie. Te drugie siedzą już
        // w przepływie sprzedaży (wpływ netto), więc do zysku nie dochodzą drugi raz, a do zmiany ceny wracają (w walucie waloru).
        var taxes = new Dictionary<Guid, decimal>();
        var disposalTaxes = new Dictionary<Guid, (decimal Pln, decimal Ccy)>();
        var derivatives = new Dictionary<Guid, decimal>();
        var fxEnd = new Dictionary<Guid, decimal>();
        decimal EndRate(Guid instrumentId) => fxEnd.TryGetValue(instrumentId, out var r) ? r
            : fxEnd[instrumentId] = valuation.Instruments.TryGetValue(instrumentId, out var i) ? valuation.Rate(i.Currency, last.Date) : 1m;

        // Kwota operacji w złotych i w walucie waloru (operacja w innej walucie - po kursie operacji albo z dnia).
        (decimal Pln, decimal Ccy) Convert(Transaction t, Guid instrumentId, decimal cashAmount)
        {
            var date = t.TradeDate;
            var currency = valuation.Instruments.TryGetValue(instrumentId, out var i) ? i.Currency : t.Currency;
            var pln = cashAmount * valuation.Rate(t.Currency, date);
            var instrumentRate = valuation.Rate(currency, date);
            return (pln, t.Currency == currency ? cashAmount : t.FxRate > 0 ? cashAmount / t.FxRate : instrumentRate > 0 ? pln / instrumentRate : 0);
        }

        void AddFlow(Transaction t, Guid instrumentId, decimal cashAmount)
        {
            var (pln, ccy) = Convert(t, instrumentId, cashAmount);
            var current = flows.GetValueOrDefault(instrumentId);
            flows[instrumentId] = (current.Pln + pln, current.Ccy + ccy);
        }

        void AddTax(Guid instrumentId, decimal pln) => taxes[instrumentId] = taxes.GetValueOrDefault(instrumentId) + pln;

        void AddMarketFlow(Transaction t, Guid instrumentId, decimal sign)
        {
            // Przeniesienie spoza zakresu - po wartości rynkowej z dnia operacji.
            var currency = valuation.Instruments.TryGetValue(instrumentId, out var i) ? i.Currency : t.Currency;
            var price = valuation.UnitValue(new Lot { InstrumentId = instrumentId, UnitPrice = t.Price, OpenDate = t.Date }, t.TradeDate);
            var ccy = sign * t.Quantity * price;
            var rate = valuation.Rate(currency, t.TradeDate);
            var current = flows.GetValueOrDefault(instrumentId);
            flows[instrumentId] = (current.Pln + ccy * rate, current.Ccy + ccy);
        }

        void AddInternalMove(Transaction t, Guid from, Guid to, decimal quantity)
        {
            // Zamiana akcji, połączenie, wydzielenie: wartość przechodzi z waloru na walor - po wartości rynkowej nowych akcji z dnia operacji
            // (inaczej stary walor kończyłby okres stratą całej wartości, a nowy - takim samym zyskiem).
            var price = valuation.UnitValue(new Lot { InstrumentId = to, UnitPrice = t.Price, OpenDate = t.Date }, t.TradeDate);
            var pln = quantity * price * valuation.Rate(valuation.Instruments.TryGetValue(to, out var target) ? target.Currency : t.Currency, t.TradeDate);
            foreach (var (id, signed) in new[] { (to, pln), (from, -pln) })
            {
                var rate = valuation.Rate(valuation.Instruments.TryGetValue(id, out var i) ? i.Currency : t.Currency, t.TradeDate);
                var current = flows.GetValueOrDefault(id);
                flows[id] = (current.Pln + signed, current.Ccy + (rate > 0 ? signed / rate : 0));
            }
        }

        foreach (var t in transactions.Where(InPeriod))
        {
            if (t.InstrumentId is not { } instrumentId)
            {
                continue;
            }

            var inScope = scope.Contains(t.BrokerAccountId);
            switch (t.Type)
            {
                case TransactionType.Buy when inScope:
                    AddFlow(t, instrumentId, t.GrossAmount + t.Fee + t.Tax);
                    break;
                case TransactionType.Sell or TransactionType.Redemption when inScope:
                    AddFlow(t, instrumentId, -(t.GrossAmount - t.Fee - t.Tax));
                    if (t.Tax != 0)
                    {
                        var (taxPln, taxCcy) = Convert(t, instrumentId, t.Tax);
                        var known = disposalTaxes.GetValueOrDefault(instrumentId);
                        disposalTaxes[instrumentId] = (known.Pln + taxPln, known.Ccy + taxCcy);
                    }

                    break;
                // Przeniesienia spoza zakresu - po wartości rynkowej z dnia, jak w historii portfela.
                case TransactionType.DeliveryIn when inScope:
                    AddMarketFlow(t, instrumentId, 1);
                    break;
                case TransactionType.DeliveryOut when inScope:
                    AddMarketFlow(t, instrumentId, -1);
                    break;
                case TransactionType.SecurityTransfer:
                    var from = ScopeSecurities(t.SecuritiesAccountId);
                    var to = ScopeSecurities(t.CounterSecuritiesAccountId);
                    if (from != to)
                    {
                        AddMarketFlow(t, instrumentId, to ? 1 : -1);
                    }

                    break;
                // Zamiana akcji - otrzymane akcje z księgi FIFO (FifoEngine.ReceivedShares: zamiana automatyczna z parytetu, nie z liczby z chwili dodania).
                case TransactionType.Conversion when inScope && t.RelatedInstrumentId is { } acquired:
                    AddInternalMove(t, acquired, instrumentId, endLedger.ReceivedShares.GetValueOrDefault(t.Id));
                    break;
                case TransactionType.SpinOff when inScope && t.RelatedInstrumentId is { } parent:
                    AddInternalMove(t, parent, instrumentId, t.Quantity);
                    break;
                // Wypłata za akcje (wydzielenie rozliczone gotówką, ułamek) - dochód z waloru, jak dywidenda.
                case TransactionType.Dividend or TransactionType.Interest or TransactionType.CashInLieu when inScope:
                    income[instrumentId] = income.GetValueOrDefault(instrumentId) + (t.GrossAmount - t.Fee) * valuation.Rate(t.Currency, t.TradeDate);
                    AddTax(instrumentId, -t.Tax * valuation.Rate(t.Currency, t.TradeDate));
                    break;
                // Podatek od dywidendy zaksięgowany osobno (i jego zwrot).
                case TransactionType.Tax or TransactionType.TaxRefund when inScope:
                    AddTax(instrumentId, t.CashEffect * valuation.Rate(t.Currency, t.TradeDate));
                    break;
                case TransactionType.DerivativeGain or TransactionType.DerivativeLoss when inScope:
                    derivatives[instrumentId] = derivatives.GetValueOrDefault(instrumentId) + t.CashEffect * valuation.Rate(t.Currency, t.TradeDate);
                    break;
            }
        }

        var instruments = startHoldings.Keys.Concat(endHoldings.Keys).Concat(flows.Keys).Concat(income.Keys).Concat(taxes.Keys).Concat(disposalTaxes.Keys).Concat(derivatives.Keys)
            .Distinct();
        var lines = new List<AttributionLine>();
        foreach (var id in instruments)
        {
            var start = startHoldings.GetValueOrDefault(id);
            var end = endHoldings.GetValueOrDefault(id);
            var f = flows.GetValueOrDefault(id);
            var fx1 = end?.FxRate ?? EndRate(id);
            var startPln = start?.ValuePln ?? 0;
            var endPln = end?.ValuePln ?? 0;
            var inc = income.GetValueOrDefault(id);
            var incomeTax = taxes.GetValueOrDefault(id);
            var disposalTax = disposalTaxes.GetValueOrDefault(id);
            var tax = incomeTax - disposalTax.Pln;
            var derivative = derivatives.GetValueOrDefault(id);
            var profit = endPln - startPln - f.Pln + inc + incomeTax + derivative;
            var price = ((end?.ValueInCurrency ?? 0) - (start?.ValueInCurrency ?? 0) - f.Ccy + disposalTax.Ccy) * fx1 + derivative;
            var name = valuation.Instruments.TryGetValue(id, out var instrument) ? instrument.Symbol : "?";
            lines.Add(new AttributionLine(id, name)
            {
                ProfitPln = Common.MoneyMath.Round2(profit),
                PricePln = Common.MoneyMath.Round2(price),
                FxPln = Common.MoneyMath.Round2(profit - inc - tax - price),
                IncomePln = Common.MoneyMath.Round2(inc),
                TaxPln = Common.MoneyMath.Round2(tax),
                StartValuePln = Common.MoneyMath.Round2(startPln),
                EndValuePln = Common.MoneyMath.Round2(endPln),
                NetPurchasesPln = Common.MoneyMath.Round2(f.Pln),
                Held = end is not null,
            });
        }

        // Kapitał ważony czasem (metoda Dietza) - mianownik stopy portfela w okresie.
        var length = Math.Max(1, last.Date.DayNumber - first.Date.DayNumber);
        var capital = startValue + history.Where(h => h.NetFlow != 0).Sum(h => h.NetFlow * (last.Date.DayNumber - h.Date.DayNumber) / length);
        var total = last.Value - startValue - history.Sum(h => h.NetFlow);
        double? Pp(decimal profit) => capital > 0 ? (double)(profit / capital) : null;
        double? Share(decimal profit) => total != 0 ? (double)(profit / Math.Abs(total)) : null;
        var other = empty with { ProfitPln = Common.MoneyMath.Round2(total - lines.Sum(l => l.ProfitPln)) };
        return new AttributionReport(
            lines.Select(l => l with { Contribution = Pp(l.ProfitPln), ShareOfProfit = Share(l.ProfitPln) }).OrderByDescending(l => l.ProfitPln).ToList(),
            other with { Contribution = Pp(other.ProfitPln), ShareOfProfit = Share(other.ProfitPln) },
            Common.MoneyMath.Round2(total),
            Common.MoneyMath.Round2(capital))
        {
            ValuedFrom = opening ? first.Date : null,
        };
    }
}
