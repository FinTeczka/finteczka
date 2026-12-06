using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Tests.Import;

namespace FinTeczka.Application.Tests;

public class ImportRulesTests
{
    private static ImportRulesService Rules(TestHost host) => host.Get<ImportRulesService>();

    [Fact]
    public async Task Saved_rule_set_replaces_the_default_rules_so_they_can_be_edited_reordered_and_removed()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var mbank = host.Import.GetImporter("mbank");
        var rules = mbank.DefaultRules.ToList();
        rules.RemoveAll(r => r.Pattern.StartsWith("wpłata|przelew", StringComparison.Ordinal)); // usunięta reguła domyślna
        rules.Insert(0, new ImportRule { Pattern = "korekta", Sign = ImportRuleSign.Negative, Action = ImportRuleAction.Fee });
        rules.Insert(1, new ImportRule { Pattern = "PRZELEW", Match = ImportRuleMatch.Equals, Action = ImportRuleAction.Skip });
        rules.Insert(2, new ImportRule { Pattern = "ike$", Match = ImportRuleMatch.Regex, Action = ImportRuleAction.Interest, Enabled = false });
        await Rules(host).SaveAsync(user.Id, "mbank", rules);

        var plain = await host.Import.ParseAsync("mbank", MBankSamples.Files());
        var withRules = await host.Import.ParseAsync("mbank", MBankSamples.Files(), user.Id);

        Assert.True(plain.Transactions.Single(t => t.SourceLabel == "Korekta nieznana").IsUnclassified);
        var correction = withRules.Transactions.Single(t => t.SourceLabel == "Korekta nieznana");
        Assert.Equal((TransactionType.Fee, 2m, false), (correction.Type, correction.GrossAmount, correction.IsUnclassified));
        Assert.Equal("Reguła 1: opis zawiera „korekta”, kwota ujemna → Opłata", correction.RuleApplied);
        Assert.DoesNotContain(withRules.Transactions, t => t.SourceLabel == "PRZELEW");
        Assert.Contains(withRules.Skipped, t => t.SourceLabel == "PRZELEW");
        // Reguła wyłączona nie działa, a bez reguły „wpłata|przelew…” wpłatę łapie „każdy opis, kwota dodatnia”.
        var ike = withRules.Transactions.Single(t => t.SourceLabel == "ZASILENIE IKE");
        Assert.Equal(TransactionType.Deposit, ike.Type);
        Assert.Contains("każdy opis, kwota dodatnia", ike.RuleApplied, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Saved_copy_of_the_default_rules_follows_the_change_of_cash_spinoff_from_dividend_to_sale_revenue()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var xtb = host.Import.GetImporter("xtb");
        // Kopia reguł zapisana, gdy wydzielenie rozliczone gotówką było jeszcze dywidendą, i własna reguła użytkownika z dywidendą.
        var saved = xtb.DefaultRules.Select(r => r.Clone()).ToList();
        saved.Single(r => r.Action == ImportRuleAction.CashInLieu).Action = ImportRuleAction.Dividend;
        saved.Insert(0, new ImportRule { Pattern = "bonus", Action = ImportRuleAction.Dividend });
        await Rules(host).SaveAsync(user.Id, "xtb", saved);

        var rules = (await Rules(host).GetAsync(user.Id, xtb)).Rules;

        Assert.Equal(ImportRuleAction.CashInLieu, rules.Single(r => r.Pattern.StartsWith("spinoff", StringComparison.Ordinal)).Action);
        Assert.Equal(ImportRuleAction.Dividend, rules.Single(r => r.Pattern == "bonus").Action); // reguła użytkownika zostaje
    }

    [Fact]
    public async Task Rules_are_kept_per_user_and_importer_can_be_reset_and_invalid_ones_are_rejected()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ewa = await host.RegisterAsync("ewa");
        var xtb = host.Import.GetImporter("trade-republic");
        await Rules(host).SaveAsync(jan.Id, "TRADE-REPUBLIC", [new ImportRule { Pattern = "Bonus", Action = ImportRuleAction.Interest }]);

