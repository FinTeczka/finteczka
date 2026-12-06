using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

public class PortfolioAnalyticsTests
{
    private static ValuationSource Valuation(Scenario s, Func<Guid, DateOnly, decimal?> price) => new(s.Instruments, s.Fx, price, null);

    [Fact]
    public void Alternative_buys_units_with_the_same_deposits_on_the_same_days()
    {
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2024, 1, 1), 1000, 1000, 0),
            new(new DateOnly(2024, 7, 1), 1600, 500, 0),
            new(new DateOnly(2025, 1, 1), 1700, 0, 0),
        ];
        decimal? Price(DateOnly d) => d < new DateOnly(2024, 7, 1) ? 100m : d < new DateOnly(2025, 1, 1) ? 125m : 150m;

        var result = AlternativeSimulator.Simulate("ETF", history, Price);

        Assert.True(result.Available);
        Assert.Equal(2100m, result.EndValue); // (1000/100 + 500/125) × 150
        Assert.Equal([1000m, 1750m, 2100m], result.Series.Select(p => p.Value)); // koniec stycznia, lipca i ostatni dzień
        Assert.True(result.Xirr > 0.3);
        Assert.False(result.WithdrawalsExceeded);
    }

    [Fact]
    public void Alternative_is_unavailable_when_its_quotes_start_after_the_period()
    {
        IReadOnlyList<DailyValue> history = [new(new DateOnly(2015, 1, 2), 1000, 1000, 0), new(new DateOnly(2025, 1, 2), 2000, 0, 0)];

        var result = AlternativeSimulator.Simulate("ETF", history, d => d.Year >= 2020 ? 100m : null, new DateOnly(2020, 3, 1));

        Assert.False(result.Available);
        Assert.Equal(new DateOnly(2020, 3, 1), result.DataFrom);
    }

    [Fact]
    public void Alternative_quoted_shortly_after_the_start_prices_earlier_deposits_at_its_first_quote()
    {
        IReadOnlyList<DailyValue> history = [new(new DateOnly(2024, 1, 2), 1000, 1000, 0), new(new DateOnly(2025, 1, 2), 2000, 0, 0)];

        var result = AlternativeSimulator.Simulate("ETF", history, d => d >= new DateOnly(2024, 3, 1) ? (d.Year == 2025 ? 120m : 100m) : null,
            new DateOnly(2024, 3, 1));

        Assert.True(result.Available);
        Assert.True(result.LateStart);
        Assert.Equal(1200m, result.EndValue); // 1000 zł po pierwszej cenie 100 zł, wycenione po 120 zł
    }

    [Fact]
    public void Income_report_groups_dividends_and_estimates_the_next_twelve_months_from_shares_held_today()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 3000);
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 10), pkn, 10, 100);
        s.Add(TransactionType.Dividend, new DateTime(2024, 6, 3), pkn, gross: 50, tax: 9.5m);
        s.Add(TransactionType.Buy, new DateTime(2024, 8, 1), pkn, 10, 100);
        s.Add(TransactionType.Dividend, new DateTime(2025, 5, 5), pkn, gross: 100, tax: 19);
        s.Add(TransactionType.Interest, new DateTime(2025, 6, 2), gross: 10, tax: 1.9m);

        var report = IncomeAnalyzer.Analyze(s.Transactions, s.Catalog, Valuation(s, (_, _) => 125m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2024, 1, 1), new DateOnly(2025, 6, 30));

        Assert.Equal(160m, report.GrossPln);
        Assert.Equal(30.4m, report.TaxPln);
        Assert.Equal(121.5m, report.DividendsNetPln);
        Assert.Equal(8.1m, report.InterestNetPln);
        Assert.Equal([(2024, 40.5m), (2025, 89.1m)], report.Yearly.Select(p => (p.Year, p.NetPln)));
        Assert.Equal(18, report.Monthly.Count); // każdy miesiąc okresu, także bez wypłat
        Assert.Equal(3, report.Monthly.Count(p => p.NetPln > 0));
        Assert.Equal(["Polska", "Odsetki od gotówki"], report.Countries.Select(c => c.Country));
        // Dywidenda z maja 2025: 5 zł brutto na akcję × 20 akcji dziś (czerwiec 2024 jest poza oknem 12 mies.).
        Assert.Equal(100m, report.ForwardGrossPln);
        Assert.Equal(81m, report.ForwardNetPln);
        Assert.Equal(0.05m, report.YieldOnCost); // 100 / 2000 zł kosztu
        Assert.Equal(0.04m, report.CurrentYield); // 100 / 2500 zł wartości
        var source = Assert.Single(report.Sources, x => x.InstrumentId == pkn.Id);
        Assert.Equal(2, source.Payments);
        Assert.True(source.Held);
        Assert.Contains(report.Sources, x => x.InstrumentId is null && x.NetPln == 8.1m);
    }

    [Fact]
    public void Income_report_adds_rental_net_of_costs_and_tax_as_a_polish_source()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 3000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 10), pkn, 10, 100);
        s.Add(TransactionType.Dividend, new DateTime(2025, 6, 3), pkn, gross: 50, tax: 9.5m);
        var flat = Guid.NewGuid();
        RentalFlow Rent(string date, EstateEntryKind kind, decimal amount) => new(flat, "Mieszkanie", DateOnly.Parse(date), kind, amount);
        List<RentalFlow> rentals =
        [
            Rent("2024-12-10", EstateEntryKind.Income, 2000), // przed okresem, ale w ostatnich 12 miesiącach
            Rent("2025-03-10", EstateEntryKind.Income, 2000),
            Rent("2025-03-20", EstateEntryKind.Tax, 170),
            Rent("2025-05-02", EstateEntryKind.Cost, 500),
            Rent("2025-07-10", EstateEntryKind.Income, 2000), // po okresie
        ];

        var report = IncomeAnalyzer.Analyze(s.Transactions, s.Catalog, Valuation(s, (_, _) => 110m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2025, 1, 1), new DateOnly(2025, 6, 30), rentals);

        // Najem w okresie: 2000 czynszu - 500 kosztów = 1500 brutto, 170 podatku, 1330 netto.
        Assert.Equal((1330m, 1550m, 179.5m, 1370.5m), (report.RentNetPln, report.GrossPln, report.TaxPln, report.NetPln));
        var rent = Assert.Single(report.Sources, x => x.Name == "Najem: Mieszkanie");
        Assert.Equal((1500m, 170m, 1330m, 1, "Polska"), (rent.GrossPln, rent.TaxPln, rent.NetPln, rent.Payments, rent.Country));
        Assert.Equal(3330m, rent.ForwardNetPln); // ostatnie 12 miesięcy: grudzień, marzec, maj
        Assert.Equal([(3, 1830m), (5, -500m)], report.Monthly.Where(p => p.RentNetPln != 0).Select(p => (p.Month!.Value, p.RentNetPln)));
        Assert.Equal(1370.5m, report.Countries.Single(c => c.Country == "Polska").NetPln); // dywidenda z PKN i najem
        Assert.Equal((3550m, 3370.5m), (report.ForwardGrossPln, report.ForwardNetPln));
        Assert.Equal(0.05m, report.YieldOnCost); // stopa dywidendy bez najmu: 50 / 1000 zł kosztu
    }

    [Fact]
    public void Dividend_estimate_uses_todays_units_when_a_split_follows_the_payout()
    {
        var s = new Scenario();
        var nvda = s.Stock("NVDA");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 10), nvda, 100, 100);
        s.Add(TransactionType.Dividend, new DateTime(2025, 6, 2), nvda, gross: 500); // 5 zł na akcję sprzed splitu
        var split = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Split, Date = new DateTime(2025, 9, 1),
            SecuritiesAccountId = s.Securities(), InstrumentId = nvda.Id, SplitRatio = 10, Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        };
        split.Validate();
        s.Transactions.Add(split);

        var report = IncomeAnalyzer.Analyze(s.Transactions, s.Catalog, Valuation(s, (_, _) => 10m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2025, 1, 1), new DateOnly(2025, 10, 15));

        // 1000 akcji po splicie × 0,50 zł na akcję w dzisiejszych jednostkach = 500 zł, nie 5000 zł.
        Assert.Equal(500m, report.ForwardGrossPln);
    }

    [Fact]
    public void Dividend_estimate_counts_each_payout_once_for_shares_held_on_several_accounts()
    {
        var s = new Scenario();
        var ike = Accounts.BrokerAccount.Create(s.Owner, "IKE", Accounts.BrokerKind.Xtb, Accounts.AccountWrapper.Ike, "PLN");
        s.Accounts.Add(ike);
        var pzu = s.Stock("PZU");
        foreach (var account in new[] { s.Account, ike })
        {
            s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 5000, account: account);
            s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pzu, 100, 40, account: account);
            s.Add(TransactionType.Dividend, new DateTime(2025, 6, 2), pzu, gross: 450, account: account); // 4,50 zł na akcję na każdym rachunku
        }

        var report = IncomeAnalyzer.Analyze(s.Transactions, s.Catalog, Valuation(s, (_, _) => 50m), new HashSet<Guid> { s.Account.Id, ike.Id },
            new DateOnly(2025, 1, 1), new DateOnly(2025, 6, 30));

        Assert.Equal(900m, report.ForwardGrossPln); // 4,50 zł × 200 akcji - nie 1 800 zł
        Assert.Equal(0.09m, report.CurrentYield);    // 900 / 10 000 zł wartości
    }

    /// <summary>
    /// Zamiana akcji Lotosu na akcje Orlenu dodana automatycznie przy imporcie, gdy na rachunku było 100 akcji Lotosu (liczba z chwili
    /// dodania: 107,5) - potem dopisany starszy zakup kolejnych 100 akcji, więc księga FIFO liczy z parytetu 200 × 1,075 = 215 akcji.
    /// </summary>
    private static void AddLotosHistoryWithAutomaticConversion(Scenario s, Instrument lotos, Instrument orlen)
    {
        s.Add(TransactionType.Deposit, new DateTime(2021, 3, 1), gross: 20_000);
        s.Add(TransactionType.Buy, new DateTime(2021, 5, 4), lotos, 100, 60);
        var conversion = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Conversion, Date = new DateTime(2022, 8, 1, 12, 0, 0),
            SecuritiesAccountId = s.Securities(), InstrumentId = orlen.Id, RelatedInstrumentId = lotos.Id, Quantity = 107.5m, SplitRatio = 1.075m,
            Currency = "PLN", PriceCurrency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
            ExternalId = $"{KnownCorporateActions.AutomaticConversionIdPrefix}PLLOTOS00025>PLPKN0000018:{s.Securities():N}",
        };
        conversion.Validate();
        s.Transactions.Add(conversion);
        s.Add(TransactionType.Buy, new DateTime(2021, 3, 1), lotos, 100, 50);
    }

    [Fact]
    public void Dividend_estimate_counts_the_shares_of_an_automatic_conversion_like_the_fifo_ledger()
    {
        var s = new Scenario();
        var lotos = s.Stock("LTS");
        var orlen = s.Stock("PKN");
        AddLotosHistoryWithAutomaticConversion(s, lotos, orlen);
        s.Add(TransactionType.Dividend, new DateTime(2025, 8, 20), orlen, gross: 1290); // 6 zł na każdą z 215 akcji

        var report = IncomeAnalyzer.Analyze(s.Transactions, s.Catalog, Valuation(s, (_, _) => 60m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31));

        // W dniu wypłaty 215 akcji jak w FIFO, nie wpisane 107,5 - szacunek 6 zł × 215 akcji, nie dwa razy więcej.
        Assert.Equal(1290m, report.ForwardGrossPln);
        Assert.Equal(0.1m, report.CurrentYield); // 1290 / (215 × 60 zł)
    }

    [Fact]
    public void Attribution_moves_all_shares_of_an_automatic_conversion_like_the_fifo_ledger()
    {
        var s = new Scenario();
        var lotos = s.Stock("LTS");
        var orlen = s.Stock("PKN");
        AddLotosHistoryWithAutomaticConversion(s, lotos, orlen);
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2022, 1, 3), 26_200, 0, 9_000), // 200 × 86 zł + 9000 zł gotówki
            new(new DateOnly(2022, 12, 31), 26_200, 0, 9_000), // 215 × 80 zł + gotówka
        ];

        var report = AttributionCalculator.Calculate(s.Transactions, s.Catalog,
            Valuation(s, (id, _) => id == lotos.Id ? 86m : 80m), new HashSet<Guid> { s.Account.Id }, history);

        // Zamiana bez zmiany wartości: 215 akcji Orlenu po 80 zł = 200 akcji Lotosu po 86 zł - nie -8600 zł Lotosu i +8600 zł Orlenu (107,5 akcji).
        var lines = report.Lines.ToDictionary(l => l.Name, l => l.ProfitPln);
        Assert.Equal((0m, 0m), (lines["LTS"], lines["PKN"]));
        Assert.Equal(0m, report.Other.ProfitPln);
    }

    [Fact]
    public void Attribution_splits_a_foreign_stock_profit_into_price_and_currency_effects()
    {
        var s = new Scenario(currencies: "USD");
        s.Rate("USD", new DateOnly(2024, 1, 1), 4.0m).Rate("USD", new DateOnly(2024, 12, 31), 4.4m);
        var aapl = s.Stock("AAPL", "USD", "NASDAQ", "US");
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 1000, currency: "USD");
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 2), aapl, 10, 100, currency: "USD");
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2024, 1, 2), 4000, 4000, 0),
            new(new DateOnly(2024, 12, 31), 4840, 0, 0),
        ];

        var report = AttributionCalculator.Calculate(s.Transactions, s.Catalog,
            Valuation(s, (_, d) => d < new DateOnly(2024, 12, 31) ? 100m : 110m), new HashSet<Guid> { s.Account.Id }, history);

        var line = Assert.Single(report.Lines);
        Assert.Equal(840m, line.ProfitPln); // 10 × 110 × 4,4 - 4000
        Assert.Equal(440m, line.PricePln); // +10 USD na akcji × 10 × kurs końcowy 4,4
        Assert.Equal(400m, line.FxPln); // 1000 USD × (4,4 - 4,0)
        Assert.Equal(0.21, line.Contribution!.Value, 9);
        Assert.Equal(840m, report.TotalProfitPln);
        Assert.Equal(0m, report.Other.ProfitPln);
    }

    [Fact]
    public void Attribution_counts_from_the_value_at_the_start_of_the_period_and_shows_taxes_apart_from_the_price()
    {
        // Obligacja kupiona lata wcześniej po 100 zł, wyceniana z narosłymi odsetkami: 160 zł na początku okresu, wykup po 162 zł
        // z podatkiem od odsetek z całego czasu oszczędzania. Akcja zagraniczna kupiona taniej, na początku okresu droższa niż przy sprzedaży.
        var s = new Scenario(currencies: "USD");
        foreach (var day in new[] { new DateOnly(2020, 1, 2), new DateOnly(2025, 3, 28), new DateOnly(2025, 11, 13), new DateOnly(2025, 12, 11),
                     new DateOnly(2026, 7, 31), new DateOnly(2026, 11, 13) })
        {
            s.Rate("USD", day, 4.0m); // stały kurs - bez efektu walutowego
        }

        var bond = s.Stock("ROS", type: InstrumentType.TreasuryBond);
        var stock = s.Stock("MSFT", "USD", "NASDAQ", "US");
        s.Add(TransactionType.Deposit, new DateTime(2020, 1, 2), gross: 1000);
        s.Add(TransactionType.Deposit, new DateTime(2020, 1, 2), gross: 600, currency: "USD");
        s.Add(TransactionType.Buy, new DateTime(2020, 1, 3), bond, 10, 100);
        s.Add(TransactionType.Buy, new DateTime(2025, 3, 28), stock, 2, 300, currency: "USD");
        s.Add(TransactionType.Dividend, new DateTime(2025, 12, 11), stock, gross: 10, tax: 1.5m, currency: "USD");
        s.Add(TransactionType.Redemption, new DateTime(2026, 1, 13), bond, 10, 162, gross: 1620, tax: 118);
        s.Add(TransactionType.Sell, new DateTime(2026, 7, 31), stock, 2, 450, currency: "USD");
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2025, 11, 13), 5400, 0, 0), // punkt otwarcia: obligacje 1600 zł, akcje 2 × 475 USD × 4,0 = 3800 zł
            new(new DateOnly(2026, 11, 13), 5136, 0, 5136), // gotówka: wykup netto 1502 zł, sprzedaż 3600 zł, dywidenda netto 34 zł
        ];

        var report = AttributionCalculator.Calculate(s.Transactions, s.Catalog,
            Valuation(s, (id, d) => id == bond.Id ? 160m : d < new DateOnly(2025, 11, 1) ? 300m : 475m), new HashSet<Guid> { s.Account.Id }, history);

        Assert.Equal(new DateOnly(2025, 11, 13), report.ValuedFrom);
        var lines = report.Lines.ToDictionary(l => l.Name);
        // Obligacja: w okresie przybyło 20 zł odsetek, a podatek 118 zł (od odsetek z sześciu lat) pobrano przy wykupie - stąd strata w okresie.
        Assert.Equal((-98m, 20m, 0m, -118m, 1600m, -1502m),
            (lines["ROS"].ProfitPln, lines["ROS"].PricePln, lines["ROS"].IncomePln, lines["ROS"].TaxPln, lines["ROS"].StartValuePln, lines["ROS"].NetPurchasesPln));
        // Akcja: od zakupu +150 USD na akcji, ale w okresie spadła z 475 do 450 USD - wynik okresu liczony od wyceny z jego początku.
        Assert.Equal((-166m, -200m, 40m, -6m, 3800m), (lines["MSFT"].ProfitPln, lines["MSFT"].PricePln, lines["MSFT"].IncomePln, lines["MSFT"].TaxPln, lines["MSFT"].StartValuePln));
        Assert.All(report.Lines, l => Assert.Equal(l.ProfitPln, l.PricePln + l.FxPln + l.IncomePln + l.TaxPln)); // składniki dają zysk
        Assert.Equal(-264m, report.TotalProfitPln);
        Assert.Equal(0m, report.Other.ProfitPln);
    }

    [Fact]
    public void Attribution_counts_shares_transferred_in_at_their_market_value_like_the_portfolio_history()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.DeliveryIn, new DateTime(2024, 1, 2), pkn, 10, 50, gross: 500); // koszt nabycia 500 zł, rynek 1000 zł
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2024, 1, 2), 1000, 1000, 0),
            new(new DateOnly(2024, 12, 31), 1100, 0, 0),
        ];

        var report = AttributionCalculator.Calculate(s.Transactions, s.Catalog,
            Valuation(s, (_, d) => d < new DateOnly(2024, 12, 31) ? 100m : 110m), new HashSet<Guid> { s.Account.Id }, history);

        var line = Assert.Single(report.Lines);
        Assert.Equal(100m, line.ProfitPln); // nie 600 zł od kosztu nabycia
        Assert.Equal(1000m, line.NetPurchasesPln);
        Assert.Equal(1.0, line.ShareOfProfit!.Value, 9);
        Assert.Equal(0m, report.Other.ProfitPln);
    }

    [Fact]
    public void Attribution_moves_value_from_the_acquired_company_to_the_acquirer_on_a_share_conversion()
    {
        var s = new Scenario();
        var lotos = s.Stock("LTS");
        var orlen = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2022, 1, 3), gross: 8000);
        s.Add(TransactionType.Buy, new DateTime(2022, 1, 3), lotos, 100, 80);
        var conversion = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Conversion, Date = new DateTime(2022, 8, 1, 12, 0, 0),
            SecuritiesAccountId = s.Securities(), InstrumentId = orlen.Id, RelatedInstrumentId = lotos.Id, Quantity = 100, SplitRatio = 1,
            Currency = "PLN", PriceCurrency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        };
        conversion.Validate();
        s.Transactions.Add(conversion);
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2022, 1, 3), 8000, 8000, 0),
            new(new DateOnly(2022, 12, 31), 7500, 0, 0),
        ];

        var report = AttributionCalculator.Calculate(s.Transactions, s.Catalog,
            Valuation(s, (id, _) => id == lotos.Id ? 80m : 75m), new HashSet<Guid> { s.Account.Id }, history);

        // Łącznie -500 zł: Lotos stracił do dnia zamiany, Orlen od niej się nie zmienił - nie -8000 i +7500.
        var lines = report.Lines.ToDictionary(l => l.Name, l => l.ProfitPln);
        Assert.Equal((-500m, 0m), (lines["LTS"], lines["PKN"]));
        Assert.Equal(0m, report.Other.ProfitPln);
    }

    [Fact]
    public void Rolling_risk_measures_the_last_twelve_months_every_friday()
    {
        var start = new DateOnly(2023, 1, 2);
        // Stały przyrost w dni sesyjne, weekend bez zmian.
        var sessions = 0;
        var series = Enumerable.Range(0, 800).Select(i => start.AddDays(i))
            .Select(d => new PerformancePoint(d, 0, 0, Math.Pow(1.0005, d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? sessions : ++sessions), 0))
            .ToList();
        var index = series.ToDictionary(p => p.Date, p => p.TwrIndex);

        var rolling = RiskCalculator.Rolling(series);

        Assert.NotEmpty(rolling);
        Assert.All(rolling.SkipLast(1), p => Assert.Equal(DayOfWeek.Friday, p.Date.DayOfWeek));
        Assert.Equal(series[^1].Date, rolling[^1].Date);
        Assert.True(rolling[0].Date.DayNumber - start.DayNumber >= 365);
        Assert.All(rolling, p => Assert.Equal(index[p.Date] / index[p.Date.AddDays(-365)] - 1, p.Return, 9));
        Assert.All(rolling, p => Assert.Equal(0, p.Volatility!.Value, 9)); // stała stopa sesyjna - zerowa zmienność
        Assert.Empty(RiskCalculator.Rolling(series.Take(200).ToList()));
    }

    [Fact]
    public void Volatility_joins_weekend_accrual_of_treasury_bonds_with_monday_instead_of_counting_extra_sessions()
    {
        // Pół portfela w obligacjach (codzienny przyrost, także w weekend), pół w akcjach (zmiana tylko w dni sesyjne).
        var start = new DateOnly(2024, 1, 1);
        var random = new Random(7);
        decimal value = 100_000;
        var history = new List<DailyValue>();
        for (var i = 0; i < 730; i++)
        {
            var date = start.AddDays(i);
            var weekend = date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
            value *= 1 + 0.00008m + (weekend ? 0 : (decimal)(random.NextDouble() - 0.5) * 0.02m);
            history.Add(new DailyValue(date, value, i == 0 ? value : 0, 0));
        }

        var withBonds = PerformanceCalculator.Calculate(history).VolatilityAnnualized!.Value;
        var sessionsOnly = PerformanceCalculator.Calculate(history.Where(h => h.Date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)).ToList())
            .VolatilityAnnualized!.Value;

        // Weekendowe dni z samymi odsetkami nie rozcieńczają próby - zmienność jak z samych dni sesyjnych.
        Assert.Equal(sessionsOnly, withBonds, 3);
    }

    [Fact]
    public void Exposure_shows_concentration_countries_and_currencies_including_cash()
    {
        var s = new Scenario(currencies: "USD");
        foreach (var day in new[] { new DateOnly(2023, 12, 29), new DateOnly(2024, 1, 31), new DateOnly(2024, 2, 29), new DateOnly(2024, 3, 15) })
        {
            s.Rate("USD", day, 4.0m);
        }

        var pkn = s.Stock("PKN");
        var aapl = s.Stock("AAPL", "USD", "NASDAQ", "US");
        var etf = s.Stock("ETFSP500", type: InstrumentType.Etf);
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 3000);
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), pkn, 10, 100);
        s.Add(TransactionType.Buy, new DateTime(2024, 2, 5), etf, 10, 100);
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 1000, currency: "USD");
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), aapl, 10, 100, currency: "USD");

        var report = ExposureCalculator.Calculate(s.Transactions, s.Catalog, Valuation(s, (_, _) => 100m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2024, 1, 1), new DateOnly(2024, 3, 15));

        Assert.Equal(3, report.Positions);
        Assert.Equal(1.0, report.TopTenShare!.Value, 9);
        Assert.Equal(1 / (2 * (1 / 6.0) * (1 / 6.0) + (4 / 6.0) * (4 / 6.0)), report.EffectivePositions!.Value, 9);
        Assert.Equal(("AAPL", aapl.Id), (report.Top[0].Label, report.Top[0].InstrumentId)); // walor - link do jego strony
        Assert.All(report.Countries, c => Assert.Null(c.InstrumentId));
        Assert.Equal(["Stany Zjednoczone", "Polska"], report.Countries.Select(c => c.Label));
        // Te same udziały według kodów krajów - do mapy świata (Opis.txt pkt 67).
        Assert.Equal([("US", 4000m), ("PL", 2000m)], report.CountryCodes.Select(c => (c.Label, c.ValuePln)));
        Assert.Equal(2 / 3.0, report.CountryCodes[0].Share, 9);
        Assert.Contains(report.Sectors, x => x.Label == "ETF i fundusze");
        Assert.Equal([("USD", 4000m), ("PLN", 3000m)], report.Currencies.Select(c => (c.Label, c.ValuePln))); // PLN: 2000 w akcjach + 1000 gotówki
        Assert.Equal([new DateOnly(2024, 1, 31), new DateOnly(2024, 2, 29), new DateOnly(2024, 3, 15)], report.History.Select(h => h.Date));
        Assert.Equal(3000m, report.History[0].ByCurrency["PLN"]); // styczeń: 1000 w akcjach + 2000 gotówki
    }

    [Fact]
    public void Fund_with_a_known_composition_counts_to_the_countries_sectors_and_companies_it_holds()
    {
        var s = new Scenario(currencies: "USD");
        foreach (var day in new[] { new DateOnly(2023, 12, 29), new DateOnly(2024, 3, 15) })
        {
            s.Rate("USD", day, 4.0m);
        }

        var aapl = s.Stock("AAPL", "USD", "NASDAQ", "US");
        aapl.Isin = "US0378331005";
        aapl.Sector = "Technologia";
        var world = s.Stock("WORLD", type: InstrumentType.Etf, country: "IE");
        var plain = s.Stock("PLAIN", type: InstrumentType.Etf, country: "IE"); // fundusz bez składu - liczy się po staremu
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 3000);
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 250, currency: "USD");
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), aapl, 2.5m, 100, currency: "USD"); // 1000 zł
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), world, 20, 100); // 2000 zł
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), plain, 10, 100); // 1000 zł
        var funds = new Dictionary<Guid, FundProfile>
        {
            [world.Id] = FundProfile.FromHoldings("Emitent", new DateOnly(2024, 2, 29),
            [
                new FundPosition("APPLE", 0.10m) { Isin = "US0378331005", Country = "US", Sector = "Technologia" },
                new FundPosition("Toyota", 0.05m) { Isin = "JP3633400001", Country = "JP", Sector = "Dobra konsumpcyjne cykliczne" },
                new FundPosition("Pozostałe spółki USA", 0.55m) { Country = "US", Sector = "Finanse" },
                new FundPosition("Obligacja Niemiec", 0.20m) { Country = "DE", Class = FundAssetClass.Bond },
                new FundPosition("Gotówka", 0.10m) { Class = FundAssetClass.Cash },
            ], DateTime.UtcNow),
        };

        var report = ExposureCalculator.Calculate(s.Transactions, s.Catalog, Valuation(s, (_, _) => 100m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2024, 1, 1), new DateOnly(2024, 3, 15), funds);

        // WORLD (2000 zł): USA 65%, Niemcy 20%, Japonia 5%, bez kraju 10% (gotówka); PLAIN zostaje krajem z karty.
        Assert.Equal([("US", 2300m), ("IE", 1000m), ("DE", 400m), ("", 200m), ("JP", 100m)], report.CountryCodes.Select(c => (c.Label, c.ValuePln)));
        Assert.Equal(["Stany Zjednoczone", "Irlandia", "Niemcy", "Nieustalony", "Japonia"], report.Countries.Select(c => c.Label));
        Assert.Equal(
            [("Technologia", 1200m), ("Finanse", 1100m), ("ETF i fundusze", 1000m), (FundProfile.BondSector, 400m), (FundProfile.CashSector, 200m),
                ("Dobra konsumpcyjne cykliczne", 100m)],
            report.Sectors.Select(c => (c.Label, c.ValuePln)));
        // Apple bezpośrednio (1000 zł) i przez fundusz (200 zł) to jedna pozycja; gotówka funduszu (10%) nie jest pozycją - zostaje
        // w „pozostałych”; fundusz bez składu to nadal jedna pozycja.
        Assert.Equal(
            [("AAPL", 1200m), ("Pozostałe spółki USA", 1100m), ("PLAIN", 1000m), ("Obligacja Niemiec", 400m), ("WORLD - pozostałe pozycje", 200m), ("Toyota", 100m)],
            report.TopLookThrough.Select(c => (c.Label, c.ValuePln)));
        Assert.Equal(0.30, report.TopLookThrough[0].Share, 9);
        // Link przy walorach z katalogu (także „pozostałe pozycje” funduszu); pozycje funduszu spoza katalogu - bez.
        Assert.Equal([aapl.Id, null, plain.Id, null, world.Id, null], report.TopLookThrough.Select(c => c.InstrumentId));
        Assert.Equal([("WORLD", 2000m, true), ("PLAIN", 1000m, false)], report.Funds.Select(f => (f.Symbol, f.ValuePln, f.Profile is not null)));
        Assert.Equal("WORLD", report.Top[0].Label); // zwykła lista pozycji bez zmian
    }

    [Fact]
    public void Positions_of_a_fund_are_matched_to_direct_holdings_by_symbol_when_the_source_gives_no_isin_and_the_rest_of_the_fund_stays_separate()
    {
        var s = new Scenario(currencies: "USD");
        foreach (var day in new[] { new DateOnly(2023, 12, 29), new DateOnly(2024, 3, 15) })
        {
            s.Rate("USD", day, 4.0m);
        }

        var nvda = s.Stock("NVDA", "USD", "NASDAQ", "US");
        var fund = s.Stock("LS60", type: InstrumentType.Etf, country: "IE");
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 1000);
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 250, currency: "USD");
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), nvda, 2.5m, 100, currency: "USD"); // 1000 zł
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), fund, 10, 100); // 1000 zł
        var funds = new Dictionary<Guid, FundProfile>
        {
            [fund.Id] = new FundProfile
            {
                Source = "Emitent",
                Top = [new FundPosition("NVIDIA Corp", 0.05m) { Ticker = "NVDA", Country = "US" }, new FundPosition("Nvidia Polska", 0.01m) { Ticker = "NVDA", Country = "PL" }],
            },
        };

        var report = ExposureCalculator.Calculate(s.Transactions, s.Catalog, Valuation(s, (_, _) => 100m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2024, 1, 1), new DateOnly(2024, 3, 15), funds);

        // Ten sam symbol i kraj - ta sama spółka; ten sam symbol z innego kraju - osobna pozycja; 94% funduszu poza listą - „pozostałe pozycje”.
        Assert.Equal([("NVDA", 1050m), ("LS60 - pozostałe pozycje", 940m), ("Nvidia Polska", 10m)], report.TopLookThrough.Select(c => (c.Label, c.ValuePln)));
        // Fundusz bez krajów i sektorów w składzie liczy się w nich po staremu.
        Assert.Equal([("US", 1000m), ("IE", 1000m)], report.CountryCodes.Select(c => (c.Label, c.ValuePln)));
        Assert.Contains(report.Sectors, x => x.Label == "ETF i fundusze");
    }

    [Fact]
    public void Without_fund_compositions_there_is_no_look_through_list()
    {
        var s = new Scenario();
        s.Rate("USD", new DateOnly(2023, 12, 29), 4.0m);
        var etf = s.Stock("ETFSP500", type: InstrumentType.Etf);
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 3000);
        s.Add(TransactionType.Buy, new DateTime(2024, 2, 5), etf, 10, 100);

        var report = ExposureCalculator.Calculate(s.Transactions, s.Catalog, Valuation(s, (_, _) => 100m), new HashSet<Guid> { s.Account.Id },
            new DateOnly(2024, 1, 1), new DateOnly(2024, 3, 15));

        Assert.Empty(report.TopLookThrough);
        Assert.Null(Assert.Single(report.Funds).Profile);
    }
}
