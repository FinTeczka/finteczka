using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Market;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.MarketData;

/// <summary>
/// Wydarzenia spółek z Yahoo Finance: historia dywidend z wykresu (bez autoryzacji) oraz kalendarz spółki - termin wyników z prognozami
/// analityków, dzień bez prawa do dywidendy i dzień wypłaty (quoteSummary). Kalendarz wymaga ciasteczka sesji i żetonu („crumb”): pobierane
/// raz na kilka godzin i ponawiane po odmowie. Interfejs nieoficjalny - gdy przestanie odpowiadać, zostaje sama historia dywidend.
/// </summary>
public sealed class YahooCorporateCalendarProvider(HttpClient http, ILogger<YahooCorporateCalendarProvider> logger, TimeProvider? time = null)
    : ICorporateCalendarProvider
{
    /// <summary>Teraz według zegara aplikacji (TimeProvider - w testach ustawiany), nie systemowego.</summary>
    private DateTime UtcNow => (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public const string HttpClientName = "yahoo-calendar";

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (string Cookie, string Crumb, DateTime AtUtc)? _session;
    /// <summary>Nieudane otwarcie sesji - kolejna próba dopiero po chwili, a nie przy każdym walorze przebiegu (dwa zapytania na walor).</summary>
    private static DateTime _sessionFailedAtUtc = DateTime.MinValue;
    private static readonly TimeSpan SessionRetry = TimeSpan.FromMinutes(15);

    public string? Name => "Yahoo Finance";

    public async Task<CorporateEvents?> GetAsync(string quoteSymbol, CancellationToken ct = default)
    {
        var dividends = await DividendsAsync(quoteSymbol, ct);
        var calendar = await CalendarAsync(quoteSymbol, ct);
        if (dividends is null && calendar is null)
        {
            return null;
        }

        return (calendar ?? new CorporateEvents()) with { Dividends = dividends ?? [], UpdatedAtUtc = UtcNow };
    }

    /// <summary>
    /// Skład funduszu z modułu „topHoldings”: akcje (z uprzywilejowanymi), obligacje (z zamiennymi), gotówka i inne - przeliczone do 100%.
    /// Fundusz bez podziału, którego kategoria wskazuje surowce albo metale szlachetne, to w całości surowce.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, decimal>?> GetFundCompositionAsync(string quoteSymbol, CancellationToken ct = default)
    {
        if (await FundModulesAsync(quoteSymbol, ct) is not { } root)
        {
            return null;
        }

        var parts = new Dictionary<string, decimal>
        {
            ["Stock"] = Position(root, "stockPosition") + Position(root, "preferredPosition"),
            ["Bond"] = Position(root, "bondPosition") + Position(root, "convertiblePosition"),
            ["Cash"] = Position(root, "cashPosition"),
            ["Other"] = Position(root, "otherPosition"),
        };
        var total = parts.Values.Sum();
        if (total <= 0)
        {
            var category = root.TryGetProperty("fundProfile", out var profile) && profile.TryGetProperty("categoryName", out var name)
                           && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty;
            return category.Contains("Commodit", StringComparison.OrdinalIgnoreCase) || category.Contains("Precious", StringComparison.OrdinalIgnoreCase)
                ? new Dictionary<string, decimal> { ["Commodity"] = 100m }
                : null;
        }

        // Zaokrąglenie do pełnych procentów; różnica do 100 trafia do największego składnika.
        var rounded = parts.Where(p => p.Value / total >= 0.005m).ToDictionary(p => p.Key, p => Math.Round(p.Value / total * 100m, 0));
        var largest = rounded.MaxBy(p => p.Value).Key;
        rounded[largest] += 100m - rounded.Values.Sum();
        return rounded;
    }

    /// <summary>
    /// Skład funduszu z modułu „topHoldings”, gdy emitent nie udostępnia pełnej listy pozycji: sektory części akcyjnej (przeliczone na udział
    /// w całym funduszu), obligacje i gotówka jako osobne „sektory”, klasy aktywów i dziesięć największych pozycji. Krajów źródło nie podaje.
    /// </summary>
    public async Task<FundProfile?> GetFundBreakdownAsync(string quoteSymbol, CancellationToken ct = default)
    {
        if (await FundModulesAsync(quoteSymbol, ct) is not { } root || !root.TryGetProperty("topHoldings", out var holdings)
            || holdings.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var stock = Position(root, "stockPosition") + Position(root, "preferredPosition");
        var bond = Position(root, "bondPosition") + Position(root, "convertiblePosition");
        var cash = Position(root, "cashPosition") + Position(root, "otherPosition");
        var sectorWeights = new Dictionary<string, decimal>(StringComparer.Ordinal);
        if (holdings.TryGetProperty("sectorWeightings", out var weightings) && weightings.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in weightings.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).SelectMany(e => e.EnumerateObject()))
            {
                if (Raw(entry.Value) is > 0 and var weight)
                {
                    var sector = Domain.Instruments.InstrumentSectors.ToPolish(entry.Name);
                    sectorWeights[sector] = sectorWeights.GetValueOrDefault(sector) + weight;
                }
            }
        }

        var top = new List<FundPosition>();
        if (holdings.TryGetProperty("holdings", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var name = Text(item, "holdingName") ?? Text(item, "symbol");
                if (name is not null && Raw(item, "holdingPercent") is > 0 and var weight)
                {
                    top.Add(new FundPosition(name, Math.Round(weight, 6)) { Ticker = Text(item, "symbol") });
                }
            }
        }

        if (sectorWeights.Count == 0 && top.Count == 0 && stock + bond <= 0)
        {
            return null;
        }

        // Sektory dotyczą części akcyjnej: bez podanego udziału akcji przyjmuje się fundusz akcyjny.
        var equityShare = stock > 0 ? Math.Min(1m, stock) : bond > 0 ? 0m : 1m;
        var sectorTotal = sectorWeights.Values.Sum();
        var sectors = sectorTotal > 0
            ? sectorWeights.ToDictionary(p => p.Key, p => Math.Round(p.Value / sectorTotal * equityShare, 4))
            : new Dictionary<string, decimal>();
        sectors[FundProfile.BondSector] = Math.Round(Math.Min(1m, bond), 4);
        sectors[FundProfile.CashSector] = Math.Round(Math.Min(1m, cash), 4);

        var classes = new Dictionary<string, decimal>
        {
            [nameof(FundAssetClass.Stock)] = Math.Round(stock, 4), [nameof(FundAssetClass.Bond)] = Math.Round(bond, 4), [nameof(FundAssetClass.Cash)] = Math.Round(cash, 4),
        };
        return new FundProfile
        {
            Source = "Yahoo",
            UpdatedAtUtc = UtcNow,
            Sectors = sectors.Where(p => p.Value > 0).OrderByDescending(p => p.Value).ToDictionary(p => p.Key, p => p.Value),
            Classes = classes.Where(p => p.Value > 0).ToDictionary(p => p.Key, p => p.Value),
            Top = top,
        };
    }

    private static decimal Position(JsonElement root, string name) =>
        root.TryGetProperty("topHoldings", out var holdings) && holdings.ValueKind == JsonValueKind.Object ? Math.Max(0m, Raw(holdings, name) ?? 0m) : 0m;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    /// <summary>Moduły „topHoldings” i „fundProfile” funduszu (quoteSummary); null - źródło nie zna funduszu albo nie odpowiada.</summary>
    private async Task<JsonElement?> FundModulesAsync(string quoteSymbol, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (await SessionAsync(ct) is not { } session)
            {
                return null;
            }

            var url = $"https://query2.finance.yahoo.com/v10/finance/quoteSummary/{Uri.EscapeDataString(quoteSymbol)}?modules=topHoldings%2CfundProfile"
                      + $"&crumb={Uri.EscapeDataString(session.Crumb)}";
            using var document = await GetJsonAsync(url, session.Cookie, ct, onUnauthorized: () => _session = null);
            if (document is null)
            {
                if (_session is null)
                {
                    continue;
                }

                return null;
            }

            if (!document.RootElement.TryGetProperty("quoteSummary", out var summary) || !summary.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
            {
                return null;
            }

            return result[0].Clone();
        }

        return null;
    }

    /// <summary>Dywidendy na akcję z dwóch lat (dzień „ex”); pusta lista - walor bez dywidend, null - brak odpowiedzi.</summary>
    private async Task<IReadOnlyList<DividendPayment>?> DividendsAsync(string symbol, CancellationToken ct)
    {
        var url = $"https://query2.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?range=2y&interval=3mo&events=div";
        using var document = await GetJsonAsync(url, null, ct);
        return document is null ? null : ParseDividends(document.RootElement);
    }

    /// <summary>
    /// Dywidendy z wykresu (<c>chart.result[0].events.dividends</c>) w walucie głównej: Yahoo podaje je w jednostce notowań
    /// (<c>meta.currency</c>) - spółki z Londynu w pensach (GBp), więc kwoty dzieli się jak kursy (Opis.txt pkt 84).
    /// Pusta lista - walor bez dywidend, null - odpowiedź bez wyniku.
    /// </summary>
    internal static IReadOnlyList<DividendPayment>? ParseDividends(JsonElement root)
    {
        if (!root.TryGetProperty("chart", out var chart) || !chart.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            return null;
        }

        if (!result[0].TryGetProperty("events", out var events) || !events.TryGetProperty("dividends", out var items) || items.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var divisor = Currencies.ToMajor(result[0].TryGetProperty("meta", out var meta) && meta.TryGetProperty("currency", out var currency)
            && currency.ValueKind == JsonValueKind.String ? currency.GetString() : null).Divisor;
        return items.EnumerateObject()
            .Select(p => (Date: Number(p.Value, "date"), Amount: Number(p.Value, "amount")))
            .Where(d => d.Date is not null && d.Amount is > 0)
            .Select(d => new DividendPayment(Day(d.Date!.Value), d.Amount!.Value / divisor))
            .OrderBy(d => d.ExDate)
            .ToList();
    }

    private async Task<CorporateEvents?> CalendarAsync(string symbol, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var session = await SessionAsync(ct);
            if (session is null)
            {
                return null;
            }

            var url = $"https://query2.finance.yahoo.com/v10/finance/quoteSummary/{Uri.EscapeDataString(symbol)}?modules=calendarEvents%2CsummaryDetail%2CfinancialData"
                      + $"&crumb={Uri.EscapeDataString(session.Value.Crumb)}";
            using var document = await GetJsonAsync(url, session.Value.Cookie, ct, onUnauthorized: () => _session = null);
            if (document is null)
            {
                if (_session is null)
                {
                    continue; // sesja wygasła - jedna ponowna próba z nową
                }

                return null;
            }

            if (!document.RootElement.TryGetProperty("quoteSummary", out var summary) || !summary.TryGetProperty("result", out var result)
                || result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
            {
                return null;
            }

            return ParseCalendar(result[0]);
        }

        return null;
    }

    /// <summary>
    /// Odczyt wydarzeń spółki i przewidywań cen docelowych analityków z modułów <c>calendarEvents</c>, <c>summaryDetail</c> i <c>financialData</c>.
    /// Kwoty z walut podrzędnych (np. GBp - pensy w Londynie) przeliczane są przez <see cref="Currencies.ToMajor"/> na walutę główną.
    /// </summary>
    internal static CorporateEvents ParseCalendar(JsonElement root)
    {
        var events = new CorporateEvents();
        if (root.TryGetProperty("calendarEvents", out var calendar) && calendar.ValueKind == JsonValueKind.Object)
        {
            if (calendar.TryGetProperty("earnings", out var earnings) && earnings.ValueKind == JsonValueKind.Object)
            {
                var date = earnings.TryGetProperty("earningsDate", out var dates) && dates.ValueKind == JsonValueKind.Array && dates.GetArrayLength() > 0
                    ? Raw(dates[0]) : null;
                events = events with
                {
                    EarningsDate = date is { } d ? Day(d) : null,
                    EarningsEstimated = earnings.TryGetProperty("isEarningsDateEstimate", out var estimate) && estimate.ValueKind == JsonValueKind.True,
                    EpsEstimate = Raw(earnings, "earningsAverage"),
                    EpsLow = Raw(earnings, "earningsLow"),
                    EpsHigh = Raw(earnings, "earningsHigh"),
                    RevenueEstimate = Raw(earnings, "revenueAverage"),
                };
            }

            events = events with
            {
                ExDividendDate = Raw(calendar, "exDividendDate") is { } ex ? Day(ex) : null,
                DividendPayDate = Raw(calendar, "dividendDate") is { } pay ? Day(pay) : null,
            };
        }

        var divisor = 1m;
        string? majorCurrency = null;
        if (root.TryGetProperty("summaryDetail", out var detail) && detail.ValueKind == JsonValueKind.Object)
        {
            var quoteCurrency = Text(detail, "currency");
            if (!string.IsNullOrWhiteSpace(quoteCurrency))
            {
                var major = Currencies.ToMajor(quoteCurrency);
                divisor = major.Divisor;
                majorCurrency = major.Currency;
            }

            events = events with { DividendRate = Raw(detail, "dividendRate") is > 0 and var rate ? rate / divisor : null };
        }

        if (root.TryGetProperty("financialData", out var fin) && fin.ValueKind == JsonValueKind.Object)
        {
            // Bez waluty notowań w summaryDetail waluta cen docelowych zostaje nieznana: financialCurrency to waluta sprawozdań spółki
            // (np. TWD albo EUR przy notowaniu w USD), a ceny docelowe są w walucie notowań.
            static decimal? Target(JsonElement node, string name, decimal div) =>
                Raw(node, name) is > 0 and var v ? Math.Round(v / div, 4) : null;

            var low = Target(fin, "targetLowPrice", divisor);
            var mean = Target(fin, "targetMeanPrice", divisor) ?? Target(fin, "targetMedianPrice", divisor);
            var high = Target(fin, "targetHighPrice", divisor);
            var count = Raw(fin, "numberOfAnalystOpinions") is > 0 and <= 10_000 and var n ? (int)Math.Round(n) : (int?)null;
            events = events with
            {
                AnalystTargetLow = low,
                AnalystTargetMean = mean,
                AnalystTargetHigh = high,
                AnalystCount = count,
                AnalystTargetCurrency = majorCurrency,
            };
        }

        return events;
    }

    /// <summary>Ciasteczko i żeton sesji Yahoo - wspólne dla wszystkich zapytań, odnawiane co kilka godzin.</summary>
    private async Task<(string Cookie, string Crumb)?> SessionAsync(CancellationToken ct)
    {
        if (_session is { } current && UtcNow - current.AtUtc < SessionLifetime)
        {
            return (current.Cookie, current.Crumb);
        }

        await Gate.WaitAsync(ct);
        try
        {
            if (_session is { } fresh && UtcNow - fresh.AtUtc < SessionLifetime)
            {
                return (fresh.Cookie, fresh.Crumb);
            }

            if (UtcNow - _sessionFailedAtUtc < SessionRetry)
            {
                return null;
            }

            _sessionFailedAtUtc = UtcNow; // wyzerowane po udanym otwarciu niżej

            // Strona zwraca błąd 404, ale ustawia ciasteczko sesji, którego wymaga żeton.
            using var first = await http.GetAsync("https://fc.yahoo.com/", ct);
            var cookie = first.Headers.TryGetValues("Set-Cookie", out var values)
                ? string.Join("; ", values.Select(v => v.Split(';')[0]).Where(v => v.Contains('=', StringComparison.Ordinal)))
                : string.Empty;
            if (cookie.Length == 0)
            {
                logger.LogInformation("Yahoo: brak ciasteczka sesji - kalendarz spółek niedostępny");
                return null;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://query2.finance.yahoo.com/v1/test/getcrumb");
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
            using var response = await http.SendAsync(request, ct);
            var crumb = response.IsSuccessStatusCode ? (await response.Content.ReadAsStringAsync(ct)).Trim() : string.Empty;
            if (crumb.Length is 0 or > 64 || crumb.Contains('<', StringComparison.Ordinal))
            {
                logger.LogInformation("Yahoo: brak żetonu sesji ({Status}) - kalendarz spółek niedostępny", (int)response.StatusCode);
                return null;
            }

            (_session, _sessionFailedAtUtc) = ((cookie, crumb, UtcNow), DateTime.MinValue);
            return (cookie, crumb);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Yahoo: sesja kalendarza spółek nieudana");
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Odpowiedź JSON albo null (brak waloru, odmowa, błąd sieci). Limit zapytań (429) przerywa całe odświeżanie - wyjątek.</summary>
    private async Task<JsonDocument?> GetJsonAsync(string url, string? cookie, CancellationToken ct, Action? onUnauthorized = null)
    {
        try
        {
            await Task.Delay(Pause, ct); // odstęp między zapytaniami - odświeżanie idzie walor po walorze
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (cookie is not null)
            {
                request.Headers.TryAddWithoutValidation("Cookie", cookie);
            }

            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException("Yahoo: limit zapytań (429).", null, response.StatusCode);
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                onUnauthorized?.Invoke();
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is JsonException or TaskCanceledException || ex is HttpRequestException { StatusCode: not HttpStatusCode.TooManyRequests })
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            logger.LogDebug(ex, "Yahoo: brak odpowiedzi dla {Url}", url);
            return null;
        }
    }

    private static decimal? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number : null;

    /// <summary>Wartość pola w postaci { "raw": liczba, "fmt": "…" }.</summary>
    private static decimal? Raw(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? Raw(value) : null;

    private static decimal? Raw(JsonElement value) => value.ValueKind == JsonValueKind.Object ? Number(value, "raw") : null;

    private static DateOnly Day(decimal unixSeconds) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeSeconds((long)unixSeconds).UtcDateTime);
}

/// <summary>Kalendarz spółek bez dostępu do sieci (notowania syntetyczne) - niczego nie zwraca.</summary>
public sealed class NoCorporateCalendarProvider : ICorporateCalendarProvider
{
    public Task<CorporateEvents?> GetAsync(string quoteSymbol, CancellationToken ct = default) => Task.FromResult<CorporateEvents?>(null);
}
