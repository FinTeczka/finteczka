using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Transactions;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Application.Tests;

public class FxServiceTests
{
    private static DateOnly D(int year, int month, int day) => new(year, month, day);

    private static async Task<List<DateOnly>> StoredDatesAsync(TestHost host, DateOnly from, DateOnly to) =>
        (await host.Get<IFxRateRepository>().GetAsync(["USD"], from, to)).Select(r => r.Date).Order().ToList();

    /// <summary>
    /// Kursy USD zapisane do czwartku 9.10, potem aplikacja wyłączona (piątek - wtorek); po starcie 15.10 zadanie dzienne
    /// zapisuje najpierw bieżącą tabelę NBP, więc ostatnia zapisana data przeskakuje lukę.
    /// </summary>
    private static async Task DowntimeAsync(TestHost host)
    {
        await host.Get<IFxRateRepository>().UpsertAsync(await host.Nbp.GetRatesAsync("USD", D(2025, 8, 1), D(2025, 10, 9)));
        await host.Get<FxService>().RefreshCurrentTableAsync();
    }

    [Fact]
    public async Task Gap_inside_stored_range_is_downloaded()
    {
        using var host = new TestHost();
        await DowntimeAsync(host);

        await host.Get<FxService>().EnsureRatesAsync(["USD"], TestHost.Today.AddYears(-1), TestHost.Today);

        Assert.Equal([D(2025, 10, 9), D(2025, 10, 10), D(2025, 10, 13), D(2025, 10, 14), D(2025, 10, 15)],
            await StoredDatesAsync(host, D(2025, 10, 9), TestHost.Today));
    }

    [Fact]
    public async Task Failed_chunk_is_downloaded_on_next_call()
    {
        using var host = new TestHost();
        host.Nbp.FailingCalls.Add(2); // środkowa z trzech porcji po 360 dni
        var fx = host.Get<FxService>();
        await fx.EnsureRatesAsync(["USD"], D(2023, 6, 1), TestHost.Today);
        var calls = host.Nbp.Calls;

        await fx.EnsureRatesAsync(["USD"], D(2023, 6, 1), TestHost.Today);
        Assert.Equal(calls, host.Nbp.Calls); // zaraz po błędzie - bez ponawiania przy każdym wyliczeniu

        host.Time.Advance(FxDownloadState.FailureBackoff + TimeSpan.FromSeconds(1));
        await fx.EnsureRatesAsync(["USD"], D(2023, 6, 1), TestHost.Today);

        var expected = (await host.Nbp.GetRatesAsync("USD", D(2023, 6, 1), TestHost.Today)).Select(r => r.Date).ToList();
        Assert.Equal(expected, await StoredDatesAsync(host, D(2023, 6, 1), TestHost.Today));
    }

    [Fact]
    public async Task Todays_table_before_publication_is_requested_at_most_every_half_hour()
    {
        using var host = new TestHost();
        host.Nbp.Unpublished.Add(TestHost.Today); // środa przed 12:15
        var fx = host.Get<FxService>();
        await fx.EnsureRatesAsync(["USD"], TestHost.Today.AddDays(-30), TestHost.Today);
        var calls = host.Nbp.Calls;

        await fx.EnsureRatesAsync(["USD"], TestHost.Today.AddDays(-30), TestHost.Today);
        Assert.Equal(calls, host.Nbp.Calls);

        host.Time.Advance(FxDownloadState.TodayRecheck + TimeSpan.FromSeconds(1));
        host.Nbp.Unpublished.Remove(TestHost.Today); // tabela już opublikowana
        await fx.EnsureRatesAsync(["USD"], TestHost.Today.AddDays(-30), TestHost.Today);
        Assert.Equal(calls + 1, host.Nbp.Calls);
        Assert.Contains(TestHost.Today, await StoredDatesAsync(host, TestHost.Today, TestHost.Today));
    }

    [Fact]
    public async Task Weekend_without_nbp_table_is_not_requested_again()
    {
        using var host = new TestHost(new DateTimeOffset(2025, 10, 18, 10, 0, 0, TimeSpan.Zero)); // sobota
        var fx = host.Get<FxService>();
        await fx.EnsureRatesAsync(["USD"], D(2025, 9, 1), D(2025, 10, 18));
        var calls = host.Nbp.Calls;

        await fx.EnsureRatesAsync(["USD"], D(2025, 9, 1), D(2025, 10, 18));

        Assert.Equal(calls, host.Nbp.Calls);
    }

