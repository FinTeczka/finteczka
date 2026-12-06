using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Sposób przeliczania kwot na PLN.</summary>
public enum ConversionMode
{
    /// <summary>Wycena/prezentacja: kurs z dnia transakcji (lub ostatni wcześniejszy).</summary>
    Valuation,
    /// <summary>
    /// Podatek: kurs NBP z ostatniego dnia roboczego przed dniem rozrachunku
    /// (art. 11a ust. 1-2 ustawy o PIT; dzień rozrachunku to dzień uzyskania przychodu - art. 17 ust. 1ab pkt 1).
    /// </summary>
    Tax,
}

public sealed class LedgerResult
{
    public Dictionary<Guid, decimal> CashBalances { get; } = [];
    public List<Lot> OpenLots { get; } = [];
    public List<RealizedLot> Realized { get; } = [];
    /// <summary>Partie zdjęte przez każde zbycie i przeniesienie (także bez rozliczenia).</summary>
    public List<LotConsumption> Consumptions { get; } = [];
    public List<IncomeEntry> Income { get; } = [];
    public List<ExpenseEntry> Expenses { get; } = [];
    /// <summary>Wyniki na instrumentach pochodnych (CFD): kwota dodatnia = zysk, ujemna = strata.</summary>
    public List<ExpenseEntry> Derivatives { get; } = [];
    /// <summary>
    /// Podatki: koszty i swapy pozycji instrumentów pochodnych (CFD), która w przetwarzanych operacjach nie ma jeszcze zamknięcia -
    /// poza <see cref="Derivatives"/>, bo wejdą do rozliczenia dopiero z zamknięciem pozycji (kwoty kursem z własnego dnia, informacyjnie).
    /// </summary>
    public List<ExpenseEntry> PendingDerivatives { get; } = [];
    /// <summary>
    /// Wypłaty gotówki za akcje (<see cref="TransactionType.CashInLieu"/>): przychód ze zbycia papierów bez zdejmowania partii - koszt nabycia
    /// zostaje przy akcjach spółki, z której wynika wypłata. Osobno od <see cref="Income"/>, żeby nie liczyły się do dywidend.
    /// </summary>
    public List<IncomeEntry> CashInLieu { get; } = [];
    public List<LedgerWarning> Warnings { get; } = [];
    /// <summary>
    /// Akcje otrzymane z zamian akcji (identyfikator operacji → liczba z <see cref="FifoEngine.ReceivedShares"/>; zamiana bez akcji spółki
    /// przejmowanej na rachunku - brak wpisu, czyli 0) - dla wyliczeń, które nie śledzą stanów rachunków papierów (wkład walorów w wynik).
    /// </summary>
    public Dictionary<Guid, decimal> ReceivedShares { get; } = [];

    public decimal CashBalance(Guid cashAccountId) => CashBalances.TryGetValue(cashAccountId, out var v) ? v : 0m;

    public decimal QuantityOf(Guid securitiesAccountId, Guid instrumentId) => OpenLots
        .Where(l => l.SecuritiesAccountId == securitiesAccountId && l.InstrumentId == instrumentId)
        .Sum(l => l.Quantity);
}

/// <summary>
/// Księga FIFO: przetwarza transakcje chronologicznie, utrzymuje salda gotówki i kolejki partii
/// na każdym rachunku papierów, rozlicza sprzedaże metodą FIFO (art. 24 ust. 10 ustawy o PIT). Sprzedaż ze wskazaną partią
/// (<see cref="Transaction.LotKey"/>, np. pozycja XTB albo zakup wskazany w formularzu - <see cref="LotKeys"/>) zdejmuje najpierw ją -
/// FIFO stosuje się, gdy nie da się ustalić ceny nabycia zbywanych papierów, a wskazanie u brokera ją ustala.
/// </summary>
public sealed class FifoEngine
{
    private const decimal QuantityTolerance = 0.000000001m;

    private readonly AccountCatalog _accounts;
    private readonly IReadOnlyDictionary<Guid, Instrument> _instruments;
    private readonly IFxRateLookup _fx;
    private readonly ConversionMode _mode;

    public FifoEngine(AccountCatalog accounts, IReadOnlyDictionary<Guid, Instrument> instruments, IFxRateLookup fx,
        ConversionMode mode)
    {
        _accounts = accounts;
        _instruments = instruments;
        _fx = fx;
        _mode = mode;
    }

    /// <summary>Kolejność przetwarzania: data transakcji, potem kolejność wprowadzenia.</summary>
    public static IEnumerable<Transaction> Order(IEnumerable<Transaction> transactions) => transactions
        .OrderBy(t => t.Date)
        // Ten sam moment: split, potem nabycia (także akcje ze spin-offu), dopiero zbycia. Opcje: otwarcie (kupno albo wystawienie) przed
        // zamknięciem - import z samą datą nie zamyka pozycji, której jeszcze nie otworzył.
        .ThenBy(t => t.Type is TransactionType.Split or TransactionType.Conversion ? 0
            : t.PositionEffect == PositionEffect.Open ? 1
            : t.PositionEffect.IsClosing() ? 2
            : t.Type.IsAcquisition() || t.Type == TransactionType.SpinOff ? 1 : 2)
        .ThenBy(t => t.CreatedAtUtc)
        .ThenBy(t => t.Id);

    /// <summary>
    /// Akcje otrzymane z zamiany akcji (<see cref="TransactionType.Conversion"/>) za <paramref name="convertedShares"/> akcji spółki przejmowanej
    /// na rachunku - jedna reguła dla księgi, historii wartości portfela, dochodu pasywnego i wkładu walorów w wynik. Liczba z parytetu
    /// (<see cref="Transaction.SplitRatio"/>), a gdy wpisano mniej (ułamek rozliczony gotówką) - wpisana. Zamiana dodana automatycznie
    /// (<see cref="KnownCorporateActions.IsAutomaticConversion"/>) liczy się zawsze z parytetu: jej liczba to stan z chwili dodania, a później
    /// dopisany zakup spółki przejmowanej by ją zmniejszał.
    /// </summary>
    public static decimal ReceivedShares(Transaction conversion, decimal convertedShares)
    {
        var fromRatio = convertedShares * conversion.SplitRatio.GetValueOrDefault();
        var entered = conversion.Quantity;
        return !KnownCorporateActions.IsAutomaticConversion(conversion.ExternalId) && entered > 0 && entered < fromRatio - QuantityTolerance
            ? entered
            : fromRatio;
    }

