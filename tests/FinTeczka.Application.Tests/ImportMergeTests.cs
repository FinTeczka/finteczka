using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Łączenie wyników kilku plików jednego importu (<see cref="ImportParseResult.Merge"/>).</summary>
public class ImportMergeTests
{
    /// <summary>Plik jednego konta: walor pod kluczem symbolu (pierwsza waluta symbolu w pliku, jak w IBKR) i jego zakup.</summary>
    private static ImportParseResult Part(string account, string currency, string id)
    {
        var part = new ImportParseResult { Source = "IBKR" };
        part.Accounts.Add(new ImportedBrokerAccount(account, account, BrokerKind.InteractiveBrokers, currency, [], []));
        part.Instruments.Add(new ImportedInstrument("IWDA", "IWDA", "iShares Core MSCI World", currency, InstrumentType.Etf));
        part.Transactions.Add(new ImportedTransaction
        {
            ExternalId = id, Type = TransactionType.Buy, Date = new DateTime(2025, 3, 3), InstrumentKey = "IWDA", Quantity = 1, Price = 100m, GrossAmount = 100m,
            Currency = currency,
        });
        return part;
    }

    [Fact]
    public void The_same_symbol_in_another_currency_in_another_file_stays_another_instrument()
    {
        // Flex Query z dwóch kont: IWDA w EUR na jednym, w USD na drugim - każdy plik nadał klucz „IWDA”.
        var merged = ImportParseResult.Merge([Part("U1", "EUR", "u1:1"), Part("U2", "USD", "u2:1"), Part("U3", "EUR", "u3:1")]);

        Assert.Equal([("IWDA", "EUR"), ("IWDA:USD", "USD")], merged.Instruments.Select(i => (i.Key, i.Currency)));
        Assert.Equal(["IWDA", "IWDA:USD", "IWDA"], merged.Transactions.Select(t => t.InstrumentKey));
        Assert.All(merged.Transactions, t => Assert.Equal(merged.Instruments.Single(i => i.Key == t.InstrumentKey).Currency, t.Currency));
    }
}