    [Fact]
    public async Task Working_day_without_table_in_nbp_archive_is_not_requested()
    {
        using var host = new TestHost();
        host.Nbp.Unpublished.Add(D(2005, 4, 8)); // pogrzeb Jana Pawła II
        await host.Get<IFxRateRepository>().UpsertAsync(await host.Nbp.GetRatesAsync("USD", D(2005, 3, 1), D(2005, 5, 31)));
        var calls = host.Nbp.Calls;

        await host.Get<FxService>().EnsureRatesAsync(["USD"], D(2005, 4, 1), D(2005, 4, 30));

        Assert.Equal(calls, host.Nbp.Calls);
    }

    [Fact]
    public async Task Nbp_table_published_on_public_holiday_is_downloaded_when_missing()
    {
        using var host = new TestHost();
        host.Nbp.Unpublished.Add(D(2018, 11, 12));
        await host.Get<IFxRateRepository>().UpsertAsync(await host.Nbp.GetRatesAsync("USD", D(2018, 10, 1), D(2018, 11, 30)));
        host.Nbp.Unpublished.Clear(); // tabela 219/A/NBP/2018 jest w archiwum NBP, choć 12.11.2018 był dniem wolnym

        await host.Get<FxService>().EnsureRatesAsync(["USD"], D(2018, 11, 1), D(2018, 11, 30));

        Assert.Contains(D(2018, 11, 12), await StoredDatesAsync(host, D(2018, 11, 1), D(2018, 11, 30)));
    }

    [Fact]
    public async Task Working_day_without_nbp_table_is_checked_once_for_all_circuits()
    {
        using var host = new TestHost();
        host.Nbp.Unpublished.Add(D(2025, 10, 10));
        await host.Get<FxService>().EnsureRatesAsync(["USD"], D(2025, 9, 1), TestHost.Today);
        var calls = host.Nbp.Calls;

        using var scope = host.CreateScope();
        await scope.ServiceProvider.GetRequiredService<FxService>().EnsureRatesAsync(["USD"], D(2025, 9, 1), TestHost.Today);

        Assert.Equal(calls, host.Nbp.Calls);
        Assert.DoesNotContain(D(2025, 10, 10), await StoredDatesAsync(host, D(2025, 9, 1), TestHost.Today));
    }

    [Fact]
    public async Task Fx_table_cache_invalidates_immediately_after_rate_upsert()
    {
        using var host = new TestHost();
        var fx = host.Get<FxService>();
        var repo = host.Get<IFxRateRepository>();
        var date = D(2025, 9, 15);
        await repo.UpsertAsync([new Domain.Market.FxRate { Currency = "USD", Date = date, Rate = 4.00m }]);

        var before = await fx.GetTableAsync(["USD"], date, date, ensure: false);
        Assert.Equal(4.00m, before.GetRateOnOrBefore("USD", date)!.Value.Rate);

        // Korekta / dopisanie kursu w repozytorium natychmiast odświeża zapamiętaną tablicę.
        await repo.UpsertAsync([new Domain.Market.FxRate { Currency = "USD", Date = date, Rate = 4.12m }]);
        var after = await fx.GetTableAsync(["USD"], date, date, ensure: false);
        Assert.Equal(4.12m, after.GetRateOnOrBefore("USD", date)!.Value.Rate);
    }

    [Fact]
    public async Task Disjoint_ensured_ranges_do_not_skip_unchecked_gap_between_them()
    {
        using var host = new TestHost();
        var fx = host.Get<FxService>();

        // Dwa rozłączne zakresy: styczeń 2024 i wrzesień 2025 - środek (czerwiec 2024) nie może zostać uznany za sprawdzony.
        await fx.EnsureRatesAsync(["USD"], D(2024, 1, 15), D(2024, 1, 31));
        await fx.EnsureRatesAsync(["USD"], D(2025, 9, 15), D(2025, 9, 30));

        await fx.EnsureRatesAsync(["USD"], D(2024, 6, 10), D(2024, 6, 14));
        Assert.Contains(D(2024, 6, 12), await StoredDatesAsync(host, D(2024, 6, 10), D(2024, 6, 14)));
    }
}
