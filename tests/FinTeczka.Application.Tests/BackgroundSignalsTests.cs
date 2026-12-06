using FinTeczka.Application.Common;

namespace FinTeczka.Application.Tests;

public class BackgroundSignalsTests
{
    [Fact]
    public async Task Refresh_requested_during_a_cycle_wakes_the_next_wait_immediately()
    {
        var signals = new BackgroundSignals();

        signals.RequestQuoteRefresh(); // w trakcie cyklu workera - nikt jeszcze nie czeka

        var wait = signals.WaitForQuoteRefreshAsync(TimeSpan.FromMinutes(15), default);
        Assert.True(wait.IsCompleted); // nie przesypia pełnego interwału
        await wait;

        // Żądanie zużyte - kolejne oczekiwanie czeka na nowe.
        var next = signals.WaitForQuoteRefreshAsync(TimeSpan.FromMinutes(15), default);
        Assert.False(next.IsCompleted);
        signals.RequestQuoteRefresh();
        await next.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Daily_refresh_forced_during_a_run_does_not_wait_for_the_next_interval()
    {
        var signals = new BackgroundSignals();

        signals.RequestDailyRefresh();

        Assert.True(signals.WaitForDailyRefreshAsync(TimeSpan.FromMinutes(30), default).IsCompleted);
        Assert.True(signals.ConsumeForcedDailyRefresh());
        Assert.False(signals.WaitForDailyRefreshAsync(TimeSpan.FromMinutes(30), default).IsCompleted);
    }
}
