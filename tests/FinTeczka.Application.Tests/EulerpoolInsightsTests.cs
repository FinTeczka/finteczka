using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.DataService;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.MarketData.Eulerpool;
using FinTeczka.Infrastructure.MarketData.Funds;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Application.Tests;

public sealed class EulerpoolInsightsTests
{
    private static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    [Fact]
    public void Etf_profile_metadata_parses_ter_aum_and_merges_with_holdings()
    {
        var json = Utf8("""
        {
            "isin": "IE00BK5BQT80",
            "symbol": "VWRP.L",
            "expenseRatio": 0.22,
            "aum": 31500000000,
            "currency": "USD",
            "etfCompany": "Vanguard",
            "domicile": "IE",
            "trackingIndex": "FTSE All-World Index",
            "dividendYield": 1.75,
            "inceptionDate": "2019-07-23",
            "isLeveraged": false,
            "isInverse": false
        }
        """);

        var meta = EulerpoolFundSource.ParseMetadata(json, new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc));
        Assert.NotNull(meta);
        Assert.Equal((0.22m, 31_500_000_000m, "USD", "Vanguard", "IE", "FTSE All-World Index", 1.75m, new DateOnly(2019, 7, 23)),
            (meta.ExpenseRatioPercent, meta.Aum, meta.AumCurrency, meta.Issuer, meta.Domicile, meta.TrackingIndex, meta.DividendYieldPercent, meta.InceptionDate));

        // Źródło podaje procenty (pomiar 1.12.2026: TER 0,22 i 0,07) - niski koszt i niska stopa dywidendy nie są mnożone przez 100.
        var low = EulerpoolFundSource.ParseMetadata(Utf8("""{"expenseRatio": 0.07, "dividendYield": 0.3, "aum": 115041811973}"""), DateTime.UtcNow);
        Assert.Equal((0.07m, 0.3m, 115_041_811_973m), (low!.ExpenseRatioPercent, low.DividendYieldPercent, low.Aum));

