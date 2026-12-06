using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Utilities;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Infrastructure.Tests.Persistence;

/// <summary>Komplet repozytoriów jednego magazynu - testy używają wyłącznie interfejsów z warstwy aplikacji.</summary>
public sealed record RepositorySet(
    IUserRepository Users,
    IShareRepository Shares,
    IBrokerAccountRepository Accounts,
    ITransactionRepository Transactions,
    IImportBatchRepository Batches,
    IInstrumentRepository Instruments,
    IPriceHistoryRepository Prices,
    IFxRateRepository Fx,
    IInflationRepository Inflation,
    IBondSeriesRepository BondSeries,
    ILogoRepository Logos,
    IRedFolderRepository RedFolder,
    ITaxLossRepository TaxLosses,
    ISettingsRepository Settings,
    IWatchlistRepository Watchlist,
    ITaxTreatyRateRepository TreatyRates,
    IValuationRepository Valuation,
    IBankRepository Bank,
    IInstrumentOverrideRepository Overrides,
    IUtilityRepository Utility,
    IRedFolderAlertRepository RedFolderAlerts,
    IInstitutionRepository Institutions);

/// <summary>
/// Testy kontraktowe repozytoriów EF Core/SQLite - semantyka, na której polegają usługi aplikacji.
/// Każdy test dostaje świeży, pusty magazyn.
/// </summary>
public abstract class RepositoryContractTests : IAsyncLifetime, IDisposable
{
    private RepositorySet? _repositories;

    protected RepositorySet R => _repositories ?? throw new InvalidOperationException("Magazyn nie został otwarty.");

    /// <summary>Otwiera magazyn (zawsze ten sam dla danej instancji testu - kolejne wywołania symulują restart aplikacji).</summary>
    protected abstract Task<RepositorySet> OpenAsync();

    public async Task InitializeAsync() => _repositories = await OpenAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>Sprzątanie magazynu (katalog tymczasowy).</summary>
    protected virtual void Dispose(bool disposing)
    {
    }

    // ------------------------------------------------------------------ helpers

    private static User NewUser(string userName, string? displayName = null) => new()
    {
        UserName = userName,
        DisplayName = displayName ?? userName,
        PasswordHash = "hash-" + userName,
        Email = userName + "@example.com",
        CreatedAtUtc = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
    };

    private static BrokerAccount NewAccount(Guid owner, string name, int sortOrder = 0, params string[] currencies)
    {
        var account = BrokerAccount.Create(owner, name, BrokerKind.Xtb, AccountWrapper.Standard, "PLN", currencies);
        account.SortOrder = sortOrder;
        return account;
    }

    /// <summary>Walor w bazie - kursy, logotypy, listy obserwowanych, wersje i dane spółki odwołują się do niego kluczem obcym.</summary>
    private async Task<Guid> SavedInstrumentAsync(string symbol = "TEST")
    {
        var instrument = NewInstrument(symbol);
        await R.Instruments.AddAsync(instrument);
        return instrument.Id;
    }

    /// <summary>Paczka importu w bazie - operacje odwołują się do niej kluczem obcym.</summary>
    private async Task<Guid> SavedBatchAsync(Guid owner, Guid brokerAccountId)
    {
        var batch = new ImportBatch { OwnerUserId = owner, BrokerAccountId = brokerAccountId, Source = "CSV", FileName = "test.csv" };
        await R.Batches.AddAsync(batch);
        return batch.Id;
    }

    private static Instrument NewInstrument(string symbol, string? quoteSymbol = null, string? exchange = null, string? isin = null,
        string? name = null, string currency = "PLN") => new()
    {
        Symbol = symbol,
        Name = name ?? symbol,
        QuoteSymbol = quoteSymbol,
        Exchange = exchange,
        Isin = isin,
        Currency = currency,
        Type = InstrumentType.Stock,
    };

    private static Transaction Deposit(BrokerAccount account, decimal amount, DateTime date, string? externalId = null, Guid? batchId = null) => new()
    {
        OwnerUserId = account.OwnerUserId,
        BrokerAccountId = account.Id,
        Type = TransactionType.Deposit,
        Date = date,
        CashAccountId = account.CashAccounts[0].Id,
        GrossAmount = amount,
        Currency = account.CashAccounts[0].Currency,
        ExternalId = externalId,
        ImportBatchId = batchId,
    };

    private static Transaction Buy(BrokerAccount account, Instrument instrument, decimal qty, decimal price, DateTime date) => new()
    {
        OwnerUserId = account.OwnerUserId,
        BrokerAccountId = account.Id,
        Type = TransactionType.Buy,
        Date = date,
        CashAccountId = account.CashAccounts[0].Id,
        SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
        InstrumentId = instrument.Id,
        Quantity = qty,
        Price = price,
        PriceCurrency = instrument.Currency,
        GrossAmount = qty * price,
        Currency = account.CashAccounts[0].Currency,
    };

    private static Transaction Transfer(BrokerAccount from, BrokerAccount to, decimal amount, DateTime date) => new()
    {
        OwnerUserId = from.OwnerUserId,
        BrokerAccountId = from.Id,
        Type = TransactionType.CashTransfer,
        Date = date,
        CashAccountId = from.CashAccounts[0].Id,
        CounterBrokerAccountId = to.Id,
        CounterCashAccountId = to.CashAccounts[0].Id,
        GrossAmount = amount,
        CounterAmount = amount,
        Currency = "PLN",
        CounterCurrency = "PLN",
    };

    // ------------------------------------------------------------------ users & shares

    [Fact]
    public async Task Users_can_be_added_read_counted_and_updated()
    {
        Assert.Equal(0, await R.Users.CountAsync());
        var jan = NewUser("jan", "Jan Kowalski");
        var ala = NewUser("ala");
        await R.Users.AddAsync(jan);
        await R.Users.AddAsync(ala);

        Assert.Equal(2, await R.Users.CountAsync());
        var byId = await R.Users.GetByIdAsync(jan.Id);
        Assert.NotNull(byId);
        Assert.Equal("Jan Kowalski", byId.DisplayName);
        Assert.Equal("jan@example.com", byId.Email);
        Assert.Equal(jan.CreatedAtUtc, byId.CreatedAtUtc);
        Assert.Equal(jan.Id, (await R.Users.GetByUserNameAsync("jan"))?.Id);
        Assert.Null(await R.Users.GetByUserNameAsync("nobody"));
        Assert.Null(await R.Users.GetByIdAsync(Guid.NewGuid()));
        Assert.Equal(["ala", "jan"], (await R.Users.GetAllAsync()).Select(u => u.UserName));

        byId.DisplayName = "Jan K.";
        byId.IsAdmin = true;
        byId.IsActive = false;
        byId.Theme = "dark";
        byId.LastLoginAtUtc = new DateTime(2025, 10, 15, 10, 0, 0, DateTimeKind.Utc);
        await R.Users.UpdateAsync(byId);

        var reloaded = await R.Users.GetByIdAsync(jan.Id);
        Assert.NotNull(reloaded);
        Assert.Equal("Jan K.", reloaded.DisplayName);
        Assert.True(reloaded.IsAdmin);
        Assert.False(reloaded.IsActive);
        Assert.Equal("dark", reloaded.Theme);
        Assert.Equal(byId.LastLoginAtUtc, reloaded.LastLoginAtUtc);
        Assert.Equal(2, await R.Users.CountAsync());
    }

    [Fact]
    public async Task User_patch_changes_only_the_given_fields_of_the_current_record()
    {
        var jan = NewUser("jan");
        await R.Users.AddAsync(jan);
        var stale = (await R.Users.GetByIdAsync(jan.Id))!; // kopia odczytana przy logowaniu, przed weryfikacją hasła

        // W tym czasie administrator blokuje konto.
        await R.Users.PatchAsync(jan.Id, u => (u.IsActive, u.SecurityStamp) = (false, "nowy"));
        // Logowanie zapisuje tylko datę - blokada zostaje.
        var at = new DateTime(2025, 10, 15, 8, 0, 0, DateTimeKind.Utc);
        await R.Users.PatchAsync(jan.Id, u => u.LastLoginAtUtc = at);

        var current = (await R.Users.GetByIdAsync(jan.Id))!;
        Assert.Equal((false, "nowy", at), (current.IsActive, current.SecurityStamp, current.LastLoginAtUtc));
        Assert.True(stale.IsActive); // kopia sprzed zmiany niczego nie nadpisała
    }

    [Fact]
    public async Task Users_with_duplicate_user_name_are_rejected()
    {
        await R.Users.AddAsync(NewUser("jan"));
        await Assert.ThrowsAnyAsync<Exception>(() => R.Users.AddAsync(NewUser("jan")));
        Assert.Equal(1, await R.Users.CountAsync());
    }

    [Fact]
    public async Task Shares_can_be_added_queried_and_deleted()
    {
        var owner = Guid.NewGuid();
        var grantee = Guid.NewGuid();
        var other = Guid.NewGuid();
        var all = new PortfolioShare { OwnerUserId = owner, GranteeUserId = grantee, IncludeRedFolder = true };
        var one = new PortfolioShare { OwnerUserId = owner, GranteeUserId = other };
        await R.Shares.AddAsync(all);
        await R.Shares.AddAsync(one);

        Assert.Equal(2, (await R.Shares.GetByOwnerAsync(owner)).Count);
        Assert.True(Assert.Single(await R.Shares.GetByGranteeAsync(grantee)).IncludeRedFolder);
        Assert.False(Assert.Single(await R.Shares.GetByGranteeAsync(other)).IncludeRedFolder);
        Assert.Empty(await R.Shares.GetByOwnerAsync(grantee));

        await R.Shares.DeleteAsync(all.Id);
        Assert.Equal(one.Id, Assert.Single(await R.Shares.GetByOwnerAsync(owner)).Id);
        Assert.Empty(await R.Shares.GetByGranteeAsync(grantee));
    }

    // ------------------------------------------------------------------ broker accounts

