using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Application.Tests;

public class ValuationServiceTests
{
    private const string Key = "TESTKEY12345";

    private static DateOnly QuarterEnd(int year, int quarter) => new(year, quarter * 3, DateTime.DaysInMonth(year, quarter * 3));

    /// <summary>Co kwartał zysk 1 i przychód 1000 przy 1000 akcji, konsensus 4 na rok - przy kursie 100: P/E i P/S 25, cena docelowa 100.</summary>
    internal static CompanyFundamentals Company()
    {
        var data = new CompanyFundamentals { Currency = "USD" };
        for (var year = 2014; year <= 2025; year++)
        {
            for (var quarter = 1; quarter <= 4 && QuarterEnd(year, quarter) < TestHost.Today; quarter++)
            {
                data.Quarters.Add(new QuarterlyFigure { FiscalEnd = QuarterEnd(year, quarter), Eps = 1m, Revenue = 1000m });
                data.Shares.Add(new SharesFigure { Date = QuarterEnd(year, quarter), Diluted = 1000m });
            }
        }

        data.Estimates.Add(new ConsensusEstimate { FiscalEnd = QuarterEnd(2025, 4), FiscalYear = true, Eps = 4m, Revenue = 4000m, EpsAnalysts = 12 });
        data.Estimates.Add(new ConsensusEstimate { FiscalEnd = QuarterEnd(2026, 4), FiscalYear = true, Eps = 4m, Revenue = 4000m, EpsAnalysts = 10 });
        return data;
    }

    private static async Task<(TestHost Host, Guid AdminId, Instrument Abc)> SetupAsync(bool withKey = true)
    {
        var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var abc = await host.AddInstrumentAsync("ABC", 100m, "USD");
        var history = new List<PricePoint>();
        for (var d = TestHost.Today.AddYears(-10).AddDays(-7); d <= TestHost.Today; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                history.Add(new PricePoint { InstrumentId = abc.Id, Date = d, Close = 100m });
            }
        }

        await host.Get<IPriceHistoryRepository>().UpsertAsync(history);
        host.Fundamentals.Data["ABC"] = Company();
        if (withKey)
        {
            await host.Settings.SetAlphaVantageKeyAsync(admin.Id, Key);
        }