    public LedgerResult Process(IEnumerable<Transaction> transactions) => Process(transactions, [], (_, _, _) => { });

    /// <summary>
    /// Jeden przebieg księgi z migawką stanu (salda gotówki i otwarte partie) na koniec każdego z dni <paramref name="snapshotDates"/>
    /// (rosnąco) - zamiast osobnego przeliczenia od początku dla każdego dnia. Migawka widzi operacje z datą transakcji do tego dnia
    /// włącznie (kolejność <see cref="Order"/> idzie po dacie, więc to ten sam stan co przebieg samych tych operacji). Partie z migawki
    /// zmieniają się w dalszym przebiegu - trzeba je wycenić od razu.
    /// </summary>
    public LedgerResult Process(IEnumerable<Transaction> transactions, IReadOnlyList<DateOnly> snapshotDates,
        Action<DateOnly, LedgerResult, IReadOnlyList<Lot>> onSnapshot)
    {
        var result = new LedgerResult();
        var queues = new Dictionary<(Guid Account, Guid Instrument), List<Lot>>();
        // Partie krótkie (wystawione opcje) osobno - kolejki partii długich (zbycia, przeniesienia, splity, wydzielenia) ich nie widzą.
        var shorts = new Dictionary<(Guid Account, Guid Instrument), List<Lot>>();
        var next = 0;
        List<Lot> Open() => queues.Values.SelectMany(q => q).Where(l => l.Quantity > QuantityTolerance)
            .Concat(shorts.Values.SelectMany(q => q).Where(l => l.Quantity < -QuantityTolerance))
            .ToList();
        void SnapshotsBefore(DateOnly? date)
        {
            for (; next < snapshotDates.Count && (date is null || snapshotDates[next] < date); next++)
            {
                onSnapshot(snapshotDates[next], result, Open());
            }
        }

        var ordered = Order(transactions).ToList();
        // Zamknięcia pozycji instrumentów pochodnych (CFD) według rachunku i numeru pozycji, po kolei - w podatkach należą do nich
        // koszty i swapy tej pozycji zapisane osobnymi operacjami.
        var positionCloses = _mode == ConversionMode.Tax
            ? ordered.Where(t => t.Type is TransactionType.DerivativeGain or TransactionType.DerivativeLoss
                                 && t.LotKey is not null && t.PositionEffect == PositionEffect.Close)
                .GroupBy(t => (t.BrokerAccountId, t.LotKey!))
                .ToDictionary(g => g.Key, g => g.ToList())
            : [];

        foreach (var tx in ordered)
        {
            SnapshotsBefore(tx.TradeDate);
            ApplyCash(tx, result);
            switch (tx.Type)
            {
                case TransactionType.Buy when AllowsShort(tx):
                    Cover(tx, queues, shorts, result);
                    break;
                case TransactionType.Buy or TransactionType.DeliveryIn:
                    Acquire(tx, queues);
                    break;
                case TransactionType.Sell or TransactionType.Redemption:
                    Dispose(tx, queues, result, realize: true, shorts);
                    break;
                case TransactionType.DeliveryOut:
                    Dispose(tx, queues, result, realize: false, shorts);
                    break;
                case TransactionType.SecurityTransfer:
                    Transfer(tx, queues, result);
                    break;
                case TransactionType.Split:
                    Split(tx, queues);
                    break;
                case TransactionType.SpinOff:
                    SpinOff(tx, queues, result);
                    break;
                case TransactionType.Conversion:
                    Convert(tx, queues, result);
                    break;
                case TransactionType.Dividend or TransactionType.Interest:
                    result.Income.Add(ToIncome(tx));
                    break;
                case TransactionType.CashInLieu:
                    result.CashInLieu.Add(CashInLieu(tx, queues, result));
                    break;
                case TransactionType.DerivativeGain or TransactionType.DerivativeLoss:
                    // Podatki: koszt albo swap pozycji z numerem (operacja inna niż jej zamknięcie) jest kosztem dopiero przy realizacji
                    // praw z instrumentu (art. 23 ust. 1 pkt 38a ustawy o PIT; tak też PIT-8C) - liczy się w dniu najbliższego zamknięcia
                    // pozycji i jego kursem, jak koszty zapisane razem z wynikiem, niezależnie od podziału plików importu. Pozycja bez
                    // zamknięcia czeka (PendingDerivatives), a koszt zaksięgowany po ostatnim zamknięciu zostaje przy własnym dniu.
                    var anchor = tx;
                    var derivatives = result.Derivatives;
                    if (_mode == ConversionMode.Tax && tx is { LotKey: { } position, PositionEffect: not PositionEffect.Close })
                    {
                        if (positionCloses.TryGetValue((tx.BrokerAccountId, position), out var closes))
                        {
                            anchor = closes.FirstOrDefault(c => c.Date >= tx.Date) ?? tx;
                        }
                        else
                        {
                            derivatives = result.PendingDerivatives;
                        }
                    }

                    var (dRate, _) = Rate(tx.Currency, ConversionDate(anchor));
                    var signed = tx.Type == TransactionType.DerivativeGain ? tx.GrossAmount : -tx.GrossAmount;
                    derivatives.Add(new ExpenseEntry(tx.Id, tx.Type, tx.BrokerAccountId, anchor.Date, tx.Currency, signed,
                        dRate is { } dr ? MoneyMath.Round2(signed * dr) : null));
                    if (tx.Fee > 0)
                    {
                        // Swap i prowizja pozycji - osobny koszt (jak w PIT-8C: przychód = zysk, koszty = straty + koszty pozycji).
                        derivatives.Add(new ExpenseEntry(tx.Id, tx.Type, tx.BrokerAccountId, anchor.Date, tx.Currency, -tx.Fee,
                            dRate is { } fr ? MoneyMath.Round2(-tx.Fee * fr) : null));
                    }
                    break;
                case TransactionType.Fee or TransactionType.Tax or TransactionType.TaxRefund or TransactionType.FeeRefund:
                    var (rate, _) = Rate(tx.Currency, ConversionDate(tx));
                    result.Expenses.Add(new ExpenseEntry(tx.Id, tx.Type, tx.BrokerAccountId, tx.Date, tx.Currency, tx.GrossAmount,
                        rate is { } r ? MoneyMath.Round2(tx.GrossAmount * r) : null));
                    break;
            }
        }

        SnapshotsBefore(null);
        result.OpenLots.AddRange(Open());
        return result;
    }

