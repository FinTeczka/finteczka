using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Tests;

/// <summary>Zmyślone wyciągi (format „Lista operacji” mBanku i plik z nieznanymi kolumnami) - nie dane użytkownika.</summary>
public class BankServiceTests
{
    private const string MainKey = "Konto osobiste 1111 ... 2222";
    private const string SavingsKey = "eKonto oszczędnościowe 3333 ... 4444";

    private static byte[] Mbank(params string[] rows) => Encoding.UTF8.GetBytes(
        "mBank S.A. Bankowość Detaliczna;\n\n#Data operacji;#Opis operacji;#Rachunek;#Kategoria;#Kwota;\n" + string.Join('\n', rows) + "\n");

    private static readonly byte[] September = Mbank(
        $"2025-09-02;\"BIEDRONKA ZAKUP PRZY UŻYCIU KARTY\";\"{MainKey}\";\"Żywność i chemia domowa\";-150,00 PLN;;",
        $"2025-09-02;\"BIEDRONKA ZAKUP PRZY UŻYCIU KARTY\";\"{MainKey}\";\"Żywność i chemia domowa\";-150,00 PLN;;",
        $"2025-09-05;\"CZYNSZ ZA WRZESIEŃ\";\"{MainKey}\";\"Opłaty i odsetki\";-2 000,00 PLN;;",
        $"2025-09-10;\"WYNAGRODZENIE\";\"{MainKey}\";\"Wpływy - inne\";9 000,00 PLN;;",
        $"2025-09-12;\"NA WAKACJE\";\"{MainKey}\";\"Bez kategorii\";-1 000,00 PLN;;",
        $"2025-09-12;\"NA WAKACJE\";\"{SavingsKey}\";\"Bez kategorii\";1 000,00 PLN;;",
        $"2025-09-20;\"ZASILENIE RACHUNKU INWESTYCYJNEGO\";\"{MainKey}\";\"Bez kategorii\";-3 000,00 PLN;;",
        $"2025-09-25;\"HOTEL BERLIN\";\"{MainKey}\";\"Podróże\";-100,00 EUR;;");

    private static Dictionary<string, Guid?> NewAccounts() => new() { [MainKey] = null, [SavingsKey] = null };

    [Fact]
    public async Task Import_creates_accounts_skips_duplicates_and_leaves_own_transfers_out_of_expenses()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        // Wpłata 3000 zł na rachunek maklerski - przelew z banku to inwestycja, nie wydatek.
        var broker = await host.CreateAccountAsync(jan.Id, "XTB");
        await host.DepositAsync(jan.Id, broker, 3000m, new DateTime(2025, 9, 22));

        var preview = await host.Bank.PreviewAsync(jan.Id, September, "lista_operacji.csv");
        Assert.Equal((BankKind.MBank, 8), (preview.Files[0].Parsed.DetectedBank, preview.Files[0].Parsed.Rows.Count));
        Assert.Equal([(MainKey, 7, (Guid?)null), (SavingsKey, 1, null)], preview.Sources.Select(s => (s.Key, s.Rows, s.SuggestedAccountId)));

        var result = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista_operacji.csv", null, NewAccounts(), BankKind.Other));
        Assert.Equal((8, 0, 2, 0), (result.Added, result.Duplicates, result.AccountsCreated, result.WithoutPlnRate));
        var accounts = await host.Bank.GetAccountsAsync(jan.Id);
        Assert.All(accounts, a => Assert.Equal(BankKind.MBank, a.Bank));
        Assert.Equal([MainKey, SavingsKey], accounts.Select(a => a.SourceKey).Order(StringComparer.Ordinal));

