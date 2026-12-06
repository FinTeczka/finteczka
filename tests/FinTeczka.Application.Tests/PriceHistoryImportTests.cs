using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class PriceHistoryImportTests
{
    [Fact]
    public void Parses_stooq_csv_with_polish_headers_and_skips_broken_rows()
    {
        const string csv = "Data,Otwarcie,Najwyzszy,Najnizszy,Zamkniecie,Wolumen\r\n"
                           + "2025-10-14,2510.5,2530,2500.25,2525.75,1200300\r\n"
                           + "2025-10-13,2490,2512,2488,2505.1,1100000\r\n"
                           + "zepsuty,wiersz\r\n"
                           + "2025-10-15,2526,2540,2520,2531.4,\r\n";

        var bars = PriceHistoryCsv.Parse(csv);

        Assert.Equal([new DateOnly(2025, 10, 13), new DateOnly(2025, 10, 14), new DateOnly(2025, 10, 15)], bars.Select(b => b.Date));
        Assert.Equal(2525.75m, bars[1].Close);
        Assert.Equal(2500.25m, bars[1].Low);
        Assert.Equal(1_200_300L, bars[1].Volume);
        Assert.Null(bars[2].Volume);
    }

    [Fact]
    public void Parses_semicolon_csv_with_decimal_commas_and_english_headers()
    {
        var bars = PriceHistoryCsv.Parse("Date;Open;High;Low;Close;Volume\n2025-10-14;10,5;11;10;10,75;100\n");

        Assert.Equal(10.75m, Assert.Single(bars).Close);
        Assert.Equal(10.5m, bars[0].Open);
    }

    [Fact]
    public void Rejects_a_file_without_date_and_close_columns() =>
        Assert.Throws<DomainException>(() => PriceHistoryCsv.Parse("Symbol,Cena\nWIG20,2500\n"));

    [Fact]
    public async Task Admin_imports_history_into_the_shared_price_table_and_mismatched_files_are_refused()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy użytkownik jest administratorem
        var user = await host.RegisterAsync("jan");
        var wig20 = await host.AddInstrumentAsync("WIG20.WA", 2531.4m, "PLN", "INDEX", "WSE");
        const string csv = "Data,Otwarcie,Najwyzszy,Najnizszy,Zamkniecie,Wolumen\n"
                           + "1994-04-18,1000,1000,1000,1000,0\n"
                           + "2025-10-14,2510.5,2530,2500.25,2525.75,1200300\n"
                           + "2025-10-15,2526,2540,2520,2531.4,1000000\n";

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.ImportHistoryAsync(user.Id, wig20.Id, csv));
        var result = await host.Instruments.ImportHistoryAsync(admin.Id, wig20.Id, csv);
        var wrongFile = csv.Replace("2531.4,1000000", "158712.34,1000000", StringComparison.Ordinal); // plik WIG zamiast WIG20

        Assert.Equal(new HistoryImportResult(3, new DateOnly(1994, 4, 18), new DateOnly(2025, 10, 15)), result);
        var history = await host.Get<IPriceHistoryRepository>().GetAsync(wig20.Id, null, null);
        Assert.Equal([1000m, 2525.75m, 2531.4m], history.Select(p => p.Close));
        Assert.Equal(new DateOnly(1994, 4, 18), (await host.Instruments.GetAsync(wig20.Id))!.HistoryLoadedFrom);
        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.ImportHistoryAsync(admin.Id, wig20.Id, wrongFile));
        Assert.Contains("nie pasuje do WIG20", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Old_file_of_another_index_is_refused_by_comparing_it_with_the_stored_history()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var wig20 = await host.AddInstrumentAsync("WIG20.WA", 2531.4m, "PLN", "INDEX", "WSE");
        var repo = host.Get<IPriceHistoryRepository>();
        await repo.UpsertAsync([
            new PricePoint { InstrumentId = wig20.Id, Date = new DateOnly(2025, 9, 1), Close = 2400m },
            new PricePoint { InstrumentId = wig20.Id, Date = new DateOnly(2025, 9, 2), Close = 2410m },
        ]);
        // Plik WIG sprzed kilku tygodni: ostatnia data ponad 14 dni od bieżącego kursu, ale te same dni są w historii.
        const string wig = "Data,Zamkniecie\n2025-08-29,99000\n2025-09-01,99500\n2025-09-02,100100\n";
        // Plik bez dni wspólnych, kilka dni przed zapisaną historią.
        const string wigBefore = "Data,Zamkniecie\n2025-08-27,98000\n2025-08-28,98500\n";

        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.ImportHistoryAsync(admin.Id, wig20.Id, wig));
        var refusedBefore = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.ImportHistoryAsync(admin.Id, wig20.Id, wigBefore));
        var result = await host.Instruments.ImportHistoryAsync(admin.Id, wig20.Id, "Data,Zamkniecie\n2025-08-29,2390\n2025-09-01,2401\n");

        Assert.Contains("nie pasuje do WIG20", refused.Message, StringComparison.Ordinal);
        Assert.Contains("zapisane notowanie", refusedBefore.Message, StringComparison.Ordinal);
        Assert.Equal(2, result.Count);
        Assert.Equal([2390m, 2401m, 2410m], (await repo.GetAsync(wig20.Id)).Select(p => p.Close));
    }

    /// <summary>Walor ręczny bez notowań (np. fundusz albo spółka spoza Yahoo) z zakupem i sprzedażą.</summary>
    private static async Task<(TestHost Host, Guid AdminId, Instrument Fund)> ManualWithTradesAsync(bool withTrades = true)
    {
        var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var fund = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "FUND1", Name = "Fundusz", Currency = "PLN", Type = InstrumentType.Fund });
        if (withTrades)
        {
            var account = await host.CreateAccountAsync(admin.Id);
            await host.DepositAsync(admin.Id, account, 10_000m, new DateTime(2025, 3, 1));
            await host.TradeAsync(admin.Id, account, fund, TransactionType.Buy, 10, 100m, new DateTime(2025, 3, 3, 10, 0, 0));
            await host.TradeAsync(admin.Id, account, fund, TransactionType.Sell, 5, 120m, new DateTime(2025, 6, 2, 10, 0, 0));
        }

        return (host, admin.Id, fund);
    }

    [Fact]
    public async Task Without_stored_history_the_file_is_checked_against_trade_prices()
    {
        var (host, adminId, fund) = await ManualWithTradesAsync();
        using var disposeHost = host;
        const string csv = "Data,Zamkniecie\n2025-03-03,101\n2025-04-01,110\n2025-06-02,118\n";

        var check = await host.Instruments.CheckHistoryAsync(adminId, fund.Id, csv);

        Assert.False(check.NeedsConfirmation);
        Assert.Contains("cenami 2 transakcji", check.Message, StringComparison.Ordinal);
        Assert.Equal((3, 101m, 118m), (check.Count, check.FirstClose, check.LastClose));
        Assert.Equal(3, (await host.Instruments.ImportHistoryAsync(adminId, fund.Id, csv)).Count); // bez potwierdzenia
    }

    [Fact]
    public async Task File_that_does_not_match_trade_prices_needs_explicit_confirmation()
    {
        var (host, adminId, fund) = await ManualWithTradesAsync();
        using var disposeHost = host;
        const string other = "Data,Zamkniecie\n2025-03-03,2510\n2025-06-02,2530\n"; // plik innego waloru

        var check = await host.Instruments.CheckHistoryAsync(adminId, fund.Id, other);
        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.ImportHistoryAsync(adminId, fund.Id, other));

        Assert.True(check.NeedsConfirmation);
        Assert.Contains("różnią się od cen 2 transakcji", check.Message, StringComparison.Ordinal);
        Assert.Contains("Potwierdź, że plik dotyczy FUND1", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await host.Get<IPriceHistoryRepository>().GetAsync(fund.Id));

        Assert.Equal(2, (await host.Instruments.ImportHistoryAsync(adminId, fund.Id, other, confirmed: true)).Count);
    }

    [Fact]
    public async Task File_without_any_reference_point_needs_explicit_confirmation()
    {
        var (host, adminId, fund) = await ManualWithTradesAsync(withTrades: false);
        using var disposeHost = host;
        const string csv = "Data,Zamkniecie\n2025-03-03,101\n2025-03-04,102\n";

        var check = await host.Instruments.CheckHistoryAsync(adminId, fund.Id, csv);

        Assert.True(check.NeedsConfirmation);
        Assert.StartsWith("Brak punktu odniesienia", check.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<DomainException>(() => host.Instruments.ImportHistoryAsync(adminId, fund.Id, csv));
        Assert.Equal(2, (await host.Instruments.ImportHistoryAsync(adminId, fund.Id, csv, confirmed: true)).Count);
    }

    [Fact]
    public async Task Trades_before_a_split_are_not_compared_with_adjusted_closes()
    {
        var (host, adminId, fund) = await ManualWithTradesAsync(withTrades: false);
        using var disposeHost = host;
        var account = await host.CreateAccountAsync(adminId);
        await host.DepositAsync(adminId, account, 10_000m, new DateTime(2025, 3, 1));
        await host.TradeAsync(adminId, account, fund, TransactionType.Buy, 10, 1000m, new DateTime(2025, 3, 3, 10, 0, 0));
        await host.Transactions.CreateAsync(adminId, new TransactionInput
        {
            Type = TransactionType.Split,
            BrokerAccountId = account.Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = fund.Id,
            SplitRatio = 10m,
            Date = new DateTime(2025, 3, 10),
        });
        // Zamknięcia skorygowane o split 1:10 - cena zakupu sprzed splitu (1000) nie jest punktem odniesienia.
        const string adjusted = "Data,Zamkniecie\n2025-03-03,100\n2025-03-04,101\n";

        var check = await host.Instruments.CheckHistoryAsync(adminId, fund.Id, adjusted);

        Assert.True(check.NeedsConfirmation);
        Assert.StartsWith("Brak punktu odniesienia", check.Message, StringComparison.Ordinal);
    }
}
