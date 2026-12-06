using System.Globalization;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;

namespace FinTeczka.Infrastructure.MarketData.Eulerpool;

/// <summary>Wyłączony dostawca danych analitycznych Eulerpool (tryb testowy / Synthetic).</summary>
public sealed class NoEulerpoolInsightsProvider : IEulerpoolInsightsProvider
{
    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => Task.FromResult(false);
    public Task<SourceFetch<CompanyInsights>> GetCompanyInsightsAsync(string isin, string? quoteSymbol, CancellationToken ct = default) =>
        Task.FromResult(new SourceFetch<CompanyInsights>(null));
    public Task<SourceFetch<MarketPulse>> GetMarketPulseAsync(DateOnly today, CancellationToken ct = default) =>
        Task.FromResult(new SourceFetch<MarketPulse>(null));
}

/// <summary>
/// Pobiera dane analityczne spółek (overview, AAQS, rating, ratios TTM, rachunek wyników, bilans, cashflow, zaskoczenia EPS,
/// rekomendacje analityków, insiderzy, akcjonariat) i puls rynku (Fear &amp; Greed, kalendarz makro) z darmowego API Eulerpool (/api/1/).
/// </summary>
public sealed class EulerpoolInsightsProvider(EulerpoolClient client, IAppClock clock) : IEulerpoolInsightsProvider
{
    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => client.IsEnabledAsync(ct);

    public async Task<SourceFetch<CompanyInsights>> GetCompanyInsightsAsync(string isin, string? quoteSymbol, CancellationToken ct = default)
    {
        if (!await client.IsEnabledAsync(ct))
        {
            return new(null);
        }

        var attempt = new Attempt();

        var id = Uri.EscapeDataString(isin.Trim().ToUpperInvariant());
        var overviewJson = await TryGetAsync($"equity/overview/{id}", attempt, ct);
        var aaqsJson = await TryGetAsync($"equity/aaqs/{id}", attempt, ct);
        var ratingJson = await TryGetAsync($"datasets/rating/{id}", attempt, ct);
        var ratiosJson = await TryGetAsync($"datasets/ratios/{id}", attempt, ct);
        var incomeJson = await TryGetAsync($"equity/incomestatement/{id}", attempt, ct);
        var balanceJson = await TryGetAsync($"equity/balancesheet/{id}", attempt, ct);
        var cashflowJson = await TryGetAsync($"equity/cashflowstatement/{id}", attempt, ct);
        var gradesJson = await TryGetAsync($"equity/analyst-grades/{id}", attempt, ct);
        var insidersJson = await TryGetAsync($"equity/insider-trades/{id}", attempt, ct);
        var ownersJson = await TryGetAsync($"equity/beneficial-ownership/{id}", attempt, ct);

        var overview = ParseOverview(overviewJson);
        var surpriseSymbol = !string.IsNullOrWhiteSpace(quoteSymbol) ? quoteSymbol.Trim() : ExtractTicker(overviewJson);
        var surprisesJson = !string.IsNullOrWhiteSpace(surpriseSymbol)
            ? await TryGetAsync($"calendar/earnings-surprises/{Uri.EscapeDataString(surpriseSymbol)}", attempt, ct)
            : null;

        var bundle = new CompanyInsights
        {
            Isin = isin.Trim().ToUpperInvariant(),
            Symbol = surpriseSymbol,
            FetchedAtUtc = clock.UtcNow,
            Version = CompanyInsights.CurrentVersion,
            Overview = overview,
            Aaqs = ParseAaqs(aaqsJson),
            Rating = ParseRating(ratingJson),
            Ratios = ParseRatios(ratiosJson),
            Annuals = MergeAnnuals(incomeJson, balanceJson, cashflowJson),
            Surprises = ParseSurprises(surprisesJson),
            AnalystGrades = ParseAnalystGrades(gradesJson),
            InsiderTrades = ParseInsiderTrades(insidersJson),
            BeneficialOwners = ParseBeneficialOwners(ownersJson),
        };
        return new(bundle.HasAnyData ? bundle : null, attempt.Error);
    }

    public async Task<SourceFetch<MarketPulse>> GetMarketPulseAsync(DateOnly today, CancellationToken ct = default)
    {
        if (!await client.IsEnabledAsync(ct))
        {
            return new(null);
        }

        var attempt = new Attempt();

        var fgJson = await TryGetAsync("alternative/fear-and-greed", attempt, ct);
        var ecoJson = await TryGetAsync("calendar/economic-calendar", attempt, ct);
        var (fg, history) = ParseFearGreed(fgJson, today);
        var events = ParseEconomicCalendar(ecoJson, today);
        var pulse = new MarketPulse
        {
            FetchedAtUtc = clock.UtcNow,
            FearGreed = fg,
            History = history,
            EconomicEvents = events,
        };
        return new(pulse.HasAnyData ? pulse : null, attempt.Error);
    }

