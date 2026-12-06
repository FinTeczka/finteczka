using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tests;

public class PortfolioHistoryTests
{
    [Fact]
    public void Conversion_with_the_fraction_settled_in_cash_leaves_no_phantom_shares_in_the_history()
    {
        var s = new Scenario();
        var acquired = s.Stock("AAA");
        var acquirer = s.Stock("BBB");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), acquired, 10, 50);
        // 10 × 0,55 = 5,5 akcji z parytetu, otrzymano 5 - ułamek rozliczony gotówką; potem sprzedaż wszystkich 5.
        var conversion = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Conversion, Date = new DateTime(2025, 2, 3),
            SecuritiesAccountId = s.Securities(), InstrumentId = acquirer.Id, RelatedInstrumentId = acquired.Id, Quantity = 5, SplitRatio = 0.55m,
            Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        };
        conversion.Validate();
        s.Transactions.Add(conversion);
        s.Add(TransactionType.Sell, new DateTime(2025, 2, 10), acquirer, 5, 100);

        var history = PortfolioHistoryBuilder.Build(new PortfolioHistoryRequest
        {
            Transactions = s.Transactions, Accounts = s.Catalog, Instruments = s.Instruments, Scope = new HashSet<Guid> { s.Account.Id },
            Prices = new Dictionary<Guid, PriceSeries> { [acquirer.Id] = new([new PricePoint { InstrumentId = acquirer.Id, Date = new DateOnly(2025, 2, 3), Close = 100m }]) },
            Fx = s.Fx, To = new DateOnly(2025, 2, 20),
        });

        // Jak w FIFO: po sprzedaży 5 szt. zostaje sama gotówka (10 000 - 500 + 500) - bez wycenianej codziennie resztki 0,5 akcji.
        Assert.Equal(10_000m, history.Single(d => d.Date == new DateOnly(2025, 2, 20)).Value);
    }

    [Fact]
    public void Split_recorded_on_each_account_multiplies_only_that_accounts_shares_and_keeps_the_portfolio_value()
    {
        var s = new Scenario();
        var second = BrokerAccount.Create(s.Owner, "Drugie konto", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "PLN");
        s.Accounts.Add(second);
        var nvda = s.Stock("NVDA");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000, account: second);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), nvda, 10, 100);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), nvda, 5, 100, account: second);
        // Split 10:1 zapisany osobno na każdym rachunku (import IBKR i ręcznie na drugim koncie).
        foreach (var account in new[] { s.Account, second })
        {
            var split = new Transaction
            {
                OwnerUserId = s.Owner, BrokerAccountId = account.Id, Type = TransactionType.Split, Date = new DateTime(2025, 2, 3),
                SecuritiesAccountId = s.Securities(account), InstrumentId = nvda.Id, SplitRatio = 10, Currency = "PLN",
                CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
            };
            split.Validate();
            s.Transactions.Add(split);
        }

        var history = PortfolioHistoryBuilder.Build(new PortfolioHistoryRequest
        {
            Transactions = s.Transactions, Accounts = s.Catalog, Instruments = s.Instruments, Scope = new HashSet<Guid> { s.Account.Id, second.Id },
            Prices = new Dictionary<Guid, PriceSeries>(), Fx = s.Fx, To = new DateOnly(2025, 2, 10),
        });

        // 15 szt. po 100 = 150 szt. po 10 (cena z ostatniej transakcji dzielona przez współczynnik) - nie 1500 szt. ani cena sprzed splitu.
        Assert.All(history.Where(d => d.Date >= new DateOnly(2025, 1, 3)), d => Assert.Equal(20_000m, d.Value));
    }
}
