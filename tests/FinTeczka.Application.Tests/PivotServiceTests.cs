using System.IO.Compression;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Reports;

namespace FinTeczka.Application.Tests;

public sealed class PivotServiceTests
{
    [Fact]
    public void Weighted_ratios_compute_from_sums_not_average_of_percentages()
    {
        // Pozycja A: koszt 1000, wartość 1100 (wynik +100, +10%), wczoraj 1000 (dziś +100, +10%)
        // Pozycja B: koszt 9000, wartość 8100 (wynik -900, -10%), wczoraj 8200 (dziś -100, -1.22%)
        // Łącznie: koszt 10000, wartość 9200, wynik -800 → wynik ważony = -8.00% (a NIE 0% ze średniej!), dziś = 0 → dziś % = 0%.
        IReadOnlyList<PivotRow> rows =
        [
            new() { Account = "A", AssetClass = "Akcje", CostPln = 1000m, ValuePln = 1100m, ResultPln = 100m, ResultPct = 10m, DayChangePln = 100m, DayChangePct = 10m },
            new() { Account = "A", AssetClass = "Akcje", CostPln = 9000m, ValuePln = 8100m, ResultPln = -900m, ResultPct = -10m, DayChangePln = -100m, DayChangePct = -1.22m },
        ];

        Assert.Equal(-8m, PivotCatalog.ComputeCell(rows, new(nameof(PivotRow.ResultPct)), 9200m));
        Assert.Equal(0m, PivotCatalog.ComputeCell(rows, new(nameof(PivotRow.DayChangePct)), 9200m));
        Assert.Equal(100m, PivotCatalog.ComputeCell(rows, new(nameof(PivotRow.WeightPct)), 9200m));
        Assert.Equal(11.96m, PivotCatalog.ComputeCell([rows[0]], new(nameof(PivotRow.WeightPct)), 9200m));
    }

    [Fact]
    public async Task Pivot_profiles_persist_encrypted_per_user_and_can_be_updated_and_deleted()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("pivotuser");
        var pivot = host.Get<PivotService>();

        Assert.Empty(await pivot.GetUserProfilesAsync(user.Id));