        var saved = await Rules(host).GetAsync(jan.Id, xtb);
        Assert.True(saved.IsCustom);
        Assert.Equal(("Bonus", ImportRuleAction.Interest, true), (Assert.Single(saved.Rules).Pattern, saved.Rules[0].Action, saved.Rules[0].Enabled));
        var other = await Rules(host).GetAsync(ewa.Id, xtb);
        Assert.False(other.IsCustom);
        Assert.Equal(xtb.DefaultRules.Count, other.Rules.Count);

        await Rules(host).ResetAsync(jan.Id, "trade-republic");
        Assert.False((await Rules(host).GetAsync(jan.Id, xtb)).IsCustom);
        await Assert.ThrowsAsync<DomainException>(() => Rules(host).SaveAsync(jan.Id, "trade-republic", [new ImportRule { Pattern = "(", Match = ImportRuleMatch.Regex }]));
        await Assert.ThrowsAsync<DomainException>(() => Rules(host).SaveAsync(jan.Id, "trade-republic", [new ImportRule { Pattern = " " }]));
        await Rules(host).SaveAsync(jan.Id, "trade-republic", [new ImportRule { Match = ImportRuleMatch.Any, Sign = ImportRuleSign.Negative, Action = ImportRuleAction.Fee }]);
    }

    [Fact]
    public async Task Rules_saved_by_the_first_version_run_before_the_default_rules()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var mbank = host.Import.GetImporter("mbank");
        // Pierwsza wersja zapisywała same dodatkowe reguły w tabeli ustawień globalnych - start nowej wersji przenosi je do ustawień użytkownika.
        await host.Get<Abstractions.ISettingsRepository>().SetAsync($"Import.Rules.mbank.{user.Id:N}", """[{"Pattern":"korekta","Match":0,"Sign":2,"Action":3,"Enabled":true}]""");
        await host.Get<Abstractions.IDataStoreInitializer>().InitializeAsync();

        var set = await Rules(host).GetAsync(user.Id, mbank);

        Assert.Equal(mbank.DefaultRules.Count + 1, set.Rules.Count);
        Assert.Equal(("korekta", ImportRuleAction.Fee), (set.Rules[0].Pattern, set.Rules[0].Action));
    }

    [Fact]
    public async Task Unclassified_operations_are_not_saved_and_are_reported()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var parsed = await host.Import.ParseAsync("mbank", MBankSamples.Files());

        var result = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "mbank.csv", Parsed = parsed, ResolveInstrumentsOnline = false,
        });

        Assert.Contains(result.Warnings, w => w.Contains("nierozpoznan", StringComparison.Ordinal) && w.Contains("Korekta nieznana", StringComparison.Ordinal));
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var saved = await host.Get<Abstractions.ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.DoesNotContain(saved, t => t.Note?.Contains("Korekta nieznana", StringComparison.Ordinal) == true);
        Assert.Equal(parsed.Transactions.Count(t => !t.IsUnclassified), result.Imported);
    }

    [Fact]
    public async Task Average_price_of_a_foreign_stock_bought_from_a_pln_account_includes_costs_at_the_transaction_rate()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "mbank.csv", Parsed = await host.Import.ParseAsync("mbank", MBankSamples.Files()), ResolveInstrumentsOnline = false,
        });

        // 30 × 23,50 USD = 2 750 zł; prowizja 31,82 zł + podatek od zakupu 5,50 zł → 23,50 × (1 + 37,32 / 2 750), jak średnia w eMaklerze.
        var intel = (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings.Single(h => h.Symbol == "INTEL");
        Assert.Equal(("USD", 23.8189m, 2787.32m), (intel.Currency, Math.Round(intel.AveragePrice, 4), intel.CostPln));
    }

    [Fact]
    public void Rule_with_a_regex_that_times_out_is_skipped_with_a_warning_instead_of_failing_the_import()
    {
        var result = new ImportParseResult { Source = "test" };
        result.Transactions.Add(new ImportedTransaction
        {
            ExternalId = "1", Type = TransactionType.Deposit, Date = new DateTime(2025, 3, 3), CashKey = "c", GrossAmount = 10m, Currency = "PLN",
            RuleDriven = true, SourceLabel = new string('a', 40) + "!",
        });
        ImportRule[] rules =
        [
            new() { Pattern = "(a+)+$", Match = ImportRuleMatch.Regex, Action = ImportRuleAction.Interest }, // katastrofalne nawracanie
            new() { Pattern = "aaa", Match = ImportRuleMatch.Contains, Action = ImportRuleAction.Deposit },
        ];

        ImportRules.Apply(result, rules);

        Assert.Equal(TransactionType.Deposit, Assert.Single(result.Transactions).Type); // dopasowała się kolejna reguła
        Assert.Contains(result.Warnings, w => w.Contains("(a+)+$", StringComparison.Ordinal));
    }

    private const string LotosCsv = """
        Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id
        2021-05-04;Wpłata;;;;PLN;20000;;;;1
        2021-05-04;Kupno;LTS.WA;200;60;PLN;;;;;2
        2023-02-01;Kupno;PKN.WA;35;65;PLN;;;;;3
        """;

    [Fact]
    public async Task Parallel_imports_of_the_same_file_into_one_account_do_not_duplicate_operations()
    {
        using var host = new TestHost();
        host.Quotes.Set("LTS.WA", 80m, "PLN", exchange: "WSE", name: "Grupa LOTOS SA");
        host.Quotes.Set("PKN.WA", 70m, "PLN", exchange: "WSE", name: "Orlen SA");
        var user = await host.RegisterAsync("jan");
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "start.csv", Parsed = await ParseAsync(host, LotosCsv.Split('\n')[0]) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));

        // Dwie karty (albo podwójne kliknięcie) - oba zapisy odczytałyby identyfikatory operacji, zanim pierwszy coś zapisze.
        var parsed = await ParseAsync(host, LotosCsv);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "lotos.csv", Parsed = parsed, AccountMapping = new() { ["csv-account"] = account.Id },
        }))));

        Assert.Equal(4, results.Sum(r => r.Imported));
        Assert.Equal(250m, Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings).Quantity);
    }

    [Fact]
    public async Task Failed_import_does_not_leave_the_new_account_behind()
    {
        using var host = new TestHost();
        host.Quotes.Set("LTS.WA", 80m, "PLN", exchange: "WSE", name: "Grupa LOTOS SA"); // PKN.WA niedostępne - zamiana akcji się nie uda
        var user = await host.RegisterAsync("jan");
        var csv = string.Join('\n', LotosCsv.Split('\n').Where(l => !l.Contains("PKN.WA", StringComparison.Ordinal)));

        for (var attempt = 0; attempt < 2; attempt++)
        {
            await Assert.ThrowsAsync<DomainException>(async () => await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "lotos.csv", Parsed = await ParseAsync(host, csv),
            }));
        }

        // Każda próba z „Utwórz nowe konto” zakładała konto, które zostawało puste.
        Assert.Empty(await host.Access.GetOwnAccountsAsync(user.Id));
    }

    [Fact]
    public async Task Known_merger_converts_shares_held_on_an_account_that_received_them_by_transfer()
    {
        using var host = new TestHost();
        host.Quotes.Set("PKN.WA", 70m, "PLN", exchange: "WSE", name: "Orlen SA");
        var user = await host.RegisterAsync("jan");
        var a = await host.CreateAccountAsync(user.Id, "Konto A");
        var b = await host.CreateAccountAsync(user.Id, "Konto B");
        await host.DepositAsync(user.Id, a, 20_000m, new DateTime(2021, 5, 4));
        var lotos = await host.AddInstrumentAsync("LTS.WA", 80m, "PLN", exchange: "WSE");
        // Jak z importu (wyciąg z przeniesieniem połączonym z obu kont) - bez zamiany dopisanej przy ręcznym zakupie.
        Domain.Transactions.Transaction Tx(TransactionType type, DateTime date) => new()
        {
            OwnerUserId = user.Id, BrokerAccountId = a.Id, Type = type, Date = date, SecuritiesAccountId = a.SecuritiesAccounts[0].Id,
            CashAccountId = type == TransactionType.Buy ? a.CashAccounts[0].Id : null, InstrumentId = lotos.Id, Quantity = 200,
            Price = 60m, PriceCurrency = "PLN", GrossAmount = type == TransactionType.Buy ? 12_000m : 0, Currency = "PLN",
            CounterSecuritiesAccountId = type == TransactionType.SecurityTransfer ? b.SecuritiesAccounts[0].Id : null,
            CounterBrokerAccountId = type == TransactionType.SecurityTransfer ? b.Id : null, CreatedAtUtc = DateTime.UnixEpoch,
        };
        await host.Get<Abstractions.ITransactionRepository>().AddRangeAsync(
            [Tx(TransactionType.Buy, new DateTime(2021, 5, 4, 10, 0, 0)), Tx(TransactionType.SecurityTransfer, new DateTime(2022, 3, 1))]);

        var warnings = new List<string>();
        var conversions = await host.Get<Services.CorporateActionsService>().KnownConversionsAsync(user.Id, [a.Id, b.Id], [], null, warnings, default);

        // Rachunek B ma akcje Lotosu tylko z przeniesienia - zamiana na 215 akcji Orlenu musi powstać właśnie tam.
        var conversion = Assert.Single(conversions);
        Assert.Equal((b.Id, b.SecuritiesAccounts[0].Id, 215m), (conversion.BrokerAccountId, conversion.SecuritiesAccountId!.Value, conversion.Quantity));
    }

    [Fact]
    public async Task Known_merger_missing_in_the_file_is_added_once_to_the_import_batch()
    {
        using var host = new TestHost();
        host.Quotes.Set("LTS.WA", 80m, "PLN", exchange: "WSE", name: "Grupa LOTOS SA");
        host.Quotes.Set("PKN.WA", 70m, "PLN", exchange: "WSE", name: "Orlen SA");
        var user = await host.RegisterAsync("jan");

        var first = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "lotos.csv", Parsed = await ParseAsync(host, LotosCsv),
        });

        Assert.Equal(4, first.Imported); // 3 z pliku + zamiana akcji
        Assert.Contains(first.Warnings, w => w.Contains("200 akcji LTS na 215 akcji PKN", StringComparison.Ordinal));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var pkn = Assert.Single(snapshot.Holdings);
        Assert.Equal(("PKN", 250m, 12000m + 35 * 65), (pkn.Symbol, pkn.Quantity, pkn.CostPln));

        // Ponowny import tego samego pliku do tego konta nie dubluje zamiany.
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var again = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "lotos.csv", Parsed = await ParseAsync(host, LotosCsv), AccountMapping = new() { ["csv-account"] = account.Id },
        });
        Assert.Equal(0, again.Imported);
        Assert.Equal(250m, Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings).Quantity);
    }

    [Fact]
    public async Task Merger_is_found_despite_a_duplicate_catalog_entry_and_a_repeated_import_restores_a_missing_conversion()
    {
        using var host = new TestHost();
        host.Quotes.Set("LTS.WA", 80m, "PLN", exchange: "WSE", name: "Grupa LOTOS SA");
        host.Quotes.Set("PKN.WA", 70m, "PLN", exchange: "WSE", name: "Orlen SA");
        // Pozostałość po wcześniejszym imporcie: drugi wpis Lotosu z tym samym ISIN-em, bez operacji.
        var stale = await host.AddInstrumentAsync("LOTOS.WA", 80m, "PLN", exchange: "WSE", name: "LOTOS");
        stale.Isin = "PLLOTOS00025";
        await host.Get<Abstractions.IInstrumentRepository>().UpdateAsync(stale);
        var user = await host.RegisterAsync("jan");

        var first = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "lotos.csv", Parsed = await ParseAsync(host, LotosCsv) });

        Assert.Contains(first.Warnings, w => w.Contains("200 akcji LTS na 215 akcji PKN", StringComparison.Ordinal));
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var repository = host.Get<Abstractions.ITransactionRepository>();
        var conversion = (await repository.GetByBrokerAccountsAsync([account.Id])).Single(t => t.Type == TransactionType.Conversion);

        await repository.DeleteAsync(conversion.Id);
        var again = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "lotos.csv", Parsed = await ParseAsync(host, LotosCsv), AccountMapping = new() { ["csv-account"] = account.Id },
        });

        Assert.Equal((1, 3), (again.Imported, again.SkippedDuplicates)); // tylko uzupełniona zamiana
        Assert.Equal(250m, Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings).Quantity);
    }

    private static async Task<ImportParseResult> ParseAsync(TestHost host, string csv)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        return await host.Import.ParseAsync("csv", stream, "lotos.csv");
    }
}