    /// <summary>Data, z której bierzemy kurs: rozrachunek (podatek) albo data transakcji (wycena).</summary>
    public DateOnly ConversionDate(Transaction tx) => _mode == ConversionMode.Tax ? TaxDate(tx).Date : tx.TradeDate;

    /// <summary>Data podatkowa operacji: rozrachunek z importu, wyznaczony z kalendarza rynku lub data transakcji.</summary>
    public SettlementEstimate TaxDate(Transaction tx)
    {
        // Opcja: przychód i koszt w dniu zamknięcia pozycji (realizacji praw - art. 17 ust. 1b ustawy o PIT), bez dni rozrachunku.
        if (tx.InstrumentId is { } optionId && _instruments.TryGetValue(optionId, out var option) && option.Type == InstrumentType.Option)
        {
            return new SettlementEstimate(tx.TradeDate, "Data operacji (opcja)", false);
        }

        if (tx.SettlementDate is { } sd)
        {
            return new SettlementEstimate(sd, "Data rozrachunku z dokumentu", false);
        }

        // Wypłata gotówki za akcje to rozliczenie ich zbycia - dzień rozrachunku jak przy sprzedaży (tak liczy ją PIT-8C).
        if (tx.Type is TransactionType.Buy or TransactionType.Sell or TransactionType.CashInLieu && tx.InstrumentId is { } iid
            && _instruments.TryGetValue(iid, out var instrument)
            && instrument.Type is InstrumentType.Stock or InstrumentType.Etf or InstrumentType.Fund)
        {
            return SettlementCalendar.Estimate(tx.TradeDate, instrument.Exchange, instrument.Currency);
        }

        return new SettlementEstimate(tx.TradeDate, "Data operacji", false);
    }

    private (decimal? Rate, DateOnly? Date) Rate(string currency, DateOnly date)
    {
        if (Currencies.IsPln(currency))
        {
            return (1m, null);
        }

        var q = _mode == ConversionMode.Tax ? _fx.GetRateBefore(currency, date) : _fx.GetRateOnOrBefore(currency, date);
        return q is { } quote ? (quote.Rate, quote.Date) : (null, null);
    }

    private void ApplyCash(Transaction tx, LedgerResult result)
    {
        if (tx.CashAccountId is { } cash && tx.CashEffect != 0)
        {
            result.CashBalances[cash] = result.CashBalance(cash) + tx.CashEffect;
        }

        if (tx.CounterCashAccountId is { } counter && tx.CounterCashEffect != 0)
        {
            result.CashBalances[counter] = result.CashBalance(counter) + tx.CounterCashEffect;
        }
    }

    /// <summary>
    /// Kolejka według daty pierwotnego nabycia - sortowanie stabilne: partie z tą samą datą (import z samą datą, kilka wykonań tego dnia)
    /// zachowują kolejność nabycia. List.Sort (introsort) jej nie gwarantuje, a od niej zależy koszt kolejnej sprzedaży.
    /// </summary>
    private static void SortByOpenDate(List<Lot> queue)
    {
        var sorted = queue.OrderBy(l => l.OpenDate).ToList();
        queue.Clear();
        queue.AddRange(sorted);
    }

    private static List<Lot> Queue(Dictionary<(Guid, Guid), List<Lot>> queues, Guid account, Guid instrument)
    {
        if (!queues.TryGetValue((account, instrument), out var q))
        {
            q = [];
            queues[(account, instrument)] = q;
        }

        return q;
    }

    private string InstrumentCurrency(Guid instrumentId, string fallback) =>
        _instruments.TryGetValue(instrumentId, out var i) ? i.Currency : fallback;

    /// <param name="part">Część operacji (liczba, kwota, prowizja z podatkiem) - kupno opcji, które najpierw zamknęło pozycję krótką.</param>
    private void Acquire(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues, (decimal Quantity, decimal Gross, decimal Extra)? part = null)
    {
        var instrumentId = tx.InstrumentId!.Value;
        var securities = tx.SecuritiesAccountId!.Value;
        // Kwota (podana albo wyliczona z ceny i kursu) jest w walucie operacji - także przy przyjęciu papierów bez rachunku
        // pieniężnego (np. z Portfolio Performance: kwota w PLN, cena w USD), a nie w walucie instrumentu.
        var costCurrency = tx.Currency;
        var quantity = part?.Quantity ?? tx.Quantity;
        var gross = part?.Gross ?? (tx.Type == TransactionType.DeliveryIn && tx.GrossAmount == 0 ? tx.Quantity * tx.Price * tx.FxRate : tx.GrossAmount);
        var extra = part?.Extra ?? tx.Fee + tx.Tax;
        var conversionDate = ConversionDate(tx);
        var (rate, rateDate) = Rate(costCurrency, conversionDate);
        var priceCurrency = tx.PriceCurrency ?? InstrumentCurrency(instrumentId, tx.Currency);
        // Kurs z transakcji: wartość w walucie rozliczenia / (ilość × cena) - dokładnie ten, którym broker przeliczył zakup.
        var priceRate = priceCurrency == costCurrency ? 1m
            : quantity * tx.Price > 0 && gross > 0 ? gross / (quantity * tx.Price)
            : tx.FxRate > 0 ? tx.FxRate : (decimal?)null;

        Queue(queues, securities, instrumentId).Add(new Lot
        {
            OpenTransactionId = tx.Id,
            InstrumentId = instrumentId,
            BrokerAccountId = tx.BrokerAccountId,
            SecuritiesAccountId = securities,
            OpenDate = tx.Date,
            CostDate = conversionDate,
            LotKey = tx.LotKey,
            OriginalQuantity = quantity,
            Quantity = quantity,
            UnitPrice = tx.Price,
            PriceCurrency = priceCurrency,
            TotalCost = gross + extra,
            CostCurrency = costCurrency,
            PriceRate = priceRate,
            // Wartość i prowizja przeliczane osobno i zaokrąglane do grosza (jak w PIT-38).
            TotalCostPln = rate is { } r ? MoneyMath.Round2(gross * r) + MoneyMath.Round2(extra * r) : null,
            CostRate = rate,
            CostRateDate = rateDate,
        });
    }

