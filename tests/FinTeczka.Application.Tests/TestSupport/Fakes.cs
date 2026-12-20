using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Valuation;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Tests.TestSupport;

/// <summary>Awarie sieci zgłaszane przez dostawców zewnętrznych.</summary>
public static class NetworkFailures
{
    /// <summary>Tak HttpClient zgłasza przekroczenie Timeout: TaskCanceledException, choć nikt nie anulował tokenu.</summary>
    public static TaskCanceledException HttpTimeout() =>
        new("The request was canceled due to the configured HttpClient.Timeout of 20 seconds elapsing.", new TimeoutException("The operation was canceled."));
}

/// <summary>Notowania ustawiane przez test (bez sieci).</summary>
public sealed class FakeQuoteProvider : IQuoteProvider
{
    private readonly ConcurrentDictionary<string, QuoteResult> _quotes = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "Fake";

    public void Set(string symbol, decimal price, string currency, string type = "EQUITY", string? exchange = "NMS", string? name = null,
        decimal? previousClose = null) =>
        _quotes[symbol] = new QuoteResult(symbol.ToUpperInvariant(), price, previousClose, price, price, 1000, currency,
            new DateTime(2025, 10, 15, 8, 0, 0, DateTimeKind.Utc), name ?? symbol, exchange, type);

    /// <summary>Symbol przestaje być zwracany przez dostawcę (np. awaria Yahoo dla tego papieru).</summary>
    public void Remove(string symbol) => _quotes.TryRemove(symbol, out _);