        var custom = new PivotProfile
        {
            Id = "prof-1",
            Name = "Moje dywidendy",
            Dataset = PivotDataset.Income,
            Rows = [nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.NetPln)), new(nameof(PivotRow.TaxPln))],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Currency)] = ["USD", "PLN"] },
        };

        await pivot.SaveUserProfileAsync(user.Id, custom);
        var loaded = Assert.Single(await pivot.GetUserProfilesAsync(user.Id));
        Assert.Equal(("prof-1", "Moje dywidendy", PivotDataset.Income, false), (loaded.Id, loaded.Name, loaded.Dataset, loaded.IsBuiltIn));
        Assert.Equal(["USD", "PLN"], loaded.Filters[nameof(PivotRow.Currency)]);

        await pivot.SaveUserProfileAsync(user.Id, loaded with { Name = "Dywidendy po zmianie" });
        Assert.Equal("Dywidendy po zmianie", Assert.Single(await pivot.GetUserProfilesAsync(user.Id)).Name);

        await pivot.DeleteUserProfileAsync(user.Id, "prof-1");
        Assert.Empty(await pivot.GetUserProfilesAsync(user.Id));
    }

    [Fact]
    public async Task Pivot_loads_all_four_datasets_and_exports_valid_xlsx_with_two_sheets()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "XTB");
        var stock = await host.AddInstrumentAsync("PKN.WA", 65m, "PLN", "EQUITY", "WSE", previousClose: 64m, name: "Orlen");
        stock.Country = "PL";
        stock.Sector = "Energia";
        await host.Get<IInstrumentRepository>().UpdateAsync(stock);

        await host.CashAsync(user.Id, account, TransactionType.Deposit, 2000m, new DateTime(2025, 2, 1));
        await host.TradeAsync(user.Id, account, stock, TransactionType.Buy, 10m, 60m, new DateTime(2025, 2, 10), fee: 5m);
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 40m, new DateTime(2025, 6, 15), tax: 7.60m, instrumentId: stock.Id);

        var bank = host.Get<BankService>();
        await bank.SaveManualTransactionAsync(user.Id, null, new ManualBankTransactionInput(null, new DateOnly(2025, 6, 20), -120m, BankTransactionKind.Expense, "Zakupy spożywcze"));

        var pivot = host.Get<PivotService>();
        var holdings = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Holdings);
        var txs = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Transactions);
        var income = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Income);
        var expenses = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Expenses);

        var h = Assert.Single(holdings);
        Assert.Equal(("XTB", "Polska", "Energia", stock.Symbol, 650m, 605m, 45m, 10m),
            (h.Account, h.Country, h.Sector, h.Symbol, h.ValuePln, h.CostPln, h.ResultPln, h.DayChangePln));
        Assert.Equal(3, txs.Count);
        var inc = Assert.Single(income);
        Assert.Equal(("2025", 40m, 7.60m, 32.40m), (inc.Year, inc.GrossPln, inc.TaxPln, inc.NetPln));
        var exp = Assert.Single(expenses);
        Assert.Equal(120m, exp.ExpensePln);

        // Eksport XLSX: 2 arkusze (przekrój + dane źródłowe).
        var profile = PivotCatalog.BuiltInProfiles[0];
        var export = PivotCatalog.BuildExport(profile, holdings);
        var bytes = new PortfolioExporter().PivotXlsx(export);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("xl/worksheets/sheet1.xml"));
        Assert.NotNull(zip.GetEntry("xl/worksheets/sheet2.xml"));
    }

    [Fact]
    public async Task Operation_from_a_foreign_cash_account_is_converted_with_the_rate_of_that_currency_not_with_the_operation_rate()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "IBKR", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "USD");
        var sap = await host.AddInstrumentAsync("SAP.DE", 100m, "EUR", "EQUITY", "GER", name: "SAP");
        await host.DepositAsync(user.Id, account, 2000m, new DateTime(2025, 2, 3), "USD");
        // Akcja w euro kupiona z rachunku dolarowego: kurs operacji 1,08 przelicza euro na dolary, nie dolary na złote.
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts.Single(c => c.Currency == "USD").Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = sap.Id, Date = new DateTime(2025, 2, 10),
            Quantity = 10m, Price = 100m, FxRate = 1.08m,
        });

        var rows = await host.Get<PivotService>().GetRowsAsync(user.Id, user.Id, PivotDataset.Transactions);

        // 10 × 100 EUR × 1,08 = 1080 USD → 4320 zł po kursie dolara 4,00 (a nie 1080 × 1,08).
        var buy = Assert.Single(rows, r => r.Symbol == sap.Symbol);
        Assert.Equal(("USD", 1080m, 4320m), (buy.Currency, buy.AmountOrig, buy.AmountPln));
    }

    [Fact]
    public void Rest_column_of_the_export_is_not_confused_with_a_real_group_called_the_same()
    {
        // Kategoria „Pozostałe” (150) i dwie inne; limit jednej kolumny - reszta to „Pozostałe” + „Dom” = 170, a nie sama kategoria „Pozostałe”.
        IReadOnlyList<PivotRow> rows =
        [
            new() { Category = "Jedzenie", Month = "2025-01", ExpensePln = 500m },
            new() { Category = PivotCatalog.OthersLabel, Month = "2025-01", ExpensePln = 150m },
            new() { Category = "Dom", Month = "2025-01", ExpensePln = 20m },
        ];
        var profile = new PivotProfile
        {
            Id = "test", Name = "Miesiąc × Kategoria", Dataset = PivotDataset.Expenses, Rows = [nameof(PivotRow.Month)],
            Columns = [nameof(PivotRow.Category)], Measures = [new(nameof(PivotRow.ExpensePln))], MaxColumnGroups = 1,
        };

        var rest = PivotCatalog.BuildExport(profile, rows);

        Assert.Equal(["Jedzenie", PivotCatalog.OthersLabel], rest.ColumnLabels.Take(2));
        Assert.Equal([500m, 170m], rest.Rows[0].Values.Take(2));

        // Prawdziwa grupa „Pozostałe” mieści się w limicie - kolumna reszty dostaje własną nazwę i własne liczby.
        var both = PivotCatalog.BuildExport(profile with { MaxColumnGroups = 2 }, rows);

        Assert.Equal(["Jedzenie", PivotCatalog.OthersLabel, $"{PivotCatalog.OthersLabel} (reszta)"], both.ColumnLabels.Take(3));
        Assert.Equal([500m, 150m, 20m], both.Rows[0].Values.Take(3));
    }

    [Fact]
    public async Task Report_service_exports_the_pivot_of_a_given_layout_as_a_workbook_named_after_the_profile()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var stranger = await host.RegisterAsync("ola");
        var account = await host.CreateAccountAsync(user.Id, "XTB");
        var stock = await host.AddInstrumentAsync("PKN.WA", 65m, "PLN", "EQUITY", "WSE", name: "Orlen");
        await host.DepositAsync(user.Id, account, 2000m, new DateTime(2025, 2, 1));
        await host.TradeAsync(user.Id, account, stock, TransactionType.Buy, 10m, 60m, new DateTime(2025, 2, 10));
        var reports = host.Get<ReportService>();
        var profile = PivotCatalog.BuiltInProfiles[0] with { Name = "Moje pozycje: konta / klasy" };

        var file = await reports.ExportPivotAsync(user.Id, user.Id, profile);

        Assert.Equal("Moje-pozycje--konta---klasy.xlsx", file.FileName);
        using var zip = new ZipArchive(new MemoryStream(file.Content), ZipArchiveMode.Read);
        Assert.NotNull(zip.GetEntry("xl/worksheets/sheet1.xml"));
        Assert.NotNull(zip.GetEntry("xl/worksheets/sheet2.xml"));
        // Cudzy portfel bez udostępnienia - odmowa jak na stronie.
        await Assert.ThrowsAsync<AccessDeniedException>(() => reports.ExportPivotAsync(stranger.Id, user.Id, profile));
    }

    private static PivotRow Holding(string account, string symbol, string assetClass, decimal cost, decimal value, string currency = "PLN") => new()
    {
        Account = account, Symbol = symbol, AssetClass = assetClass, Currency = currency, CostPln = cost, ValuePln = value, ResultPln = value - cost,
        ResultPct = Math.Round((value - cost) / cost * 100m, 2), ValueOrig = value, CostOrig = cost, ResultOrig = value - cost,
    };

    [Fact]
    public void Grid_counts_percentages_from_the_records_of_each_cell_also_in_subtotals_and_totals()
    {
        // Konto A: +10% na 1000 zł i -10% na 9000 zł → razem -8,00% (średnia procentów dałaby 0%); konto B: ETF +25%.
        IReadOnlyList<PivotRow> rows =
        [
            Holding("A", "X", "Akcje", 1000m, 1100m), Holding("A", "Y", "Akcje", 9000m, 8100m), Holding("B", "Z", "ETF", 2000m, 2500m),
        ];
        var profile = new PivotProfile
        {
            Name = "Konto × Klasa", Dataset = PivotDataset.Holdings, Rows = [nameof(PivotRow.Account), nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.AssetClass)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.ResultPct)), new(nameof(PivotRow.WeightPct))],
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);

        Assert.Equal(["Akcje", "ETF"], grid.Columns.Select(c => c.Label));
        Assert.Equal((true, 6, 3), (grid.HasTotalColumn, grid.TotalOffset, grid.RecordCount));
        var a = grid.Rows[0];
        // Wiersz nadrzędny: suma częściowa konta w kolumnie „Akcje”, pusta komórka ETF i suma wiersza - te same procenty w komórce i w sumie.
        Assert.Equal(("A", 0, 2), (a.Label, a.Level, a.Children.Count));
        Assert.Equal([9200m, -8.00m, 78.63m, null, null, null, 9200m, -8.00m, 78.63m], a.Cells.Select(c => c.Value));
        Assert.Equal([("X", 10.00m), ("Y", -10.00m)], a.Children.Select(c => (c.Label, c.Cells[1].Value!.Value)));
        Assert.Equal("A\u001fX", a.Children[0].Path);
        // Wiersz sum: procent kolumny i całości z sum cząstkowych (-300 / 12 000), udziały do 100%.
        Assert.Equal([9200m, -8.00m, 78.63m, 2500m, 25.00m, 21.37m, 11700m, -2.50m, 100.00m], grid.Totals!.Select(c => c.Value));

        // Bez sum wierszy kolumna „Razem” znika z widoku i eksportu, ale wiersze dalej dają się po niej układać.
        var sorted = PivotCatalog.BuildGrid(profile with { ShowRowTotals = false, ShowColumnTotals = false, SortBy = new(nameof(PivotRow.ValuePln)), SortDescending = false }, rows);
        Assert.Equal((false, null), (sorted.HasTotalColumn, sorted.Totals));
        Assert.Equal(["B", "A"], sorted.Rows.Select(r => r.Label));          // rosnąco po wartości: 2500, 9200
        Assert.Equal(["X", "Y"], sorted.Rows[1].Children.Select(r => r.Label)); // rodzeństwo niżej też: 1100, 8100
        var export = PivotCatalog.BuildExport(profile with { ShowRowTotals = false }, rows);
        Assert.Equal(["Akcje", "ETF"], export.ColumnLabels);
        // Eksport: wiersze najniższego poziomu z kluczami obu wymiarów, bez sum częściowych; na końcu wiersz sum.
        Assert.Equal([("A", "X"), ("A", "Y"), ("B", "Z"), ("Razem", "")], export.Rows.Select(r => (r.Keys[0], r.Keys[1])));
        Assert.Equal([1100m, 10.00m, 9.40m, null, null, null], export.Rows[0].Values);
    }

    [Fact]
    public void Group_limit_keeps_the_latest_periods_for_time_and_the_largest_groups_otherwise()
    {
        IReadOnlyList<PivotRow> rows =
        [
            new() { Category = "Jedzenie", Month = "2025-01", ExpensePln = 900m }, new() { Category = "Jedzenie", Month = "2025-02", ExpensePln = 100m },
            new() { Category = "Dom", Month = "2025-02", ExpensePln = 300m }, new() { Category = "Dom", Month = "2025-03", ExpensePln = 50m },
            new() { Category = "Auto", Month = "2025-03", ExpensePln = 20m },
        ];
        var profile = new PivotProfile
        {
            Name = "Kategoria × Miesiąc", Dataset = PivotDataset.Expenses, Rows = [nameof(PivotRow.Category)], Columns = [nameof(PivotRow.Month)],
            Measures = [new(nameof(PivotRow.ExpensePln))], MaxColumnGroups = 2, MaxRowGroups = 2,
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);

        // Kolumny: dwa ostatnie miesiące (styczeń jest największy, ale najstarszy) po kolei, a starsze razem przed nimi - jak na osi czasu.
        Assert.Equal([(PivotCatalog.EarlierLabel, true), ("2025-02", false), ("2025-03", false)], grid.Columns.Select(c => (c.Label, c.IsRest)));
        // Wiersze: dwie największe kategorie po nazwie, reszta na końcu bez rozwijania.
        Assert.Equal([("Dom", false), ("Jedzenie", false), (PivotCatalog.OthersLabel, true)], grid.Rows.Select(r => (r.Label, r.IsRest)));
        Assert.Equal([null, 300m, 50m, 350m], grid.Rows[0].Cells.Select(c => c.Value));
        Assert.Equal([900m, 100m, null, 1000m], grid.Rows[1].Cells.Select(c => c.Value));
        Assert.Equal([null, null, 20m, 20m], grid.Rows[2].Cells.Select(c => c.Value));
        Assert.Equal([900m, 400m, 70m, 1370m], grid.Totals!.Select(c => c.Value));
        Assert.Equal(0, grid.HiddenColumns);

        // Lata w wierszach z limitem: zostają najnowsze, starsze idą do „Wcześniejszych” - na początku, a przy układzie po mierze na końcu.
        IReadOnlyList<PivotRow> years = [new() { Year = "2023", ExpensePln = 9m }, new() { Year = "2024", ExpensePln = 5m }, new() { Year = "2025", ExpensePln = 1m }];
        var byYear = PivotCatalog.BuildGrid(profile with { Rows = [nameof(PivotRow.Year)], Columns = [], MaxRowGroups = 2 }, years);
        Assert.Equal([PivotCatalog.EarlierLabel, "2024", "2025"], byYear.Rows.Select(r => r.Label));
        Assert.Empty(byYear.Columns);
        Assert.True(byYear.HasTotalColumn); // bez wymiarów kolumn suma wiersza jest jedyną kolumną
        var byValue = PivotCatalog.BuildGrid(profile with { Rows = [nameof(PivotRow.Year)], Columns = [], MaxRowGroups = 2, SortBy = new(nameof(PivotRow.ExpensePln)) }, years);
        Assert.Equal(["2024", "2025", PivotCatalog.EarlierLabel], byValue.Rows.Select(r => r.Label));
    }

    [Fact]
    public void Group_limit_ranks_groups_by_the_value_the_table_shows_for_them()
    {
        // Konto A: jedna pozycja +20%. Konto B: trzy pozycje po +10% - suma procentów pojedynczych rekordów (30) jest większa,
        // ale tabela pokazuje dla konta 10%. „Top 1” po mierze procentowej zostawia konto A.
        IReadOnlyList<PivotRow> rows =
        [
            Holding("A", "X", "Akcje", 1000m, 1200m),
            Holding("B", "P", "Akcje", 1000m, 1100m), Holding("B", "Q", "Akcje", 1000m, 1100m), Holding("B", "R", "Akcje", 1000m, 1100m),
        ];
        var profile = new PivotProfile
        {
            Name = "Najlepsze konto", Dataset = PivotDataset.Holdings, Rows = [nameof(PivotRow.Account)],
            Measures = [new(nameof(PivotRow.ResultPct)), new(nameof(PivotRow.ValuePln))], MaxRowGroups = 1,
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);

        Assert.Equal([("A", 20.00m), (PivotCatalog.OthersLabel, 10.00m)], grid.Rows.Select(r => (r.Label, r.Cells[0].Value!.Value)));

        // To samo w kolumnach: zostaje kolumna o największej wartości komórki, a nie o największej liczbie rekordów.
        var columns = PivotCatalog.BuildGrid(profile with { Rows = [nameof(PivotRow.AssetClass)], Columns = [nameof(PivotRow.Account)], MaxRowGroups = null, MaxColumnGroups = 1 }, rows);
        Assert.Equal(["A", PivotCatalog.OthersLabel], columns.Columns.Select(c => c.Label));
    }

    [Fact]
    public void Row_order_follows_the_chosen_measure_when_measures_are_moved_or_removed()
    {
        IReadOnlyList<PivotRow> rows = [Holding("A", "X", "Akcje", 1000m, 1100m), Holding("B", "Y", "Akcje", 5000m, 5100m), Holding("C", "Z", "Akcje", 200m, 300m)];
        var profile = new PivotProfile
        {
            Name = "Konta", Dataset = PivotDataset.Holdings, Rows = [nameof(PivotRow.Account)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.ResultPct))], SortBy = new(nameof(PivotRow.ValuePln)),
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);
        Assert.Equal((0, "B,A,C"), (grid.SortMeasure, string.Join(',', grid.Rows.Select(r => r.Label))));

        // Miara układu przesunięta na drugie miejsce: wiersze dalej po wartości, a nie po mierze, która zajęła jej miejsce (wynik %: C, A, B).
        var moved = PivotCatalog.BuildGrid(profile with { Measures = [new(nameof(PivotRow.ResultPct)), new(nameof(PivotRow.ValuePln))] }, rows);
        Assert.Equal((1, "B,A,C"), (moved.SortMeasure, string.Join(',', moved.Rows.Select(r => r.Label))));

        // Miara układu usunięta z tabeli: wiersze wracają do kolejności po nazwie.
        var removed = PivotCatalog.BuildGrid(profile with { Measures = [new(nameof(PivotRow.ResultPct))] }, rows);
        Assert.Equal((-1, "A,B,C"), (removed.SortMeasure, string.Join(',', removed.Rows.Select(r => r.Label))));
        Assert.Null(removed.Profile.SortBy);

        // Zapisany profil przenosi miarę układu przez kopię (bilet eksportu, „Zapisz jako”).
        Assert.Equal(profile.SortBy, profile.Duplicate().SortBy);
    }

    [Fact]
    public void Column_groups_get_subtotals_on_screen_and_whole_periods_within_the_limit()
    {
        IReadOnlyList<PivotRow> rows =
        [
            new() { Account = "K1", Year = "2024", Category = "Dom", ExpensePln = 100m }, new() { Account = "K1", Year = "2024", Category = "Auto", ExpensePln = 50m },
            new() { Account = "K1", Year = "2025", Category = "Dom", ExpensePln = 200m }, new() { Account = "K1", Year = "2025", Category = "Auto", ExpensePln = 30m },
            new() { Account = "K1", Year = "2025", Category = "Jedzenie", ExpensePln = 10m }, new() { Account = "K2", Year = "2023", Category = "Dom", ExpensePln = 7m },
        ];
        var profile = new PivotProfile
        {
            Name = "Konto × Rok i kategoria", Dataset = PivotDataset.Expenses, Rows = [nameof(PivotRow.Account)],
            Columns = [nameof(PivotRow.Year), nameof(PivotRow.Category)], Measures = [new(nameof(PivotRow.ExpensePln))],
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);

        // Grupa o kilku kolumnach ma za sobą sumę częściową; rok z jedną kategorią (2023) jej nie potrzebuje.
        Assert.Equal(
            [("2023 / Dom", -1), ("2024 / Auto", -1), ("2024 / Dom", -1), ("2024", 0), ("2025 / Auto", -1), ("2025 / Dom", -1), ("2025 / Jedzenie", -1), ("2025", 0)],
            grid.Columns.Select(c => (c.Label, c.SubtotalLevel)));
        Assert.Equal([null, 50m, 100m, 150m, 30m, 200m, 10m, 240m, 390m], grid.Rows[0].Cells.Select(c => c.Value));
        Assert.Equal([7m, 50m, 100m, 150m, 30m, 200m, 10m, 240m, 397m], grid.Totals!.Select(c => c.Value));

        // Eksport: same kolumny szczegółowe i „Razem” - sumy częściowe policzyłby arkusz podwójnie.
        var export = PivotCatalog.BuildExport(profile, rows);
        Assert.Equal(["2023 / Dom", "2024 / Auto", "2024 / Dom", "2025 / Auto", "2025 / Dom", "2025 / Jedzenie", "Razem"], export.ColumnLabels);
        Assert.Equal([null, 50m, 100m, 30m, 200m, 10m, 390m], export.Rows[0].Values);

        // Limit kolumn przy czasie liczy okresy: najnowszy rok zostaje ze wszystkimi kategoriami, starsze lata stoją razem przed nim.
        var latest = PivotCatalog.BuildGrid(profile with { MaxColumnGroups = 1 }, rows);
        Assert.Equal(
            [(PivotCatalog.EarlierLabel, true, -1), ("2025 / Auto", false, -1), ("2025 / Dom", false, -1), ("2025 / Jedzenie", false, -1), ("2025", false, 0)],
            latest.Columns.Select(c => (c.Label, c.IsRest, c.SubtotalLevel)));
        Assert.Equal([150m, 30m, 200m, 10m, 240m, 390m], latest.Rows[0].Cells.Select(c => c.Value));
        Assert.Equal(0, latest.HiddenColumns);
    }

    [Fact]
    public void Row_of_a_single_instrument_carries_its_id_for_the_link()
    {
        var (x, y) = (Guid.NewGuid(), Guid.NewGuid());
        static PivotRow Of(string account, string symbol, Guid instrumentId) => new() { Account = account, Symbol = symbol, InstrumentId = instrumentId, ValuePln = 100m };
        IReadOnlyList<PivotRow> rows = [Of("A", "X", x), Of("B", "X", x), Of("A", "Y", y), Of("B", "Y", Guid.NewGuid())];
        var profile = new PivotProfile
        {
            Name = "Walory", Dataset = PivotDataset.Holdings, Rows = [nameof(PivotRow.Symbol), nameof(PivotRow.Account)], Measures = [new(nameof(PivotRow.ValuePln))],
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);

        // Walor „X” to wszędzie ten sam walor; pod symbolem „Y” są dwa różne walory - odnośnik nie wie, dokąd prowadzić.
        Assert.Equal([("X", (Guid?)x), ("Y", null)], grid.Rows.Select(r => (r.Label, r.InstrumentId)));
        // Wiersz innego wymiaru (konto) nie jest walorem, choć wszystkie jego rekordy dotyczą jednego.
        Assert.All(grid.Rows[0].Children, child => Assert.Null(child.InstrumentId));
    }

    [Fact]
    public void Quote_refresh_alone_does_not_change_the_version_of_instrument_data()
    {
        var events = new AppEvents();

        events.RaiseMarketDataUpdated(quotesOnly: true);
        Assert.Equal((1L, 0L), (events.MarketVersion, events.CatalogVersion));

        // Każde inne zgłoszenie (poprawka waloru, sektory, serie obligacji) odnawia też dane, które od kursów nie zależą.
        events.RaiseMarketDataUpdated();
        Assert.Equal((2L, 1L), (events.MarketVersion, events.CatalogVersion));
    }

    [Fact]
    public void Too_many_columns_are_cut_to_the_largest_with_the_rest_together_and_mixed_currencies_stay_without_a_sum()
    {
        var rows = Enumerable.Range(1, PivotCatalog.HardMaxColumns + 10)
            .Select(i => new PivotRow { Category = "Zakupy", Counterparty = $"Sklep {i:000}", ExpensePln = i }).ToList();
        var profile = new PivotProfile
        {
            Name = "Kontrahenci w kolumnach", Dataset = PivotDataset.Expenses, Rows = [nameof(PivotRow.Category)], Columns = [nameof(PivotRow.Counterparty)],
            Measures = [new(nameof(PivotRow.ExpensePln))],
        };

        var grid = PivotCatalog.BuildGrid(profile, rows);

        Assert.Equal((PivotCatalog.HardMaxColumns + 1, 10), (grid.Columns.Count, grid.HiddenColumns));
        Assert.Equal(("Sklep 011", PivotCatalog.OthersLabel), (grid.Columns[0].Label, grid.Columns[^1].Label)); // dziesięć najmniejszych w reszcie
        Assert.Equal(55m, grid.Rows[0].Cells[PivotCatalog.HardMaxColumns].Value);                                // 1 + 2 + … + 10

        // Miara w walucie oryginalnej: komórka jednej waluty niesie jej kod, komórka dwóch walut zostaje bez sumy.
        IReadOnlyList<PivotRow> mixed = [Holding("A", "X", "Akcje", 100m, 110m, "USD"), Holding("A", "Y", "Akcje", 100m, 120m, "EUR"), Holding("B", "Z", "Akcje", 50m, 60m, "USD")];
        var orig = PivotCatalog.BuildGrid(new PivotProfile
        {
            Name = "Waluty", Dataset = PivotDataset.Holdings, Rows = [nameof(PivotRow.Account)], Measures = [new(nameof(PivotRow.ValueOrig)), new(nameof(PivotRow.Count))],
        }, mixed);
        Assert.Equal((null, null, true), (orig.Rows[0].Cells[0].Value, orig.Rows[0].Cells[0].Currency, orig.Rows[0].Cells[0].MixedCurrencies));
        Assert.Equal((60m, "USD", false), (orig.Rows[1].Cells[0].Value, orig.Rows[1].Cells[0].Currency, orig.Rows[1].Cells[0].MixedCurrencies));
        Assert.Equal(2m, orig.Rows[0].Cells[1].Value);
    }

    [Fact]
    public void Every_built_in_template_uses_fields_of_its_source_and_every_source_has_one()
    {
        Assert.Equal(PivotCatalog.BuiltInProfiles.Count, PivotCatalog.BuiltInProfiles.Select(p => p.Id).Distinct().Count());
        Assert.All(PivotCatalog.Datasets, dataset => Assert.Contains(PivotCatalog.BuiltInProfiles, p => p.Dataset == dataset));
        Assert.All(PivotCatalog.BuiltInProfiles, template =>
        {
            // Oczyszczenie niczego nie wyrzuca: pola, miary, filtry i miara układu należą do źródła szablonu.
            var clean = PivotCatalog.Sanitize(template);
            Assert.Equal(template.Rows, clean.Rows);
            Assert.Equal(template.Columns, clean.Columns);
            Assert.Equal(template.Measures, clean.Measures);
            Assert.Equal(template.SortBy, clean.SortBy);
            Assert.Equal(template.Filters.Keys, clean.Filters.Keys);
            Assert.True(template.IsBuiltIn);
            Assert.DoesNotContain(template.Measures, m => m.Aggregate != PivotAggregateKind.Sum && PivotCatalog.FindField(template.Dataset, m.Field)!.IsWeightedRatio);
        });
    }

    [Fact]
    public async Task Tax_fee_and_expense_share_percentages_come_from_sums_of_the_cell()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "XTB");
        var stock = await host.AddInstrumentAsync("PKN.WA", 65m, "PLN", "EQUITY", "WSE", name: "Orlen");
        await host.DepositAsync(user.Id, account, 5000m, new DateTime(2025, 2, 1));
        await host.TradeAsync(user.Id, account, stock, TransactionType.Buy, 10m, 60m, new DateTime(2025, 2, 10), fee: 6m);
        await host.TradeAsync(user.Id, account, stock, TransactionType.Buy, 10m, 140m, new DateTime(2025, 3, 10), fee: 2m);
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 40m, new DateTime(2025, 6, 15), tax: 7.60m, instrumentId: stock.Id);
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 60m, new DateTime(2025, 9, 15), instrumentId: stock.Id);
        var bank = host.Get<BankService>();
        await bank.SaveManualTransactionAsync(user.Id, null, new ManualBankTransactionInput(null, new DateOnly(2025, 6, 20), -120m, BankTransactionKind.Expense, "Zakupy spożywcze"));
        await bank.SaveManualTransactionAsync(user.Id, null, new ManualBankTransactionInput(null, new DateOnly(2025, 7, 2), -80m, BankTransactionKind.Expense, "Paliwo"));
        var pivot = host.Get<PivotService>();

        // Prowizje: 8 zł od 2000 zł obrotu = 0,40% (średnia z 1,00% i 0,14% dałaby 0,57%).
        var trades = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Transactions);
        var fees = PivotCatalog.BuildGrid(PivotCatalog.BuiltInProfiles.Single(p => p.Id == "builtin-tx-fees"), PivotCatalog.ApplyFilters(trades, PivotCatalog.BuiltInProfiles.Single(p => p.Id == "builtin-tx-fees")));
        Assert.Equal([2000m, 8m, 0.40m], fees.Rows[0].Cells.Take(3).Select(c => c.Value));
        // Bez filtra rodzaju w tym samym wierszu jest wpłata 5000 zł i dywidendy - procent dalej liczy się od obrotu kupna i sprzedaży.
        var unfiltered = PivotCatalog.BuildGrid(PivotCatalog.BuiltInProfiles.Single(p => p.Id == "builtin-tx-fees") with { Filters = new(StringComparer.Ordinal) }, trades);
        Assert.True(unfiltered.Rows[0].Cells[0].Value > 7000m);
        Assert.Equal(0.40m, unfiltered.Rows[0].Cells[2].Value);
        Assert.All(trades.Where(r => r.Type == TransactionType.Buy.DisplayName()), r => Assert.Equal(stock.Id, r.InstrumentId));
        Assert.Equal(("02 luty", "XTB"), (trades.Single(r => r.Month == "2025-02" && r.Type == TransactionType.Buy.DisplayName()).MonthOfYear, trades[0].Institution));

        // Podatek od dywidend: 7,60 zł od 100 zł brutto = 7,60% (jedna wypłata z podatkiem 19%, druga bez).
        var income = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Income);
        var tax = PivotCatalog.BuildGrid(PivotCatalog.BuiltInProfiles.Single(p => p.Id == "builtin-income-country-tax"), income);
        Assert.Equal([100m, 7.60m, 7.60m], tax.Totals!.Take(3).Select(c => c.Value));
        Assert.Equal([19.00m, 0m], income.OrderBy(r => r.Month).Select(r => r.TaxPct));

        // Udział w wydatkach: 120 z 200 zł.
        var expenses = await pivot.GetRowsAsync(user.Id, user.Id, PivotDataset.Expenses);
        var share = PivotCatalog.BuildGrid(new PivotProfile
        {
            Name = "Udział", Dataset = PivotDataset.Expenses, Rows = [nameof(PivotRow.Counterparty)],
            Measures = [new(nameof(PivotRow.ExpensePln)), new(nameof(PivotRow.ExpenseSharePct))], SortBy = new(nameof(PivotRow.ExpensePln)),
        }, expenses);
        Assert.Equal([(120m, 60.00m), (80m, 40.00m)], share.Rows.Select(r => (r.Cells[0].Value!.Value, r.Cells[1].Value!.Value)));
        Assert.Equal(["06 czerwiec", "07 lipiec"], expenses.OrderBy(r => r.Month).Select(r => r.MonthOfYear));
    }

    [Fact]
    public void Original_currency_measures_aggregate_within_same_currency_and_suppress_mixed_currency_totals()
    {
        IReadOnlyList<PivotRow> usdRows =
        [
            new() { Currency = "USD", Symbol = "MSFT", ValueOrig = 1200m, CostOrig = 1000m, ResultOrig = 200m, ResultOrigPct = 20m },
            new() { Currency = "USD", Symbol = "AAPL", ValueOrig = 3300m, CostOrig = 3000m, ResultOrig = 300m, ResultOrigPct = 10m },
        ];
        IReadOnlyList<PivotRow> mixedRows =
        [
            usdRows[0],
            new() { Currency = "PLN", Symbol = "PKN.WA", ValueOrig = 650m, CostOrig = 600m, ResultOrig = 50m, ResultOrigPct = 8.33m },
        ];

        // Jedna waluta (USD): sumy i ważony Wynik % (waluta) = 500 / 4000 = 12.50%.
        Assert.Equal("USD", PivotCatalog.SingleCurrency(usdRows));
        Assert.Equal(4500m, PivotCatalog.ComputeCell(usdRows, new(nameof(PivotRow.ValueOrig)), 0m));
        Assert.Equal(4000m, PivotCatalog.ComputeCell(usdRows, new(nameof(PivotRow.CostOrig)), 0m));
        Assert.Equal(500m, PivotCatalog.ComputeCell(usdRows, new(nameof(PivotRow.ResultOrig)), 0m));
        Assert.Equal(12.50m, PivotCatalog.ComputeCell(usdRows, new(nameof(PivotRow.ResultOrigPct)), 0m));

        // Mieszane waluty (USD + PLN): agregacja walutowa zwraca null, żeby nie sumować USD z PLN; liczba (Count) nadal działa.
        Assert.Null(PivotCatalog.SingleCurrency(mixedRows));
        Assert.Null(PivotCatalog.ComputeCell(mixedRows, new(nameof(PivotRow.ValueOrig)), 0m));
        Assert.Null(PivotCatalog.ComputeCell(mixedRows, new(nameof(PivotRow.ResultOrig)), 0m));
        Assert.Null(PivotCatalog.ComputeCell(mixedRows, new(nameof(PivotRow.ResultOrigPct)), 0m));
        Assert.Equal(2m, PivotCatalog.ComputeCell(mixedRows, new(nameof(PivotRow.ValueOrig), PivotAggregateKind.Count), 0m));
    }
}