        return (host, admin.Id, abc);
    }

    [Fact]
    public async Task Stock_outside_the_us_gets_forecasts_from_eulerpool_by_isin_once_the_key_is_set()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var cdr = await host.AddInstrumentAsync("CDR.WA", 100m, "PLN", exchange: "WSE");
        var history = new List<PricePoint>();
        for (var d = TestHost.Today.AddYears(-10).AddDays(-7); d <= TestHost.Today; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                history.Add(new PricePoint { InstrumentId = cdr.Id, Date = d, Close = 100m });
            }
        }

        await host.Get<IPriceHistoryRepository>().UpsertAsync(history);
        var company = Company();
        company.Currency = "PLN";
        host.BackupData.Fundamentals["CDR.WA"] = company;
        host.BackupData.Targets["CDR.WA"] = new AnalystTargetConsensus(120m, new DateOnly(2025, 9, 1));

        // Bez ISIN i bez klucza Eulerpool - tylko założenia ręczne.
        Assert.Equal(ValuationDataStatus.Unsupported, (await host.Valuation.GetAsync(admin.Id, cdr.Id)).DataStatus);
        await host.Get<IInstrumentRepository>().PatchAsync(new Dictionary<Guid, Action<Instrument>> { [cdr.Id] = i => i.Isin = "PLALFA000001" });
        Assert.Equal(ValuationDataStatus.Unsupported, (await host.Valuation.GetAsync(admin.Id, cdr.Id)).DataStatus);

        // Z kluczem Eulerpool (bez dziennego limitu Alpha Vantage) dane pobierają się same przy otwarciu karty.
        host.BackupData.Enabled = true;
        var view = await host.Valuation.GetAsync(admin.Id, cdr.Id);
        Assert.Equal((ValuationDataStatus.NotFetched, true, true, "Eulerpool", ValuationService.EulerpoolRequests),
            (view.DataStatus, view.CanRefresh, view.RefreshDue, view.Provider, view.RequestsPerCompany));

        view = await host.Valuation.RefreshAsync(admin.Id, cdr.Id);

        Assert.Equal((ValuationDataStatus.Ready, "Eulerpool", false), (view.DataStatus, view.Source, view.RefreshDue));
        Assert.InRange(view.Input(ValuationInputKind.Eps).Value!.Value, 3.97m, 4.03m);
        Assert.Equal((120m, "Eulerpool"), (view.AnalystTarget, view.Company!.AnalystTargetSource));
        Assert.Contains("dane spółki: CDR.WA", host.BackupData.Asked);
        Assert.Empty(host.Fundamentals.Requested); // Alpha Vantage nie jest pytany o spółkę spoza USA

        // Zapisane dane Eulerpool (symbol „EP:” + ISIN) to zapas cen docelowych na wykres waloru - bez zapytań; w innej walucie - nie.
        var cached = await host.Valuation.GetCachedAnalystTargetAsync(cdr.Id, "PLN");
        Assert.Equal((120m, "Eulerpool"), (cached?.Mean, cached?.Source));
        Assert.Null(await host.Valuation.GetCachedAnalystTargetAsync(cdr.Id, "USD"));

        // Eulerpool nie zna spółki - komunikat; odrzucony klucz - błąd dla użytkownika, dotychczasowe dane zostają.
        host.BackupData.Failure = new ApiKeyRejectedException("Eulerpool", System.Net.HttpStatusCode.Unauthorized);
        var error = await Assert.ThrowsAsync<DomainException>(() => host.Valuation.RefreshAsync(admin.Id, cdr.Id));
        Assert.Contains("odrzucił klucz", error.Message, StringComparison.Ordinal);
        Assert.Equal(ValuationDataStatus.Ready, (await host.Valuation.GetAsync(admin.Id, cdr.Id)).DataStatus);
        host.BackupData.Failure = null;
        host.BackupData.Fundamentals.Clear();
        view = await host.Valuation.RefreshAsync(admin.Id, cdr.Id);
        Assert.Equal((ValuationDataStatus.NoData, "Eulerpool nie ma wyników i prognoz tej spółki."), (view.DataStatus, view.FetchError));
    }

    [Fact]
    public async Task Us_stock_uses_alpha_vantage_with_its_key_and_eulerpool_without_it()
    {
        var (host, adminId, abc) = await SetupAsync(withKey: false);
        using var disposeHost = host;
        await host.Get<IInstrumentRepository>().PatchAsync(new Dictionary<Guid, Action<Instrument>> { [abc.Id] = i => i.Isin = "US0000000001" });
        host.BackupData.Enabled = true;
        host.BackupData.Fundamentals["ABC"] = Company();

        Assert.Equal("Eulerpool", (await host.Valuation.GetAsync(adminId, abc.Id)).Provider);
        await host.Settings.SetAlphaVantageKeyAsync(adminId, Key);
        var view = await host.Valuation.GetAsync(adminId, abc.Id);
        Assert.Equal(("Fake", ValuationDataStatus.NotFetched), (view.Provider, view.DataStatus)); // atrapa dostawcy prognoz (Alpha Vantage)
    }

    [Fact]
    public async Task Data_is_fetched_only_with_a_key_and_then_once_a_month()
    {
        var (host, adminId, abc) = await SetupAsync(withKey: false);
        using var disposeHost = host;

        var view = await host.Valuation.GetAsync(adminId, abc.Id);
        Assert.Equal((ValuationDataStatus.NoKey, false, false), (view.DataStatus, view.CanRefresh, view.RefreshDue));
        Assert.Null(view.Result.Conservative);
        await Assert.ThrowsAsync<DomainException>(() => host.Valuation.RefreshAsync(adminId, abc.Id));
        Assert.Empty(host.Fundamentals.Requested);

        await host.Settings.SetAlphaVantageKeyAsync(adminId, Key);
        Assert.True((await host.Valuation.GetAsync(adminId, abc.Id)).RefreshDue);
        view = await host.Valuation.RefreshAsync(adminId, abc.Id);

        Assert.Equal([("ABC", Key)], host.Fundamentals.Requested);
        Assert.Equal((ValuationDataStatus.Ready, false, 5), (view.DataStatus, view.RefreshDue, view.UsageToday)); // 4 + średni cel analityków
        Assert.Equal(TestHost.DefaultNow.UtcDateTime, view.FetchedAtUtc);
        Assert.InRange(view.Input(ValuationInputKind.Eps).Value!.Value, 3.97m, 4.03m);
        Assert.InRange(view.Input(ValuationInputKind.PeMedian).Value!.Value, 24.7m, 25.3m);
        Assert.InRange(view.Result.Conservative!.Value, 99m, 101m);
        Assert.InRange(TargetPriceResult.Potential(view.Result.Conservative, view.Price)!.Value, -0.01m, 0.01m);
        Assert.Equal([QuarterEnd(2025, 4), QuarterEnd(2026, 4)], view.Analysis!.YearEstimates.Select(e => e.FiscalEnd));

        // Dane są wspólne - inny użytkownik widzi je bez kolejnego zapytania; po miesiącu czas na odświeżenie.
        var jan = await host.RegisterAsync("jan");
        Assert.Equal((ValuationDataStatus.Ready, false), ((await host.Valuation.GetAsync(jan.Id, abc.Id)).DataStatus, (await host.Valuation.GetAsync(jan.Id, abc.Id)).RefreshDue));
        host.Time.Advance(TimeSpan.FromDays(31));
        Assert.True((await host.Valuation.GetAsync(jan.Id, abc.Id)).RefreshDue);
    }

    [Fact]
    public async Task History_already_read_by_the_caller_is_not_read_again_and_company_data_comes_with_the_view()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        await host.Valuation.RefreshAsync(adminId, abc.Id);
        var from = TestHost.Today.AddYears(-10).AddDays(-7);
        // Zestaw danych dla AI czyta 10 lat notowań raz i podaje je wycenie - ceny inne niż w bazie pokazują, że wycena nie czyta ich drugi raz.
        var doubled = (await host.Get<IPriceHistoryRepository>().GetAsync(abc.Id, from, null))
            .Select(p => new PricePoint { InstrumentId = abc.Id, Date = p.Date, Close = p.Close * 2 }).ToList();

        var view = await host.Valuation.GetAsync(adminId, abc.Id, (from, doubled), CancellationToken.None);

        Assert.InRange(view.Analysis!.Pe!.Median, 49.4m, 50.6m);
        Assert.Equal(Company().Quarters.Count, view.Company!.Quarters.Count); // dane spółki z tego samego odczytu - bez osobnego zapytania o nie
        // Historia od późniejszego dnia nie sięga początku okresu mnożników - wycena czyta swoją.
        Assert.InRange((await host.Valuation.GetAsync(adminId, abc.Id, (from.AddYears(1), doubled), CancellationToken.None)).Analysis!.Pe!.Median, 24.7m, 25.3m);
        Assert.InRange((await host.Valuation.GetAsync(adminId, abc.Id)).Analysis!.Pe!.Median, 24.7m, 25.3m);
    }

    [Fact]
    public async Task Analyst_target_refused_to_the_forecast_key_comes_from_the_backup_source_with_its_name_and_date()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        host.Fundamentals.AnalystTargetRefused = true;
        host.BackupData.Enabled = true;
        host.BackupData.Targets["ABC"] = new AnalystTargetConsensus(130m, new DateOnly(2025, 8, 19));

        var view = await host.Valuation.RefreshAsync(adminId, abc.Id);

        Assert.Equal((130m, false), (view.AnalystTarget, view.AnalystTargetUnavailable));
        Assert.Equal(("Eulerpool", new DateOnly(2025, 8, 19)), (view.Company!.AnalystTargetSource, view.Company.AnalystTargetDate));

        // Cel od dostawcy prognoz ma pierwszeństwo - źródło zapasowe nie jest pytane.
        host.Fundamentals.AnalystTargetRefused = false;
        host.Fundamentals.Data["ABC"].AnalystTargetPrice = 125m;
        host.Time.Advance(TimeSpan.FromDays(ValuationService.AnalystTargetRetryDays + 1));
        var asked = host.BackupData.Asked.Count(a => a.StartsWith("cel", StringComparison.Ordinal));
        view = await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.Equal((125m, (string?)null), (view.AnalystTarget, view.Company!.AnalystTargetSource));
        Assert.Equal(asked, host.BackupData.Asked.Count(a => a.StartsWith("cel", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Splits_come_from_the_backup_source_when_the_quote_source_fails()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        host.Quotes.SplitsFailure = new HttpRequestException("503");
        host.BackupData.Enabled = true;
        host.BackupData.Splits["ABC"] = [new StockSplit { Date = TestHost.Today.AddYears(-2), Ratio = 4m }];

        var view = await host.Valuation.RefreshAsync(adminId, abc.Id);

        Assert.False(view.SplitsUnknown); // podziały znane ze źródła zapasowego - bez ostrzeżenia i bez ponawiania
        Assert.Equal([4m], view.Company!.Splits.Select(s => s.Ratio));
        Assert.Contains("podziały: ABC", host.BackupData.Asked);
    }

    [Fact]
    public async Task Failed_split_download_keeps_the_known_splits_and_is_retried_when_the_card_opens()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        host.Quotes.Splits["ABC"] = [new StockSplit { Date = TestHost.Today.AddYears(-2), Ratio = 4m }];
        await host.Valuation.RefreshAsync(adminId, abc.Id);
        async Task<CompanyFundamentals> StoredAsync() =>
            JsonSerializer.Deserialize<CompanyFundamentals>((await host.Get<IValuationRepository>().GetFundamentalsAsync(abc.Id))!.DataJson!)!;

        // Odświeżenie po miesiącu, gdy źródło notowań nie odpowiada: zostaje znany podział (bez niego zysk sprzed splitu nie byłby przeliczony
        // i historyczne P/E rozjechałoby się czterokrotnie na miesiąc), a karta ostrzega.
        host.Time.Advance(TimeSpan.FromDays(31));
        host.Quotes.SplitsFailure = new HttpRequestException("503");
        var view = await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.True(view.SplitsUnknown);
        Assert.Equal([4m], (await StoredAsync()).Splits.Select(s => s.Ratio));

        // Przed upływem przerwy karta nie pyta ponownie; po niej pobiera podziały - bez zapytań z limitu Alpha Vantage.
        host.Quotes.SplitsFailure = null;
        host.Quotes.Splits["ABC"].Add(new StockSplit { Date = TestHost.Today.AddDays(-1), Ratio = 2m });
        Assert.True((await host.Valuation.GetAsync(adminId, abc.Id)).SplitsUnknown);
        host.Time.Advance(TimeSpan.FromHours(ValuationService.SplitsRetryHours));
        var requests = host.Fundamentals.Requested.Count;
        Assert.False((await host.Valuation.GetAsync(adminId, abc.Id)).SplitsUnknown);
        Assert.Equal([4m, 2m], (await StoredAsync()).Splits.Select(s => s.Ratio));
        Assert.Equal(requests, host.Fundamentals.Requested.Count);
    }

    [Fact]
    public async Task Company_data_follows_the_instrument_and_prices_follow_the_users_quote_source()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        await host.Valuation.RefreshAsync(adminId, abc.Id);
        var jan = await host.RegisterAsync("jan");
        await host.Get<FxService>().EnsureRatesAsync(["EUR", "USD"], TestHost.Today.AddDays(-20), TestHost.Today);
        host.Quotes.Set("ABC.DE", 50m, "EUR", exchange: "GER");

        // Jan wycenia ABC kursem z Frankfurtu: 50 EUR × 4,30 / 4,00 = 53,75 USD - prognozy te same (spółka z USA), bez nowego zapytania.
        var input = InstrumentService.ToInput(abc);
        input.QuoteSymbol = "ABC.DE";
        await host.Instruments.SaveUserVersionAsync(jan.Id, abc.Id, input);
        var view = await host.Valuation.GetAsync(jan.Id, abc.Id);
        Assert.Equal((ValuationDataStatus.Ready, 53.75m, "USD"), (view.DataStatus, view.Price, view.Instrument.Currency));
        Assert.Single(host.Fundamentals.Requested);
        Assert.Equal(100m, (await host.Valuation.GetAsync(adminId, abc.Id)).Price);

        // Walor spoza USA wyceniony notowaniem z USA - dane spółki z tego notowania.
        var london = await host.AddInstrumentAsync("ABC.L", 80m, "GBP", exchange: "LSE");
        Assert.Equal(ValuationDataStatus.Unsupported, (await host.Valuation.GetAsync(jan.Id, london.Id)).DataStatus);
        var londonInput = InstrumentService.ToInput(london);
        londonInput.QuoteSymbol = "ABC";
        await host.Instruments.SaveUserVersionAsync(jan.Id, london.Id, londonInput);
        Assert.Equal((ValuationDataStatus.Ready, 100m), ((await host.Valuation.GetAsync(jan.Id, london.Id)).DataStatus, (await host.Valuation.GetAsync(jan.Id, london.Id)).Price));
    }

    [Fact]
    public async Task Daily_limit_and_provider_refusals_stop_fetching()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        var day = DateOnly.FromDateTime(TestHost.DefaultNow.UtcDateTime);

        await host.Settings.SetAlphaVantageUsageAsync(day, 22);
        Assert.False((await host.Valuation.GetAsync(adminId, abc.Id)).CanRefresh);
        var limit = await Assert.ThrowsAsync<DomainException>(() => host.Valuation.RefreshAsync(adminId, abc.Id));
        Assert.Contains("limit", limit.Message, StringComparison.Ordinal);
        Assert.Empty(host.Fundamentals.Requested);

        await host.Settings.SetAlphaVantageUsageAsync(day, 0);
        host.Fundamentals.Failure = new FundamentalsProviderException(FundamentalsFailure.RateLimit, "limit");
        await Assert.ThrowsAsync<DomainException>(() => host.Valuation.RefreshAsync(adminId, abc.Id));
        Assert.Equal(ValuationService.DailyLimit, await host.Settings.GetAlphaVantageUsageAsync(day)); // klucz używany też gdzie indziej - dziś koniec

        await host.Settings.SetAlphaVantageUsageAsync(day, 0);
        host.Fundamentals.Failure = new FundamentalsProviderException(FundamentalsFailure.InvalidKey, "klucz");
        var invalid = await Assert.ThrowsAsync<DomainException>(() => host.Valuation.RefreshAsync(adminId, abc.Id));
        Assert.Contains("klucz", invalid.Message, StringComparison.Ordinal);
        Assert.Equal(ValuationDataStatus.NotFetched, (await host.Valuation.GetAsync(adminId, abc.Id)).DataStatus);

        // Brak danych spółki u dostawcy - zapamiętany, kolejna próba po tygodniu, nie przy każdym otwarciu strony.
        host.Fundamentals.Failure = null;
        host.Fundamentals.Data.Clear();
        var view = await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.Equal((ValuationDataStatus.NoData, false), (view.DataStatus, view.RefreshDue));
        Assert.NotNull(view.FetchError);
        host.Time.Advance(TimeSpan.FromDays(ValuationService.NoDataRetryDays + 1));
        Assert.True((await host.Valuation.GetAsync(adminId, abc.Id)).RefreshDue);
    }

    [Fact]
    public async Task Own_assumptions_override_automatic_values_and_value_stocks_without_a_data_source()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        var jan = await host.RegisterAsync("jan");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");

        var view = await host.Valuation.GetAsync(jan.Id, pkn.Id);
        Assert.Equal((ValuationDataStatus.Unsupported, false), (view.DataStatus, view.CanRefresh));
        await Assert.ThrowsAsync<DomainException>(() => host.Valuation.RefreshAsync(jan.Id, pkn.Id));

        await host.Valuation.SaveAssumptionAsync(jan.Id, pkn.Id, new TargetPriceInputs(Eps: 8m, RevenuePerShare: 200m, PeMedian: 9m, PeHigh: 12m, PeLow: 5m, PsMedian: 0.4m, PsHigh: 0.5m));
        view = await host.Valuation.GetAsync(jan.Id, pkn.Id);
        Assert.Equal((76m, 98m, 40m), (view.Result.Conservative, view.Result.Optimistic, view.Result.WarningPrice));
        Assert.All(view.Inputs, i => Assert.True(i.Manual));
        Assert.False((await host.Valuation.GetAsync(adminId, pkn.Id)).HasAssumption); // założenia są prywatne

        await Assert.ThrowsAsync<DomainException>(() => host.Valuation.SaveAssumptionAsync(jan.Id, pkn.Id, new TargetPriceInputs(8m, 200m, 0m, null, null, null, null)));
        await host.Valuation.SaveAssumptionAsync(jan.Id, pkn.Id, new TargetPriceInputs(null, null, null, null, null, null, null));
        Assert.False((await host.Valuation.GetAsync(jan.Id, pkn.Id)).HasAssumption);

        // Nadpisana jedna liczba - reszta automatycznie.
        await host.Valuation.RefreshAsync(jan.Id, abc.Id);
        await host.Valuation.SaveAssumptionAsync(jan.Id, abc.Id, new TargetPriceInputs(null, null, PeMedian: 30m, null, null, null, null));
        view = await host.Valuation.GetAsync(jan.Id, abc.Id);
        var pe = view.Input(ValuationInputKind.PeMedian);
        Assert.Equal((30m, true), (pe.Value, pe.Manual));
        Assert.InRange(pe.AutoValue!.Value, 24.7m, 25.3m);
        Assert.False(view.Input(ValuationInputKind.Eps).Manual);
        Assert.InRange(view.Result.PeConservative!.Value, 119m, 121m);

        // Walor usunięty z katalogu - razem z danymi i założeniami.
        await host.Valuation.SaveAssumptionAsync(jan.Id, pkn.Id, new TargetPriceInputs(Eps: 8m, null, PeMedian: 9m, null, null, null, null));
        await host.Instruments.DeleteAsync(adminId, pkn.Id);
        Assert.Null(await host.Get<IValuationRepository>().GetAssumptionAsync(jan.Id, pkn.Id));
    }

    [Fact]
    public async Task Trend_channel_is_the_default_and_median_or_a_shorter_history_can_be_chosen()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        // Kurs rośnie liniowo 50 → 150 przez 10 lat przy stałym zysku: P/E 1-Year Forward od 12,5 do 37,5; dziś kurs 100.
        var from = TestHost.Today.AddYears(-10).AddDays(-7);
        var span = TestHost.Today.DayNumber - from.DayNumber;
        await host.Get<IPriceHistoryRepository>().UpsertAsync((await host.Get<IPriceHistoryRepository>().GetAsync(abc.Id))
            .Select(p => new PricePoint { InstrumentId = abc.Id, Date = p.Date, Close = 50m + 100m * (p.Date.DayNumber - from.DayNumber) / span }).ToList());
        await host.Valuation.RefreshAsync(adminId, abc.Id);

        var view = await host.Valuation.GetAsync(adminId, abc.Id);
        Assert.Equal((MultipleMethod.Trend, 10), (view.Method, view.HistoryYears));
        Assert.InRange(view.Input(ValuationInputKind.PeMedian).Value!.Value, 36.5m, 38m); // linia trendu na dziś
        Assert.Equal([10, 5], view.Analyses.Keys.Order().Reverse());
        // Wycena dziś: 100 / 4 = 25 - mniej więcej środek historii z 10 lat.
        Assert.InRange(view.CurrentPe!.Value, 24.8m, 25.2m);
        Assert.InRange(view.CurrentPe.Rank!.Value, 0.45m, 0.55m);

        await host.Valuation.SaveAssumptionAsync(adminId, abc.Id, new TargetPriceInputs(null, null, null, null, null, null, null), MultipleMethod.Median);
        view = await host.Valuation.GetAsync(adminId, abc.Id);
        Assert.Equal(MultipleMethod.Median, view.Method);
        Assert.InRange(view.Input(ValuationInputKind.PeMedian).Value!.Value, 24.5m, 25.5m);

        await host.Valuation.SaveAssumptionAsync(adminId, abc.Id, new TargetPriceInputs(null, null, null, null, null, null, null), MultipleMethod.Median, 5);
        view = await host.Valuation.GetAsync(adminId, abc.Id);
        Assert.Equal(5, view.HistoryYears);
        Assert.InRange(view.Input(ValuationInputKind.PeMedian).Value!.Value, 30.5m, 32m); // mediana z 5 lat: 25 → 37,5
        Assert.All(view.Inputs, i => Assert.False(i.Manual));

        await Assert.ThrowsAsync<DomainException>(() => host.Valuation.SaveAssumptionAsync(adminId, abc.Id, new TargetPriceInputs(null, null, null, null, null, null, null), MultipleMethod.Median, 7));
        await host.Valuation.SaveAssumptionAsync(adminId, abc.Id, new TargetPriceInputs(null, null, null, null, null, null, null));
        Assert.False((await host.Valuation.GetAsync(adminId, abc.Id)).HasAssumption); // domyślne ustawienia - bez wpisu
    }

    [Fact]
    public async Task Analyst_target_is_requested_until_the_key_turns_out_not_to_have_it()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        host.Fundamentals.Data["ABC"].AnalystTargetPrice = 130m;

        // Dane zapisane przez wersję, która o cel analityków nie pytała - wiadomo tylko, że pojawi się po ponownym pobraniu.
        await host.Get<IValuationRepository>().UpsertFundamentalsAsync(new InstrumentFundamentals
        {
            InstrumentId = abc.Id, Symbol = "ABC", Source = "Fake", FetchedAtUtc = TestHost.DefaultNow.UtcDateTime,
            DataJson = """{"Quarters":[],"Estimates":[],"Shares":[],"Splits":[]}""",
        });
        Assert.Equal((false, false), ((await host.Valuation.GetAsync(adminId, abc.Id)).AnalystTargetRequested, (await host.Valuation.GetAsync(adminId, abc.Id)).AnalystTargetUnavailable));

        var view = await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.Equal((130m, false, true, 5), (view.AnalystTarget, view.AnalystTargetUnavailable, view.AnalystTargetRequested, view.UsageToday));
        Assert.True(host.Fundamentals.Calls[^1].WithAnalystTarget);

        // Klucz bez dostępu (płatna funkcja): zapamiętane - przez miesiąc bez tego zapytania, żeby nie zużywać limitu.
        host.Fundamentals.AnalystTargetRefused = true;
        view = await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.Equal(((decimal?)null, true), (view.AnalystTarget, view.AnalystTargetUnavailable));
        Assert.Equal(4, view.RequestsPerCompany);
        view = await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.False(host.Fundamentals.Calls[^1].WithAnalystTarget);
        Assert.Equal((true, 14), (view.AnalystTargetUnavailable, view.UsageToday)); // 5 + 5 + 4

        host.Time.Advance(TimeSpan.FromDays(ValuationService.AnalystTargetRetryDays + 1));
        await host.Valuation.RefreshAsync(adminId, abc.Id);
        Assert.True(host.Fundamentals.Calls[^1].WithAnalystTarget);
    }

    [Fact]
    public async Task Demo_only_views_and_only_the_administrator_sets_a_valid_key()
    {
        var (host, adminId, abc) = await SetupAsync();
        using var disposeHost = host;
        await host.Get<DemoAccountService>().SetEnabledAsync(adminId, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        var jan = await host.RegisterAsync("jan");

        Assert.False((await host.Valuation.GetAsync(demo.Id, abc.Id)).CanRefresh);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Valuation.RefreshAsync(demo.Id, abc.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Valuation.SaveAssumptionAsync(demo.Id, abc.Id, new TargetPriceInputs(1m, null, null, null, null, null, null)));

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetAlphaVantageKeyAsync(jan.Id, "INNYKLUCZ123"));
        await Assert.ThrowsAsync<DomainException>(() => host.Settings.SetAlphaVantageKeyAsync(adminId, "abc"));
        await Assert.ThrowsAsync<DomainException>(() => host.Settings.SetAlphaVantageKeyAsync(adminId, "klucz-z-myslnikami"));
        await host.Settings.SetAlphaVantageKeyAsync(adminId, "  ");
        Assert.Null(await host.Settings.GetAlphaVantageKeyAsync());
    }
}
