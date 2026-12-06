using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

public sealed class AccountInput
{
    public string Name { get; set; } = string.Empty;
    public BrokerKind Broker { get; set; } = BrokerKind.Other;
    public AccountWrapper Wrapper { get; set; } = AccountWrapper.Standard;
    public string BaseCurrency { get; set; } = Currencies.Pln;
    /// <summary>Lista wielokrotnego wyboru oddaje null, gdy odznaczy się wszystkie waluty - wtedy pusta lista.</summary>
    public List<string> AdditionalCurrencies
    {
        get => additionalCurrencies;
        set => additionalCurrencies = value ?? [];
    }

    private List<string> additionalCurrencies = [];
    public string? AccountNumber { get; set; }
    public string? Description { get; set; }
    public string? Color { get; set; }
    public DateOnly? OpenedOn { get; set; }
    public string? InstitutionContact { get; set; }
    /// <summary>Osoby wskazane na wypadek śmierci (IKE, IKZE, PPK, PPE…) - do czerwonej teczki.</summary>
    public string? Beneficiaries { get; set; }
    /// <summary>Instytucja z listy albo nowa (B6); puste - stała instytucja rodzaju (XTB, mBank…).</summary>
    public string? InstitutionName { get; set; }
    /// <summary>Strona www instytucji (z niej ikona) - zapisywana przy instytucji; puste - bez zmian.</summary>
    public string? InstitutionWebsite { get; set; }
    /// <summary>Broker pobiera podatek od odsetek jako płatnik; null - według instytucji.</summary>
    public bool? WithholdsTax { get; set; }
    /// <summary>Kraj siedziby brokera (kod ISO albo nazwa); puste - według rodzaju (polskie instytucje: Polska).</summary>
    public string? BrokerCountry { get; set; }
}

