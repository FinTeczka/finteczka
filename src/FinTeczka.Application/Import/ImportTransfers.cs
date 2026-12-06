using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Import;

/// <summary>
/// Przeniesienia między własnymi kontami opisane w dwóch wyciągach (np. zmiana konta IB U75 → U15). Każda strona ma
/// identyfikator „{konto}:xfer:{klucz}” z tym samym kluczem po obu stronach (papier lub waluta, dzień, ilość). Połączone
/// strony dają przeniesienie papierów (partie z kosztem i datami nabycia - FIFO do PIT-38) albo przelew własny zamiast
/// wydania i przyjęcia papierów po wartości z dnia przeniesienia oraz wypłaty i wpłaty.
/// </summary>
public static class ImportTransfers
{
    private const string Marker = ":xfer:";

    public static string LegId(string account, string key) => account + Marker + key;

    /// <summary>Konto i klucz strony przeniesienia; null dla innych operacji (i już połączonych par).</summary>
    public static (string Account, string Key)? ParseLeg(string? externalId)
    {
        if (externalId is null || externalId.Contains("||", StringComparison.Ordinal))
        {
            return null;
        }

        var i = externalId.IndexOf(Marker, StringComparison.Ordinal);
        return i <= 0 ? null : (externalId[..i], externalId[(i + Marker.Length)..]);
    }

    public static bool IsOutgoing(TransactionType type) => type is TransactionType.DeliveryOut or TransactionType.Withdrawal;

    public static bool IsIncoming(TransactionType type) => type is TransactionType.DeliveryIn or TransactionType.Deposit;

    /// <summary>Wydanie papierów ↔ przyjęcie papierów, wypłata ↔ wpłata.</summary>
    public static bool AreCounterparts(TransactionType outgoing, TransactionType incoming) =>
        (outgoing, incoming) is (TransactionType.DeliveryOut, TransactionType.DeliveryIn) or (TransactionType.Withdrawal, TransactionType.Deposit);

    /// <summary>Krótka nazwa konta z prefiksu identyfikatora („ibkr:U75” → „U75”).</summary>
    public static string AccountLabel(string account) => account[(account.LastIndexOf(':') + 1)..];

    /// <summary>Łączy strony przeniesień w obrębie wczytanych plików (np. wyciągi obu kont IB w jednym imporcie).</summary>
    public static void Pair(ImportParseResult result)
    {
        var legs = result.Transactions
            .Select(t => (Tx: t, Leg: ParseLeg(t.ExternalId)))
            .Where(x => x.Leg is not null && (IsOutgoing(x.Tx.Type) || IsIncoming(x.Tx.Type)))
            .Select(x => (x.Tx, Leg: x.Leg!.Value))
            .ToList();
        var used = new HashSet<ImportedTransaction>(ReferenceEqualityComparer.Instance);
        var pairs = new List<(ImportedTransaction Out, ImportedTransaction In, string From, string To)>();
        foreach (var (outgoing, from) in legs.Where(x => IsOutgoing(x.Tx.Type)))
        {
            var match = legs.FirstOrDefault(x => !used.Contains(x.Tx) && AreCounterparts(outgoing.Type, x.Tx.Type)
                                                 && x.Leg.Key == from.Key && x.Leg.Account != from.Account);
            if (match.Tx is null)
            {
                continue;
            }

            used.Add(match.Tx);
            pairs.Add((outgoing, match.Tx, from.Account, match.Leg.Account));
        }

        foreach (var (outgoing, incoming, from, to) in pairs)
        {
            var others = result.Transactions.Where(t => !ReferenceEquals(t, outgoing) && !ReferenceEquals(t, incoming) && t.InstrumentKey == outgoing.InstrumentKey)
                .ToList();
            var (time, ambiguous) = TransferTime(outgoing.Date, others.Where(t => t.SecuritiesKey == outgoing.SecuritiesKey).Select(t => t.Date),
                others.Where(t => t.SecuritiesKey == incoming.SecuritiesKey).Select(t => t.Date));
            if (outgoing.Type == TransactionType.DeliveryOut && ambiguous)
            {
                result.Warnings.Add(AmbiguousTimeWarning(outgoing.InstrumentKey, outgoing.Date));
            }

            result.Transactions.Remove(outgoing);
            result.Transactions.Remove(incoming);
            result.Transactions.Add(outgoing.Type == TransactionType.DeliveryOut
                ? outgoing with
                {
                    ExternalId = ImportedTransaction.CombineIds(outgoing.ExternalId, incoming.ExternalId),
                    Type = TransactionType.SecurityTransfer,
                    Date = time,
                    CounterSecuritiesKey = incoming.SecuritiesKey,
                    Note = SecuritiesNote(from, to),
                }
                : outgoing with
                {
                    ExternalId = ImportedTransaction.CombineIds(outgoing.ExternalId, incoming.ExternalId),
                    Type = TransactionType.CashTransfer,
                    CounterCashKey = incoming.CashKey,
                    CounterAmount = incoming.GrossAmount,
                    CounterCurrency = incoming.Currency,
                    Note = CashNote(from, to),
                });
        }

        foreach (var group in pairs.GroupBy(p => (p.From, p.To)))
        {
            result.Warnings.Add($"Przeniesienie między kontami {AccountLabel(group.Key.From)} → {AccountLabel(group.Key.To)}: " +
                                $"{group.Count(p => p.Out.Type == TransactionType.DeliveryOut)} pozycji papierów (z kosztem i datami nabycia " +
                                $"z konta {AccountLabel(group.Key.From)}) i {group.Count(p => p.Out.Type == TransactionType.Withdrawal)} przelewów gotówki.");
        }
    }

