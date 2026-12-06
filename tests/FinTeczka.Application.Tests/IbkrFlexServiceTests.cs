using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Security;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure.Tests.Import;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Samoczynny dopływ operacji z Interactive Brokers (Opis.txt pkt 63): raport Flex Query pobierany tokenem (atrapa usługi), import pliku Flex
/// obok raportów CSV bez dublowania operacji. Dane zmyślone.
/// </summary>
public class IbkrFlexServiceTests
{
    private const string Token = "123456789012345678901234";
    private const string QueryId = "800969";

    /// <summary>Serwis bez przerw między raportami (w programie - kilkanaście sekund z powodu limitu żądań usługi).</summary>
    private static IbkrFlexService Flex(TestHost host)
    {
        var flex = host.Get<IbkrFlexService>();
        flex.Pause = (_, _) => Task.CompletedTask;
        return flex;
    }

    /// <summary>Raport za podany okres (jak wydaje go usługa) z jedną wpłatą w jego pierwszym dniu - do rozróżniania okresów.</summary>
    private static string ReportOf(FlexPeriod period) => IbkrFlexSamples.Report(IbkrFlexSamples.StatementOf(
        $"""<CashTransactions><CashTransaction currency="USD" symbol="" description="CASH RECEIPTS / ELECTRONIC FUND TRANSFERS" settleDate="{period.From:yyyyMMdd}" amount="100" type="Deposits/Withdrawals" levelOfDetail="DETAIL" /></CashTransactions>""",
        from: period.From.ToString("yyyyMMdd"), to: period.To.ToString("yyyyMMdd")));

    private static ImportFile FlexFile(string xml, string name = "flex.xml") => new(name, Encoding.UTF8.GetBytes(xml));

    private static ImportFile CsvFile(string csv = IbkrSamples.Statement) => new("U1234567.csv", Encoding.UTF8.GetBytes(csv));

