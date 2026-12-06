using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Import;

/// <summary>
/// Stan początkowy przy kilku wyciągach jednego konta: tylko z najwcześniejszego - stany kolejnych wynikają z operacji
/// z wcześniejszych plików. Po luce (brak wyciągu za część okresu) - operacje uzgadniające saldo i pozycje do stanu
/// z raportu po luce, z ostrzeżeniem, bo operacji z brakującego okresu (i kosztów papierów kupionych w nim) nie znamy.
/// </summary>
internal static class OpeningBalances
{
    private const decimal QuantityTolerance = 0.000001m;

    public static List<ImportedTransaction> Select(IReadOnlyList<ImportParseResult> parts, IReadOnlyList<ImportedTransaction> regular, List<string> warnings)
    {
        var kept = new List<ImportedTransaction>();
        var coveredTo = new Dictionary<string, DateOnly?>(StringComparer.Ordinal);
        // Rachunki konta ze wszystkich wyciągów - np. rachunek EUR z wcześniejszych lat, którego nie ma w późniejszym raporcie.
        var accountKeys = parts.SelectMany(p => p.Accounts).GroupBy(a => a.Key)
            .ToDictionary(g => g.Key, g => g.SelectMany(Keys).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        // Opcje bez uzgadniania: wystawiona to wydanie z otwarciem, a przyjęcie albo wydanie uzgadniające nie zamknęłoby jej, tylko dodało partię.
        var options = parts.SelectMany(p => p.Instruments).Where(i => i.Option is not null).Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var part in parts.OrderBy(p => p.PeriodFrom ?? DateOnly.MaxValue))
        {
            foreach (var account in part.Accounts)
            {
                var keys = accountKeys[account.Key];
                var openings = part.Transactions.Where(t => t.IsOpeningBalance && Belongs(t, keys)).ToList();
                if (!coveredTo.TryGetValue(account.Key, out var lastTo))
                {
                    kept.AddRange(openings);
                }
                else if (lastTo is { } last && part.PeriodFrom is { } from && from > last.AddDays(1))
                {
                    var start = from.ToDateTime(TimeOnly.MinValue);
                    var history = regular.Concat(kept).Where(t => Belongs(t, keys) && t.Date < start).OrderBy(t => t.Date).ToList();
                    var skipped = new List<string>();
                    var adjustments = Reconcile(openings, history, start, $"{last.AddDays(1):dd.MM.yyyy}–{from.AddDays(-1):dd.MM.yyyy}", options, skipped);
                    kept.AddRange(adjustments);
                    if (skipped.Count > 0)
                    {
                        warnings.Add($"Konto {account.AccountNumber ?? account.Name}: opcje z różnym stanem przed i po luce między wyciągami ({string.Join(", ", skipped)}) " +
                                     "nie są uzgadniane - zaimportuj brakujący wyciąg albo dopisz ich operacje ręcznie.");
                    }

                    warnings.Add($"Konto {account.AccountNumber ?? account.Name}: brak wyciągu za okres {last.AddDays(1):dd.MM.yyyy}–{from.AddDays(-1):dd.MM.yyyy}. " +
                                 (adjustments.Count == 0
                                     ? "Stan na początek kolejnego wyciągu i tak się zgadza."
                                     : $"Dodano {adjustments.Count} operacji uzgadniających saldo i pozycje do stanu z raportu (jako stan początkowy) - operacji z tego okresu " +
                                       "i kosztów nabycia papierów kupionych w nim nie znamy. Zaimportuj brakujący wyciąg, a uzgodnienia nie będą potrzebne."));
                }

                coveredTo[account.Key] = lastTo is { } previous && part.PeriodTo is { } to ? (to > previous ? to : previous) : part.PeriodTo ?? lastTo;
            }
        }

        return kept;
    }

    private static IEnumerable<string> Keys(ImportedBrokerAccount account) =>
        account.CashAccounts.Select(c => c.Key).Concat(account.SecuritiesAccounts.Select(s => s.Key));