        // Ponowny import tego samego okresu: konta podpowiedziane po oznaczeniu z pliku, operacje już są (także dwa identyczne zakupy).
        var again = await host.Bank.PreviewAsync(jan.Id, September, "lista_operacji.csv");
        Assert.All(again.Sources, s => Assert.NotNull(s.SuggestedAccountId));
        var second = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista_operacji.csv", null,
            again.Sources.ToDictionary(s => s.Key, s => s.SuggestedAccountId), BankKind.Other));
        Assert.Equal((0, 8), (second.Added, second.Duplicates));

        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.Equal(4, all.Count(t => t.Kind == BankTransactionKind.Expense));
        Assert.Equal(3, all.Count(t => t.Kind == BankTransactionKind.Transfer)); // wakacje w obie strony i zasilenie XTB
        var hotel = all.Single(t => t.Currency == "EUR");
        Assert.Equal(-100m, hotel.Amount);
        Assert.True(hotel.AmountPln < -100m); // przeliczone kursem NBP

        var summary = await host.Bank.GetSummaryAsync(jan.Id);
        var month = Assert.Single(summary.Months);
        Assert.Equal((2300m - hotel.AmountPln!.Value, 9000m), (month.Expenses, month.Income));
    }

    [Fact]
    public async Task Operations_read_differently_by_a_newer_version_are_recognised_by_day_amount_and_currency()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        var accounts = (await host.Bank.GetAccountsAsync(jan.Id)).ToDictionary(a => a.SourceKey!, a => (Guid?)a.Id);

        // Ten sam okres odczytany inaczej (np. kontrahent z kolumny, której program dawniej nie znał) - inne odciski. Zapisane operacje
        // rozpoznają się po dniu, kwocie i walucie; trzeci zakup za 150 zł z 2.09 i nowa operacja z 30.09 dochodzą.
        var reread = Mbank(
            $"2025-09-02;\"BIEDRONKA · SKLEP 1\";\"{MainKey}\";\"Żywność i chemia domowa\";-150,00 PLN;;",
            $"2025-09-02;\"BIEDRONKA · SKLEP 1\";\"{MainKey}\";\"Żywność i chemia domowa\";-150,00 PLN;;",
            $"2025-09-02;\"BIEDRONKA · SKLEP 2\";\"{MainKey}\";\"Żywność i chemia domowa\";-150,00 PLN;;",
            $"2025-09-05;\"CZYNSZ · SPÓŁDZIELNIA\";\"{MainKey}\";\"Opłaty i odsetki\";-2 000,00 PLN;;",
            $"2025-09-10;\"WYNAGRODZENIE · PRACODAWCA\";\"{MainKey}\";\"Wpływy - inne\";9 000,00 PLN;;",
            $"2025-09-12;\"NA WAKACJE\";\"{MainKey}\";\"Bez kategorii\";-1 000,00 PLN;;",
            $"2025-09-12;\"NA WAKACJE\";\"{SavingsKey}\";\"Bez kategorii\";1 000,00 PLN;;",
            $"2025-09-20;\"ZASILENIE RACHUNKU · XTB\";\"{MainKey}\";\"Bez kategorii\";-3 000,00 PLN;;",
            $"2025-09-25;\"HOTEL BERLIN\";\"{MainKey}\";\"Podróże\";-100,00 EUR;;",
            $"2025-09-30;\"APTEKA\";\"{MainKey}\";\"Zdrowie\";-40,00 PLN;;");

        var result = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(reread, "lista.csv", null, accounts, BankKind.Other));

        Assert.Equal((2, 8), (result.Added, result.Duplicates));
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.Equal(3, all.Count(t => t.Date == new DateOnly(2025, 9, 2) && t.Amount == -150m));
        Assert.Single(all, t => t.Date == new DateOnly(2025, 9, 30));
        Assert.Equal(10, all.Count);
    }

    [Fact]
    public async Task Import_and_decisions_on_suggestions_announce_changed_expenses_for_the_menu()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var changed = new List<Guid>();
        host.Get<AppEvents>().ExpensesChanged += changed.Add;

        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        Assert.Contains(jan.Id, changed);

        changed.Clear();
        var any = (await host.Bank.GetTransactionsAsync(jan.Id)).First(t => t.Kind == BankTransactionKind.Expense);
        await host.Bank.ConfirmAsync(jan.Id, [any.Id], ownTransfer: false);
        await host.Bank.SetKindAsync(jan.Id, any.Id, BankTransactionKind.Expense);
        Assert.Equal([jan.Id, jan.Id], changed);
    }

    [Fact]
    public async Task Entering_the_expenses_page_reclassifies_only_after_portfolio_data_changes()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        async Task<BankTransactionKind> ToBrokerAsync() =>
            (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Description.StartsWith("ZASILENIE", StringComparison.Ordinal)).Kind;
        Assert.Equal(BankTransactionKind.Expense, await ToBrokerAsync()); // rachunku maklerskiego jeszcze nie ma

        // Wpłata na nowy rachunek maklerski zmienia dane portfela - wejście na stronę wydatków łączy z nią przelew z banku.
        await host.DepositAsync(jan.Id, await host.CreateAccountAsync(jan.Id, "XTB"), 3000m, new DateTime(2025, 9, 22));
        await host.Bank.ReclassifyIfNeededAsync(jan.Id);
        Assert.Equal(BankTransactionKind.Transfer, await ToBrokerAsync());

        // Bez zmian danych kolejne wejście niczego nie przelicza (tu widać to po rodzaju zmienionym z pominięciem usługi), a zmiana - tak.
        var id = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Description.StartsWith("ZASILENIE", StringComparison.Ordinal)).Id;
        await host.Get<IBankRepository>().UpdateKindsAsync(new Dictionary<Guid, (BankTransactionKind, bool)> { [id] = (BankTransactionKind.Expense, false) });
        await host.Bank.ReclassifyIfNeededAsync(jan.Id);
        Assert.Equal(BankTransactionKind.Expense, await ToBrokerAsync());
        host.Get<AppEvents>().RaisePortfolioChanged(jan.Id);
        await host.Bank.ReclassifyIfNeededAsync(jan.Id);
        Assert.Equal(BankTransactionKind.Transfer, await ToBrokerAsync());
    }

    [Fact]
    public async Task Kind_can_be_set_by_hand_and_the_average_is_used_for_the_withdrawal_rule()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var result = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        var rent = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Description.StartsWith("CZYNSZ", StringComparison.Ordinal));

        await host.Bank.SetKindAsync(jan.Id, rent.Id, BankTransactionKind.Transfer);
        await host.Bank.ReclassifyAsync(jan.Id);
        rent = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == rent.Id);
        Assert.Equal((BankTransactionKind.Transfer, true), (rent.Kind, rent.KindSetByUser));
        await host.Bank.SetKindAsync(jan.Id, rent.Id, null); // z powrotem automatycznie
        Assert.Equal(BankTransactionKind.Expense, (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == rent.Id).Kind);

        var year = (await host.Bank.GetSummaryAsync(jan.Id)).Years.Single();
        await host.Bank.UseForWithdrawalRuleAsync(jan.Id, year.Year, year.AverageExpenses);
        Assert.Equal(new Domain.Portfolio.ExpensePlan(2025, year.AverageExpenses), await host.Settings.GetExpensePlanAsync(jan.Id));

        Assert.Equal(8, await host.Bank.UndoImportAsync(jan.Id, result.BatchId));
        Assert.Empty(await host.Bank.GetTransactionsAsync(jan.Id));
    }

    [Fact]
    public async Task Unknown_file_layout_assigned_by_hand_is_reused_for_the_next_import()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("ZEN - karta", BankKind.Zen, "PLN", null));
        var file = Encoding.UTF8.GetBytes("Kol1;Kol2;Kol3\n2025-10-01;Kino;-35,00\n2025-10-02;Zwrot;10,00\n");

        var preview = await host.Bank.PreviewAsync(jan.Id, file, "zen.csv", accountId: account.Id);
        Assert.False(preview.Files[0].Parsed.Layout!.IsUsable);
        var layout = new BankCsvLayout { HeaderRow = 0, Separator = ';', Date = 0, Description = [1], Amount = 2 };
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "zen.csv", layout, new Dictionary<string, Guid?> { [preview.Files[0].Key] = account.Id }, BankKind.Zen));

        // Kolejny plik (także bez wskazania konta) czyta się według zapisanego przypisania i trafia na to konto - także przy imporcie.
        await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Inne konto", BankKind.Other, "PLN", null));
        var december = Encoding.UTF8.GetBytes("Kol1;Kol2;Kol3\n2025-11-03;Teatr;-80,00\n");
        var next = await host.Bank.PreviewAsync(jan.Id, december, "zen.csv");
        Assert.True(next.Files[0].LayoutFromAccount);
        Assert.Equal([(-80m, "Teatr")], next.Files[0].Parsed.Rows.Select(r => (r.Amount, r.Description)));
        Assert.Equal(account.Id, Assert.Single(next.Sources).SuggestedAccountId);
        var imported = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(december, "zen.csv", null, new Dictionary<string, Guid?> { [next.Files[0].Key] = account.Id }, BankKind.Zen));
        Assert.Equal(1, imported.Added);

        // Plik nieznanego banku bez zapisanego przypisania - bez zgadywania konta (jedyne „inne” konto to nie podpowiedź).
        var other = await host.Bank.PreviewAsync(jan.Id, Encoding.UTF8.GetBytes("Data;Kwota;Opis\n2025-11-04;-10,00;Kawa\n"), "inny.csv");
        Assert.Null(Assert.Single(other.Sources).SuggestedAccountId);
    }

    [Fact]
    public async Task Target_account_chosen_for_a_file_stays_with_it_when_another_file_leaves_the_list()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var cinema = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Karta kinowa", BankKind.Other, "PLN", null));
        var travel = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Karta podróżna", BankKind.Other, "PLN", null));
        // Pliki bez oznaczeń rachunku - każdy to osobny rachunek.
        BankImportFile[] files =
        [
            new("kino.csv", Encoding.UTF8.GetBytes("Data;Kwota;Opis\n2025-10-01;-35,00;Kino\n")),
            new("podroz.csv", Encoding.UTF8.GetBytes("Data;Kwota;Opis\n2025-10-02;-200,00;Bilet lotniczy\n")),
            new("apteka.csv", Encoding.UTF8.GetBytes("Data;Kwota;Opis\n2025-10-03;-40,00;Apteka\n")),
        ];
        var all = await host.Bank.PreviewAsync(jan.Id, files);
        var chosen = new Dictionary<string, Guid?> { [all.Sources[0].Key] = cinema.Id, [all.Sources[1].Key] = travel.Id, [all.Sources[2].Key] = null };

        // Pierwszy plik usunięty z listy - pozostałe mają te same klucze, więc wybór konta (przenoszony po kluczu) nie przeskakuje na sąsiedni plik.
        var rest = await host.Bank.PreviewAsync(jan.Id, files[1..]);
        Assert.Equal(all.Sources.Skip(1).Select(s => s.Key), rest.Sources.Select(s => s.Key));
        Assert.Equal(all.Sources[2].Key, Assert.Single((await host.Bank.PreviewAsync(jan.Id, files[2..])).Sources).Key);
        var targets = rest.Sources.ToDictionary(s => s.Key, s => chosen.TryGetValue(s.Key, out var id) ? id : s.SuggestedAccountId); // jak strona Wydatków
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(files[1..], targets, BankKind.Other));

        var imported = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.Equal(travel.Id, imported.Single(t => t.Description == "Bilet lotniczy").BankAccountId);
        Assert.DoesNotContain(imported, t => t.BankAccountId == cinema.Id);
        Assert.Equal("apteka", (await host.Bank.GetAccountsAsync(jan.Id)).Single(a => a.Id == imported.Single(t => t.Description == "Apteka").BankAccountId).Name);
    }

    [Fact]
    public async Task Mt940_statement_creates_an_account_per_statement_in_its_currency()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var mt940 = Encoding.UTF8.GetBytes(string.Join('\n',
            ":20:S1", ":25:/LT123456789012345678", ":60F:C250930EUR250,00", ":61:2510021002D12,50NMSCNONREF", ":86:Card payment SPAR", ":62F:C251031EUR237,50",
            ":20:S2", ":25:/LT987654321098765432", ":60F:C250930PLN1000,00", ":61:251010D49,99NMSCNONREF", ":86:Netflix.com", ":62F:C251031PLN950,01"));

        var preview = await host.Bank.PreviewAsync(jan.Id, mt940, "zen.sta");
        Assert.Equal(("MT940", false), (preview.Files[0].Parsed.Format, preview.Files[0].LayoutFromAccount));
        var result = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(mt940, "zen.sta", null,
            preview.Sources.ToDictionary(s => s.Key, s => s.SuggestedAccountId), BankKind.Zen));

        Assert.Equal((2, 2), (result.Added, result.AccountsCreated));
        var accounts = await host.Bank.GetAccountsAsync(jan.Id);
        Assert.Equal([("EUR", BankKind.Zen), ("PLN", BankKind.Zen)], accounts.Select(a => (a.Currency, a.Bank)).Order());
        var card = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Currency == "EUR");
        Assert.True(card.AmountPln < -12.5m);
    }

    [Fact]
    public async Task Several_files_import_at_once_overlap_counts_once_and_any_import_can_be_undone()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        // Sierpień kończy się zakupem z 2 września - ten sam zakup jest w pliku wrześniowym (raz; drugi identyczny zakup jest nowy).
        var august = Mbank($"2025-08-28;\"APTEKA\";\"{MainKey}\";\"Zdrowie\";-40,00 PLN;;",
            $"2025-09-02;\"BIEDRONKA ZAKUP PRZY UŻYCIU KARTY\";\"{MainKey}\";\"Żywność i chemia domowa\";-150,00 PLN;;");
        BankImportFile[] files = [new("sierpien.csv", august), new("wrzesien.csv", September)];

        var preview = await host.Bank.PreviewAsync(jan.Id, files);
        Assert.Equal((2, 10), (preview.Files.Count, preview.Rows.Count));
        Assert.Equal([MainKey, SavingsKey], preview.Sources.Select(s => s.Key)); // rachunki łączą się między plikami
        var first = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(files, NewAccounts(), BankKind.Other));
        Assert.Equal((9, 1, 2), (first.Added, first.Duplicates, first.AccountsCreated));

        var november = Mbank($"2025-11-05;\"CZYNSZ ZA LISTOPAD\";\"{MainKey}\";\"Opłaty i odsetki\";-2 000,00 PLN;;");
        var next = await host.Bank.PreviewAsync(jan.Id, november, "listopad.csv");
        var second = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(november, "listopad.csv", null,
            next.Sources.ToDictionary(s => s.Key, s => s.SuggestedAccountId), BankKind.Other));

        var imports = await host.Bank.GetImportsAsync(jan.Id);
        Assert.Equal([(second.BatchId, "listopad.csv", 1), (first.BatchId, "sierpien.csv, wrzesien.csv", 9)], imports.Select(i => (i.BatchId, i.FileName, i.Operations)));
        Assert.Equal((1, 2, new DateOnly(2025, 8, 28), new DateOnly(2025, 9, 25)), (imports[1].Duplicates, imports[1].Accounts.Count, imports[1].From, imports[1].To));

        // Wycofanie starszego importu - nowszy zostaje.
        Assert.Equal(9, await host.Bank.UndoImportAsync(jan.Id, first.BatchId));
        Assert.Equal("CZYNSZ ZA LISTOPAD", Assert.Single(await host.Bank.GetTransactionsAsync(jan.Id)).Description);
        Assert.Equal(second.BatchId, Assert.Single(await host.Bank.GetImportsAsync(jan.Id)).BatchId);

        // Import sprzed zapisywania historii - widoczny z datą, do wycofania jak każdy inny.
        var legacy = Guid.NewGuid();
        var account = (await host.Bank.GetAccountsAsync(jan.Id))[0];
        await host.Get<IBankRepository>().AddTransactionsAsync([new BankTransaction { OwnerUserId = jan.Id, BankAccountId = account.Id, Date = new DateOnly(2025, 7, 1),
            Amount = -10m, AmountPln = -10m, Description = "Stary import", ExternalId = "old", ImportBatchId = legacy }]);
        Assert.Contains(await host.Bank.GetImportsAsync(jan.Id), i => i.BatchId == legacy && i.FileName.StartsWith("Import bez", StringComparison.Ordinal));
        Assert.Equal(1, await host.Bank.UndoImportAsync(jan.Id, legacy));
    }

    private static byte[] Mt940(params string[] operations) => Encoding.UTF8.GetBytes(string.Join('\n',
        new[] { ":20:S1", ":25:/PL61109010140000071219812874", ":60F:C250930PLN5000,00" }.Concat(operations).Append(":62F:C251231PLN5000,00")));

    [Fact]
    public async Task Refunds_are_neither_expenses_nor_income_and_reduce_the_purchase_in_its_month()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var file = Mt940(":61:2508040804D588,38NMSCNONREF", ":86:CARD PAYMENT WWW.AMAZON.X LUXEMBOURG",
            ":61:2510011001C588,38NMSCNONREF", ":86:REFUND WWW.AMAZON.X LUXEMBOURG", // zwrot po dwóch miesiącach - rozpoznany sam
            ":61:2509100910D20,00NMSCNONREF", ":86:CARD PAYMENT SPAR",
            ":61:2509250925C20,00NMSCNONREF", ":86:SPAR"); // ta sama kwota bez słowa „zwrot” - do sprawdzenia

        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "zen.sta", null, new Dictionary<string, Guid?>(), BankKind.Zen));

        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        var (amazon, refund) = (all.Single(t => t.Amount == -588.38m), all.Single(t => t.Amount == 588.38m));
        Assert.Equal((BankTransactionKind.Refund, amazon.Id, 588.38m), (refund.Kind, refund.RefundOfId, amazon.RefundedAmount!.Value));
        async Task<decimal> Expenses(int month) => (await host.Bank.GetSummaryAsync(jan.Id)).Months.Single(m => m.Month == month).Expenses;
        async Task<decimal> Income() => (await host.Bank.GetSummaryAsync(jan.Id)).Months.Sum(m => m.Income);
        Assert.Equal((0m, 20m, 20m), (await Expenses(8), await Expenses(9), await Income()));

        var suggestion = Assert.Single(await host.Bank.GetSuggestionsAsync(jan.Id));
        Assert.Equal(BankSuggestionType.Refund, suggestion.Type);
        await host.Bank.ConfirmRefundAsync(jan.Id, suggestion.TransactionIds[0], suggestion.TransactionIds[1]);
        Assert.Equal((0m, 0m), (await Expenses(9), await Income()));
        Assert.Empty(await host.Bank.GetSuggestionsAsync(jan.Id));

        // Ręcznie: to jednak zwykły wpływ - zakup znów liczy się w całości.
        await host.Bank.SetKindAsync(jan.Id, refund.Id, BankTransactionKind.Income);
        Assert.Null((await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == amazon.Id).RefundedAmount);
        Assert.Equal(588.38m, await Expenses(8));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SetKindAsync(jan.Id, amazon.Id, BankTransactionKind.Refund)); // wydatek nie jest zwrotem
    }

    [Fact]
    public async Task Refund_can_be_pointed_at_its_purchase_by_hand_also_partially_and_from_a_differently_named_merchant()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var file = Mt940(":61:2509120912D100,00NMSCNONREF", ":86:CARD PAYMENT WWW.ZALANDO.DE BERLIN",
            ":61:2510081008C90,00NMSCNONREF", ":86:ZLD SE GUTSCHRIFT 4711", // zwrot 90 ze 100 (potrącone koszty), sprzedawca nazwany inaczej
            ":61:2510201020D50,00NMSCNONREF", ":86:CARD PAYMENT WWW.ZALANDO.DE BERLIN"); // zakup po zwrocie

        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "zen.sta", null, new Dictionary<string, Guid?>(), BankKind.Zen));

        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        var (purchase, refund, later) = (all.Single(t => t.Amount == -100m), all.Single(t => t.Amount == 90m), all.Single(t => t.Amount == -50m));
        async Task<(decimal September, decimal OctoberIncome)> Sums()
        {
            var summary = await host.Bank.GetSummaryAsync(jan.Id);
            return (summary.Months.Single(m => m.Month == 9).Expenses, summary.Months.Single(m => m.Month == 10).Income);
        }

        Assert.Equal((100m, 90m), await Sums()); // automat nie połączył: pełny wydatek we wrześniu i wpływ w październiku

        // Rodzaj „Zwrot zakupu” bez znalezionego zakupu (inna nazwa sprzedawcy, inna kwota): nie jest wpływem, ale niczego nie pomniejsza.
        await host.Bank.SetKindAsync(jan.Id, refund.Id, BankTransactionKind.Refund);
        Assert.Null((await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == refund.Id).RefundOfId);
        Assert.Equal((100m, 0m), await Sums());

        // Zakup wskazany ręcznie: do wydatków we wrześniu tylko potrącone koszty; powiązanie przetrwa ponowne rozpoznanie.
        await host.Bank.ConfirmRefundAsync(jan.Id, refund.Id, purchase.Id);
        await host.Bank.ReclassifyAsync(jan.Id);
        Assert.Equal((10m, 0m), await Sums());
        Assert.Equal(90m, (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == purchase.Id).RefundedAmount);

        // Zakup późniejszy niż zwrot ani operacja o innym rodzaju niż wydatek nie mogą być zwracanym zakupem.
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.ConfirmRefundAsync(jan.Id, refund.Id, later.Id));
        await host.Bank.SetKindAsync(jan.Id, later.Id, BankTransactionKind.Excluded);
        var excluded = await Assert.ThrowsAsync<DomainException>(() => host.Bank.ConfirmRefundAsync(jan.Id, refund.Id, later.Id));
        Assert.Contains("wydatek", excluded.Message);
        Assert.Equal((10m, 0m), await Sums());
    }

    [Fact]
    public async Task Refund_pointed_at_a_purchase_with_a_smaller_unrefunded_part_reports_the_surplus()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var file = Mt940(":61:2509120912D100,00NMSCNONREF", ":86:CARD PAYMENT WWW.ZALANDO.DE BERLIN",
            ":61:2509200920C30,00NMSCNONREF", ":86:ZLD SE GUTSCHRIFT 1111", // zwrot części zamówienia
            ":61:2510081008C90,00NMSCNONREF", ":86:ZLD SE GUTSCHRIFT 4711"); // drugi zwrot - razem 120 przy zakupie za 100
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "zen.sta", null, new Dictionary<string, Guid?>(), BankKind.Zen));
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        var (purchase, first, second) = (all.Single(t => t.Amount == -100m), all.Single(t => t.Amount == 30m), all.Single(t => t.Amount == 90m));

        Assert.Equal(0m, await host.Bank.ConfirmRefundAsync(jan.Id, first.Id, purchase.Id)); // mieści się w zakupie
        async Task<decimal> ShownAsync() // „Niezwrócone” w okienku wyboru zakupu dla drugiego zwrotu
        {
            var current = await host.Bank.GetTransactionsAsync(jan.Id);
            return BankRefundMatcher.ManualCandidates(current.Single(t => t.Id == second.Id), current).Single(c => c.Purchase.Id == purchase.Id).Remaining;
        }

        var shown = await ShownAsync();
        var surplus = await host.Bank.ConfirmRefundAsync(jan.Id, second.Id, purchase.Id);

        // Nadwyżka (30 + 90 ponad 100) - strona ostrzega o niej; zakup pomniejsza się do zera, a nadwyżka nie jest wpływem.
        Assert.Equal(20m, surplus);
        Assert.Equal((70m, surplus), (shown, second.Amount - shown)); // okienko zapowiadało tę nadwyżkę
        Assert.Equal(70m, await ShownAsync()); // i po potwierdzeniu pokazuje to samo (wcześniej 90 - z kwoty zwróconej przyciętej do zakupu)
        Assert.Equal(100m, (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == purchase.Id).RefundedAmount);
        var summary = await host.Bank.GetSummaryAsync(jan.Id);
        Assert.Equal((0m, 0m), (summary.Months.Single(m => m.Month == 9).Expenses, summary.Months.Sum(m => m.Income)));
    }

    [Fact]
    public async Task Analyzer_runs_after_import_and_remembered_decisions_apply_to_next_imports()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        const string anna = "~32ANNA NOWAK~38PL27114020040000300201355387";
        var october = Mt940(":61:2510011001D500,00S03412345//1", $":86:020~00PRZELEW~20Pożyczka{anna}",
            ":61:2510201020C200,00S03412345//2", $":86:020~00PRZELEW~20Zwrot części{anna}",
            ":61:2510211021D120,00NMSCNONREF", ":86:Biedronka");

        var result = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(october, "pazdziernik.sta", null, new Dictionary<string, Guid?>(), BankKind.Zen));

        Assert.Equal((3, 0, 1), (result.Added, result.Transfers, result.Suggestions));
        var zen = Assert.Single(await host.Bank.GetAccountsAsync(jan.Id));
        Assert.Equal(("ZEN …2874", "PL61109010140000071219812874"), (zen.Name, zen.AccountNumber)); // pełny numer z pola :25:
        var suggestion = Assert.Single(await host.Bank.GetSuggestionsAsync(jan.Id));
        Assert.Equal((BankSuggestionType.OwnAccount, "27114020040000300201355387", "ANNA NOWAK"), (suggestion.Type, suggestion.CounterpartyAccount, suggestion.Counterparty));

        // „To moje konto” - reguła: przelewy na ten rachunek i z niego są własne, także w kolejnym imporcie.
        var rule = await host.Bank.SaveRuleAsync(jan.Id, null, new BankRuleInput(BankRuleMatch.CounterpartyAccount, suggestion.CounterpartyAccount!, BankRuleAction.Transfer, "Konto w innym banku"));
        Assert.Empty(await host.Bank.GetSuggestionsAsync(jan.Id));
        Assert.Equal(120m, Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months).Expenses);
        var november = Mt940(":61:2511051105D300,00S03412345//3", $":86:020~00PRZELEW~20Na zakupy{anna}");
        var next = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(november, "listopad.sta", null,
            new Dictionary<string, Guid?> { ["PL61109010140000071219812874"] = (await host.Bank.GetAccountsAsync(jan.Id)).Single().Id }, BankKind.Zen));
        Assert.Equal((1, 1, 0), (next.Added, next.Transfers, next.Suggestions));

        // Ta sama reguła drugi raz się nie dubluje - zmienia decyzję („to nie moje konto”), a operacje przestają być podpowiadane.
        await host.Bank.SaveRuleAsync(jan.Id, null, new BankRuleInput(BankRuleMatch.CounterpartyAccount, "PL 27 1140 2004 0000 3002 0135 5387", BankRuleAction.Regular, null));
        Assert.Equal((rule.Id, BankRuleAction.Regular), (Assert.Single(await host.Bank.GetRulesAsync(jan.Id)).Id, (await host.Bank.GetRulesAsync(jan.Id))[0].Action));
        Assert.DoesNotContain(await host.Bank.GetTransactionsAsync(jan.Id), t => t.Kind == BankTransactionKind.Transfer);
        Assert.Empty(await host.Bank.GetSuggestionsAsync(jan.Id));

        // Bez reguły podpowiedź wraca; „to nie przelew własny” zamyka ją bez reguły.
        await host.Bank.DeleteRuleAsync(jan.Id, rule.Id);
        var back = Assert.Single(await host.Bank.GetSuggestionsAsync(jan.Id));
        Assert.Equal(3, back.TransactionIds.Count);
        await host.Bank.ConfirmAsync(jan.Id, back.TransactionIds, ownTransfer: false);
        Assert.Empty(await host.Bank.GetSuggestionsAsync(jan.Id));
        Assert.All((await host.Bank.GetTransactionsAsync(jan.Id)).Where(t => back.TransactionIds.Contains(t.Id)), t => Assert.True(t.KindSetByUser));

        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveRuleAsync(jan.Id, null, new BankRuleInput(BankRuleMatch.CounterpartyAccount, "1234", BankRuleAction.Transfer, null)));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveRuleAsync(jan.Id, null, new BankRuleInput(BankRuleMatch.Text, "ab", BankRuleAction.Excluded, null)));
    }

    [Fact]
    public async Task Covered_part_and_excluded_operations_leave_the_expenses()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        var before = Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months).Expenses;
        var shop = all.First(t => t.Description.StartsWith("BIEDRONKA", StringComparison.Ordinal));
        var rent = all.Single(t => t.Description.StartsWith("CZYNSZ", StringComparison.Ordinal));
        var salary = all.Single(t => t.Description == "WYNAGRODZENIE");

        await host.Bank.SetDetailsAsync(jan.Id, shop.Id, 50m, "  Ola oddała gotówką  ");
        await host.Bank.SetKindAsync(jan.Id, rent.Id, BankTransactionKind.Excluded);

        Assert.Equal(before - 2050m, Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months).Expenses);
        var stored = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == shop.Id);
        Assert.Equal((50m, "Ola oddała gotówką"), (stored.CoveredAmount!.Value, stored.Note));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SetDetailsAsync(jan.Id, shop.Id, 150.01m, null));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SetDetailsAsync(jan.Id, salary.Id, 10m, null));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SetDetailsAsync(jan.Id, shop.Id, null, new string('x', 501)));
        await host.Bank.SetDetailsAsync(jan.Id, shop.Id, 0m, null);
        Assert.Null((await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == shop.Id).CoveredAmount);
    }

    [Fact]
    public async Task Chosen_category_moves_similar_operations_also_from_next_imports()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var file = Mbank($"2025-10-02;\"CARD PAYMENT Allegro Poznan\";\"{MainKey}\";\"Bez kategorii\";-120,00 PLN;;",
            $"2025-10-09;\"CARD PAYMENT Allegro Poznan\";\"{MainKey}\";\"Bez kategorii\";-80,00 PLN;;",
            $"2025-10-15;\"CARD PAYMENT Allegro Warszawa\";\"{MainKey}\";\"Bez kategorii\";-45,00 PLN;;",
            $"2025-10-20;\"ALLEGRO WYPŁATA ŚRODKÓW\";\"{MainKey}\";\"Bez kategorii\";300,00 PLN;;",
            $"2025-10-21;\"BIEDRONKA\";\"{MainKey}\";\"Bez kategorii\";-60,00 PLN;;");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "pazdziernik.csv", null, new Dictionary<string, Guid?> { [MainKey] = null }, BankKind.Other));
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.All(all.Where(t => t.Amount < 0 && t.Description.Contains("Allegro", StringComparison.Ordinal)), t => Assert.Equal("other.shopping", t.CategoryKey));

        var home = await host.Bank.SaveCategoryAsync(jan.Id, null, new BankCategoryInput("Zakupy do domu", "Wyposażenie domu", BankCategoryKind.Expense));
        var homeKey = BudgetCategories.UserKey(home.Id);
        var first = all.First(t => t.Description == "CARD PAYMENT Allegro Poznan");
        var result = await host.Bank.AssignCategoryAsync(jan.Id, first.Id, homeKey);

        Assert.Equal((BankRuleMatch.Text, "allegro", 2), (result.Rule!.Match, result.Rule.Pattern, result.Similar));
        all = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.Equal(3, all.Count(t => t.CategoryKey == homeKey));
        Assert.Equal(("income.sale", "food.groceries"), (all.Single(t => t.Amount == 300m).CategoryKey, all.Single(t => t.Description == "BIEDRONKA").CategoryKey));
        Assert.True(all.Single(t => t.Id == first.Id).CategorySetByUser);

        // Kolejny import - reguła działa od razu; powrót do „automatycznie” zostawia kategorię z reguły.
        var november = Mbank($"2025-11-03;\"CARD PAYMENT Allegro Gdansk\";\"{MainKey}\";\"Bez kategorii\";-99,00 PLN;;");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(november, "listopad.csv", null,
            new Dictionary<string, Guid?> { [MainKey] = (await host.Bank.GetAccountsAsync(jan.Id)).Single().Id }, BankKind.Other));
        Assert.Equal(homeKey, (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Amount == -99m).CategoryKey);
        await host.Bank.AssignCategoryAsync(jan.Id, first.Id, null);
        var reset = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == first.Id);
        Assert.Equal((homeKey, false), (reset.CategoryKey, reset.CategorySetByUser));

        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AssignCategoryAsync(jan.Id, all.Single(t => t.Amount == 300m).Id, homeKey)); // wydatek do wpływu
        Assert.Single(await host.Bank.GetCategoryRulesAsync(jan.Id));

        // Wzorzec, który nie nadaje się na regułę („h&m” - 2 litery): wpisany - błąd bez żadnej zmiany; wyznaczony z operacji - sama kategoria.
        var biedronka = all.Single(t => t.Description == "BIEDRONKA");
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AssignCategoryAsync(jan.Id, biedronka.Id, homeKey, true, BankRuleMatch.Text, "h&m"));
        var unchanged = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == biedronka.Id);
        Assert.Equal(("food.groceries", false), (unchanged.CategoryKey, unchanged.CategorySetByUser));
        var hm = Mbank($"2025-11-05;\"CARD PAYMENT H&M Warszawa\";\"{MainKey}\";\"Bez kategorii\";-150,00 PLN;;");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(hm, "hm.csv", null,
            new Dictionary<string, Guid?> { [MainKey] = (await host.Bank.GetAccountsAsync(jan.Id)).Single().Id }, BankKind.Other));
        var clothes = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Amount == -150m);
        var assigned = await host.Bank.AssignCategoryAsync(jan.Id, clothes.Id, homeKey);
        Assert.Null(assigned.Rule);
        var set = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == clothes.Id);
        Assert.Equal((homeKey, true), (set.CategoryKey, set.CategorySetByUser));
    }

    [Fact]
    public async Task Summary_counts_only_chosen_categories_and_own_categories_can_be_removed()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        var categories = await host.Bank.GetCategoriesAsync(jan.Id);

        // Do wydatków liczą się tylko artykuły spożywcze (dwa zakupy w Biedronce po 150 zł).
        var excluded = categories.Where(c => c.Kind == BankCategoryKind.Expense && c.Key != "food.groceries").Select(c => c.Key).Append(BudgetCategories.None).ToList();
        await host.Bank.SetCategoryFilterAsync(jan.Id, new BudgetCategoryFilter(excluded, []));
        var month = Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months);
        Assert.Equal((300m, 9000m), (month.Expenses, month.Income));
        Assert.True((await host.Bank.GetCategoryFilterAsync(jan.Id)).IsActive);
        await host.Bank.SetCategoryFilterAsync(jan.Id, BudgetCategoryFilter.All);
        Assert.True(Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months).Expenses > 2300m);

        var trip = await host.Bank.SaveCategoryAsync(jan.Id, null, new BankCategoryInput("Wakacje 2025", "Rekreacja i kultura", BankCategoryKind.Expense));
        var hotel = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Currency == "EUR");
        await host.Bank.AssignCategoryAsync(jan.Id, hotel.Id, BudgetCategories.UserKey(trip.Id));
        Assert.Contains(await host.Bank.GetCategoriesAsync(jan.Id), c => c.Name == "Wakacje 2025" && c.Group == "Rekreacja i kultura" && !c.BuiltIn);
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveCategoryAsync(jan.Id, null, new BankCategoryInput("wakacje 2025", "", BankCategoryKind.Expense)));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveCategoryAsync(jan.Id, null, new BankCategoryInput("X", "", BankCategoryKind.Expense)));

        await host.Bank.DeleteCategoryAsync(jan.Id, trip.Id);
        var back = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == hotel.Id);
        Assert.Equal(("hotels", false), (back.CategoryKey, back.CategorySetByUser)); // znany opis „HOTEL ...”
        Assert.Empty(await host.Bank.GetCategoryRulesAsync(jan.Id));
    }

    [Fact]
    public async Task Deleted_operation_does_not_come_back_with_the_next_import_of_the_same_period()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var admin = await host.RegisterAsync("admin");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        var shop = all.First(t => t.Description.StartsWith("BIEDRONKA", StringComparison.Ordinal));
        var toSavings = all.Single(t => t.Description == "NA WAKACJE" && t.Amount < 0);

        await Assert.ThrowsAsync<DomainException>(() => host.Bank.DeleteTransactionAsync(admin.Id, shop.Id)); // cudzej nie skasuje
        await host.Bank.DeleteTransactionAsync(jan.Id, shop.Id);
        await host.Bank.DeleteTransactionAsync(jan.Id, toSavings.Id);

        all = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.Equal(6, all.Count);
        Assert.Equal(1, all.Count(t => t.Description.StartsWith("BIEDRONKA", StringComparison.Ordinal))); // drugi identyczny zakup zostaje
        Assert.Equal(BankTransactionKind.Income, all.Single(t => t.Description == "NA WAKACJE").Kind); // para przelewu własnego bez drugiej strony

        var again = await host.Bank.PreviewAsync(jan.Id, September, "lista.csv");
        var result = await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null,
            again.Sources.ToDictionary(s => s.Key, s => s.SuggestedAccountId), BankKind.Other));
        Assert.Equal((0, 8), (result.Added, result.Duplicates));
    }

    [Fact]
    public async Task Bank_data_is_private_and_demo_only_views()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("mBank", BankKind.MBank, "PLN", "11112222"));

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.DeleteAccountAsync(admin.Id, account.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.SaveAccountAsync(admin.Id, account.Id, new BankAccountInput("Moje", BankKind.MBank, "PLN", null)));
        Assert.Empty(await host.Bank.GetAccountsAsync(admin.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput(" ", BankKind.Other, "PLN", null)));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto", BankKind.Other, "ZLOTE", null)));

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.PreviewAsync(demo.Id, September, "lista.csv"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.SaveAccountAsync(demo.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null)));
        Assert.NotNull(await host.Bank.GetSummaryAsync(demo.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.SaveManualTransactionAsync(demo.Id, null,
            new ManualBankTransactionInput(null, new DateOnly(2025, 9, 1), -10m, BankTransactionKind.Expense, "Kawa")));
    }

    [Fact]
    public async Task Cash_spent_years_after_the_withdrawal_is_entered_by_hand_on_a_cash_account()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        // Wypłata z 2019 r. - już poza historią wyciągów: wpłata na konto gotówkowe jako przelew własny, potem wydatki z tej gotówki.
        var withdrawal = await host.Bank.SaveManualTransactionAsync(jan.Id, null,
            new ManualBankTransactionInput(null, new DateOnly(2019, 6, 1), 1000m, BankTransactionKind.Transfer, "Gotówka z bankomatu"));
        var market = await host.Bank.SaveManualTransactionAsync(jan.Id, null,
            new ManualBankTransactionInput(null, new DateOnly(2025, 9, 3), -120m, BankTransactionKind.Expense, "Zakupy na targu", "food.groceries", "warzywa"));
        await host.Bank.SaveManualTransactionAsync(jan.Id, null,
            new ManualBankTransactionInput(withdrawal.BankAccountId, new DateOnly(2025, 9, 20), -80m, BankTransactionKind.Expense, "BIEDRONKA"));

        var cash = Assert.Single(await host.Bank.GetAccountsAsync(jan.Id));
        Assert.Equal(("Gotówka", BankKind.Cash, "PLN", cash.Id), (cash.Name, cash.Bank, cash.Currency, market.BankAccountId));
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        Assert.All(all, t => Assert.True(t.IsManual && t.KindSetByUser));
        Assert.Equal(800m, all.Sum(t => t.Amount)); // w gotówce zostało 1000 - 120 - 80 zł
        var biedronka = all.Single(t => t.Description == "BIEDRONKA");
        Assert.Equal(("food.groceries", false, -80m), (biedronka.CategoryKey, biedronka.CategorySetByUser, biedronka.AmountPln)); // kategoria z opisu
        Assert.Equal(("food.groceries", true, "warzywa"), (market.CategoryKey, market.CategorySetByUser, market.Note));
        // Wypłata to przelew własny - nie liczy się i nie dodaje do średnich miesiąca bez wydatków (czerwiec 2019).
        var september = Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months);
        Assert.Equal((2025, 9, 200m, 0m), (september.Year, september.Month, september.Expenses, september.Income));

        // Zmiana operacji wpisanej ręcznie - w całości; kasowanie bez odcisku przy koncie.
        await host.Bank.SaveManualTransactionAsync(jan.Id, market.Id,
            new ManualBankTransactionInput(cash.Id, new DateOnly(2025, 9, 4), -150m, BankTransactionKind.Expense, "Targ", null));
        var changed = (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Id == market.Id);
        Assert.Equal((new DateOnly(2025, 9, 4), -150m, "Targ", false, (string?)null), (changed.Date, changed.Amount, changed.Description, changed.CategorySetByUser, changed.Note));
        await host.Bank.DeleteTransactionAsync(jan.Id, biedronka.Id);
        Assert.Equal(2, (await host.Bank.GetTransactionsAsync(jan.Id)).Count);
        Assert.Null((await host.Bank.GetAccountsAsync(jan.Id)).Single().DeletedExternalIds);
    }

    [Fact]
    public async Task Manual_operation_marked_excluded_keeps_its_kind_when_edited_and_has_no_automatic_kind()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var dinner = await host.Bank.SaveManualTransactionAsync(jan.Id, null,
            new ManualBankTransactionInput(null, new DateOnly(2025, 9, 3), -300m, BankTransactionKind.Expense, "Kolacja"));
        await host.Bank.SetKindAsync(jan.Id, dinner.Id, BankTransactionKind.Excluded); // całość oddali znajomi

        // Poprawa samej notatki w okienku - rodzaj „Pominięta” zostaje (wcześniej wracał wydatek i 300 zł do sum).
        await host.Bank.SaveManualTransactionAsync(jan.Id, dinner.Id,
            new ManualBankTransactionInput(dinner.BankAccountId, dinner.Date, -300m, BankTransactionKind.Excluded, "Kolacja", Note: "oddali gotówką"));
        var saved = (await host.Bank.GetTransactionsAsync(jan.Id)).Single();
        Assert.Equal((BankTransactionKind.Excluded, true, "oddali gotówką"), (saved.Kind, saved.KindSetByUser, saved.Note));
        Assert.DoesNotContain((await host.Bank.GetSummaryAsync(jan.Id)).Months, m => m.Expenses != 0);

        // „Auto” nie dotyczy operacji wpisanych ręcznie - nie ma ich w wyciągu.
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SetKindAsync(jan.Id, dinner.Id, null));
    }

    [Fact]
    public async Task Manual_operation_left_on_auto_by_an_older_version_keeps_its_kind_as_set_by_hand_and_no_longer_pairs_with_a_statement()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(Mbank(
                $"2025-09-08;\"GABINET DENTYSTYCZNY ZAKUP PRZY UŻYCIU KARTY\";\"{MainKey}\";\"Zdrowie i uroda\";-500,00 PLN;;"),
            "wrzesien.csv", null, new Dictionary<string, Guid?> { [MainKey] = null }, BankKind.Other));
        var deposit = await host.Bank.SaveManualTransactionAsync(jan.Id, null,
            new ManualBankTransactionInput(null, new DateOnly(2025, 9, 9), 500m, BankTransactionKind.Transfer, "Wpłata do portfela"));
        // Wersja z 4-5.11.2026 pozwalała ustawić operacji wpisanej ręcznie „Auto” - rodzaj bez decyzji użytkownika.
        await host.Get<IBankRepository>().UpdateKindsAsync(new Dictionary<Guid, (BankTransactionKind, bool)> { [deposit.Id] = (BankTransactionKind.Transfer, false) });

        await host.Bank.ReclassifyAsync(jan.Id);

        // Wcześniej taka operacja rozpoznawała się jak z wyciągu (wpływ) i łączyła w parę z płatnością u dentysty w tej samej kwocie,
        // która jako przelew własny znikała z wydatków; lista rodzajów nie miała dla niej pasującej opcji.
        var all = await host.Bank.GetTransactionsAsync(jan.Id);
        var manual = all.Single(t => t.Id == deposit.Id);
        Assert.Equal((BankTransactionKind.Transfer, true), (manual.Kind, manual.KindSetByUser));
        Assert.Equal(BankTransactionKind.Expense, all.Single(t => !t.IsManual).Kind);
        Assert.Equal(500m, Assert.Single((await host.Bank.GetSummaryAsync(jan.Id)).Months).Expenses);
    }

    [Fact]
    public async Task Manual_operations_are_validated_and_statements_are_not_imported_into_cash()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null, NewAccounts(), BankKind.Other));
        var imported = (await host.Bank.GetTransactionsAsync(jan.Id))[0];
        var cash = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Portfel", BankKind.Cash, "PLN", "12345678"));
        Assert.Null(cash.AccountNumber); // gotówka bez numeru rachunku

        ManualBankTransactionInput Spent(decimal amount, string description = "Kawa", string? category = null, DateOnly? date = null) =>
            new(cash.Id, date ?? new DateOnly(2025, 9, 1), amount, BankTransactionKind.Expense, description, category);
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveManualTransactionAsync(jan.Id, null, Spent(0m)));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveManualTransactionAsync(jan.Id, null, Spent(10m))); // wydatek z kwotą dodatnią
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveManualTransactionAsync(jan.Id, null, Spent(-10m, " ")));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveManualTransactionAsync(jan.Id, null, Spent(-10m, category: "income.salary")));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveManualTransactionAsync(jan.Id, null,
            Spent(-10m, date: DateOnly.FromDateTime(DateTime.Today).AddDays(1))));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveManualTransactionAsync(jan.Id, imported.Id, Spent(-10m))); // operacja z wyciągu
        Assert.Equal(2, (await host.Bank.GetAccountsAsync(jan.Id)).Count(a => a.Bank != BankKind.Cash));

        // Konto z wyciągu nie staje się gotówką (numer w teczce i dopasowanie importu by przepadły), a gotówka nie trafia do teczki.
        var statementAccount = (await host.Bank.GetAccountsAsync(jan.Id)).First(a => a.Bank != BankKind.Cash);
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveAccountAsync(jan.Id, statementAccount.Id,
            new BankAccountInput(statementAccount.Name, BankKind.Cash, "PLN", null)));
        await Assert.ThrowsAsync<DomainException>(() => host.RedFolder.AddBankAccountAsync(jan.Id, cash.Id));

        // Konto gotówkowe nie jest podpowiadane do importu ani nie przyjmuje wyciągów.
        var preview = await host.Bank.PreviewAsync(jan.Id, September, "lista.csv");
        Assert.DoesNotContain(preview.Sources, s => s.SuggestedAccountId == cash.Id);
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.ImportAsync(jan.Id, new BankImportRequest(September, "lista.csv", null,
            preview.Sources.ToDictionary(s => s.Key, s => (Guid?)cash.Id), BankKind.Other)));
    }

    [Fact]
    public async Task Selected_operations_get_a_category_or_a_kind_or_are_deleted_together()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var file = Mbank($"2025-10-02;\"CARD PAYMENT Allegro Poznan\";\"{MainKey}\";\"Bez kategorii\";-120,00 PLN;;",
            $"2025-10-09;\"CARD PAYMENT Allegro Poznan\";\"{MainKey}\";\"Bez kategorii\";-80,00 PLN;;",
            $"2025-10-20;\"ALLEGRO WYPŁATA ŚRODKÓW\";\"{MainKey}\";\"Bez kategorii\";300,00 PLN;;",
            $"2025-10-21;\"BIEDRONKA\";\"{MainKey}\";\"Bez kategorii\";-60,00 PLN;;");
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "pazdziernik.csv", null, new Dictionary<string, Guid?> { [MainKey] = null }, BankKind.Other));
        async Task<BankTransaction> OneAsync(decimal amount) => (await host.Bank.GetTransactionsAsync(jan.Id)).Single(t => t.Amount == amount);
        var (allegro, similar, income, shop) = (await OneAsync(-120m), await OneAsync(-80m), await OneAsync(300m), await OneAsync(-60m));
        var home = await host.Bank.SaveCategoryAsync(jan.Id, null, new BankCategoryInput("Zakupy do domu", "Wyposażenie domu", BankCategoryKind.Expense));
        var homeKey = BudgetCategories.UserKey(home.Id);

        // Kategoria wydatków dla trzech zaznaczonych: dwa wydatki ją dostają, wpływ jest pominięty; bez reguły - podobna operacja zostaje.
        Assert.Equal(new BulkChange(2, 1), await host.Bank.AssignCategoryAsync(jan.Id, [allegro.Id, shop.Id, income.Id, allegro.Id], homeKey));
        Assert.Equal((homeKey, true), ((await OneAsync(-120m)).CategoryKey, (await OneAsync(-120m)).CategorySetByUser));
        Assert.Equal((homeKey, true), ((await OneAsync(-60m)).CategoryKey, (await OneAsync(-60m)).CategorySetByUser));
        Assert.Equal(("other.shopping", "income.sale"), ((await OneAsync(-80m)).CategoryKey, (await OneAsync(300m)).CategoryKey));
        Assert.Empty(await host.Bank.GetCategoryRulesAsync(jan.Id));
        // Z powrotem automatycznie - dla obu naraz.
        Assert.Equal(new BulkChange(2, 0), await host.Bank.AssignCategoryAsync(jan.Id, [allegro.Id, shop.Id], null));
        Assert.Equal(("other.shopping", false), ((await OneAsync(-120m)).CategoryKey, (await OneAsync(-120m)).CategorySetByUser));
        Assert.Equal(("food.groceries", false), ((await OneAsync(-60m)).CategoryKey, (await OneAsync(-60m)).CategorySetByUser));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AssignCategoryAsync(jan.Id, [allegro.Id], "nie-ma-takiej"));

        // Rodzaj dla zaznaczonych: „Pominięta” pasuje do każdej, „Zwrot zakupu” tylko do wpływu, a „Auto” przywraca rozpoznanie.
        Assert.Equal(new BulkChange(2, 0), await host.Bank.SetKindAsync(jan.Id, [allegro.Id, similar.Id], BankTransactionKind.Excluded));
        Assert.All(new[] { await OneAsync(-120m), await OneAsync(-80m) }, t => Assert.Equal((BankTransactionKind.Excluded, true), (t.Kind, t.KindSetByUser)));
        Assert.Equal(new BulkChange(1, 1), await host.Bank.SetKindAsync(jan.Id, [shop.Id, income.Id], BankTransactionKind.Refund));
        Assert.Equal((BankTransactionKind.Refund, BankTransactionKind.Expense), ((await OneAsync(300m)).Kind, (await OneAsync(-60m)).Kind));
        Assert.Equal(new BulkChange(3, 0), await host.Bank.SetKindAsync(jan.Id, [allegro.Id, similar.Id, income.Id], null));
        Assert.All(new[] { await OneAsync(-120m), await OneAsync(-80m) }, t => Assert.Equal((BankTransactionKind.Expense, false), (t.Kind, t.KindSetByUser)));
        Assert.Equal((BankTransactionKind.Income, false), ((await OneAsync(300m)).Kind, (await OneAsync(300m)).KindSetByUser));

        // Skasowanie zaznaczonych: nieznana operacja wśród nich - nic nie znika; skasowane nie wracają z ponownego importu.
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.DeleteTransactionsAsync(jan.Id, [allegro.Id, Guid.NewGuid()]));
        Assert.Equal(4, (await host.Bank.GetTransactionsAsync(jan.Id)).Count);
        Assert.Equal(2, await host.Bank.DeleteTransactionsAsync(jan.Id, [allegro.Id, similar.Id]));
        var accountId = (await host.Bank.GetAccountsAsync(jan.Id)).Single().Id;
        await host.Bank.ImportAsync(jan.Id, new BankImportRequest(file, "pazdziernik.csv", null, new Dictionary<string, Guid?> { [MainKey] = accountId }, BankKind.Other));
        Assert.Equal([-60m, 300m], (await host.Bank.GetTransactionsAsync(jan.Id)).Select(t => t.Amount).Order());

        // Cudze operacje i konto demonstracyjne - bez zmian.
        var ola = await host.RegisterAsync("ola");
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.DeleteTransactionsAsync(ola.Id, [shop.Id]));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AssignCategoryAsync(ola.Id, [shop.Id], homeKey));
        Assert.Equal(2, (await host.Bank.GetTransactionsAsync(jan.Id)).Count);
    }
}