        // Połączenie metadanych z profilem od emitenta zachowuje skład krajów i dopisuje TER.
        var baseProfile = new FundProfile { Source = "Vanguard", Countries = new Dictionary<string, decimal> { ["US"] = 0.62m } };
        var merged = baseProfile.WithMetadata(meta);
        Assert.Equal((0.62m, 0.22m, "Vanguard"), (merged.Countries["US"], merged.ExpenseRatioPercent, merged.Issuer));
    }

    [Fact]
    public void Stock_fundamentals_parsers_handle_real_eulerpool_payloads_including_gpw()
    {
        var overview = EulerpoolInsightsProvider.ParseOverview(Utf8("""
        {"pe":53.49,"ps":0.53,"ipo":"1999-11-26","aaqs":5,"isin":"PLPKN0000018","name":"Orlen SA","currency":"PLN",
         "marketCap":141634.94,"week52Low":91.57,"week52High":161.12,"fairValueIncome":135.4,"fairValueRevenue":140.2,"employees":21826}
        """));
        Assert.NotNull(overview);
        Assert.Equal((53.49m, 0.53m, 5, 135.4m, 140.2m, 21826),
            (overview.Pe, overview.Ps, overview.AaqsScore, overview.FairValueIncome, overview.FairValueRevenue, overview.Employees));

        // Stopa dywidendy w procentach, kapitalizacja w milionach waluty - jak w odpowiedziach z pomiaru 1.12.2026 (Apple 0,3% to nie 30%).
        var apple = EulerpoolInsightsProvider.ParseOverview(Utf8("""
        {"currency":"USD","dividendYield":0.3,"marketCap":5311662.738,"price":354,"sharesOutstanding":15004.697}
        """));
        Assert.Equal((0.3m, 5311662.738m), (apple!.DividendYieldPercent, apple.MarketCap));
        var orlen = EulerpoolInsightsProvider.ParseOverview(Utf8("""{"currency":"PLN","dividendYield":6.56,"marketCap":141634.9362}"""));
        Assert.Equal(6.56m, orlen!.DividendYieldPercent);
        Assert.Null(EulerpoolInsightsProvider.ParseOverview(Utf8("""{"currency":"PLN","dividendYield":null,"marketCap":27764.75}"""))!.DividendYieldPercent);

        var aaqs = EulerpoolInsightsProvider.ParseAaqs(Utf8("""
        {"score":5,"revenueGrowth10Y":0.1171,"ebitGrowth10Y":0.0866,"profitContinuity10Y":10,"revenueGrowth3Y":-0.0124,
         "ebitGrowth3Y":-0.4095,"netDebtToEBIT":1.127,"ebitMaxDrawdown10Y":-0.7992,"returnOnEquity":0.0175,"roce":0.0469,"expectedReturn":0.2372}
        """));
        Assert.NotNull(aaqs);
        Assert.Equal((5, 11.71m, 8.66m, 10, 1.13m, 1.75m, 4.69m),
            (aaqs.Score, aaqs.RevenueGrowth10Y, aaqs.EbitGrowth10Y, aaqs.ProfitContinuity10Y, aaqs.NetDebtToEbit, aaqs.ReturnOnEquity, aaqs.Roce));

        var rating = EulerpoolInsightsProvider.ParseRating(Utf8("""
        {"ticker":"PKN.WA","data":[{"date":"2026-11-27","rating":"A-","priceToBookScore":"4","debtToEquityScore":"3","returnOnAssetsScore":"4","returnOnEquityScore":"4","priceToEarningsScore":"3","discountedCashFlowScore":"3"}]}
        """));
        Assert.NotNull(rating);
        Assert.Equal(("A-", 3, 4, 4, 3), (rating.Grade, rating.PeScore, rating.PbScore, rating.RoeScore, rating.DcfScore));

        var ratios = EulerpoolInsightsProvider.ParseRatios(Utf8("""
        {"as_of":"2026-11-30","data":[{"ebitMarginTTM":"0.1361","ebitdaMarginTTM":"0.1821","currentRatioTTM":"1.323","quickRatioTTM":"0.987","cashPerShareTTM":"34.93"}]}
        """));
        Assert.NotNull(ratios);
        Assert.Equal((13.61m, 18.21m, 1.32m, 34.93m), (ratios.EbitMargin, ratios.EbitdaMargin, ratios.CurrentRatio, ratios.CashPerShare));

        var annuals = EulerpoolInsightsProvider.MergeAnnuals(
            Utf8("""[{"period":"2024-12-31","revenue":295000,"ebit":22000,"netIncome":15337,"diluted_eps":13.21}]"""),
            Utf8("""[{"period":"2024-12-31","cashShortTermInvestments":14000,"equity":145000,"allAssets":260000,"fixedLiabilities":35000,"currentPortionLongTermDebt":5000}]"""),
            Utf8("""[{"period":"2024-12-31","netOperatingCashFlow":36634,"capex":-30937}]"""));
        var y2024 = Assert.Single(annuals);
        Assert.Equal((2024, 295000m, 15337m, 5697m, 14000m, 40000m),
            (y2024.Year, y2024.Revenue, y2024.NetIncome, y2024.FreeCashFlow, y2024.Cash, y2024.TotalDebt));

        var surprises = EulerpoolInsightsProvider.ParseSurprises(Utf8("""
        [{"date":"2025-09-30","epsEstimate":1.73,"epsActual":1.96,"epsDifference":0.23,"surprisePercent":13.485,"quarter":3,"year":2025}]
        """));
        var s = Assert.Single(surprises);
        Assert.Equal((2025, 3, 1.96m, 13.49m), (s.Year, s.Quarter, s.EpsActual, s.SurprisePercent));
    }

    [Fact]
    public void Market_activity_and_market_pulse_parsers_filter_and_format_correctly()
    {
        var grades = EulerpoolInsightsProvider.ParseAnalystGrades(Utf8("""
        [{"date":"2026-11-15","action":"upgrade","grading_company":"Stifel","previous_grade":"Hold","new_grade":"Buy"}]
        """));
        Assert.Equal(("Stifel", "upgrade", "Buy"), (grades[0].Company, grades[0].Action, grades[0].NewGrade));

        var insiders = EulerpoolInsightsProvider.ParseInsiderTrades(Utf8("""
        {"data":[{"name":"DOE JANE","shares":500,"price":410.5,"volume":205250,"transactionDate":"2026-11-20T00:00:00Z"}]}
        """));
        Assert.Equal(("DOE JANE", 500m, 410.5m, 205250m), (insiders[0].Name, insiders[0].Shares, insiders[0].Price, insiders[0].Volume));

        var owners = EulerpoolInsightsProvider.ParseBeneficialOwners(Utf8("""
        [
            {"filing_date":"2026-04-30","reporting_person":"Vanguard","percent_of_class":7.48,"amount_beneficially_owned":"555988240","url":"https://www.sec.gov/doc"},
            {"filing_date":"2025-04-30","reporting_person":"Vanguard","percent_of_class":7.10,"url":"javascript:alert(1)"}
        ]
        """));
        var owner = Assert.Single(owners);
        Assert.Equal((7.48m, "https://www.sec.gov/doc"), (owner.PercentOfClass, owner.Url));

        var today = new DateOnly(2026, 12, 1);
        var (fg, hist) = EulerpoolInsightsProvider.ParseFearGreed(Utf8("""
        {"latest":{"value":29.06,"rating":"fear","timestamp":1796086800000},
         "history":{"fear_and_greed_historical":[{"timestamp":1796000400000,"price":24.5,"rating":"extreme fear"}]}}
        """), today);
        Assert.NotNull(fg);
        Assert.Equal((29.1m, "Strach"), (fg.Value, EulerpoolInsightsService.FearGreedLabel(fg.Rating, fg.Value)));
        Assert.Single(hist);

        var eco = EulerpoolInsightsProvider.ParseEconomicCalendar(Utf8("""
        [
            {"release_date":"2026-11-20","release_name":"Old Event"},
            {"release_date":"2026-12-03","release_name":"Key ECB Interest Rates","notes":"Frankfurt"}
        ]
        """), today);
        var ev = Assert.Single(eco);
        Assert.Equal((new DateOnly(2026, 12, 3), "Key ECB Interest Rates"), (ev.Date, ev.Name));
    }

    [Fact]
    public async Task Refresh_due_refreshes_held_stocks_every_7_days_and_skips_fresh_ones()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "XTB");
        var stock = await host.AddInstrumentAsync("TESTEP.US", 100m, "USD", "EQUITY", "NMS", name: "Test Corp");
        stock.Isin = "US9999999991";
        await host.Get<IInstrumentRepository>().UpdateAsync(stock);
        await host.CashAsync(user.Id, account, TransactionType.Deposit, 1000m, new DateTime(2025, 1, 10));
        await host.TradeAsync(user.Id, account, stock, TransactionType.Buy, 5m, 100m, new DateTime(2025, 1, 15));

        var clock = new MutableClock(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        var fakeProvider = new CountingInsightsProvider(clock);
        var service = Service(host, fakeProvider, clock);

        // Pierwszy przebieg: pobiera spółkę (1) oraz puls rynku.
        var (firstCount, firstPulse) = await service.RefreshDueAsync();
        Assert.Equal((1, true), (firstCount, firstPulse));
        Assert.Equal(1, fakeProvider.CompanyCalls);

        // Po 3 dniach: nadal świeże (< 7 dni), spółka pominięta.
        clock.UtcNow = clock.UtcNow.AddDays(3);
        var (midCount, _) = await service.RefreshDueAsync();
        Assert.Equal(0, midCount);
        Assert.Equal(1, fakeProvider.CompanyCalls);

        // Po 8 dniach: wygasło (>= 7 dni), odświeża automatycznie.
        clock.UtcNow = clock.UtcNow.AddDays(5);
        var (secondCount, _) = await service.RefreshDueAsync();
        Assert.Equal(1, secondCount);
        Assert.Equal(2, fakeProvider.CompanyCalls);
    }

    [Fact]
    public async Task Failed_fetch_keeps_what_was_stored_and_asks_again_sooner_instead_of_wiping_it_for_a_week()
    {
        using var host = new TestHost();
        var stock = await host.AddInstrumentAsync("TESTEP.US", 100m, "USD", "EQUITY", "NMS", name: "Test Corp");
        stock.Isin = "US9999999991";
        await host.Get<IInstrumentRepository>().UpdateAsync(stock);
        var clock = new MutableClock(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        var provider = new CountingInsightsProvider(clock);
        var service = Service(host, provider, clock);
        var first = (await service.GetCompanyAsync(stock))!;
        Assert.Equal(9, first.Aaqs!.Score);

        // Po terminie źródło nie odpowiada: zostaje poprzedni pakiet ze swoją datą, a kolejna próba wypada po 6 godzinach.
        clock.UtcNow = clock.UtcNow.AddDays(8);
        provider.Failure = new HttpRequestException("sieć");
        var kept = (await service.GetCompanyAsync(stock))!;
        Assert.Equal((9, first.FetchedAtUtc, clock.UtcNow + EulerpoolInsightsService.FailedRetry), (kept.Aaqs!.Score, kept.FetchedAtUtc, kept.RetryAfterUtc));
        Assert.Equal(2, provider.CompanyCalls);
        Assert.NotNull(await service.GetCompanyAsync(stock)); // przed terminem ponowienia - bez zapytania
        Assert.Equal(2, provider.CompanyCalls);
        // Zapisany jest ten sam pakiet - nowy proces (pusta pamięć) też go zna.
        Assert.Equal(9, (await Service(host, provider, clock).GetCachedCompanyAsync(stock))!.Aaqs!.Score);

        // Część zapytań się udała (sam przegląd): nowe dane wchodzą, brakujące sekcje zostają z poprzedniego pakietu.
        clock.UtcNow = clock.UtcNow.AddHours(7);
        provider.Partial = new CompanyInsights { Isin = stock.Isin, FetchedAtUtc = clock.UtcNow, Version = CompanyInsights.CurrentVersion, Overview = new CompanyOverviewInfo("USD", 20m, 3m, 1.5m, 1000m, null, null, null, null, 9, null, null, null, null) };
        var merged = (await service.GetCompanyAsync(stock))!;
        Assert.Equal((20m, 9, clock.UtcNow), (merged.Overview!.Pe, merged.Aaqs!.Score, merged.FetchedAtUtc));
        Assert.NotNull(merged.RetryAfterUtc);

        // Źródło znów odpowiada w całości - wpis jest pełny, bez wcześniejszego terminu.
        clock.UtcNow = clock.UtcNow.AddHours(7);
        (provider.Failure, provider.Partial) = (null, null);
        Assert.Null((await service.GetCompanyAsync(stock))!.RetryAfterUtc);
        // Nieudane pobrania są w dzienniku źródeł, a po udanym źródło znów działa.
        var report = await host.Get<DataSourceMonitor>().GetAsync();
        var state = report.Sources.Single(x => x.Source == DataSource.CompanyInsights).State;
        Assert.Equal(("Eulerpool", false), (state.Provider, state.IsFailing));
        Assert.Contains(report.Log, e => e is { Source: DataSource.CompanyInsights, Kind: DataSourceEventKind.Failure });
    }

    [Fact]
    public async Task Entry_read_by_an_older_version_is_refreshed_at_once_instead_of_waiting_for_its_term()
    {
        using var host = new TestHost();
        var stock = await host.AddInstrumentAsync("TESTEP.US", 100m, "USD", "EQUITY", "NMS", name: "Test Corp");
        stock.Isin = "US9999999991";
        await host.Get<IInstrumentRepository>().UpdateAsync(stock);
        var clock = new MutableClock(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        // Pakiet zapisany przed wersjami odczytu (stopa dywidendy pomnożona przez 100).
        var provider = new CountingInsightsProvider(clock) { Version = 0 };
        var service = Service(host, provider, clock);
        Assert.NotNull(await service.GetCompanyAsync(stock));

        provider.Version = CompanyInsights.CurrentVersion;
        clock.UtcNow = clock.UtcNow.AddHours(1);
        var refreshed = (await service.GetCompanyAsync(stock))!;

        Assert.Equal((2, CompanyInsights.CurrentVersion, clock.UtcNow), (provider.CompanyCalls, refreshed.Version, refreshed.FetchedAtUtc));
        Assert.NotNull(await service.GetCompanyAsync(stock)); // bieżąca wersja - do terminu bez zapytań
        Assert.Equal(2, provider.CompanyCalls);
    }

    [Fact]
    public async Task Company_unknown_to_the_source_is_remembered_as_empty_and_not_asked_again_before_the_term()
    {
        using var host = new TestHost();
        var stock = await host.AddInstrumentAsync("NIEZNANA.WA", 10m, "PLN", "EQUITY", "WSE", name: "Nieznana SA");
        stock.Isin = "PLNIEZN00017";
        await host.Get<IInstrumentRepository>().UpdateAsync(stock);
        var clock = new MutableClock(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        var provider = new CountingInsightsProvider(clock) { Unknown = true };
        var service = Service(host, provider, clock);

        Assert.Null(await service.GetCompanyAsync(stock));
        Assert.Null(await service.GetCompanyAsync(stock)); // świeży pusty wpis - bez drugiego zapytania (i bez komunikatu na karcie)
        Assert.Equal(1, provider.CompanyCalls);
        Assert.Null(await service.GetCachedCompanyAsync(stock));
    }

    [Fact]
    public async Task Market_pulse_survives_a_failed_fetch_and_is_not_asked_again_at_every_visit()
    {
        using var host = new TestHost();
        var clock = new MutableClock(new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        var provider = new CountingInsightsProvider(clock);
        var service = Service(host, provider, clock);
        Assert.Equal(50m, (await service.GetMarketPulseAsync())!.FearGreed!.Value);

        clock.UtcNow = clock.UtcNow.AddHours(13);
        provider.Failure = new HttpRequestException("sieć");
        Assert.Equal(50m, (await service.GetMarketPulseAsync())!.FearGreed!.Value);
        Assert.Equal(50m, (await service.GetMarketPulseAsync())!.FearGreed!.Value); // kolejne wejście przed upływem kwadransa - bez zapytania
        Assert.Equal(2, provider.PulseCalls);
    }

    [Fact]
    public void Response_that_is_not_json_reads_as_no_data_instead_of_breaking_the_page()
    {
        var html = Utf8("<html><body>502 Bad Gateway</body></html>");

        Assert.Null(EulerpoolInsightsProvider.ParseOverview(html));
        Assert.Null(EulerpoolInsightsProvider.ParseAaqs(html));
        Assert.Null(EulerpoolInsightsProvider.ParseRating(html));
        Assert.Null(EulerpoolInsightsProvider.ParseRatios(html));
        Assert.Empty(EulerpoolInsightsProvider.ParseInsiderTrades(html));
        var (current, history) = EulerpoolInsightsProvider.ParseFearGreed(html, new DateOnly(2026, 12, 1));
        Assert.Null(current);
        Assert.Empty(history);
    }

    /// <summary>Serwis z dostawcą podanym w teście - przez wbudowane źródło danych, jak w programie (dziennik źródeł), z własną pamięcią.</summary>
    private static EulerpoolInsightsService Service(TestHost host, IEulerpoolInsightsProvider provider, IAppClock clock) => new(
        ActivatorUtilities.CreateInstance<LocalMarketDataSource>(host.Get<IServiceProvider>(), provider),
        new EulerpoolInsightsCache(),
        host.Get<ISettingsRepository>(),
        host.Get<IInstrumentRepository>(),
        host.Get<ITransactionRepository>(),
        clock);

    private sealed class MutableClock(DateTime utcNow) : IAppClock
    {
        public DateTime UtcNow { get; set; } = utcNow;
        public DateTime LocalNow => UtcNow;
        public DateOnly Today => DateOnly.FromDateTime(UtcNow);
        public DateTime ToUtc(DateTime local) => local;
        public DateTime ToLocal(DateTime utc) => utc;
    }

    private sealed class CountingInsightsProvider(IAppClock clock) : IEulerpoolInsightsProvider
    {
        public int CompanyCalls { get; private set; }
        public int PulseCalls { get; private set; }
        /// <summary>Błąd zapytań - bez danych (albo z <see cref="Partial"/>, gdy część zapytań się udała).</summary>
        public Exception? Failure { get; set; }
        public CompanyInsights? Partial { get; set; }
        /// <summary>Źródło odpowiada, ale spółki nie zna.</summary>
        public bool Unknown { get; set; }
        /// <summary>Wersja odczytu w zwracanych pakietach (0 - pakiet sprzed wersji).</summary>
        public int Version { get; set; } = CompanyInsights.CurrentVersion;

        public Task<bool> IsEnabledAsync(CancellationToken ct = default) => Task.FromResult(true);

        public Task<SourceFetch<CompanyInsights>> GetCompanyInsightsAsync(string isin, string? quoteSymbol, CancellationToken ct = default)
        {
            CompanyCalls++;
            return Task.FromResult(Failure is not null ? new SourceFetch<CompanyInsights>(Partial, Failure)
                : new SourceFetch<CompanyInsights>(Unknown ? null : new CompanyInsights
                {
                    Isin = isin,
                    Symbol = quoteSymbol,
                    FetchedAtUtc = clock.UtcNow,
                    Version = Version,
                    Aaqs = new CompanyAaqsInfo(9, 12m, 14m, 15m, 16m, 10, -5m, 0.5m, 25m, 22m, 18m),
                }));
        }

        public Task<SourceFetch<MarketPulse>> GetMarketPulseAsync(DateOnly today, CancellationToken ct = default)
        {
            PulseCalls++;
            return Task.FromResult(Failure is not null ? new SourceFetch<MarketPulse>(null, Failure)
                : new SourceFetch<MarketPulse>(new MarketPulse
                {
                    FetchedAtUtc = clock.UtcNow,
                    FearGreed = new FearGreedInfo(50m, "neutral", clock.UtcNow),
                }));
        }
    }
}
