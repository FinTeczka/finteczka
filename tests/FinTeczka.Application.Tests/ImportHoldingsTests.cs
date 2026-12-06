using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Import stanu rejestrów bez historii operacji (PPE) - operacje względem stanu konta na dzień wyceny.</summary>
public class ImportHoldingsTests
{
    private const string AccountKey = "generali:PPE1";
    private const string Basic = AccountKey + ":Składka podstawowa";
    private const string Extra = AccountKey + ":Składka dodatkowa";
    private static readonly DateOnly First = new(2025, 2, 27);
    private static readonly DateOnly Second = new(2025, 6, 30);

    private sealed record Reg(string Fund, decimal Units, decimal Price, decimal Profit, string Group = Basic);

    /// <summary>Wynik parsowania jak z wydruku Generali: fundusze bez notowań z ceną z wyceny, wpłaty netto = wartość - zysk.</summary>
    private static ImportParseResult Valuation(DateOnly date, params Reg[] registers)
    {
        var parsed = new ImportParseResult { Source = "Generali TFI (stan rejestrów)", HoldingsDate = date, HoldingsContract = "generali" };
        var groups = registers.Select(r => r.Group).Distinct().ToList();
        parsed.Accounts.Add(new ImportedBrokerAccount(AccountKey, "PPE Testowa", BrokerKind.Generali, "PLN", [new ImportedCashAccount(AccountKey + ":PLN", "Środki PLN", "PLN")],
            groups.Select(g => new ImportedSecuritiesAccount(g, g[(AccountKey.Length + 1)..], AccountKey + ":PLN")).ToList())
        {
            AccountNumber = "PPE1",
            Wrapper = AccountWrapper.Ppe,
        });
        foreach (var r in registers)
        {
            parsed.Instruments.Add(new ImportedInstrument(r.Fund, $"GEN-{r.Fund}-C", $"Generali {r.Fund} kat. C", "PLN", InstrumentType.Fund, Exchange: "GENERALI TFI",
                Country: "PL", Prices: [(date, r.Price)]) { WithoutQuotes = true });
            var value = Math.Round(r.Units * r.Price, 2);
            parsed.Holdings.Add(new ImportedHolding(r.Group, r.Fund, r.Units, r.Price, value, value - r.Profit) { Register = $"R-{r.Fund}" });
        }

        return parsed;
    }

