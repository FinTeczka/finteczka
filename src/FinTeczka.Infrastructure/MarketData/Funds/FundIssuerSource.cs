using System.Net;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>Pełna lista pozycji funduszu od emitenta: nazwa źródła, dzień, na który podano skład, i pozycje (udziały jako ułamki aktywów).</summary>
public sealed record IssuerHoldings(string Source, DateOnly? AsOf, IReadOnlyList<FundPosition> Items);

/// <summary>
/// Publiczne dane jednego emitenta funduszy - te same, z których korzysta jego strona produktu (interfejs nieoficjalny: może się zmienić,
/// wtedy źródło zwraca błąd, a program zostaje przy ostatnio pobranym składzie).
/// </summary>
public interface IFundIssuerSource
{
    string Name { get; }

    /// <summary>Czy nazwa funduszu wskazuje tego emitenta - wtedy pytany jest tylko on.</summary>
    bool Matches(string fundName);

    /// <summary>Pozycje funduszu o podanym ISIN; null - emitent nie ma takiego funduszu.</summary>
    Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default);

    /// <summary>
    /// Pozycje funduszu o tej nazwie (bez klasy udziałów - klasy jednego funduszu mają te same pozycje): dla waloru bez ISIN albo z ISIN-em
    /// klasy, której spis emitenta nie zawiera. Null - emitent nie ma spisu z nazwami albo takiego funduszu.
    /// </summary>
    Task<IssuerHoldings?> GetByNameAsync(string fundName, CancellationToken ct = default) => Task.FromResult<IssuerHoldings?>(null);
}

/// <summary>Porównywanie nazw funduszy z katalogu walorów z nazwami u emitenta.</summary>
public static partial class FundNames
{
    /// <summary>
    /// Nazwa funduszu bez klasy udziałów: tekst do słowa „ETF” (dalej są waluta, „Acc”, „Dist”, „Hedged”), bez znaków towarowych
    /// i interpunkcji, wielkimi literami - „iShares Core S&amp;P 500 UCITS ETF USD (Acc)” → „ISHARES CORE S P 500 UCITS ETF”.
    /// </summary>
    public static string Base(string name)
    {
        var text = name.ToUpperInvariant();
        var end = text.LastIndexOf("ETF", StringComparison.Ordinal);
        var cleaned = string.Join(' ', SeparatorRegex().Split(end >= 0 ? text[..(end + 3)] : text).Where(t => t.Length > 0));
        return cleaned.StartsWith("STATE STREET ", StringComparison.Ordinal) ? cleaned["STATE STREET ".Length..] : cleaned;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"[^\p{L}\p{Nd}%]+", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SeparatorRegex();
}

/// <summary>
/// Pamięć podręczna źródeł danych (jedna na aplikację): spisy funduszy i pozycje funduszy składowych nie są pobierane przy każdym
/// funduszu od nowa; Eulerpool trzyma tu profile spółek, główne symbole ETF-ów i znaczniki niedawnych zapytań.
/// </summary>
public sealed class FundSourceCache(TimeProvider? time = null)
{
    private DateTime UtcNow => (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (object Value, DateTime AtUtc)> _entries = new(StringComparer.Ordinal);

    public async Task<T> GetAsync<T>(string key, TimeSpan lifetime, Func<Task<T>> load) where T : class
    {
        if (_entries.TryGetValue(key, out var cached) && UtcNow - cached.AtUtc < lifetime && cached.Value is T value)
        {
            return value;
        }

        var loaded = await load();
        _entries[key] = (loaded, UtcNow);
        return loaded;
    }

    /// <summary>Jak <see cref="GetAsync{T}(string, TimeSpan, Func{Task{T}})"/>, ale czas pamiętania zależy od wyniku (np. 24 h dla danych, 7 dni dla 404).</summary>
    public async Task<T> GetAsync<T>(string key, Func<T, TimeSpan> lifetime, Func<Task<T>> load) where T : class
    {
        if (_entries.TryGetValue(key, out var cached) && cached.Value is T value && UtcNow - cached.AtUtc < lifetime(value))
        {
            return value;
        }

        var loaded = await load();
        _entries[key] = (loaded, UtcNow);
        return loaded;
    }

    /// <summary>
    /// Znacznik „pytano niedawno”: true i zapisanie chwili, gdy klucza nie oznaczono w ciągu <paramref name="lifetime"/>; false - oznaczony
    /// niedawno (np. walor pytany o notowanie w zapasowym źródle - darmowy klucz ma limit zapytań).
    /// </summary>
    public bool TryMark(string key, TimeSpan lifetime)
    {
        var now = UtcNow;
        var marked = false;
        _entries.AddOrUpdate(key, _ => { marked = true; return (Marker, now); }, (_, current) =>
        {
            if (now - current.AtUtc < lifetime)
            {
                return current;
            }

            marked = true;
            return (Marker, now);
        });
        return marked;
    }

    /// <summary>Zdejmuje znacznik (np. po błędzie źródła - walor nie jest winny, kolejna próba bez czekania).</summary>
    public void Unmark(string key) => _entries.TryRemove(key, out _);

    private static readonly object Marker = new();
}

/// <summary>Wspólne zapytania źródeł: odstęp między zapytaniami, 404 jako „nie ma”, pozostałe odmowy jako wyjątek z kodem odpowiedzi.</summary>
internal static class FundHttp
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(300);

    public static Task<byte[]?> GetBytesAsync(this HttpClient http, string url, CancellationToken ct, Action<HttpRequestMessage>? configure = null) =>
        SendAsync(http, () => new HttpRequestMessage(HttpMethod.Get, url), configure, ct);

    public static Task<byte[]?> PostJsonAsync(this HttpClient http, string url, string json, CancellationToken ct, Action<HttpRequestMessage>? configure = null) =>
        SendAsync(http, () => new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") }, configure, ct);

    private static async Task<byte[]?> SendAsync(HttpClient http, Func<HttpRequestMessage> create, Action<HttpRequestMessage>? configure, CancellationToken ct)
    {
        await Task.Delay(Pause, ct);
        using var request = create();
        configure?.Invoke(request);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{request.RequestUri?.Host}: odpowiedź {(int)response.StatusCode}.", null, response.StatusCode);
        }

        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Udział pozycji z procentów źródła jako ułamek.</summary>
    public static decimal FromPercent(decimal percent) => percent / 100m;
}