    /// <summary>Gdy ustawione - zapytania o notowania i historię kończą się tym wyjątkiem (np. przekroczony czas HttpClienta).</summary>
    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<QuoteResult>> GetQuotesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct = default) =>
        Failure is not null
            ? Task.FromException<IReadOnlyList<QuoteResult>>(Failure)
            : Task.FromResult<IReadOnlyList<QuoteResult>>(symbols.Where(_quotes.ContainsKey).Select(s => _quotes[s]).ToList());

    /// <summary>Zapytania o historię (symbol, od, do).</summary>
    public List<(string Symbol, DateOnly From, DateOnly To)> HistoryRequests { get; } = [];

    /// <summary>Gdy ustawione - historia zwraca notowanie z pierwszego i ostatniego dnia zakresu (domyślnie brak historii).</summary>
    public bool ProvideHistory { get; set; }

    /// <summary>Historia ustawiona w teście dla symbolu - zwracane notowania z zakresu (pierwszeństwo przed <see cref="ProvideHistory"/>).</summary>
    public ConcurrentDictionary<string, List<PriceBar>> History { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<IReadOnlyList<PriceBar>> GetHistoryAsync(string symbol, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        HistoryRequests.Add((symbol, from, to));
        if (Failure is not null)
        {
            return Task.FromException<IReadOnlyList<PriceBar>>(Failure);
        }

        if (History.TryGetValue(symbol, out var bars))
        {
            return Task.FromResult<IReadOnlyList<PriceBar>>(bars.Where(b => b.Date >= from && b.Date <= to).ToList());
        }

        return Task.FromResult<IReadOnlyList<PriceBar>>(ProvideHistory
            ? [new PriceBar(from, 10m), new PriceBar(to, 11m)]
            : []);
    }

    /// <summary>Dodatkowe trafienia wyszukiwarki (np. ISIN lub nazwa → symbol), jak w Yahoo.</summary>
    public Dictionary<string, string> SearchAliases { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Notowania pozasesyjne zwracane dla symbolu (brak - null) i lista zapytań o nie.</summary>
    public ConcurrentDictionary<string, ExtendedQuote> Extended { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> ExtendedRequests { get; } = [];

    /// <summary>Profile spółek (sektor, branża) zwracane dla symbolu i lista zapytań o nie.</summary>
    public ConcurrentDictionary<string, InstrumentProfile> Profiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> ProfileRequests { get; } = [];

    /// <summary>Gdy ustawione - zapytania o profil i notowania pozasesyjne kończą się tym wyjątkiem (np. błąd serwera dostawcy).</summary>
    public Exception? DetailsFailure { get; set; }

    public Task<InstrumentProfile?> GetProfileAsync(string symbol, CancellationToken ct = default)
    {
        ProfileRequests.Add(symbol);
        return DetailsFailure is not null
            ? Task.FromException<InstrumentProfile?>(DetailsFailure)
            : Task.FromResult(Profiles.TryGetValue(symbol, out var p) ? p : null);
    }

    /// <summary>Podziały akcji zwracane dla symbolu.</summary>
    public ConcurrentDictionary<string, List<StockSplit>> Splits { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gdy ustawione - zapytania o podziały akcji kończą się tym wyjątkiem.</summary>
    public Exception? SplitsFailure { get; set; }

    public Task<IReadOnlyList<StockSplit>> GetSplitsAsync(string symbol, DateOnly from, CancellationToken ct = default) =>
        SplitsFailure is not null
            ? Task.FromException<IReadOnlyList<StockSplit>>(SplitsFailure)
            : Task.FromResult<IReadOnlyList<StockSplit>>(Splits.TryGetValue(symbol, out var list) ? list.Where(s => s.Date >= from).ToList() : []);

    /// <summary>Notowania z ciągu dnia zwracane dla symbolu i zakresu oraz lista zapytań o nie.</summary>
    public ConcurrentDictionary<(string Symbol, IntradayRange Range), IntradaySeries> Intraday { get; } = new();

    public List<(string Symbol, IntradayRange Range)> IntradayRequests { get; } = [];

    public Task<IntradaySeries?> GetIntradayAsync(string symbol, IntradayRange range, CancellationToken ct = default)
    {
        IntradayRequests.Add((symbol, range));
        return DetailsFailure is not null
            ? Task.FromException<IntradaySeries?>(DetailsFailure)
            : Task.FromResult(Intraday.TryGetValue((symbol, range), out var series) ? series : null);
    }

    public Task<ExtendedQuote?> GetExtendedHoursQuoteAsync(string symbol, CancellationToken ct = default)
    {
        ExtendedRequests.Add(symbol);
        return DetailsFailure is not null
            ? Task.FromException<ExtendedQuote?>(DetailsFailure)
            : Task.FromResult(Extended.TryGetValue(symbol, out var q) ? q : null);
    }

    public Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<SymbolSearchResult>>(_quotes.Values
            .Where(q => q.Symbol.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || SearchAliases.TryGetValue(query, out var alias) && alias.Equals(q.Symbol, StringComparison.OrdinalIgnoreCase))
            .Select(q => new SymbolSearchResult(q.Symbol, q.Name ?? q.Symbol, q.Exchange, q.InstrumentType)).ToList());
}

/// <summary>Stałe, deterministyczne kursy "NBP" publikowane w każdy dzień roboczy.</summary>
public sealed class FakeExchangeRateProvider(TimeProvider time) : IExchangeRateProvider
{
    public static readonly IReadOnlyDictionary<string, decimal> Rates = new Dictionary<string, decimal>
    {
        ["USD"] = 4.00m,
        ["EUR"] = 4.30m,
        ["GBP"] = 5.00m,
        ["CHF"] = 4.50m,
    };

    private int _calls;

    public int Calls => _calls;

    /// <summary>Dni robocze, w które "NBP" nie opublikował tabeli.</summary>
    public HashSet<DateOnly> Unpublished { get; } = [];

    /// <summary>Numery zapytań o serię kursów (licząc od 1), które kończą się błędem sieci.</summary>
    public HashSet<int> FailingCalls { get; } = [];

    /// <summary>Gdy ustawione - każde zapytanie do "NBP" kończy się tym wyjątkiem.</summary>
    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<FxRate>> GetRatesAsync(string currency, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (FailingCalls.Contains(Interlocked.Increment(ref _calls)))
        {
            throw new HttpRequestException("NBP niedostępny");
        }

        if (Failure is not null)
        {
            return Task.FromException<IReadOnlyList<FxRate>>(Failure);
        }

        var list = new List<FxRate>();
        if (Rates.TryGetValue(currency.ToUpperInvariant(), out var rate))
        {
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !Unpublished.Contains(d))
                {
                    list.Add(new FxRate { Currency = currency.ToUpperInvariant(), Date = d, Rate = rate, TableNumber = $"{d:yyyyMMdd}/A/NBP" });
                }
            }
        }

        return Task.FromResult<IReadOnlyList<FxRate>>(list);
    }

    public Task<IReadOnlyList<FxRate>> GetCurrentTableAsync(CancellationToken ct = default)
    {
        if (Failure is not null)
        {
            return Task.FromException<IReadOnlyList<FxRate>>(Failure);
        }

        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        while (today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            today = today.AddDays(-1);
        }

        return Task.FromResult<IReadOnlyList<FxRate>>(Rates.Select(r => new FxRate { Currency = r.Key, Date = today, Rate = r.Value }).ToList());
    }
}

public sealed class FakeInflationProvider : IInflationProvider
{
    public List<InflationRate> Rates { get; } = [];

    /// <summary>Gdy ustawione - pobranie CPI kończy się tym wyjątkiem.</summary>
    public Exception? Failure { get; set; }

    public Task<CpiDataResult> GetCpiAsync(CancellationToken ct = default) =>
        Failure is not null ? Task.FromException<CpiDataResult>(Failure) : Task.FromResult(new CpiDataResult(Rates.ToList(), "test"));
}

public sealed class FakeBondOfferProvider : IBondOfferProvider
{
    public List<TreasuryBondSeries> Offer { get; } = [];

    public Task<IReadOnlyList<TreasuryBondSeries>> GetCurrentOfferAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TreasuryBondSeries>>(Offer.ToList());

    /// <summary>Karty serii (także archiwalnych) zwracane przez <see cref="GetSeriesAsync"/>.</summary>
    public Dictionary<string, TreasuryBondSeries> SeriesPages { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gdy ustawione - pobranie karty serii kończy się tym wyjątkiem (źródło chwilowo niedostępne).</summary>
    public Exception? Failure { get; set; }

    /// <summary>Kody serii, o których karty pytano.</summary>
    public List<string> SeriesRequests { get; } = [];

    public Task<TreasuryBondSeries?> GetSeriesAsync(string series, CancellationToken ct = default)
    {
        lock (SeriesRequests)
        {
            SeriesRequests.Add(series);
        }

        return Failure is not null ? Task.FromException<TreasuryBondSeries?>(Failure) : Task.FromResult(SeriesPages.TryGetValue(series, out var s)
            ? new TreasuryBondSeries { Series = s.Series, BondType = s.BondType, FirstPeriodRate = s.FirstPeriodRate, Margin = s.Margin, EarlyRedemptionFee = s.EarlyRedemptionFee, Source = s.Source }
            : null);
    }
}

/// <summary>Źródło zapasowe ustawiane przez test (zamiast arkusza Google).</summary>
public sealed class FakeBackupQuoteSource : IBackupQuoteSource
{
    private readonly Dictionary<string, decimal> _prices = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "Arkusz Google";
    public List<string> Reads { get; } = [];

    public void Set(string symbol, decimal price) => _prices[symbol] = price;

    public Task<BackupQuoteReadout> ReadAsync(string url, IReadOnlyCollection<Domain.Instruments.Instrument> instruments, CancellationToken ct = default)
    {
        Reads.Add(url);
        var found = instruments.Where(i => _prices.ContainsKey(i.QuoteSymbol!))
            .Select(i => new QuoteResult(i.QuoteSymbol!, _prices[i.QuoteSymbol!], null, null, null, null, i.Currency, null, null, null, null)).ToList();
        var missing = instruments.Where(i => !_prices.ContainsKey(i.QuoteSymbol!)).Select(i => $"{i.QuoteSymbol}: brak ceny").ToList();
        return Task.FromResult(new BackupQuoteReadout(found, missing));
    }

    public string BuildTemplate(IReadOnlyCollection<Domain.Instruments.Instrument> instruments, char argumentSeparator) =>
        string.Join('\n', instruments.Select(i => i.QuoteSymbol));

    public string? AutomaticMapping(Domain.Instruments.Instrument instrument) => null;
}


/// <summary>Dane spółek „Alpha Vantage”: zapisane dla symbolu, zapytania (z celem analityków lub bez) i opcjonalna odmowa dostawcy.</summary>
public sealed class FakeFundamentalsProvider : IFundamentalsProvider
{
    public string Name => "Fake";

    public int Requests(bool withAnalystTarget) => withAnalystTarget ? 5 : 4;

    public ConcurrentDictionary<string, CompanyFundamentals> Data { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<(string Symbol, string Key, bool WithAnalystTarget)> Calls { get; } = [];

    public List<(string Symbol, string Key)> Requested => Calls.Select(c => (c.Symbol, c.Key)).ToList();

    public FundamentalsProviderException? Failure { get; set; }

    /// <summary>Klucz bez dostępu do średniej ceny docelowej analityków (płatna funkcja).</summary>
    public bool AnalystTargetRefused { get; set; }

    public string? MapSymbol(string quoteSymbol) => quoteSymbol.Contains('.', StringComparison.Ordinal) ? null : quoteSymbol.Replace('-', '.');

    public Task<CompanyFundamentals> GetAsync(string symbol, string apiKey, bool withAnalystTarget, CancellationToken ct = default)
    {
        Calls.Add((symbol, apiKey, withAnalystTarget));
        if (Failure is not null)
        {
            return Task.FromException<CompanyFundamentals>(Failure);
        }

        if (!Data.TryGetValue(symbol, out var stored))
        {
            return Task.FromException<CompanyFundamentals>(new FundamentalsProviderException(FundamentalsFailure.NoData, "Brak danych spółki."));
        }

        var data = System.Text.Json.JsonSerializer.Deserialize<CompanyFundamentals>(System.Text.Json.JsonSerializer.Serialize(stored))!;
        data.AnalystTargetUnavailable = withAnalystTarget && AnalystTargetRefused;
        if (!withAnalystTarget || AnalystTargetRefused)
        {
            data.AnalystTargetPrice = null;
        }

        return Task.FromResult(data);
    }
}

/// <summary>Poczta bez serwera: wysłane wiadomości trafiają do listy; <see cref="Failure"/> - błąd serwera dla każdej wysyłki.</summary>
/// <summary>Atrapa Pushover: zapisuje wiadomości albo rzuca ustawiony błąd (odmowa serwisu, brak sieci).</summary>
public sealed class FakePushoverClient : FinTeczka.Application.Notifications.IPushoverClient
{
    public List<FinTeczka.Application.Notifications.PushoverMessage> Sent { get; } = [];
    public Exception? Failure { get; set; }

    public Task SendAsync(FinTeczka.Application.Notifications.PushoverMessage message, CancellationToken ct = default)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        Sent.Add(message);
        return Task.CompletedTask;
    }
}

public sealed class FakeEmailSender : IEmailSender
{
    public List<EmailMessage> Sent { get; } = [];
    public Exception? Failure { get; set; }
    /// <summary>Adresy odrzucane na stałe (jak 550 - skrzynka nie istnieje).</summary>
    public HashSet<string> Rejected { get; } = [];

    /// <summary>
    /// Wywoływane przy każdej wysyłce, zanim serwer przyjmie wiadomość - test zmienia w tym czasie dane (jak właściciel w trakcie wysyłki
    /// przez zadanie w tle, które ma już odczytane kopie osób).
    /// </summary>
    public Func<EmailMessage, Task>? Sending { get; set; }

    public async Task SendAsync(SmtpSettings smtp, EmailMessage message, CancellationToken ct = default)
    {
        if (Sending is { } sending)
        {
            await sending(message);
        }

        if (Failure is not null)
        {
            throw Failure;
        }

        if (Rejected.Contains(message.ToAddress))
        {
            throw new EmailAddressRejectedException(message.ToAddress, "skrzynka nie istnieje");
        }

        lock (Sent)
        {
            Sent.Add(message);
        }
    }

    public List<EmailMessage> To(string address) => Sent.Where(m => m.ToAddress == address).ToList();
}

/// <summary>
/// Repozytorium powiadomień czerwonej teczki z punktem zaczepienia przed każdym zapisem osoby albo ustawień: test zmienia w nim bieżący wiersz
/// tak, jakby w tej chwili zrobił to właściciel albo zadanie w tle - między odczytem a zapisem usługi (wyścig).
/// </summary>
public sealed class HookedRedFolderAlertRepository(IRedFolderAlertRepository inner) : IRedFolderAlertRepository
{
    /// <summary>Wywoływane przed zapisem z nazwą metody (UpsertAlertAsync, UpdateAlertAsync, UpsertRecipientAsync, UpdateRecipientAsync).</summary>
    public Func<string, Task>? BeforeWrite { get; set; }

    public Task<RedFolderAlert?> GetAlertAsync(Guid ownerUserId, CancellationToken ct = default) => inner.GetAlertAsync(ownerUserId, ct);
    public Task<IReadOnlyList<RedFolderAlert>> GetEnabledAlertsAsync(CancellationToken ct = default) => inner.GetEnabledAlertsAsync(ct);
    public Task<RedFolderAlert?> FindAlertByCheckInTokenAsync(string tokenHash, CancellationToken ct = default) => inner.FindAlertByCheckInTokenAsync(tokenHash, ct);

    public async Task UpsertAlertAsync(RedFolderAlert alert, CancellationToken ct = default)
    {
        await HookAsync(nameof(UpsertAlertAsync));
        await inner.UpsertAlertAsync(alert, ct);
    }

    public async Task UpdateAlertAsync(Guid alertId, Action<RedFolderAlert> change, CancellationToken ct = default)
    {
        await HookAsync(nameof(UpdateAlertAsync));
        await inner.UpdateAlertAsync(alertId, change, ct);
    }

    public Task<IReadOnlyList<RedFolderRecipient>> GetRecipientsAsync(Guid ownerUserId, CancellationToken ct = default) => inner.GetRecipientsAsync(ownerUserId, ct);
    public Task<IReadOnlyList<RedFolderRecipient>> GetRecipientsWithProtectedAnswersAsync(CancellationToken ct = default) => inner.GetRecipientsWithProtectedAnswersAsync(ct);
    public Task<RedFolderRecipient?> FindRecipientByAccessTokenAsync(string tokenHash, CancellationToken ct = default) => inner.FindRecipientByAccessTokenAsync(tokenHash, ct);
    public Task<RedFolderRecipient?> FindRecipientByBlockTokenAsync(string tokenHash, CancellationToken ct = default) => inner.FindRecipientByBlockTokenAsync(tokenHash, ct);

    public async Task UpsertRecipientAsync(RedFolderRecipient recipient, CancellationToken ct = default)
    {
        await HookAsync(nameof(UpsertRecipientAsync));
        await inner.UpsertRecipientAsync(recipient, ct);
    }

    public async Task<RedFolderRecipient?> UpdateRecipientAsync(Guid recipientId, Action<RedFolderRecipient> change, CancellationToken ct = default)
    {
        await HookAsync(nameof(UpdateRecipientAsync));
        return await inner.UpdateRecipientAsync(recipientId, change, ct);
    }

    public Task DeleteRecipientAsync(Guid ownerUserId, Guid recipientId, CancellationToken ct = default) => inner.DeleteRecipientAsync(ownerUserId, recipientId, ct);
    public Task<RedFolderPreparedPdf?> GetDeliveryAsync(Guid recipientId, CancellationToken ct = default) => inner.GetDeliveryAsync(recipientId, ct);
    public Task<IReadOnlyList<(Guid RecipientId, string SourceStamp, DateTime PreparedAtUtc)>> GetDeliveryStampsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        inner.GetDeliveryStampsAsync(ownerUserId, ct);
    public Task UpsertDeliveryAsync(RedFolderPreparedPdf delivery, CancellationToken ct = default) => inner.UpsertDeliveryAsync(delivery, ct);
    public Task<RedFolderTestPdf?> GetTestPdfAsync(Guid recipientId, CancellationToken ct = default) => inner.GetTestPdfAsync(recipientId, ct);
    public Task UpsertTestPdfAsync(RedFolderTestPdf testPdf, CancellationToken ct = default) => inner.UpsertTestPdfAsync(testPdf, ct);
    public Task<IReadOnlyList<RedFolderRecipient>> GetDueTestsAsync(DateTime nowUtc, CancellationToken ct = default) => inner.GetDueTestsAsync(nowUtc, ct);
    public Task DeleteDeliveriesAsync(Guid ownerUserId, IReadOnlyCollection<Guid> keepRecipientIds, CancellationToken ct = default) =>
        inner.DeleteDeliveriesAsync(ownerUserId, keepRecipientIds, ct);
    public Task AddEventAsync(RedFolderAlertEvent alertEvent, CancellationToken ct = default) => inner.AddEventAsync(alertEvent, ct);
    public Task<IReadOnlyList<RedFolderAlertEvent>> GetEventsAsync(Guid ownerUserId, int take, CancellationToken ct = default) => inner.GetEventsAsync(ownerUserId, take, ct);

    private Task HookAsync(string method) => BeforeWrite?.Invoke(method) ?? Task.CompletedTask;
}

/// <summary>PDF czerwonej teczki z punktem zaczepienia przed renderem każdego pliku - test zmienia w nim stan (np. zamyka klucze właściciela w trakcie).</summary>
public sealed class HookedRedFolderPdfRenderer(IRedFolderPdfRenderer inner) : IRedFolderPdfRenderer
{
    public Action? BeforeRender { get; set; }

    public byte[] Render(RedFolderReport report, string? password = null)
    {
        BeforeRender?.Invoke();
        return inner.Render(report, password);
    }
}

/// <summary>
/// Log aplikacji w pamięci - wpisy z kategorii FinTeczka (bez EF Core i innych bibliotek), np. do sprawdzenia, że nie trafiają do niego
/// adresy e-mail ani imiona.
/// </summary>
public sealed class FakeLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<FakeLogEntry> _entries = new();

    public IReadOnlyList<FakeLogEntry> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(categoryName, _entries);

    public void Dispose()
    {
    }

    private sealed class Logger(string category, ConcurrentQueue<FakeLogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && category.StartsWith("FinTeczka", StringComparison.Ordinal);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                entries.Enqueue(new FakeLogEntry(logLevel, category, formatter(state, exception), exception));
            }
        }
    }
}

