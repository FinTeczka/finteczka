using System.Globalization;
using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Valuation;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.MarketData;

/// <summary>
/// Notowania z publicznych endpointów Yahoo Finance (bez klucza API): spark (wiele symboli naraz),
/// chart (historia z korektą splitów) i search (wyszukiwarka tickerów).
/// </summary>
public sealed class YahooFinanceQuoteProvider(HttpClient http, ILogger<YahooFinanceQuoteProvider> logger) : IQuoteProvider
{
    public const string HttpClientName = "yahoo";

    public string Name => "Yahoo Finance";

    public async Task<IReadOnlyList<QuoteResult>> GetQuotesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct = default)
    {
        if (symbols.Count == 0)
        {
            return [];
        }

        var results = new List<QuoteResult>();
        foreach (var chunk in symbols.Distinct(StringComparer.OrdinalIgnoreCase).Chunk(20))
        {
            var url = $"https://query1.finance.yahoo.com/v7/finance/spark?symbols={Uri.EscapeDataString(string.Join(',', chunk))}&range=1d&interval=1d";
            using var response = await GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
            {
                // Ograniczenie ruchu albo awaria - pojedyncze /chart dla każdego symbolu pogłębiłyby blokadę; od razu źródło zapasowe.
                throw RateLimited(response.StatusCode);
            }

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Yahoo spark HTTP {Status}", (int)response.StatusCode);
                // Pojedynczo przez /chart - spark bywa blokowany dla części symboli (401/403/404).
                var timeouts = 0;
                foreach (var s in chunk)
                {
                    try
                    {
                        if (await GetQuoteFromChartAsync(s, ct) is { } q)
                        {
                            results.Add(q);
                        }

                        timeouts = 0;
                    }
                    catch (Exception ex) when (IsTimeout(ex, ct))
                    {
                        // Przekroczony czas pomija tylko ten symbol (dostanie notowanie ze źródła zapasowego). Dwa z rzędu - Yahoo
                        // nie odpowiada: reszta paczki od razu do źródła zapasowego, zamiast czekać na każdy symbol po kolei.
                        logger.LogWarning("Yahoo chart {Symbol}: przekroczony czas odpowiedzi", s);
                        if (++timeouts >= 2)
                        {
                            break;
                        }
                    }
                }

                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("spark", out var spark) || !spark.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var item in arr.EnumerateArray())
            {
                if (!item.TryGetProperty("response", out var resp) || resp.ValueKind != JsonValueKind.Array || resp.GetArrayLength() == 0)
                {
                    continue;
                }

                var (quote, staleMeta) = ParseResponse(resp[0]);
                if (quote is null)
                {
                    continue;
                }

                // Spark z range=1d ma jedną świecę - poprzednie zamknięcie trzeba wziąć z kilku dni historii.
                if (staleMeta && quote.PreviousClose is null && await TryChartAsync(quote.Symbol, "5d", ct) is { PreviousClose: not null } fuller)
                {
                    quote = fuller;
                }

                results.Add(quote);
            }
        }

        return results;
    }

    private async Task<QuoteResult?> GetQuoteFromChartAsync(string symbol, CancellationToken ct, string range = "1d")
    {
        try
        {
            var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?range={range}&interval=1d";
            using var response = await GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw RateLimited(response.StatusCode); // kolejne symbole też dostałyby 429
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var result = doc.RootElement.GetProperty("chart").GetProperty("result");
            if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
            {
                return null;
            }

            var (quote, staleMeta) = ParseResponse(result[0]);
            return staleMeta && quote?.PreviousClose is null && range == "1d" ? await TryChartAsync(symbol, "5d", ct) ?? quote : quote;
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests } or JsonException
                                       or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Yahoo chart {Symbol}", symbol);
            return null;
        }
    }

    /// <summary>Uzupełnienie notowania, które już mamy (poprzednie zamknięcie z 5 dni) - przekroczony czas nie zabiera samego notowania.</summary>
    private async Task<QuoteResult?> TryChartAsync(string symbol, string range, CancellationToken ct)
    {
        try
        {
            return await GetQuoteFromChartAsync(symbol, ct, range);
        }
        catch (Exception ex) when (IsTimeout(ex, ct))
        {
            logger.LogDebug(ex, "Yahoo chart {Symbol} {Range}: przekroczony czas odpowiedzi", symbol, range);
            return null;
        }
    }

    /// <summary>
    /// Przekroczony czas HttpClienta (TaskCanceledException przy nieanulowanym tokenie) albo próby w obsłudze odporności (TimeoutException -
    /// zamieniony w <see cref="GetAsync"/>).
    /// </summary>
    private static bool IsTimeout(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is TaskCanceledException or TimeoutException;

    /// <summary>
    /// Zapytanie GET przez obsługę odporności klienta (Polly: ponowienia, limity czasu, wyłącznik obwodu). Jej odmowy - przekroczony czas,
    /// otwarty obwód po serii błędów, limit jednoczesnych zapytań - wychodzą jako wyjątki, które serwisy (bez zależności od Polly) rozpoznają
    /// jako chwilową niedostępność dostawcy: TimeoutException i HttpRequestException bez kodu odpowiedzi - a nie jako błąd samego waloru.
    /// </summary>
    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        try
        {
            return await http.GetAsync(url, ct);
        }
        catch (Polly.Timeout.TimeoutRejectedException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Yahoo Finance: przekroczony czas odpowiedzi.", ex);
        }
        catch (Polly.ExecutionRejectedException ex) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("Yahoo Finance chwilowo niedostępne - zapytania wstrzymane po serii błędów albo przy zbyt wielu naraz.", ex);
        }
    }

    private static HttpRequestException RateLimited(HttpStatusCode status) =>
        new($"Yahoo Finance: {(status == HttpStatusCode.TooManyRequests ? "ograniczenie liczby zapytań" : "błąd serwera")} (HTTP {(int)status}) - notowania ze źródła zapasowego.",
            null, status);

    /// <summary>
    /// Meta starsza od ostatniej świecy o więcej niż tyle oznacza, że Yahoo przestało ją aktualizować
    /// (np. SMSN.L: regularMarketPrice z 07.2022, a świece dzienne bieżące).
    /// </summary>
    private static readonly TimeSpan StaleMetaThreshold = TimeSpan.FromDays(3);

    /// <summary>
    /// Kurs z odpowiedzi spark/chart: z meta, a gdy meta jest nieaktualna albo nie ma w niej ceny - z ostatniej świecy
    /// (poprzednie zamknięcie z przedostatniej, jeśli jest).
    /// </summary>
    internal static (QuoteResult? Quote, bool StaleMeta) ParseResponse(JsonElement response)
    {
        if (!response.TryGetProperty("meta", out var meta))
        {
            return (null, false);
        }

        var quote = ParseMeta(meta);
        var (currency, divisor) = Currencies.ToMajor(Str(meta, "currency"));
        var bars = Bars(response, divisor);
        if (bars.Count == 0 || (quote is not null && !(quote.MarketTimeUtc is { } metaTime && bars[^1].TimeUtc - metaTime > StaleMetaThreshold)))
        {
            return (quote, false);
        }

        var symbol = Str(meta, "symbol");
        if (symbol is null)
        {
            return (null, false);
        }

        var last = bars[^1];
        return (new QuoteResult(symbol, last.Close, bars.Count > 1 ? bars[^2].Close : null, last.High, last.Low, last.Volume, currency, last.TimeUtc,
            Str(meta, "longName") ?? Str(meta, "shortName"), Str(meta, "exchangeName"), Str(meta, "instrumentType")), true);
    }

    private static List<(DateTime TimeUtc, decimal Close, decimal? High, decimal? Low, long? Volume, decimal? Open)> Bars(JsonElement response, decimal divisor)
    {
        var bars = new List<(DateTime, decimal, decimal?, decimal?, long?, decimal?)>();
        if (!response.TryGetProperty("timestamp", out var ts) || ts.ValueKind != JsonValueKind.Array
            || !response.TryGetProperty("indicators", out var indicators) || !indicators.TryGetProperty("quote", out var quotes)
            || quotes.ValueKind != JsonValueKind.Array || quotes.GetArrayLength() == 0
            || !quotes[0].TryGetProperty("close", out var closes) || closes.ValueKind != JsonValueKind.Array)
        {
            return bars;
        }

        quotes[0].TryGetProperty("high", out var highs);
        quotes[0].TryGetProperty("low", out var lows);
        quotes[0].TryGetProperty("volume", out var volumes);
        quotes[0].TryGetProperty("open", out var opens);
        for (var i = 0; i < Math.Min(ts.GetArrayLength(), closes.GetArrayLength()); i++)
        {
            if (!ts[i].TryGetInt64(out var unix) || closes[i].ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            bool Has(JsonElement arr) => arr.ValueKind == JsonValueKind.Array && i < arr.GetArrayLength() && arr[i].ValueKind == JsonValueKind.Number;
            bars.Add((DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime, closes[i].GetDecimal() / divisor,
                Has(highs) ? highs[i].GetDecimal() / divisor : null, Has(lows) ? lows[i].GetDecimal() / divisor : null,
                Has(volumes) && volumes[i].TryGetInt64(out var volume) ? volume : null, Has(opens) ? opens[i].GetDecimal() / divisor : null));
        }

        return bars;
    }

    internal static QuoteResult? ParseMeta(JsonElement meta)
    {
        var symbol = Str(meta, "symbol");
        var price = Dec(meta, "regularMarketPrice");
        if (symbol is null || price is null)
        {
            return null;
        }

        var (currency, divisor) = Currencies.ToMajor(Str(meta, "currency"));
        DateTime? time = meta.TryGetProperty("regularMarketTime", out var t) && t.TryGetInt64(out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
            : null;
        var previous = Dec(meta, "chartPreviousClose") ?? Dec(meta, "previousClose");
        long? volume = meta.TryGetProperty("regularMarketVolume", out var v) && v.TryGetInt64(out var vol) ? vol : null;

        return new QuoteResult(
            symbol,
            price.Value / divisor,
            previous / divisor,
            Dec(meta, "regularMarketDayHigh") / divisor,
            Dec(meta, "regularMarketDayLow") / divisor,
            volume,
            currency,
            time,
            Str(meta, "longName") ?? Str(meta, "shortName"),
            Str(meta, "exchangeName"),
            Str(meta, "instrumentType"));
    }

    public async Task<IReadOnlyList<PriceBar>> GetHistoryAsync(string symbol, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var p1 = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var p2 = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?period1={p1}&period2={p2}&interval=1d&events=split";
        using var response = await GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseChart(doc.RootElement);
    }

    /// <summary>
    /// Parsuje historię. Ceny "close" Yahoo są skorygowane o splity - przywracamy ceny faktycznie notowane
    /// (mnożąc notowania sprzed splitu przez jego współczynnik), bo splity księgujemy jako osobne operacje.
    /// </summary>
    internal static IReadOnlyList<PriceBar> ParseChart(JsonElement root)
    {
        var result = root.GetProperty("chart").GetProperty("result");
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            return [];
        }

        var r = result[0];
        var meta = r.GetProperty("meta");
        var (_, divisor) = Currencies.ToMajor(Str(meta, "currency"));
        var localDate = LocalDateOf(meta);
        if (!r.TryGetProperty("timestamp", out var ts) || ts.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var quote = r.GetProperty("indicators").GetProperty("quote")[0];
        var closes = quote.GetProperty("close");
        quote.TryGetProperty("open", out var opens);
        quote.TryGetProperty("high", out var highs);
        quote.TryGetProperty("low", out var lows);
        quote.TryGetProperty("volume", out var volumes);

        var splits = ParseSplits(r, localDate);
        var bars = new List<PriceBar>();
        for (var i = 0; i < ts.GetArrayLength(); i++)
        {
            if (!ts[i].TryGetInt64(out var unix) || closes[i].ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            var date = localDate(unix);
            var factor = splits.Where(s => date < s.Date).Aggregate(1m, (acc, s) => acc * s.Ratio);
            decimal? At(JsonElement arr) => arr.ValueKind == JsonValueKind.Array && arr[i].ValueKind == JsonValueKind.Number
                ? Math.Round(arr[i].GetDecimal() * factor / divisor, 6)
                : null;

            bars.Add(new PriceBar(date, At(closes)!.Value, At(opens), At(highs), At(lows),
                volumes.ValueKind == JsonValueKind.Array && volumes[i].ValueKind == JsonValueKind.Number ? volumes[i].GetInt64() : null));
        }

        return bars.GroupBy(b => b.Date).Select(g => g.Last()).OrderBy(b => b.Date).ToList();
    }

    /// <summary>
    /// Data świecy w strefie giełdy. gmtoffset to przesunięcie strefy giełdy w chwili zapytania - świece z drugiej pory roku przeliczamy
    /// przez strefę giełdy, a gmtoffset zostaje tylko zapasem, gdy strefy nie da się odnaleźć.
    /// </summary>
    private static Func<long, DateOnly> LocalDateOf(JsonElement meta)
    {
        var offset = meta.TryGetProperty("gmtoffset", out var g) && g.TryGetInt32(out var go) ? go : 0;
        var zone = Str(meta, "exchangeTimezoneName") is { } zoneName && TimeZoneInfo.TryFindSystemTimeZoneById(zoneName, out var z) ? z : null;
        return unix => DateOnly.FromDateTime(zone is null
            ? DateTimeOffset.FromUnixTimeSeconds(unix + offset).UtcDateTime
            : TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime, zone));
    }

    private static List<StockSplit> ParseSplits(JsonElement result, Func<long, DateOnly> localDate)
    {
        var splits = new List<StockSplit>();
        if (result.TryGetProperty("events", out var events) && events.TryGetProperty("splits", out var sp) && sp.ValueKind == JsonValueKind.Object)
        {
            foreach (var s in sp.EnumerateObject())
            {
                var date = s.Value.TryGetProperty("date", out var d) && d.TryGetInt64(out var du)
                    ? localDate(du)
                    : default;
                var num = Dec(s.Value, "numerator") ?? 1;
                var den = Dec(s.Value, "denominator") ?? 1;
                if (date != default && num > 0 && den > 0)
                {
                    splits.Add(new StockSplit { Date = date, Ratio = num / den });
                }
            }
        }

        return splits.OrderBy(s => s.Date).ToList();
    }

    public async Task<IReadOnlyList<StockSplit>> GetSplitsAsync(string symbol, DateOnly from, CancellationToken ct = default)
    {
        var p1 = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        var p2 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?period1={p1}&period2={p2}&interval=1mo&events=split";
        using var response = await GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var result = doc.RootElement.GetProperty("chart").GetProperty("result");
        return result.ValueKind == JsonValueKind.Array && result.GetArrayLength() > 0
            ? ParseSplits(result[0], LocalDateOf(result[0].GetProperty("meta")))
            : [];
    }

    /// <summary>Świece 5-minutowe dnia notowań - zbiorcze notowania (spark) zwracają tylko sesję regularną, a includePrePost dokłada fazy przed i po sesji.</summary>
    private const string DayQuery = "range=1d&interval=5m&includePrePost=true";

    /// <summary>
    /// Świece 30-minutowe z 5 ostatnich sesji (sesja regularna). chartPreviousClose tego zakresu bywa zamknięciem pierwszej sesji zamiast
    /// sesji przed nią (GPW, Tokio) - kurs sprzed tygodnia poprawia serwis z historii dziennej (stąd dzień pierwszej sesji w serii).
    /// </summary>
    private const string WeekQuery = "range=5d&interval=30m";

    public async Task<ExtendedQuote?> GetExtendedHoursQuoteAsync(string symbol, CancellationToken ct = default)
    {
        using var doc = await IntradayChartAsync(symbol, DayQuery, ct);
        return doc is null ? null : ParseExtendedHours(doc.RootElement, symbol);
    }

    public async Task<IntradaySeries?> GetIntradayAsync(string symbol, IntradayRange range, CancellationToken ct = default)
    {
        using var doc = await IntradayChartAsync(symbol, range == IntradayRange.Week ? WeekQuery : DayQuery, ct);
        return doc is null ? null : ParseIntraday(doc.RootElement);
    }

    /// <summary>Wykres z ciągu dnia (<paramref name="query"/>: zakres i interwał świec); null - Yahoo nie zna symbolu.</summary>
    private async Task<JsonDocument?> IntradayChartAsync(string symbol, string query, CancellationToken ct)
    {
        var url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?{query}";
        using var response = await GetAsync(url, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    /// <summary>
    /// Wykres „1D” albo „1T”: świece (zamknięcie oraz otwarcie, maksimum i minimum, gdy są) z fazą (przed sesją, sesja, po sesji - według
    /// meta.currentTradingPeriod, tylko gdy walor ma notowania pozasesyjne), zamknięcie przed pierwszą sesją, waluta (pensy londyńskie
    /// przeliczone na funty) i dzień pierwszej świecy w strefie giełdy (jak daty historii dziennej); null - brak świec.
    /// </summary>
    internal static IntradaySeries? ParseIntraday(JsonElement root)
    {
        var result = root.GetProperty("chart").GetProperty("result");
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0 || !result[0].TryGetProperty("meta", out var meta))
        {
            return null;
        }

        var (currency, divisor) = Currencies.ToMajor(Str(meta, "currency"));
        var bars = Bars(result[0], divisor);
        if (bars.Count == 0)
        {
            return null;
        }

        (long Start, long End)? pre = null, post = null;
        if (meta.TryGetProperty("hasPrePostMarketData", out var has) && has.ValueKind == JsonValueKind.True
            && meta.TryGetProperty("currentTradingPeriod", out var periods))
        {
            (pre, post) = (Window(periods, "pre"), Window(periods, "post"));
        }

        ExtendedSession? Phase(DateTime timeUtc)
        {
            var unix = new DateTimeOffset(timeUtc, TimeSpan.Zero).ToUnixTimeSeconds();
            return post is { } a && unix >= a.Start && unix < a.End ? ExtendedSession.AfterHours
                : pre is { } b && unix >= b.Start && unix < b.End ? ExtendedSession.PreMarket
                : null;
        }

        static decimal? Round(decimal? value) => value is { } v ? Math.Round(v, 6) : null;
        return new IntradaySeries(bars.Select(b => new IntradayPoint(b.TimeUtc, Math.Round(b.Close, 6), Phase(b.TimeUtc), Round(b.Open), Round(b.High), Round(b.Low)))
            .ToList(), (Dec(meta, "chartPreviousClose") ?? Dec(meta, "previousClose")) / divisor, currency,
            LocalDateOf(meta)(new DateTimeOffset(bars[0].TimeUtc, TimeSpan.Zero).ToUnixTimeSeconds()));
    }

    /// <summary>Okno fazy dnia notowań z meta.currentTradingPeriod (czasy uniksowe); null - brak takiej fazy.</summary>
    private static (long Start, long End)? Window(JsonElement periods, string name) =>
        periods.TryGetProperty(name, out var p) && p.TryGetProperty("start", out var s) && s.TryGetInt64(out var start)
        && p.TryGetProperty("end", out var e) && e.TryGetInt64(out var end)
            ? (start, end)
            : null;

    /// <summary>
    /// Ostatnia świeca z ceną w oknie „pre” albo „post” bieżącego dnia notowań - te same świece i fazy co na wykresie „1D”
    /// (<see cref="ParseIntraday"/>, świece z sesji regularnej pominięte) - albo null, gdy walor nie ma notowań pozasesyjnych
    /// (hasPrePostMarketData), w tej fazie nie było transakcji albo odpowiedź nie ma meta lub świec.
    /// </summary>
    internal static ExtendedQuote? ParseExtendedHours(JsonElement root, string symbol) =>
        ParseIntraday(root)?.Points.LastOrDefault(p => p.Session is not null) is { Session: { } session } point
            ? new ExtendedQuote(symbol, session, point.Price, point.TimeUtc)
            : null;

    public async Task<InstrumentProfile?> GetProfileAsync(string symbol, CancellationToken ct = default)
    {
        // Wyszukiwarka zwraca sektor i branżę spółki bez autoryzacji (quoteSummary/assetProfile wymaga ciasteczka i „crumb”).
        var url = $"https://query1.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(symbol)}&quotesCount=5&newsCount=0&listsCount=0";
        using var response = await GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return ParseProfile(doc.RootElement, symbol);
    }

    /// <summary>Sektor i branża z wyniku wyszukiwania o dokładnie tym symbolu (inne trafienia - np. ETF o podobnej nazwie - pomijane).</summary>
    internal static InstrumentProfile? ParseProfile(JsonElement root, string symbol)
    {
        if (!root.TryGetProperty("quotes", out var quotes) || quotes.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var q in quotes.EnumerateArray())
        {
            if (!string.Equals(Str(q, "symbol"), symbol, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sector = Str(q, "sector") ?? Str(q, "sectorDisp");
            var industry = Str(q, "industry") ?? Str(q, "industryDisp");
            return sector is null && industry is null ? null : new InstrumentProfile(sector, industry);
        }

        return null;
    }

    public async Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, CancellationToken ct = default)
    {
        var url = $"https://query1.finance.yahoo.com/v1/finance/search?q={Uri.EscapeDataString(query)}&quotesCount=15&newsCount=0&listsCount=0";
        using var response = await GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var list = new List<SymbolSearchResult>();
        if (!doc.RootElement.TryGetProperty("quotes", out var quotes))
        {
            return list;
        }

        foreach (var q in quotes.EnumerateArray())
        {
            var symbol = Str(q, "symbol");
            if (symbol is null)
            {
                continue;
            }

            list.Add(new SymbolSearchResult(symbol, Str(q, "longname") ?? Str(q, "shortname") ?? symbol, Str(q, "exchange"),
                Str(q, "quoteType"), Str(q, "exchDisp")));
        }

        return list;
    }


    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Dec(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;
}