    private void Dispose(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues, LedgerResult result, bool realize,
        Dictionary<(Guid, Guid), List<Lot>> shorts)
    {
        var instrumentId = tx.InstrumentId!.Value;
        var securities = tx.SecuritiesAccountId!.Value;
        var queue = Queue(queues, securities, instrumentId);
        var taxDate = TaxDate(tx);
        var (rate, rateDate) = Rate(tx.Currency, ConversionDate(tx));
        var revenuePln = rate is { } r ? MoneyMath.Round2(tx.GrossAmount * r) : (decimal?)null;
        var saleCosts = tx.Fee + tx.Tax;
        var saleCostsPln = rate is { } r2 ? MoneyMath.Round2(saleCosts * r2) : (decimal?)null;

        var total = tx.Quantity;
        var remaining = total;
        decimal allocRevenue = 0, allocRevenuePln = 0, allocSaleCosts = 0, allocSaleCostsPln = 0;

        // Wskazana partia najpierw, reszta (brak jej na rachunku, za mała) - jak zawsze, od najstarszej. „Wskazana” w rozliczeniu tylko wtedy,
        // gdy FIFO wzięłoby inną partię (XTB domyślnie też zamyka najstarszą pozycję i podaje jej numer).
        var specified = tx.LotKey is { } key ? queue.Where(l => l.Quantity > QuantityTolerance && LotKeys.Matches(l, key)).ToList() : [];
        var fifo = new List<Lot>();
        var fifoLeft = total;
        foreach (var lot in queue.Where(l => l.Quantity > QuantityTolerance))
        {
            if (fifoLeft <= QuantityTolerance)
            {
                break;
            }

            fifo.Add(lot);
            fifoLeft -= lot.Quantity;
        }

        RealizedLot Line(decimal qty, Lot? lot, decimal cost, decimal? costPln)
        {
            var doneAfter = total - remaining + qty;
            var share = doneAfter / total;
            var rev = MoneyMath.Round2(tx.GrossAmount * share) - allocRevenue;
            var sc = MoneyMath.Round2(saleCosts * share) - allocSaleCosts;
            decimal? revPln = revenuePln is { } rp ? MoneyMath.Round2(rp * share) - allocRevenuePln : null;
            decimal? scPln = saleCostsPln is { } sp ? MoneyMath.Round2(sp * share) - allocSaleCostsPln : null;
            allocRevenue += rev;
            allocSaleCosts += sc;
            allocRevenuePln += revPln ?? 0;
            allocSaleCostsPln += scPln ?? 0;

            return new RealizedLot
            {
                SaleTransactionId = tx.Id,
                BuyTransactionId = lot?.OpenTransactionId,
                InstrumentId = instrumentId,
                BrokerAccountId = tx.BrokerAccountId,
                SecuritiesAccountId = securities,
                SaleType = tx.Type,
                Quantity = qty,
                BuyDate = lot?.OpenDate,
                BuyCostDate = lot?.CostDate,
                BuyRate = lot?.CostRate,
                BuyRateDate = lot?.CostRateDate,
                BuyUnitPrice = lot?.UnitPrice ?? 0,
                BuyCurrency = lot?.CostCurrency ?? tx.Currency,
                SellDate = tx.Date,
                SellTaxDate = taxDate.Date,
                SellDateSource = taxDate.Description,
                SellRate = rate,
                SellRateDate = rateDate,
                SellUnitPrice = tx.Price,
                SellCurrency = tx.Currency,
                Cost = cost,
                Revenue = rev,
                SaleCosts = sc,
                CostPln = lot is null ? null : costPln,
                RevenuePln = revPln,
                SaleCostsPln = scPln,
                CostMissing = lot is null,
                LotSpecified = lot is not null && specified.Contains(lot) && !fifo.Contains(lot),
            };
        }

        if (tx.LotKey is { } wanted && specified.Sum(l => l.Quantity) < total - QuantityTolerance)
        {
            // Sprzedaż (wykup) i tak rozliczona (FIFO) - ostrzeżenie nie blokuje zapisu innych operacji.
            var symbol = _instruments.TryGetValue(instrumentId, out var ins) ? ins.Symbol : instrumentId.ToString();
            var broker = LotKeys.BrokerName(wanted);
            var (sale, ofSale, inSale) = tx.Type == TransactionType.Redemption ? ("wykup", "wykupu", "w tym wykupie") : ("sprzedaż", "sprzedaży", "w tej sprzedaży");
            result.Warnings.Add(new LedgerWarning(tx.Id, specified.Count > 0
                ? $"{tx.Date:yyyy-MM-dd} {symbol}: wskazana partia ({broker ?? $"zakup z {specified[0].OpenDate:yyyy-MM-dd}"}) ma {specified.Sum(l => l.Quantity):0.########} szt. - " +
                  $"resztę {ofSale} rozliczono od najstarszej (FIFO)."
                : broker is not null
                    ? $"{tx.Date:yyyy-MM-dd} {symbol}: {sale} wskazanej partii ({broker}), której nie ma na rachunku - rozliczono od najstarszej (FIFO). " +
                      "Zakupy zaimportowane przed obsługą wskazanych partii nie mają ich oznaczeń - wczytaj ponownie pliki brokera z okresu zakupu."
                    : $"{tx.Date:yyyy-MM-dd} {symbol}: {sale} wskazanej partii, której nie ma już na rachunku (sprzedana wcześniej, przeniesiona albo usunięto jej zakup) - " +
                      $"rozliczono od najstarszej (FIFO). Wskaż {inSale} inną partię.",
                Advisory: true));
        }

        foreach (var lot in specified.Count == 0 ? queue : specified.Concat(queue.Where(l => !specified.Contains(l))).ToList())
        {
            if (remaining <= QuantityTolerance)
            {
                break;
            }

            if (lot.Quantity <= QuantityTolerance)
            {
                continue;
            }

            var matched = Math.Min(remaining, lot.Quantity);
            var consumedAfter = lot.OriginalQuantity - lot.Quantity + matched;
            var fullyConsumed = lot.Quantity - matched <= QuantityTolerance;
            var cost = fullyConsumed
                ? lot.TotalCost - lot.AllocatedCost
                : MoneyMath.Round2(lot.TotalCost * consumedAfter / lot.OriginalQuantity) - lot.AllocatedCost;
            decimal? costPln = lot.TotalCostPln is { } tcp
                ? fullyConsumed ? tcp - lot.AllocatedCostPln : MoneyMath.Round2(tcp * consumedAfter / lot.OriginalQuantity) - lot.AllocatedCostPln
                : null;

            if (realize)
            {
                result.Realized.Add(Line(matched, lot, cost, costPln));
            }

            result.Consumptions.Add(new LotConsumption(tx.Id, lot.OpenTransactionId, matched));
            lot.AllocatedCost += cost;
            lot.AllocatedCostPln += costPln ?? 0;
            lot.Quantity = fullyConsumed ? 0 : lot.Quantity - matched;
            remaining -= matched;
        }

        queue.RemoveAll(l => l.Quantity <= QuantityTolerance);

        // Opcja: sprzedaż ponad posiadane partie to wystawienie (pozycja krótka), chyba że operacja jest zamknięciem; stan początkowy pozycji
        // krótkiej - wydanie z oznaczeniem otwarcia.
        if (remaining > QuantityTolerance && AllowsShort(tx) && !tx.PositionEffect.IsClosing()
            && (tx.Type == TransactionType.Sell || tx.Type == TransactionType.DeliveryOut && tx.PositionEffect == PositionEffect.Open))
        {
            var gross = tx.Type == TransactionType.DeliveryOut && tx.GrossAmount == 0 ? tx.Quantity * tx.Price * tx.FxRate : tx.GrossAmount;
            var openedShare = remaining / total;
            OpenShort(tx, shorts, remaining,
                realize ? tx.GrossAmount - allocRevenue : MoneyMath.Round2(gross * openedShare),
                realize ? saleCosts - allocSaleCosts : MoneyMath.Round2(saleCosts * openedShare));
            return;
        }

        if (remaining > QuantityTolerance)
        {
            var symbol = _instruments.TryGetValue(instrumentId, out var ins) ? ins.Symbol : instrumentId.ToString();
            result.Warnings.Add(new LedgerWarning(tx.Id,
                $"{tx.Date:yyyy-MM-dd} {symbol}: zbycie {remaining:0.########} szt. bez odpowiadającego nabycia w historii - koszt nieustalony.", remaining));
            if (realize)
            {
                result.Realized.Add(Line(remaining, null, 0m, null));
            }
        }
    }