    /// <summary>Import pliku w jednym z formatów IBKR; bez mapowania zakłada konto (ze stanem początkowym).</summary>
    private static async Task<ImportCommitResult> ImportAsync(TestHost host, Guid userId, string importerKey, ImportFile file, Guid? accountId = null) =>
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = userId,
            FileName = file.FileName,
            Parsed = await host.Import.ParseAsync(importerKey, [file], userId),
            AccountMapping = accountId is { } id ? new() { ["ibkr-U1234567"] = id } : [],
            IncludeOpeningBalances = accountId is null,
            ResolveInstrumentsOnline = false,
        });

    private static async Task<Guid> AccountIdAsync(TestHost host, Guid userId) => (await host.Access.GetOwnAccountsAsync(userId)).Single().Id;

    private static async Task<IReadOnlyList<Transaction>> StoredAsync(TestHost host, Guid userId) =>
        await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync((await host.Access.GetOwnAccountsAsync(userId)).Select(a => a.Id).ToList());

    private static async Task<int> CountAsync(TestHost host, Guid userId) => (await StoredAsync(host, userId)).Count;

    private static string Deposits(params (string Description, string Amount)[] rows) => IbkrFlexSamples.Report(IbkrFlexSamples.StatementOf(
        "<CashTransactions>" + string.Concat(rows.Select(r =>
            $"""<CashTransaction currency="USD" symbol="" description="{r.Description}" settleDate="20250110" amount="{r.Amount}" type="Deposits/Withdrawals" levelOfDetail="DETAIL" />"""))
        + "</CashTransactions>"));

    [Fact]
    public async Task Settings_are_validated_and_the_token_is_never_returned()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var flex = Flex(host);

        Assert.Equal((false, false, false), ((await flex.GetAsync(user.Id)).HasToken, (await flex.GetAsync(user.Id)).IsConfigured, (await flex.GetAsync(user.Id)).Auto));
        await Assert.ThrowsAsync<DomainException>(() => flex.SaveAsync(user.Id, null, QueryId, false)); // brak tokenu
        await Assert.ThrowsAsync<DomainException>(() => flex.SaveAsync(user.Id, "ma spacje i znaki?", QueryId, false));
        await Assert.ThrowsAsync<DomainException>(() => flex.SaveAsync(user.Id, Token, "zapytanie", false));
        await Assert.ThrowsAsync<DomainException>(() => flex.DownloadAsync(user.Id)); // nic nie zapisano

        await flex.SaveAsync(user.Id, $"  {Token} ", $" {QueryId} ", auto: true);
        var state = await flex.GetAsync(user.Id);
        Assert.Equal((true, QueryId, true, true, false), (state.HasToken, state.QueryId, state.Auto, state.AutoOwnPeriod, state.Suspended));
        Assert.NotNull(state.NextAutoUtc);
        Assert.DoesNotContain(Token, System.Text.Json.JsonSerializer.Serialize(state), StringComparison.Ordinal);

        // Puste pole tokenu zostawia zapisany - zmienia się tylko reszta.
        await flex.SaveAsync(user.Id, "", "111", auto: false, autoOwnPeriod: false);
        state = await flex.GetAsync(user.Id);
        Assert.Equal((true, "111", false, false, null), (state.HasToken, state.QueryId, state.Auto, state.AutoOwnPeriod, state.NextAutoUtc));

        await flex.RemoveAsync(user.Id);
        Assert.False((await flex.GetAsync(user.Id)).HasToken);
        Assert.Equal(KeyArea.Profile, SettingKeys.AreaOf(SettingKeys.IbkrFlex)); // token tylko dla właściciela, nie dla osoby z udostępnionym portfelem
        Assert.Equal(KeyArea.Portfolio, SettingKeys.AreaOf(SettingKeys.IbkrFlexLegacy));

        // Zapis starszej wersji (kluczem portfela) przechodzi do klucza profilu przy pierwszym odczycie właściciela.
        await flex.SaveAsync(user.Id, Token, "222", auto: false, autoOwnPeriod: false);
        var stored = await host.Settings.GetUserSettingAsync(user.Id, SettingKeys.IbkrFlex);
        await host.Settings.SetUserSettingAsync(user.Id, SettingKeys.IbkrFlex, string.Empty);
        await host.Settings.SetUserSettingAsync(user.Id, SettingKeys.IbkrFlexLegacy, stored!);
        Assert.Equal((true, "222"), ((await flex.GetAsync(user.Id)).HasToken, (await flex.GetAsync(user.Id)).QueryId));
        Assert.Equal(stored, await host.Settings.GetUserSettingAsync(user.Id, SettingKeys.IbkrFlex));
        Assert.True(string.IsNullOrEmpty(await host.Settings.GetUserSettingAsync(user.Id, SettingKeys.IbkrFlexLegacy)));
    }

    [Fact]
    public async Task Report_downloaded_on_demand_is_a_file_for_the_usual_import_preview()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var flex = Flex(host);
        await flex.SaveAsync(user.Id, Token, QueryId, auto: false);
        host.IbkrFlex.Report = IbkrFlexSamples.Statement;

        var download = await flex.DownloadAsync(user.Id);

        var file = Assert.Single(download.Files);
        Assert.Empty(download.Failed);
        Assert.Equal([(Token, QueryId)], host.IbkrFlex.Calls);
        Assert.Equal([null], host.IbkrFlex.Periods); // bez dat - okres zapisany w zapytaniu
        Assert.Equal("IBKR-Flex-2025-10-15.xml", file.FileName);
        var parsed = await host.Import.ParseAsync(IbkrFlexService.ImporterKey, [file], user.Id);
        Assert.Equal("ibkr-U1234567", parsed.Accounts.Single().Key);
        Assert.Contains(parsed.Transactions, t => t.Type == TransactionType.Buy);
        var state = await flex.GetAsync(user.Id);
        Assert.Equal((false, "Pobrano raport do podglądu.", host.Time.GetUtcNow().UtcDateTime), (state.LastFailed, state.LastResult, state.LastRunUtc));
        Assert.Equal(0, await CountAsync(host, user.Id)); // samo pobranie niczego nie zapisuje

        // Odmowa usługi trafia do stanu i do użytkownika; pobieranie na żądanie nie włącza samoczynnego.
        host.IbkrFlex.Failure = new IbkrFlexException("Token Flex Web Service wygasł - utwórz nowy w Client Portal i wpisz go tutaj.", 1012, permanent: true);
        var ex = await Assert.ThrowsAsync<IbkrFlexException>(() => flex.DownloadAsync(user.Id));
        state = await flex.GetAsync(user.Id);
        Assert.Equal((true, ex.Message, true, null), (state.LastFailed, state.LastResult, state.Suspended, state.NextAutoUtc));
    }

    [Fact]
    public async Task History_of_several_years_is_downloaded_year_by_year_into_one_preview()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var user = await host.RegisterAsync("jan");
        var flex = Flex(host);
        await flex.SaveAsync(user.Id, Token, QueryId, auto: false);
        // Każdy okres wydaje raport z wpłatą w swoim pierwszym dniu.
        host.IbkrFlex.ReportFor = period => ReportOf(period!);
        var labels = new List<string>();

        // Koniec „do dziś” jest przycinany do wczoraj; rok przestępny 2024 (366 dni) idzie w dwóch raportach.
        var download = await flex.DownloadAsync(user.Id, new DateOnly(2023, 3, 1), new DateOnly(2025, 10, 15), new SynchronousProgress(labels));

        Assert.Equal(
        [
            new FlexPeriod(new DateOnly(2023, 3, 1), new DateOnly(2023, 12, 31)),
            new FlexPeriod(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 30)),
            new FlexPeriod(new DateOnly(2024, 12, 31), new DateOnly(2024, 12, 31)),
            new FlexPeriod(new DateOnly(2025, 1, 1), new DateOnly(2025, 10, 14)),
        ], host.IbkrFlex.Periods);
        Assert.Equal(["IBKR-Flex-2023-03-01_2023-12-31.xml", "IBKR-Flex-2024-01-01_2024-12-30.xml", "IBKR-Flex-2024-12-31_2024-12-31.xml", "IBKR-Flex-2025-01-01_2025-10-14.xml"],
            download.Files.Select(f => f.FileName));
        Assert.Equal(["Pobieranie okresu 01.03.2023 - 31.12.2023 (1 z 4)…", "Pobieranie okresu 01.01.2025 - 14.10.2025 (4 z 4)…"], [labels[0], labels[^1]]);
        Assert.Equal("Pobrano do podglądu raporty z 4 okresów (01.03.2023 - 14.10.2025).", (await flex.GetAsync(user.Id)).LastResult);

        // Wszystkie raporty razem w jednym podglądzie i jednym zapisie.
        var parsed = await host.Import.ParseAsync(IbkrFlexService.ImporterKey, download.Files, user.Id);
        Assert.Equal((new DateOnly(2023, 3, 1), new DateOnly(2025, 10, 14)), (parsed.PeriodFrom, parsed.PeriodTo));
        Assert.Equal([new DateTime(2023, 3, 1, 12, 0, 0), new DateTime(2024, 1, 1, 12, 0, 0), new DateTime(2024, 12, 31, 12, 0, 0), new DateTime(2025, 1, 1, 12, 0, 0)],
            parsed.Transactions.Select(t => t.Date));
    }

    [Fact]
    public async Task Period_that_the_service_cannot_deliver_is_reported_and_the_rest_goes_to_the_preview()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var flex = Flex(host);
        await flex.SaveAsync(user.Id, Token, QueryId, auto: true);
        // Rok sprzed otwarcia konta: usługa nie ma raportu; pozostałe lata są.
        host.IbkrFlex.ReportFor = period => period!.From.Year == 2022
            ? throw new IbkrFlexException("Raport nie jest teraz dostępny w IBKR - spróbuj później.", 1003)
            : ReportOf(period);

        var download = await flex.DownloadAsync(user.Id, new DateOnly(2022, 1, 1), new DateOnly(2023, 12, 31));

        Assert.Equal("IBKR-Flex-2023-01-01_2023-12-31.xml", Assert.Single(download.Files).FileName);
        Assert.Equal("01.01.2022 - 31.12.2022: Raport nie jest teraz dostępny w IBKR - spróbuj później.", Assert.Single(download.Failed));
        var state = await flex.GetAsync(user.Id);
        Assert.Equal((false, false), (state.LastFailed, state.Suspended));
        Assert.StartsWith("Nie pobrano okresu 01.01.2022 - 31.12.2022", Assert.Single(state.LastWarnings), StringComparison.Ordinal);

        // Żaden okres się nie udał - błąd z powodem pierwszego; odmowa trwała (zły token) przerywa od razu i wstrzymuje pobieranie samoczynne.
        host.IbkrFlex.ReportFor = _ => throw new IbkrFlexException("Raport nie jest teraz dostępny w IBKR - spróbuj później.", 1003);
        var none = await Assert.ThrowsAsync<DomainException>(() => flex.DownloadAsync(user.Id, new DateOnly(2021, 1, 1), new DateOnly(2022, 12, 31)));
        Assert.Contains("za żaden z okresów - 01.01.2021 - 31.12.2021", none.Message, StringComparison.Ordinal);

        host.IbkrFlex.Periods.Clear();
        host.IbkrFlex.ReportFor = _ => throw new IbkrFlexException("Token Flex Web Service wygasł - utwórz nowy w Client Portal i wpisz go tutaj.", 1012, permanent: true);
        await Assert.ThrowsAsync<IbkrFlexException>(() => flex.DownloadAsync(user.Id, new DateOnly(2021, 1, 1), new DateOnly(2023, 12, 31)));
        Assert.Single(host.IbkrFlex.Periods);
        Assert.True((await flex.GetAsync(user.Id)).Suspended);
    }

    [Fact]
    public async Task Period_given_by_the_user_is_checked_before_anything_is_requested()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var user = await host.RegisterAsync("jan");
        var flex = Flex(host);
        await flex.SaveAsync(user.Id, Token, QueryId, auto: false);
        host.IbkrFlex.ReportFor = period => ReportOf(period!);

        async Task<string> RefusedAsync(DateOnly? from, DateOnly? to) => (await Assert.ThrowsAsync<DomainException>(() => flex.DownloadAsync(user.Id, from, to))).Message;

        Assert.Contains("Podaj początek okresu", await RefusedAsync(null, new DateOnly(2025, 1, 31)), StringComparison.Ordinal);
        Assert.Contains("wcześniejszy niż dzisiaj", await RefusedAsync(new DateOnly(2025, 10, 15), null), StringComparison.Ordinal);
        Assert.Contains("późniejszy niż jego koniec", await RefusedAsync(new DateOnly(2025, 3, 1), new DateOnly(2025, 2, 1)), StringComparison.Ordinal);
        Assert.Contains("za długi na jedno pobranie", await RefusedAsync(new DateOnly(2005, 1, 1), null), StringComparison.Ordinal);
        Assert.Empty(host.IbkrFlex.Periods);

        // Sam początek: do wczoraj. Jeden dzień to też okres.
        await flex.DownloadAsync(user.Id, new DateOnly(2025, 10, 1), null);
        await flex.DownloadAsync(user.Id, new DateOnly(2025, 10, 14), new DateOnly(2025, 10, 14));
        Assert.Equal([new FlexPeriod(new DateOnly(2025, 10, 1), new DateOnly(2025, 10, 14)), new FlexPeriod(new DateOnly(2025, 10, 14), new DateOnly(2025, 10, 14))], host.IbkrFlex.Periods);
    }

    /// <summary>Postęp zapisywany od razu (Progress&lt;T&gt; oddaje go przez kontekst synchronizacji - w teście za późno).</summary>
    private sealed class SynchronousProgress(List<string> labels) : IProgress<string>
    {
        public void Report(string value) => labels.Add(value);
    }

    [Fact]
    public void Range_is_split_into_calendar_years_that_fit_one_report()
    {
        static string Show(IEnumerable<FlexPeriod> periods) => string.Join(" | ", periods.Select(p => $"{p.From:yyyy-MM-dd}..{p.To:yyyy-MM-dd}"));

        Assert.Equal("2023-01-01..2023-12-31", Show(FlexPeriod.Split(new DateOnly(2023, 1, 1), new DateOnly(2023, 12, 31))));
        Assert.Equal("2023-11-10..2023-12-31 | 2024-01-01..2024-12-30 | 2024-12-31..2024-12-31 | 2025-01-01..2025-02-03",
            Show(FlexPeriod.Split(new DateOnly(2023, 11, 10), new DateOnly(2025, 2, 3))));
        Assert.Equal("2024-03-01..2024-12-31", Show(FlexPeriod.Split(new DateOnly(2024, 3, 1), new DateOnly(2024, 12, 31)))); // część roku przestępnego mieści się w jednym
        Assert.Empty(FlexPeriod.Split(new DateOnly(2025, 2, 1), new DateOnly(2025, 1, 1)));
        Assert.All(FlexPeriod.Split(new DateOnly(2015, 6, 15), new DateOnly(2025, 6, 15)), p => Assert.InRange(p.Days, 1, FlexPeriod.MaxDays));
    }

    [Fact]
    public async Task Flex_report_and_csv_statement_of_the_same_period_do_not_duplicate_each_other()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        // Historia z raportu CSV, potem ten sam okres z pliku Flex: transakcje znane z identyfikatora, operacje gotówkowe - z treści.
        var csv = await ImportAsync(host, user.Id, "ibkr", CsvFile());
        var saved = await CountAsync(host, user.Id);
        var accountId = await AccountIdAsync(host, user.Id);
        var flex = await ImportAsync(host, user.Id, IbkrFlexService.ImporterKey, FlexFile(IbkrFlexSamples.Statement), accountId);

        Assert.True(csv.Imported > 0);
        Assert.Equal((0, null), (flex.Imported, flex.BatchId));
        Assert.Equal(saved, await CountAsync(host, user.Id));
        // Dywidenda, wpłata, wypłata, opłata i odsetki mają w obu raportach inne opisy.
        Assert.Contains(flex.Warnings, w => w.StartsWith("Pominięto 5 operacji zapisanych już wcześniej z innego raportu tego konta", StringComparison.Ordinal));
        Assert.DoesNotContain(flex.Warnings, w => w.Contains("inny podatek albo prowizję", StringComparison.Ordinal));

        // Identyfikatory z pliku Flex dopisane do operacji rozpoznanych po treści - kolejny raport Flex (np. z korektą dywidendy) rozpoznaje je
        // już po identyfikatorze, bez paczki importu.
        var second = await ImportAsync(host, user.Id, IbkrFlexService.ImporterKey, FlexFile(IbkrFlexSamples.Statement), accountId);
        Assert.Equal((0, null), (second.Imported, second.BatchId));
        Assert.DoesNotContain(second.Warnings, w => w.Contains("z innego raportu", StringComparison.Ordinal));

        // I w drugą stronę: konto prowadzone z plików Flex, potem roczny raport CSV.
        using var other = new TestHost();
        var ewa = await other.RegisterAsync("ewa");
        await ImportAsync(other, ewa.Id, IbkrFlexService.ImporterKey, FlexFile(IbkrFlexSamples.Statement));
        var again = await ImportAsync(other, ewa.Id, "ibkr", CsvFile(), await AccountIdAsync(other, ewa.Id));
        Assert.Equal(0, again.Imported);
        Assert.Contains(again.Warnings, w => w.StartsWith("Pominięto 5 operacji zapisanych już wcześniej z innego raportu tego konta", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stored_operation_covers_one_operation_of_the_file_and_only_its_own_when_it_came_from_that_file()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        // Zapisana jedna wpłata z raportu Flex; nowszy raport ma ją i drugą, taką samą co do dnia i kwoty - to nowa operacja.
        await ImportAsync(host, user.Id, IbkrFlexService.ImporterKey, FlexFile(Deposits(("CASH RECEIPTS / ELECTRONIC FUND TRANSFERS", "1000"))));
        var accountId = await AccountIdAsync(host, user.Id);
        var newer = await ImportAsync(host, user.Id, IbkrFlexService.ImporterKey,
            FlexFile(Deposits(("CASH RECEIPTS / ELECTRONIC FUND TRANSFERS", "1000"), ("CASH RECEIPTS / WIRE", "1000"))), accountId);

        Assert.Equal((1, 1), (newer.Imported, newer.SkippedDuplicates));
        Assert.DoesNotContain(newer.Warnings, w => w.Contains("z innego raportu", StringComparison.Ordinal));

        // Wpłata zapisana z raportu CSV pokrywa jedną z dwóch jednakowych wpłat z pliku Flex - druga jest nowa.
        using var other = new TestHost();
        var ewa = await other.RegisterAsync("ewa");
        await ImportAsync(other, ewa.Id, "ibkr", CsvFile("""
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2025 - March 31, 2025"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U1234567
            Account Information,Data,Base Currency,USD
            Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
            Deposits & Withdrawals,Data,USD,2025-01-10,Electronic Fund Transfer,500
            """));
        var both = await ImportAsync(other, ewa.Id, IbkrFlexService.ImporterKey,
            FlexFile(Deposits(("CASH RECEIPTS / ELECTRONIC FUND TRANSFERS", "500"), ("CASH RECEIPTS / ELECTRONIC FUND TRANSFERS", "500"))), await AccountIdAsync(other, ewa.Id));

        Assert.Equal((1, 1), (both.Imported, both.SkippedDuplicates));
        Assert.Contains(both.Warnings, w => w.StartsWith("Pominięto 1 operacji zapisanych już wcześniej z innego raportu tego konta", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Flex_report_without_withholding_tax_keeps_the_stored_dividend_and_reports_the_difference()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await ImportAsync(host, user.Id, "ibkr", CsvFile());
        var accountId = await AccountIdAsync(host, user.Id);

        // Zapytanie Flex bez typu „Withholding Tax”: dywidenda bez podatku nie zastępuje zapisanej z podatkiem ani jej nie dubluje.
        var withoutTax = IbkrFlexSamples.Report(IbkrFlexSamples.StatementOf("""
            <CashTransactions>
            <CashTransaction currency="USD" assetCategory="STK" symbol="AAPL" isin="US0378331005" listingExchange="NASDAQ" description="AAPL(US0378331005) CASH DIVIDEND USD 0.25 PER SHARE (Ordinary Dividend)" settleDate="20250214" amount="2.5" type="Dividends" levelOfDetail="DETAIL" />
            </CashTransactions>
            <SecuritiesInfo>
            <SecurityInfo assetCategory="STK" subCategory="COMMON" symbol="AAPL" description="APPLE INC" isin="US0378331005" listingExchange="NASDAQ" />
            </SecuritiesInfo>
            """));
        var result = await ImportAsync(host, user.Id, IbkrFlexService.ImporterKey, FlexFile(withoutTax), accountId);

        Assert.Equal(0, result.Imported);
        Assert.Contains(result.Warnings, w => w.Contains("zaznacz „Withholding Tax”", StringComparison.Ordinal));
        var difference = Assert.Single(result.Warnings, w => w.Contains("inny podatek albo prowizję", StringComparison.Ordinal));
        Assert.Contains("2025-02-14 Dywidenda AAPL (w pliku podatek 0 i prowizja 0, zapisane 0", difference, StringComparison.Ordinal);
        Assert.Matches("zapisane 0[.,]38 i 0\\)", difference);
        var dividend = (await StoredAsync(host, user.Id)).Single(t => t.Type == TransactionType.Dividend);
        Assert.Equal((2.5m, 0.38m), (dividend.GrossAmount, dividend.Tax));
    }

    [Fact]
    public async Task Import_rules_saved_for_the_csv_statement_apply_to_the_flex_report()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var rules = host.Get<ImportRulesService>();
        var flexImporter = host.Import.GetImporter(IbkrFlexService.ImporterKey);

        // Własna reguła zapisana przy raporcie CSV: opłaty za dane rynkowe pomijane.
        await rules.SaveAsync(user.Id, "ibkr",
        [
            new ImportRule { Pattern = "Fees: Market data", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.Skip },
            .. host.Import.GetImporter("ibkr").DefaultRules,
        ]);

        Assert.True((await rules.GetAsync(user.Id, flexImporter)).IsCustom);
        var parsed = await host.Import.ParseAsync(IbkrFlexService.ImporterKey, [FlexFile(IbkrFlexSamples.Statement)], user.Id);
        Assert.DoesNotContain(parsed.Transactions, t => t.Type == TransactionType.Fee);
        Assert.Equal("Fees: MARKET DATA FEE FOR JAN 2025", Assert.Single(parsed.Skipped).SourceLabel);
    }
}
