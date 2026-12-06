using System.Text;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Query;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Wydatki z szyfrowaniem danych (etap 2, krok 3): konta, numery rachunków, operacje z kwotami, opisami i odciskami - kluczem wydatków właściciela.
/// Duplikaty importu i operacje skasowane wykrywa się w pamięci, po odszyfrowaniu.
/// </summary>
public sealed class ExpensesEncryptionTests
{
    private const string MainKey = "Konto osobiste 1111 ... 2222";
    private const string AccountNumber = "12 3456 7890 1234 5678 9012 3456";
    private const string Salary = "WYNAGRODZENIE OD ACME";

    private static readonly byte[] September = Encoding.UTF8.GetBytes(
        "mBank S.A. Bankowość Detaliczna;\n\n#Data operacji;#Opis operacji;#Rachunek;#Kategoria;#Kwota;\n" + string.Join('\n',
            $"2025-09-02;\"APTEKA ZAKUP PRZY UŻYCIU KARTY\";\"{MainKey}\";\"Zdrowie\";-150,00 PLN;;",
            $"2025-09-02;\"APTEKA ZAKUP PRZY UŻYCIU KARTY\";\"{MainKey}\";\"Zdrowie\";-150,00 PLN;;",
            $"2025-09-05;\"CZYNSZ ZA WRZESIEŃ\";\"{MainKey}\";\"Opłaty i odsetki\";-2 000,00 PLN;;",
            $"2025-09-10;\"{Salary}\";\"{MainKey}\";\"Wpływy - inne\";9 876,54 PLN;;") + "\n");

    private static BankImportRequest Import(Guid? accountId) =>
        new(September, "wyciag-wrzesien.csv", null, new Dictionary<string, Guid?> { [MainKey] = accountId }, BankKind.Other);

    [Fact]
    public async Task Expenses_are_encrypted_after_the_first_login_and_reimports_still_skip_duplicates_and_deleted_operations()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        Assert.Equal(4, (await host.Bank.ImportAsync(jan.Id, Import(null))).Added);
        var account = Assert.Single(await host.Bank.GetAccountsAsync(jan.Id));
        await host.Bank.SaveAccountAsync(jan.Id, account.Id, new BankAccountInput("Konto główne", account.Bank, "PLN", AccountNumber));

        await host.OpenKeysAsync(jan); // pierwsze logowanie po wdrożeniu - dotychczasowe wydatki zostają zaszyfrowane

        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            var storedAccount = await db.BankAccounts.AsNoTracking().SingleAsync();
            Assert.True(SealedValue.IsSealed(storedAccount.Sealed));
            Assert.Equal((string.Empty, null, null), (storedAccount.Name, storedAccount.AccountNumber, storedAccount.SourceKey));
            Assert.All(await db.BankTransactions.AsNoTracking().ToListAsync(), t =>
            {
                Assert.True(SealedValue.IsSealed(t.Sealed));
                Assert.Equal((0m, string.Empty, string.Empty, null), (t.Amount, t.Description, t.ExternalId, t.CategoryKey));
            });
            Assert.Equal(string.Empty, (await db.BankImportBatches.AsNoTracking().SingleAsync()).FileName);
            var file = File.ReadAllBytes(db.Database.GetDbConnection().DataSource);
            foreach (var secret in new[] { Salary, "1234 5678 9012", "Konto osobiste 1111", "wyciag-wrzesien", "CZYNSZ" })
            {
                Assert.Equal(-1, file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret))); // także w wolnym miejscu pliku (secure_delete)
            }
        }

        var visible = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.Equal(9876.54m, visible.Single(t => t.Description == Salary).Amount);
        Assert.Equal(("Konto główne", AccountNumber), ((await host.Bank.GetAccountsAsync(jan.Id)).Single().Name,
            BankAccountNumbers.Format((await host.Bank.GetAccountsAsync(jan.Id)).Single().AccountNumber)));

        // Ponowny import tego samego wyciągu: odciski porównywane w pamięci - bez duplikatów, także dwóch identycznych zakupów.
        var again = await host.Bank.ImportAsync(jan.Id, Import(account.Id));
        Assert.Equal((0, 4), (again.Added, again.Duplicates));

        // Skasowana operacja nie wraca przy kolejnym imporcie (odcisk zapisany w zaszyfrowanym pakiecie konta).
        await host.Bank.DeleteTransactionAsync(jan.Id, visible.Single(t => t.Description.StartsWith("CZYNSZ", StringComparison.Ordinal)).Id);
        Assert.Equal(0, (await host.Bank.ImportAsync(jan.Id, Import(account.Id))).Added);
        Assert.DoesNotContain(await host.Bank.GetTransactionsAsync(jan.Id), t => t.Description.StartsWith("CZYNSZ", StringComparison.Ordinal));

        // Bez kluczy (wylogowanie, zadanie w tle) dane są nieczytelne, a import się nie uda zamiast zapisać jawne kopie. Przeliczenie rodzajów,
        // kasowanie i wycofanie importu też nie - na wartościach neutralnych zgubiłyby powiązania zwrotów i odciski skasowanych operacji.
        var refund = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Description == Salary).Id;
        var batch = Assert.Single(await host.Bank.GetImportsAsync(jan.Id)).BatchId;
        host.Get<UserKeyStore>().Lock(jan.Id);
        Assert.All(await host.Bank.GetTransactionsAsync(jan.Id), t => Assert.Equal((string.Empty, 0m), (t.Description, t.Amount)));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.ImportAsync(jan.Id, Import(account.Id)));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.ReclassifyAsync(jan.Id));
        await host.Bank.ReclassifyIfNeededAsync(jan.Id); // wejście na stronę wydatków - bez przeliczenia i bez błędu
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.DeleteTransactionAsync(jan.Id, refund));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.UndoImportAsync(jan.Id, batch));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SetKindAsync(jan.Id, refund, BankTransactionKind.Refund));
        await host.OpenKeysAsync(jan);
        Assert.Equal(3, (await host.Bank.GetTransactionsAsync(jan.Id)).Count);
    }

    [Fact]
    public async Task Entities_are_read_without_a_materialization_interceptor()
    {
        // Sama rejestracja IMaterializationInterceptor spowalnia w EF tworzenie encji wszystkich typów (ok. 3 razy, także bez szyfrowania) -
        // odszyfrowanie przy odczycie dopina do wyrażenia tworzącego encję SealingMaterializerSource, tylko dla encji z pakietem.
        using var host = new TestHost();
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        Assert.DoesNotContain(db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.Interceptors ?? [], i => i is IMaterializationInterceptor);
        Assert.Equal("SealingMaterializerSource", db.GetService<IStructuralTypeMaterializerSource>().GetType().Name);
    }
}
