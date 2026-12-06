using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;

namespace FinTeczka.Application.Services;

/// <summary>Konto bankowe na karcie instytucji: saldo dziś (gdy liczone do majątku), trwające lokaty i suma w złotych.</summary>
/// <param name="Balance">Saldo w walucie konta bez lokat; null - konto bez wpisanego stanu (poza majątkiem).</param>
public sealed record InstitutionBankRow(BankAccount Account, decimal? Balance, IReadOnlyList<BankDeposit> Deposits, decimal? TotalPln);

/// <summary>Karta instytucji: jej konta bankowe, rachunki inwestycyjne i kredyty; bez instytucji (<see cref="Institution"/> null) - konta nieprzypisane.</summary>
public sealed record InstitutionCard(Institution? Institution, IReadOnlyList<InstitutionBankRow> BankAccounts, IReadOnlyList<AccountView> Investment,
    IReadOnlyList<LoanView> Loans)
{
    public decimal BankPln => BankAccounts.Sum(b => b.TotalPln ?? 0m);
    public decimal InvestmentPln => Investment.Sum(a => a.TotalPln);
    public decimal LoansPln => Loans.Sum(l => l.Balance);
    /// <summary>Majątek w instytucji: konta, lokaty i rachunki minus kredyty.</summary>
    public decimal NetPln => BankPln + InvestmentPln - LoansPln;
    public bool IsEmpty => BankAccounts.Count == 0 && Investment.Count == 0 && Loans.Count == 0;
}

/// <summary>Strona „Konta i instytucje”: karty instytucji; <paramref name="IsOwner"/> - konta bankowe i kredyty (prywatne) tylko u właściciela.</summary>
public sealed record InstitutionOverview(IReadOnlyList<InstitutionCard> Cards, bool IsOwner)
{
    public decimal InvestmentPln => Cards.Sum(c => c.InvestmentPln);
    public decimal BankPln => Cards.Sum(c => c.BankPln);
    public decimal LoansPln => Cards.Sum(c => c.LoansPln);
    public int InstitutionCount => Cards.Count(c => c.Institution is not null);
}

/// <summary>
/// Konta pogrupowane po instytucjach (B6 w Opis.txt): przy wizycie właściciela najpierw przypisuje instytucje kontom i kredytom bez nich
/// (<see cref="InstitutionService.LinkAccountsAsync"/>, <see cref="NetWorthService.LinkLoanInstitutionsAsync"/>), potem składa karty: rachunki
/// inwestycyjne z wyceną portfela, konta bankowe z saldem i lokatami z Majątku, kredyty z kapitałem do spłaty. Oglądający udostępniony portfel
/// widzi tylko rachunki inwestycyjne - konta bankowe i kredyty są prywatne.
/// </summary>
public sealed class InstitutionOverviewService(InstitutionService institutions, PortfolioService portfolio, NetWorthService netWorth, BankService bank)
{
    public async Task<InstitutionOverview> GetAsync(Guid viewerId, Guid ownerId, bool includeArchived = false, CancellationToken ct = default)
    {
        var isOwner = viewerId == ownerId;
        if (isOwner)
        {
            await institutions.LinkAccountsAsync(ownerId, ct);
            await netWorth.LinkLoanInstitutionsAsync(ownerId, ct);
        }

        var list = await institutions.GetAsync(ownerId, ct);
        var investment = (await portfolio.GetSnapshotAsync(viewerId, ownerId, ct)).Accounts
            .Where(a => includeArchived || !a.Account.IsArchived).ToList();
        var bankRows = new List<InstitutionBankRow>();
        IReadOnlyList<LoanView> loans = [];
        if (isOwner)
        {
            var worth = await netWorth.GetAsync(ownerId, ct);
            bankRows.AddRange(worth.Bank.Select(b => new InstitutionBankRow(b.Account, b.Balance, b.Deposits, b.TotalPln)));
            // Konta bez wpisanego stanu (poza majątkiem) też należą do instytucji - z trwającymi lokatami, bez salda.
            var today = worth.Today;
            var deposits = (await bank.GetDepositsAsync(ownerId, ct)).ToLookup(d => d.BankAccountId);
            bankRows.AddRange(worth.BankOutside.Select(a => new InstitutionBankRow(a, null, deposits[a.Id].Where(d => d.IsActiveOn(today)).ToList(), null)));
            loans = worth.Loans;
        }

        var known = list.Select(i => i.Id).ToHashSet();
        Guid? Of(Guid? institutionId) => institutionId is { } id && known.Contains(id) ? id : null;
        var cards = list.Select(i => new InstitutionCard(i,
                bankRows.Where(b => Of(b.Account.InstitutionId) == i.Id).OrderBy(b => b.Account.Name, StringComparer.CurrentCulture).ToList(),
                investment.Where(a => Of(a.Account.InstitutionId) == i.Id).ToList(),
                loans.Where(l => Of(l.Loan.InstitutionId) == i.Id).ToList()))
            // Oglądający widzi tylko instytucje swoich rachunków inwestycyjnych - nie nazwy banków z prywatnych kont właściciela.
            .Where(c => isOwner || c.Investment.Count > 0)
            .OrderByDescending(c => !c.IsEmpty).ThenBy(c => c.Institution!.Name, StringComparer.CurrentCulture)
            .ToList();
        var unassigned = new InstitutionCard(null,
            bankRows.Where(b => Of(b.Account.InstitutionId) is null).OrderBy(b => b.Account.Name, StringComparer.CurrentCulture).ToList(),
            investment.Where(a => Of(a.Account.InstitutionId) is null).ToList(),
            loans.Where(l => Of(l.Loan.InstitutionId) is null).ToList());
        if (!unassigned.IsEmpty)
        {
            cards.Add(unassigned);
        }

        return new InstitutionOverview(cards, isOwner);
    }
}
