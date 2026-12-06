using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tests;

public class TransactionTests
{
    [Theory]
    [InlineData(TransactionType.Deposit, 100, 1, 0, 99)]
    [InlineData(TransactionType.Withdrawal, 100, 1, 0, -101)]
    [InlineData(TransactionType.Buy, 100, 2, 1, -103)]
    [InlineData(TransactionType.Sell, 100, 2, 1, 97)]
    [InlineData(TransactionType.Dividend, 100, 0, 19, 81)]
    [InlineData(TransactionType.Fee, 10, 0, 0, -10)]
    [InlineData(TransactionType.TaxRefund, 10, 0, 0, 10)]
    [InlineData(TransactionType.FeeRefund, 10, 0, 0, 10)]
    public void Cash_effect_follows_transaction_type(TransactionType type, decimal gross, decimal fee, decimal tax, decimal expected)
    {
        var tx = new Transaction { Type = type, GrossAmount = gross, Fee = fee, Tax = tax };
        Assert.Equal(expected, tx.CashEffect);
    }

    [Fact]
    public void Validation_rejects_negative_amounts_and_missing_accounts()
    {
        Assert.Throws<DomainException>(() => new Transaction { Type = TransactionType.Deposit, GrossAmount = -1, CashAccountId = Guid.NewGuid() }.Validate());
        Assert.Throws<DomainException>(() => new Transaction { Type = TransactionType.Deposit, GrossAmount = 10 }.Validate());
        Assert.Throws<DomainException>(() => new Transaction
        {
            Type = TransactionType.Buy, CashAccountId = Guid.NewGuid(), SecuritiesAccountId = Guid.NewGuid(), Quantity = 1, Price = 1,
        }.Validate());
    }

    [Fact]
    public void Broker_account_is_created_with_cash_and_securities_accounts()
    {
        var account = BrokerAccount.Create(Guid.NewGuid(), "XTB", BrokerKind.Xtb, AccountWrapper.Ikze, "PLN", ["USD", "PLN", "eur"]);
        Assert.Equal(["PLN", "USD", "EUR"], account.CashAccounts.Select(c => c.Currency));
        Assert.Single(account.SecuritiesAccounts);
        Assert.Equal(account.CashAccounts[0].Id, account.SecuritiesAccounts[0].DefaultCashAccountId);
        Assert.False(account.IsTaxable);
        Assert.Throws<DomainException>(() => account.AddCashAccount("USD"));
    }
}
