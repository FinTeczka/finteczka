using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <summary>
/// Partie poza portfelem (Opis.txt pkt 37, <see cref="Transaction.OutsidePortfolio"/>) - np. obligacje kupione dla dzieci: widoczne w portfelu
/// z etykietą, ale bez udziału w statystykach, bo to nie pieniądze właściciela. Zamiast pomijać je w każdym kalkulatorze (wartość, wynik,
/// alokacja, TWR/XIRR, dochód), operacje tych partii zamieniamy na przepływy zewnętrzne o tym samym wpływie na gotówkę
/// (szacunek podatku liczy je jak PIT-38 - zbycie obligacji z rachunku rozlicza jego właściciel; pomija tylko podatek od wykupu obligacji skarbowych):
/// <list type="bullet">
/// <item>zakup - wypłata kosztu: pieniądze wyszły z portfela właściciela (import PKO zapisuje zakup jako wpłatę i kupno, więc razem netto zero);</item>
/// <item>wykup i sprzedaż - wpłata przychodu tych partii (wypłata pieniędzy na konto dziecka znów netto zero);</item>
/// <item>odsetki (kupony) - wpłata części przypadającej na te partie;</item>
/// <item>przyjęcie, wydanie i przeniesienie ich papierów - pominięte (bez gotówki).</item>
/// </list>
/// Salda gotówki zostają bez zmian, a kalkulatory liczą bez tych partii - bez żadnych zmian w nich samych.
/// </summary>
public static class OutsidePortfolioLots
{
    private const decimal QuantityTolerance = 0.000000001m;

    /// <summary>Operacje nabycia partii poza portfelem - według identyfikatora operacji (= partii, <see cref="Lot.OpenTransactionId"/>).</summary>
    public static Dictionary<Guid, Transaction> Acquisitions(IEnumerable<Transaction> transactions) =>
        transactions.Where(t => t.OutsidePortfolio && t.Type.IsAcquisition() && t.InstrumentId is not null).ToDictionary(t => t.Id);

    /// <summary>Operacje bez partii poza portfelem; gdy żadnej nie ma - te same operacje, bez przebiegu księgi.</summary>
    /// <param name="engine">Księga do ustalenia, które partie zdjęło każde zbycie (przebieg na pełnej historii).</param>
    public static IReadOnlyList<Transaction> Apply(IReadOnlyList<Transaction> transactions, FifoEngine engine) =>
        transactions.Any(t => t.OutsidePortfolio) ? Apply(transactions, engine.Process(transactions)) : transactions;

