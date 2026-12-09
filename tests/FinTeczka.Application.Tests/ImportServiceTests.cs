using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class ImportServiceTests
{
    private const string Csv = """
        Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id
        2025-01-02;Wpłata;;;;PLN;10000;;;Start;1
        2025-01-03;Kupno;PKN.WA;10;62,30;PLN;;3,00;;;2
        2025-02-03;Sprzedaż;PKN.WA;5;65,10;PLN;;3,00;;;3
        2025-03-03;Wpłata;;;;USD;1000;;;;4
        2025-03-04;Kupno;AAPL;2;185,20;USD;;1,00;;;5
        2025-05-15;Dywidenda;AAPL;;;USD;0,50;;0,08;;6
        """;

    private static async Task<ImportParseResult> ParseCsvAsync(TestHost host, string csv = Csv, string fileName = "moje-konto.csv")
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(csv));
        return await host.Import.ParseAsync("csv", stream, fileName);
    }

    [Fact]
    public async Task Commit_of_csv_creates_account_instruments_and_transactions()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var parsed = await ParseCsvAsync(host);

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "moje-konto.csv", Parsed = parsed });

        Assert.NotNull(result.BatchId);
        Assert.Equal(6, result.Imported);
        Assert.Equal(0, result.SkippedDuplicates);
        Assert.Equal(1, result.CreatedAccounts);
        Assert.Equal(2, result.CreatedInstruments);
        Assert.Empty(result.Warnings);

        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal("moje-konto", account.Name);
        Assert.Equal(["PLN", "USD"], account.CashAccounts.Select(c => c.Currency));
        var securities = Assert.Single(account.SecuritiesAccounts);
        Assert.Equal(account.CashAccounts[0].Id, securities.DefaultCashAccountId);

        var instruments = host.Get<IInstrumentRepository>();
        var pkn = await instruments.GetByQuoteSymbolAsync("PKN.WA");
        Assert.NotNull(pkn);
        Assert.Equal("PKN", pkn.Symbol);
        Assert.Equal("WSE", pkn.Exchange);
        Assert.Equal("PL", pkn.Country);
        Assert.Equal("generated", await host.Get<ILogoRepository>().GetSourceAsync(pkn.Id)); // awatar wygenerowany przez GeneratedLogoSource
        Assert.NotNull(await host.Get<ILogoRepository>().GetAsync(pkn.Id));
        Assert.NotNull(await instruments.GetByQuoteSymbolAsync("AAPL"));

        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Equal(6, txs.Count);
        Assert.All(txs, t => Assert.Equal(result.BatchId, t.ImportBatchId));
        Assert.All(txs, t => Assert.Equal("CSV", t.Source));
        Assert.Equal(["csv:1", "csv:2", "csv:3", "csv:4", "csv:5", "csv:6"], txs.Select(t => t.ExternalId!).Order(StringComparer.Ordinal));
        var buy = txs.Single(t => t.ExternalId == "csv:2");
        Assert.Equal(TransactionType.Buy, buy.Type);
        Assert.Equal(pkn.Id, buy.InstrumentId);
        Assert.Equal(623m, buy.GrossAmount);
        Assert.Equal(3m, buy.Fee);
        Assert.Equal(account.CashAccounts[0].Id, buy.CashAccountId);
        Assert.Equal(securities.Id, buy.SecuritiesAccountId);
        var usdBuy = txs.Single(t => t.ExternalId == "csv:5");
        Assert.Equal("USD", usdBuy.Currency);
        Assert.Equal(account.CashAccounts[1].Id, usdBuy.CashAccountId);

        var batch = Assert.Single(await host.Import.GetBatchesAsync(user.Id));
        Assert.Equal(result.BatchId, batch.Id);
        Assert.Equal(6, batch.TransactionCount);
        Assert.Equal("moje-konto.csv", batch.FileName);
        Assert.Equal(account.Id, batch.BrokerAccountId);
        Assert.Equal(TestHost.DefaultNow.UtcDateTime, batch.ImportedAtUtc);

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var cash = snapshot.Cash.ToDictionary(c => c.Currency, c => c.Balance);
        Assert.Equal(10_000m - 626m + 322.50m, cash["PLN"]);
        Assert.Equal(1000m - 371.40m + 0.42m, cash["USD"]);
        Assert.Equal(5m, snapshot.Holdings.Single(h => h.Symbol == "PKN").Quantity);
    }

    [Fact]
    public async Task Committing_the_same_file_again_into_the_same_account_skips_duplicates()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var first = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "a.csv", Parsed = await ParseCsvAsync(host) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));

        var second = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "a.csv",
            Parsed = await ParseCsvAsync(host),
            AccountMapping = new() { ["csv-account"] = account.Id },
        });

        Assert.NotNull(first.BatchId);
        Assert.Null(second.BatchId);
        Assert.Equal(0, second.Imported);
        Assert.Equal(6, second.SkippedDuplicates);
        Assert.Equal(0, second.CreatedAccounts);
        Assert.Equal(0, second.CreatedInstruments);
        Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal(6, (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).Count);
        Assert.Single(await host.Import.GetBatchesAsync(user.Id));

        // Plik z nowym wierszem: importowany jest tylko on.
        var extended = Csv + "\n2025-06-02;Wypłata;;;;PLN;100;;;;7";
        var third = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "b.csv", Parsed = await ParseCsvAsync(host, extended), AccountMapping = new() { ["csv-account"] = account.Id },
        });
        Assert.Equal(1, third.Imported);
        Assert.Equal(6, third.SkippedDuplicates);
    }

    [Fact]
    public async Task Csv_files_of_two_accounts_numbered_from_one_are_both_imported_in_full()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "xtb.csv", Parsed = await ParseCsvAsync(host, fileName: "xtb.csv") });
        const string other = """
            Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id
            2025-04-01;Wpłata;;;;PLN;5000;;;Start;1
            2025-04-02;Kupno;CDR.WA;10;250;PLN;;5,00;;;2
            2025-05-02;Sprzedaż;CDR.WA;4;260;PLN;;5,00;;;3
            """;

        var second = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "mbank.csv", Parsed = await ParseCsvAsync(host, other, "mbank.csv") });

        // Numeracja wierszy jest unikalna tylko w pliku jednego konta - te same Id w innym koncie to nie duplikaty (ale ostrzeżenie).
        Assert.Equal((3, 0), (second.Imported, second.SkippedDuplicates));
        Assert.Contains(second.Warnings, w => w.Contains("3 operacji ma identyfikatory występujące już w innym koncie", StringComparison.Ordinal));
        var mbank = (await host.Access.GetOwnAccountsAsync(user.Id)).Single(a => a.Name == "mbank");
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(5000m - 2505m + 1035m, snapshot.Accounts.Single(a => a.Account.Id == mbank.Id).Cash.Single().Balance);

        // Ponowny import do tego samego konta nadal rozpoznaje duplikaty.
        var again = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "mbank.csv", Parsed = await ParseCsvAsync(host, other, "mbank.csv"), AccountMapping = new() { ["csv-account"] = mbank.Id },
        });
        Assert.Equal((0, 3), (again.Imported, again.SkippedDuplicates));
    }

    [Fact]
    public async Task Mapping_to_an_existing_account_adds_missing_cash_accounts()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var existing = await host.CreateAccountAsync(user.Id, "Moje XTB");

        var result = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "x.csv", Parsed = await ParseCsvAsync(host), AccountMapping = new() { ["csv-account"] = existing.Id },
        });

        Assert.Equal(0, result.CreatedAccounts);
        Assert.Equal(6, result.Imported);
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal("Moje XTB", account.Name);
        Assert.Equal(["PLN", "USD"], account.CashAccounts.Select(c => c.Currency));
        Assert.Single(account.SecuritiesAccounts);

        // Nie można importować do cudzego konta.
        var other = await host.RegisterAsync("ola");
        var parsedAgain = await ParseCsvAsync(host);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = other.Id, FileName = "x.csv", Parsed = parsedAgain, AccountMapping = new() { ["csv-account"] = existing.Id },
        }));
    }

    [Fact]
    public async Task Undo_removes_the_batch_and_its_transactions()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "a.csv", Parsed = await ParseCsvAsync(host) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        await host.DepositAsync(user.Id, account, 50m, new DateTime(2025, 7, 1)); // ręczna operacja zostaje
        var other = await host.RegisterAsync("ola");

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Import.UndoAsync(other.Id, result.BatchId!.Value));
        Assert.Equal(6, await host.Import.UndoAsync(user.Id, result.BatchId!.Value));

        var remaining = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Equal([50m], remaining.Select(t => t.GrossAmount));
        Assert.Empty(await host.Import.GetBatchesAsync(user.Id));
        Assert.NotNull(await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("PKN.WA")); // katalog instrumentów zostaje
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Import.UndoAsync(user.Id, result.BatchId.Value));
    }

    [Fact]
    public async Task Commit_of_mock_broker_import_creates_demo_account()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var parsed = await host.Import.ParseAsync("xtb-demo", Stream.Null, "eksport.xlsx");
        Assert.True(parsed.IsMockData);

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "eksport.xlsx", Parsed = parsed });

        Assert.Equal(17, result.Imported);
        Assert.Equal(1, result.CreatedAccounts);
        Assert.Equal(4, result.CreatedInstruments);
        Assert.Contains(result.Warnings, w => w.Contains("demonstracyjnym", StringComparison.Ordinal));
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal("XTB (demo)", account.Name);
        Assert.Equal(BrokerKind.Xtb, account.Broker);
        Assert.Equal(["PLN", "EUR"], account.CashAccounts.Select(c => c.Currency));

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var quantities = snapshot.Holdings.ToDictionary(h => h.Symbol, h => h.Quantity);
        Assert.Equal(70m, quantities["PKN"]);
        Assert.Equal(25m, quantities["CDR"]);
        Assert.Equal(25m, quantities["ALR"]);
        Assert.Equal(40m, quantities["VWCE"]);
        Assert.Equal("XTB (demo)", Assert.Single(await host.Import.GetBatchesAsync(user.Id)).Source);
    }

    [Fact]
    public async Task FindDuplicates_marks_already_imported_operations_before_commit_and_keeps_new_ones()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var first = await host.Import.ParseAsync("xtb-demo", Stream.Null, "xtb-1.xlsx");
        var commit = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "xtb-1.xlsx", Parsed = first });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));

        // Ponowny import tego samego raportu + 1 nowa operacja dopisana na końcu.
        var second = await host.Import.ParseAsync("xtb-demo", Stream.Null, "xtb-2.xlsx");
        var originalCount = second.Transactions.Count;
        second.Transactions.Add(new ImportedTransaction
        {
            ExternalId = "demo-xtb-nowa-999",
            Type = TransactionType.Deposit,
            Date = host.Get<IAppClock>().Today.ToDateTime(new TimeOnly(12, 0)),
            CashKey = second.Accounts[0].CashAccounts[0].Key,
            GrossAmount = 500m,
            Currency = "PLN",
        });

        var mapping = new Dictionary<string, Guid?> { [second.Accounts[0].Key] = account.Id };
        var duplicates = await host.Import.FindDuplicatesAsync(user.Id, second, mapping);

        Assert.Equal(commit.Imported, duplicates.Count);
        Assert.Equal(originalCount, duplicates.Count);
        Assert.DoesNotContain(originalCount, duplicates);
        for (var i = 0; i < originalCount; i++)
        {
            Assert.Contains(i, duplicates);
        }
    }

    [Fact]
    public async Task FindDuplicates_matches_by_content_like_the_commit_when_the_broker_has_two_report_formats()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Broker", additionalCurrencies: "USD");
        await host.AddInstrumentAsync("TSTX", 10m, "USD");

        // Ten sam okres w dwóch formatach raportu: operacje gotówkowe mają w każdym inne identyfikatory.
        ImportParseResult Report(string format, bool withNewFee)
        {
            var parsed = new ImportParseResult { Source = "Broker", MatchExistingByContent = true };
            parsed.Accounts.Add(new ImportedBrokerAccount("acc", "Broker", BrokerKind.Other, "USD", [new ImportedCashAccount("usd", "USD", "USD")], []));
            parsed.Instruments.Add(new ImportedInstrument("TSTX", "TSTX", "Testowa Spółka X", "USD", Domain.Instruments.InstrumentType.Stock, QuoteSymbol: "TSTX"));
            parsed.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"{format}:dywidenda", Type = TransactionType.Dividend, Date = new DateTime(2025, 6, 10), CashKey = "usd",
                InstrumentKey = "TSTX", Quantity = 20m, GrossAmount = 23.80m, Tax = 3.57m, Currency = "USD",
            });
            parsed.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"{format}:oplata", Type = TransactionType.Fee, Date = new DateTime(2025, 7, 1), CashKey = "usd", GrossAmount = 10m, Currency = "USD",
            });
            if (withNewFee)
            {
                parsed.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = $"{format}:oplata-2", Type = TransactionType.Fee, Date = new DateTime(2025, 8, 1), CashKey = "usd", GrossAmount = 10m, Currency = "USD",
                });
            }

            return parsed;
        }

        var mapping = new Dictionary<string, Guid?> { ["acc"] = account.Id };
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "raport.csv", Parsed = Report("csv", withNewFee: false), AccountMapping = mapping, ResolveInstrumentsOnline = false,
        });

        var second = Report("flex", withNewFee: true);
        var duplicates = await host.Import.FindDuplicatesAsync(user.Id, second, mapping);

        // Podgląd zapowiada to, co zrobi zapis: dywidenda i opłata rozpoznane po treści, nowa opłata do dodania.
        Assert.Equal([0, 1], duplicates.Order());
        var commit = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "raport.xml", Parsed = Report("flex", withNewFee: true), AccountMapping = mapping, ResolveInstrumentsOnline = false,
        });
        Assert.Equal((1, 2), (commit.Imported, commit.SkippedDuplicates));
    }

    [Fact]
    public async Task FindDuplicates_does_not_announce_skipping_a_transfer_that_replaces_its_separately_saved_sides()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Broker");
        var mapping = new Dictionary<string, Guid?> { ["acc"] = account.Id };

        ImportParseResult Report(params ImportedTransaction[] operations)
        {
            var parsed = new ImportParseResult { Source = "Broker" };
            parsed.Accounts.Add(new ImportedBrokerAccount("acc", "Broker", BrokerKind.Other, "PLN", [new ImportedCashAccount("pln", "PLN", "PLN")], []));
            parsed.Transactions.AddRange(operations);
            return parsed;
        }

        ImportedTransaction Operation(string id, TransactionType type) =>
            new() { ExternalId = id, Type = type, Date = new DateTime(2025, 5, 5), CashKey = "pln", GrossAmount = 100m, Currency = "PLN" };

        // Dwie strony przeniesienia zapisane z osobnych wyciągów jako zwykłe operacje.
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "wyciagi.csv", AccountMapping = mapping,
            Parsed = Report(Operation("wyciag-a:wydanie", TransactionType.Withdrawal), Operation("wyciag-b:przyjecie", TransactionType.Deposit)),
        });

        // Oba wyciągi razem dają jedno przeniesienie: zapis zastąpi nim zapisane strony, więc podgląd nie może zapowiadać pominięcia.
        var joined = Report(Operation(ImportedTransaction.CombineIds("wyciag-a:wydanie", "wyciag-b:przyjecie")!, TransactionType.CashTransfer));
        Assert.Empty(await host.Import.FindDuplicatesAsync(user.Id, joined, mapping));

        // Te same identyfikatory przy zwykłej operacji (bez łączenia stron) to dalej duplikat.
        var plain = Report(Operation(ImportedTransaction.CombineIds("wyciag-a:wydanie", "wyciag-b:przyjecie")!, TransactionType.Deposit));
        Assert.Equal([0], await host.Import.FindDuplicatesAsync(user.Id, plain, mapping));
    }

    [Fact]
    public async Task FindDuplicates_respects_account_scope_when_external_ids_are_scoped_to_account()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var a1 = await host.CreateAccountAsync(user.Id, "Konto 1");
        var a2 = await host.CreateAccountAsync(user.Id, "Konto 2");

        ImportParseResult BuildScoped()
        {
            var p = new ImportParseResult { Source = "CSV", ExternalIdsScopedToAccount = true };
            p.Accounts.Add(new ImportedBrokerAccount("acc", "CSV", BrokerKind.Other, "PLN", [new ImportedCashAccount("c", "PLN", "PLN")], []));
            p.Transactions.Add(new ImportedTransaction
            {
                ExternalId = "csv:row-1",
                Type = TransactionType.Deposit,
                Date = new DateTime(2025, 5, 1),
                CashKey = "c",
                GrossAmount = 100m,
                Currency = "PLN",
            });
            return p;
        }

        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "k1.csv",
            Parsed = BuildScoped(),
            AccountMapping = new Dictionary<string, Guid?> { ["acc"] = a1.Id },
        });

        var reimport = BuildScoped();
        Assert.Contains(0, await host.Import.FindDuplicatesAsync(user.Id, reimport, new Dictionary<string, Guid?> { ["acc"] = a1.Id }));
        Assert.Empty(await host.Import.FindDuplicatesAsync(user.Id, reimport, new Dictionary<string, Guid?> { ["acc"] = a2.Id }));
        Assert.Empty(await host.Import.FindDuplicatesAsync(user.Id, reimport, new Dictionary<string, Guid?> { ["acc"] = null }));
    }

    [Fact]
    public async Task Dropped_file_is_recognized_by_content_without_choosing_the_source()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        // CSV: z formatów o tym rozszerzeniu pasuje tylko uniwersalny (importer demonstracyjny nie bierze udziału - przyjąłby każdy plik).
        var csv = await host.Import.RecognizeAsync([new ImportFile("moje-konto.csv", Encoding.UTF8.GetBytes(Csv))], user.Id);
        var only = Assert.Single(csv.Candidates);
        Assert.Equal(("csv", 6), (only.Importer.Key, only.Parsed.Transactions.Count));

        // XML: Portfolio Performance, nie Flex Query z Interactive Brokers.
        var xml = await host.Import.RecognizeAsync(
            [new ImportFile("portfel.xml", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.PortfolioPerformanceSamples.XPathStyle))], user.Id);
        Assert.Equal("portfolio-performance", Assert.Single(xml.Candidates).Importer.Key);

        // Rozszerzenie spoza formatów - próbują wszystkie.
        var renamed = await host.Import.RecognizeAsync([new ImportFile("eksport.dat", Encoding.UTF8.GetBytes(Csv))], user.Id);
        Assert.Equal("csv", Assert.Single(renamed.Candidates).Importer.Key);
    }

    [Fact]
    public async Task Trade_lists_of_polish_brokers_are_recognized_by_their_columns()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        async Task<string> RecognizedAs(string fileName, string text) =>
            Assert.Single((await host.Import.RecognizeAsync([new ImportFile(fileName, Encoding.UTF8.GetBytes(text))], user.Id)).Candidates).Importer.Key;

        Assert.Equal("bm-pekao", await RecognizedAs("historia.txt",
            "Nr zlecenia\tData i czas\tData rozliczenia\tNazwa\tK/S\tRynek\tLiczba\tZrealizowano\tCena\tProwizja\tWartość\tWaluta\n"
            + "1\t08-07-2025 09:37\t\tKGHM\tK\tGPW A\t10\t10\t150,00\t5,00\t1.505,00\tPLN\t\n"));
        Assert.Equal("pko-supermakler", await RecognizedAs("historia.csv",
            "Czas zawarcia;Walor(Portfel);Oferta;Ilość;Kurs;Kurs - waluta;Wartość;Wartość - waluta;Prowizja;Prowizja - waluta;Nr.transakcji;Data rozliczenia;"
            + "Kwota nieopłacona;Status zlecenia;ID zlecenia;Giełda;Kurs przewalutowania;\n"
            + "2025-03-14 10:21:07;KGHM;K;10;150,00;PLN;1500,00;PLN;5,00;PLN;T0000000000001;2025-03-18;Nie dotyczy;Wykonane;1;POL-GPW;;\n"));
        Assert.Equal("mbank-minwestor", await RecognizedAs("transakcje.csv",
            "Walor;Giełda;K/S;Liczba;Kurs;Waluta;Wartość;Prowizja;Czas transakcji;Waluta rozliczenia;Kurs Przewalutowania\n"
            + "KGHM;GPW;Kupno;10;150,00;PLN;1500,00;5,00;14.03.2025 10:21:07;PLN;\n"));
    }

    [Fact]
    public async Task Unknown_file_gives_no_source_and_the_reasons_of_formats_with_its_extension()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        var recognition = await host.Import.RecognizeAsync([new ImportFile("zakupy.csv", Encoding.UTF8.GetBytes("Sklep;Kwota\nPiekarnia;12,50\n"))], user.Id);

        Assert.Empty(recognition.Candidates);
        Assert.Contains(recognition.Rejections, r => r.StartsWith("Trade Republic: ", StringComparison.Ordinal));
        Assert.Contains(recognition.Rejections, r => r.StartsWith("Uniwersalny CSV (FinTeczka): ", StringComparison.Ordinal));
        Assert.DoesNotContain(recognition.Rejections, r => r.StartsWith("XTB", StringComparison.Ordinal)); // XLSX - nie ten plik
        await Assert.ThrowsAsync<DomainException>(() => host.Import.RecognizeAsync([], user.Id));
    }

    [Fact]
    public async Task Commit_of_portfolio_performance_file_builds_accounts_holdings_and_transfers()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.PortfolioPerformanceSamples.XPathStyle));
        var parsed = await host.Import.ParseAsync("portfolio-performance", stream, "portfel.xml");

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "portfel.xml", Parsed = parsed });

        Assert.Empty(result.Warnings);
        Assert.Equal(7, result.Imported);
        Assert.Equal(2, result.CreatedAccounts);
        Assert.Equal(2, result.CreatedInstruments);
        var accounts = (await host.Access.GetOwnAccountsAsync(user.Id)).ToDictionary(a => a.Name);
        var broker = accounts["mBank eMakler"];
        var revolut = accounts["Revolut EUR"];
        Assert.Equal(BrokerKind.MBank, broker.Broker);
        Assert.Equal(["mBank PLN"], broker.CashAccounts.Select(c => c.Name));
        Assert.Single(broker.SecuritiesAccounts);
        Assert.Equal(BrokerKind.Revolut, revolut.Broker);
        Assert.Equal(["EUR"], revolut.CashAccounts.Select(c => c.Currency));
        Assert.Empty(revolut.SecuritiesAccounts);

        var exchange = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([revolut.Id]),
            t => t.Type == TransactionType.CurrencyExchange);
        Assert.Equal(broker.Id, exchange.BrokerAccountId);
        Assert.Equal(revolut.Id, exchange.CounterBrokerAccountId);
        Assert.Equal(revolut.CashAccounts[0].Id, exchange.CounterCashAccountId);

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var holdings = snapshot.Holdings.ToDictionary(h => h.Symbol, h => h.Quantity);
        Assert.Equal(3m, holdings["AAPL"]);
        Assert.Equal(10m, holdings["EUNL"]);
        var cash = snapshot.Cash.ToDictionary(c => c.Currency, c => c.Balance);
        Assert.Equal(10_000m - 4010m + 1633m + 10.20m - 2000m, cash["PLN"]);
        Assert.Equal(465.12m + 1.50m, cash["EUR"]);
        Assert.DoesNotContain(snapshot.Warnings, w => w.Contains("bez odpowiadającego nabycia", StringComparison.Ordinal));

        // Ponowny import do tych samych kont - wszystko rozpoznane jako duplikaty.
        using var again = new MemoryStream(Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.PortfolioPerformanceSamples.XPathStyle));
        var second = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "portfel.xml",
            Parsed = await host.Import.ParseAsync("portfolio-performance", again, "portfel.xml"),
            AccountMapping = new() { ["port-1"] = broker.Id, ["acc:acc-eur"] = revolut.Id },
        });
        Assert.Equal(0, second.Imported);
        Assert.Equal(7, second.SkippedDuplicates);
    }

    [Fact]
    public async Task Portfolio_performance_delivery_in_reference_currency_keeps_pln_cost_of_foreign_security()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("AAPL", 200m, "USD", name: "Apple Inc.");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.PortfolioPerformanceSamples.DeliveryInReferenceCurrency));
        var parsed = await host.Import.ParseAsync("portfolio-performance", stream, "portfel.xml");

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "portfel.xml", Parsed = parsed });

        Assert.Equal(1, result.Imported);
        var delivery = Assert.Single(await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter())).Transaction;
        Assert.Equal((TransactionType.DeliveryIn, (Guid?)null, "PLN", 7000m, 20m, 175m, "USD", 4m),
            (delivery.Type, delivery.CashAccountId, delivery.Currency, delivery.GrossAmount, delivery.Fee, delivery.Price, delivery.PriceCurrency, delivery.FxRate));

        // Kwota w PLN nie może być drugi raz mnożona przez kurs USD (koszt 28 080 zł i średnia 702 USD).
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var holding = Assert.Single(snapshot.Holdings);
        Assert.Equal((10m, 7020m, 175.5m), (holding.Quantity, holding.CostPln, holding.AveragePrice));
        Assert.Equal(8000m, holding.ValuePln); // 10 × 200 USD × 4,00
        Assert.Equal(980m, holding.UnrealizedPln);
        Assert.Equal(7020m, snapshot.NetDepositsPln);
    }

    [Fact]
    public async Task Commit_imports_price_history_only_for_instruments_without_quote_symbol()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.PortfolioPerformanceSamples.IdReferenceStyleWithBondDividend));
        var parsed = await host.Import.ParseAsync("portfolio-performance", stream, "portfel.xml");

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "portfel.xml", Parsed = parsed });

        Assert.Equal(7, result.Imported); // 6 operacji i dywidenda z obligacji
        Assert.Equal(3, result.CreatedInstruments);
        var instruments = host.Get<IInstrumentRepository>();
        var prices = host.Get<IPriceHistoryRepository>();
        var bond = await instruments.GetByIsinAsync("PLPKN0000123", user.Id); // bez symbolu notowań - walor prywatny importującego
        Assert.NotNull(bond);
        Assert.Null(bond.QuoteSymbol);
        Assert.Equal(Domain.Instruments.InstrumentType.Bond, bond.Type);
        Assert.Equal([(new DateOnly(2024, 5, 31), 101.50m)], (await prices.GetAsync(bond.Id)).Select(p => (p.Date, p.Close)));
        var msft = await instruments.GetByQuoteSymbolAsync("MSFT");
        Assert.NotNull(msft);
        Assert.Empty(await prices.GetAsync(msft.Id)); // notowania pobierze dostawca

        var accounts = (await host.Access.GetOwnAccountsAsync(user.Id)).ToDictionary(a => a.Name);
        var transfer = Assert.Single(await host.Transactions.GetAsync(user.Id, user.Id, new Services.TransactionFilter { Type = TransactionType.CashTransfer }));
        Assert.Equal(accounts["XTB Akcje"].Id, transfer.Transaction.BrokerAccountId);
        Assert.Equal(accounts["Lokata PLN"].Id, transfer.Transaction.CounterBrokerAccountId);
        Assert.Equal(1000m, transfer.Transaction.CounterAmount);
    }

    [Fact]
    public async Task Import_by_regular_user_does_not_change_shared_catalog_instruments()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy zarejestrowany użytkownik jest administratorem
        var user = await host.RegisterAsync("jan");
        var instruments = host.Get<IInstrumentRepository>();
        var prices = host.Get<IPriceHistoryRepository>();
        var fund = new Domain.Instruments.Instrument
        {
            Symbol = "TFI1", Name = "Fundusz TFI", Currency = "PLN", Type = Domain.Instruments.InstrumentType.Fund, Isin = "PLTFI0000017", Country = "PL",
        };
        var apple = new Domain.Instruments.Instrument
        {
            Symbol = "AAPL", Name = "Apple Inc.", Currency = "USD", Type = Domain.Instruments.InstrumentType.Stock, QuoteSymbol = "AAPL", Exchange = "NMS",
            Country = "US",
        };
        var stock = new Domain.Instruments.Instrument { Symbol = "ABC", Name = "ABC Corp", Currency = "USD", Type = Domain.Instruments.InstrumentType.Stock };
        // Z wyszukiwarki notowań, giełda bez znanego kraju - w PIT-38 zagraniczny ze względu na walutę.
        var otc = new Domain.Instruments.Instrument
        {
            Symbol = "XYZ", Name = "XYZ Holdings", Currency = "USD", Type = Domain.Instruments.InstrumentType.Stock, QuoteSymbol = "XYZ", Exchange = "PNK",
        };
        foreach (var instrument in new[] { fund, apple, stock, otc })
        {
            await instruments.AddAsync(instrument);
        }

        host.Quotes.Set("XYZ", 5m, "USD", exchange: "PNK", name: "XYZ Holdings");
        host.Quotes.SearchAliases["PL0000000002"] = "XYZ";
        await prices.UpsertAsync([new Domain.Instruments.PricePoint { InstrumentId = fund.Id, Date = new DateOnly(2025, 5, 30), Close = 100m }]);
        var parsed = new ImportParseResult { Source = "test" };
        parsed.Accounts.Add(new ImportedBrokerAccount("a", "Konto", BrokerKind.Other, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")], []));
        parsed.Instruments.Add(new ImportedInstrument("tfi", "TFI1", "Fundusz TFI", "PLN", Domain.Instruments.InstrumentType.Fund, "PLTFI0000017",
            Prices: [(new DateOnly(2025, 5, 30), 0.01m), (new DateOnly(2025, 6, 30), 101m)]));
        parsed.Instruments.Add(new ImportedInstrument("aapl", "AAPL", "Apple Inc.", "USD", Domain.Instruments.InstrumentType.Stock, "PL0000000001"));
        parsed.Instruments.Add(new ImportedInstrument("abc", "ABC", "ABC Corp", "USD", Domain.Instruments.InstrumentType.Stock, "US0000000003"));
        // Rozpoznany w wyszukiwarce notowań po ISIN-ie z pliku - jako instrument, który już jest w katalogu.
        parsed.Instruments.Add(new ImportedInstrument("xyz", "XYZH", "XYZ Holdings", "USD", Domain.Instruments.InstrumentType.Stock, "PL0000000002"));

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "portfel.xml", Parsed = parsed });

        // Historia cen jest wspólna dla wszystkich: zapisane notowanie zostaje, brakujący dzień jest dopisany.
        Assert.Equal([(new DateOnly(2025, 5, 30), 100m), (new DateOnly(2025, 6, 30), 101m)], (await prices.GetAsync(fund.Id)).Select(p => (p.Date, p.Close)));
        Assert.Contains(result.Warnings, w => w.Contains("Pominięto 1 notowań", StringComparison.Ordinal));
        // ISIN (dopasowania w importach i zdarzeniach korporacyjnych innych) i kraj emitenta (PIT-38) zmienia tylko administrator.
        async Task<(string?, string?)> IsinAndCountry(Domain.Instruments.Instrument instrument) =>
            ((await instruments.GetByIdAsync(instrument.Id))!.Isin, (await instruments.GetByIdAsync(instrument.Id))!.Country);
        Assert.Equal((null, "US"), await IsinAndCountry(apple));
        Assert.Equal((null, null), await IsinAndCountry(stock));
        Assert.Equal((null, null), await IsinAndCountry(otc));
        Assert.Contains(result.Warnings, w => w.StartsWith("Nie uzupełniono ISIN-u instrumentów z katalogu (3): AAPL, ABC, XYZ", StringComparison.Ordinal));
        Assert.Equal(0, result.CreatedInstruments);

        result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = admin.Id, FileName = "portfel.xml", Parsed = parsed });

        Assert.Equal([0.01m, 101m], (await prices.GetAsync(fund.Id)).Select(p => p.Close));
        Assert.Equal(("US0000000003", "US"), await IsinAndCountry(stock));
        Assert.Equal(("PL0000000002", "PL"), await IsinAndCountry(otc));
        Assert.DoesNotContain(result.Warnings, w => w.StartsWith("Nie uzupełniono ISIN-u", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Importers_are_listed_with_real_ones_first_and_unknown_or_broken_input_is_reported()
    {
        using var host = new TestHost();

        var importers = host.Import.Importers;
        Assert.Equal(["bm-pekao", "bossa", "csv", "freetrade", "ibkr", "ibkr-flex", "lightyear", "mbank", "mbank-minwestor", "obligacje-skarbowe",
                "pko-supermakler", "portfolio-performance", "revolut-invest", "scalable-capital", "schwab", "trade-republic", "trading212", "xtb", "xtb-demo"],
            importers.Select(i => i.Key).Order(StringComparer.Ordinal));
        Assert.True(importers[^1].IsMock);
        Assert.Throws<DomainException>(() => host.Import.GetImporter("nieznany"));

        using var garbage = new MemoryStream(Encoding.UTF8.GetBytes("to nie jest XML"));
        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Import.ParseAsync("portfolio-performance", garbage, "plik.xml"));
        Assert.Contains("Nie udało się odczytać pliku", ex.Message, StringComparison.Ordinal);

        using var binary = new MemoryStream(Encoding.ASCII.GetBytes("PPPBV1xxxx"));
        await Assert.ThrowsAsync<DomainException>(() => host.Import.ParseAsync("PORTFOLIO-PERFORMANCE", binary, "plik.portfolio"));
    }

    private static ImportFile IbkrStatement(string name = "U1234567.csv") =>
        new(name, Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.Statement));

    [Fact]
    public async Task Transfer_between_ib_accounts_keeps_cost_and_is_not_duplicated_by_importing_one_statement_again()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var both = await host.Import.ParseAsync("ibkr",
        [
            new ImportFile("U7654321.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.TransferredAccount)),
            new ImportFile("U9999999.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.ReceivingAccount)),
        ]);
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "oba.csv", Parsed = both, IncludeOpeningBalances = true, ResolveInstrumentsOnline = false,
        });

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var source = snapshot.Accounts.Single(a => a.Account.AccountNumber == "U7654321");
        var target = snapshot.Accounts.Single(a => a.Account.AccountNumber == "U9999999");
        Assert.Empty(source.Holdings);
        Assert.All(source.Cash, c => Assert.Equal(0m, c.Balance));
        Assert.Equal(13.65m, target.Cash.Single(c => c.Currency == "USD").Balance);
        var aaa = target.Holdings.Single(h => h.Symbol == "AAA");
        Assert.Equal(12m, aaa.Quantity);
        Assert.Equal(50.86m, Math.Round(aaa.AveragePrice, 2)); // (10 szt. po 50 + 2 po 55 z prowizją 0,35) / 12 z konta źródłowego, nie 60 z dnia przeniesienia
        // Spin-off: 32 × 0,25 / 100 = 8% kosztu PRNT przechodzi na CHLD (jak w IB), sprzedany ułamek 0,5 szt. kosztował 16.
        Assert.Equal(92m, target.Holdings.Single(h => h.Symbol == "PRNT").AveragePrice);
        Assert.Equal(32m, target.Holdings.Single(h => h.Symbol == "CHLD").AveragePrice);
        Assert.Empty(snapshot.Warnings);

        var again = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "U9999999.csv",
            Parsed = await host.Import.ParseAsync("ibkr", [new ImportFile("U9999999.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.ReceivingAccount))]),
            AccountMapping = new() { ["ibkr-U9999999"] = target.Account.Id }, ResolveInstrumentsOnline = false,
        });

        Assert.Equal((0, 4), (again.Imported, again.SkippedDuplicates)); // 3 przyjęcia papierów i wpłata - strony zaimportowanych przeniesień
    }

    [Fact]
    public async Task Ib_currency_exchanges_keep_fractions_of_a_grosz_so_the_balance_matches_the_broker()
    {
        // IB księguje wymiany z ułamkami grosza i z nich liczy saldo; konto na koniec przelewa na inne konto dokładnie to, co zostało.
        // 1000 PLN - 100,3049 - 40,1249 = 859,5702 PLN; 25 + 10 = 35 USD. Wymiany zaokrąglone do groszy zostawiałyby na koncie 0,01 zł.
        const string statement = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2025 - March 31, 2025"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U1234567
            Account Information,Data,Base Currency,USD
            Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,,Proceeds,Comm in USD,,,MTM in USD,Code
            Trades,Data,Order,Forex,PLN,USD.PLN,"2025-02-03, 10:15:01",25,4.012196,,-100.3049,0,,,0,
            Trades,Data,Order,Forex,PLN,USD.PLN,"2025-02-10, 11:00:00",10,4.01249,,-40.1249,0,,,0,
            Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
            Deposits & Withdrawals,Data,PLN,2025-01-10,Electronic Fund Transfer,1000
            Deposits & Withdrawals,Data,PLN,2025-03-20,Internal (Transfer to U7654321),-859.5702
            Deposits & Withdrawals,Data,USD,2025-03-20,Internal (Transfer to U7654321),-35
            """;
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        await ImportAsync(host, user.Id, new ImportFile("U1234567.csv", Encoding.UTF8.GetBytes(statement)));

        var account = (await host.Access.GetOwnAccountsAsync(user.Id)).Single();
        var stored = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Equal([(100.3049m, 25m), (40.1249m, 10m)], stored.Where(t => t.Type == TransactionType.CurrencyExchange).OrderBy(t => t.Date).Select(t => (t.GrossAmount, t.CounterAmount ?? 0)));
        // Suma operacji każdego rachunku wychodzi dokładnie na zero - nie tylko po zaokrągleniu salda do groszy.
        Assert.All(account.CashAccounts, cash => Assert.Equal(0m,
            stored.Where(t => t.CashAccountId == cash.Id).Sum(t => t.CashEffect) + stored.Where(t => t.CounterCashAccountId == cash.Id).Sum(t => t.CounterCashEffect)));
        Assert.All((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Accounts.Single().Cash, c => Assert.Equal(0m, c.Balance));
    }

    private static ImportFile Transferred => new("U7654321.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.TransferredAccount));
    private static ImportFile Receiving => new("U9999999.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.ReceivingAccount));

    /// <summary>Import po kolei; mapowanie: klucz konta z pliku → istniejące konto (brak = nowe konto).</summary>
    private static async Task<ImportCommitResult> ImportAsync(TestHost host, Guid userId, ImportFile file, Dictionary<string, Guid?>? mapping = null) =>
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = userId, FileName = file.FileName, Parsed = await host.Import.ParseAsync("ibkr", [file]),
            AccountMapping = mapping ?? [], IncludeOpeningBalances = mapping is null or { Count: 0 }, ResolveInstrumentsOnline = false,
        });

    private static void AssertTransferKeptFifo(PortfolioSnapshot snapshot, AccountView holder)
    {
        Assert.Empty(snapshot.Warnings);
        Assert.All(snapshot.Accounts.SelectMany(a => a.Cash), c => Assert.True(c.Balance >= 0, $"{c.Name}: {c.Balance}"));
        var aaa = holder.Holdings.Single(h => h.Symbol == "AAA");
        Assert.Equal(12m, aaa.Quantity);
        // Partie z konta źródłowego (10 szt. ze stanu początkowego 01.01 i 2 kupione 01.03), nie jedna partia z dnia przeniesienia.
        Assert.Equal([new DateTime(2024, 1, 1), new DateTime(2024, 3, 1, 15, 0, 0)], aaa.Lots.Select(l => l.OpenDate));
        Assert.Equal(13.65m, holder.Cash.Single(c => c.Currency == "USD").Balance);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_joined_across_imports_is_placed_before_same_day_sales_on_the_receiving_account(bool sourceFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var receiving = new ImportFile("U9999999.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.ReceivingAccount
            .Replace("Open Positions,Data,Summary,Stocks,USD,AAA,12,1,50.2,602.4,61,732,129.6,\n", string.Empty, StringComparison.Ordinal)
            .Replace("Transfers,Header,", """
                Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
                Trades,Data,Order,Stocks,USD,AAA,"2024-10-17, 10:05:00",-12,61,61,732,-1,-602.4,128.6,0,C
                Transfers,Header,
                """, StringComparison.Ordinal)));
        await ImportAsync(host, user.Id, sourceFirst ? Transferred : receiving);
        await ImportAsync(host, user.Id, sourceFirst ? receiving : Transferred);

        var accounts = await host.Access.GetOwnAccountsAsync(user.Id);
        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync(accounts.Select(a => a.Id).ToList());
        var aaa = await host.Get<IInstrumentRepository>().GetBySymbolAsync("AAA", null, user.Id);
        var transfer = Assert.Single(txs, t => t.Type == TransactionType.SecurityTransfer && t.InstrumentId == aaa!.Id);
        Assert.Equal(new DateTime(2024, 10, 17), transfer.Date); // przed sprzedażą z 10:05 - sprzedaż dostaje partie z kosztem
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.DoesNotContain(snapshot.Accounts.SelectMany(a => a.Holdings), h => h.Symbol == "AAA");
    }

    [Fact]
    public void Transfer_time_is_after_the_source_operations_and_before_the_target_ones_of_that_day()
    {
        var day = new DateTime(2024, 10, 17);
        DateTime At(int h, int m) => day.AddHours(h).AddMinutes(m);

        Assert.Equal((day, false), ImportTransfers.TransferTime(At(23, 59), [], [At(10, 5)]));             // sprzedaż na docelowym o 10:05
        Assert.Equal((At(15, 0).AddSeconds(1), false), ImportTransfers.TransferTime(day, [At(15, 0)], [])); // zakup na źródłowym o 15:00
        Assert.Equal((At(9, 0).AddSeconds(1), false), ImportTransfers.TransferTime(day, [At(9, 0), day.AddDays(-1)], [At(14, 0)]));
        Assert.Equal((At(12, 0), true), ImportTransfers.TransferTime(day, [At(14, 0)], [At(10, 5)]));      // przeplatają się
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_imported_in_separate_imports_in_any_order_joins_into_one_keeping_lots(bool sourceFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var first = await ImportAsync(host, user.Id, sourceFirst ? Transferred : Receiving);
        Assert.Contains(first.Warnings, w => w.Contains(sourceFirst ? "wydano przeniesieniem" : "nie ma jeszcze drugiej strony", StringComparison.Ordinal));

        var second = await ImportAsync(host, user.Id, sourceFirst ? Receiving : Transferred);

        Assert.Contains(second.Warnings, w => w.Contains("Połączono 4 przeniesień", StringComparison.Ordinal));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var source = snapshot.Accounts.Single(a => a.Account.AccountNumber == "U7654321");
        var target = snapshot.Accounts.Single(a => a.Account.AccountNumber == "U9999999");
        Assert.Empty(source.Holdings);
        Assert.All(source.Cash, c => Assert.Equal(0m, c.Balance));
        AssertTransferKeptFifo(snapshot, target);

        // Ponowny import którekolwiek pliku niczego nie dubluje.
        var again = await ImportAsync(host, user.Id, Receiving, new() { ["ibkr-U9999999"] = target.Account.Id });
        Assert.Equal(0, again.Imported);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_joined_from_both_statements_replaces_the_side_imported_earlier_from_one_statement(bool receivingFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await ImportAsync(host, user.Id, receivingFirst ? Receiving : Transferred);
        var existing = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));

        var both = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "oba.csv", Parsed = await host.Import.ParseAsync("ibkr", [Transferred, Receiving]),
            AccountMapping = new() { [receivingFirst ? "ibkr-U9999999" : "ibkr-U7654321"] = existing.Id },
            IncludeOpeningBalances = true, ResolveInstrumentsOnline = false,
        });

        Assert.Contains(both.Warnings, w => w.Contains("stron przeniesień zapisanych wcześniej", StringComparison.Ordinal));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var source = snapshot.Accounts.Single(a => a.Account.AccountNumber == "U7654321");
        Assert.Empty(source.Holdings); // nie -12 AAA
        AssertTransferKeptFifo(snapshot, snapshot.Accounts.Single(a => a.Account.AccountNumber == "U9999999")); // 12 AAA, nie 24
    }

    [Fact]
    public async Task Older_statement_imported_later_recalculates_the_stored_opening_balance_instead_of_doubling_it()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        // Konto założone z wyciągu 2025 ze stanem początkowym na 1.01.2025: USD 200, AAA 8, IBKR 0,25.
        await ImportAsync(host, user.Id, new ImportFile("2025.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.ThirdYear)));
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var before = await TransactionStateAsync(host, user.Id);

        var older = await ImportAsync(host, user.Id, new ImportFile("2023.csv", Encoding.UTF8.GetBytes(Infrastructure.Tests.Import.IbkrSamples.FirstYear)),
            new() { ["ibkr-U5550001"] = account.Id });

        Assert.Contains(older.Warnings, w => w.Contains("przeliczył", StringComparison.Ordinal));
        var holdings = (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Accounts.Single();
        Assert.Equal(8m, holdings.Holdings.Single(h => h.Symbol == "AAA").Quantity);    // 5 z historii 2023 + 3 z uzgodnienia, nie 13
        Assert.Equal(0.25m, holdings.Holdings.Single(h => h.Symbol == "IBKR").Quantity); // przyznane w 2023 - stan początkowy zbędny, nie 0,5
        Assert.Equal(200m, holdings.Cash.Single(c => c.Currency == "USD").Balance);      // saldo z raportu 2025, nie 200 + przepływy 2023
        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Contains(txs, t => t.Type == TransactionType.Withdrawal && t.GrossAmount == 1325.98m); // luka 2024 jako uzgodnienie

        await host.Import.UndoAsync(user.Id, older.BatchId!.Value);
        Assert.Equal(before, await TransactionStateAsync(host, user.Id)); // wycofanie przywraca stan początkowy
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bossa_trades_from_settlements_and_from_trade_history_are_the_same_operations(bool financeFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        async Task<ImportCommitResult> Import(IReadOnlyList<ImportFile> files)
        {
            var owned = await host.Access.GetOwnAccountsAsync(user.Id);
            return await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "bossa", Parsed = await host.Import.ParseAsync("bossa", files), ResolveInstrumentsOnline = false,
                AccountMapping = owned.ToDictionary(a => $"bossa-{a.AccountNumber}", a => (Guid?)a.Id),
            });
        }

        await Import(financeFirst ? [Infrastructure.Tests.Import.BossaSamples.FinanceFile()] : Infrastructure.Tests.Import.BossaSamples.Files());
        await Import(financeFirst ? Infrastructure.Tests.Import.BossaSamples.Files() : [Infrastructure.Tests.Import.BossaSamples.FinanceFile()]);

        var ids = (await host.Access.GetOwnAccountsAsync(user.Id)).Select(a => a.Id).ToList();
        var buys = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync(ids)).Where(t => t.Type == TransactionType.Buy).ToList();
        Assert.Equal(4, buys.Count); // nie 8 - kupna z rozliczeń i z historii transakcji to te same operacje
        Assert.All(buys, b => Assert.StartsWith("bossa:t:", b.ExternalId)); // zostaje dokładniejsza wersja z historii transakcji (godzina, prowizja)
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bond_purchase_and_redemption_from_different_exports_do_not_leave_a_phantom_lot(bool purchaseFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        const string header = "DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI\n";
        var purchase = header + "2019-06-19;dyspozycja zakupu;ROS0625;50;20;30;3000;zrealizowana;\n2019-06-20;zakup papierów;ROS0625;50;20;30;3000;zrealizowana;\n";
        var redemption = header + "2025-06-13;naliczenie wykupu na 2025-06-20;ROS0625;6;20;0;3000;zrealizowana;\n2025-06-13;wykup - odsetki;ROS0625;6;20;0;1000;zrealizowana;\n"
                         + "2025-06-20;podatek;ROS0625;0;;0;-190;zrealizowana;\n2025-06-20;wypłata przelewem;ROS0625;0;;0;-3810;zrealizowana;\n";
        async Task Import(string csv)
        {
            var owned = await host.Access.GetOwnAccountsAsync(user.Id);
            await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "historia.csv", ResolveInstrumentsOnline = false,
                Parsed = await host.Import.ParseAsync("obligacje-skarbowe", [new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]),
                AccountMapping = owned.Count > 0 ? new() { ["osp"] = owned[0].Id } : [],
            });
        }

        await Import(purchaseFirst ? purchase : redemption);
        await Import(purchaseFirst ? redemption : purchase);

        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.DoesNotContain(txs, t => t.Type == TransactionType.DeliveryIn); // odtworzona partia zastąpiona zakupem albo pominięta
        Assert.Single(txs, t => t.Type == TransactionType.Buy);
        Assert.Equal(0m, txs.Where(t => t.InstrumentId is not null).Sum(t => t.QuantityEffect)); // 30 kupione, 30 wykupione - nie 30 widmowych
    }

    [Fact]
    public async Task Early_bond_redemption_redeems_the_lot_of_its_purchase_day_not_the_oldest_and_a_second_import_fills_lot_keys_of_older_purchases()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        async Task<ImportCommitResult> Import(string csv)
        {
            var owned = await host.Access.GetOwnAccountsAsync(user.Id);
            return await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "historia.csv", ResolveInstrumentsOnline = false,
                Parsed = await host.Import.ParseAsync("obligacje-skarbowe", [new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]),
                AccountMapping = owned.Count > 0 ? new() { ["osp"] = owned[0].Id } : [],
            });
        }

        // Zakupy zapisane przed obsługą przedterminowego wykupu - bez oznaczeń partii; potem cała historia z wykupem młodszej partii.
        var csv = Infrastructure.Tests.Import.BondSamples.EarlyRedemptionCsv;
        var purchases = string.Join('\n', csv.ReplaceLineEndings("\n").Split('\n').Take(5));
        await Import(purchases);
        var repository = host.Get<ITransactionRepository>();
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        foreach (var buy in (await repository.GetByBrokerAccountsAsync([account.Id])).Where(t => t.Type == TransactionType.Buy))
        {
            buy.LotKey = null;
            await repository.UpdateAsync(buy);
        }

        var result = await Import(csv);

        Assert.Contains(result.Warnings, w => w.StartsWith("Uzupełniono oznaczenia partii", StringComparison.Ordinal) && w.Contains(" w 2 operacjach", StringComparison.Ordinal));
        // Zostaje starsza partia (4.05.2023), choć FIFO zdjęłoby właśnie ją; gotówka wraca do zera.
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var lot = Assert.Single(Assert.Single(snapshot.Holdings).Lots);
        Assert.Equal((20m, new DateTime(2023, 5, 4)), (lot.Quantity, lot.OpenDate));
        Assert.Equal(0m, snapshot.CashPln);
    }

    [Fact]
    public async Task Bond_redemption_entered_by_hand_before_the_register_file_is_not_imported_twice()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        async Task<ImportCommitResult> Import(string csv)
        {
            var owned = await host.Access.GetOwnAccountsAsync(user.Id);
            return await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "historia.csv", ResolveInstrumentsOnline = false,
                Parsed = await host.Import.ParseAsync("obligacje-skarbowe", [new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]),
                AccountMapping = owned.Count > 0 ? new() { ["osp"] = owned[0].Id } : [],
            });
        }

        // Zakupy z pliku, przedterminowy wykup młodszej partii wpisany ręcznie w oknie wykupu, potem cała historia z rejestru.
        var csv = Infrastructure.Tests.Import.BondSamples.EarlyRedemptionCsv;
        await Import(string.Join('\n', csv.ReplaceLineEndings("\n").Split('\n').Take(5)));
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var repository = host.Get<ITransactionRepository>();
        var younger = (await repository.GetByBrokerAccountsAsync([account.Id])).Single(t => t.Type == TransactionType.Buy && t.Date.Day == 19);
        var manual = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Redemption, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = younger.InstrumentId, Date = new DateTime(2024, 6, 12), Quantity = 10, Price = 100m,
            LotKey = younger.LotKey,
        })).Value;

        var result = await Import(csv);

        Assert.Contains(result.Warnings, w => w.StartsWith("Pominięto 1 wykupów obligacji wpisanych wcześniej ręcznie", StringComparison.Ordinal));
        var redemption = Assert.Single(await repository.GetByBrokerAccountsAsync([account.Id]), t => t.Type == TransactionType.Redemption);
        Assert.Equal(manual.Id, redemption.Id);
        Assert.StartsWith("osp:wykup:COI0527:20240612", redemption.ExternalId, StringComparison.Ordinal);
        // Kolejny import rozpoznaje wykup już po identyfikatorze.
        var again = await Import(csv);
        Assert.Equal(0, again.Imported);
        Assert.Single(await repository.GetByBrokerAccountsAsync([account.Id]), t => t.Type == TransactionType.Redemption);
    }

    [Fact]
    public async Task Symbol_match_does_not_cross_a_conflicting_isin_or_another_market()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var instruments = host.Get<IInstrumentRepository>();
        // ING BSK z GPW (z wyszukiwarki notowań, bez ISIN-u) i pierwszy ETF iShares z Trade Republic (pseudo-symbol z nazwy).
        var ingBsk = new Domain.Instruments.Instrument
            { Symbol = "ING", Name = "ING Bank Śląski", Currency = "PLN", Type = Domain.Instruments.InstrumentType.Stock, QuoteSymbol = "ING.WA", Exchange = "WSE" };
        var world = new Domain.Instruments.Instrument
            { Symbol = "ISHARES", Name = "iShares Core MSCI World", Currency = "EUR", Type = Domain.Instruments.InstrumentType.Etf, Isin = "IE00B4L5Y983", Exchange = "LSX" };
        await instruments.AddAsync(ingBsk);
        await instruments.AddAsync(world);
        var parsed = new ImportParseResult { Source = "test" };
        parsed.Accounts.Add(new ImportedBrokerAccount("a", "Konto", BrokerKind.TradeRepublic, "EUR", [new ImportedCashAccount("a-cash", "EUR", "EUR")], []));
        parsed.Instruments.Add(new ImportedInstrument("NL0011821202", "ING", "ING Groep N.V.", "EUR", Domain.Instruments.InstrumentType.Stock, "NL0011821202"));
        parsed.Instruments.Add(new ImportedInstrument("IE00B5BMR087", "ISHARES", "iShares Core S&P 500", "EUR", Domain.Instruments.InstrumentType.Etf, "IE00B5BMR087",
            Exchange: "LSX"));

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "tr.csv", Parsed = parsed, ResolveInstrumentsOnline = false });

        Assert.Equal(2, result.CreatedInstruments); // osobne instrumenty zamiast ING BSK i pierwszego funduszu
        Assert.Null((await instruments.GetByIdAsync(ingBsk.Id))!.Isin); // ING BSK nie dostał ISIN-u z NL
        Assert.Equal("IE00B5BMR087", (await instruments.GetByIsinAsync("IE00B5BMR087", user.Id))!.Isin);
    }

    /// <summary>Operacje wszystkich kont użytkownika (z identyfikatorami i paczkami) - do porównania stanu przed importem i po jego wycofaniu.</summary>
    private static async Task<List<string>> TransactionStateAsync(TestHost host, Guid userId)
    {
        var accountIds = (await host.Access.GetOwnAccountsAsync(userId)).Select(a => a.Id).ToList();
        return (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync(accountIds))
            .Select(t => $"{t.Id} {t.ImportBatchId} {t.Type} {t.ExternalId} {t.BrokerAccountId} {t.CounterBrokerAccountId} {t.CounterSecuritiesAccountId} " +
                         $"{t.Date:O} {t.Quantity} {t.GrossAmount} {t.Note}")
            .Order(StringComparer.Ordinal).ToList();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Undo_of_import_joined_with_earlier_transfer_side_restores_it_and_the_earlier_import_waits_for_it(bool sourceFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var first = await ImportAsync(host, user.Id, sourceFirst ? Transferred : Receiving);
        var afterFirst = await TransactionStateAsync(host, user.Id);
        var second = await ImportAsync(host, user.Id, sourceFirst ? Receiving : Transferred);
        Assert.Contains(second.Warnings, w => w.Contains("Połączono 4 przeniesień", StringComparison.Ordinal));
        Assert.NotNull(second.BatchId); // także import, którego operacje w całości połączyły się ze stronami zapisanymi wcześniej

        // Wycofanie wcześniejszego importu skasowałoby strony przeniesień z późniejszego - najpierw trzeba wycofać późniejszy.
        var blocked = await Assert.ThrowsAsync<DomainException>(() => host.Import.UndoAsync(user.Id, first.BatchId!.Value));
        Assert.Contains(sourceFirst ? "U9999999.csv" : "U7654321.csv", blocked.Message, StringComparison.Ordinal);

        await host.Import.UndoAsync(user.Id, second.BatchId!.Value);

        Assert.Equal(afterFirst, await TransactionStateAsync(host, user.Id)); // przyjęcia / wydania z pierwszego importu wróciły
        await host.Import.UndoAsync(user.Id, first.BatchId!.Value);
        Assert.Empty(await TransactionStateAsync(host, user.Id));
    }

    [Fact]
    public async Task Undo_of_older_xtb_report_restores_lots_recreated_from_the_newer_report()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var newer = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.Pkn2024());
        var afterNewer = await TransactionStateAsync(host, user.Id);
        var older = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.Pkn2023());
        Assert.Contains(older.Warnings, w => w.Contains("zastąpiły 3 partii", StringComparison.Ordinal));
        await Assert.ThrowsAsync<DomainException>(() => host.Import.UndoAsync(user.Id, newer.BatchId!.Value));

        await host.Import.UndoAsync(user.Id, older.BatchId!.Value);

        Assert.Equal(afterNewer, await TransactionStateAsync(host, user.Id));
        Assert.Equal(90m, Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings).Quantity);
    }

    [Fact]
    public async Task Xtb_sale_of_a_chosen_position_uses_its_cost_and_reimport_fills_position_numbers_of_earlier_imports()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.PknChosenPosition());

        Assert.Equal(1000m, Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings).CostPln);

        // Operacje zaimportowane przed obsługą numerów pozycji - reimport uzupełnia oznaczenia partii, a undo je wycofuje.
        var repository = host.Get<ITransactionRepository>();
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        foreach (var t in (await repository.GetByBrokerAccountsAsync([account.Id])).Where(t => t.LotKey is not null))
        {
            t.LotKey = null;
            await repository.UpdateAsync(t);
        }

        Assert.All(await repository.GetByBrokerAccountsAsync([account.Id]), t => Assert.Null(t.LotKey));

        var again = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.PknChosenPosition());

        Assert.Equal(0, again.Imported);
        Assert.Contains(again.Warnings, w => w.StartsWith("Uzupełniono oznaczenia partii", StringComparison.Ordinal) && w.Contains(" w 3 operacjach", StringComparison.Ordinal));
        Assert.Equal(3, (await repository.GetByBrokerAccountsAsync([account.Id])).Count(t => t.LotKey is not null));

        // Wycofanie ponownego importu przywraca operacje bez numerów pozycji.
        await host.Import.UndoAsync(user.Id, again.BatchId!.Value);
        Assert.All(await repository.GetByBrokerAccountsAsync([account.Id]), t => Assert.Null(t.LotKey));
    }

    [Fact]
    public async Task Xtb_cash_spinoff_takes_a_part_of_the_purchase_cost_like_in_pit8c_and_the_rest_stays_with_the_shares()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var result = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.MmmCashSpinOff());
        Assert.DoesNotContain(result.Warnings, w => w.Contains("wydzielenie", StringComparison.Ordinal));

        // Kurs USD w testach: 4,00. Zakup 400 USD = 1 600 zł.
        var payout = Assert.Single(await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { Type = TransactionType.CashInLieu })).Transaction;
        Assert.Equal((4m, 16.78m, 0.158197m, 0.8366m, "xtb:80"), (payout.Quantity, payout.Price, payout.CostShare, payout.SplitRatio, payout.LotKey));

        // Operację można poprawić ręcznie, ale udział kosztu powyżej 1 jest odrzucany.
        var input = TransactionInput.From(payout);
        (input.CostShare, input.SplitRatio) = (null, 0.5m);
        await host.Transactions.UpdateAsync(user.Id, payout.Id, input);
        var updated = (await host.Get<ITransactionRepository>().GetByIdAsync(payout.Id))!;
        Assert.Equal((null, null), (updated.CostShare, updated.SplitRatio));
        input.CostShare = 1.5m;
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.UpdateAsync(user.Id, payout.Id, input));
    }

    [Fact]
    public async Task Reimport_turns_an_xtb_cash_spinoff_saved_earlier_as_a_dividend_into_cash_in_lieu()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.MmmCashSpinOff());
        // Zapis sprzed obsługi wypłaty za akcje: ta sama operacja XTB jako dywidenda, bez części kosztu.
        var repository = host.Get<ITransactionRepository>();
        var payout = Assert.Single(await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { Type = TransactionType.CashInLieu })).Transaction;
        (payout.Type, payout.Quantity, payout.Price, payout.CostShare, payout.SplitRatio, payout.LotKey) = (TransactionType.Dividend, 0m, 0m, null, null, null);
        await repository.UpdateAsync(payout);

        var again = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.MmmCashSpinOff());

        Assert.Equal(0, again.Imported);
        Assert.Contains(again.Warnings, w => w.StartsWith("Zmieniono na wypłatę za akcje", StringComparison.Ordinal));
        var converted = (await repository.GetByIdAsync(payout.Id))!;
        Assert.Equal((TransactionType.CashInLieu, 4m, 16.78m, 0.158197m, 0.8366m, "xtb:80"),
            (converted.Type, converted.Quantity, converted.Price, converted.CostShare, converted.SplitRatio, converted.LotKey));

        // Wycofanie ponownego importu przywraca zapis sprzed niego.
        await host.Import.UndoAsync(user.Id, again.BatchId!.Value);
        Assert.Equal(TransactionType.Dividend, (await repository.GetByIdAsync(payout.Id))!.Type);
    }

    private static async Task<ImportCommitResult> ImportXtbAsync(TestHost host, Guid userId, ImportFile file) =>
        await CommitXtbAsync(host, userId, file.FileName, await host.Import.ParseAsync("xtb", [file], userId));

    private static async Task<ImportCommitResult> CommitXtbAsync(TestHost host, Guid userId, string fileName, ImportParseResult parsed)
    {
        var account = (await host.Access.GetOwnAccountsAsync(userId)).SingleOrDefault();
        return await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = userId, FileName = fileName, Parsed = parsed, ResolveInstrumentsOnline = false,
            AccountMapping = account is null ? [] : parsed.Accounts.ToDictionary(a => a.Key, _ => (Guid?)account.Id),
        });
    }

    /// <summary>
    /// Raport <see cref="Infrastructure.Tests.Import.XtbSamples.KoNewer"/> tak, jak czytała go starsza wersja importera: numer pozycji
    /// z Closed Positions dosłownie („1800000001.0”, „1.800000002E9”), więc zamknięta część pozycji jest osobną partią pod takim numerem.
    /// </summary>
    private static async Task<ImportParseResult> KoNewerAsReadBeforeAsync(TestHost host, Guid userId, bool withOpenRest)
    {
        var parsed = await host.Import.ParseAsync("xtb", [Infrastructure.Tests.Import.XtbSamples.KoNewer()], userId);
        var whole = parsed.Transactions.Single(t => t.ExternalId == "xtb:pos:1800000001");
        var other = parsed.Transactions.Single(t => t.ExternalId == "xtb:pos:1800000002");
        parsed.Transactions.Remove(whole);
        parsed.Transactions.Remove(other);
        parsed.Transactions.Add(whole with { ExternalId = "xtb:pos:1800000001.0", LotKey = "xtb:1800000001.0", Quantity = 7m, GrossAmount = 350m, LegacyIds = null });
        parsed.Transactions.Add(other with { ExternalId = "xtb:pos:1.800000002E9", LotKey = "xtb:1.800000002E9", LegacyIds = null });
        if (withOpenRest)
        {
            parsed.Transactions.Add(whole with { Quantity = 5m, GrossAmount = 250m, LegacyIds = null });
        }

        return parsed;
    }

    private static async Task<decimal> HeldAsync(TestHost host, Guid userId, string symbol) =>
        (await host.Portfolio.GetSnapshotAsync(userId, userId)).Holdings.Where(h => h.Instrument.Symbol == symbol).Sum(h => h.Quantity);

    [Fact]
    public async Task Xtb_lots_saved_under_the_numeric_form_of_the_position_number_are_replaced_instead_of_doubled()
    {
        using var host = new TestHost(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");
        // Stan po imporcie starszą wersją: partia 7 szt. pod numerem z „.0”, otwarta reszta 5 szt. pod czystym numerem, druga pozycja z „E9”.
        var before = await CommitXtbAsync(host, user.Id, "USD_5.xlsx", await KoNewerAsReadBeforeAsync(host, user.Id, withOpenRest: true));
        Assert.Equal(5m, await HeldAsync(host, user.Id, "KO"));
        var saved = await TransactionStateAsync(host, user.Id);

        var again = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.KoNewer());

        // Te same papiery, ale partie pod jednym numerem: pełna (12 szt.) zastąpiła otwartą resztę i dawną część „.0”, druga - zapis z „E9”.
        Assert.Equal(5m, await HeldAsync(host, user.Id, "KO"));
        var account = (await host.Access.GetOwnAccountsAsync(user.Id)).Single();
        var lots = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).Where(t => t.Type == TransactionType.DeliveryIn)
            .OrderBy(t => t.ExternalId).ToList();
        Assert.Equal([("xtb:pos:1800000001", "xtb:1800000001", 12m), ("xtb:pos:1800000002", "xtb:1800000002", 4m)], lots.Select(t => (t.ExternalId!, t.LotKey!, t.Quantity)));
        Assert.Contains(again.Warnings, w => w.Contains("czyta 2 operacji", StringComparison.Ordinal));
        Assert.DoesNotContain(again.Warnings, w => w.Contains("wskazanej partii", StringComparison.Ordinal));

        // Wycofanie ponownego importu przywraca dawny zapis.
        await host.Import.UndoAsync(user.Id, again.BatchId!.Value);
        Assert.Equal(saved, await TransactionStateAsync(host, user.Id));
        Assert.NotNull(before.BatchId);
    }

    [Fact]
    public async Task Xtb_lot_doubled_by_the_older_reader_disappears_when_the_report_is_imported_again()
    {
        using var host = new TestHost(new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");
        await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.KoOlder()); // zakupy 12 + 4 szt. z numerami pozycji
        // Starsza wersja przy kolejnym raporcie nie rozpoznała numeru „1800000001.0” jako pozycji z zakupu i dodała sprzedane akcje jeszcze raz.
        await CommitXtbAsync(host, user.Id, "USD_5.xlsx", await KoNewerAsReadBeforeAsync(host, user.Id, withOpenRest: false));
        Assert.Equal(16m, await HeldAsync(host, user.Id, "KO")); // 16 kupionych + 11 „przyjętych” - 11 sprzedanych zamiast 5

        var again = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.KoNewer());

        Assert.Equal(5m, await HeldAsync(host, user.Id, "KO"));
        Assert.Equal(0, again.Imported);
        Assert.Contains(again.Warnings, w => w.Contains("Usunięto 2 operacji zapisanych drugi raz", StringComparison.Ordinal));

        // Usunięcie jest częścią paczki importu - jej wycofanie przywraca poprzedni stan.
        await host.Import.UndoAsync(user.Id, again.BatchId!.Value);
        Assert.Equal(16m, await HeldAsync(host, user.Id, "KO"));
    }

    [Fact]
    public async Task Xtb_option_bought_in_one_report_and_expired_in_the_next_is_closed_when_reports_are_imported_one_by_one()
    {
        using var host = new TestHost(new DateTimeOffset(2027, 1, 20, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");
        await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.IntcOptionOpened());
        Assert.Equal(3m, await HeldAsync(host, user.Id, "INTC 15JAN27 42.5 C"));

        // Raport z wygaśnięciem nie ma opisu kontraktu - walor zamknięcia pochodzi z zapisanego otwarcia tej pozycji (numer pozycji).
        var expired = await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.IntcOptionExpired());

        Assert.DoesNotContain(expired.Warnings, w => w.Contains("otwarcia nie ma w programie", StringComparison.Ordinal));
        var account = (await host.Access.GetOwnAccountsAsync(user.Id)).Single();
        var stored = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        var open = Assert.Single(stored, t => t.PositionEffect == PositionEffect.Open);
        var expiry = Assert.Single(stored, t => t.PositionEffect == PositionEffect.Expiry);
        Assert.Equal((TransactionType.Sell, open.InstrumentId, 3m, 0m, "xtb:900100200300402"), (expiry.Type, expiry.InstrumentId, expiry.Quantity, expiry.GrossAmount, expiry.LotKey));
        Assert.Equal(0m, await HeldAsync(host, user.Id, "INTC 15JAN27 42.5 C"));
        Assert.Equal(6m, await HeldAsync(host, user.Id, "INTC"));

        // Ponowny import tego raportu niczego nie dodaje.
        Assert.Equal(0, (await ImportXtbAsync(host, user.Id, Infrastructure.Tests.Import.XtbSamples.IntcOptionExpired())).Imported);

        // Ten sam raport na koncie bez otwarcia pozycji: zamknięcie jest pomijane z ostrzeżeniem, co wczytać najpierw.
        var other = await host.RegisterAsync("ola");
        var alone = await ImportXtbAsync(host, other.Id, Infrastructure.Tests.Import.XtbSamples.IntcOptionExpired());
        Assert.Contains(alone.Warnings, w => w.Contains("otwarcia nie ma w programie", StringComparison.Ordinal) && w.Contains("900100200300402", StringComparison.Ordinal));
        var otherAccount = (await host.Access.GetOwnAccountsAsync(other.Id)).Single();
        Assert.DoesNotContain(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([otherAccount.Id]), t => t.PositionEffect != PositionEffect.None);
    }

    [Fact]
    public async Task Xtb_purchase_repeated_in_overlapping_reports_imported_together_is_saved_once()
    {
        using var host = new TestHost(new DateTimeOffset(2027, 7, 5, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");
        var parsed = await host.Import.ParseAsync("xtb", Infrastructure.Tests.Import.XtbSamples.KoOverlapping(), user.Id);

        var result = await CommitXtbAsync(host, user.Id, "USD_5.xlsx", parsed);

        // Zakup z okresu wspólnego obu raportów daje jedną operację - w odczycie i w bazie; tyle akcji, ile w arkuszu pozycji.
        Assert.Equal(2, parsed.Transactions.Count(t => t.Type == TransactionType.Buy));
        Assert.Equal(2, result.Imported);
        Assert.Equal(5m, await HeldAsync(host, user.Id, "KO"));
        Assert.DoesNotContain(result.Warnings.Concat(parsed.Warnings), w => w.Contains("Open Positions", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Xtb_operations_sharing_an_identifier_are_saved_the_way_the_warning_says()
    {
        using var host = new TestHost(new DateTimeOffset(2027, 7, 5, 10, 0, 0, TimeSpan.Zero));
        var repository = host.Get<ITransactionRepository>();

        // Wpłata i wypłata z jednym identyfikatorem: zapis przyjmuje pierwszą, drugą uznaje za powtórzenie - jak mówi ostrzeżenie odczytu.
        var jan = await host.RegisterAsync("jan");
        var cash = await ImportXtbAsync(host, jan.Id, Infrastructure.Tests.Import.XtbSamples.PlnSharedIdentifier());
        Assert.Equal((1, 1), (cash.Imported, cash.SkippedDuplicates));
        var saved = Assert.Single(await repository.GetByBrokerAccountsAsync([(await host.Access.GetOwnAccountsAsync(jan.Id)).Single().Id]));
        Assert.Equal((TransactionType.Deposit, 100m), (saved.Type, saved.GrossAmount));

        // Swap i wynik jednej pozycji CFD z jednym identyfikatorem: jedna operacja, w niej obie kwoty.
        var ola = await host.RegisterAsync("ola");
        var cfd = await ImportXtbAsync(host, ola.Id, Infrastructure.Tests.Import.XtbSamples.CfdSharedIdentifier());
        Assert.Equal(1, cfd.Imported);
        var close = Assert.Single(await repository.GetByBrokerAccountsAsync([(await host.Access.GetOwnAccountsAsync(ola.Id)).Single().Id]));
        Assert.Equal((TransactionType.DerivativeGain, 3.50m, 0.40m), (close.Type, close.GrossAmount, close.Fee));
    }

    [Fact]
    public void Account_from_the_file_is_found_by_its_number_also_when_it_was_saved_as_a_decimal_number()
    {
        var saved = new BrokerAccount { Name = "XTB IKE", Broker = BrokerKind.Xtb, AccountNumber = "51234567.0, 51234568.0" };
        var sameName = new BrokerAccount { Name = "XTB", Broker = BrokerKind.Xtb, AccountNumber = "40000001" };
        var imported = new ImportedBrokerAccount("xtb", "XTB", BrokerKind.Xtb, "PLN", [], []) { AccountNumber = "51234567, 51234568" };

        // Numer wygrywa z nazwą: konto założone importem, który czytał numer jako liczbę, jest tym samym kontem.
        Assert.Same(saved, ImportService.FindExistingAccount([sameName, saved], imported));
        Assert.Same(sameName, ImportService.FindExistingAccount([sameName], imported)); // bez zgodnego numeru - po nazwie
        Assert.Equal(("1800000001", "1800000002", "U15", "12.5", ""),
            (ImportNumbers.Canonical("1800000001.0"), ImportNumbers.Canonical("1.800000002E9"), ImportNumbers.Canonical(" U15 "), ImportNumbers.Canonical("12.5"),
                ImportNumbers.Canonical(null)));
        Assert.False(ImportNumbers.SameAccountNumber(null, ""));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Renumbered_account_imported_into_one_account_keeps_history_and_lots(bool together)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var common = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "Interactive Brokers", Broker = BrokerKind.InteractiveBrokers, BaseCurrency = "USD" });
        Dictionary<string, Guid?> both = new() { ["ibkr-U7654321"] = common.Id, ["ibkr-U9999999"] = common.Id };
        if (together)
        {
            await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "oba.csv", Parsed = await host.Import.ParseAsync("ibkr", [Transferred, Receiving]),
                AccountMapping = both, IncludeOpeningBalances = true, ResolveInstrumentsOnline = false,
            });
        }
        else
        {
            await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "U7654321.csv", Parsed = await host.Import.ParseAsync("ibkr", [Transferred]),
                AccountMapping = both, IncludeOpeningBalances = true, ResolveInstrumentsOnline = false,
            });
            await ImportAsync(host, user.Id, Receiving, both);
        }

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var account = Assert.Single(snapshot.Accounts);
        AssertTransferKeptFifo(snapshot, account);
        Assert.Equal(["AAA", "CHLD", "PRNT"], account.Holdings.Select(h => h.Symbol).Order());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Xtb_reports_imported_separately_in_any_order_keep_shares_and_cash(bool newerFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportFile[] files = newerFirst
            ? [Infrastructure.Tests.Import.XtbSamples.Pkn2024(), Infrastructure.Tests.Import.XtbSamples.Pkn2023()]
            : [Infrastructure.Tests.Import.XtbSamples.Pkn2023(), Infrastructure.Tests.Import.XtbSamples.Pkn2024()];
        var results = new List<ImportCommitResult>();
        foreach (var file in files)
        {
            var account = (await host.Access.GetOwnAccountsAsync(user.Id)).SingleOrDefault();
            var parsedFile = await host.Import.ParseAsync("xtb", [file], user.Id);
            results.Add(await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = file.FileName, Parsed = parsedFile, ResolveInstrumentsOnline = false,
                AccountMapping = account is null ? [] : parsedFile.Accounts.ToDictionary(a => a.Key, _ => (Guid?)account.Id),
            }));
        }

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(90m, Assert.Single(snapshot.Holdings).Quantity);
        Assert.Equal(15848.45m, Assert.Single(snapshot.Cash).Balance); // suma wierszy Total obu raportów
        var saved = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([snapshot.Accounts[0].Account.Id]);
        Assert.DoesNotContain(saved, t => t.Type == TransactionType.DeliveryIn); // partie z nowszego raportu zastąpione zakupami ze starszego
        if (newerFirst)
        {
            Assert.Contains(results[1].Warnings, w => w.Contains("zastąpiły 3 partii", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Opening_balances_are_imported_only_on_request_and_later_without_duplicates()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var parsed = await host.Import.ParseAsync("ibkr", [IbkrStatement(), IbkrStatement("kopia.csv")]);
        Assert.Equal(4, parsed.OpeningBalanceCount);

        var first = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "U1234567.csv", Parsed = parsed, ResolveInstrumentsOnline = false,
        });

        Assert.Equal(12, first.Imported); // dwa takie same raporty - każda operacja raz (z akcjami ze spin-offu i kupnem opcji), bez stanu początkowego
        Assert.Contains(first.Warnings, w => w.Contains("stanu początkowego", StringComparison.Ordinal));
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal(("U1234567", BrokerKind.InteractiveBrokers, AccountWrapper.Standard), (account.AccountNumber, account.Broker, account.Wrapper));
        Assert.Equal(["USD", "PLN"], account.CashAccounts.Select(c => c.Currency));

        var second = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "U1234567.csv",
            Parsed = await host.Import.ParseAsync("ibkr", [IbkrStatement()]),
            AccountMapping = new() { ["ibkr-U1234567"] = account.Id },
            IncludeOpeningBalances = true,
            ResolveInstrumentsOnline = false,
        });

        Assert.Equal((4, 12), (second.Imported, second.SkippedDuplicates));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var holdings = snapshot.Holdings.ToDictionary(h => h.Symbol, h => h.Quantity);
        Assert.Equal(12m, holdings["AAPL"]); // 10 na początek okresu + 2 kupione
        Assert.Equal(5m, holdings["MSFT"]); // 6 - 1 sprzedana
        Assert.Equal(2m, holdings["ABC"]); // ze spin-offu XYZ
        var aapl = await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("AAPL");
        Assert.Equal(("US0378331005", "US", "NASDAQ"), (aapl!.Isin, aapl.Country, aapl.Exchange));
    }

    [Fact]
    public async Task Instruments_known_only_by_name_or_isin_are_resolved_online_and_new_account_gets_chosen_wrapper()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("PZU.WA", 46m, "PLN", exchange: "WSE", name: "PZU SA");
        host.Quotes.Set("CDR.WA", 250m, "PLN", exchange: "WSE", name: "CD PROJEKT SA");
        host.Quotes.Set("INTC", 23.5m, "USD", exchange: "NMS", name: "Intel Corporation");
        host.Quotes.Set("INTL.DE", 21m, "EUR", exchange: "GER", name: "Intel Corporation"); // ta sama nazwa na innej giełdzie
        host.Quotes.Set("IMB.L", 30m, "GBP", exchange: "LSE", name: "Imperial Brands PLC");
        host.Quotes.SearchAliases["CDPROJEKT"] = "CDR.WA";
        host.Quotes.SearchAliases["INTEL CORP"] = "INTL.DE";
        host.Quotes.SearchAliases["INTEL"] = "INTC";
        host.Quotes.SearchAliases["GB0004544929"] = "IMB.L";
        var existingIntel = await host.Instruments.GetOrCreateFromQuoteSymbolAsync("INTC");
        var parsed = await host.Import.ParseAsync("mbank", Infrastructure.Tests.Import.MBankSamples.Files());

        var result = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "eMakler",
            Parsed = parsed,
            NewAccountWrappers = new() { ["mbank-00012345"] = AccountWrapper.Ike },
        });

        Assert.Equal(3, result.CreatedInstruments); // INTC był już w katalogu - wyszukiwarka go tylko wskazała
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal((AccountWrapper.Ike, "00012345"), (account.Wrapper, account.AccountNumber));

        var instruments = host.Get<IInstrumentRepository>();
        var intc = await instruments.GetByQuoteSymbolAsync("INTC"); // giełda z pliku (USA) wyklucza notowanie z Xetry
        Assert.Equal(existingIntel.Id, intc!.Id);
        Assert.Null(await instruments.GetByQuoteSymbolAsync("INTL.DE"));
        var imperial = await instruments.GetByIsinAsync("GB0004544929");
        Assert.Equal(("IMB.L", "GB", "GBP"), (imperial!.QuoteSymbol, imperial.Country, imperial.Currency));
        var pzu = await instruments.GetByQuoteSymbolAsync("PZU.WA");
        Assert.Equal("PLPZU0000011", pzu!.Isin); // ISIN z opisu dywidendy dopisany do instrumentu z historii transakcji
        Assert.NotNull(await instruments.GetByQuoteSymbolAsync("CDR.WA"));

        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        var intelBuy = txs.Single(t => t.Type == TransactionType.Buy && t.InstrumentId == intc.Id);
        Assert.Equal(("USD", "PLN"), (intelBuy.PriceCurrency, intelBuy.Currency));
        Assert.Equal(2, txs.Count(t => t.InstrumentId == pzu.Id && t.Type is TransactionType.Buy or TransactionType.Sell));
        Assert.Single(txs, t => t.InstrumentId == pzu.Id && t.Type == TransactionType.Dividend);
    }

    [Fact]
    public async Task Without_online_resolution_instruments_are_created_from_file_data()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("INTC", 23.5m, "USD", exchange: "NMS", name: "Intel Corporation");
        host.Quotes.SearchAliases["INTEL CORP"] = "INTC";
        var parsed = await host.Import.ParseAsync("mbank", Infrastructure.Tests.Import.MBankSamples.Files());

        var result = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "eMakler", Parsed = parsed, ResolveInstrumentsOnline = false,
        });

        Assert.Equal(4, result.CreatedInstruments);
        var instruments = host.Get<IInstrumentRepository>();
        Assert.Null(await instruments.GetByQuoteSymbolAsync("INTC"));
        var intel = await instruments.GetBySymbolAsync("INTEL", "US", user.Id);
        Assert.Equal(user.Id, intel!.OwnerUserId); // spoza Yahoo - walor prywatny importującego
        Assert.Null(await instruments.GetBySymbolAsync("INTEL", "US")); // nie w bazie głównej
        Assert.Equal(("INTEL CORP", "USD", (string?)null), (intel!.Name, intel.Currency, intel.QuoteSymbol));
        Assert.Equal(AccountWrapper.Standard, Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id)).Wrapper);
    }

    [Fact]
    public async Task Prices_given_in_account_currency_are_converted_to_instrument_currency_at_nbp_rate()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("NFLX", 101m, "USD", exchange: "NMS", name: "Netflix, Inc.");
        host.Quotes.SearchAliases["US64110L1061"] = "NFLX";
        var parsed = await host.Import.ParseAsync("trade-republic", Infrastructure.Tests.Import.TradeRepublicSamples.Files());

        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "tr.csv", Parsed = parsed });

        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var netflix = await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("NFLX");
        var buy = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).Single(t => t.ExternalId == "tr:t-02");
        // 400 zł za akcję przy kursie NBP 4,00 → 100 USD; kwota w złotych bez zmian.
        Assert.Equal((netflix!.Id, "USD", 100m, 4.00m, 800m, "PLN"), (buy.InstrumentId!.Value, buy.PriceCurrency, buy.Price, buy.FxRate, buy.GrossAmount, buy.Currency));
        Assert.Equal("PLN", account.BaseCurrency);

        var holding = (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings.Single(h => h.Instrument.Id == netflix.Id);
        // Średnia z prowizją (1 zł) przeliczoną kursem z transakcji - jak u brokera.
        Assert.Equal((2.05m, 100.12m), (holding.Quantity, Math.Round(holding.AveragePrice, 2)));
    }

    [Fact]
    public async Task Weak_fund_listing_for_an_etf_isin_yields_to_the_ticker_listing_matching_the_name()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("IE00B4L5Y983.SG", 95m, "EUR", type: "MUTUALFUND", exchange: "STU", name: "iShares Core MSCI World");
        host.Quotes.Set("EUNL.MU", 99m, "EUR", type: "ETF", exchange: "MUN", name: "iShares Core MSCI World UCITS ETF"); // parkiet regionalny
        host.Quotes.Set("EUNL.DE", 100m, "EUR", type: "ETF", exchange: "GER", name: "iShares Core MSCI World UCITS ETF");
        host.Quotes.Set("PKN.WA", 60m, "PLN", exchange: "WSE", name: "ORLEN S.A.");
        host.Quotes.SearchAliases["IE00B4L5Y983"] = "IE00B4L5Y983.SG";
        var parsed = await host.Import.ParseAsync("bossa", Infrastructure.Tests.Import.BossaSamples.Files());

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "bossa", Parsed = parsed });

        var instruments = host.Get<IInstrumentRepository>();
        var etf = await instruments.GetByIsinAsync("IE00B4L5Y983");
        Assert.Equal(("EUNL.DE", "EUR"), (etf!.QuoteSymbol, etf.Currency));
        Assert.Null(await instruments.GetByQuoteSymbolAsync("IE00B4L5Y983.SG"));
        Assert.NotNull(await instruments.GetByQuoteSymbolAsync("PKN.WA")); // „PKNORLEN” z historii finansowej
        Assert.Equal(3, result.CreatedInstruments); // EUNL.DE, PKN.WA i KGH (bez notowań w atrapie - z danych pliku)

        var accounts = (await host.Access.GetOwnAccountsAsync(user.Id)).ToDictionary(a => a.Name);
        Assert.Equal((AccountWrapper.Ike, "555"), (accounts["BOSSA IKE"].Wrapper, accounts["BOSSA IKE"].AccountNumber));
        var etfBuys = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([accounts["BOSSA IKE"].Id]))
            .Where(t => t.InstrumentId == etf.Id).ToList();
        Assert.Equal(3, etfBuys.Count); // dwie identyczne realizacje zlecenia nie są traktowane jak duplikat
        Assert.All(etfBuys, t => Assert.Equal((Math.Round(400m / 4.30m, 6), 4.30m, "EUR"), (t.Price, t.FxRate, t.PriceCurrency)));
    }

    [Fact]
    public async Task Hit_found_only_by_ambiguous_symbol_must_match_the_name_from_the_file()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("ROBO", 50m, "USD", type: "ETF", exchange: "PCX", name: "Totally Different Fund");
        var parsed = new ImportParseResult { Source = "test" };
        parsed.Accounts.Add(new ImportedBrokerAccount("a", "Konto", BrokerKind.Other, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")],
            [new ImportedSecuritiesAccount("a-sec", "Papiery", "a-cash")]));
        parsed.Instruments.Add(new ImportedInstrument("robo", "ROBO", "Acme Robotics UCITS ETF", "PLN", Domain.Instruments.InstrumentType.Etf));
        parsed.Transactions.Add(new ImportedTransaction
        {
            ExternalId = "x1", Type = TransactionType.Buy, Date = new DateTime(2025, 3, 3), CashKey = "a-cash", SecuritiesKey = "a-sec", InstrumentKey = "robo",
            Quantity = 1, Price = 100, PriceCurrency = "PLN", GrossAmount = 100, Currency = "PLN",
        });

        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "x", Parsed = parsed });

        var instruments = host.Get<IInstrumentRepository>();
        Assert.Null(await instruments.GetByQuoteSymbolAsync("ROBO"));
        var created = await instruments.GetBySymbolAsync("ROBO", null, user.Id);
        Assert.Equal(("Acme Robotics UCITS ETF", "PLN", (string?)null), (created!.Name, created.Currency, created.QuoteSymbol));
    }

    [Fact]
    public async Task Treasury_bond_history_uses_series_catalog_and_reports_series_needing_parameters()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Offer.SeriesPages["EDO0335"] = new Domain.Bonds.TreasuryBondSeries
        {
            Series = "EDO0335", BondType = Domain.Bonds.TreasuryBondType.Edo, FirstPeriodRate = 6.25m, Margin = 2.00m, EarlyRedemptionFee = 3m, Source = "obligacjeskarbowe.pl",
        };
        host.Offer.SeriesPages["ROS0625"] = new Domain.Bonds.TreasuryBondSeries
        {
            Series = "ROS0625", BondType = Domain.Bonds.TreasuryBondType.Ros, FirstPeriodRate = 0m, Margin = 1.75m, EarlyRedemptionFee = 2m, Source = "obligacjeskarbowe.pl (bez oprocentowania I okresu)",
        };
        host.Quotes.Set("EDO0335", 1m, "PLN"); // wyszukiwarka notowań nie może być używana dla obligacji skarbowych
        var parsed = await host.Import.ParseAsync("obligacje-skarbowe", [new ImportFile("historia.xlsx", Infrastructure.Tests.Import.BondSamples.Xlsx())]);

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "historia.xlsx", Parsed = parsed });

        Assert.Equal(5, result.CreatedInstruments);
        Assert.Contains(result.Warnings, w => w.Contains("ROS0625", StringComparison.Ordinal) && w.Contains("nie podaje oprocentowania", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("ROD0537", StringComparison.Ordinal) && w.Contains("brak parametrów", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("EDO0335", StringComparison.Ordinal));

        var catalog = (await host.Bonds.GetSeriesAsync()).ToDictionary(s => s.Series);
        Assert.Equal((6.25m, 2.00m), (catalog["EDO0335"].FirstPeriodRate, catalog["EDO0335"].Margin));
        Assert.Equal((0m, 1.75m), (catalog["ROS0625"].FirstPeriodRate, catalog["ROS0625"].Margin)); // do uzupełnienia w zakładce Serie

        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Equal(BrokerKind.TreasuryBonds, account.Broker);
        var holdings = (await host.Bonds.GetHoldingsAsync(user.Id, user.Id)).ToDictionary(h => h.Instrument.Symbol);
        Assert.Equal(["EDO0335", "EDO0635", "ROD0537"], holdings.Keys.Order(StringComparer.Ordinal)); // ROS0625 wykupione
        Assert.Equal((10m, (string?)null), (holdings["EDO0335"].Quantity, holdings["EDO0335"].Problem));
        Assert.NotNull(holdings["EDO0335"].Valuation);
        Assert.Equal((38m, 99.90m), (holdings["EDO0635"].Quantity, holdings["EDO0635"].PurchasePrice));
        Assert.NotNull(holdings["ROD0537"].Problem);
        Assert.All(holdings.Values, h => Assert.Equal("PKO BP", h.Instrument.Exchange));

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(121.50m, snapshot.Cash.Single().Balance);

        var again = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "historia.xlsx", Parsed = parsed, AccountMapping = new() { ["osp"] = account.Id },
        });
        Assert.Equal((0, parsed.Transactions.Count), (again.Imported, again.SkippedDuplicates));
    }

    [Fact]
    public async Task Second_bond_register_with_the_same_series_and_dates_is_imported_into_its_own_account()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var parsed = await host.Import.ParseAsync("obligacje-skarbowe", [new ImportFile("historia.xlsx", Infrastructure.Tests.Import.BondSamples.Xlsx())]);
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "rejestr.xlsx", Parsed = parsed });

        // Rejestr IKE-Obligacje z takimi samymi zakupami: identyfikator (seria, dzień) nie wskazuje rejestru, więc to nie duplikaty.
        var ike = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "rejestr-ike.xlsx", Parsed = parsed, NewAccountWrappers = new() { ["osp"] = AccountWrapper.Ike },
        });

        Assert.Equal((parsed.Transactions.Count, 0), (ike.Imported, ike.SkippedDuplicates));
        Assert.Contains(ike.Warnings, w => w.Contains("występujące już w innym koncie", StringComparison.Ordinal));
        var accounts = await host.Access.GetOwnAccountsAsync(user.Id);
        Assert.Equal(2, accounts.Count);
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.All(snapshot.Accounts, a => Assert.Equal(121.50m, a.Cash.Single().Balance));
    }

    [Fact]
    public async Task Cfd_instrument_is_reused_by_later_imports_when_a_stock_has_the_same_symbol()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await host.Get<IInstrumentRepository>().AddAsync(new Domain.Instruments.Instrument
        {
            Symbol = "GOLD", Name = "Barrick Gold", Currency = "USD", Type = Domain.Instruments.InstrumentType.Stock, Exchange = "NYQ",
            CreatedAtUtc = DateTime.UnixEpoch,
        });
        ImportParseResult Report(string id)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "USD", [new ImportedCashAccount("a-cash", "USD", "USD")], []));
            parsed.Instruments.Add(new ImportedInstrument("GOLD", "GOLD", "GOLD", "USD", Domain.Instruments.InstrumentType.Cfd));
            parsed.Transactions.Add(new ImportedTransaction
            {
                ExternalId = id, Type = TransactionType.DerivativeGain, Date = new DateTime(2025, 3, 3), CashKey = "a-cash", InstrumentKey = "GOLD",
                GrossAmount = 10m, Currency = "USD",
            });
            return parsed;
        }

        var first = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "1", Parsed = Report("cfd1") });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var second = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "2", Parsed = Report("cfd2"), AccountMapping = new() { ["a"] = account.Id } });

        Assert.Equal((1, 0), (first.CreatedInstruments, second.CreatedInstruments)); // drugi import nie zakłada kolejnego CFD „GOLD”
        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Single(txs.Select(t => t.InstrumentId).Distinct());
    }

    [Fact]
    public async Task Cfd_instruments_are_never_resolved_to_exchange_listed_securities()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        host.Quotes.Set("USO", 75m, "USD", type: "ETF", exchange: "PCX", name: "United States Oil Fund, LP");
        host.Quotes.SearchAliases["OIL"] = "USO";
        await host.Get<IInstrumentRepository>().AddAsync(new Domain.Instruments.Instrument
        {
            Symbol = "OIL", Name = "Oil company", Currency = "USD", Type = Domain.Instruments.InstrumentType.Stock, Exchange = "NYQ",
        });
        var parsed = new ImportParseResult { Source = "test" };
        parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "USD", [new ImportedCashAccount("a-cash", "USD", "USD")], []));
        parsed.Instruments.Add(new ImportedInstrument("OIL", "OIL", "OIL", "USD", Domain.Instruments.InstrumentType.Cfd));
        parsed.Transactions.Add(new ImportedTransaction
        {
            ExternalId = "cfd1", Type = TransactionType.DerivativeLoss, Date = new DateTime(2025, 3, 3), CashKey = "a-cash", InstrumentKey = "OIL",
            GrossAmount = 1.10m, Currency = "USD", Note = "Swap CFD OIL",
        });

        var result = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "x", Parsed = parsed });

        Assert.Equal(1, result.CreatedInstruments);
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var swap = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
        var instrument = await host.Get<IInstrumentRepository>().GetByIdAsync(swap.InstrumentId!.Value);
        Assert.Equal(("OIL", Domain.Instruments.InstrumentType.Cfd, (string?)null), (instrument!.Symbol, instrument.Type, instrument.QuoteSymbol));
        Assert.Null(await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("USO"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reconstructed_lot_with_a_larger_volume_from_another_report_replaces_the_smaller_one(bool largerFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(decimal volume)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")],
                [new ImportedSecuritiesAccount("a-sec", "Papiery", "a-cash")]));
            parsed.Instruments.Add(new ImportedInstrument("pkn", "PKN", "PKN Orlen", "PLN", Domain.Instruments.InstrumentType.Stock));
            parsed.Transactions.Add(new ImportedTransaction
            {
                ExternalId = "xtb:pos:300", IsReconstructedLot = true, Type = TransactionType.DeliveryIn, Date = new DateTime(2022, 3, 1),
                CashKey = "a-cash", SecuritiesKey = "a-sec", InstrumentKey = "pkn", Quantity = volume, Price = 50m, PriceCurrency = "PLN",
                GrossAmount = volume * 50m, Currency = "PLN",
            });
            return parsed;
        }

        // Raport 2024: sprzedano wcześniej 5 z 20 szt., więc partia 15; raport 2023 zna tę sprzedaż - partia 20.
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "1", Parsed = Report(largerFirst ? 20 : 15) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var second = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "2", Parsed = Report(largerFirst ? 15 : 20), AccountMapping = new() { ["a"] = account.Id } });

        var lot = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal(20m, lot.Quantity);
        Assert.Equal(largerFirst ? 0 : 1, second.Imported);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bossa_trade_history_and_finance_history_imported_separately_do_not_duplicate_trades(bool tradesFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var importer = new Infrastructure.Import.Brokers.BossaImporter();
        var (trades, finance) = (importer.Parse([Infrastructure.Tests.Import.BossaSamples.TradesFile()]),
            importer.Parse([Infrastructure.Tests.Import.BossaSamples.FinanceFile()]));
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "1", Parsed = tradesFirst ? trades : finance });
        var mapping = (await host.Access.GetOwnAccountsAsync(user.Id)).ToDictionary(a => $"bossa-{a.AccountNumber}", a => (Guid?)a.Id);
        var second = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "2", Parsed = tradesFirst ? finance : trades, AccountMapping = mapping });

        // Każda transakcja raz - z historii transakcji (dzień zlecenia, prowizja), także gdy rozliczenia wczytano wcześniej.
        var stored = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync(mapping.Values.OfType<Guid>().ToList());
        var deals = stored.Where(t => t.Type is TransactionType.Buy or TransactionType.Sell).OrderBy(t => t.Date).ToList();
        Assert.Equal([(10m, 400m), (1m, 400m), (1m, 400m), (5m, 150m), (2m, 160m)], deals.Select(t => (t.Quantity, t.Price)));
        Assert.Equal((new DateTime(2025, 3, 10, 11, 0, 0), 2.93m), (deals[3].Date, deals[3].Fee));
        Assert.Contains(second.Warnings, w => w.Contains(tradesFirst ? "Pominięto 4 transakcji" : "4 transakcji zapisanych wcześniej", StringComparison.Ordinal));
    }

    /// <summary>Historia transakcji i historia finansowa BOSSA wczytane osobnymi importami (w podanej kolejności) na jedno konto.</summary>
    private static async Task<IReadOnlyList<Domain.Transactions.Transaction>> ImportBossaSeparatelyAsync(TestHost host, Guid userId, string trades, string finance,
        bool financeFirst)
    {
        static ImportFile File(string name, string text) => new(name, [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text)]);
        var importer = new Infrastructure.Import.Brokers.BossaImporter();
        var (tradeFile, financeFile) = (importer.Parse([File("bossa_hisPW.csv", trades)]), importer.Parse([File("bossa_financeHistory.csv", finance)]));
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = userId, FileName = "1", Parsed = financeFirst ? financeFile : tradeFile });
        var mapping = (await host.Access.GetOwnAccountsAsync(userId)).ToDictionary(a => $"bossa-{a.AccountNumber}", a => (Guid?)a.Id);
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = userId, FileName = "2", Parsed = financeFirst ? tradeFile : financeFile, AccountMapping = mapping });
        return await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync(mapping.Values.OfType<Guid>().ToList());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bossa_trade_of_a_foreign_stock_priced_in_pln_imported_from_both_files_separately_is_saved_once(bool financeFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        // Akcje z USA w katalogu w dolarach - BOSSA podaje cenę w złotych, a import zapisuje ją w walucie waloru (400 zł / 4 zł = 100 USD).
        var apple = await host.AddInstrumentAsync("AAPL", 100m, "USD", name: "Apple Inc.");
        apple.Isin = "US0378331005";
        await host.Get<IInstrumentRepository>().UpdateAsync(apple);
        const string trades = """
            Data;Walor;Rachunek;Waluta;Liczba;Strona;Cena;Wartość przed prowizją;Prowizja;Wartość po prowizji
            03.03.2025 15:40:00;AAPL;123;PLN;10,00;K;400,00;4000,00;12,00;4012,00
            """;
        const string finance = """
            Data;Rachunek;Waluta;Tytuł operacji;Wartość
            01.03.2025;123;PLN;Przelew do DM BOŚ;5000,00
            05.03.2025;123;PLN;Rozliczenie transakcji kupna: APPLE INC (US0378331005) AAPL 10.000000 x 400.000000 PLN nr Z1;-4012,00
            """;

        var stored = await ImportBossaSeparatelyAsync(host, user.Id, trades, finance, financeFirst);

        // Rozliczenie i transakcja to jedna operacja (wcześniej porównanie zapisanej ceny 100 USD z ceną 400 zł z pliku: dwa zakupy, podwójna
        // pozycja, koszt i PIT) - zostaje dokładniejsza wersja z historii transakcji.
        var buy = Assert.Single(stored, t => t.Type == TransactionType.Buy);
        Assert.Equal((apple.Id, 10m, 100m, 4000m, 12m), (buy.InstrumentId!.Value, buy.Quantity, buy.Price, buy.GrossAmount, buy.Fee));
        Assert.StartsWith("bossa:t:", buy.ExternalId, StringComparison.Ordinal);
        var holding = Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings);
        Assert.Equal((10m, 4012m), (holding.Quantity, holding.CostPln));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bossa_trade_does_not_replace_or_swallow_a_trade_of_another_stock_with_the_same_quantity_and_price(bool financeFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        // 5 akcji KGHM po 150 zł w historii transakcji i rozliczenie 5 akcji Orlenu po 150 zł dwa dni później w historii finansowej
        // (np. KGHM rozliczony w okresie, którego wyciąg z historii finansowej nie obejmuje) - to różne transakcje.
        const string trades = """
            Data;Walor;Rachunek;Waluta;Liczba;Strona;Cena;Wartość przed prowizją;Prowizja;Wartość po prowizji
            10.03.2025 11:00:00;KGHM;123;PLN;5,00;K;150,00;750,00;2,93;752,93
            """;
        const string finance = """
            Data;Rachunek;Waluta;Tytuł operacji;Wartość
            05.03.2025;123;PLN;Przelew do DM BOŚ;2000,00
            12.03.2025;123;PLN;Rozliczenie transakcji kupna: ORLEN SA (PLPKN0000018) PKN 5.000000 x 150.000000 PLN nr Z1;-751,50
            """;

        var stored = await ImportBossaSeparatelyAsync(host, user.Id, trades, finance, financeFirst);

        // Zakup Orlenu zostaje - wcześniej transakcja KGHM go usuwała (zastąpienie rozliczenia) albo rozliczenie Orlenu było jej duplikatem.
        var instruments = host.Get<IInstrumentRepository>();
        var (kghm, orlen) = ((await instruments.GetByQuoteSymbolAsync("KGH.WA"))!.Id, (await instruments.GetByQuoteSymbolAsync("PKN.WA"))!.Id);
        var buys = stored.Where(t => t.Type == TransactionType.Buy).ToList();
        Assert.Equal(2, buys.Count);
        Assert.StartsWith("bossa:t:", Assert.Single(buys, t => t.InstrumentId == kghm).ExternalId, StringComparison.Ordinal);
        var orlenBuy = Assert.Single(buys, t => t.InstrumentId == orlen);
        Assert.Equal((5m, 1.50m), (orlenBuy.Quantity, orlenBuy.Fee));
        Assert.StartsWith("bossa:f:", orlenBuy.ExternalId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Purchase_replaces_the_lot_recreated_from_a_redemption_only_on_its_own_register()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        // Ta sama seria kupiona tego samego dnia w dwóch rejestrach (IKE i zwykłym) - partia odtworzona z eksportu wykupów IKE ma ten sam
        // identyfikator co strona zakupu z eksportu rejestru zwykłego.
        ImportParseResult Register(string key, ImportedTransaction transaction)
        {
            var parsed = new ImportParseResult { Source = "test", ExternalIdsScopedToAccount = true };
            parsed.Accounts.Add(new ImportedBrokerAccount(key, $"Obligacje {key}", BrokerKind.Other, "PLN", [new ImportedCashAccount($"{key}-cash", "PLN", "PLN")],
                [new ImportedSecuritiesAccount($"{key}-sec", "Rejestr", $"{key}-cash")]));
            parsed.Instruments.Add(new ImportedInstrument("edo", "EDO0130", "EDO0130", "PLN", Domain.Instruments.InstrumentType.Stock));
            parsed.Transactions.Add(transaction);
            return parsed;
        }

        var lot = new ImportedTransaction
        {
            ExternalId = "osp:partia:EDO0130:20200115", Type = TransactionType.DeliveryIn, Date = new DateTime(2020, 1, 15), CashKey = "ike-cash",
            SecuritiesKey = "ike-sec", InstrumentKey = "edo", Quantity = 10, Price = 100m, PriceCurrency = "PLN", GrossAmount = 1000m, Currency = "PLN",
        };
        var buy = new ImportedTransaction
        {
            ExternalId = ImportedTransaction.CombineIds("osp:zakup:EDO0130:1:20200115", "osp:partia:EDO0130:20200115"), Type = TransactionType.Buy,
            Date = new DateTime(2020, 1, 15), CashKey = "zwykly-cash", SecuritiesKey = "zwykly-sec", InstrumentKey = "edo", Quantity = 10, Price = 100m,
            PriceCurrency = "PLN", GrossAmount = 1000m, Currency = "PLN",
        };

        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "ike", Parsed = Register("ike", lot) });
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "zwykly", Parsed = Register("zwykly", buy) });

        // Zakup zastępuje odtworzoną partię tylko na swoim rachunku - partia w IKE zostaje.
        var registers = await host.Access.GetOwnAccountsAsync(user.Id);
        var (ike, regular) = (registers.Single(a => a.Name == "Obligacje ike"), registers.Single(a => a.Name == "Obligacje zwykly"));
        var repository = host.Get<ITransactionRepository>();
        Assert.Equal(TransactionType.Buy, Assert.Single(await repository.GetByBrokerAccountsAsync([regular.Id])).Type);
        Assert.Equal(TransactionType.DeliveryIn, Assert.Single(await repository.GetByBrokerAccountsAsync([ike.Id])).Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Currency_exchange_with_both_side_ids_replaces_or_blocks_the_incoming_side_imported_alone(bool exchangeFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(ImportedTransaction transaction)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN",
                [new ImportedCashAccount("a-pln", "PLN", "PLN"), new ImportedCashAccount("a-usd", "USD", "USD")], []));
            parsed.Transactions.Add(transaction);
            return parsed;
        }

        var deposit = Report(new ImportedTransaction
        {
            ExternalId = "xtb:op:201", Type = TransactionType.Deposit, Date = new DateTime(2025, 1, 5), CashKey = "a-usd", GrossAmount = 1000m, Currency = "USD",
        });
        var exchange = Report(new ImportedTransaction
        {
            ExternalId = "xtb:op:102||xtb:op:201", Type = TransactionType.CurrencyExchange, Date = new DateTime(2025, 1, 5), CashKey = "a-pln",
            CounterCashKey = "a-usd", GrossAmount = 4000m, CounterAmount = 1000m, Currency = "PLN", CounterCurrency = "USD",
        });
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "1", Parsed = exchangeFirst ? exchange : deposit });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "2", Parsed = exchangeFirst ? deposit : exchange, AccountMapping = new() { ["a"] = account.Id } });

        // Dolary z przelewu liczone raz: wymiana zastępuje zapisaną wcześniej samą wpłatę albo blokuje późniejszą.
        var tx = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal((TransactionType.CurrencyExchange, "xtb:op:102||xtb:op:201"), (tx.Type, tx.ExternalId));
    }

    [Fact]
    public async Task Currency_exchange_replaces_both_sides_imported_earlier_from_single_reports()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(ImportedTransaction transaction)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN",
                [new ImportedCashAccount("a-pln", "PLN", "PLN"), new ImportedCashAccount("a-usd", "USD", "USD")], []));
            parsed.Transactions.Add(transaction);
            return parsed;
        }

        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "pln", Parsed = Report(new ImportedTransaction
            {
                ExternalId = "xtb:op:102", Type = TransactionType.Withdrawal, Date = new DateTime(2025, 1, 5), CashKey = "a-pln", GrossAmount = 4000m, Currency = "PLN",
            }),
        });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "usd", AccountMapping = new() { ["a"] = account.Id }, Parsed = Report(new ImportedTransaction
            {
                ExternalId = "xtb:op:201", Type = TransactionType.Deposit, Date = new DateTime(2025, 1, 5), CashKey = "a-usd", GrossAmount = 1000m, Currency = "USD",
            }),
        });

        // Raport z obu rachunków: wymiana zastępuje obie strony zapisane osobno (nie jest duplikatem i nie kasuje ich bez zastępstwa).
        var result = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "oba", AccountMapping = new() { ["a"] = account.Id }, Parsed = Report(new ImportedTransaction
            {
                ExternalId = "xtb:op:102||xtb:op:201", Type = TransactionType.CurrencyExchange, Date = new DateTime(2025, 1, 5), CashKey = "a-pln",
                CounterCashKey = "a-usd", GrossAmount = 4000m, CounterAmount = 1000m, Currency = "PLN", CounterCurrency = "USD",
            }),
        });

        var tx = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal((TransactionType.CurrencyExchange, "xtb:op:102||xtb:op:201", 1), (tx.Type, tx.ExternalId, result.Imported));
        Assert.Contains(result.Warnings, w => w.StartsWith("2 stron przeniesień", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dividend_cancelled_by_the_broker_in_a_later_report_is_removed_and_not_reimported(bool laterReportFirst)
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(params ImportedTransaction[] transactions)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")], []));
            parsed.Instruments.Add(new ImportedInstrument("pkn", "PKN", "PKN Orlen", "PLN", Domain.Instruments.InstrumentType.Stock));
            parsed.Transactions.AddRange(transactions);
            return parsed;
        }

        ImportedTransaction Dividend(string id, decimal gross, int day) => new()
        {
            ExternalId = id, Type = TransactionType.Dividend, Date = new DateTime(2025, 7, day), CashKey = "a-cash", InstrumentKey = "pkn",
            GrossAmount = gross, Currency = "PLN",
        };

        // Raport do 01.07: dywidenda 28. Raport roczny: 28 anulowana korektą 29 (ślad bez wpływu na saldo), nowa wypłata 30.
        var early = Report(Dividend("xtb:op:28", 100m, 1));
        var later = Report(new ImportedTransaction
        {
            ExternalId = "xtb:op:28||xtb:op:29", IsCancellation = true, Type = TransactionType.CashTransfer, Date = new DateTime(2025, 7, 2),
            CashKey = "a-cash", CounterCashKey = "a-cash", GrossAmount = 100m, CounterAmount = 100m, CounterCurrency = "PLN", Currency = "PLN",
            Parts = [new ImportedPart("xtb:op:28", 100m, false), new ImportedPart("xtb:op:29", -100m, false)],
        }, Dividend("xtb:op:30", 95m, 3));
        var first = await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "1", Parsed = laterReportFirst ? later : early });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var second = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "2", Parsed = laterReportFirst ? early : later, AccountMapping = new() { ["a"] = account.Id } });

        var txs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]);
        Assert.Equal([95m], txs.Where(t => t.Type == TransactionType.Dividend).Select(t => t.GrossAmount));
        Assert.Equal(95m, txs.Sum(t => t.CashEffect + t.CounterCashEffect)); // ślad: przelew na ten sam rachunek
        if (!laterReportFirst)
        {
            Assert.Contains(second.Warnings, w => w.Contains("anulował korektą", StringComparison.Ordinal));
        }

        Assert.DoesNotContain(first.Warnings.Concat(second.Warnings), w => w.Contains("przeniesień", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Merged_cfd_result_replaces_components_imported_separately_from_an_overlapping_report()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(params ImportedTransaction[] transactions)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")], []));
            parsed.Instruments.Add(new ImportedInstrument("oil", "OIL", "OIL", "PLN", Domain.Instruments.InstrumentType.Cfd));
            parsed.Transactions.AddRange(transactions);
            return parsed;
        }

        ImportedTransaction Cfd(string id, TransactionType type, decimal gross, decimal fee, int day, params ImportedPart[] parts) => new()
        {
            ExternalId = id, Type = type, Date = new DateTime(2025, 3, day), CashKey = "a-cash", InstrumentKey = "oil",
            GrossAmount = gross, Fee = fee, Currency = "PLN", Parts = parts.Length > 0 ? parts : null,
        };

        // Raport do 20.03: pozycja otwarta - swap zapisany osobno.
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "do-20-03", Parsed = Report(
            Cfd("xtb:op:205", TransactionType.DerivativeLoss, 0.45m, 0, 20)) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        // Raport od 1.01 do 30.04: zamknięcie 206 scalone ze swapem 205.
        var merged = Cfd("xtb:op:206||xtb:op:205", TransactionType.DerivativeGain, 3m, 0.45m, 28,
            new ImportedPart("xtb:op:206", 3m, false), new ImportedPart("xtb:op:205", -0.45m, true));
        var second = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "od-01-01", Parsed = Report(merged), AccountMapping = new() { ["a"] = account.Id } });
        var again = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "od-01-01", Parsed = Report(merged), AccountMapping = new() { ["a"] = account.Id } });

        Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var txs = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).OrderBy(t => t.Date).ToList();
        // Swap 205 zapisany osobno zastąpiony operacją wyniku z kosztami w Fee (jak w PIT-8C) - liczony raz.
        Assert.Equal([("xtb:op:206||xtb:op:205", 3m, 0.45m)], txs.Select(t => (t.ExternalId!, t.GrossAmount, t.Fee)));
        Assert.Equal(2.55m, txs.Sum(t => t.CashEffect));
        Assert.Equal(1, second.Imported);
        Assert.Equal(0, again.Imported); // ponowny import - wszystkie składowe już są

        // Operacja zapisana przed wprowadzeniem składowych (identyfikator ostatniego zamknięcia, koszty w Fee) - zastąpiona tą samą wersją.
        var legacyUser = await host.RegisterAsync("ola");
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = legacyUser.Id, FileName = "stary", Parsed = Report(
            Cfd("xtb:op:206", TransactionType.DerivativeGain, 3m, 0.45m, 28)) });
        var legacyAccount = Assert.Single(await host.Access.GetOwnAccountsAsync(legacyUser.Id));
        var legacy = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = legacyUser.Id, FileName = "nowy", Parsed = Report(merged), AccountMapping = new() { ["a"] = legacyAccount.Id } });
        Assert.Equal(1, legacy.Imported);
        var legacyTxs = await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([legacyAccount.Id]);
        Assert.Equal([("xtb:op:206||xtb:op:205", 3m, 0.45m)], legacyTxs.Select(t => (t.ExternalId!, t.GrossAmount, t.Fee)));
    }

    [Fact]
    public async Task Cfd_swaps_from_a_yearly_report_are_taxed_with_the_close_from_the_next_one_and_old_records_get_their_position_marks()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(params ImportedTransaction[] transactions)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")], []));
            parsed.Instruments.Add(new ImportedInstrument("oil", "OIL", "OIL", "PLN", Domain.Instruments.InstrumentType.Cfd));
            parsed.Transactions.AddRange(transactions);
            return parsed;
        }

        ImportedTransaction Cfd(string id, TransactionType type, decimal gross, decimal fee, DateTime date, bool marked, params ImportedPart[] parts) => new()
        {
            ExternalId = id, Type = type, Date = date, CashKey = "a-cash", InstrumentKey = "oil", GrossAmount = gross, Fee = fee, Currency = "PLN",
            Parts = parts.Length > 0 ? parts : null, LotKey = marked ? "xtb:900" : null,
            PositionEffect = marked && parts.Length > 0 ? PositionEffect.Close : PositionEffect.None,
        };

        ImportedTransaction Swap(bool marked) => Cfd("xtb:op:301", TransactionType.DerivativeLoss, 40m, 0, new DateTime(2024, 12, 20), marked);
        ImportedTransaction Close(bool marked) => Cfd("xtb:op:302||xtb:op:303", TransactionType.DerivativeGain, 500m, 10m, new DateTime(2025, 1, 15), marked,
            new ImportedPart("xtb:op:302", 500m, false), new ImportedPart("xtb:op:303", -10m, true));

        // Raport za 2024 r.: pozycja otwarta, grudniowy swap osobno. Raport za 2025 r.: zamknięcie ze swapem ze stycznia.
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "2024", Parsed = Report(Swap(marked: true)) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "2025", Parsed = Report(Close(marked: true)), AccountMapping = new() { ["a"] = account.Id } });

        var storedInitial = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).OrderBy(t => t.Date).ToList();
        Assert.Equal([("xtb:900", PositionEffect.None), ("xtb:900", PositionEffect.Close)], storedInitial.Select(t => (t.LotKey!, t.PositionEffect)));

        // Te same raporty wczytane kiedyś bez numerów pozycji: ponowny import niczego nie dubluje i uzupełnia oznaczenia.
        var old = await host.RegisterAsync("ola");
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = old.Id, FileName = "2024", Parsed = Report(Swap(marked: false)) });
        var oldAccount = Assert.Single(await host.Access.GetOwnAccountsAsync(old.Id));
        await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = old.Id, FileName = "2025", Parsed = Report(Close(marked: false)), AccountMapping = new() { ["a"] = oldAccount.Id } });

        var again = await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = old.Id, FileName = "oba", Parsed = Report(Swap(marked: true), Close(marked: true)), AccountMapping = new() { ["a"] = oldAccount.Id } });

        Assert.Equal(0, again.Imported);
        var stored = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([oldAccount.Id])).OrderBy(t => t.Date).ToList();
        Assert.Equal([("xtb:900", PositionEffect.None), ("xtb:900", PositionEffect.Close)], stored.Select(t => (t.LotKey!, t.PositionEffect)));
    }

    [Fact]
    public async Task Old_merged_cfd_loss_keeps_its_place_in_taxes_when_only_the_report_from_before_the_close_is_imported_again()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(params ImportedTransaction[] transactions)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "PLN", [new ImportedCashAccount("a-cash", "PLN", "PLN")], []));
            parsed.Instruments.Add(new ImportedInstrument("oil", "OIL", "OIL", "PLN", Domain.Instruments.InstrumentType.Cfd));
            parsed.Transactions.AddRange(transactions);
            return parsed;
        }

        ImportedPart[] parts = [new("xtb:op:402", -200m, false), new("xtb:op:401", -15m, true)];
        ImportedTransaction Close(bool marked) => new()
        {
            ExternalId = "xtb:op:402||xtb:op:401", Type = TransactionType.DerivativeLoss, Date = new DateTime(2025, 3, 28), CashKey = "a-cash",
            InstrumentKey = "oil", GrossAmount = 200m, Fee = 15m, Currency = "PLN", Parts = parts,
            LotKey = marked ? "xtb:910" : null, PositionEffect = marked ? PositionEffect.Close : PositionEffect.None,
        };

        // Strata z zamknięcia pozycji scalona ze swapem 401, zapisana przed numerami pozycji.
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "od-01-01", Parsed = Report(Close(marked: false)) });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));

        // Ponownie wczytany sam raport sprzed zamknięcia: swap 401 osobno, już z numerem pozycji.
        var swapOnly = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id, FileName = "do-20-03", AccountMapping = new() { ["a"] = account.Id },
            Parsed = Report(new ImportedTransaction
            {
                ExternalId = "xtb:op:401", Type = TransactionType.DerivativeLoss, Date = new DateTime(2025, 3, 20), CashKey = "a-cash",
                InstrumentKey = "oil", GrossAmount = 15m, Currency = "PLN", LotKey = "xtb:910",
            }),
        });

        // Zapisane zamknięcie nie dostaje samego numeru pozycji - inaczej strata czekałaby w podatkach jak koszt pozycji otwartej.
        Assert.Equal(0, swapOnly.Imported);
        var stored = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal((null, PositionEffect.None), (stored.LotKey, stored.PositionEffect));

        // Raport z zamknięciem uzupełnia numer pozycji razem z oznaczeniem zamknięcia.
        await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "od-01-01", Parsed = Report(Close(marked: true)), AccountMapping = new() { ["a"] = account.Id } });
        stored = Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal(("xtb:910", PositionEffect.Close), (stored.LotKey, stored.PositionEffect));
    }

    [Fact]
    public async Task Dividend_from_a_later_overlapping_statement_replaces_the_stored_one_with_its_corrections()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        Guid? accountId = null;
        async Task<ImportCommitResult> Import(ImportedTransaction dividend)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "IBKR", BrokerKind.InteractiveBrokers, "USD", [new ImportedCashAccount("a-usd", "USD", "USD")], []));
            parsed.Instruments.Add(new ImportedInstrument("ko", "KO", "Coca-Cola", "USD", Domain.Instruments.InstrumentType.Stock, Country: "US"));
            parsed.Transactions.Add(dividend);
            var result = await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "wyciag", Parsed = parsed,
                AccountMapping = accountId is { } id ? new() { ["a"] = id } : [],
            });
            accountId ??= Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id)).Id;
            return result;
        }

        ImportedTransaction Dividend(decimal gross, decimal tax, ImportedPart[] parts, params string[] legacy) => new()
        {
            ExternalId = parts.Length > 0 ? ImportedTransaction.CombineIds(parts.Select(p => p.ExternalId)) : legacy[0],
            Type = TransactionType.Dividend, Date = new DateTime(2025, 3, 15, 12, 0, 0), CashKey = "a-usd", InstrumentKey = "ko",
            GrossAmount = gross, Tax = tax, Currency = "USD", Parts = parts.Length > 0 ? parts : null, LegacyIds = legacy.Length > 0 ? legacy : null,
        };
        async Task<List<(decimal, decimal)>> Stored() =>
            (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([accountId!.Value])).Select(t => (t.GrossAmount, t.Tax)).ToList();

        // Wyciąg I-VI: dywidenda 100 z podatkiem 30.
        var d1 = new ImportedPart("dr1", 100m, false);
        var w1 = new ImportedPart("wr1", -30m, true);
        await Import(Dividend(100m, 30m, [d1, w1]));
        // Wyciąg roczny: po złożeniu W-8BEN korekta podatku z datą wypłaty (+30, -15) - dywidenda zastąpiona, podatek 15.
        var corrected = await Import(Dividend(100m, 15m, [d1, w1, new ImportedPart("wr2", 30m, true), new ImportedPart("wr3", -15m, true)]));
        Assert.Equal([(100m, 15m)], await Stored());
        Assert.Contains(corrected.Warnings, w => w.Contains("pełniejszą wersją", StringComparison.Ordinal));
        Assert.Equal(0, (await Import(Dividend(100m, 15m, [d1, w1, new ImportedPart("wr2", 30m, true), new ImportedPart("wr3", -15m, true)]))).Imported);
        // Wycofanie importu z korektą przywraca poprzednią wersję dywidendy.
        await host.Import.UndoAsync(user.Id, corrected.BatchId!.Value);
        Assert.Equal([(100m, 30m)], await Stored());

        // Dywidenda zapisana przed wprowadzeniem składowych (identyfikator z sumy brutto), w nowszym wyciągu korekta stawki: +100, -100, +90.
        user = await host.RegisterAsync("ola");
        accountId = null;
        await Import(Dividend(100m, 15m, [], "ibkr:d:suma-100"));
        await Import(Dividend(90m, 13.5m,
            [new ImportedPart("dr1", 100m, false), new ImportedPart("dr2", -100m, false), new ImportedPart("dr3", 90m, false), new ImportedPart("wr1", -13.5m, true)],
            "ibkr:d:suma-100", "ibkr:d:suma-90"));
        Assert.Equal([(90m, 13.5m)], await Stored()); // nie 100 + 90
    }

    [Fact]
    public async Task Replacing_a_legacy_lot_preserves_outside_portfolio_and_holder_label()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        ImportParseResult Report(string externalId, params string[] legacyIds)
        {
            var parsed = new ImportParseResult { Source = "test" };
            parsed.Accounts.Add(new ImportedBrokerAccount("a", "XTB", BrokerKind.Xtb, "USD",
                [new ImportedCashAccount("a-usd", "USD", "USD")],
                [new ImportedSecuritiesAccount("a-sec", "XTB", "USD")]));
            parsed.Instruments.Add(new ImportedInstrument("ko", "KO", "Coca-Cola", "USD", Domain.Instruments.InstrumentType.Stock, Country: "US"));
            parsed.Transactions.Add(new ImportedTransaction
            {
                ExternalId = externalId,
                LegacyIds = legacyIds.Length > 0 ? legacyIds : null,
                IsReconstructedLot = true,
                Type = TransactionType.DeliveryIn,
                Date = new DateTime(2025, 2, 11, 15, 30, 0),
                SecuritiesKey = "a-sec",
                InstrumentKey = "ko",
                Quantity = 5m,
                Price = 60m,
                GrossAmount = 300m,
                Currency = "USD",
            });
            return parsed;
        }

        // Partia zapisana wcześniejszą wersją importera (np. xtb:pos:1800000001.0) i oznaczona przez użytkownika jako poza portfelem.
        await host.Import.CommitAsync(new ImportCommitRequest
            { OwnerUserId = user.Id, FileName = "stary", Parsed = Report("xtb:pos:1800000001.0") });
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var txRepo = host.Get<ITransactionRepository>();
        var legacyTx = Assert.Single(await txRepo.GetByBrokerAccountsAsync([account.Id]));
        legacyTx.OutsidePortfolio = true;
        legacyTx.HolderLabel = "Córka";
        await txRepo.UpdateAsync(legacyTx);

        // Ponowny import z poprawnym identyfikatorem zastępuje dawny zapis, ale zachowuje OutsidePortfolio i HolderLabel.
        var migrated = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "nowy",
            Parsed = Report("xtb:pos:1800000001", "xtb:pos:1800000001.0"),
            AccountMapping = new() { ["a"] = account.Id },
        });

        Assert.Equal(1, migrated.Imported);
        var current = Assert.Single(await txRepo.GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal(("xtb:pos:1800000001", true, "Córka"), (current.ExternalId, current.OutsidePortfolio, current.HolderLabel));

        // Wycofanie importu przywraca poprzedni zapis wraz z jego oznaczeniami.
        await host.Import.UndoAsync(user.Id, migrated.BatchId!.Value);
        var restored = Assert.Single(await txRepo.GetByBrokerAccountsAsync([account.Id]));
        Assert.Equal(("xtb:pos:1800000001.0", true, "Córka"), (restored.ExternalId, restored.OutsidePortfolio, restored.HolderLabel));
    }

    [Fact]
    public async Task Multi_currency_xtb_import_binds_pln_eur_and_usd_trades_to_separate_securities_accounts_and_works_from_zip_with_subdirectories()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var txRepo = host.Get<ITransactionRepository>();
        var (pln, eur, usd) = Infrastructure.Tests.Import.XtbSamples.MultiCurrencyWithPlan();

        // Paczka ZIP ze strukturą podkatalogów numerów kont (jak eksport XTB) oraz śmieciami systemowymi i obcym PDF-em.
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var archive = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string entryPath, byte[] data)
                {
                    using var s = archive.CreateEntry(entryPath).Open();
                    s.Write(data);
                }

                Add(eur.FileName, eur.Content);
                Add(pln.FileName, pln.Content);
                Add(usd.FileName, usd.Content);
                Add("__MACOSX/100002/._EUR_100002_2025-05-01_2025-05-15.xlsx", [1, 2, 3]);
                Add("100002/podsumowanie.pdf", [0x25, 0x50, 0x44, 0x46]);
                Add("readme.txt", "Notatka z eksportu"u8.ToArray());
            }

            zipBytes = ms.ToArray();
        }

        // 1) Automatyczne rozpoznanie z jednego archiwum ZIP: 3 osobne rachunki XTB (PLN, EUR, USD) z numerami kont.
        var recognized = await host.Import.RecognizeAsync([new ImportFile("xtb-paczka.zip", zipBytes)], user.Id);
        var candidate = Assert.Single(recognized.Candidates);
        Assert.Equal("xtb", candidate.Importer.Key);
        Assert.Equal(["PLN", "EUR", "USD"], candidate.Parsed.Accounts.Select(a => a.BaseCurrency));
        Assert.Equal(["100001", "100002", "100003"], candidate.Parsed.Accounts.Select(a => a.AccountNumber));

        // 1a) Scenariusz 3 osobnych kont maklerskich w FinTeczce (XTB PLN, XTB EUR, XTB USD - założonych ręcznie bez numeru konta):
        //     każdy plik z paczki dopasowuje się automatycznie do właściwego konta i trafiają na niego wyłącznie jego transakcje.
        var accPln = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "XTB złotówki", Broker = BrokerKind.Xtb, BaseCurrency = "PLN" });
        var accEur = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "XTB euro", Broker = BrokerKind.Xtb, BaseCurrency = "EUR" });
        var accUsd = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "XTB dolary", Broker = BrokerKind.Xtb, BaseCurrency = "USD" });
        var autoMapping = candidate.Parsed.Accounts.ToDictionary(a => a.Key, a => ImportService.FindExistingAccount([accPln, accEur, accUsd], a)?.Id);
        Assert.Equal(accPln.Id, autoMapping["xtb-PLN"]);
        Assert.Equal(accEur.Id, autoMapping["xtb-EUR"]);
        Assert.Equal(accUsd.Id, autoMapping["xtb-USD"]);

        var commit = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "xtb-paczka.zip",
            Parsed = candidate.Parsed,
            AccountMapping = autoMapping,
            ResolveInstrumentsOnline = false,
        });
        Assert.DoesNotContain(commit.Warnings, w => w.Contains("przeniesień w obrębie jednego konta", StringComparison.OrdinalIgnoreCase));

        // Historia importów pokazuje wszystkie 3 konta objęte paczką ZIP, a nie tylko pierwsze.
        var historyEntry = Assert.Single(await host.Import.GetBatchHistoryAsync(user.Id));
        Assert.Equal([accPln.Id, accEur.Id, accUsd.Id], historyEntry.AccountIds);

        Assert.Equal(["PKN"], (await txRepo.GetByBrokerAccountsAsync([accPln.Id])).Where(t => t.Type == TransactionType.Buy)
            .Select(t => host.Get<IInstrumentRepository>().GetByIdAsync(t.InstrumentId!.Value).Result!.Symbol));
        Assert.Equal(["DEMO"], (await txRepo.GetByBrokerAccountsAsync([accEur.Id])).Where(t => t.Type == TransactionType.Buy)
            .Select(t => host.Get<IInstrumentRepository>().GetByIdAsync(t.InstrumentId!.Value).Result!.Symbol));
        Assert.Equal(["AAPL"], (await txRepo.GetByBrokerAccountsAsync([accUsd.Id])).Where(t => t.Type == TransactionType.Buy)
            .Select(t => host.Get<IInstrumentRepository>().GetByIdAsync(t.InstrumentId!.Value).Result!.Symbol));

        // Numery kont uzupełnione z pierwszego importu, a przelew na subkonto Planu Inwestycyjnego nie zmienia salda EUR (200 - 60 = 140 EUR).
        var reloadedAccounts = (await host.Access.GetOwnAccountsAsync(user.Id)).ToDictionary(a => a.Id);
        Assert.Equal(("100001", "100002", "100003"),
            (reloadedAccounts[accPln.Id].AccountNumber, reloadedAccounts[accEur.Id].AccountNumber, reloadedAccounts[accUsd.Id].AccountNumber));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(140m, snapshot.Accounts.Single(a => a.Account.Id == accEur.Id).Cash.Single(c => c.Currency == "EUR").Balance);

        // 1b) Scenariusz jednego wspólnego konta XTB (z numerami wszystkich subkont i osobnymi rachunkami papierów PLN/EUR/USD):
        //     wszystkie 3 wiersze dopasowują się do wspólnego konta, a każdy trafia na właściwy rachunek papierów.
        var combined = await host.Accounts.CreateAsync(user.Id, new AccountInput
            { Name = "Mój XTB", Broker = BrokerKind.Xtb, BaseCurrency = "PLN", AdditionalCurrencies = ["EUR", "USD"], AccountNumber = "100001, 100002, 100003" });
        var ownEur = await host.Accounts.AddSecuritiesAccountAsync(user.Id, combined.Id, "Rachunek EUR", combined.CashAccounts.Single(c => c.Currency == "EUR").Id);
        var ownUsd = await host.Accounts.AddSecuritiesAccountAsync(user.Id, combined.Id, "Rachunek USD", combined.CashAccounts.Single(c => c.Currency == "USD").Id);

        var singleEurParsed = await host.Import.ParseAsync("xtb", [new ImportFile("EUR_100002_2025-05-01_2025-05-15.xlsx", eur.Content)], user.Id);
        Assert.Same(combined, ImportService.FindExistingAccount([combined], singleEurParsed.Accounts.Single()));

        var reParsed = await host.Import.ParseAsync("xtb", [new ImportFile("xtb-paczka.zip", zipBytes)], user.Id);
        Assert.All(reParsed.Accounts, a => Assert.Same(combined, ImportService.FindExistingAccount([combined], a)));

        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = "xtb-paczka.zip",
            Parsed = reParsed,
            AccountMapping = reParsed.Accounts.ToDictionary(a => a.Key, _ => (Guid?)combined.Id),
            SkipDuplicates = false,
            ResolveInstrumentsOnline = false,
        });
        var combinedBuys = (await txRepo.GetByBrokerAccountsAsync([combined.Id])).Where(t => t.Type == TransactionType.Buy).ToDictionary(t => t.Currency);
        Assert.Equal(ownEur.Id, combinedBuys["EUR"].SecuritiesAccountId);
        Assert.Equal(ownUsd.Id, combinedBuys["USD"].SecuritiesAccountId);
        Assert.NotEqual(ownEur.Id, combinedBuys["PLN"].SecuritiesAccountId);
    }

    [Fact]
    public void Import_archive_rejects_corrupt_empty_and_unsupported_zips()
    {
        Assert.Throws<DomainException>(() => ImportArchive.Expand([new ImportFile("uszkodzony.zip", "nie zip"u8.ToArray())]));

        byte[] emptyZip;
        using (var ms = new MemoryStream())
        {
            using (new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true)) { }
            emptyZip = ms.ToArray();
        }

        Assert.Throws<DomainException>(() => ImportArchive.Expand([new ImportFile("pusty.zip", emptyZip)]));

        byte[] pdfOnlyZip;
        using (var ms = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using var s = z.CreateEntry("100002/raport.pdf").Open();
                s.Write([1, 2, 3]);
            }

            pdfOnlyZip = ms.ToArray();
        }

        var ex = Assert.Throws<DomainException>(() => ImportArchive.Expand([new ImportFile("tylko-pdf.zip", pdfOnlyZip)], [".xlsx"]));
        Assert.Contains(".xlsx", ex.Message, StringComparison.Ordinal);

        // Poprawny nagłówek ZIP, ale uszkodzone bajty strumienia deflate w środku wpisu (offset = 30 + długość nazwy) - czysty DomainException.
        const string entryName = "100002/EUR_100002.xlsx";
        byte[] badEntryZip;
        using (var ms = new MemoryStream())
        {
            using (var z = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using var s = z.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Optimal).Open();
                var payload = new byte[4096];
                for (var i = 0; i < payload.Length; i++)
                {
                    payload[i] = (byte)(i * 31 % 251);
                }

                s.Write(payload);
            }

            badEntryZip = ms.ToArray();
            var dataOffset = 30 + entryName.Length;
            badEntryZip[dataOffset] ^= 0xFF;
            badEntryZip[dataOffset + 1] ^= 0xFF;
        }

        var corruptEx = Assert.Throws<DomainException>(() => ImportArchive.Expand([new ImportFile("uszkodzony-wpis.zip", badEntryZip)], [".xlsx"]));
        Assert.Contains("uszkodzony-wpis.zip", corruptEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Auto_account_matching_respects_wrapper_ignores_other_broker_and_appends_new_xtb_subaccount_numbers()
    {
        var standardBossa = new BrokerAccount { Name = "BOSSA zwykłe", Broker = BrokerKind.Bossa, Wrapper = AccountWrapper.Standard, BaseCurrency = "PLN" };
        var importedBossaIke = new ImportedBrokerAccount("bossa-ike", "BOSSA IKE", BrokerKind.Bossa, "PLN", [], []) { Wrapper = AccountWrapper.Ike, AccountNumber = "12345" };
        Assert.Null(ImportService.FindExistingAccount([standardBossa], importedBossaIke));

        var otherExisting = new BrokerAccount { Name = "Inny broker A", Broker = BrokerKind.Other, Wrapper = AccountWrapper.Standard, BaseCurrency = "PLN" };
        var otherImported = new ImportedBrokerAccount("schema-b", "Inny broker B", BrokerKind.Other, "PLN", [], []);
        Assert.Null(ImportService.FindExistingAccount([otherExisting], otherImported));

        // Wspólne konto XTB z zapisanym dotąd numerem PLN dopisuje numer EUR przy jawnym mapowaniu, więc kolejny import dopasuje EUR automatycznie.
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var combined = await host.Accounts.CreateAsync(user.Id, new AccountInput
            { Name = "XTB wspólne", Broker = BrokerKind.Xtb, BaseCurrency = "PLN", AccountNumber = "100001" });
        var (_, eur, _) = Infrastructure.Tests.Import.XtbSamples.MultiCurrencyWithPlan();
        var eurParsed = await host.Import.ParseAsync("xtb", [eur], user.Id);
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = eur.FileName,
            Parsed = eurParsed,
            AccountMapping = new() { ["xtb-EUR"] = combined.Id },
            ResolveInstrumentsOnline = false,
        });

        var reloaded = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Contains("100001", reloaded.AccountNumber!, StringComparison.Ordinal);
        Assert.Contains("100002", reloaded.AccountNumber!, StringComparison.Ordinal);
        Assert.Same(reloaded, ImportService.FindExistingAccount([reloaded], eurParsed.Accounts.Single()));
    }
}