    private bool AllowsShort(Transaction tx) =>
        tx.InstrumentId is { } id && _instruments.TryGetValue(id, out var instrument) && instrument.Type.AllowsShort();

    private static decimal Portion(decimal total, decimal allocated, decimal doneAfter, decimal all, bool full) =>
        full ? total - allocated : MoneyMath.Round2(total * doneAfter / all) - allocated;

    /// <summary>Otwarcie pozycji krótkiej (wystawienie opcji): premia i koszty otwarcia czekają na zamknięcie (interpretacja KIS z 7.11.2025).</summary>
    private void OpenShort(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> shorts, decimal quantity, decimal premium, decimal openCosts)
    {
        var instrumentId = tx.InstrumentId!.Value;
        var conversionDate = ConversionDate(tx);
        var (rate, rateDate) = Rate(tx.Currency, conversionDate);
        var priceCurrency = tx.PriceCurrency ?? InstrumentCurrency(instrumentId, tx.Currency);
        decimal? premiumPln = rate is { } r ? MoneyMath.Round2(premium * r) : null;
        decimal? openCostsPln = rate is { } r2 ? MoneyMath.Round2(openCosts * r2) : null;
        Queue(shorts, tx.SecuritiesAccountId!.Value, instrumentId).Add(new Lot
        {
            OpenTransactionId = tx.Id,
            InstrumentId = instrumentId,
            BrokerAccountId = tx.BrokerAccountId,
            SecuritiesAccountId = tx.SecuritiesAccountId!.Value,
            OpenDate = tx.Date,
            CostDate = conversionDate,
            LotKey = tx.LotKey,
            IsShort = true,
            OriginalQuantity = -quantity,
            Quantity = -quantity,
            UnitPrice = tx.Price,
            PriceCurrency = priceCurrency,
            CostCurrency = tx.Currency,
            PriceRate = priceCurrency == tx.Currency ? 1m : quantity * tx.Price > 0 && premium > 0 ? premium / (quantity * tx.Price) : null,
            Premium = premium,
            PremiumPln = premiumPln,
            OpenCosts = openCosts,
            OpenCostsPln = openCostsPln,
            TotalCost = openCosts - premium,
            TotalCostPln = premiumPln is { } pp && openCostsPln is { } op ? op - pp : null,
            CostRate = rate,
            CostRateDate = rateDate,
        });
    }