/// <param name="Exception">Wyjątek przekazany do logu - do pliku i journala trafia w całości (komunikat, wyjątki wewnętrzne, stos).</param>
public sealed record FakeLogEntry(LogLevel Level, string Category, string Message, Exception? Exception)
{
    /// <summary>Wszystko, co z wpisu trafia do logu: komunikat i pełny opis wyjątku.</summary>
    public string Text => Exception is null ? Message : $"{Message}\n{Exception}";
}

/// <summary>
/// Szyfrowanie sekretów bez prawdziwych kluczy - odwracalne, ale nie jawnym tekstem (sekret nie trafia do bazy wprost). Każda instancja ma własny
/// „klucz”, jak osobna instalacja: sekret zaszyfrowany w jednej nie odczyta się w drugiej (kopia zapasowa musi go zaszyfrować ponownie).
/// </summary>
public sealed class FakeSecretProtector : ISecretProtector
{
    private string _installation = Guid.NewGuid().ToString("N")[..8];

    /// <summary>Starsze klucze, które dalej odczytują sekrety (<see cref="AddNewKey"/>), choć nowe szyfruje już bieżący.</summary>
    private readonly List<string> _older = [];

    /// <summary>
    /// Jak zmiana pliku klucza z hosta bez hasła odzyskiwania: sekrety zaszyfrowane wcześniej stają się nieczytelne. Zwraca poprzednie klucze
    /// (do <see cref="RestoreKeys"/>).
    /// </summary>
    public string ChangeKeys()
    {
        var previous = _installation;
        _installation = Guid.NewGuid().ToString("N")[..8];
        _older.Clear();
        return previous;
    }