    [Fact]
    public async Task BrokerAccount_is_returned_with_cash_and_securities_accounts()
    {
        var owner = Guid.NewGuid();
        var account = NewAccount(owner, "XTB", 0, "USD", "EUR");
        account.AccountNumber = "PL 1234";
        account.OpenedOn = new DateOnly(2020, 5, 6);
        account.Wrapper = AccountWrapper.Ike;
        account.InstitutionContact = "infolinia 22 201 95 50";
        await R.Accounts.AddAsync(account);

        var loaded = await R.Accounts.GetByIdAsync(account.Id);
        Assert.NotNull(loaded);
        Assert.Equal("XTB", loaded.Name);
        Assert.Equal(owner, loaded.OwnerUserId);
        Assert.Equal("PL 1234", loaded.AccountNumber);
        Assert.Equal(new DateOnly(2020, 5, 6), loaded.OpenedOn);
        Assert.Equal(AccountWrapper.Ike, loaded.Wrapper);
        Assert.Equal("infolinia 22 201 95 50", loaded.InstitutionContact);
        Assert.Equal(["EUR", "PLN", "USD"], loaded.CashAccounts.Select(c => c.Currency).Order());
        Assert.All(loaded.CashAccounts, c => Assert.Equal(account.Id, c.BrokerAccountId));
        var sec = Assert.Single(loaded.SecuritiesAccounts);
        Assert.Equal(account.SecuritiesAccounts[0].Id, sec.Id);
        Assert.Equal(account.CashAccounts.First(c => c.Currency == "PLN").Id, sec.DefaultCashAccountId);
        Assert.Null(await R.Accounts.GetByIdAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task BrokerAccount_update_synchronizes_sub_accounts()
    {
        var account = NewAccount(Guid.NewGuid(), "mBank", 0, "USD");
        await R.Accounts.AddAsync(account);
        var plnId = account.CashAccounts.First(c => c.Currency == "PLN").Id;
        var usdId = account.CashAccounts.First(c => c.Currency == "USD").Id;

        var edited = (await R.Accounts.GetByIdAsync(account.Id))!;
        edited.Name = "mBank eMakler";
        edited.Description = "Konto główne";
        edited.IsArchived = true;
        edited.WithholdsTax = true;
        var eur = edited.AddCashAccount("EUR", "Euro");
        edited.CashAccounts.First(c => c.Id == plnId).Name = "Złotówki";
        edited.CashAccounts.RemoveAll(c => c.Id == usdId);
        var sec2 = edited.AddSecuritiesAccount("IKE papiery", eur.Id);
        await R.Accounts.UpdateAsync(edited);

        var reloaded = (await R.Accounts.GetByIdAsync(account.Id))!;
        Assert.Equal("mBank eMakler", reloaded.Name);
        Assert.Equal("Konto główne", reloaded.Description);
        Assert.True(reloaded.IsArchived);
        Assert.True(reloaded.WithholdsTax);
        Assert.Null(account.WithholdsTax);
        Assert.Equal(2, reloaded.CashAccounts.Count);
        Assert.Equal("Złotówki", reloaded.CashAccounts.Single(c => c.Id == plnId).Name);
        var eurLoaded = reloaded.CashAccounts.Single(c => c.Id == eur.Id);
        Assert.Equal("EUR", eurLoaded.Currency);
        Assert.Equal("Euro", eurLoaded.Name);
        Assert.Equal(account.Id, eurLoaded.BrokerAccountId);
        Assert.DoesNotContain(reloaded.CashAccounts, c => c.Id == usdId);
        Assert.Equal(2, reloaded.SecuritiesAccounts.Count);
        Assert.Equal(eur.Id, reloaded.SecuritiesAccounts.Single(s => s.Id == sec2.Id).DefaultCashAccountId);

        // Kolejna aktualizacja na świeżo wczytanym obiekcie (np. usunięcie dodanego rachunku papierów).
        reloaded.SecuritiesAccounts.RemoveAll(s => s.Id == sec2.Id);
        await R.Accounts.UpdateAsync(reloaded);
        Assert.Single((await R.Accounts.GetByIdAsync(account.Id))!.SecuritiesAccounts);
    }

    [Fact]
    public async Task BrokerAccounts_can_be_queried_by_owner_ids_and_deleted()
    {
        var owner = Guid.NewGuid();
        var b = NewAccount(owner, "B", 2);
        var a = NewAccount(owner, "A", 1);
        var foreign = NewAccount(Guid.NewGuid(), "Obce", 0);
        await R.Accounts.AddAsync(b);
        await R.Accounts.AddAsync(a);
        await R.Accounts.AddAsync(foreign);

        Assert.Equal(["A", "B"], (await R.Accounts.GetByOwnerAsync(owner)).Select(x => x.Name));
        Assert.Equal(["A", "Obce"], (await R.Accounts.GetByIdsAsync([a.Id, foreign.Id])).Select(x => x.Name).Order());
        Assert.Equal(3, (await R.Accounts.GetAllAsync()).Count);
        Assert.Empty(await R.Accounts.GetByIdsAsync([Guid.NewGuid()]));

        await R.Accounts.DeleteAsync(a.Id);
        Assert.Null(await R.Accounts.GetByIdAsync(a.Id));
        Assert.Equal(["B"], (await R.Accounts.GetByOwnerAsync(owner)).Select(x => x.Name));
        await R.Accounts.DeleteAsync(Guid.NewGuid()); // brak konta - bez błędu
        Assert.Equal(2, (await R.Accounts.GetAllAsync()).Count);
    }

    // ------------------------------------------------------------------ transactions

    [Fact]
    public async Task Transactions_by_broker_accounts_include_those_where_account_is_the_counter_party()
    {
        var owner = Guid.NewGuid();
        var a = NewAccount(owner, "A");
        var b = NewAccount(owner, "B");
        var c = NewAccount(owner, "C");
        foreach (var acc in new[] { a, b, c })
        {
            await R.Accounts.AddAsync(acc);
        }

        var depA = Deposit(a, 1000, new DateTime(2025, 1, 2));
        var depB = Deposit(b, 500, new DateTime(2025, 1, 3));
        var depC = Deposit(c, 100, new DateTime(2025, 1, 3));
        var transfer = Transfer(a, b, 300, new DateTime(2025, 1, 4));
        await R.Transactions.AddRangeAsync([depA, depB, depC]);
        await R.Transactions.AddAsync(transfer);

        var forB = await R.Transactions.GetByBrokerAccountsAsync([b.Id]);
        Assert.Equal(new[] { depB.Id, transfer.Id }.Order(), forB.Select(t => t.Id).Order());
        var forA = await R.Transactions.GetByBrokerAccountsAsync([a.Id]);
        Assert.Equal(new[] { depA.Id, transfer.Id }.Order(), forA.Select(t => t.Id).Order());
        Assert.Equal(4, (await R.Transactions.GetByBrokerAccountsAsync([a.Id, b.Id, c.Id])).Count);
        Assert.Empty(await R.Transactions.GetByBrokerAccountsAsync([Guid.NewGuid()]));

        var loaded = forB.Single(t => t.Id == transfer.Id);
        Assert.Equal(TransactionType.CashTransfer, loaded.Type);
        Assert.Equal(b.CashAccounts[0].Id, loaded.CounterCashAccountId);
        Assert.Equal(300m, loaded.CounterAmount);
        Assert.Equal("PLN", loaded.CounterCurrency);
    }

    [Fact]
    public async Task Transactions_expose_external_ids_and_instruments_in_use()
    {
        var owner = Guid.NewGuid();
        var a = NewAccount(owner, "A");
        var b = NewAccount(owner, "B");
        await R.Accounts.AddAsync(a);
        await R.Accounts.AddAsync(b);
        var pkn = NewInstrument("PKN", "PKN.WA", "WSE");
        var cdr = NewInstrument("CDR", "CDR.WA", "WSE");
        var unused = NewInstrument("KGH");
        foreach (var i in new[] { pkn, cdr, unused })
        {
            await R.Instruments.AddAsync(i);
        }

        await R.Transactions.AddRangeAsync(
        [
            Deposit(a, 1000, new DateTime(2025, 1, 2), "csv:1"),
            Deposit(a, 1000, new DateTime(2025, 1, 3), "csv:2"),
            Deposit(a, 1000, new DateTime(2025, 1, 3)),
            Deposit(b, 1000, new DateTime(2025, 1, 3), "csv:3"),
            Buy(a, pkn, 1, 60, new DateTime(2025, 1, 5)),
            Buy(a, pkn, 2, 61, new DateTime(2025, 1, 6)),
            Buy(b, cdr, 3, 120, new DateTime(2025, 1, 6)),
        ]);

        var idsA = await R.Transactions.GetExternalIdsAsync(a.Id);
        Assert.Equal(["csv:1", "csv:2"], idsA.Order());
        Assert.Contains("csv:3", await R.Transactions.GetExternalIdsAsync(b.Id));
        Assert.Empty(await R.Transactions.GetExternalIdsAsync(Guid.NewGuid()));

        Assert.Equal(new[] { pkn.Id, cdr.Id }.Order(), (await R.Transactions.GetInstrumentIdsInUseAsync()).Order());
        Assert.True(await R.Transactions.AnyForInstrumentAsync(cdr.Id));
        Assert.False(await R.Transactions.AnyForInstrumentAsync(unused.Id));

        // Walor powiązany (np. zamiana, wydzielenie) też blokuje usunięcie - klucz obcy przerwałby je po części.
        var related = Buy(a, pkn, 1, 60, new DateTime(2025, 1, 7));
        related.RelatedInstrumentId = unused.Id;
        await R.Transactions.AddRangeAsync([related]);
        Assert.True(await R.Transactions.AnyForInstrumentAsync(unused.Id));
    }

    [Fact]
    public async Task Transaction_can_be_read_updated_and_deleted()
    {
        var a = NewAccount(Guid.NewGuid(), "A");
        await R.Accounts.AddAsync(a);
        var pkn = NewInstrument("PKN");
        await R.Instruments.AddAsync(pkn);
        var buy = Buy(a, pkn, 10, 62.3m, new DateTime(2025, 3, 4, 10, 15, 0));
        buy.Fee = 3.11m;
        buy.SettlementDate = new DateOnly(2025, 3, 6);
        buy.Note = "pierwszy zakup";
        buy.Source = "Manual";
        await R.Transactions.AddAsync(buy);

        var loaded = await R.Transactions.GetByIdAsync(buy.Id);
        Assert.NotNull(loaded);
        Assert.Equal(TransactionType.Buy, loaded.Type);
        Assert.Equal(new DateTime(2025, 3, 4, 10, 15, 0), loaded.Date);
        Assert.Equal(new DateOnly(2025, 3, 6), loaded.SettlementDate);
        Assert.Equal(10m, loaded.Quantity);
        Assert.Equal(62.3m, loaded.Price);
        Assert.Equal(623m, loaded.GrossAmount);
        Assert.Equal(3.11m, loaded.Fee);
        Assert.Equal(pkn.Id, loaded.InstrumentId);
        Assert.Equal(a.SecuritiesAccounts[0].Id, loaded.SecuritiesAccountId);
        Assert.Equal("pierwszy zakup", loaded.Note);

        loaded.Quantity = 12;
        loaded.GrossAmount = 747.6m;
        loaded.Note = "poprawka";
        loaded.SettlementDate = null;
        await R.Transactions.UpdateAsync(loaded);
        var updated = await R.Transactions.GetByIdAsync(buy.Id);
        Assert.NotNull(updated);
        Assert.Equal(12m, updated.Quantity);
        Assert.Equal(747.6m, updated.GrossAmount);
        Assert.Equal("poprawka", updated.Note);
        Assert.Null(updated.SettlementDate);

        await R.Transactions.DeleteAsync(buy.Id);
        Assert.Null(await R.Transactions.GetByIdAsync(buy.Id));
        Assert.Empty(await R.Transactions.GetByBrokerAccountsAsync([a.Id]));
    }

    [Fact]
    public async Task Institutions_belong_to_their_owner_and_are_updated_in_place()
    {
        var (jan, ola) = (Guid.NewGuid(), Guid.NewGuid());
        var mbank = new Institution { OwnerUserId = jan, Name = "mBank", Kind = InstitutionKind.Bank };
        await R.Institutions.UpsertAsync(mbank);
        await R.Institutions.UpsertAsync(new Institution { OwnerUserId = ola, Name = "XTB", Kind = InstitutionKind.Broker });

        mbank.Contact = "801 300 800";
        await R.Institutions.UpsertAsync(mbank);
        await R.Institutions.DeleteAsync(ola, mbank.Id); // cudza - bez skutku

        var own = Assert.Single(await R.Institutions.GetByOwnerAsync(jan));
        Assert.Equal((mbank.Id, "mBank", "801 300 800"), (own.Id, own.Name, own.Contact));
        await R.Institutions.DeleteAsync(jan, mbank.Id);
        Assert.Empty(await R.Institutions.GetByOwnerAsync(jan));
        Assert.Single(await R.Institutions.GetByOwnerAsync(ola));
    }

    [Fact]
    public async Task Logo_source_is_read_without_the_image()
    {
        var pkn = NewInstrument("PKN", "PKN.WA");
        await R.Instruments.AddAsync(pkn);
        Assert.Null(await R.Logos.GetSourceAsync(pkn.Id));

        await R.Logos.SaveAsync(new InstrumentLogo { InstrumentId = pkn.Id, ContentType = "image/png", Data = [1, 2, 3], Source = "generated", FetchedAtUtc = DateTime.UtcNow });

        Assert.Equal("generated", await R.Logos.GetSourceAsync(pkn.Id));
        Assert.Equal("generated", (await R.Logos.GetSourcesAsync())[pkn.Id]);
    }

    [Fact]
    public async Task Transactions_can_be_deleted_by_import_batch_and_by_broker_account()
    {
        var owner = Guid.NewGuid();
        var a = NewAccount(owner, "A");
        var b = NewAccount(owner, "B");
        await R.Accounts.AddAsync(a);
        await R.Accounts.AddAsync(b);
        var batch = await SavedBatchAsync(owner, a.Id);
        var otherBatch = await SavedBatchAsync(owner, a.Id);
        var transferToA = Transfer(b, a, 50, new DateTime(2025, 2, 1));
        await R.Transactions.AddRangeAsync(
        [
            Deposit(a, 1, new DateTime(2025, 1, 2), "x1", batch),
            Deposit(a, 2, new DateTime(2025, 1, 2), "x2", batch),
            Deposit(b, 3, new DateTime(2025, 1, 2), "x3", batch),
            Deposit(a, 4, new DateTime(2025, 1, 2), "y1", otherBatch),
            Deposit(a, 5, new DateTime(2025, 1, 3)),
            Deposit(b, 6, new DateTime(2025, 1, 3)),
            transferToA,
        ]);

        Assert.Equal(3, await R.Transactions.DeleteByImportBatchAsync(batch));
        Assert.Equal(0, await R.Transactions.DeleteByImportBatchAsync(batch));
        Assert.Equal(new[] { 4m, 5m, 50m }, (await R.Transactions.GetByBrokerAccountsAsync([a.Id])).Select(t => t.GrossAmount).Order());

        // Usuwane są tylko operacje, których konto jest właścicielem - przelew z B na A zostaje.
        Assert.Equal(2, await R.Transactions.DeleteByBrokerAccountAsync(a.Id));
        var remaining = await R.Transactions.GetByBrokerAccountsAsync([a.Id, b.Id]);
        Assert.Equal(new[] { 6m, 50m }, remaining.Select(t => t.GrossAmount).Order());
        Assert.Contains(remaining, t => t.Id == transferToA.Id);
    }

    [Fact]
    public async Task Transaction_changes_are_applied_together_or_not_at_all()
    {
        var owner = Guid.NewGuid();
        var a = NewAccount(owner, "A");
        await R.Accounts.AddAsync(a);
        var kept = Deposit(a, 1, new DateTime(2025, 1, 2), "x1");
        var removed = Deposit(a, 2, new DateTime(2025, 1, 2), "x2");
        await R.Transactions.AddRangeAsync([kept, removed]);

        kept.GrossAmount = 10;
        await R.Transactions.ApplyChangesAsync([removed.Id], [kept], [Deposit(a, 3, new DateTime(2025, 1, 3), "x3")]);
        Assert.Equal(new[] { 3m, 10m }, (await R.Transactions.GetByBrokerAccountsAsync([a.Id])).Select(t => t.GrossAmount).Order());

        // Zmiana operacji, której nie ma: nie zapisuje się nic - także usunięcie i dodanie z tego samego wywołania.
        await Assert.ThrowsAnyAsync<Exception>(() => R.Transactions.ApplyChangesAsync([kept.Id], [Deposit(a, 4, new DateTime(2025, 1, 4))],
            [Deposit(a, 5, new DateTime(2025, 1, 5))]));
        Assert.Equal(new[] { 3m, 10m }, (await R.Transactions.GetByBrokerAccountsAsync([a.Id])).Select(t => t.GrossAmount).Order());
    }

    [Fact]
    public async Task ImportBatches_can_be_added_listed_and_deleted()
    {
        var owner = Guid.NewGuid();
        var account = NewAccount(owner, "A");
        await R.Accounts.AddAsync(account);
        var older = new ImportBatch
        {
            OwnerUserId = owner, BrokerAccountId = account.Id, Source = "CSV", FileName = "a.csv", TransactionCount = 3,
            ImportedAtUtc = new DateTime(2025, 1, 1, 8, 0, 0, DateTimeKind.Utc), ReplacedTransactions = """{"Deleted":[],"Updated":[]}""",
        };
        var newer = new ImportBatch
        {
            OwnerUserId = owner, BrokerAccountId = account.Id, Source = "Portfolio Performance", FileName = "b.xml", TransactionCount = 7,
            ImportedAtUtc = new DateTime(2025, 6, 1, 8, 0, 0, DateTimeKind.Utc),
        };
        await R.Batches.AddAsync(older);
        await R.Batches.AddAsync(newer);
        await R.Batches.AddAsync(new ImportBatch { OwnerUserId = Guid.NewGuid(), BrokerAccountId = account.Id, FileName = "c.csv" });

        Assert.Equal(["b.xml", "a.csv"], (await R.Batches.GetByOwnerAsync(owner)).Select(b => b.FileName));
        var loaded = await R.Batches.GetByIdAsync(older.Id);
        Assert.NotNull(loaded);
        Assert.Equal(3, loaded.TransactionCount);
        Assert.Equal(older.BrokerAccountId, loaded.BrokerAccountId);
        Assert.Equal("CSV", loaded.Source);
        Assert.Equal(older.ReplacedTransactions, loaded.ReplacedTransactions);

        await R.Batches.DeleteAsync(older.Id);
        Assert.Null(await R.Batches.GetByIdAsync(older.Id));
        Assert.Single(await R.Batches.GetByOwnerAsync(owner));
    }

    // ------------------------------------------------------------------ instruments

    [Fact]
    public async Task Deleting_an_instrument_takes_its_data_along_but_not_while_operations_point_at_it()
    {
        // Klucze obce: dane waloru znikają razem z nim, operacje blokują usunięcie, seria obligacji traci tylko powiązanie.
        var owner = Guid.NewGuid();
        var account = NewAccount(owner, "A");
        await R.Accounts.AddAsync(account);
        var traded = NewInstrument("PKN", "PKN.WA");
        var bond = NewInstrument("EDO0435");
        await R.Instruments.AddAsync(traded);
        await R.Instruments.AddAsync(bond);
        var buy = Deposit(account, 100m, new DateTime(2025, 1, 2));
        buy.InstrumentId = traded.Id;
        await R.Transactions.AddRangeAsync([buy]);
        var day = new DateOnly(2025, 1, 2);
        await R.Prices.UpsertAsync([new PricePoint { InstrumentId = traded.Id, Date = day, Close = 60m }, new PricePoint { InstrumentId = bond.Id, Date = day, Close = 100m }]);
        await R.Logos.SaveAsync(new InstrumentLogo { InstrumentId = bond.Id, Data = [1], Source = "test" });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = owner, InstrumentId = bond.Id });
        await R.BondSeries.UpsertAsync(new TreasuryBondSeries { Series = "EDO0435", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.55m, Margin = 1.5m, InstrumentId = bond.Id });

        await Assert.ThrowsAnyAsync<Exception>(() => R.Instruments.DeleteAsync(traded.Id));
        await R.Instruments.DeleteAsync(bond.Id);

        Assert.NotNull(await R.Instruments.GetByIdAsync(traded.Id));
        Assert.Single(await R.Prices.GetAsync(traded.Id));
        Assert.Empty(await R.Prices.GetAsync(bond.Id));
        Assert.Null(await R.Logos.GetAsync(bond.Id));
        Assert.Empty(await R.Watchlist.GetByUserAsync(owner));
        Assert.Null((await R.BondSeries.GetBySeriesAsync("EDO0435"))!.InstrumentId);
    }

