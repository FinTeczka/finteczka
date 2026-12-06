using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

/// <summary>Operacje korporacyjne nieobecne w eksportach biur (połączenia spółek) - dodawane z katalogu znanych zdarzeń.</summary>
public sealed class CorporateActionsService(ITransactionRepository transactions, IInstrumentRepository instruments, InstrumentService instrumentService, IAppClock clock)
{
    /// <summary>
    /// Znane połączenia spółek (np. Lotos → Orlen), których eksporty biur nie pokazują: gdy w dniu połączenia na rachunku
    /// są akcje spółki przejmowanej, dodaje zamianę akcji (z kosztem i datami nabycia) do tej samej paczki importu.
    /// Sprawdza wszystkie operacje podanych kont - ponowny import uzupełnia brakującą zamianę.
    /// </summary>
    public async Task<List<Transaction>> KnownConversionsAsync(Guid ownerId, IReadOnlyCollection<Guid> brokerAccountIds, IReadOnlyList<Transaction> added,
        Guid? batchId, List<string> warnings, CancellationToken ct)
    {
        var accounts = brokerAccountIds.Concat(added.Select(t => t.BrokerAccountId)).Distinct().ToList();
        var all = (await transactions.GetByBrokerAccountsAsync(accounts, ct)).Concat(added).ToList();
        // Instrumenty z operacji kont - w katalogu bywa kilka wpisów z tym samym ISIN-em (np. LOTOS.WA i LTS.WA).
        var heldInstruments = await instruments.GetByIdsAsync(all.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList(), ct);
        var conversions = new List<Transaction>();
        foreach (var action in KnownCorporateActions.Conversions)
        {
            var cutoff = action.Date.ToDateTime(new TimeOnly(12, 0));
            var positions = heldInstruments
                .Where(i => string.Equals(i.Isin, action.OldIsin, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(i.QuoteSymbol, action.OldQuoteSymbol, StringComparison.OrdinalIgnoreCase))
                // Także rachunki, które dostały akcje tylko przeniesieniem (są w nim stroną przeciwną).
                .SelectMany(old => all.Where(t => t.InstrumentId == old.Id)
                    .SelectMany(t => new[] { t.SecuritiesAccountId, t.Type == TransactionType.SecurityTransfer ? t.CounterSecuritiesAccountId : null })
                    .OfType<Guid>()
                    .Select(securities => (Old: old, Securities: securities)))
                .Distinct()
                .ToList();
            foreach (var (old, securities) in positions)
            {
                if (all.Any(t => t.Type == TransactionType.Conversion && t.RelatedInstrumentId == old.Id && t.SecuritiesAccountId == securities))
                {
                    continue;
                }

                var shares = QuantityBefore(all, securities, old.Id, cutoff);
                if (shares <= 0)
                {
                    continue;
                }

                var target = await instruments.GetByQuoteSymbolAsync(action.NewQuoteSymbol, ct) ?? await instruments.GetByIsinAsync(action.NewIsin, ct)
                             ?? await instrumentService.GetOrCreateFromQuoteSymbolAsync(action.NewQuoteSymbol, ct);
                var received = shares * action.Ratio;
                conversions.Add(new Transaction
                {
                    OwnerUserId = ownerId,
                    BrokerAccountId = BrokerOf(all, securities),
                    Type = TransactionType.Conversion,
                    Date = cutoff,
                    SecuritiesAccountId = securities,
                    InstrumentId = target.Id,
                    RelatedInstrumentId = old.Id,
                    Quantity = received,
                    PriceCurrency = target.Currency,
                    SplitRatio = action.Ratio,
                    Currency = target.Currency,
                    Note = $"{action.Description} - dodane automatycznie",
                    ExternalId = $"{KnownCorporateActions.AutomaticConversionIdPrefix}{action.OldIsin}>{action.NewIsin}:{securities:N}",
                    Source = "FinTeczka",
                    ImportBatchId = batchId,
                    CreatedAtUtc = clock.UtcNow,
                });
                warnings.Add($"{action.Description}: dodano zamianę {shares:0.####} akcji {old.Symbol} na {received:0.####} akcji {target.Symbol} " +
                             $"({action.Date:dd.MM.yyyy}, koszt i daty nabycia bez zmian)." +
                             (received != decimal.Truncate(received)
                                 ? $" Ułamek {received - decimal.Truncate(received):0.####} akcji spółka rozliczyła dopłatą - dodaj jego sprzedaż, jeśli dopłata jest w historii."
                                 : string.Empty));
            }
        }

        return conversions;
    }

    /// <summary>Liczba akcji na rachunku papierów przed podaną chwilą (z operacji; splity i przeniesienia uwzględnione).</summary>
    /// <summary>Konto rachunku papierów - z jego operacji albo z przeniesienia, w którym jest rachunkiem docelowym.</summary>
    private static Guid BrokerOf(IReadOnlyList<Transaction> all, Guid securities) =>
        all.FirstOrDefault(t => t.SecuritiesAccountId == securities)?.BrokerAccountId
        ?? all.Where(t => t.CounterSecuritiesAccountId == securities).Select(t => t.CounterBrokerAccountId ?? t.BrokerAccountId).First();

    private static decimal QuantityBefore(IEnumerable<Transaction> all, Guid securities, Guid instrumentId, DateTime before)
    {
        decimal quantity = 0;
        foreach (var t in FinTeczka.Domain.Portfolio.FifoEngine.Order(all.Where(t => t.InstrumentId == instrumentId && t.Date < before
                     && (t.SecuritiesAccountId == securities || t.CounterSecuritiesAccountId == securities))))
        {
            quantity = t.Type switch
            {
                TransactionType.Buy or TransactionType.DeliveryIn or TransactionType.SpinOff when t.SecuritiesAccountId == securities => quantity + t.Quantity,
                TransactionType.Sell or TransactionType.DeliveryOut or TransactionType.Redemption when t.SecuritiesAccountId == securities => quantity - t.Quantity,
                TransactionType.SecurityTransfer when t.SecuritiesAccountId == securities && t.CounterSecuritiesAccountId != securities => quantity - t.Quantity,
                TransactionType.SecurityTransfer when t.CounterSecuritiesAccountId == securities && t.SecuritiesAccountId != securities => quantity + t.Quantity,
                TransactionType.Split when t.SecuritiesAccountId == securities && t.SplitRatio is { } ratio => quantity * ratio,
                _ => quantity,
            };
        }

        return quantity;
    }

}