    /// <summary>
    /// Kupno opcji: najpierw zamyka pozycje krótkie od najstarszej (odkup, wygaśnięcie i przydzielenie wystawionej opcji - kupno po cenie
    /// zamknięcia), nadwyżka otwiera partię długą. Rozliczenie według interpretacji Dyrektora KIS z 7.11.2025 (0113-KDIPT2-3.4011.645.2025.3.KKA):
    /// premia z wystawienia jest przychodem dopiero w dniu zamknięcia (art. 17 ust. 1 pkt 10 i ust. 1b ustawy o PIT) - w trybie podatkowym
    /// po kursie NBP sprzed tego dnia (art. 11a ust. 1); koszt to odkup (kurs sprzed zamknięcia) i prowizja od wystawienia (kurs sprzed wystawienia,
    /// art. 11a ust. 2; art. 23 ust. 1 pkt 38a). Kupno zamykające bez wystawienia w historii - ostrzeżenie i rozliczenie niepełne.
    /// </summary>
    private void Cover(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues, Dictionary<(Guid, Guid), List<Lot>> shorts, LedgerResult result)
    {
        var instrumentId = tx.InstrumentId!.Value;
        var queue = Queue(shorts, tx.SecuritiesAccountId!.Value, instrumentId);
        var taxDate = TaxDate(tx);
        var conversionDate = ConversionDate(tx);
        var (rate, rateDate) = Rate(tx.Currency, conversionDate);
        var total = tx.Quantity;
        var remaining = total;
        var extra = tx.Fee + tx.Tax;
        decimal allocGross = 0, allocExtra = 0;

        (decimal Gross, decimal Extra) Take(decimal quantity)
        {
            var doneAfter = total - remaining + quantity;
            var gross = MoneyMath.Round2(tx.GrossAmount * doneAfter / total) - allocGross;
            var fee = MoneyMath.Round2(extra * doneAfter / total) - allocExtra;
            (allocGross, allocExtra) = (allocGross + gross, allocExtra + fee);
            return (gross, fee);
        }

        RealizedLot Line(decimal quantity, Lot? lot, decimal premium, decimal? premiumPln, decimal openCosts, decimal? openCostsPln, decimal buyback, decimal closeCosts) => new()
        {
            SaleTransactionId = tx.Id,
            BuyTransactionId = lot?.OpenTransactionId,
            InstrumentId = instrumentId,
            BrokerAccountId = tx.BrokerAccountId,
            SecuritiesAccountId = tx.SecuritiesAccountId!.Value,
            SaleType = tx.Type,
            Quantity = quantity,
            BuyDate = lot?.OpenDate,
            BuyCostDate = lot?.CostDate,
            BuyRate = lot?.CostRate,
            BuyRateDate = lot?.CostRateDate,
            BuyUnitPrice = tx.Price,
            BuyCurrency = tx.Currency,
            SellDate = tx.Date,
            SellTaxDate = taxDate.Date,
            SellDateSource = taxDate.Description,
            SellRate = rate,
            SellRateDate = rateDate,
            SellUnitPrice = lot?.UnitPrice ?? 0,
            SellCurrency = lot?.CostCurrency ?? tx.Currency,
            Revenue = premium,
            Cost = buyback + openCosts,
            SaleCosts = closeCosts,
            RevenuePln = premiumPln,
            CostPln = lot is null || openCostsPln is null || rate is null ? null : MoneyMath.Round2(buyback * rate.Value) + openCostsPln,
            SaleCostsPln = rate is { } r ? MoneyMath.Round2(closeCosts * r) : null,
            CostMissing = lot is null,
            IsShort = true,
        };

        foreach (var lot in queue)
        {
            if (remaining <= QuantityTolerance)
            {
                break;
            }

            var left = -lot.Quantity;
            if (left <= QuantityTolerance)
            {
                continue;
            }

            var all = -lot.OriginalQuantity;
            var matched = Math.Min(remaining, left);
            var doneAfter = all - left + matched;
            var full = left - matched <= QuantityTolerance;
            var premium = Portion(lot.Premium, lot.AllocatedPremium, doneAfter, all, full);
            var openCosts = Portion(lot.OpenCosts, lot.AllocatedOpenCosts, doneAfter, all, full);
            decimal? premiumAtOpen = lot.PremiumPln is { } pp ? Portion(pp, lot.AllocatedPremiumPln, doneAfter, all, full) : null;
            decimal? openCostsPln = lot.OpenCostsPln is { } op ? Portion(op, lot.AllocatedOpenCostsPln, doneAfter, all, full) : null;
            // Podatek: przychód z premii powstaje w dniu zamknięcia - kurs sprzed tego dnia; wycena - premia po kursie z dnia jej otrzymania.
            var premiumPln = _mode == ConversionMode.Tax
                ? Rate(lot.CostCurrency, conversionDate).Rate is { } closeRate ? MoneyMath.Round2(premium * closeRate) : (decimal?)null
                : premiumAtOpen;
            var (buyback, closeCosts) = Take(matched);
            result.Realized.Add(Line(matched, lot, premium, premiumPln, openCosts, openCostsPln, buyback, closeCosts));

            lot.AllocatedPremium += premium;
            lot.AllocatedOpenCosts += openCosts;
            lot.AllocatedPremiumPln += premiumAtOpen ?? 0;
            lot.AllocatedOpenCostsPln += openCostsPln ?? 0;
            lot.AllocatedCost += openCosts - premium;
            lot.AllocatedCostPln += (openCostsPln ?? 0) - (premiumAtOpen ?? 0);
            lot.Quantity = full ? 0 : lot.Quantity + matched;
            remaining -= matched;
        }

        queue.RemoveAll(l => l.Quantity >= -QuantityTolerance);
        if (remaining <= QuantityTolerance)
        {
            return;
        }

        if (tx.PositionEffect.IsClosing())
        {
            var symbol = _instruments.TryGetValue(instrumentId, out var ins) ? ins.Symbol : instrumentId.ToString();
            result.Warnings.Add(new LedgerWarning(tx.Id,
                $"{tx.Date:yyyy-MM-dd} {symbol}: {tx.PositionEffect.DisplayName()} {remaining:0.########} szt. wystawionej opcji bez jej wystawienia w historii - " +
                "premia nieznana, rozliczenie niepełne. Dodaj wcześniejsze operacje albo stan początkowy pozycji.", remaining));
            var (buyback, closeCosts) = Take(remaining);
            result.Realized.Add(Line(remaining, null, 0m, null, 0m, null, buyback, closeCosts));
            return;
        }

        Acquire(tx, queues, (remaining, tx.GrossAmount - allocGross, extra - allocExtra));
    }

    private void Transfer(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues, LedgerResult result)
    {
        var instrumentId = tx.InstrumentId!.Value;
        var source = Queue(queues, tx.SecuritiesAccountId!.Value, instrumentId);
        var targetAccount = tx.CounterSecuritiesAccountId!.Value;
        var targetBroker = _accounts.BrokerOfSecurities(targetAccount)?.Id ?? tx.CounterBrokerAccountId ?? tx.BrokerAccountId;
        var target = Queue(queues, targetAccount, instrumentId);
        var remaining = tx.Quantity;

        foreach (var lot in source.ToList())
        {
            if (remaining <= QuantityTolerance)
            {
                break;
            }

            result.Consumptions.Add(new LotConsumption(tx.Id, lot.OpenTransactionId, Math.Min(remaining, lot.Quantity)));
            if (lot.Quantity - remaining <= QuantityTolerance)
            {
                // Cała partia przechodzi na rachunek docelowy.
                source.Remove(lot);
                remaining -= lot.Quantity;
                lot.SecuritiesAccountId = targetAccount;
                lot.BrokerAccountId = targetBroker;
                target.Add(lot);
            }
            else
            {
                target.Add(lot.SplitOff(remaining, targetAccount, targetBroker));
                remaining = 0;
            }
        }

        // Zachowanie FIFO na rachunku docelowym: partie według daty pierwotnego nabycia.
        SortByOpenDate(target);

        if (remaining > QuantityTolerance)
        {
            result.Warnings.Add(new LedgerWarning(tx.Id,
                $"{tx.Date:yyyy-MM-dd}: przeniesienie {remaining:0.########} szt. przekracza stan rachunku źródłowego.", remaining));
        }
    }

