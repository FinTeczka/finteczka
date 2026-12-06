using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Zapychacze Yahoo w historii notowań (dzień bez danych oddany jako sesja bez obrotu z ceną z poprzedniego dnia - płaska linia na wykresie):
/// nie nadpisują dobrych notowań, dostają zamknięcie z Eulerpool, a już zapisane naprawia przegląd w zadaniu dziennym. Dziś 15.10.2025.
/// </summary>
public class HistoryFillerTests
{
    private static readonly DateOnly Mon = new(2025, 10, 6);

    private static PriceBar Bar(DateOnly date, decimal close, long volume = 1000) => new(date, close, close - 0.5m, close + 1m, close - 1m, volume);

    private static PriceBar Filler(DateOnly date, decimal close) => new(date, close, close, close, close, 0);

    private static async Task<(TestHost Host, Instrument Pzu)> SetUpAsync()
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var pzu = await host.AddInstrumentAsync("PZU.WA", 72m, "PLN", exchange: "WSE");
        await host.Get<WatchlistService>().SetAsync(user.Id, pzu.Id, true);
        await host.Get<IInstrumentRepository>().PatchAsync(new Dictionary<Guid, Action<Instrument>> { [pzu.Id] = i => i.Isin = "PLPZU0000011" });
        return (host, pzu);
    }

    private static async Task<Dictionary<DateOnly, PricePoint>> StoredAsync(TestHost host, Instrument pzu) =>
        (await host.Get<IPriceHistoryRepository>().GetAsync(pzu.Id, Mon.AddDays(-7), null)).ToDictionary(p => p.Date);

    [Fact]
    public void Filler_is_a_flat_session_without_turnover_repeating_the_previous_close()
    {
        var point = new PricePoint { Close = 70m, Open = 70m, High = 70m, Low = 70m, Volume = 0 };
        Assert.True(Application.DataService.LocalMarketDataSource.IsFiller(point, 70m));
        Assert.False(Application.DataService.LocalMarketDataSource.IsFiller(point, 69.5m)); // inna cena niż dzień wcześniej - prawdziwa sesja bez obrotu
        Assert.False(Application.DataService.LocalMarketDataSource.IsFiller(new PricePoint { Close = 70m, Open = 70m, High = 70m, Low = 70m, Volume = 15 }, 70m));
        Assert.False(Application.DataService.LocalMarketDataSource.IsFiller(new PricePoint { Close = 70m, Open = 69m, High = 71m, Low = 69m, Volume = 0 }, 70m));
    }

    [Fact]
    public async Task Fillers_from_the_primary_source_get_closes_from_the_backup_and_never_overwrite_good_prices()
    {
        var (host, pzu) = await SetUpAsync();
        using var dispose = host;
        DateOnly[] days = [new(2025, 10, 9), new(2025, 10, 10), new(2025, 10, 13), new(2025, 10, 14)]; // czwartek-wtorek, bez weekendu
        host.Quotes.History["PZU.WA"] = [Bar(days[0], 70m), Filler(days[1], 70m), Filler(days[2], 70m), Bar(days[3], 72m)];
        host.BackupData.Enabled = true;
        host.BackupData.History["PZU.WA"] = [new(days[1], 71.1m), new(days[2], 71.5m)];

        await host.Get<MarketDataService>().EnsureHistoryAsync();

        var stored = await StoredAsync(host, pzu);
        Assert.Equal([70m, 71.1m, 71.5m, 72m], days.Select(d => stored[d].Close));
        // Dzień z Eulerpool - płaska świeca na poziomie zamknięcia, wolumen nieznany; prawdziwe sesje bez zmian.
        Assert.Equal((71.1m, 71.1m, (long?)null), (stored[days[1]].Open, stored[days[1]].High, stored[days[1]].Volume));
        Assert.Equal((69.5m, 1000L), (stored[days[0]].Open!.Value, stored[days[0]].Volume!.Value));
        Assert.Single(host.BackupData.Asked);

        // Następnego dnia Yahoo znowu oddaje zapychacze za te dni - uzupełnione notowania zostają, Eulerpool nie jest pytany ponownie.
        host.Time.Advance(TimeSpan.FromDays(1));
        await host.Get<MarketDataService>().EnsureHistoryAsync();
        stored = await StoredAsync(host, pzu);
        Assert.Equal((71.1m, 71.5m), (stored[days[1]].Close, stored[days[2]].Close));
        Assert.Single(host.BackupData.Asked);
    }

    [Fact]
    public async Task Daily_review_repairs_stored_fillers_from_the_primary_source_and_the_rest_from_the_backup_once_a_week()
    {
        var (host, pzu) = await SetUpAsync();
        using var dispose = host;
        // W bazie płaska linia z trzech dni (jak PZU w październiku 2026).
        await host.Get<IPriceHistoryRepository>().UpsertAsync(new[] { Bar(Mon, 70m), Filler(Mon.AddDays(1), 70m), Filler(Mon.AddDays(2), 70m), Filler(Mon.AddDays(3), 70m), Bar(Mon.AddDays(4), 72m) }
            .Select(b => new PricePoint { InstrumentId = pzu.Id, Date = b.Date, Close = b.Close, Open = b.Open, High = b.High, Low = b.Low, Volume = b.Volume }).ToList());
        // Yahoo ma już jeden z tych dni, pozostałe dalej puste; Eulerpool zna oba.
        host.Quotes.History["PZU.WA"] = [Bar(Mon, 70m), Bar(Mon.AddDays(1), 70.4m), Filler(Mon.AddDays(2), 70.4m), Filler(Mon.AddDays(3), 70.4m), Bar(Mon.AddDays(4), 72m)];
        host.BackupData.Enabled = true;
        host.BackupData.History["PZU.WA"] = [new(Mon.AddDays(2), 71.2m), new(Mon.AddDays(3), 71.8m)];
        var market = host.Get<MarketDataService>();

        Assert.Equal(3, await market.RepairFillersAsync());

        var stored = await StoredAsync(host, pzu);
        Assert.Equal([70m, 70.4m, 71.2m, 71.8m, 72m], Enumerable.Range(0, 5).Select(d => stored[Mon.AddDays(d)].Close));
        Assert.Equal(1000, stored[Mon.AddDays(1)].Volume); // z Yahoo - pełna sesja
        Assert.Equal((71.2m, 71.2m), (stored[Mon.AddDays(2)].Open!.Value, stored[Mon.AddDays(2)].High!.Value)); // z Eulerpool - płaska świeca
        Assert.False((await host.Get<DataSourceMonitor>().GetAsync()).Sources.Single(s => s.Source == DataSource.BackupHistory).State.IsFailing);

        // Walor przeglądany najwyżej raz w tygodniu.
        var requests = host.Quotes.HistoryRequests.Count;
        Assert.Equal(0, await market.RepairFillersAsync());
        Assert.Equal(requests, host.Quotes.HistoryRequests.Count);
    }
}
