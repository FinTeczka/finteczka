using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tests;

/// <summary>Budowniczy scenariuszy testowych.</summary>
internal sealed class Scenario
{
    private int _order;

    public Scenario(AccountWrapper wrapper = AccountWrapper.Standard, BrokerKind broker = BrokerKind.Xtb, params string[] currencies)
    {
        Account = BrokerAccount.Create(Owner, "Konto", broker, wrapper, "PLN", currencies);
        Accounts.Add(Account);
    }

    public Guid Owner { get; } = Guid.NewGuid();
    public BrokerAccount Account { get; }
    public List<BrokerAccount> Accounts { get; } = [];
    public Dictionary<Guid, Instrument> Instruments { get; } = [];
    public List<Transaction> Transactions { get; } = [];
    public List<FxRate> Rates { get; } = [];

    public AccountCatalog Catalog => new(Accounts);
    public FxRateTable Fx => new(Rates);

    public Guid Cash(string currency = "PLN", BrokerAccount? account = null) => (account ?? Account).CashAccounts.First(c => c.Currency == currency).Id;
    public Guid Securities(BrokerAccount? account = null) => (account ?? Account).SecuritiesAccounts[0].Id;

    public Instrument Stock(string symbol, string currency = "PLN", string? exchange = "WSE", string? country = "PL",
        InstrumentType type = InstrumentType.Stock)
    {
        var i = new Instrument { Symbol = symbol, Name = symbol, Currency = currency, Exchange = exchange, Country = country, Type = type };
        Instruments[i.Id] = i;
        return i;
    }

    public Scenario Rate(string currency, DateOnly date, decimal rate)
    {
        Rates.Add(new FxRate { Currency = currency, Date = date, Rate = rate });
        return this;
    }

    public Transaction Add(TransactionType type, DateTime date, Instrument? instrument = null, decimal qty = 0, decimal price = 0,
        decimal gross = 0, decimal fee = 0, decimal tax = 0, string currency = "PLN", BrokerAccount? account = null, DateOnly? settlement = null)
    {
        account ??= Account;
        var tx = new Transaction
        {
            OwnerUserId = Owner,
            BrokerAccountId = account.Id,
            Type = type,
            Date = date,
            SettlementDate = settlement,
            CashAccountId = type.RequiresCashAccount() ? Cash(currency, account) : null,
            SecuritiesAccountId = type.RequiresSecuritiesAccount() ? Securities(account) : null,
            InstrumentId = instrument?.Id,
            Quantity = qty,
            Price = price,
            PriceCurrency = instrument?.Currency,
            GrossAmount = gross == 0 && type is TransactionType.Buy or TransactionType.Sell ? qty * price : gross,
            Fee = fee,
            Tax = tax,
            Currency = currency,
            CreatedAtUtc = DateTime.UnixEpoch.AddSeconds(++_order),
        };
        tx.Validate();
        Transactions.Add(tx);
        return tx;
    }

    public LedgerResult Ledger(ConversionMode mode = ConversionMode.Valuation) =>
        new FifoEngine(Catalog, Instruments, Fx, mode).Process(Transactions);
}