    private static void Split(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues)
    {
        var ratio = tx.SplitRatio!.Value;
        foreach (var lot in Queue(queues, tx.SecuritiesAccountId!.Value, tx.InstrumentId!.Value))
        {
            // Koszt partii bez zmian - zmienia się tylko liczba jednostek i cena jednostkowa.
            lot.OriginalQuantity *= ratio;
            lot.Quantity *= ratio;
            lot.UnitPrice /= ratio;
        }
    }

    /// <summary>
    /// Wydzielenie: każda partia spółki macierzystej oddaje ten sam udział kosztu nowej partii akcji wydzielonej spółki
    /// (liczba nowych akcji proporcjonalna do partii, data nabycia jak w partii macierzystej). Udział = koszt przeniesiony
    /// w operacji (<see cref="Transaction.GrossAmount"/>) / pozostały koszt partii macierzystych albo - gdy znany jest tylko koszt
    /// nowej akcji z pierwszej partii (<see cref="Transaction.Price"/>, liczba nowych akcji na akcję macierzystą w
    /// <see cref="Transaction.SplitRatio"/>) - wyliczony z tej partii; bez nich cały koszt zostaje w spółce macierzystej.
    /// </summary>
    private void SpinOff(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues, LedgerResult result)
    {
        var securities = tx.SecuritiesAccountId!.Value;
        var parents = Queue(queues, securities, tx.RelatedInstrumentId!.Value).Where(l => l.Quantity > QuantityTolerance).ToList();
        var children = Queue(queues, securities, tx.InstrumentId!.Value);
        var parentQuantity = parents.Sum(l => l.Quantity);
        if (parentQuantity <= QuantityTolerance)
        {
            result.Warnings.Add(new LedgerWarning(tx.Id, $"{tx.Date:yyyy-MM-dd}: wydzielenie bez akcji spółki macierzystej na rachunku - nowe akcje bez kosztu."));
            Acquire(tx, queues);
            return;
        }

        decimal share = 0;
        if (tx.GrossAmount > 0)
        {
            if (parents.All(l => l.CostCurrency == tx.Currency) && parents.Sum(l => l.RemainingCost) is > 0 and var cost)
            {
                share = tx.GrossAmount / cost;
            }
            else if (Rate(tx.Currency, ConversionDate(tx)).Rate is { } rate && parents.Sum(l => l.RemainingCostPln ?? 0) is > 0 and var costPln)
            {
                share = tx.GrossAmount * rate / costPln;
            }

            share = Math.Min(share, 1m);
        }
        else if (tx.Price > 0 && tx.SplitRatio is > 0 and var childPerParent && parents[0] is { Quantity: > 0 } first)
        {
            // Znany koszt nowej akcji z pierwszej partii (np. IB przy sprzedaży ułamka): udział = koszt nowych akcji
            // przypadających na akcję macierzystą / koszt akcji macierzystej w tej partii.
            var firstUnitCost = first.CostCurrency == tx.Currency
                ? first.RemainingCost / first.Quantity
                : first.RemainingCostPln is { } firstPln && Rate(tx.Currency, ConversionDate(tx)).Rate is { } firstRate && firstRate > 0
                    ? firstPln / first.Quantity / firstRate
                    : 0;
            share = firstUnitCost > 0 ? Math.Min(tx.Price * childPerParent / firstUnitCost, 1m) : 0;
        }

        var instrumentCurrency = InstrumentCurrency(tx.InstrumentId!.Value, tx.PriceCurrency ?? tx.Currency);
        foreach (var lot in parents)
        {
            var quantity = tx.Quantity * lot.Quantity / parentQuantity;
            var remaining = lot.RemainingCost;
            var remainingPln = lot.RemainingCostPln;
            var moved = MoneyMath.Round2(remaining * share);
            var movedPln = remainingPln is { } rp ? MoneyMath.Round2(rp * share) : (decimal?)null;
            // Cena jednostkowa (bez prowizji) dzielona tym samym udziałem; nowe akcje - w przeliczeniu na ich liczbę.
            var childUnitPrice = quantity > 0 ? lot.UnitPrice * share * lot.Quantity / quantity : 0;

            // Partia macierzysta z mniejszym kosztem (normalizacja jak przy podziale partii - bez dryfu proporcji).
            lot.OriginalQuantity = lot.Quantity;
            lot.TotalCost = remaining - moved;
            lot.TotalCostPln = remainingPln - movedPln;
            lot.AllocatedCost = 0;
            lot.AllocatedCostPln = 0;
            lot.UnitPrice *= 1 - share;

            children.Add(new Lot
            {
                OpenTransactionId = tx.Id,
                InstrumentId = tx.InstrumentId!.Value,
                BrokerAccountId = lot.BrokerAccountId,
                SecuritiesAccountId = securities,
                OpenDate = lot.OpenDate,
                CostDate = lot.CostDate,
                // Wszystkie nowe partie mają tę samą operację wydzielenia - sprzedaż wskazuje je oznaczeniem partii macierzystej.
                LotKey = LotKeys.Of(lot),
                OriginalQuantity = quantity,
                Quantity = quantity,
                UnitPrice = childUnitPrice,
                PriceCurrency = instrumentCurrency,
                TotalCost = moved,
                CostCurrency = lot.CostCurrency,
                PriceRate = lot.PriceCurrency == instrumentCurrency ? lot.PriceRate : null,
                TotalCostPln = movedPln,
                CostRate = lot.CostRate,
                CostRateDate = lot.CostRateDate,
            });
        }

        SortByOpenDate(children);
    }