    /// <summary>Jak otwarcie sejfu hasłem odzyskiwania: wcześniejsze klucze znów czytają sekrety.</summary>
    public void RestoreKeys(string keys) => _installation = keys;

    /// <summary>
    /// Jak nowy domyślny klucz Data Protection przy pierwszym starcie z sejfem: nowe sekrety szyfruje nowy klucz, a zaszyfrowane wcześniej dalej
    /// się odczytują - do <see cref="ForgetOlderKeys"/>.
    /// </summary>
    public void AddNewKey()
    {
        _older.Add(_installation);
        _installation = Guid.NewGuid().ToString("N")[..8];
    }

    /// <summary>Jak skasowanie plików jawnych kluczy po ponownym zaszyfrowaniu sekretów: zaszyfrowane nimi przestają się odczytywać.</summary>
    public void ForgetOlderKeys() => _older.Clear();

    public string Protect(string purpose, string plaintext) => $"{Prefix(purpose, _installation)}{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext))}";

    public string? Unprotect(string purpose, string protectedText) =>
        _older.Prepend(_installation).Select(key => Prefix(purpose, key)).FirstOrDefault(prefix => protectedText.StartsWith(prefix, StringComparison.Ordinal)) is { } found
            ? System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[found.Length..]))
            : null;

    private static string Prefix(string purpose, string key) => $"{purpose}:{key}:";
}