    /// <summary>Pierwszy błąd zapytań jednego pobrania - trafia do wyniku obok tego, co udało się pobrać.</summary>
    private sealed class Attempt
    {
        public Exception? Error { get; set; }
    }

    /// <summary>
    /// Treść odpowiedzi albo null: źródło nie zna zasobu (bez błędu) albo zapytanie się nie udało - sieć, błąd serwera, treść, która nie jest
    /// JSON-em (z błędem w <paramref name="attempt"/>). Odrzucony klucz i wyczerpany limit przerywają całe pobranie.
    /// </summary>
    private async Task<byte[]?> TryGetAsync(string path, Attempt attempt, CancellationToken ct)
    {
        try
        {
            var body = await client.GetAsync(path, ct);
            if (body is not null)
            {
                using var document = JsonDocument.Parse(body); // np. strona błędu pośrednika z kodem 200
            }

            return body;
        }
        catch (Exception ex) when (ex is not (ApiQuotaExhaustedException or ApiKeyRejectedException) && !ct.IsCancellationRequested)
        {
            attempt.Error ??= ex;
            return null;
        }
    }

    /// <summary>Dokument odpowiedzi do odczytu; treść, która nie jest JSON-em, to brak danych.</summary>
    private static JsonDocument? Document(byte[]? json)
    {
        if (json is null)
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // --- Parsowanie odpowiedzi (publiczne / internal dla testów jednostkowych) ---

    private static string? ExtractTicker(byte[]? overviewJson)
    {
        using var doc = Document(overviewJson);
        if (doc is null) return null;
        return doc.RootElement.ValueKind == JsonValueKind.Object ? EulerpoolClient.Text(doc.RootElement, "ticker") : null;
    }

    public static CompanyOverviewInfo? ParseOverview(byte[]? json)
    {
        using var doc = Document(json);
        if (doc is null) return null;
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object) return null;

        // Stopa dywidendy przychodzi w procentach (Coca-Cola 2,19, Apple 0,3, Orlen 6,56), kapitalizacja - w milionach waluty spółki
        // (pomiar skryptem tools/eulerpool-jednostki.sh, 1.12.2026). Bez przeliczania; wartości spoza rozsądnego zakresu są pomijane.
        var divRaw = EulerpoolClient.Number(r, "dividendYield");
        decimal? divPct = divRaw is >= 0m and < 50m ? Math.Round(divRaw.Value, 2) : null;

        return new CompanyOverviewInfo(
            EulerpoolClient.Text(r, "currency"),
            Round2(EulerpoolClient.Number(r, "pe")),
            Round2(EulerpoolClient.Number(r, "ps")),
            divPct,
            EulerpoolClient.Number(r, "marketCap"),
            Round2(EulerpoolClient.Number(r, "week52Low")),
            Round2(EulerpoolClient.Number(r, "week52High")),
            Round2(EulerpoolClient.Number(r, "fairValueIncome")),
            Round2(EulerpoolClient.Number(r, "fairValueRevenue")),
            ToInt(EulerpoolClient.Number(r, "aaqs")),
            ToInt(EulerpoolClient.Number(r, "employees")),
            EulerpoolClient.Date(r, "ipo"),
            EulerpoolClient.Text(r, "industry"),
            EulerpoolClient.Text(r, "description"));
    }

    public static CompanyAaqsInfo? ParseAaqs(byte[]? json)
    {
        using var doc = Document(json);
        if (doc is null) return null;
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object || ToInt(EulerpoolClient.Number(r, "score")) is not { } score) return null;