    /// <summary>
    /// Zamiana akcji przy połączeniu spółek: każda partia spółki przejmowanej staje się partią spółki przejmującej
    /// (liczba × proporcja, ten sam koszt i data nabycia - zamiana jest neutralna podatkowo).
    /// </summary>
    private void Convert(Transaction tx, Dictionary<(Guid, Guid), List<Lot>> queues, LedgerResult result)
    {
        var securities = tx.SecuritiesAccountId!.Value;
        var ratio = tx.SplitRatio!.Value;
        var old = Queue(queues, securities, tx.RelatedInstrumentId!.Value);
        var target = Queue(queues, securities, tx.InstrumentId!.Value);
        if (old.Sum(l => l.Quantity) <= QuantityTolerance)
        {
            result.Warnings.Add(new LedgerWarning(tx.Id, $"{tx.Date:yyyy-MM-dd}: zamiana akcji bez akcji spółki przejmowanej na rachunku - pominięto."));
            return;
        }

        var instrumentCurrency = InstrumentCurrency(tx.InstrumentId!.Value, tx.PriceCurrency ?? tx.Currency);
        // Otrzymano mniej akcji niż z parytetu (ułamek rozliczony gotówką): wpisana liczba rozdzielona proporcjonalnie na partie - inaczej
        // ułamek zostałby w portfelu na zawsze jako fikcyjna pozycja z kosztem. To informacja, nie błąd - nie blokuje zapisu. Liczba otrzymanych
        // akcji - wspólną regułą (ReceivedShares), także dla zamiany dodanej automatycznie.
        var converted = old.Where(l => l.Quantity > QuantityTolerance).Sum(l => l.Quantity);
        var fromRatio = converted * ratio;
        var received = ReceivedShares(tx, converted);
        result.ReceivedShares[tx.Id] = received;
        var scale = received < fromRatio ? received / fromRatio : 1m;
        if (scale < 1m)
        {
            result.Warnings.Add(new LedgerWarning(tx.Id, $"{tx.Date:yyyy-MM-dd}: zamiana akcji - otrzymano {received:0.########} zamiast " +
                $"{fromRatio:0.########} szt. (ułamek rozliczony gotówką); koszt ułamka pozostaje w otrzymanych akcjach, dopłatę zapisz osobno.",
                Advisory: true));
        }

        foreach (var lot in old.Where(l => l.Quantity > QuantityTolerance))
        {
            var remaining = lot.RemainingCost;
            var quantity = lot.Quantity * ratio * scale;
            target.Add(new Lot
            {
                OpenTransactionId = lot.OpenTransactionId,
                InstrumentId = tx.InstrumentId!.Value,
                BrokerAccountId = lot.BrokerAccountId,
                SecuritiesAccountId = securities,
                OpenDate = lot.OpenDate,
                CostDate = lot.CostDate,
                LotKey = lot.LotKey,
                OriginalQuantity = quantity,
                Quantity = quantity,
                UnitPrice = lot.UnitPrice / (ratio * scale),
                PriceCurrency = instrumentCurrency,
                TotalCost = remaining,
                CostCurrency = lot.CostCurrency,
                PriceRate = lot.PriceCurrency == instrumentCurrency ? lot.PriceRate : null,
                TotalCostPln = lot.RemainingCostPln,
                CostRate = lot.CostRate,
                CostRateDate = lot.CostRateDate,
            });
        }

        old.Clear();
        SortByOpenDate(target);
    }

    /// <summary>
    /// Wypłata gotówki za akcje (<see cref="TransactionType.CashInLieu"/>). Z podaną częścią kosztu (<see cref="Transaction.CostShare"/>) wypłata
    /// przejmuje ją z pozostałego kosztu posiadanych akcji spółki - partii wskazanej przez <see cref="Transaction.LotKey"/> (broker księguje
    /// wypłatę osobno dla każdej pozycji) albo wszystkich partii waloru na koncie - a koszt tych akcji mnoży się przez
    /// <see cref="Transaction.SplitRatio"/> (bez niego: 1 - część kosztu). Daty nabycia partii zostają.
    /// </summary>
    private IncomeEntry CashInLieu(Transaction tx, Dictionary<(Guid Account, Guid Instrument), List<Lot>> queues, LedgerResult result)
    {
        var income = ToIncome(tx) with { TaxDate = _mode == ConversionMode.Tax ? TaxDate(tx).Date : null };
        var share = Math.Clamp(tx.CostShare ?? 0m, 0m, 1m);
        var factor = tx.SplitRatio is > 0 and <= 1 ? tx.SplitRatio.Value : 1m - share;
        if (share == 0 && factor == 1)
        {
            return income;
        }

        var lots = queues.Where(q => q.Key.Instrument == tx.InstrumentId).SelectMany(q => q.Value)
            .Where(l => l.BrokerAccountId == tx.BrokerAccountId && l.Quantity > QuantityTolerance).ToList();
        if (tx.LotKey is { } key)
        {
            lots = lots.Where(l => LotKeys.Matches(l, key)).ToList();
        }

        if (lots.Count == 0)
        {
            var symbol = tx.InstrumentId is { } id && _instruments.TryGetValue(id, out var ins) ? ins.Symbol : "?";
            result.Warnings.Add(new LedgerWarning(tx.Id,
                $"{tx.Date:yyyy-MM-dd} {symbol}: wypłata za akcje bez akcji tej spółki na koncie{(tx.LotKey is null ? "" : " w partii, której dotyczy")} - " +
                "koszt nabycia nie został jej przypisany.", Advisory: true));
            return income;
        }

        decimal costPln = 0, droppedPln = 0;
        var costComplete = true;
        foreach (var lot in lots)
        {
            var remaining = lot.RemainingCost;
            var remainingPln = lot.RemainingCostPln;
            costPln += remainingPln is { } pln ? MoneyMath.Round2(pln * share) : 0;
            droppedPln += remainingPln is { } all && share + factor < 1 ? MoneyMath.Round2(all * (1 - share - factor)) : 0;
            costComplete &= remainingPln is not null || share == 0;
            // Partia z kosztem po wypłacie (normalizacja jak przy wydzieleniu - bez dryfu proporcji przy kolejnych sprzedażach).
            lot.OriginalQuantity = lot.Quantity;
            lot.TotalCost = MoneyMath.Round2(remaining * factor);
            lot.TotalCostPln = remainingPln is { } rp ? MoneyMath.Round2(rp * factor) : null;
            lot.AllocatedCost = 0;
            lot.AllocatedCostPln = 0;
            lot.UnitPrice *= factor;
        }

        return income with { CostPln = costPln, CostComplete = costComplete, CostDroppedPln = droppedPln };
    }

    private IncomeEntry ToIncome(Transaction tx)
    {
        var (rate, rateDate) = Rate(tx.Currency, ConversionDate(tx));
        return new IncomeEntry(tx.Id, tx.Type, tx.BrokerAccountId, tx.InstrumentId, tx.Date, tx.Currency,
            tx.GrossAmount, tx.Tax, tx.Fee, rate, rateDate,
            rate is { } r ? MoneyMath.Round2(tx.GrossAmount * r) : null,
            rate is { } r2 ? MoneyMath.Round2(tx.Tax * r2) : null,
            rate is { } r3 ? MoneyMath.Round2(tx.Fee * r3) : null);
    }
}
