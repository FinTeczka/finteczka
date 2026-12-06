using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;

namespace FinTeczka.Application.Services;

/// <summary>
/// Notowania z ciągu dnia pamiętane krótko i wspólnie dla wszystkich (wykres „1D” odświeża się co minutę, a kilka otwartych kart
/// tego samego waloru nie pyta dostawcy osobno). Nie trafiają do bazy - historia ma ceny dzienne.
/// </summary>
public sealed class IntradayQuoteCache
{
    /// <summary>Jak długo odpowiedź dostawcy (także „brak notowań”) jest aktualna.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<(string Symbol, IntradayRange Range), (DateTime AtUtc, IntradaySeries? Series)> _entries = new();

    public bool TryGet(string symbol, IntradayRange range, DateTime nowUtc, out IntradaySeries? series)
    {
        if (_entries.TryGetValue((symbol.ToUpperInvariant(), range), out var entry) && nowUtc - entry.AtUtc < Lifetime)
        {
            series = entry.Series;
            return true;
        }

        series = null;
        return false;
    }

    public void Set(string symbol, IntradayRange range, DateTime nowUtc, IntradaySeries? series) => _entries[(symbol.ToUpperInvariant(), range)] = (nowUtc, series);
}