    [Fact]
    public async Task A_deleted_bank_account_takes_its_operations_along_and_leaves_the_red_folder_entry_without_the_link()
    {
        var owner = Guid.NewGuid();
        var bank = new BankAccount { OwnerUserId = owner, Name = "Konto", Bank = BankKind.MBank };
        await R.Bank.UpsertAccountAsync(bank);
        await R.Bank.AddTransactionsAsync([new BankTransaction { OwnerUserId = owner, BankAccountId = bank.Id, Date = new DateOnly(2026, 9, 1), Amount = -10m,
            Description = "Zakupy", ExternalId = "z1" }]);
        var entry = new RedFolderEntry { OwnerUserId = owner, Category = RedFolderCategory.BankAccount, Title = "Konto w mBanku", BankAccountId = bank.Id };
        await R.RedFolder.AddAsync(entry);

        await R.Bank.DeleteAccountAsync(bank.Id);

        Assert.Empty(await R.Bank.GetTransactionsAsync(owner));
        Assert.Null((await R.RedFolder.GetByIdAsync(entry.Id))!.BankAccountId);
    }


    [Fact]
    public async Task Instruments_can_be_found_by_quote_symbol_symbol_exchange_and_isin()
    {
        var pknWse = NewInstrument("PKN", "PKN.WA", "WSE", "PLPKN0000018", "Orlen SA");
        pknWse.CreatedAtUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var pknOther = NewInstrument("PKN", null, "GER", null, "Orlen (Frankfurt)", "EUR");
        pknOther.CreatedAtUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var aapl = NewInstrument("AAPL", "AAPL", "NMS", "US0378331005", "Apple Inc.", "USD");
        await R.Instruments.AddAsync(pknOther);
        await R.Instruments.AddAsync(pknWse);
        await R.Instruments.AddAsync(aapl);

        Assert.Equal(pknWse.Id, (await R.Instruments.GetByQuoteSymbolAsync("pkn.wa"))?.Id);
        Assert.Equal(pknWse.Id, (await R.Instruments.GetByQuoteSymbolAsync(" PKN.WA "))?.Id);
        Assert.Null(await R.Instruments.GetByQuoteSymbolAsync("PKN"));

        Assert.Equal(pknWse.Id, (await R.Instruments.GetBySymbolAsync("pkn", "wse"))?.Id);
        Assert.Equal(pknOther.Id, (await R.Instruments.GetBySymbolAsync("PKN", "GER"))?.Id);
        Assert.Equal(pknWse.Id, (await R.Instruments.GetBySymbolAsync("PKN", null))?.Id); // najstarszy
        Assert.Null(await R.Instruments.GetBySymbolAsync("PKN", "NMS"));

        Assert.Equal(aapl.Id, (await R.Instruments.GetByIsinAsync("us0378331005"))?.Id);
        Assert.Null(await R.Instruments.GetByIsinAsync("XX0000000000"));

        Assert.Equal(["AAPL", "PKN", "PKN"], (await R.Instruments.GetAllAsync()).Select(i => i.Symbol));
        Assert.Equal(new[] { aapl.Id, pknOther.Id }.Order(), (await R.Instruments.GetByIdsAsync([aapl.Id, pknOther.Id])).Select(i => i.Id).Order());
        Assert.Equal("Apple Inc.", (await R.Instruments.GetByIdAsync(aapl.Id))?.Name);
    }

    [Fact]
    public async Task Merging_instruments_moves_operations_of_all_owners_and_records_an_alias_for_import_undo()
    {
        var jan = NewAccount(Guid.NewGuid(), "XTB");
        var ola = NewAccount(Guid.NewGuid(), "mBank");
        await R.Accounts.AddAsync(jan);
        await R.Accounts.AddAsync(ola);
        var duplicate = NewInstrument("CDR");
        var target = NewInstrument("CDR", "CDR.WA", "WSE");
        var other = NewInstrument("PKN", "PKN.WA", "WSE");
        foreach (var i in new[] { duplicate, target, other })
        {
            await R.Instruments.AddAsync(i);
        }

        var janBuy = Buy(jan, duplicate, 10, 250m, new DateTime(2025, 9, 2));
        var olaBuy = Buy(ola, duplicate, 5, 260m, new DateTime(2025, 9, 3));
        var conversion = Buy(ola, other, 1, 60m, new DateTime(2025, 9, 4));
        conversion.RelatedInstrumentId = duplicate.Id;
        var untouched = Buy(jan, other, 2, 60m, new DateTime(2025, 9, 5));
        await R.Transactions.AddRangeAsync([janBuy, olaBuy, conversion, untouched]);
        var snapshot = $"{{\"Deleted\":[{{\"InstrumentId\":\"{duplicate.Id}\"}}]}}";
        var batch = new ImportBatch { OwnerUserId = jan.OwnerUserId, BrokerAccountId = jan.Id, FileName = "a.csv", ReplacedTransactions = snapshot };
        await R.Batches.AddAsync(batch);

        Assert.Equal(2, await R.Transactions.ReassignInstrumentAsync(duplicate.Id, target.Id));

        var all = await R.Transactions.GetByBrokerAccountsAsync([jan.Id, ola.Id]);
        Assert.Equal(target.Id, all.Single(t => t.Id == janBuy.Id).InstrumentId);
        Assert.Equal(target.Id, all.Single(t => t.Id == olaBuy.Id).InstrumentId);
        Assert.Equal((other.Id, target.Id), (all.Single(t => t.Id == conversion.Id).InstrumentId, all.Single(t => t.Id == conversion.Id).RelatedInstrumentId));
        Assert.Equal(other.Id, all.Single(t => t.Id == untouched.Id).InstrumentId);
        Assert.False(await R.Transactions.AnyForInstrumentAsync(duplicate.Id));
        // Kopie operacji do wycofania importu bywają zaszyfrowane kluczami właścicieli - zostają bez zmian, a wycofanie użyje aliasu.
        Assert.Equal(snapshot, (await R.Batches.GetByIdAsync(batch.Id))!.ReplacedTransactions);
        Assert.Equal(target.Id, (await R.Transactions.GetInstrumentAliasesAsync())[duplicate.Id]);

        // Kolejne scalenie celu: wcześniejszy alias od razu wskazuje nowy cel (wycofanie nie musi przechodzić łańcucha).
        await R.Transactions.ReassignInstrumentAsync(target.Id, other.Id);
        var aliases = await R.Transactions.GetInstrumentAliasesAsync();
        Assert.Equal((other.Id, other.Id), (aliases[duplicate.Id], aliases[target.Id]));
    }

