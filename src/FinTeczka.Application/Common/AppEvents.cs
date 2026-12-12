namespace FinTeczka.Application.Common;

/// <summary>
/// Zdarzenia aplikacji (singleton) - komponenty Blazor subskrybują je, aby odświeżać widoki
/// po pobraniu notowań lub zmianie danych. Licznik wersji służy też jako klucz pamięci podręcznej.
/// </summary>
public sealed class AppEvents
{
    private long _dataVersion;
    private long _marketVersion;
    private long _catalogVersion;
    private long _expensesVersion;
    private long _netWorthVersion;

    public event Action? MarketDataUpdated;
    public event Action<Guid>? PortfolioChanged;
    /// <summary>Zmiana wydatków właściciela (import wyciągu, rodzaj operacji, podpowiedzi) - np. znacznik „Do sprawdzenia” w menu.</summary>
    public event Action<Guid>? ExpensesChanged;
    public event Action? SettingsChanged;

    public long DataVersion => Interlocked.Read(ref _dataVersion);
    public long MarketVersion => Interlocked.Read(ref _marketVersion);
    /// <summary>Wersja operacji i kont bankowych (wydatki, przelewy, salda) - unieważnia pamięć podręczną majątku netto.</summary>
    public long ExpensesVersion => Interlocked.Read(ref _expensesVersion);
    /// <summary>Wersja składników majątku poza portfelem (nieruchomości, ruchomości, kredyty, wpisane stany kont bankowych).</summary>
    public long NetWorthVersion => Interlocked.Read(ref _netWorthVersion);

    /// <summary>
    /// Wersja danych rynkowych poza samymi kursami: walory (nazwa, sektor, kraj, ISIN), serie obligacji, stawki z umów. Rośnie przy każdym
    /// <see cref="RaiseMarketDataUpdated"/>, które nie jest zwykłym odświeżeniem kursów - dla pamięci danych, które od kursów nie zależą
    /// (np. rekordy operacji w tabeli przestawnej).
    /// </summary>
    public long CatalogVersion => Interlocked.Read(ref _catalogVersion);
    public DateTime? LastMarketUpdateUtc { get; private set; }

    /// <param name="quotesOnly">
    /// Samo odświeżenie kursów (zadanie co kilkanaście minut) - bez zmiany <see cref="CatalogVersion"/>. Domyślnie zdarzenie uznaje się
    /// za możliwą zmianę danych walorów, żeby nowe miejsce wywołania nie zostawiało starych danych w pamięci.
    /// </param>
    public void RaiseMarketDataUpdated(bool quotesOnly = false)
    {
        if (!quotesOnly)
        {
            Interlocked.Increment(ref _catalogVersion);
        }

        Interlocked.Increment(ref _marketVersion);
        LastMarketUpdateUtc = DateTime.UtcNow;
        MarketDataUpdated?.Invoke();
    }

    public void RaisePortfolioChanged(Guid ownerUserId)
    {
        Interlocked.Increment(ref _dataVersion);
        PortfolioChanged?.Invoke(ownerUserId);
    }

    public void RaiseExpensesChanged(Guid ownerUserId)
    {
        Interlocked.Increment(ref _expensesVersion);
        ExpensesChanged?.Invoke(ownerUserId);
    }

    /// <summary>Zmiana składników majątku poza portfelem (nieruchomości, ruchomości, kredyty, wpisane stany kont) - unieważnia skrót majątku na Pulpicie.</summary>
    public void RaiseNetWorthChanged(Guid ownerUserId) => Interlocked.Increment(ref _netWorthVersion);

    public void RaiseSettingsChanged() => SettingsChanged?.Invoke();
}