    /// <summary>
    /// Godzina połączonego przeniesienia papierów: po operacjach na tym papierze na rachunku źródłowym i przed operacjami na docelowym
    /// z tego samego dnia - FIFO porządkuje operacje po czasie (strony miały 23:59 i 00:00). Gdy się przeplatają - południe i <c>Ambiguous</c>.
    /// </summary>
    public static (DateTime Time, bool Ambiguous) TransferTime(DateTime date, IEnumerable<DateTime> source, IEnumerable<DateTime> target)
    {
        var day = date.Date;
        var fromSource = source.Where(d => d.Date == day).ToList();
        var toTarget = target.Where(d => d.Date == day).ToList();
        var earliest = fromSource.Count == 0 ? day : fromSource.Max().AddSeconds(1);
        var latest = toTarget.Count == 0 ? day.AddDays(1).AddSeconds(-1) : toTarget.Min().AddSeconds(-1);
        return earliest <= latest ? (earliest, false) : (day.AddHours(12), true);
    }

    public static string AmbiguousTimeWarning(string? instrument, DateTime date) =>
        $"Przeniesienie {instrument} z {date:yyyy-MM-dd}: operacje na tym papierze na obu kontach tego dnia przeplatają się - przyjęto godz. 12:00, " +
        "sprawdź kolejność sprzedaży i koszt FIFO.";

    /// <summary>
    /// Łączy stronę z bieżącego importu ze stroną zapisaną wcześniej: wydanie / wypłata staje się przeniesieniem
    /// papierów / przelewem na rachunek strony przyjmującej (także ten sam rachunek - gdy oba konta są jednym kontem w FinTeczka).
    /// Godzinę przeniesienia papierów ustala potem <see cref="TransferTime"/> z operacji obu rachunków.
    /// </summary>
    public static void Join(Transaction outgoing, Transaction incoming)
    {
        var from = ParseLeg(outgoing.ExternalId)?.Account ?? string.Empty;
        var to = ParseLeg(incoming.ExternalId)?.Account ?? string.Empty;
        outgoing.ExternalId = ImportedTransaction.CombineIds(outgoing.ExternalId, incoming.ExternalId);
        outgoing.CounterBrokerAccountId = incoming.BrokerAccountId != outgoing.BrokerAccountId ? incoming.BrokerAccountId : null;
        if (outgoing.Type == TransactionType.DeliveryOut)
        {
            outgoing.Type = TransactionType.SecurityTransfer;
            outgoing.Date = outgoing.Date.Date.AddHours(12);
            outgoing.CounterSecuritiesAccountId = incoming.SecuritiesAccountId;
            outgoing.Note = SecuritiesNote(from, to);
        }
        else
        {
            outgoing.Type = TransactionType.CashTransfer;
            outgoing.CounterCashAccountId = incoming.CashAccountId;
            outgoing.CounterAmount = incoming.GrossAmount;
            outgoing.CounterCurrency = incoming.Currency;
            outgoing.Note = CashNote(from, to);
        }
    }

    private static string SecuritiesNote(string from, string to) =>
        $"Przeniesienie papierów z konta {AccountLabel(from)} na {AccountLabel(to)} (partie z kosztem i datami nabycia)";

    private static string CashNote(string from, string to) => $"Przelew między kontami {AccountLabel(from)} → {AccountLabel(to)}";
}