    /// <param name="full">Księga z pełnej historii - razem z partiami poza portfelem (<see cref="LedgerResult.Consumptions"/>).</param>
    public static IReadOnlyList<Transaction> Apply(IReadOnlyList<Transaction> transactions, LedgerResult full)
    {
        var outside = Acquisitions(transactions);
        if (outside.Count == 0)
        {
            return transactions;
        }

        var consumed = full.Consumptions.Where(c => outside.ContainsKey(c.OpenTransactionId))
            .GroupBy(c => c.TransactionId)
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Quantity));
        var coupons = new CouponShares(transactions, full, outside);
        var outsideKeys = outside.Values.SelectMany(a => new[] { LotKeys.ForAcquisition(a.Id), a.LotKey }).OfType<string>().ToHashSet(StringComparer.Ordinal);

        var result = new List<Transaction>(transactions.Count);
        foreach (var t in transactions)
        {
            if (outside.ContainsKey(t.Id))
            {
                // Przyjęcie papierów (bez gotówki) - partia po prostu nie wchodzi do portfela.
                if (t.Type == TransactionType.Buy)
                {
                    result.Add(Flow(t, t.CashEffect, t.Id));
                }

                continue;
            }

            if ((t.Type.IsDisposal() || t.Type == TransactionType.SecurityTransfer) && t.Quantity > 0 && consumed.TryGetValue(t.Id, out var quantity))
            {
                SplitDisposal(t, Math.Min(quantity, t.Quantity), outsideKeys, result);
            }
            else if (t.Type == TransactionType.Interest && coupons.OutsideShare(t) is > 0 and var share)
            {
                SplitIncome(t, share, result);
            }
            else
            {
                result.Add(t);
            }
        }

        return result;
    }

    /// <summary>
    /// Zbycie zdejmujące też partie poza portfelem: ich część to wpłata przychodu (wykup, sprzedaż) albo nic (wydanie, przeniesienie papierów),
    /// a reszta - zbycie partii w portfelu (bez wskazania partii poza portfelem, której w portfelu już nie ma).
    /// </summary>
    private static void SplitDisposal(Transaction t, decimal outsideQuantity, IReadOnlySet<string> outsideKeys, List<Transaction> result)
    {
        var rest = t.Quantity - outsideQuantity;
        var whole = rest <= QuantityTolerance;
        var (gross, fee, tax) = Part(t, outsideQuantity / t.Quantity);
        if (t.Type is TransactionType.Sell or TransactionType.Redemption)
        {
            result.Add(Flow(t, whole ? t.CashEffect : gross - fee - tax, whole ? t.Id : PartId(t.Id)));
        }

        if (whole)
        {
            return;
        }

        var remainder = t.CopyForCalculation();
        remainder.Quantity = rest;
        remainder.GrossAmount = t.GrossAmount - gross;
        remainder.Fee = t.Fee - fee;
        remainder.Tax = t.Tax - tax;
        if (remainder.LotKey is { } key && outsideKeys.Contains(key))
        {
            remainder.LotKey = null;
        }

        result.Add(remainder);
    }

    /// <summary>Odsetki w części należne partiom poza portfelem: ta część - wpłata, reszta - odsetki właściciela.</summary>
    private static void SplitIncome(Transaction t, decimal share, List<Transaction> result)
    {
        if (share >= 1m - QuantityTolerance)
        {
            result.Add(Flow(t, t.CashEffect, t.Id));
            return;
        }

        var (gross, fee, tax) = Part(t, share);
        result.Add(Flow(t, gross - fee - tax, PartId(t.Id)));
        var remainder = t.CopyForCalculation();
        remainder.GrossAmount = t.GrossAmount - gross;
        remainder.Fee = t.Fee - fee;
        remainder.Tax = t.Tax - tax;
        result.Add(remainder);
    }

    private static (decimal Gross, decimal Fee, decimal Tax) Part(Transaction t, decimal share) =>
        (MoneyMath.Round2(t.GrossAmount * share), MoneyMath.Round2(t.Fee * share), MoneyMath.Round2(t.Tax * share));

    /// <summary>Wpłata (kwota dodatnia) albo wypłata (ujemna) na rachunek pieniężny operacji - przepływ zewnętrzny o tym samym wpływie na gotówkę.</summary>
    private static Transaction Flow(Transaction source, decimal cashEffect, Guid id)
    {
        var flow = source.CopyForCalculation();
        flow.Id = id;
        flow.Type = cashEffect >= 0 ? TransactionType.Deposit : TransactionType.Withdrawal;
        flow.GrossAmount = Math.Abs(cashEffect);
        (flow.Fee, flow.Tax, flow.Quantity, flow.Price) = (0m, 0m, 0m, 0m);
        (flow.InstrumentId, flow.SecuritiesAccountId, flow.RelatedInstrumentId, flow.SplitRatio, flow.LotKey) = (null, null, null, null, null);
        (flow.CounterBrokerAccountId, flow.CounterCashAccountId, flow.CounterSecuritiesAccountId, flow.CounterAmount, flow.CounterCurrency) =
            (null, null, null, null, null);
        (flow.OutsidePortfolio, flow.HolderLabel) = (false, null);
        return flow;
    }

    /// <summary>Stały identyfikator części operacji przypadającej na partie poza portfelem - inny niż identyfikator samej operacji (jej reszty).</summary>
    private static Guid PartId(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        bytes[15] ^= 0x5A;
        return new Guid(bytes);
    }

    /// <summary>
    /// Część odsetek (kuponu) przypadająca na partie poza portfelem. Kupon obligacji skarbowych przypada w rocznicę zakupu partii (COI - co roku,
    /// ROR i DOR - co miesiąc), a księguje się go zbiorczo dla konta, serii i dnia. Liczą się więc partie tej serii na tym koncie kupione przed
    /// dniem kuponu i jeszcze niezbyte - te z rocznicą zakupu w ten dzień, a bez takich (np. kupon zaksięgowany z opóźnieniem, obligacje rynkowe) -
    /// wszystkie. Udział według liczby sztuk.
    /// </summary>
    private sealed class CouponShares
    {
        private readonly ILookup<(Guid Account, Guid Instrument), Transaction> _acquisitions;
        private readonly Dictionary<Guid, List<(DateOnly Date, decimal Quantity)>> _consumed;
        private readonly IReadOnlyDictionary<Guid, Transaction> _outside;
        private readonly HashSet<Guid> _instruments;

        public CouponShares(IReadOnlyList<Transaction> transactions, LedgerResult full, IReadOnlyDictionary<Guid, Transaction> outside)
        {
            _outside = outside;
            _instruments = outside.Values.Select(a => a.InstrumentId!.Value).ToHashSet();
            _acquisitions = transactions.Where(t => t.Type.IsAcquisition() && t.InstrumentId is { } id && _instruments.Contains(id))
                .ToLookup(t => (t.BrokerAccountId, t.InstrumentId!.Value));
            var dates = transactions.ToDictionary(t => t.Id, t => t.TradeDate);
            _consumed = full.Consumptions.Where(c => dates.ContainsKey(c.TransactionId))
                .GroupBy(c => c.OpenTransactionId)
                .ToDictionary(g => g.Key, g => g.Select(c => (dates[c.TransactionId], c.Quantity)).ToList());
        }

        public decimal OutsideShare(Transaction interest)
        {
            if (interest.InstrumentId is not { } instrumentId || !_instruments.Contains(instrumentId))
            {
                return 0m;
            }

            var day = interest.TradeDate;
            var open = _acquisitions[(interest.BrokerAccountId, instrumentId)]
                .Where(a => a.TradeDate < day)
                .Select(a => (Lot: a, Quantity: a.Quantity - Consumed(a.Id, day)))
                .Where(x => x.Quantity > QuantityTolerance)
                .ToList();
            var due = open.Where(x => IsCouponDay(x.Lot.TradeDate, day)).ToList();
            var contributing = due.Count > 0 ? due : open;
            var total = contributing.Sum(x => x.Quantity);
            return total <= 0 ? 0m : contributing.Where(x => _outside.ContainsKey(x.Lot.Id)).Sum(x => x.Quantity) / total;
        }

        private decimal Consumed(Guid lotId, DateOnly before) =>
            _consumed.TryGetValue(lotId, out var list) ? list.Where(c => c.Date < before).Sum(c => c.Quantity) : 0m;

        /// <summary>Dzień kuponu partii: ten sam dzień miesiąca co zakup (w krótszym miesiącu - jego ostatni dzień).</summary>
        private static bool IsCouponDay(DateOnly purchase, DateOnly day) =>
            purchase.Day == day.Day || purchase.Day > day.Day && day.Day == DateTime.DaysInMonth(day.Year, day.Month);
    }
}