/// <summary>Sejf kluczy serwera: stan ustawiany w teście, hasło odzyskiwania i otwieranie zamkniętych kluczy.</summary>
public sealed class FakeServerKeyVault : IServerKeyVault
{
    public ServerKeyVaultStatus Status { get; set; } = ServerKeyVaultStatus.Disabled;
    public string? RecoveryPassword { get; private set; }

    /// <summary>Po otwarciu zamkniętych kluczy poprawnym hasłem - np. przywrócenie wcześniejszych kluczy w <see cref="FakeSecretProtector"/>.</summary>
    public Action? Unlocked { get; set; }

    public ServerKeyVaultStatus GetStatus() => Status;

    public bool CheckRecoveryPassword(string password) => RecoveryPassword is not null && password == RecoveryPassword;

    public void SetRecoveryPassword(string password)
    {
        RecoveryPassword = password;
        Status = Status with { RecoveryPasswordSetAtUtc = new DateTime(2025, 10, 15, 12, 0, 0, DateTimeKind.Utc) };
    }

    public int Unlock(string password)
    {
        if (!CheckRecoveryPassword(password))
        {
            return 0;
        }

        var opened = Status.LockedGenerations;
        Status = Status with { LockedGenerations = 0 };
        if (opened > 0)
        {
            Unlocked?.Invoke();
        }

        return opened;
    }

