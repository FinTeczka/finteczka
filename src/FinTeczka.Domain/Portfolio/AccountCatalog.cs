using FinTeczka.Domain.Accounts;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Słowniki kont potrzebne kalkulatorom (bez zależności od repozytoriów).</summary>
public sealed class AccountCatalog
{
    public AccountCatalog(IEnumerable<BrokerAccount> accounts)
    {
        var list = accounts.ToList();
        BrokerAccounts = list.ToDictionary(a => a.Id);
        CashAccounts = list.SelectMany(a => a.CashAccounts).ToDictionary(c => c.Id);
        SecuritiesAccounts = list.SelectMany(a => a.SecuritiesAccounts).ToDictionary(s => s.Id);
        Labels = AccountLabels.For(list);
    }

    public IReadOnlyDictionary<Guid, BrokerAccount> BrokerAccounts { get; }
    public IReadOnlyDictionary<Guid, CashAccount> CashAccounts { get; }
    public IReadOnlyDictionary<Guid, SecuritiesAccount> SecuritiesAccounts { get; }

    /// <summary>Jednoznaczne nazwy kont do filtrów i list wyboru (z rodzajem konta) - <see cref="AccountLabels.For"/>.</summary>
    public IReadOnlyDictionary<Guid, string> Labels { get; }

    public BrokerAccount? BrokerOfCash(Guid cashAccountId) =>
        CashAccounts.TryGetValue(cashAccountId, out var c) && BrokerAccounts.TryGetValue(c.BrokerAccountId, out var b) ? b : null;

    public BrokerAccount? BrokerOfSecurities(Guid securitiesAccountId) =>
        SecuritiesAccounts.TryGetValue(securitiesAccountId, out var s) && BrokerAccounts.TryGetValue(s.BrokerAccountId, out var b) ? b : null;
}
