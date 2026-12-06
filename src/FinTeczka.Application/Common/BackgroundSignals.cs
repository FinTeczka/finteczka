namespace FinTeczka.Application.Common;

/// <summary>Sygnały dla usług działających w tle (np. "odśwież notowania teraz" z interfejsu).</summary>
public sealed class BackgroundSignals
{
    private TaskCompletionSource _quoteRefresh = NewSource();
    private TaskCompletionSource _dailyRefresh = NewSource();

    public bool IsQuoteRefreshRunning { get; set; }

    /// <summary>
    /// Jedno odświeżanie notowań naraz (usługa w tle i przycisk w interfejsie). W pojedynczej usłudze, nie statycznie - testy z własnymi
    /// kontenerami nie blokują się nawzajem („Odświeżanie już trwa” w innym teście).
    /// </summary>
    internal SemaphoreSlim QuoteRefreshGate { get; } = new(1, 1);
    public bool IsDailyRefreshRunning { get; set; }
    public string? LastDailyStatus { get; set; }

    private int _pendingQuote;

    /// <summary>
    /// Budzi odświeżanie notowań. Żądanie zgłoszone w trakcie cyklu (nikt jeszcze nie czeka) zostaje zapamiętane - kolejne oczekiwanie
    /// kończy się od razu, zamiast przespać pełny interwał (np. import nowych walorów bez kursu przez 15 min).
    /// </summary>
    public void RequestQuoteRefresh()
    {
        Interlocked.Exchange(ref _pendingQuote, 1);
        Interlocked.Exchange(ref _quoteRefresh, NewSource()).TrySetResult();
    }

    private int _forceQuote;

    /// <summary>
    /// Ręczne „odśwież notowania teraz” z interfejsu - wykonywane także przy wyłączonym odświeżaniu automatycznym
    /// (administrator mógł je wyłączyć, żeby odświeżać tylko na żądanie).
    /// </summary>
    public void RequestManualQuoteRefresh()
    {
        Interlocked.Exchange(ref _forceQuote, 1);
        RequestQuoteRefresh();
    }

    public bool ConsumeManualQuoteRefresh() => Interlocked.Exchange(ref _forceQuote, 0) == 1;

    private int _forceDaily;

    /// <summary>Budzi zadania dzienne i wymusza ich wykonanie (niezależnie od pory ostatniego przebiegu).</summary>
    public void RequestDailyRefresh()
    {
        Interlocked.Exchange(ref _forceDaily, 1);
        Interlocked.Exchange(ref _dailyRefresh, NewSource()).TrySetResult();
    }

    public bool ConsumeForcedDailyRefresh() => Interlocked.Exchange(ref _forceDaily, 0) == 1;

    public async Task WaitForQuoteRefreshAsync(TimeSpan timeout, CancellationToken ct)
    {
        // Najpierw bieżące źródło, potem flaga: żądanie po odczycie źródła kończy właśnie je, a wcześniejsze zostawiło flagę.
        var signal = Volatile.Read(ref _quoteRefresh).Task;
        if (Interlocked.Exchange(ref _pendingQuote, 0) == 1)
        {
            return;
        }

        await Wait(signal, timeout, ct);
        Interlocked.Exchange(ref _pendingQuote, 0);
    }

    public Task WaitForDailyRefreshAsync(TimeSpan timeout, CancellationToken ct)
    {
        var signal = Volatile.Read(ref _dailyRefresh).Task;
        return Volatile.Read(ref _forceDaily) == 1 ? Task.CompletedTask : Wait(signal, timeout, ct); // wymuszone w trakcie przebiegu
    }

    private static async Task Wait(Task signal, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await signal.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
        }
    }

    private static TaskCompletionSource NewSource() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
