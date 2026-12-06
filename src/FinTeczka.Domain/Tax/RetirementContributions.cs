using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tax;

/// <summary>
/// Wpłaty na rachunek emerytalny (IKE, IKZE) do rocznego limitu: wpłata na jego rachunek pieniężny oraz przelew albo wymiana walut
/// z konta innego rodzaju. Przelew między rachunkami tego samego rodzaju (np. przeniesienie IKZE do innej instytucji) wpłatą nie jest.
/// </summary>
public static class RetirementContributions
{
    /// <param name="transactions">Operacje do przejrzenia.</param>
    /// <param name="isRetirementCash">Czy rachunek pieniężny należy do rachunku emerytalnego liczonego rodzaju.</param>
    /// <returns>Operacja, rachunek pieniężny, na który trafiła wpłata, kwota i jej waluta.</returns>
    public static IEnumerable<(Transaction Transaction, Guid CashAccountId, decimal Amount, string Currency)> Of(
        IEnumerable<Transaction> transactions, Func<Guid?, bool> isRetirementCash)
    {
        foreach (var t in transactions)
        {
            var (cash, amount, currency) = t.Type switch
            {
                TransactionType.Deposit when isRetirementCash(t.CashAccountId) => (t.CashAccountId, t.GrossAmount, t.Currency),
                TransactionType.CashTransfer or TransactionType.CurrencyExchange
                    when isRetirementCash(t.CounterCashAccountId) && !isRetirementCash(t.CashAccountId)
                    => (t.CounterCashAccountId, t.CounterAmount ?? t.GrossAmount, t.CounterCurrency ?? t.Currency),
                _ => (null, 0m, Currencies.Pln),
            };
            if (cash is { } id && amount > 0)
            {
                yield return (t, id, amount, currency);
            }
        }
    }
}