        return new CompanyAaqsInfo(
            score,
            FractionToPct(EulerpoolClient.Number(r, "revenueGrowth10Y")),
            FractionToPct(EulerpoolClient.Number(r, "revenueGrowth3Y")),
            FractionToPct(EulerpoolClient.Number(r, "ebitGrowth10Y")),
            FractionToPct(EulerpoolClient.Number(r, "ebitGrowth3Y")),
            ToInt(EulerpoolClient.Number(r, "profitContinuity10Y")),
            FractionToPct(EulerpoolClient.Number(r, "ebitMaxDrawdown10Y")),
            Round2(EulerpoolClient.Number(r, "netDebtToEBIT")),
            FractionToPct(EulerpoolClient.Number(r, "returnOnEquity")),
            FractionToPct(EulerpoolClient.Number(r, "roce")),
            FractionToPct(EulerpoolClient.Number(r, "expectedReturn")));
    }

    public static CompanyRatingInfo? ParseRating(byte[]? json)
    {
        using var doc = Document(json);
        if (doc is null) return null;
        var r = FirstDatasetItem(doc.RootElement);
        if (r is null || EulerpoolClient.Text(r.Value, "rating") is not { } grade) return null;

        return new CompanyRatingInfo(
            EulerpoolClient.Date(r.Value, "date"),
            grade,
            ToInt(EulerpoolClient.Number(r.Value, "priceToEarningsScore")),
            ToInt(EulerpoolClient.Number(r.Value, "priceToBookScore")),
            ToInt(EulerpoolClient.Number(r.Value, "debtToEquityScore")),
            ToInt(EulerpoolClient.Number(r.Value, "returnOnEquityScore")),
            ToInt(EulerpoolClient.Number(r.Value, "returnOnAssetsScore")),
            ToInt(EulerpoolClient.Number(r.Value, "discountedCashFlowScore")));
    }

    public static CompanyRatiosInfo? ParseRatios(byte[]? json)
    {
        using var doc = Document(json);
        if (doc is null) return null;
        var asOf = doc.RootElement.ValueKind == JsonValueKind.Object ? EulerpoolClient.Date(doc.RootElement, "as_of") : null;
        var r = FirstDatasetItem(doc.RootElement);
        if (r is null) return null;

        return new CompanyRatiosInfo(
            asOf,
            FractionToPct(EulerpoolClient.Number(r.Value, "grossProfitMarginTTM")),
            FractionToPct(EulerpoolClient.Number(r.Value, "ebitMarginTTM")),
            FractionToPct(EulerpoolClient.Number(r.Value, "ebitdaMarginTTM")),
            FractionToPct(EulerpoolClient.Number(r.Value, "netProfitMarginTTM")),
            Round2(EulerpoolClient.Number(r.Value, "currentRatioTTM")),
            Round2(EulerpoolClient.Number(r.Value, "quickRatioTTM")),
            Round2(EulerpoolClient.Number(r.Value, "cashRatioTTM")),
            Round2(EulerpoolClient.Number(r.Value, "cashPerShareTTM")),
            Round2(EulerpoolClient.Number(r.Value, "assetTurnoverTTM")),
            Round2(EulerpoolClient.Number(r.Value, "debtToEquityRatioTTM") ?? EulerpoolClient.Number(r.Value, "debtEquityRatioTTM")),
            FractionToPct(EulerpoolClient.Number(r.Value, "returnOnEquityTTM")),
            FractionToPct(EulerpoolClient.Number(r.Value, "returnOnAssetsTTM")),
            Round2(EulerpoolClient.Number(r.Value, "freeCashFlowPerShareTTM")));
    }

    public static IReadOnlyList<AnnualFinancialRow> MergeAnnuals(byte[]? incomeJson, byte[]? balanceJson, byte[]? cashflowJson, int maxYears = 10)
    {
        var byYear = new Dictionary<int, AnnualBuilder>();

        AnnualBuilder GetOrCreate(DateOnly period)
        {
            if (!byYear.TryGetValue(period.Year, out var b))
            {
                byYear[period.Year] = b = new AnnualBuilder(period.Year, period);
            }
            else if (period > b.Period)
            {
                b.Period = period;
            }

            return b;
        }

        foreach (var row in SafeRows(incomeJson))
        {
            if (EulerpoolClient.Date(row, "period") is not { } period) continue;
            var b = GetOrCreate(period);
            b.Revenue = EulerpoolClient.Number(row, "revenue");
            b.GrossIncome = EulerpoolClient.Number(row, "grossIncome");
            b.Ebit = EulerpoolClient.Number(row, "ebit");
            b.NetIncome = EulerpoolClient.Number(row, "netIncome");
            b.DilutedEps = EulerpoolClient.Number(row, "diluted_eps");
        }

        foreach (var row in SafeRows(balanceJson))
        {
            if (EulerpoolClient.Date(row, "period") is not { } period) continue;
            var b = GetOrCreate(period);
            b.Cash = EulerpoolClient.Number(row, "cashShortTermInvestments");
            b.Equity = EulerpoolClient.Number(row, "equity") ?? EulerpoolClient.Number(row, "totalEquity");
            b.TotalAssets = EulerpoolClient.Number(row, "allAssets") ?? EulerpoolClient.Number(row, "assets");
            var fixedLiab = EulerpoolClient.Number(row, "fixedLiabilities");
            var curDebt = EulerpoolClient.Number(row, "currentPortionLongTermDebt");
            b.TotalDebt = EulerpoolClient.Number(row, "totalDebt")
                ?? (fixedLiab is not null || curDebt is not null ? (fixedLiab ?? 0m) + (curDebt ?? 0m) : null);
        }

        foreach (var row in SafeRows(cashflowJson))
        {
            if (EulerpoolClient.Date(row, "period") is not { } period) continue;
            var b = GetOrCreate(period);
            b.OperatingCashFlow = EulerpoolClient.Number(row, "netOperatingCashFlow");
            b.Capex = EulerpoolClient.Number(row, "capex");
            b.FreeCashFlow = EulerpoolClient.Number(row, "fcf")
                ?? (b.OperatingCashFlow is { } ocf && b.Capex is { } capex ? ocf + capex : null);
        }

        return byYear.Values
            .OrderByDescending(b => b.Year)
            .Take(maxYears)
            .OrderBy(b => b.Year)
            .Select(b => new AnnualFinancialRow(
                b.Year, b.Period, Round2(b.Revenue), Round2(b.GrossIncome), Round2(b.Ebit), Round2(b.NetIncome),
                Round2(b.DilutedEps), Round2(b.OperatingCashFlow), Round2(b.Capex), Round2(b.FreeCashFlow),
                Round2(b.Cash), Round2(b.Equity), Round2(b.TotalAssets), Round2(b.TotalDebt)))
            .ToList();
    }

    public static IReadOnlyList<EarningsSurpriseRow> ParseSurprises(byte[]? json, int maxQuarters = 12)
    {
        var items = new List<EarningsSurpriseRow>();
        foreach (var row in SafeRows(json))
        {
            if (EulerpoolClient.Date(row, "date") is not { } date) continue;
            items.Add(new EarningsSurpriseRow(
                date,
                ToInt(EulerpoolClient.Number(row, "year")),
                ToInt(EulerpoolClient.Number(row, "quarter")),
                Round2(EulerpoolClient.Number(row, "epsEstimate")),
                Round2(EulerpoolClient.Number(row, "epsActual")),
                Round2(EulerpoolClient.Number(row, "epsDifference")),
                Round2(EulerpoolClient.Number(row, "surprisePercent"))));
        }

        return items.OrderByDescending(x => x.Date).Take(maxQuarters).ToList();
    }

    public static IReadOnlyList<AnalystGradeRow> ParseAnalystGrades(byte[]? json, int maxItems = 25)
    {
        var items = new List<AnalystGradeRow>();
        foreach (var row in SafeRows(json))
        {
            if (EulerpoolClient.Date(row, "date") is not { } date) continue;
            var company = EulerpoolClient.Text(row, "grading_company") ?? EulerpoolClient.Text(row, "company") ?? "—";
            var action = EulerpoolClient.Text(row, "action") ?? "";
            items.Add(new AnalystGradeRow(
                date,
                company,
                action,
                EulerpoolClient.Text(row, "previous_grade") ?? EulerpoolClient.Text(row, "fromGrade"),
                EulerpoolClient.Text(row, "new_grade") ?? EulerpoolClient.Text(row, "toGrade")));
        }

        return items.OrderByDescending(x => x.Date).Take(maxItems).ToList();
    }

    public static IReadOnlyList<InsiderTradeRow> ParseInsiderTrades(byte[]? json, int maxItems = 40)
    {
        using var doc = Document(json);
        if (doc is null) return [];
        var listElement = doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data
            : doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement : (JsonElement?)null;
        if (listElement is null) return [];

        var items = new List<InsiderTradeRow>();
        foreach (var row in listElement.Value.EnumerateArray())
        {
            var date = EulerpoolClient.Date(row, "transactionDate") ?? EulerpoolClient.Date(row, "announcementDate");
            if (date is null) continue;
            var name = EulerpoolClient.Text(row, "name") ?? "—";
            var shares = EulerpoolClient.Number(row, "shares") ?? 0m;
            var price = EulerpoolClient.Number(row, "price") ?? 0m;
            var volume = EulerpoolClient.Number(row, "volume") ?? (shares * price);
            items.Add(new InsiderTradeRow(date.Value, EulerpoolClient.Date(row, "announcementDate"), name, shares, Round2(price) ?? 0m, Round2(volume) ?? 0m));
        }

        return items.OrderByDescending(x => x.Date).Take(maxItems).ToList();
    }

    public static IReadOnlyList<BeneficialOwnerRow> ParseBeneficialOwners(byte[]? json, int maxItems = 20)
    {
        var items = new List<BeneficialOwnerRow>();
        foreach (var row in SafeRows(json))
        {
            var person = EulerpoolClient.Text(row, "reporting_person");
            if (person is null) continue;
            var url = EulerpoolClient.Text(row, "url");
            if (url is not null && !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                url = null;
            }

            items.Add(new BeneficialOwnerRow(
                EulerpoolClient.Date(row, "filing_date"),
                person,
                Round2(EulerpoolClient.Number(row, "percent_of_class")),
                EulerpoolClient.Text(row, "amount_beneficially_owned"),
                EulerpoolClient.Text(row, "person_type"),
                url));
        }

        return items
            .GroupBy(x => x.ReportingPerson, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.FilingDate).First())
            .OrderByDescending(x => x.PercentOfClass ?? 0m)
            .Take(maxItems)
            .ToList();
    }

    public static (FearGreedInfo? Current, IReadOnlyList<FearGreedPoint> History) ParseFearGreed(byte[]? json, DateOnly today)
    {
        using var doc = Document(json);
        if (doc is null) return (null, []);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return (null, []);

        FearGreedInfo? current = null;
        if (root.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object
            && EulerpoolClient.Number(latest, "value") is { } val)
        {
            var rating = EulerpoolClient.Text(latest, "rating") ?? "";
            var at = EulerpoolClient.Time(latest, "timestamp") ?? DateTime.UtcNow;
            current = new FearGreedInfo(Math.Round(val, 1), rating, at);
        }

        var points = new Dictionary<DateOnly, FearGreedPoint>();
        if (root.TryGetProperty("history", out var histObj) && histObj.ValueKind == JsonValueKind.Object
            && histObj.TryGetProperty("fear_and_greed_historical", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            var from = today.AddDays(-95);
            foreach (var row in arr.EnumerateArray())
            {
                if (EulerpoolClient.Time(row, "timestamp") is not { } at) continue;
                var day = DateOnly.FromDateTime(at);
                if (day < from) continue;
                var v = EulerpoolClient.Number(row, "price") ?? EulerpoolClient.Number(row, "value");
                if (v is null) continue;
                points[day] = new FearGreedPoint(day, Math.Round(v.Value, 1), EulerpoolClient.Text(row, "rating") ?? "");
            }
        }

        return (current, points.Values.OrderBy(p => p.Date).ToList());
    }

    public static IReadOnlyList<EconomicEventRow> ParseEconomicCalendar(byte[]? json, DateOnly today, int maxItems = 25)
    {
        var items = new List<EconomicEventRow>();
        foreach (var row in SafeRows(json))
        {
            if (EulerpoolClient.Date(row, "release_date") is not { } date || date < today) continue;
            var name = EulerpoolClient.Text(row, "release_name");
            if (name is null) continue;
            items.Add(new EconomicEventRow(date, name, EulerpoolClient.Text(row, "notes")));
        }

        return items.OrderBy(x => x.Date).ThenBy(x => x.Name, StringComparer.Ordinal).Take(maxItems).ToList();
    }

    private static List<JsonElement> SafeRows(byte[]? json)
    {
        if (json is null) return [];
        try
        {
            return EulerpoolClient.Rows(json);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static JsonElement? FirstDatasetItem(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
        {
            var first = data[0];
            if (first.ValueKind == JsonValueKind.Object) return first;
        }

        return root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Object
            ? root[0]
            : null;
    }

    private static decimal? Round2(decimal? v) => v is { } d ? Math.Round(d, 2, MidpointRounding.AwayFromZero) : null;
    private static int? ToInt(decimal? v) => v is { } d ? (int)Math.Round(d, MidpointRounding.AwayFromZero) : null;
    private static decimal? FractionToPct(decimal? v) => v is { } d ? Math.Round(d * 100m, 2, MidpointRounding.AwayFromZero) : null;

    private sealed class AnnualBuilder(int year, DateOnly period)
    {
        public int Year { get; } = year;
        public DateOnly Period { get; set; } = period;
        public decimal? Revenue { get; set; }
        public decimal? GrossIncome { get; set; }
        public decimal? Ebit { get; set; }
        public decimal? NetIncome { get; set; }
        public decimal? DilutedEps { get; set; }
        public decimal? OperatingCashFlow { get; set; }
        public decimal? Capex { get; set; }
        public decimal? FreeCashFlow { get; set; }
        public decimal? Cash { get; set; }
        public decimal? Equity { get; set; }
        public decimal? TotalAssets { get; set; }
        public decimal? TotalDebt { get; set; }
    }
}