/// <summary>Zarządzanie kontami maklerskimi oraz ich rachunkami pieniężnymi i papierów wartościowych.</summary>
public sealed class AccountService(
    IBrokerAccountRepository accounts,
    ITransactionRepository transactions,
    IImportBatchRepository importBatches,
    AccessService access,
    InstitutionService institutions,
    AppEvents events)
{
    public async Task<BrokerAccount> CreateAsync(Guid userId, AccountInput input, CancellationToken ct = default)
    {
        await access.EnsureCanModifyAsync(userId, ct);
        var account = BrokerAccount.Create(userId, input.Name, input.Broker, input.Wrapper, input.BaseCurrency, input.AdditionalCurrencies);
        Apply(account, input);
        await LinkInstitutionAsync(userId, account, input, ct);
        var existing = await accounts.GetByOwnerAsync(userId, ct);
        account.SortOrder = existing.Count == 0 ? 0 : existing.Max(a => a.SortOrder) + 1;
        await accounts.AddAsync(account, ct);
        events.RaisePortfolioChanged(userId);
        return account;
    }

    public async Task<BrokerAccount> UpdateAsync(Guid userId, Guid accountId, AccountInput input, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        if (string.IsNullOrWhiteSpace(input.Name))
        {
            throw new DomainException("Nazwa konta jest wymagana.");
        }

        account.Name = input.Name.Trim();
        account.Broker = input.Broker;
        account.Wrapper = input.Wrapper;
        Apply(account, input);
        await LinkInstitutionAsync(userId, account, input, ct);
        foreach (var currency in input.AdditionalCurrencies.Select(Currencies.Normalize).Distinct())
        {
            if (account.CashAccounts.All(c => c.Currency != currency))
            {
                account.AddCashAccount(currency);
            }
        }

        await accounts.UpdateAsync(account, ct);
        events.RaisePortfolioChanged(userId);
        return account;
    }

    public async Task<CashAccount> AddCashAccountAsync(Guid userId, Guid accountId, string currency, string? name, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        var cash = account.AddCashAccount(currency, string.IsNullOrWhiteSpace(name) ? null : name.Trim());
        await accounts.UpdateAsync(account, ct);
        events.RaisePortfolioChanged(userId);
        return cash;
    }

    public async Task<SecuritiesAccount> AddSecuritiesAccountAsync(Guid userId, Guid accountId, string? name, Guid? defaultCashAccountId,
        CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        var sec = account.AddSecuritiesAccount(string.IsNullOrWhiteSpace(name) ? null : name.Trim(), defaultCashAccountId);
        await accounts.UpdateAsync(account, ct);
        events.RaisePortfolioChanged(userId);
        return sec;
    }

    public async Task RenameSubAccountAsync(Guid userId, Guid accountId, Guid subAccountId, string name, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DomainException("Nazwa rachunku jest wymagana.");
        }

        if (account.CashAccounts.FirstOrDefault(c => c.Id == subAccountId) is { } cash)
        {
            cash.Name = name.Trim();
        }
        else if (account.SecuritiesAccounts.FirstOrDefault(s => s.Id == subAccountId) is { } sec)
        {
            sec.Name = name.Trim();
        }
        else
        {
            throw new DomainException("Rachunek nie należy do tego konta.");
        }

        await accounts.UpdateAsync(account, ct);
        events.RaisePortfolioChanged(userId);
    }

    public async Task SetArchivedAsync(Guid userId, Guid accountId, bool archived, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        account.IsArchived = archived;
        await accounts.UpdateAsync(account, ct);
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>
    /// Usuwa konto. Jeśli ma transakcje, wymaga potwierdzenia ich usunięcia. Konta powiązanego przeniesieniami
    /// z innym kontem (w dowolnym kierunku) nie usuwa.
    /// </summary>
    public async Task DeleteAsync(Guid userId, Guid accountId, bool deleteTransactions, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        var txs = await transactions.GetByBrokerAccountsAsync([account.Id], ct);
        if (await TransferBlockAsync(account, txs, ct) is { } block)
        {
            throw new DomainException(block);
        }

        if (txs.Count > 0 && !deleteTransactions)
        {
            throw new DomainException($"Konto ma {txs.Count} operacji. Potwierdź usunięcie razem z historią albo zarchiwizuj konto.");
        }

        await transactions.DeleteByBrokerAccountAsync(account.Id, ct);
        await importBatches.DetachBrokerAccountAsync(account.Id, ct); // paczki importu bez rachunku - na inny rachunek pliku albo usunięte
        await accounts.DeleteAsync(account.Id, ct);
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>
    /// Przeniesienie papierów i przelew między kontami to jedna operacja zapisana na koncie wydającym
    /// (CounterBrokerAccountId / rachunek docelowy wskazuje drugie konto). Usunięta razem z kontem źródłowym zabrałaby
    /// kontu docelowemu partie (z kosztem i datami nabycia) oraz gotówkę, a po usunięciu konta docelowego zostałaby
    /// bez rachunku docelowego - dlatego takie konto można tylko zarchiwizować albo najpierw usunąć te operacje.
    /// </summary>
    private async Task<string?> TransferBlockAsync(BrokerAccount account, IReadOnlyList<Transaction> txs, CancellationToken ct)
    {
        var others = (await accounts.GetByOwnerAsync(account.OwnerUserId, ct)).Where(a => a.Id != account.Id).ToList();
        // Druga strona: konto, na którym zapisano przeniesienie do tego konta, albo istniejące konto docelowe przeniesienia z tego konta.
        Guid? OtherSide(Transaction t) => t.BrokerAccountId != account.Id
            ? t.BrokerAccountId
            : others.FirstOrDefault(a => a.Id == t.CounterBrokerAccountId
                || a.SecuritiesAccounts.Any(s => s.Id == t.CounterSecuritiesAccountId)
                || a.CashAccounts.Any(c => c.Id == t.CounterCashAccountId))?.Id;

        var linked = txs.Select(t => (Tx: t, Other: OtherSide(t))).Where(x => x.Other is not null).ToList();
        if (linked.Count == 0)
        {
            return null;
        }

        var names = linked.Select(x => others.FirstOrDefault(a => a.Id == x.Other)?.Name ?? "inne konto").Distinct().Select(n => $"„{n}”").ToList();
        var operations = linked.GroupBy(x => x.Tx.Type).Select(g => $"{g.Key.DisplayName()}: {g.Count()}");
        return $"Konto jest stroną przeniesień z {(names.Count == 1 ? "kontem" : "kontami")} {string.Join(", ", names)} " +
               $"({string.Join(", ", operations)}). Przeniesienie to jedna operacja dla obu kont - usunięcie konta naruszyłoby " +
               "papiery (z kosztem i datami nabycia) lub gotówkę drugiego konta. Zarchiwizuj konto albo najpierw usuń te operacje.";
    }

    /// <summary>Dlaczego konta nie można usunąć (przeniesienia z innym kontem) - okno pokazuje to przed pytaniem o usunięcie; null - można.</summary>
    public async Task<string?> GetDeletionBlockAsync(Guid userId, Guid accountId, CancellationToken ct = default)
    {
        var account = await access.GetEditableAsync(userId, accountId, ct);
        return await TransferBlockAsync(account, await transactions.GetByBrokerAccountsAsync([account.Id], ct), ct);
    }

    private static void Apply(BrokerAccount account, AccountInput input)
    {
        account.AccountNumber = Clean(input.AccountNumber);
        account.Description = Clean(input.Description);
        account.Color = Clean(input.Color);
        account.OpenedOn = input.OpenedOn;
        account.InstitutionContact = Clean(input.InstitutionContact);
        account.Beneficiaries = Clean(input.Beneficiaries) is { Length: > 1000 }
            ? throw new DomainException("Osoby uprawnione - najwyżej 1000 znaków.")
            : Clean(input.Beneficiaries);
        account.WithholdsTax = input.WithholdsTax;
        account.BrokerCountry = Clean(input.BrokerCountry) is { } country
            ? Countries.ToIso(country) ?? throw new DomainException("Kraj brokera: podaj dwuliterowy kod kraju, np. IE, DE albo PL.")
            : null;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Instytucja rachunku (B6): wpisana albo wybrana w oknie, a bez niej - ze stałej instytucji rodzaju (XTB, mBank, PKO BP…); spoza listy -
    /// dopisana do niej. Rodzaj bez stałej instytucji i bez nazwy (bank, inna) zostaje nieprzypisany.
    /// </summary>
    private async Task LinkInstitutionAsync(Guid userId, BrokerAccount account, AccountInput input, CancellationToken ct)
    {
        _ = InstitutionService.CleanWebsite(input.InstitutionWebsite); // błędna strona - przed dopisaniem instytucji i zapisem rachunku
        var institution = await institutions.ResolveAsync(userId, Clean(input.InstitutionName) ?? InstitutionNames.Of(input.Broker)?.Name,
            InstitutionNames.KindOf(input.Broker), ct);
        (account.InstitutionId, account.InstitutionName) = (institution?.Id, institution?.Name);
        if (institution is not null)
        {
            await institutions.SetWebsiteAsync(userId, institution.Id, input.InstitutionWebsite, ct);
        }
    }
}