    /// <summary>Operacja dotyczy konta - także jako strona docelowa przelewu, wymiany walut lub przeniesienia papierów.</summary>
    private static bool Belongs(ImportedTransaction t, HashSet<string> keys) =>
        new[] { t.CashKey, t.CounterCashKey, t.SecuritiesKey, t.CounterSecuritiesKey }.Any(k => k is not null && keys.Contains(k));

    /// <summary>Różnica między stanem z raportu po luce (jego stan początkowy) a stanem wynikającym z wcześniejszych operacji.</summary>
    /// <param name="options">Klucze opcji - ich pozycji nie uzgadnia się (trafiają do <paramref name="skippedOptions"/>, gdy stan się różni).</param>
    private static List<ImportedTransaction> Reconcile(List<ImportedTransaction> openings, List<ImportedTransaction> history, DateTime start, string gap,
        IReadOnlySet<string> options, List<string> skippedOptions)
    {
        // Stan z wcześniejszych operacji: gotówka na rachunkach, liczba i koszt papierów.
        var cash = new Dictionary<string, (decimal Balance, string Currency)>(StringComparer.Ordinal);
        var positions = new Dictionary<(string Sec, string Instrument), (decimal Quantity, decimal Cost, string Currency)>();
        void AddCash(string? key, decimal amount, string currency)
        {
            if (key is not null)
            {
                cash[key] = (cash.GetValueOrDefault(key).Balance + amount, currency);
            }
        }

        void AddPosition(string? sec, string? instrument, decimal quantity, decimal cost, string currency)
        {
            if (sec is null || instrument is null)
            {
                return;
            }

            var current = positions.GetValueOrDefault((sec, instrument));
            // Zbycie zmniejsza koszt proporcjonalnie (średnia - wystarczy do wyceny uzgodnienia).
            var newCost = quantity >= 0 ? current.Cost + cost : current.Quantity <= 0 ? 0 : current.Cost * (current.Quantity + quantity) / current.Quantity;
            positions[(sec, instrument)] = (current.Quantity + quantity, newCost, currency);
        }

        foreach (var t in history)
        {
            var effects = new Transaction { Type = t.Type, GrossAmount = t.GrossAmount, Fee = t.Fee, Tax = t.Tax, Quantity = t.Quantity, CounterAmount = t.CounterAmount };
            AddCash(t.CashKey, effects.CashEffect, t.Currency);
            AddCash(t.CounterCashKey, effects.CounterCashEffect, t.CounterCurrency ?? t.Currency);
            var priceCurrency = t.PriceCurrency ?? t.Currency;
            switch (t.Type)
            {
                case TransactionType.Split when t.SecuritiesKey is { } sec && t.InstrumentKey is { } instrument && t.SplitRatio is { } ratio
                                                && positions.TryGetValue((sec, instrument), out var held):
                    positions[(sec, instrument)] = held with { Quantity = held.Quantity * ratio };
                    break;
                case TransactionType.SecurityTransfer:
                    var moved = positions.GetValueOrDefault((t.SecuritiesKey ?? string.Empty, t.InstrumentKey ?? string.Empty));
                    var movedCost = moved.Quantity <= 0 ? 0 : moved.Cost * t.Quantity / moved.Quantity;
                    AddPosition(t.SecuritiesKey, t.InstrumentKey, -t.Quantity, 0, priceCurrency);
                    AddPosition(t.CounterSecuritiesKey, t.InstrumentKey, t.Quantity, movedCost, priceCurrency);
                    break;
                case TransactionType.Buy:
                    AddPosition(t.SecuritiesKey, t.InstrumentKey, t.Quantity, t.GrossAmount + t.Fee, priceCurrency);
                    break;
                case TransactionType.DeliveryIn:
                    AddPosition(t.SecuritiesKey, t.InstrumentKey, t.Quantity, t.GrossAmount > 0 ? t.GrossAmount : t.Quantity * t.Price, priceCurrency);
                    break;
                case TransactionType.SpinOff when t.SecuritiesKey is { } spinSec && t.RelatedInstrumentKey is { } parent:
                    // Koszt przechodzi ze spółki macierzystej na nowe akcje.
                    if (positions.TryGetValue((spinSec, parent), out var parentHeld))
                    {
                        positions[(spinSec, parent)] = parentHeld with { Cost = Math.Max(0, parentHeld.Cost - t.GrossAmount) };
                    }

                    AddPosition(spinSec, t.InstrumentKey, t.Quantity, t.GrossAmount, priceCurrency);
                    break;
                case TransactionType.Sell or TransactionType.DeliveryOut or TransactionType.Redemption:
                    AddPosition(t.SecuritiesKey, t.InstrumentKey, -t.Quantity, 0, priceCurrency);
                    break;
            }
        }

        // Stan z raportu po luce.
        var reportedCash = openings.Where(t => t.Type is TransactionType.Deposit or TransactionType.Withdrawal && t.CashKey is not null)
            .GroupBy(t => t.CashKey!).ToDictionary(g => g.Key, g => (Balance: g.Sum(t => t.Type == TransactionType.Deposit ? t.GrossAmount : -t.GrossAmount), g.First().Currency));
        // Wystawiona opcja w stanie z raportu - wydanie z oznaczeniem otwarcia, liczba ujemna.
        var reportedPositions = openings.Where(t => (t.Type == TransactionType.DeliveryIn || t.Type == TransactionType.DeliveryOut && t.PositionEffect == PositionEffect.Open)
                                                    && t.SecuritiesKey is not null && t.InstrumentKey is not null)
            .GroupBy(t => (Sec: t.SecuritiesKey!, Instrument: t.InstrumentKey!))
            .ToDictionary(g => g.Key, g => (Quantity: g.Sum(t => t.Type == TransactionType.DeliveryOut ? -t.Quantity : t.Quantity), Price: g.First().Price,
                Currency: g.First().PriceCurrency ?? g.First().Currency));

        var note = $"Uzgodnienie stanu do raportu (brak wyciągu za {gap})";
        var adjustments = new List<ImportedTransaction>();
        foreach (var key in cash.Keys.Union(reportedCash.Keys))
        {
            var reported = reportedCash.TryGetValue(key, out var r) ? r : (Balance: 0m, Currency: cash[key].Currency);
            var diff = Math.Round(reported.Balance - cash.GetValueOrDefault(key).Balance, 2);
            if (diff != 0)
            {
                adjustments.Add(new ImportedTransaction
                {
                    ExternalId = $"reconcile:{key}:{start:yyyyMMdd}",
                    Type = diff > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                    Date = start,
                    CashKey = key,
                    GrossAmount = Math.Abs(diff),
                    Currency = reported.Currency,
                    Note = note,
                    IsOpeningBalance = true,
                });
            }
        }

        foreach (var key in positions.Keys.Union(reportedPositions.Keys))
        {
            var held = positions.GetValueOrDefault(key);
            var reported = reportedPositions.TryGetValue(key, out var r) ? r : (Quantity: 0m, Price: 0m, Currency: held.Currency);
            var diff = reported.Quantity - held.Quantity;
            if (Math.Abs(diff) <= QuantityTolerance)
            {
                continue;
            }

            if (options.Contains(key.Instrument))
            {
                skippedOptions.Add(key.Instrument);
                continue;
            }

            var price = reported.Price > 0 ? reported.Price : held.Quantity > 0 ? Math.Round(held.Cost / held.Quantity, 6) : 0m;
            adjustments.Add(new ImportedTransaction
            {
                ExternalId = $"reconcile:{key.Sec}:{key.Instrument}:{start:yyyyMMdd}",
                Type = diff > 0 ? TransactionType.DeliveryIn : TransactionType.DeliveryOut,
                Date = start,
                SecuritiesKey = key.Sec,
                InstrumentKey = key.Instrument,
                Quantity = Math.Abs(diff),
                Price = price,
                PriceCurrency = reported.Currency,
                GrossAmount = Math.Round(Math.Abs(diff) * price, 2),
                Currency = reported.Currency,
                Note = note,
                IsOpeningBalance = true,
            });
        }

        return adjustments;
    }
}