    [Fact]
    public async Task Merging_instruments_moves_watchlist_entries_without_duplicates()
    {
        Guid jan = Guid.NewGuid(), ola = Guid.NewGuid();
        Guid duplicate = await SavedInstrumentAsync(), target = await SavedInstrumentAsync(), wig = await SavedInstrumentAsync();
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = jan, InstrumentId = duplicate, Order = 1 });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = jan, InstrumentId = wig, Order = 0 });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = ola, InstrumentId = duplicate, Order = 0 });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = ola, InstrumentId = target, Order = 1 });

        await R.Watchlist.ReassignInstrumentAsync(duplicate, target);

        Assert.Equal([wig, target], (await R.Watchlist.GetByUserAsync(jan)).Select(w => w.InstrumentId));
        Assert.Equal([target], (await R.Watchlist.GetByUserAsync(ola)).Select(w => w.InstrumentId));
    }

    [Fact]
    public async Task Watchlists_are_private_per_user_ordered_and_without_duplicates()
    {
        Guid jan = Guid.NewGuid(), ola = Guid.NewGuid();
        Guid wig = await SavedInstrumentAsync(), usd = await SavedInstrumentAsync(), dax = await SavedInstrumentAsync();
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = jan, InstrumentId = wig, Order = 2 });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = jan, InstrumentId = usd, Order = 1 });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = ola, InstrumentId = dax, Order = 0 });
        await R.Watchlist.AddAsync(new WatchlistItem { UserId = ola, InstrumentId = wig, Order = 1 });

        Assert.Equal([usd, wig], (await R.Watchlist.GetByUserAsync(jan)).Select(w => w.InstrumentId));
        Assert.Equal([dax, wig], (await R.Watchlist.GetByUserAsync(ola)).Select(w => w.InstrumentId));
        Assert.Equal(new[] { wig, usd, dax }.Order(), (await R.Watchlist.GetWatchedInstrumentIdsAsync()).Order());

        await R.Watchlist.DeleteAsync(jan, wig);
        Assert.Equal([usd], (await R.Watchlist.GetByUserAsync(jan)).Select(w => w.InstrumentId));
        Assert.Equal(2, (await R.Watchlist.GetByUserAsync(ola)).Count); // lista innego użytkownika bez zmian

        await R.Watchlist.DeleteByInstrumentAsync(dax);
        Assert.Equal([wig], (await R.Watchlist.GetByUserAsync(ola)).Select(w => w.InstrumentId));
    }

    [Fact]
    public async Task Instruments_search_matches_symbol_name_and_isin_and_watched_are_ordered()
    {
        var pkn = NewInstrument("PKN", "PKN.WA", "WSE", "PLPKN0000018", "Orlen SA");
        var cdr = NewInstrument("CDR", "CDR.WA", "WSE", "PLOPTTC00011", "CD Projekt SA");
        var kgh = NewInstrument("KGH", "KGH.WA", "WSE", "PLKGHM000017", "KGHM Polska Miedz SA");
        var wig = NewInstrument("WIG20", "WIG20.WA", "WSE", null, "WIG20");
        wig.IsWatched = true;
        wig.WatchOrder = 2;
        var usd = NewInstrument("USD/PLN", "USDPLN=X", null, null, "Dolar");
        usd.IsWatched = true;
        usd.WatchOrder = 1;
        var dax = NewInstrument("DAX", "^GDAXI", null, null, "DAX");
        dax.IsWatched = true;
        dax.WatchOrder = 2;
        foreach (var i in new[] { pkn, cdr, kgh, wig, usd, dax })
        {
            await R.Instruments.AddAsync(i);
        }

        Assert.Equal(["PKN"], (await R.Instruments.SearchAsync("orlen", 10)).Select(i => i.Symbol));
        Assert.Equal(["CDR"], (await R.Instruments.SearchAsync("cd", 10)).Select(i => i.Symbol));
        Assert.Equal(["KGH"], (await R.Instruments.SearchAsync("kghm000", 10)).Select(i => i.Symbol));
        Assert.Equal(["CDR", "KGH", "PKN"], (await R.Instruments.SearchAsync(" sa ".Trim(), 10)).Select(i => i.Symbol));
        Assert.Equal(["CDR", "KGH"], (await R.Instruments.SearchAsync("SA", 2)).Select(i => i.Symbol));
        Assert.Equal(3, (await R.Instruments.SearchAsync(string.Empty, 3)).Count);
        Assert.Empty(await R.Instruments.SearchAsync("xyz", 10));

        Assert.Equal(["USD/PLN", "DAX", "WIG20"], (await R.Instruments.GetWatchedAsync()).Select(i => i.Symbol));
    }

    [Fact]
    public async Task Instruments_search_is_case_insensitive_for_polish_characters()
    {
        await R.Instruments.AddAsync(NewInstrument("KGH", "KGH.WA", "WSE", null, "KGHM Polska Miedź SA"));
        await R.Instruments.AddAsync(NewInstrument("ZAB", "ZAB.WA", "WSE", null, "Żabka Group"));

        Assert.Equal(["KGH"], (await R.Instruments.SearchAsync("miedź", 10)).Select(i => i.Symbol));
        Assert.Equal(["KGH"], (await R.Instruments.SearchAsync("Miedź", 10)).Select(i => i.Symbol));
        Assert.Equal(["ZAB"], (await R.Instruments.SearchAsync("żabka", 10)).Select(i => i.Symbol));
    }

    [Fact]
    public async Task Instruments_can_be_updated_one_by_one_in_bulk_and_deleted()
    {
        var pkn = NewInstrument("PKN", "PKN.WA");
        var cdr = NewInstrument("CDR", "CDR.WA");
        await R.Instruments.AddAsync(pkn);
        await R.Instruments.AddAsync(cdr);

        var loaded = (await R.Instruments.GetByIdAsync(pkn.Id))!;
        loaded.Country = "PL";
        loaded.LogoCheckedAtUtc = new DateTime(2025, 10, 14, 8, 0, 0, DateTimeKind.Utc);
        loaded.HistoryLoadedUntil = new DateOnly(2025, 10, 14);
        await R.Instruments.UpdateAsync(loaded);
        var afterSingle = (await R.Instruments.GetByIdAsync(pkn.Id))!;
        Assert.Equal("PL", afterSingle.Country);
        Assert.NotNull(afterSingle.LogoCheckedAtUtc);
        Assert.Equal(new DateOnly(2025, 10, 14), afterSingle.HistoryLoadedUntil);

        var all = await R.Instruments.GetAllAsync();
        var quoteTime = new DateTime(2025, 10, 15, 9, 0, 0, DateTimeKind.Utc);
        foreach (var i in all)
        {
            i.LastPrice = i.Symbol == "PKN" ? 64.12m : 250.5m;
            i.PreviousClose = 60m;
            i.Volume = 12345;
            i.QuoteUpdatedAtUtc = quoteTime;
        }

        await R.Instruments.UpdateRangeAsync(all);
        var refreshed = await R.Instruments.GetAllAsync();
        Assert.Equal(64.12m, refreshed.Single(i => i.Symbol == "PKN").LastPrice);
        Assert.Equal(250.5m, refreshed.Single(i => i.Symbol == "CDR").LastPrice);
        Assert.All(refreshed, i => Assert.Equal(quoteTime, i.QuoteUpdatedAtUtc));
        Assert.All(refreshed, i => Assert.Equal(12345L, i.Volume));
        Assert.Equal("PL", refreshed.Single(i => i.Symbol == "PKN").Country); // poprzednia zmiana zachowana

        await R.Instruments.DeleteAsync(cdr.Id);
        Assert.Null(await R.Instruments.GetByIdAsync(cdr.Id));
        Assert.Single(await R.Instruments.GetAllAsync());
    }

    [Fact]
    public async Task Patch_changes_only_given_fields_on_current_state_and_keeps_concurrent_edits()
    {
        var etf = NewInstrument("V80A", "V80A.DE", "GER");
        await R.Instruments.AddAsync(etf);
        var stale = (await R.Instruments.GetByIdAsync(etf.Id))!; // np. odświeżanie notowań odczytało rekord przed importem

        var fresh = (await R.Instruments.GetByIdAsync(etf.Id))!;
        fresh.Isin = "IE00BMVB5R75"; // import dopisał ISIN w międzyczasie
        await R.Instruments.UpdateAsync(fresh);

        stale.LastPrice = 44.23m;
        await R.Instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [etf.Id] = i => i.LastPrice = stale.LastPrice, [Guid.NewGuid()] = _ => { } });

        var saved = (await R.Instruments.GetByIdAsync(etf.Id))!;
        Assert.Equal(("IE00BMVB5R75", 44.23m), (saved.Isin, saved.LastPrice));
    }

    // ------------------------------------------------------------------ market data

    [Fact]
    public async Task PriceHistory_upsert_inserts_new_days_and_updates_existing_ones()
    {
        var id = await SavedInstrumentAsync();
        await R.Prices.UpsertAsync(
        [
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 2), Close = 10m, Open = 9.5m, High = 10.5m, Low = 9m, Volume = 100 },
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 3), Close = 11m },
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 6), Close = 12m },
        ]);

        await R.Prices.UpsertAsync(
        [
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 2), Close = 10.25m, Volume = 150 },
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 7), Close = 13m },
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 8), Close = 13.5m },
            new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 8), Close = 14m }, // duplikat w paczce - wygrywa ostatni
        ]);

        var all = await R.Prices.GetAsync(id);
        Assert.Equal(5, all.Count);
        Assert.Equal(all.Select(p => p.Date).Order(), all.Select(p => p.Date));
        var first = all[0];
        Assert.Equal(10.25m, first.Close);
        Assert.Equal(9.5m, first.Open); // brak nowej wartości => stara zostaje
        Assert.Equal(10.5m, first.High);
        Assert.Equal(9m, first.Low);
        Assert.Equal(150L, first.Volume);
        Assert.Equal(14m, all[^1].Close);

        var range = await R.Prices.GetAsync(id, new DateOnly(2025, 1, 3), new DateOnly(2025, 1, 7));
        Assert.Equal([11m, 12m, 13m], range.Select(p => p.Close));
        Assert.Equal(new DateOnly(2025, 1, 8), await R.Prices.GetLastDateAsync(id));

        // Dzień z innego źródła zastępuje cały wiersz - pola starego źródła nie zostają pod nowym pochodzeniem.
        await R.Prices.UpsertAsync([new PricePoint { InstrumentId = id, Date = new DateOnly(2025, 1, 2), Close = 10.3m, Origin = DataOrigin.Hub }]);
        var hub = (await R.Prices.GetAsync(id, new DateOnly(2025, 1, 2), new DateOnly(2025, 1, 2))).Single();
        Assert.Equal((10.3m, DataOrigin.Hub, (decimal?)null, (decimal?)null, (long?)null), (hub.Close, hub.Origin, hub.Open, hub.High, hub.Volume));
    }

    [Fact]
    public async Task Parallel_upserts_of_the_same_new_days_all_succeed_without_losing_the_batch()
    {
        // Odświeżanie notowań i doczytanie historii zapisują ten sam dzisiejszy dzień równolegle - żaden zapis nie może przepaść.
        var shared = await SavedInstrumentAsync();
        var day = new DateOnly(2025, 5, 5);
        for (var round = 0; round < 3; round++)
        {
            var writers = Enumerable.Range(0, 6).Select(w => Task.Run(async () =>
            {
                var own = await SavedInstrumentAsync();
                await R.Prices.UpsertAsync(Enumerable.Range(0, 20)
                    .Select(i => new PricePoint { InstrumentId = shared, Date = day.AddDays(round * 20 + i), Close = 10m + w })
                    .Append(new PricePoint { InstrumentId = own, Date = day, Close = 1m })
                    .ToList());
                await R.Fx.UpsertAsync([new FxRate { Currency = "USD", Date = day.AddDays(round), Rate = 4m + w / 100m, TableNumber = "T" }]);
                await R.Settings.SetAsync($"Test.Round{round}", w.ToString(System.Globalization.CultureInfo.InvariantCulture));
                return own;
            })).ToList();

            var owners = await Task.WhenAll(writers);

            Assert.Equal((round + 1) * 20, (await R.Prices.GetAsync(shared)).Count);
            foreach (var own in owners)
            {
                Assert.Single(await R.Prices.GetAsync(own));
            }

            Assert.Single(await R.Fx.GetAsync(["USD"], day.AddDays(round), day.AddDays(round)));
            Assert.NotNull(await R.Settings.GetAsync($"Test.Round{round}"));
        }
    }

    [Fact]
    public async Task PriceHistory_for_many_instruments_last_date_and_delete()
    {
        var a = await SavedInstrumentAsync();
        var b = await SavedInstrumentAsync();
        var c = await SavedInstrumentAsync();
        await R.Prices.UpsertAsync(
        [
            new PricePoint { InstrumentId = a, Date = new DateOnly(2025, 1, 2), Close = 1m },
            new PricePoint { InstrumentId = a, Date = new DateOnly(2025, 2, 3), Close = 2m },
            new PricePoint { InstrumentId = b, Date = new DateOnly(2025, 1, 2), Close = 3m },
            new PricePoint { InstrumentId = b, Date = new DateOnly(2025, 3, 3), Close = 4m },
            new PricePoint { InstrumentId = c, Date = new DateOnly(2025, 3, 3), Close = 5m },
        ]);

        var map = await R.Prices.GetForInstrumentsAsync([a, b], new DateOnly(2025, 2, 1));
        Assert.Equal(2, map.Count);
        Assert.Equal([2m], map[a].Select(p => p.Close));
        Assert.Equal([4m], map[b].Select(p => p.Close));
        var full = await R.Prices.GetForInstrumentsAsync([a, b, c]);
        Assert.Equal([1m, 2m], full[a].Select(p => p.Close));
        Assert.Equal(3, full.Count);

        Assert.Equal(new DateOnly(2025, 3, 3), await R.Prices.GetLastDateAsync(b));
        Assert.Null(await R.Prices.GetLastDateAsync(Guid.NewGuid()));

        await R.Prices.DeleteForInstrumentAsync(a);
        Assert.Empty(await R.Prices.GetAsync(a));
        Assert.Null(await R.Prices.GetLastDateAsync(a));
        Assert.Equal(2, (await R.Prices.GetAsync(b)).Count);
    }

    [Fact]
    public async Task FxRates_upsert_query_range_and_latest()
    {
        await R.Fx.UpsertAsync(
        [
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 1, 2), Rate = 4.1012m, TableNumber = "001/A/NBP/2025" },
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 1, 3), Rate = 4.1219m, TableNumber = "002/A/NBP/2025" },
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 1, 6), Rate = 4.0950m },
            new FxRate { Currency = "EUR", Date = new DateOnly(2025, 1, 2), Rate = 4.2717m },
            new FxRate { Currency = "EUR", Date = new DateOnly(2025, 1, 3), Rate = 4.2741m },
        ]);
        await R.Fx.UpsertAsync(
        [
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 1, 3), Rate = 4.2000m, TableNumber = "002/A/NBP/2025 (korekta)" },
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 1, 7), Rate = 4.0800m },
        ]);

        var usd = await R.Fx.GetAsync(["USD"], new DateOnly(2025, 1, 3), new DateOnly(2025, 1, 6));
        Assert.Equal([4.2000m, 4.0950m], usd.OrderBy(r => r.Date).Select(r => r.Rate));
        Assert.Equal("002/A/NBP/2025 (korekta)", usd.Single(r => r.Date == new DateOnly(2025, 1, 3)).TableNumber);
        Assert.Equal(6, (await R.Fx.GetAsync(["USD", "EUR"], new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31))).Count);
        Assert.Empty(await R.Fx.GetAsync(["CHF"], new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31)));

        Assert.Equal((new DateOnly(2025, 1, 2), new DateOnly(2025, 1, 7)), await R.Fx.GetRangeAsync("USD"));
        Assert.Equal((new DateOnly(2025, 1, 2), new DateOnly(2025, 1, 3)), await R.Fx.GetRangeAsync("EUR"));
        Assert.Null(await R.Fx.GetRangeAsync("CHF"));

        var latest = (await R.Fx.GetLatestAsync()).OrderBy(r => r.Currency).ToList();
        Assert.Equal(["EUR", "USD"], latest.Select(r => r.Currency));
        Assert.Equal(new DateOnly(2025, 1, 3), latest[0].Date);
        Assert.Equal(4.2741m, latest[0].Rate);
        Assert.Equal(new DateOnly(2025, 1, 7), latest[1].Date);
        Assert.Equal(4.0800m, latest[1].Rate);
    }

    [Fact]
    public async Task Inflation_upsert_adds_new_months_and_overwrites_existing()
    {
        await R.Inflation.UpsertAsync(
        [
            new InflationRate { Year = 2025, Month = 6, CpiIndex = 104.1m },
            new InflationRate { Year = 2025, Month = 7, CpiIndex = 103.0m },
        ]);
        await R.Inflation.UpsertAsync(
        [
            new InflationRate { Year = 2025, Month = 7, CpiIndex = 103.1m },
            new InflationRate { Year = 2025, Month = 8, CpiIndex = 102.9m },
        ]);

        var all = (await R.Inflation.GetAllAsync()).OrderBy(r => r.Year * 100 + r.Month).ToList();
        Assert.Equal([104.1m, 103.1m, 102.9m], all.Select(r => r.CpiIndex));
        Assert.Equal([6, 7, 8], all.Select(r => r.Month));
    }

    [Fact]
    public async Task BondSeries_upsert_matches_existing_series_by_code()
    {
        var first = new TreasuryBondSeries
        {
            Series = "EDO0435", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.55m, Margin = 1.5m, EarlyRedemptionFee = 2m,
            Source = "Ręcznie", InstrumentId = await SavedInstrumentAsync("EDO0435"),
        };
        await R.BondSeries.UpsertAsync(first);
        await R.BondSeries.UpsertAsync(new TreasuryBondSeries { Series = "COI0928", BondType = TreasuryBondType.Coi, FirstPeriodRate = 6.2m, Margin = 1.5m });

        // Ten sam kod serii, nowy identyfikator (np. pobrany ponownie z oferty) - aktualizacja, nie duplikat.
        var again = new TreasuryBondSeries
        {
            Series = "EDO0435", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.80m, Margin = 2.0m, EarlyRedemptionFee = 3m,
            Source = "obligacjeskarbowe.pl",
        };
        await R.BondSeries.UpsertAsync(again);
        Assert.Equal(first.Id, again.Id);

        var all = await R.BondSeries.GetAllAsync();
        Assert.Equal(["COI0928", "EDO0435"], all.Select(s => s.Series));
        var edo = await R.BondSeries.GetBySeriesAsync("edo0435");
        Assert.NotNull(edo);
        Assert.Equal(first.Id, edo.Id);
        Assert.Equal(6.80m, edo.FirstPeriodRate);
        Assert.Equal(2.0m, edo.Margin);
        Assert.Equal(3m, edo.EarlyRedemptionFee);
        Assert.Equal("obligacjeskarbowe.pl", edo.Source);
        Assert.Equal(TreasuryBondType.Edo, edo.BondType);

        // Upsert po identyfikatorze (edycja istniejącego rekordu).
        edo.Margin = 1.75m;
        await R.BondSeries.UpsertAsync(edo);
        Assert.Equal(1.75m, (await R.BondSeries.GetBySeriesAsync("EDO0435"))?.Margin);
        Assert.Equal(2, (await R.BondSeries.GetAllAsync()).Count);

        await R.BondSeries.DeleteAsync(first.Id);
        Assert.Null(await R.BondSeries.GetBySeriesAsync("EDO0435"));
        Assert.Equal(["COI0928"], (await R.BondSeries.GetAllAsync()).Select(s => s.Series));
    }

    [Fact]
    public async Task Logo_can_be_saved_replaced_and_deleted()
    {
        var id = await SavedInstrumentAsync();
        Assert.Null(await R.Logos.GetAsync(id));
        await R.Logos.SaveAsync(new InstrumentLogo { InstrumentId = id, ContentType = "image/png", Data = [1, 2, 3], Source = "fmp" });
        var first = await R.Logos.GetAsync(id);
        Assert.NotNull(first);
        Assert.Equal([1, 2, 3], first.Data);
        Assert.Equal("image/png", first.ContentType);

        await R.Logos.SaveAsync(new InstrumentLogo { InstrumentId = id, ContentType = "image/svg+xml", Data = [9, 8], Source = "generated" });
        var replaced = await R.Logos.GetAsync(id);
        Assert.NotNull(replaced);
        Assert.Equal([9, 8], replaced.Data);
        Assert.Equal("image/svg+xml", replaced.ContentType);
        Assert.Equal("generated", replaced.Source);

        await R.Logos.DeleteAsync(id);
        Assert.Null(await R.Logos.GetAsync(id));
    }

    // ------------------------------------------------------------------ user data

    [Fact]
    public async Task RedFolder_entries_support_crud()
    {
        var owner = Guid.NewGuid();
        var entry = new RedFolderEntry
        {
            OwnerUserId = owner, Category = RedFolderCategory.Insurance, Title = "Polisa na życie", Institution = "PZU",
            Identifier = "POL-123", Amount = 200_000m, Currency = "PLN", Beneficiaries = "Żona", SortOrder = 1,
        };
        await R.RedFolder.AddAsync(entry);
        await R.RedFolder.AddAsync(new RedFolderEntry { OwnerUserId = owner, Category = RedFolderCategory.Contact, Title = "Notariusz" });
        await R.RedFolder.AddAsync(new RedFolderEntry { OwnerUserId = Guid.NewGuid(), Title = "Obcy" });

        Assert.Equal(2, (await R.RedFolder.GetByOwnerAsync(owner)).Count);
        var loaded = await R.RedFolder.GetByIdAsync(entry.Id);
        Assert.NotNull(loaded);
        Assert.Equal("Polisa na życie", loaded.Title);
        Assert.Equal(200_000m, loaded.Amount);
        Assert.Equal("Żona", loaded.Beneficiaries);

        loaded.Amount = 250_000m;
        loaded.Notes = "Aktualizacja sumy";
        await R.RedFolder.UpdateAsync(loaded);
        var updated = await R.RedFolder.GetByIdAsync(entry.Id);
        Assert.Equal(250_000m, updated?.Amount);
        Assert.Equal("Aktualizacja sumy", updated?.Notes);

        await R.RedFolder.DeleteAsync(entry.Id);
        Assert.Null(await R.RedFolder.GetByIdAsync(entry.Id));
        Assert.Single(await R.RedFolder.GetByOwnerAsync(owner));
    }

    [Fact]
    public async Task Treaty_rates_are_keyed_by_country_and_upsert_keeps_the_row()
    {
        await R.TreatyRates.UpsertAsync(new TaxTreatyRate { CountryCode = "US", DividendRate = 0.15m });
        await R.TreatyRates.UpsertAsync(new TaxTreatyRate { CountryCode = "GB", DividendRate = 0.10m, Note = "PID 20%" });
        var us = (await R.TreatyRates.GetAllAsync()).Single(r => r.CountryCode == "US");

        // Ten sam kraj z nowym Id - zastępuje wiersz (unikalny kod), Id zostaje dotychczasowe.
        var change = new TaxTreatyRate { CountryCode = "US", DividendRate = 0.30m, Note = "bez W-8BEN" };
        await R.TreatyRates.UpsertAsync(change);
        Assert.Equal(us.Id, change.Id);

        var list = await R.TreatyRates.GetAllAsync();
        Assert.Equal(["GB", "US"], list.Select(r => r.CountryCode));
        Assert.Equal(0.30m, list[1].DividendRate);
        Assert.Equal("bez W-8BEN", list[1].Note);
        Assert.Equal("PID 20%", list[0].Note);

        await R.TreatyRates.DeleteAsync("GB");
        Assert.Equal(["US"], (await R.TreatyRates.GetAllAsync()).Select(r => r.CountryCode));
    }

    [Fact]
    public async Task Valuation_keeps_one_fundamentals_row_per_instrument_and_private_assumptions_per_user()
    {
        var mu = await SavedInstrumentAsync("MU");
        var other = await SavedInstrumentAsync();
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        await R.Valuation.UpsertFundamentalsAsync(new InstrumentFundamentals { InstrumentId = mu, Symbol = "MU", Source = "Alpha Vantage", DataJson = "{}" });
        var refreshed = new InstrumentFundamentals { InstrumentId = mu, Symbol = "MU", Source = "Alpha Vantage", Error = "brak danych" };
        await R.Valuation.UpsertFundamentalsAsync(refreshed);
        var stored = await R.Valuation.GetFundamentalsAsync(mu);
        Assert.Equal((refreshed.Id, (string?)null, "brak danych"), (stored!.Id, stored.DataJson, stored.Error));

        await R.Valuation.UpsertAssumptionAsync(new TargetPriceAssumption { UserId = anna, InstrumentId = mu, PeMedian = 8m });
        await R.Valuation.UpsertAssumptionAsync(new TargetPriceAssumption { UserId = anna, InstrumentId = mu, PeMedian = 9.5m, PsHigh = 5m, Method = MultipleMethod.Median, HistoryYears = 5 });
        var annas = (await R.Valuation.GetAssumptionAsync(anna, mu))!;
        Assert.Equal((MultipleMethod.Median, 5), (annas.Method!.Value, annas.HistoryYears!.Value));
        await R.Valuation.UpsertAssumptionAsync(new TargetPriceAssumption { UserId = bartek, InstrumentId = mu, Eps = 200m });
        await R.Valuation.UpsertAssumptionAsync(new TargetPriceAssumption { UserId = bartek, InstrumentId = other, Eps = 3m });
        Assert.Equal((9.5m, 5m), ((await R.Valuation.GetAssumptionAsync(anna, mu))!.PeMedian, (await R.Valuation.GetAssumptionAsync(anna, mu))!.PsHigh));
        Assert.Null(await R.Valuation.GetAssumptionAsync(anna, other));

        // Scalenie MU → other: założenia Anny przechodzą, Bartek ma już własne na walorze docelowym - zostają tamte; dane duplikatu znikają.
        await R.Valuation.ReassignInstrumentAsync(mu, other);
        Assert.Equal(9.5m, (await R.Valuation.GetAssumptionAsync(anna, other))!.PeMedian);
        Assert.Equal(3m, (await R.Valuation.GetAssumptionAsync(bartek, other))!.Eps);
        Assert.Null(await R.Valuation.GetAssumptionAsync(bartek, mu));
        Assert.Null(await R.Valuation.GetFundamentalsAsync(mu));

        await R.Valuation.DeleteAssumptionAsync(anna, other);
        Assert.Null(await R.Valuation.GetAssumptionAsync(anna, other));
        await R.Valuation.UpsertFundamentalsAsync(new InstrumentFundamentals { InstrumentId = other, Symbol = "X", Source = "Alpha Vantage" });
        await R.Valuation.DeleteForInstrumentAsync(other);
        Assert.Null(await R.Valuation.GetAssumptionAsync(bartek, other));
        Assert.Null(await R.Valuation.GetFundamentalsAsync(other));
    }

    [Fact]
    public async Task Bank_accounts_keep_transactions_private_per_owner_and_delete_with_the_account()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var main = new BankAccount { OwnerUserId = anna, Name = "mBank - główne", Bank = BankKind.MBank, AccountNumber = "12345678" };
        var savings = new BankAccount { OwnerUserId = anna, Name = "Alior - oszczędności", Bank = BankKind.Alior };
        await R.Bank.UpsertAccountAsync(main);
        await R.Bank.UpsertAccountAsync(savings);
        await R.Bank.UpsertAccountAsync(new BankAccount { OwnerUserId = bartek, Name = "ZEN", Bank = BankKind.Zen });
        main.SourceKey = "Główne 1234 ... 5678";
        await R.Bank.UpsertAccountAsync(main);
        Assert.Equal(["Alior - oszczędności", "mBank - główne"], (await R.Bank.GetAccountsAsync(anna)).Select(a => a.Name));
        Assert.Equal("Główne 1234 ... 5678", (await R.Bank.GetAccountAsync(main.Id))!.SourceKey);

        var batch = Guid.NewGuid();
        await R.Bank.AddBatchAsync(new BankImportBatch { Id = batch, OwnerUserId = anna, FileName = "wyciag.csv", Format = "mBank" });
        var shop = new BankTransaction { OwnerUserId = anna, BankAccountId = main.Id, Date = new DateOnly(2026, 9, 3), Amount = -120.5m, AmountPln = -120.5m,
            Description = "Zakupy", ExternalId = "a1", ImportBatchId = batch };
        var salary = new BankTransaction { OwnerUserId = anna, BankAccountId = main.Id, Date = new DateOnly(2026, 9, 10), Amount = 8000m, AmountPln = 8000m,
            Description = "Wynagrodzenie", Kind = BankTransactionKind.Income, ExternalId = "a2", ImportBatchId = batch };
        var moved = new BankTransaction { OwnerUserId = anna, BankAccountId = savings.Id, Date = new DateOnly(2026, 9, 11), Amount = 1000m, AmountPln = 1000m,
            Description = "Przelew", Kind = BankTransactionKind.Income, ExternalId = "b1" };
        await R.Bank.AddTransactionsAsync([shop, salary, moved]);

        Assert.Equal(["b1", "a2", "a1"], (await R.Bank.GetTransactionsAsync(anna)).Select(t => t.ExternalId)); // od najnowszej
        Assert.Empty(await R.Bank.GetTransactionsAsync(bartek));
        Assert.Equal(new HashSet<string> { "a1", "a2" }, (await R.Bank.GetExternalIdsAsync(main.Id)).ToHashSet());

        await R.Bank.UpdateKindsAsync(new Dictionary<Guid, (BankTransactionKind, bool)> { [moved.Id] = (BankTransactionKind.Transfer, true) });
        var updated = (await R.Bank.GetTransactionsAsync(anna)).Single(t => t.Id == moved.Id);
        Assert.Equal((BankTransactionKind.Transfer, true), (updated.Kind, updated.KindSetByUser));

        Assert.Equal(0, await R.Bank.DeleteBatchAsync(bartek, batch)); // cudzej paczki nie usunie
        Assert.Equal(2, await R.Bank.DeleteBatchAsync(anna, batch));
        await R.Bank.DeleteAccountAsync(savings.Id);
        Assert.Empty(await R.Bank.GetTransactionsAsync(anna));
        Assert.Equal(["mBank - główne"], (await R.Bank.GetAccountsAsync(anna)).Select(a => a.Name));
    }

    [Fact]
    public async Task Bank_rules_import_history_and_operation_details_are_kept_per_owner()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var older = new BankRule { OwnerUserId = anna, Match = BankRuleMatch.CounterpartyAccount, Pattern = "27114020040000300201355387", Action = BankRuleAction.Transfer,
            Label = "Konto w innym banku", CreatedAtUtc = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc) };
        var newer = new BankRule { OwnerUserId = anna, Match = BankRuleMatch.Text, Pattern = "kino", Action = BankRuleAction.Excluded,
            CreatedAtUtc = new DateTime(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc) };
        await R.Bank.UpsertRuleAsync(older);
        await R.Bank.UpsertRuleAsync(newer);
        older.Action = BankRuleAction.Regular;
        await R.Bank.UpsertRuleAsync(older);
        Assert.Equal([("kino", BankRuleAction.Excluded), ("27114020040000300201355387", BankRuleAction.Regular)],
            (await R.Bank.GetRulesAsync(anna)).Select(r => (r.Pattern, r.Action))); // od najnowszej
        await R.Bank.DeleteRuleAsync(bartek, newer.Id); // cudzej reguły nie usunie
        await R.Bank.DeleteRuleAsync(anna, newer.Id);
        Assert.Equal("Konto w innym banku", Assert.Single(await R.Bank.GetRulesAsync(anna)).Label);
        Assert.Empty(await R.Bank.GetRulesAsync(bartek));

        var account = new BankAccount { OwnerUserId = anna, Name = "mBank", Bank = BankKind.MBank };
        await R.Bank.UpsertAccountAsync(account);
        var batch = new BankImportBatch { OwnerUserId = anna, FileName = "sierpien.csv, wrzesien.csv", Format = "mBank - lista operacji", Added = 1, Duplicates = 3,
            ImportedAtUtc = new DateTime(2026, 10, 3, 8, 0, 0, DateTimeKind.Utc) };
        await R.Bank.AddBatchAsync(batch);
        var dinner = new BankTransaction { OwnerUserId = anna, BankAccountId = account.Id, Date = new DateOnly(2026, 9, 3), Amount = -300m, AmountPln = -300m,
            Description = "Restauracja", ExternalId = "d1", ImportBatchId = batch.Id };
        await R.Bank.AddTransactionsAsync([dinner]);
        await R.Bank.UpdateDetailsAsync(dinner.Id, 200.5m, "Znajomi oddali gotówką");
        var stored = Assert.Single(await R.Bank.GetTransactionsAsync(anna));
        Assert.Equal((200.5m, "Znajomi oddali gotówką"), (stored.CoveredAmount!.Value, stored.Note));
        Assert.Equal(("sierpien.csv, wrzesien.csv", 3), (Assert.Single(await R.Bank.GetBatchesAsync(anna)).FileName, (await R.Bank.GetBatchesAsync(anna))[0].Duplicates));
        Assert.Empty(await R.Bank.GetBatchesAsync(bartek));

        Assert.Equal(1, await R.Bank.DeleteBatchAsync(anna, batch.Id)); // operacje i wpis w historii
        Assert.Empty(await R.Bank.GetBatchesAsync(anna));
        Assert.Empty(await R.Bank.GetTransactionsAsync(anna));
    }

    [Fact]
    public async Task Bank_categories_and_category_rules_are_kept_per_owner()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var garage = new BankCategory { OwnerUserId = anna, Name = "Garaż", Group = "Mieszkanie i media", Kind = BankCategoryKind.Expense };
        await R.Bank.UpsertCategoryAsync(garage);
        await R.Bank.UpsertCategoryAsync(new BankCategory { OwnerUserId = anna, Name = "Alimenty", Group = "Wpływy", Kind = BankCategoryKind.Income });
        garage.Name = "Garaż i komórka";
        await R.Bank.UpsertCategoryAsync(garage);
        Assert.Equal(["Alimenty", "Garaż i komórka"], (await R.Bank.GetCategoriesAsync(anna)).Select(c => c.Name));
        Assert.Empty(await R.Bank.GetCategoriesAsync(bartek));

        var rule = new BankCategoryRule { OwnerUserId = anna, Match = BankRuleMatch.Text, Pattern = "allegro", CategoryKey = "other.shopping" };
        await R.Bank.UpsertCategoryRuleAsync(rule);
        rule.CategoryKey = BudgetCategories.UserKey(garage.Id);
        await R.Bank.UpsertCategoryRuleAsync(rule);
        Assert.Equal(BudgetCategories.UserKey(garage.Id), Assert.Single(await R.Bank.GetCategoryRulesAsync(anna)).CategoryKey);

        var account = new BankAccount { OwnerUserId = anna, Name = "mBank", Bank = BankKind.MBank };
        await R.Bank.UpsertAccountAsync(account);
        var shop = new BankTransaction { OwnerUserId = anna, BankAccountId = account.Id, Date = new DateOnly(2026, 9, 3), Amount = -30m, AmountPln = -30m, Description = "Allegro", ExternalId = "a" };
        await R.Bank.AddTransactionsAsync([shop]);
        await R.Bank.UpdateCategoriesAsync(new Dictionary<Guid, (string?, bool)> { [shop.Id] = (rule.CategoryKey, true) });
        var stored = Assert.Single(await R.Bank.GetTransactionsAsync(anna));
        Assert.Equal((rule.CategoryKey, true), (stored.CategoryKey, stored.CategorySetByUser));
        account.DeletedExternalIds = "x1\nx2";
        await R.Bank.UpsertAccountAsync(account);
        Assert.Equal("x1\nx2", (await R.Bank.GetAccountAsync(account.Id))!.DeletedExternalIds);
        Assert.False(await R.Bank.DeleteTransactionAsync(bartek, shop.Id)); // cudzej operacji nie usunie
        Assert.True(await R.Bank.DeleteTransactionAsync(anna, shop.Id));
        Assert.Empty(await R.Bank.GetTransactionsAsync(anna));

        await R.Bank.DeleteCategoryRuleAsync(bartek, rule.Id); // cudzej nie usunie
        await R.Bank.DeleteCategoryAsync(bartek, garage.Id);
        Assert.Single(await R.Bank.GetCategoryRulesAsync(anna));
        await R.Bank.DeleteCategoryRuleAsync(anna, rule.Id);
        await R.Bank.DeleteCategoryAsync(anna, garage.Id);
        Assert.Empty(await R.Bank.GetCategoryRulesAsync(anna));
        Assert.Equal("Alimenty", Assert.Single(await R.Bank.GetCategoriesAsync(anna)).Name);
    }

    [Fact]
    public async Task Utility_meters_and_readings_are_kept_per_owner_and_deleted_with_the_meter()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var gas = new UtilityMeter { OwnerUserId = anna, Name = "Gaz", Medium = UtilityMedium.Gas, Unit = "m³", SortOrder = 1 };
        var power = new UtilityMeter { OwnerUserId = anna, Name = "Prąd dzień", Medium = UtilityMedium.Electricity, Unit = "kWh", SortOrder = 0 };
        await R.Utility.UpsertMeterAsync(gas);
        await R.Utility.UpsertMeterAsync(power);
        gas.Role = UtilityMeterRole.SubMeter;
        await R.Utility.UpsertMeterAsync(gas);
        var pv = new UtilityMeter { OwnerUserId = anna, Name = "Prąd oddany", Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Export, BalanceMeterId = power.Id,
            NetMeteringRatio = 0.7m, SortOrder = 5 };
        await R.Utility.UpsertMeterAsync(pv);
        Assert.Equal((power.Id, 0.7m), ((await R.Utility.GetMetersAsync(anna)).Single(m => m.Id == pv.Id).BalanceMeterId, (await R.Utility.GetMetersAsync(anna)).Single(m => m.Id == pv.Id).NetMeteringRatio!.Value));
        await R.Utility.DeleteMeterAsync(anna, pv.Id);
        Assert.Equal([("Prąd dzień", UtilityMeterRole.Consumption), ("Gaz", UtilityMeterRole.SubMeter)], (await R.Utility.GetMetersAsync(anna)).Select(m => (m.Name, m.Role)));
        Assert.Empty(await R.Utility.GetMetersAsync(bartek));

        var first = new UtilityReading { OwnerUserId = anna, MeterId = gas.Id, Date = new DateOnly(2025, 12, 31), Value = 1600.5m, NewMeterValue = 20m, Note = "wymiana" };
        var second = new UtilityReading { OwnerUserId = anna, MeterId = gas.Id, Date = new DateOnly(2024, 12, 31), Value = 1000m };
        var other = new UtilityReading { OwnerUserId = anna, MeterId = power.Id, Date = new DateOnly(2024, 12, 31), Value = 5000m };
        await R.Utility.UpsertReadingsAsync([first, second, other]);
        second.Value = 1001m;
        await R.Utility.UpsertReadingsAsync([second]);
        var stored = await R.Utility.GetReadingsAsync(anna);
        Assert.Equal([1001m, 5000m, 1600.5m], stored.OrderBy(r => r.Date).ThenBy(r => r.Value).Select(r => r.Value));
        Assert.Equal((20m, "wymiana"), (stored.Single(r => r.Id == first.Id).NewMeterValue!.Value, stored.Single(r => r.Id == first.Id).Note));

        await R.Utility.DeleteReadingAsync(bartek, other.Id); // cudzego nie usunie
        await R.Utility.DeleteReadingAsync(anna, other.Id);
        await R.Utility.DeleteMeterAsync(anna, gas.Id);
        Assert.Empty(await R.Utility.GetReadingsAsync(anna));
        Assert.Equal("Prąd dzień", Assert.Single(await R.Utility.GetMetersAsync(anna)).Name);
    }

    [Fact]
    public async Task Refund_links_are_saved_on_bank_transactions()
    {
        var anna = Guid.NewGuid();
        var account = new BankAccount { OwnerUserId = anna, Name = "ZEN", Currency = "EUR" };
        await R.Bank.UpsertAccountAsync(account);
        var purchase = new BankTransaction { OwnerUserId = anna, BankAccountId = account.Id, Date = new DateOnly(2026, 9, 4), Amount = -588.38m, Currency = "EUR", Description = "Amazon", ExternalId = "a" };
        var refund = new BankTransaction { OwnerUserId = anna, BankAccountId = account.Id, Date = new DateOnly(2026, 11, 2), Amount = 588.38m, Currency = "EUR", Description = "Refund Amazon", ExternalId = "b" };
        await R.Bank.AddTransactionsAsync([purchase, refund]);

        await R.Bank.UpdateRefundsAsync(new Dictionary<Guid, (Guid?, decimal?)> { [refund.Id] = (purchase.Id, null), [purchase.Id] = (null, 588.38m) });

        var stored = (await R.Bank.GetTransactionsAsync(anna)).ToDictionary(t => t.Id);
        Assert.Equal((purchase.Id, (decimal?)null), (stored[refund.Id].RefundOfId!.Value, stored[refund.Id].RefundedAmount));
        Assert.Equal(((Guid?)null, 588.38m), (stored[purchase.Id].RefundOfId, stored[purchase.Id].RefundedAmount!.Value));
    }

    [Fact]
    public async Task Red_folder_alerts_find_links_by_token_hash_and_keep_people_and_events_per_owner()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var alert = new RedFolderAlert { OwnerUserId = anna, Enabled = true, InactivityDays = 45, Delivery = RedFolderDelivery.Attachment, CheckInTokenHash = "abc" };
        await R.RedFolderAlerts.UpsertAlertAsync(alert);
        await R.RedFolderAlerts.UpsertAlertAsync(new RedFolderAlert { OwnerUserId = bartek, Enabled = false });
        alert.LastWarningDays = 7;
        await R.RedFolderAlerts.UpsertAlertAsync(alert);
        Assert.Equal((45, RedFolderDelivery.Attachment, 7), ((await R.RedFolderAlerts.GetAlertAsync(anna))!.InactivityDays, alert.Delivery, (await R.RedFolderAlerts.GetAlertAsync(anna))!.LastWarningDays));
        Assert.Equal(anna, Assert.Single(await R.RedFolderAlerts.GetEnabledAlertsAsync()).OwnerUserId);
        Assert.Equal(alert.Id, (await R.RedFolderAlerts.FindAlertByCheckInTokenAsync("abc"))!.Id);
        Assert.Null(await R.RedFolderAlerts.FindAlertByCheckInTokenAsync("xyz"));

        var ola = new RedFolderRecipient { OwnerUserId = anna, Name = "Ola", Email = "ola@example.com", Question1 = "P1", AnswersProtected = "x", SortOrder = 1 };
        var piotr = new RedFolderRecipient { OwnerUserId = anna, Name = "Piotr", Email = "piotr@example.com", SortOrder = 0, AccessTokenHash = "t1", BlockTokenHash = "b1" };
        await R.RedFolderAlerts.UpsertRecipientAsync(ola);
        await R.RedFolderAlerts.UpsertRecipientAsync(piotr);
        piotr.FailedAttempts = 3;
        await R.RedFolderAlerts.UpsertRecipientAsync(piotr);
        Assert.Equal(["Piotr", "Ola"], (await R.RedFolderAlerts.GetRecipientsAsync(anna)).Select(r => r.Name));
        Assert.Equal(3, (await R.RedFolderAlerts.FindRecipientByAccessTokenAsync("t1"))!.FailedAttempts);
        Assert.Equal(piotr.Id, (await R.RedFolderAlerts.FindRecipientByBlockTokenAsync("b1"))!.Id);
        Assert.Empty(await R.RedFolderAlerts.GetRecipientsAsync(bartek));
        await R.RedFolderAlerts.DeleteRecipientAsync(bartek, ola.Id); // cudzej osoby nie usunie
        await R.RedFolderAlerts.DeleteRecipientAsync(anna, piotr.Id);
        Assert.Equal("Ola", Assert.Single(await R.RedFolderAlerts.GetRecipientsAsync(anna)).Name);

        var start = new DateTime(2025, 10, 1, 8, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 4; i++)
        {
            await R.RedFolderAlerts.AddEventAsync(new RedFolderAlertEvent { OwnerUserId = anna, AtUtc = start.AddHours(i), Kind = RedFolderAlertEventKind.Warning, Detail = $"{i}" });
        }

        await R.RedFolderAlerts.AddEventAsync(new RedFolderAlertEvent { OwnerUserId = bartek, AtUtc = start, Kind = RedFolderAlertEventKind.Enabled });
        Assert.Equal(["3", "2", "1"], (await R.RedFolderAlerts.GetEventsAsync(anna, 3)).Select(e => e.Detail));
    }

    [Fact]
    public async Task Red_folder_people_with_answers_in_the_old_server_key_format_come_from_all_owners_in_folder_order()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var ola = new RedFolderRecipient { OwnerUserId = anna, Name = "Ola", AnswersProtected = "x", SortOrder = 1 };
        var zofia = new RedFolderRecipient { OwnerUserId = anna, Name = "Zofia", AnswersProtected = "y", SortOrder = 0 };
        var piotr = new RedFolderRecipient { OwnerUserId = anna, Name = "Piotr", AnswersSealed = "pakiet", SortOrder = 2 }; // odpowiedzi kluczem teczki
        var kasia = new RedFolderRecipient { OwnerUserId = bartek, Name = "Kasia", AnswersProtected = "z" };
        foreach (var recipient in new[] { ola, zofia, piotr, kasia })
        {
            await R.RedFolderAlerts.UpsertRecipientAsync(recipient);
        }

        var listed = await R.RedFolderAlerts.GetRecipientsWithProtectedAnswersAsync();

        Assert.Equal(["Zofia", "Ola"], listed.Where(r => r.OwnerUserId == anna).Select(r => r.Name)); // kolejność z teczki, nie po imieniu
        Assert.Equal("Kasia", Assert.Single(listed, r => r.OwnerUserId == bartek).Name);
        Assert.DoesNotContain(listed, r => r.Id == piotr.Id);
    }

    [Fact]
    public async Task Instrument_versions_are_per_user_and_follow_merge_and_delete()
    {
        var (anna, bartek) = (Guid.NewGuid(), Guid.NewGuid());
        var (a, b, source) = (await SavedInstrumentAsync("A"), await SavedInstrumentAsync("B"), await SavedInstrumentAsync("SRC"));
        await R.Overrides.UpsertAsync(new InstrumentOverride { UserId = anna, InstrumentId = a, Name = "Moje A", QuoteInstrumentId = source });
        var replaced = new InstrumentOverride { UserId = anna, InstrumentId = a, Name = "Moje A2", Type = InstrumentType.Etf, QuoteInstrumentId = source };
        await R.Overrides.UpsertAsync(replaced);
        await R.Overrides.UpsertAsync(new InstrumentOverride { UserId = bartek, InstrumentId = b, Country = "US" });
        await R.Overrides.UpsertAsync(new InstrumentOverride { UserId = bartek, InstrumentId = a, Sector = "Tech" });

        var annas = Assert.Single(await R.Overrides.GetForUserAsync(anna));
        Assert.Equal((replaced.Id, "Moje A2", InstrumentType.Etf), (annas.Id, annas.Name, annas.Type!.Value));
        Assert.Equal([source], await R.Overrides.GetQuoteInstrumentIdsAsync());

        // Scalenie A → B: wersja Anny przechodzi, Bartek ma już wersję B - zostaje tamta.
        await R.Overrides.ReassignInstrumentAsync(a, b);
        Assert.Equal("Moje A2", (await R.Overrides.GetAsync(anna, b))!.Name);
        Assert.Equal("US", (await R.Overrides.GetAsync(bartek, b))!.Country);
        Assert.Null(await R.Overrides.GetAsync(bartek, a));

        // Usunięcie źródła notowań - wersja wraca do kursów z bazy głównej; usunięcie waloru - jego wersje znikają.
        await R.Overrides.DeleteForInstrumentAsync(source);
        Assert.Null((await R.Overrides.GetAsync(anna, b))!.QuoteInstrumentId);
        await R.Overrides.DeleteForInstrumentAsync(b);
        Assert.Empty(await R.Overrides.GetForUserAsync(anna));
        await R.Overrides.UpsertAsync(new InstrumentOverride { UserId = anna, InstrumentId = a, Name = "X" });
        await R.Overrides.DeleteAsync(anna, a);
        Assert.Null(await R.Overrides.GetAsync(anna, a));
    }

    [Fact]
    public async Task Private_instruments_are_found_only_for_their_owner_and_the_main_catalog_comes_first()
    {
        var owner = Guid.NewGuid();
        var master = new Instrument { Symbol = "ABC", Name = "Abc", Isin = "US0000000001", QuoteSymbol = "ABC", CreatedAtUtc = new DateTime(2025, 1, 2) };
        var mine = new Instrument { Symbol = "ABC", Name = "Abc (moje)", Isin = "US0000000001", OwnerUserId = owner, CreatedAtUtc = new DateTime(2025, 1, 1) };
        var onlyMine = new Instrument { Symbol = "PRIV", Name = "Prywatny", Isin = "PL0000000002", OwnerUserId = owner };
        await R.Instruments.AddAsync(mine);
        await R.Instruments.AddAsync(master);
        await R.Instruments.AddAsync(onlyMine);

        Assert.Equal(master.Id, (await R.Instruments.GetBySymbolAsync("ABC", null, owner))!.Id); // baza główna pierwsza, choć młodsza
        Assert.Equal(master.Id, (await R.Instruments.GetByIsinAsync("US0000000001", owner))!.Id);
        Assert.Null(await R.Instruments.GetByIsinAsync("PL0000000002"));
        Assert.Null(await R.Instruments.GetByIsinAsync("PL0000000002", Guid.NewGuid()));
        Assert.Equal(onlyMine.Id, (await R.Instruments.GetByIsinAsync("PL0000000002", owner))!.Id);
        Assert.Equal(onlyMine.Id, (await R.Instruments.GetBySymbolAsync("PRIV", null, owner))!.Id);
        Assert.Equal(["Abc"], (await R.Instruments.SearchAsync("ABC", 10)).Select(i => i.Name));
        Assert.Equal(2, (await R.Instruments.SearchAsync("ABC", 10, owner)).Count);
    }

    [Fact]
    public async Task TaxLosses_support_crud_and_are_ordered_by_year()
    {
        var owner = Guid.NewGuid();
        var l2023 = new TaxLoss { OwnerUserId = owner, Year = 2023, Amount = 1000m, Note = "IBKR" };
        var l2021 = new TaxLoss { OwnerUserId = owner, Year = 2021, Amount = 500m, AlreadyDeducted = 250m };
        await R.TaxLosses.AddAsync(l2023);
        await R.TaxLosses.AddAsync(l2021);
        await R.TaxLosses.AddAsync(new TaxLoss { OwnerUserId = Guid.NewGuid(), Year = 2022, Amount = 1m });

        var list = await R.TaxLosses.GetByOwnerAsync(owner);
        Assert.Equal([2021, 2023], list.Select(l => l.Year));
        Assert.Equal(250m, list[0].AlreadyDeducted);

        var edit = list[1];
        edit.AlreadyDeducted = 400m;
        await R.TaxLosses.UpdateAsync(edit);
        Assert.Equal(400m, (await R.TaxLosses.GetByOwnerAsync(owner)).Single(l => l.Year == 2023).AlreadyDeducted);

        await R.TaxLosses.DeleteAsync(l2021.Id);
        Assert.Equal([2023], (await R.TaxLosses.GetByOwnerAsync(owner)).Select(l => l.Year));
    }

    [Fact]
    public async Task Settings_can_be_set_read_and_overwritten()
    {
        Assert.Null(await R.Settings.GetAsync("MarketData.RefreshMinutes"));
        await R.Settings.SetAsync("MarketData.RefreshMinutes", "15");
        await R.Settings.SetAsync("Auth.RegistrationEnabled", "true");
        Assert.Equal("15", await R.Settings.GetAsync("MarketData.RefreshMinutes"));

        await R.Settings.SetAsync("MarketData.RefreshMinutes", "5");
        Assert.Equal("5", await R.Settings.GetAsync("MarketData.RefreshMinutes"));
        var all = await R.Settings.GetAllAsync();
        Assert.Equal(2, all.Count);
        Assert.Equal("5", all["MarketData.RefreshMinutes"]);
        Assert.Equal("true", all["Auth.RegistrationEnabled"]);
    }

    // ------------------------------------------------------------------ semantics

    [Fact]
    public async Task Returned_entities_are_detached_copies()
    {
        var user = NewUser("jan", "Jan");
        await R.Users.AddAsync(user);
        user.DisplayName = "zmienione po zapisie"; // obiekt przekazany do Add nie jest "żywym" rekordem
        var loaded = (await R.Users.GetByIdAsync(user.Id))!;
        Assert.Equal("Jan", loaded.DisplayName);
        loaded.DisplayName = "zmienione bez Update";
        Assert.Equal("Jan", (await R.Users.GetByIdAsync(user.Id))!.DisplayName);
        (await R.Users.GetAllAsync())[0].DisplayName = "zmienione na liście";
        Assert.Equal("Jan", (await R.Users.GetByUserNameAsync("jan"))!.DisplayName);

        var account = NewAccount(Guid.NewGuid(), "Konto", 0, "USD");
        await R.Accounts.AddAsync(account);
        var acc = (await R.Accounts.GetByIdAsync(account.Id))!;
        acc.Name = "X";
        acc.CashAccounts[0].Name = "X";
        acc.CashAccounts.Clear();
        var again = (await R.Accounts.GetByIdAsync(account.Id))!;
        Assert.Equal("Konto", again.Name);
        Assert.Equal(2, again.CashAccounts.Count);
        Assert.DoesNotContain(again.CashAccounts, c => c.Name == "X");

        var instrument = NewInstrument("PKN", "PKN.WA");
        await R.Instruments.AddAsync(instrument);
        (await R.Instruments.GetAllAsync())[0].LastPrice = 999m;
        (await R.Instruments.GetByQuoteSymbolAsync("PKN.WA"))!.Name = "X";
        var inst = (await R.Instruments.GetByIdAsync(instrument.Id))!;
        Assert.Null(inst.LastPrice);
        Assert.Equal("PKN", inst.Name);

        var tx = Deposit(account, 100m, new DateTime(2025, 1, 2));
        await R.Transactions.AddAsync(tx);
        (await R.Transactions.GetByBrokerAccountsAsync([account.Id]))[0].GrossAmount = 1m;
        Assert.Equal(100m, (await R.Transactions.GetByIdAsync(tx.Id))!.GrossAmount);

        await R.Prices.UpsertAsync([new PricePoint { InstrumentId = instrument.Id, Date = new DateOnly(2025, 1, 2), Close = 10m }]);
        (await R.Prices.GetAsync(instrument.Id))[0].Close = 1m;
        Assert.Equal(10m, (await R.Prices.GetAsync(instrument.Id))[0].Close);
    }

    [Fact]
    public async Task Data_survives_reopening_the_store()
    {
        var user = NewUser("jan");
        await R.Users.AddAsync(user);
        var account = NewAccount(user.Id, "XTB", 3, "USD");
        account.OpenedOn = new DateOnly(2019, 12, 31);
        await R.Accounts.AddAsync(account);
        var instrument = NewInstrument("AAPL", "AAPL", "NMS", "US0378331005", "Apple", "USD");
        instrument.HistoryLoadedUntil = new DateOnly(2025, 10, 14);
        instrument.LastPrice = 249.34m;
        await R.Instruments.AddAsync(instrument);
        var tx = Buy(account, instrument, 1.5m, 185.123456m, new DateTime(2025, 3, 4, 15, 30, 0));
        tx.SettlementDate = new DateOnly(2025, 3, 5);
        tx.FxRate = 4.012345m;
        await R.Transactions.AddAsync(tx);
        await R.Prices.UpsertAsync([new PricePoint { InstrumentId = instrument.Id, Date = new DateOnly(2025, 3, 4), Close = 185.5m }]);
        await R.Fx.UpsertAsync([new FxRate { Currency = "USD", Date = new DateOnly(2025, 3, 4), Rate = 4.0123m }]);
        await R.Inflation.UpsertAsync([new InflationRate { Year = 2025, Month = 7, CpiIndex = 103.1m }]);
        await R.BondSeries.UpsertAsync(new TreasuryBondSeries { Series = "EDO0435", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.55m, Margin = 1.5m });
        await R.Logos.SaveAsync(new InstrumentLogo { InstrumentId = instrument.Id, Data = [7, 7, 7], Source = "x" });
        await R.Settings.SetAsync("k", "v");

        var reopened = await OpenAsync();

        Assert.Equal("jan", (await reopened.Users.GetByIdAsync(user.Id))?.UserName);
        var acc = await reopened.Accounts.GetByIdAsync(account.Id);
        Assert.NotNull(acc);
        Assert.Equal(new DateOnly(2019, 12, 31), acc.OpenedOn);
        Assert.Equal(3, acc.SortOrder);
        Assert.Equal(2, acc.CashAccounts.Count);
        var ins = await reopened.Instruments.GetByIdAsync(instrument.Id);
        Assert.NotNull(ins);
        Assert.Equal(new DateOnly(2025, 10, 14), ins.HistoryLoadedUntil);
        Assert.Equal(249.34m, ins.LastPrice);
        var loadedTx = await reopened.Transactions.GetByIdAsync(tx.Id);
        Assert.NotNull(loadedTx);
        Assert.Equal(new DateOnly(2025, 3, 5), loadedTx.SettlementDate);
        Assert.Equal(new DateTime(2025, 3, 4, 15, 30, 0), loadedTx.Date);
        Assert.Equal(1.5m, loadedTx.Quantity);
        Assert.Equal(185.123456m, loadedTx.Price);
        Assert.Equal(4.012345m, loadedTx.FxRate);
        Assert.Equal(new DateOnly(2025, 3, 4), Assert.Single(await reopened.Prices.GetAsync(instrument.Id)).Date);
        Assert.Equal(new DateOnly(2025, 3, 4), Assert.Single(await reopened.Fx.GetLatestAsync()).Date);
        Assert.Equal(103.1m, Assert.Single(await reopened.Inflation.GetAllAsync()).CpiIndex);
        Assert.Equal(6.55m, (await reopened.BondSeries.GetBySeriesAsync("EDO0435"))?.FirstPeriodRate);
        Assert.Equal([7, 7, 7], (await reopened.Logos.GetAsync(instrument.Id))?.Data);
        Assert.Equal("v", await reopened.Settings.GetAsync("k"));
    }
}