    public int DiscardLocked()
    {
        var discarded = Status.LockedGenerations;
        Status = Status with { Generations = Status.Generations - discarded, LockedGenerations = 0 };
        return discarded;
    }
}

/// <summary>Odświeżenie pęku kluczy Data Protection - tylko licznik wywołań.</summary>
public sealed class FakeKeyRingRefresher : IKeyRingRefresher
{
    public int Refreshes { get; private set; }

    /// <summary>Pliki kluczy, które „usunie” <see cref="RemoveUnreadableKeys"/> (zaszyfrowane porzuconym kluczem sejfu).</summary>
    public int UnreadableKeyFiles { get; set; }

    public void Refresh() => Refreshes++;

    public int RemoveUnreadableKeys()
    {
        var removed = UnreadableKeyFiles;
        UnreadableKeyFiles = 0;
        return removed;
    }
}

/// <summary>Rejestr spółek: spółki pod symbolem na giełdzie i po nazwie (bez formy prawnej) oraz liczba zapytań.</summary>
/// <summary>
/// Zapasowe źródło danych rynkowych (Eulerpool): domyślnie wyłączone; dane ustawiane w teście po symbolu notowań waloru, wymuszony błąd
/// i lista zapytań (rodzaj: symbol).
/// </summary>
public sealed class FakeBackupMarketData : IBackupMarketData
{
    public bool Enabled { get; set; }
    public Exception? Failure { get; set; }
    public ConcurrentQueue<string> Asked { get; } = new();
    public Dictionary<string, QuoteResult> Quotes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<PriceBar>> History { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CorporateEvents> Events { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, InstrumentProfile> Profiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<StockSplit>> Splits { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string Name => "Eulerpool";
    public long NetworkCalls { get; private set; }

    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => Task.FromResult(Enabled);

    public Task CheckAsync(CancellationToken ct = default) => Failure is not null ? Task.FromException(Failure) : Task.CompletedTask;

    private void Ask(string kind, Domain.Instruments.Instrument instrument)
    {
        Asked.Enqueue($"{kind}: {instrument.QuoteSymbol}");
        if (Failure is not null)
        {
            throw Failure;
        }

        NetworkCalls++;
    }

    /// <summary>Kursy odniesienia z ostatniego pytania o notowania.</summary>
    public IReadOnlyDictionary<Guid, decimal>? References { get; private set; }

    public Task<IReadOnlyDictionary<Guid, QuoteResult>> GetQuotesAsync(IReadOnlyList<Domain.Instruments.Instrument> instruments,
        IReadOnlyDictionary<Guid, decimal>? references = null, CancellationToken ct = default)
    {
        References = references;
        var result = new Dictionary<Guid, QuoteResult>();
        foreach (var instrument in instruments)
        {
            Ask("kurs", instrument);
            if (Quotes.TryGetValue(instrument.QuoteSymbol ?? string.Empty, out var quote))
            {
                result[instrument.Id] = quote;
            }
        }

        return Task.FromResult<IReadOnlyDictionary<Guid, QuoteResult>>(result);
    }

    public Task<IReadOnlyList<PriceBar>> GetHistoryAsync(Domain.Instruments.Instrument instrument, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        Ask("historia", instrument);
        return Task.FromResult<IReadOnlyList<PriceBar>>(History.TryGetValue(instrument.QuoteSymbol ?? string.Empty, out var bars)
            ? bars.Where(b => b.Date >= from && b.Date <= to).ToList() : []);
    }

    public Task<CorporateEvents?> GetEventsAsync(Domain.Instruments.Instrument instrument, bool needDividends = true, CancellationToken ct = default)
    {
        Ask("wydarzenia", instrument);
        return Task.FromResult(Events.GetValueOrDefault(instrument.QuoteSymbol ?? string.Empty));
    }

    public Task<InstrumentProfile?> GetProfileAsync(Domain.Instruments.Instrument instrument, CancellationToken ct = default)
    {
        Ask("profil", instrument);
        return Task.FromResult(Profiles.GetValueOrDefault(instrument.QuoteSymbol ?? string.Empty));
    }

    public Task<IReadOnlyList<StockSplit>?> GetSplitsAsync(Domain.Instruments.Instrument instrument, DateOnly from, CancellationToken ct = default)
    {
        Ask("podziały", instrument);
        return Task.FromResult<IReadOnlyList<StockSplit>?>(Splits.TryGetValue(instrument.QuoteSymbol ?? string.Empty, out var splits) ? splits : null);
    }

    public Dictionary<string, AnalystTargetConsensus> Targets { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, CompanyFundamentals> Fundamentals { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<CompanyFundamentals?> GetFundamentalsAsync(Domain.Instruments.Instrument instrument, CancellationToken ct = default)
    {
        Ask("dane spółki", instrument);
        return Task.FromResult(Fundamentals.GetValueOrDefault(instrument.QuoteSymbol ?? string.Empty));
    }

    public Task<AnalystTargetConsensus?> GetAnalystTargetAsync(Domain.Instruments.Instrument instrument, CancellationToken ct = default)
    {
        Ask("cel analityków", instrument);
        return Task.FromResult(Targets.GetValueOrDefault(instrument.QuoteSymbol ?? string.Empty));
    }
}

/// <summary>Składy funduszy: profil ustawiany w teście dla ISIN; lista zapytań i wymuszony błąd źródła.</summary>
public sealed class FakeFundProfileProvider : IFundProfileProvider
{
    private readonly ConcurrentDictionary<string, FinTeczka.Domain.Market.FundProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Requests { get; } = [];
    /// <summary>Źródło nie odpowiada (błąd sieci).</summary>
    public bool Unavailable { get; set; }

    public void Set(string isin, FinTeczka.Domain.Market.FundProfile profile) => _profiles[isin] = profile;

    public Task<FinTeczka.Domain.Market.FundProfile?> GetAsync(FundQuery fund, CancellationToken ct = default)
    {
        Requests.Add(fund.Isin ?? fund.Name);
        return Unavailable
            ? throw new HttpRequestException("Źródło nie odpowiada.")
            : Task.FromResult(fund.Isin is { } isin ? _profiles.GetValueOrDefault(isin) : null);
    }
}

/// <summary>Kalendarz spółek: wydarzenia ustawiane w teście dla symbolu notowań; licznik zapytań i wymuszony limit źródła.</summary>
public sealed class FakeCorporateCalendarProvider : ICorporateCalendarProvider
{
    private readonly ConcurrentDictionary<string, FinTeczka.Domain.Market.CorporateEvents> _events = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Requests { get; } = [];
    /// <summary>Źródło odpowiada limitem zapytań (HTTP 429).</summary>
    public bool RateLimited { get; set; }
    /// <summary>Źródło nie odpowiada (np. zmiana interfejsu) - każde zapytanie kończy się tym wyjątkiem.</summary>
    public Exception? Failure { get; set; }

    public void Set(string quoteSymbol, FinTeczka.Domain.Market.CorporateEvents events) => _events[quoteSymbol] = events;

    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, decimal>> _compositions = new(StringComparer.OrdinalIgnoreCase);

    public void SetComposition(string quoteSymbol, IReadOnlyDictionary<string, decimal> composition) => _compositions[quoteSymbol] = composition;

    public Task<IReadOnlyDictionary<string, decimal>?> GetFundCompositionAsync(string quoteSymbol, CancellationToken ct = default) =>
        Task.FromResult(_compositions.GetValueOrDefault(quoteSymbol));

    public Task<FinTeczka.Domain.Market.CorporateEvents?> GetAsync(string quoteSymbol, CancellationToken ct = default)
    {
        Requests.Add(quoteSymbol);
        return RateLimited ? throw new HttpRequestException("limit", null, System.Net.HttpStatusCode.TooManyRequests)
            : Failure is not null ? throw Failure
            : Task.FromResult(_events.GetValueOrDefault(quoteSymbol));
    }
}

public sealed class FakeIssuerRegistry : IIssuerRegistry
{
    public Dictionary<(string Exchange, string Ticker), List<IssuerInfo>> ByTicker { get; } = [];
    public Dictionary<string, List<IssuerInfo>> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int Requests { get; private set; }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>> FindByTickersAsync(string exchange, IReadOnlyCollection<string> tickers,
        CancellationToken ct = default)
    {
        Requests++;
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>>(tickers
            .Where(t => ByTicker.ContainsKey((exchange, t)))
            .ToDictionary(t => t, t => (IReadOnlyList<IssuerInfo>)ByTicker[(exchange, t)], StringComparer.OrdinalIgnoreCase));
    }

    public Task<IReadOnlyList<IssuerInfo>> FindByNameAsync(string name, CancellationToken ct = default)
    {
        Requests++;
        return Task.FromResult<IReadOnlyList<IssuerInfo>>(ByName.TryGetValue(name, out var list) ? list : []);
    }
}

/// <summary>Model AI bez sieci: zapamiętuje zapytania i zwraca <see cref="Response"/>; <see cref="Failure"/> - błąd dostawcy.</summary>
public sealed class FakeAiClient : IAiClient
{
    public const string Answer = """
        {"podsumowanie":"Kurs w **trendzie wzrostowym** nad średnimi.","wydzwiek":"pozytywny",
         "sekcje":[{"tytul":"Trend","akapity":["Kurs jest nad SMA 200."],"punkty":["RSI blisko 70"]}],
         "sygnaly":[{"nazwa":"RSI(14)","wartosc":"68","wydzwiek":"neutralny","komentarz":"blisko wykupienia"}],
         "poziomy":[{"rodzaj":"wsparcie","cena":95.5,"komentarz":"dołek z października"},{"rodzaj":"opor","cena":130,"komentarz":"szczyt"}],
         "scenariusze":[{"nazwa":"Bazowy","prawdopodobienstwo":"ok. 50%","opis":"Konsolidacja"}],
         "ryzyka":["Wyniki kwartalne"],"do_obserwacji":["Przebicie 130"]}
        """;

    public List<AiRequest> Requests { get; } = [];
    public List<AiConnection> ModelRequests { get; } = [];
    public string Response { get; set; } = Answer;
    public AiClientException? Failure { get; set; }
    public IReadOnlyList<AiModelInfo> Models { get; set; } = [new("claude-opus-5-5", "Claude Opus 5.5"), new("claude-sonnet-5-5", "Claude Sonnet 5.5")];

    public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken ct = default)
    {
        Requests.Add(request);
        return Failure is not null
            ? Task.FromException<AiCompletion>(Failure)
            : Task.FromResult(new AiCompletion(Response, request.Connection.Model + "-20261101", 5_000, 1_200));
    }

    public Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(AiConnection connection, CancellationToken ct = default)
    {
        ModelRequests.Add(connection);
        return Failure is not null ? Task.FromException<IReadOnlyList<AiModelInfo>>(Failure) : Task.FromResult(Models);
    }
}

/// <summary>
/// Flex Web Service bez sieci: wydaje podstawiony raport (albo raport z funkcji okresu) lub zgłasza podstawiony błąd; pamięta, z czym był wołany.
/// </summary>
public sealed class FakeIbkrFlexClient : FinTeczka.Application.Abstractions.IIbkrFlexClient
{
    public List<(string Token, string QueryId)> Calls { get; } = [];
    /// <summary>Okresy kolejnych żądań (null - okres zapisany w zapytaniu).</summary>
    public List<FinTeczka.Application.Abstractions.FlexPeriod?> Periods { get; } = [];
    public string Report { get; set; } = string.Empty;
    public Exception? Failure { get; set; }
    /// <summary>Odpowiedź zależna od okresu: raport albo wyjątek (ma pierwszeństwo przed <see cref="Report"/> i <see cref="Failure"/>).</summary>
    public Func<FinTeczka.Application.Abstractions.FlexPeriod?, string>? ReportFor { get; set; }

    public Task<byte[]> DownloadAsync(string token, string queryId, FinTeczka.Application.Abstractions.FlexPeriod? period = null, CancellationToken ct = default)
    {
        Calls.Add((token, queryId));
        Periods.Add(period);
        try
        {
            return ReportFor is not null ? Task.FromResult(System.Text.Encoding.UTF8.GetBytes(ReportFor(period)))
                : Failure is not null ? Task.FromException<byte[]>(Failure)
                : Task.FromResult(System.Text.Encoding.UTF8.GetBytes(Report));
        }
        catch (Exception ex)
        {
            return Task.FromException<byte[]>(ex);
        }
    }
}

/// <summary>Własne źródła notowań (Opis.txt pkt 86) - odpowiedzi ustawiane przez test według adresu, z zapisem zapytań.</summary>
public sealed class FakeCustomQuoteFeed : ICustomQuoteFeed
{
    public Dictionary<string, CustomFeedResponse> Responses { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Zapytania: adres i znacznik zapytania warunkowego.</summary>
    public List<(string Url, string? ETag)> Requests { get; } = [];

    /// <summary>Udane pobranie z podanymi wierszami (i znacznikiem do zapytań warunkowych).</summary>
    public static CustomFeedResponse Ok(params CustomQuoteRow[] rows) =>
        new(CustomFeedStatus.Ok, new CustomQuoteTable("JSON", new Dictionary<CustomQuoteField, string>(), [], rows, []), "\"v1\"", null, null, null);

    public static CustomQuoteRow Row(string? ticker, string? isin, decimal price, decimal? previousClose = null, string currency = "PLN", DateTime? timeUtc = null) =>
        new(ticker, isin, currency, price, previousClose, null, null, null, null, timeUtc ?? new DateTime(2025, 10, 15, 9, 55, 0, DateTimeKind.Utc), ticker);

    /// <summary>Plik z kursami na dzień z przeszłości (kolumna czasu rozpoznana - jak w plikach z datą).</summary>
    public static CustomFeedResponse Day(params CustomQuoteRow[] rows) =>
        new(CustomFeedStatus.Ok, new CustomQuoteTable("JSON", new Dictionary<CustomQuoteField, string> { [CustomQuoteField.Time] = "czas" }, [], rows, []),
            null, null, null, null);

    public Task<CustomFeedResponse> FetchAsync(Domain.Market.CustomQuoteSource source, string? etag, string? lastModified, CancellationToken ct = default) =>
        Respond(source.Url, etag);

    /// <summary>Świece z ciągu dnia według (symbol, zakres); zapytania - lista.</summary>
    public Dictionary<(string Symbol, IntradaySpan Span), CustomIntradayResponse> Intraday { get; } = [];
    public List<(string Symbol, IntradaySpan Span)> IntradayRequests { get; } = [];

    public Task<CustomIntradayResponse> FetchIntradayAsync(Domain.Market.CustomQuoteSource source, string symbol, IntradaySpan span,
        CancellationToken ct = default)
    {
        IntradayRequests.Add((symbol, span));
        return Task.FromResult(Intraday.TryGetValue((symbol, span), out var response) ? response : new CustomIntradayResponse([], "brak świec w atrapie"));
    }

    /// <summary>Dzień z przeszłości - odpowiedź ustawiona dla adresu z wstawioną datą.</summary>
    public Task<CustomFeedResponse> FetchDayAsync(Domain.Market.CustomQuoteSource source, DateOnly day, CancellationToken ct = default) =>
        Respond(Domain.Market.CustomQuoteSchedule.HistoryUrlFor(source.HistoryUrl!, day), null);

    /// <summary>Strony HTML zwracane przez atrapę przy wykrywaniu źródeł ze strony.</summary>
    public Dictionary<string, CustomPageResponse> Pages { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<CustomPageResponse> FetchPageAsync(string url, CancellationToken ct = default) =>
        Task.FromResult(Pages.TryGetValue(url, out var page) ? page : new CustomPageResponse(false, null, null, "brak strony w atrapie"));

    private Task<CustomFeedResponse> Respond(string url, string? etag)
    {
        Requests.Add((url, etag));
        return Task.FromResult(Responses.TryGetValue(url, out var response)
            ? response
            : new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, "brak odpowiedzi w atrapie"));
    }
}