    private static async Task<(TestHost Host, Guid UserId, BrokerAccount Account)> FirstImportAsync(params Reg[] registers)
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "ppe-1.html", Parsed = Valuation(First, registers) });
        var account = Assert.Single(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(user.Id));
        return (host, user.Id, account);
    }

    private static Task<ImportCommitResult> NextAsync(TestHost host, Guid userId, BrokerAccount account, DateOnly date, params Reg[] registers) =>
        host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = userId, FileName = $"ppe-{date:yyyyMMdd}.html", Parsed = Valuation(date, registers), AccountMapping = new() { [AccountKey] = account.Id },
        });

    private static async Task<List<Transaction>> OperationsAsync(TestHost host, BrokerAccount account, DateOnly date) =>
        (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).Where(t => t.TradeDate == date).OrderBy(t => t.Date).ThenBy(t => t.CreatedAtUtc).ToList();

    private static string Plain(string text) => text.Replace(' ', ' ');

    [Fact]
    public async Task First_valuation_receives_units_with_net_payments_as_cost_on_a_pension_account()
    {
        var (host, userId, account) = await FirstImportAsync(new Reg("AKC", 10, 200, 300), new Reg("OBL", 4, 150, -20), new Reg("ZLO", 2, 100, 10, Extra));
        using var disposeHost = host;

        Assert.Equal((BrokerKind.Generali, AccountWrapper.Ppe, "PPE1", false), (account.Broker, account.Wrapper, account.AccountNumber, account.IsTaxable));
        Assert.Equal(["Składka dodatkowa", "Składka podstawowa"], account.SecuritiesAccounts.Select(s => s.Name).Order());
        var operations = await OperationsAsync(host, account, First);
        Assert.All(operations, t => Assert.Equal(TransactionType.DeliveryIn, t.Type));
        Assert.Equal([(10m, 1700m), (4m, 620m), (2m, 190m)], operations.Select(t => (t.Quantity, t.GrossAmount)));
        Assert.Equal(account.SecuritiesAccounts.Single(s => s.Name == "Składka dodatkowa").Id, operations[2].SecuritiesAccountId);

        var holdings = (await host.Portfolio.GetSnapshotAsync(userId, userId)).Holdings.ToDictionary(h => h.Instrument.Symbol);
        Assert.Equal((2000m, 1700m, 200m), (holdings["GEN-AKC-C"].ValuePln, holdings["GEN-AKC-C"].CostPln, holdings["GEN-AKC-C"].Price!.Value));
        Assert.Equal((600m, 620m), (holdings["GEN-OBL-C"].ValuePln, holdings["GEN-OBL-C"].CostPln));
        var fund = holdings["GEN-AKC-C"].Instrument;
        Assert.Equal((null, First), (fund.QuoteSymbol, DateOnly.FromDateTime(fund.LastPriceTimeUtc!.Value)));
        Assert.Equal(200m, Assert.Single(await host.Get<IPriceHistoryRepository>().GetAsync(fund.Id)).Close);
    }

    [Fact]
    public async Task Next_valuation_books_contributions_and_buys_the_new_units_at_the_average_price_of_the_period()
    {
        var (host, userId, account) = await FirstImportAsync(new Reg("AKC", 10, 200, 300), new Reg("OBL", 4, 150, -20));
        using var disposeHost = host;

        // AKC: 12 j.u. po 210 = 2520, zysk 420 → wpłaty 2100 (+400 za 2 j.u.); OBL: 5 j.u. po 152 = 760, strata 30 → wpłaty 790 (+170 za 1 j.u.).
        var result = await NextAsync(host, userId, account, Second, new Reg("AKC", 12, 210, 420), new Reg("OBL", 5, 152, -30));

        var operations = await OperationsAsync(host, account, Second);
        Assert.Equal([(TransactionType.Deposit, 0m, 570m), (TransactionType.Buy, 2m, 400m), (TransactionType.Buy, 1m, 170m)],
            operations.Select(t => (t.Type, t.Quantity, t.GrossAmount)));
        Assert.Contains(result.Summary, s => Plain(s).Contains("składki 570,00 zł", StringComparison.Ordinal) && s.Contains("27.02.2025", StringComparison.Ordinal));
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        var holdings = snapshot.Holdings.ToDictionary(h => h.Instrument.Symbol);
        Assert.Equal((12m, 2520m, 2100m), (holdings["GEN-AKC-C"].Quantity, holdings["GEN-AKC-C"].ValuePln, holdings["GEN-AKC-C"].CostPln));
        Assert.Equal((5m, 760m, 790m), (holdings["GEN-OBL-C"].Quantity, holdings["GEN-OBL-C"].ValuePln, holdings["GEN-OBL-C"].CostPln));
        Assert.Equal(0m, snapshot.Accounts.Single().CashPln);

        // Ten sam plik jeszcze raz - nic do dopisania.
        var again = await NextAsync(host, userId, account, Second, new Reg("AKC", 12, 210, 420), new Reg("OBL", 5, 152, -30));
        Assert.Equal(0, again.Imported);
        Assert.Contains(again.Summary, s => s.Contains("bez zmian", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Switch_between_funds_sells_at_the_valuation_price_without_a_fake_withdrawal()
    {
        var (host, userId, account) = await FirstImportAsync(new Reg("AKC", 10, 200, 300), new Reg("OBL", 4, 150, -20));
        using var disposeHost = host;

        // 4 j.u. AKC zamienione na ZLO: umorzenie po 220 = 880, nowy rejestr ma wpłaty 860 (wartość z dnia zamiany) - różnica kursu w koszcie ZLO.
        await NextAsync(host, userId, account, Second, new Reg("AKC", 6, 220, 300), new Reg("OBL", 4, 150, -20), new Reg("ZLO", 4, 230, 60));

        var operations = await OperationsAsync(host, account, Second);
        Assert.Equal([(TransactionType.Sell, "AKC", 4m, 880m), (TransactionType.Buy, "ZLO", 4m, 880m)],
            operations.Select(t => (t.Type, t.Note!.Contains("R-AKC", StringComparison.Ordinal) ? "AKC" : "ZLO", t.Quantity, t.GrossAmount)));
        Assert.Equal(0m, (await host.Portfolio.GetSnapshotAsync(userId, userId)).Accounts.Single().CashPln);
    }

    [Fact]
    public async Task Redemption_far_above_new_purchases_stays_a_withdrawal()
    {
        var (host, userId, account) = await FirstImportAsync(new Reg("AKC", 10, 200, 300), new Reg("OBL", 4, 150, -20));
        using var disposeHost = host;

        // Umorzenie 5 j.u. AKC po 200 = 1000, a nabycie OBL tylko za 300 - to nie różnica kursu przy zamianie, tylko wypłata 700.
        await NextAsync(host, userId, account, Second, new Reg("AKC", 5, 200, 150), new Reg("OBL", 6, 150, -20));

        var operations = await OperationsAsync(host, account, Second);
        Assert.Equal([(TransactionType.Sell, 1000m), (TransactionType.Withdrawal, 700m), (TransactionType.Buy, 300m)], operations.Select(t => (t.Type, t.GrossAmount)));
    }

    [Fact]
    public async Task Fund_missing_from_the_valuation_is_redeemed_at_its_last_price_as_a_withdrawal()
    {
        var (host, userId, account) = await FirstImportAsync(new Reg("AKC", 10, 200, 300), new Reg("OBL", 4, 150, -20));
        using var disposeHost = host;

        var result = await NextAsync(host, userId, account, Second, new Reg("AKC", 10, 205, 350));

        var operations = await OperationsAsync(host, account, Second);
        Assert.Equal([(TransactionType.Sell, 4m, 600m), (TransactionType.Withdrawal, 0m, 600m)], operations.Select(t => (t.Type, t.Quantity, t.GrossAmount)));
        Assert.Contains("nie ma w wycenie", operations[0].Note, StringComparison.Ordinal);
        Assert.Contains(result.Summary, s => Plain(s).Contains("wypłata 600,00 zł", StringComparison.Ordinal));
        Assert.Equal(2050m, (await host.Portfolio.GetSnapshotAsync(userId, userId)).Holdings.Single().ValuePln);
    }

    [Fact]
    public async Task Older_valuation_cannot_be_undone_from_under_a_newer_one()
    {
        var (host, userId, account) = await FirstImportAsync(new Reg("AKC", 10, 200, 300));
        using var disposeHost = host;
        var second = await NextAsync(host, userId, account, Second, new Reg("AKC", 12, 210, 420));
        var first = (await host.Import.GetBatchesAsync(userId)).Single(b => b.Id != second.BatchId);

        // Druga wycena to zmiany od pierwszej (+2 j.u.) - bez pierwszej konto miałoby 2 j.u. zamiast 12. Po wycofaniu drugiej - można.
        var error = await Assert.ThrowsAsync<DomainException>(() => host.Import.UndoAsync(userId, first.Id));
        Assert.Contains("ppe-20250630.html", error.Message, StringComparison.Ordinal);
        Assert.Equal(12m, Assert.Single((await host.Portfolio.GetSnapshotAsync(userId, userId)).Holdings).Quantity);
        await host.Import.UndoAsync(userId, second.BatchId!.Value);
        await host.Import.UndoAsync(userId, first.Id);
        Assert.Empty(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
    }

    [Fact]
    public async Task Older_valuation_than_the_account_history_is_rejected()
    {
        var host = new TestHost();
        using var disposeHost = host;
        var user = await host.RegisterAsync("jan");
        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = user.Id, FileName = "ppe-2.html", Parsed = Valuation(Second, new Reg("AKC", 12, 210, 420)) });
        var account = Assert.Single(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(user.Id));

        var error = await Assert.ThrowsAsync<DomainException>(() => NextAsync(host, user.Id, account, First, new Reg("AKC", 10, 200, 300)));
        Assert.Contains("od najstarszej", error.Message, StringComparison.Ordinal);
        // Odrzucona przed zmianą funduszu - bez punktu ceny ze starszej wyceny.
        var fund = Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings).Instrument;
        Assert.Equal([Second], (await host.Get<IPriceHistoryRepository>().GetAsync(fund.Id)).Select(p => p.Date));
    }
}
