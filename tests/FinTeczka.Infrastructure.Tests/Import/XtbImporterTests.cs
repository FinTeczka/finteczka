using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;
using FinTeczka.Infrastructure.Tests.TestSupport;

using static FinTeczka.Infrastructure.Tests.Import.XtbSamples;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Raporty XLSX z xStation - dane syntetyczne o układzie zgodnym z eksportem XTB (czasy w UTC).</summary>
public class XtbImporterTests
{
    private static object?[][] Preamble(string account, string title) =>
    [
        ["Account number", account],
        [title],
        ["Date from (UTC)", U(2024, 12, 31, 23)],
        ["Date to (UTC)", U(2025, 3, 31, 20)],
    ];

    private static ImportFile PlnReport() => new("PLN_1_2025-01-01_2025-03-31.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Preamble("1", "Cash Operations"),
            CashHeader,
            ["Deposit", null, null, null, U(2025, 1, 2, 8), 10000, "101", "Deposit via blik", "My Trades", null],
            ["Stock purchase", "Orlen", "PKN.PL", "STOCK", U(2025, 1, 3, 9), -623, "103", "OPEN BUY 10 @ 62.30", "My Trades", "501"],
            ["Transfer", null, null, null, U(2025, 1, 5, 11), -4000, "102", "Transfer to USD account", "My Trades", null],
            ["Free funds interest", null, null, null, U(2025, 2, 3, 11), 3.62m, "107", "Free-funds Interest 2025-01", "My Trades", null],
            ["Free funds interest tax", null, null, null, U(2025, 2, 3, 10, 59), -0.69m, "108", "Free-funds Interest Tax 2025-01", "My Trades", null],
            ["Mystery bonus", null, null, null, U(2025, 2, 10), 1, "109", "?", "My Trades", null],
            ["Stock sell", "PZU", "PZU.PL", "STOCK", U(2025, 2, 20, 10), 450, "104", "CLOSE BUY 10 @ 45.00", "My Trades", "400"],
            ["Dividend", "PZU", "PZU.PL", "STOCK", U(2025, 3, 10, 9), 48, "105", "PZU.PL PLN 4.8000/ SHR", "My Trades", null],
            ["Withholding tax", "PZU", "PZU.PL", "STOCK", U(2025, 3, 10, 9, 0, 5), -9, "106", "PZU.PL PLN WHT 19%", "My Trades", null],
            ["Total", null, null, null, null, 5869.93m],
        ]),
        ("Closed Positions", [
            .. Preamble("1", "Closed Positions"),
            ClosedHeader,
            ["PZU", "PZU.PL", "STOCK", "BUY", 10, 40, U(2024, 6, 3, 8), 45, U(2025, 2, 20, 10), "My Trades", 50, 50, 400, 450, null, null, 0, null, 0, 0, null, null, "Web", "400", null],
            ["KGHM", "KGH.PL", "STOCK", "BUY", 2, 150, U(2024, 10, 1, 8), 160, U(2025, 3, 3, 10), "My Trades", 20, 20, 300, 320, null, null, 0, null, 0, 0, null, null, "Web", "402", null],
            ["Profit/loss", null, null, null, null, null, null, null, null, null, 70, 70],
        ]),
        ("Open Positions", [
            ["Account number", "1"],
            ["Open Positions"],
            ["Data as of report generated", U(2025, 3, 31, 20)],
            ["Product", "Metric", "Amount", "Currency"],
            ["My Trades", "Open position value", 1200, "PLN"],
            OpenHeader,
            ["My Trades", "Orlen", "PKN.PL", "STOCK", null, 10, 700, null, 62.3m, null, null, null, 12.36m, 77, 77],
            ["My Trades", "501", "PKN.PL", null, "BUY", 10, 700, 70, 62.3m, U(2025, 1, 3, 9), null, null, 12.36m, 77, 77],
            ["My Trades", "CD Projekt", "CDR.PL", "STOCK", null, 2, 500, null, 200, null, null, null, 25, 100, 100],
            ["My Trades", "300", "CDR.PL", null, "BUY", 2, 500, 250, 200, U(2024, 5, 6, 7), null, null, 25, 100, 100],
        ])));

    private static ImportFile UsdReport() => new("USD_2_2025-01-01_2025-03-31.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Preamble("2", "Cash Operations"),
            CashHeader,
            ["Transfer", null, null, null, U(2025, 1, 5, 11, 0, 40), 1000, "201", "Transfer from PLN account", "My Trades", null],
            ["Stock purchase", "Apple", "AAPL.US", "STOCK", U(2025, 1, 6, 15, 30), -370.4m, "202", "OPEN BUY AAPL.US 2 @ 185.20", "My Trades", "601"],
            ["Close trade", "OIL", "OIL", "CFD", U(2025, 2, 11, 13), 4.2m, "203", "Profit of position #9", "My Trades", "900"],
            ["Swap", "OIL", "OIL", "CFD", U(2025, 2, 11, 13), -1.3m, "204", "Swap of position #9", "My Trades", "900"],
            ["Swap", "OIL", "OIL", "CFD", U(2025, 3, 20, 22), -0.45m, "205", "Swap of position #10", "My Trades", "901"], // pozycja wciąż otwarta
        ]),
        ("Closed Positions", [
            .. Preamble("2", "Closed Positions"),
            ClosedHeader,
            ["OIL", "OIL", "CFD", "SELL", 0.05m, 80.40m, U(2025, 2, 10), 80.26m, U(2025, 2, 11, 13), "My Trades", 2.9m, 4.2m, null, null, null, null, 0, 402.0m, -1.3m, 0, null, null, "Android", "900", null],
        ]),
        ("Open Positions", [
            ["Account number", "2"],
            ["Open Positions"],
            ["Product", "Metric", "Amount", "Currency"],
            ["My Trades", "Open position value", 1270, "USD"],
            OpenHeader,
            ["My Trades", "Samsung", "SMSN.UK", "STOCK", null, 1, 900, null, 875, null, null, null, 2.86m, 25, 25],
            ["My Trades", "616", "SMSN.UK", null, "BUY", 1, 900, 900, 875, U(2025, 2, 3, 12, 36), null, null, 2.86m, 25, 25],
            ["My Trades", "601", "AAPL.US", null, "BUY", 2, 370, 185, 185.2m, U(2025, 1, 6, 15, 30), null, null, 0, -0.4m, -0.4m],
        ])));

    private static decimal Shares(ImportParseResult result, string ticker) => result.Transactions.Where(t => t.InstrumentKey == ticker).Sum(t =>
        t.Type is TransactionType.Buy or TransactionType.DeliveryIn ? t.Quantity : t.Type is TransactionType.Sell ? -t.Quantity : 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Partial_fills_and_partial_closes_give_the_open_positions_volume_and_cash_in_any_file_order(bool newerFirst)
    {
        ImportFile[] files = newerFirst ? [Pkn2024(), Pkn2023()] : [Pkn2023(), Pkn2024()];
        var result = _importer.Parse(files).WithDefaultRules(_importer);

        Assert.Equal(90m, Shares(result, "PKN.PL")); // 6 zakupów (90) + 20 + 15 + 28 kupionych i sprzedanych
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.DeliveryIn); // cała historia w raportach
        Assert.Equal(2, result.Transactions.Count(t => t.Type == TransactionType.Buy && t.Price == 57.40m)); // obie części zlecenia 16/20 + 4/20
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
        // Saldo = suma wierszy Total obu raportów; anulowany zakup i korekta dywidendy znoszą się, zwrot podatku osobno.
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal) || w.Contains("Open Positions", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("anulowany korektą", StringComparison.Ordinal));
        // Pary oryginał-korekta zostawiają ślad bez wpływu na saldo - zastąpi oryginał zapisany z wcześniejszego raportu.
        var cancellations = result.Transactions.Where(t => t.IsCancellation).ToList();
        Assert.Equal(2, cancellations.Count);
        Assert.All(cancellations, c => Assert.Equal((TransactionType.CashTransfer, c.CashKey, c.GrossAmount), (c.Type, c.CounterCashKey, c.CounterAmount!.Value)));
        Assert.All(cancellations, c => Assert.Equal(c.ExternalId, ImportedTransaction.CombineIds(c.Parts!.Select(p => p.ExternalId))));
        var dividend = Assert.Single(result.Transactions, t => t.Type == TransactionType.Dividend);
        Assert.Equal((95m, 18.05m), (dividend.GrossAmount, dividend.Tax));
        var refund = Assert.Single(result.Transactions, t => t.Type == TransactionType.TaxRefund);
        Assert.Equal(("PKN.PL", 5m), (refund.InstrumentKey, refund.GrossAmount)); // spółka z wiersza - PIT-38 dopasuje zwrot do jej wypłaty
    }

    [Fact]
    public void Purchases_sales_and_recreated_lots_carry_the_position_number_so_a_chosen_position_can_be_sold()
    {
        var result = _importer.Parse([PlnReport()]).WithDefaultRules(_importer);

        Assert.Equal("xtb:501", Assert.Single(result.Transactions, t => t.Type == TransactionType.Buy && t.InstrumentKey == "PKN.PL").LotKey);
        Assert.Equal("xtb:400", Assert.Single(result.Transactions, t => t.Type == TransactionType.Sell && t.InstrumentKey == "PZU.PL").LotKey);
        Assert.Equal("xtb:400", Assert.Single(result.Transactions, t => t.Type == TransactionType.DeliveryIn && t.InstrumentKey == "PZU.PL").LotKey);
        // Sprzedaż bez operacji gotówkowej - z arkusza Closed Positions, też z numerem pozycji.
        Assert.Equal("xtb:402", Assert.Single(result.Transactions, t => t.Type == TransactionType.Sell && t.InstrumentKey == "KGH.PL").LotKey);
    }

    [Fact]
    public void Later_report_alone_recreates_only_positions_bought_before_its_period()
    {
        var result = _importer.Parse([Pkn2024()]).WithDefaultRules(_importer);

        Assert.Equal(90m, Shares(result, "PKN.PL"));
        Assert.Equal(["xtb:pos:235", "xtb:pos:236", "xtb:pos:237"],
            result.Transactions.Where(t => t.Type == TransactionType.DeliveryIn).Select(t => t.ExternalId).Order());
    }

    [Fact]
    public void Equal_partial_closes_in_the_same_second_both_count_towards_the_lot_bought_before_the_period()
    {
        var report = new ImportFile("PLN_7_2025-01-01_2025-12-31.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("7", "Cash Operations", U(2024, 12, 31, 23), U(2025, 12, 31, 23)),
                CashHeader,
                Pkn("Stock sell", U(2025, 4, 2), 700m, "40", "CLOSE BUY 10/20 @ 70.00", "300"),
                Pkn("Stock sell", U(2025, 4, 2), 700m, "41", "CLOSE BUY 10/20 @ 70.00", "300"),
                ["Total", null, null, null, null, 1400m],
            ]),
            ("Closed Positions", [
                .. Period("7", "Closed Positions", U(2024, 12, 31, 23), U(2025, 12, 31, 23)),
                ClosedHeader,
                PknClosed(10, 50m, U(2024, 3, 1), 70m, U(2025, 4, 2), "300"),
                PknClosed(10, 50m, U(2024, 3, 1), 70m, U(2025, 4, 2), "300"),
            ]),
            ("Open Positions", [["Account number", "7"], ["Open Positions"], ["Data as of report generated", U(2025, 12, 31, 23)], OpenHeader])));

        foreach (ImportFile[] files in new[] { new[] { report }, [report, report with { FileName = "PLN_7_kopia.xlsx" }] })
        {
            var result = _importer.Parse(files).WithDefaultRules(_importer);

            // 20 szt. kupionych w 2024 r. (dwa identyczne wiersze zamknięcia to dwie części zlecenia), sprzedane w dwóch częściach.
            var lot = Assert.Single(result.Transactions, t => t.Type == TransactionType.DeliveryIn);
            Assert.Equal((20m, 1_000m), (lot.Quantity, lot.GrossAmount));
            if (files.Length == 1)
            {
                Assert.Equal(0m, Shares(result, "PKN.PL")); // kopię operacji gotówkowych pominie import (te same identyfikatory)
            }
        }
    }

    [Fact]
    public void Open_positions_sheet_generated_long_after_the_period_warns_about_possibly_too_small_lots()
    {
        // Raport 2023 z arkuszem pozycji z końca 2024 r. - wolumen partii sprzed okresu nie zna sprzedaży po 2023 r.
        var alone = _importer.Parse([Pkn2023()]).WithDefaultRules(_importer);
        Assert.Contains(alone.Warnings, w => w.Contains("Open Positions jest z 2024-12-31", StringComparison.Ordinal));
        Assert.All(alone.Transactions.Where(t => t.Type == TransactionType.DeliveryIn), t => Assert.True(t.IsReconstructedLot));

        var both = _importer.Parse([Pkn2023(), Pkn2024()]).WithDefaultRules(_importer);
        Assert.DoesNotContain(both.Warnings, w => w.Contains("Open Positions jest z", StringComparison.Ordinal));
    }

    [Fact]
    public void Stamp_duty_is_added_to_the_purchase_of_the_same_company()
    {
        var gbp = new ImportFile("GBP_9_2025-01-01_2025-03-31.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Preamble("9", "Cash Operations"),
            CashHeader,
            ["Stock purchase", "Imperial Brands", "IMB.UK", "STOCK", U(2025, 1, 10, 10), -300m, "1", "OPEN BUY 10 @ 30.00", "My Trades", "70"],
            ["Stock purchase", "Unilever", "ULVR.UK", "STOCK", U(2025, 1, 10, 11), -450m, "2", "OPEN BUY 10 @ 45.00", "My Trades", "71"],
            ["Stamp duty", "Imperial Brands", "IMB.UK", "STOCK", U(2025, 1, 10, 10, 0, 2), -1.5m, "3", "Stamp duty IMB.UK", "My Trades", null],
        ])));

        var result = _importer.Parse([gbp]).WithDefaultRules(_importer);

        Assert.Equal(1.5m, result.Transactions.Single(t => t.InstrumentKey == "IMB.UK").Fee);
        Assert.Equal(0m, result.Transactions.Single(t => t.InstrumentKey == "ULVR.UK").Fee);
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Fee);
    }

    [Fact]
    public void Spinoff_paid_in_cash_is_income_from_the_parent_company()
    {
        var usd = new ImportFile("USD_9_2024-01-01_2024-12-31.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Preamble("9", "Cash Operations"),
            CashHeader,
            ["Stock purchase", "3M", "MMM.US", "STOCK", U(2024, 1, 10, 15), -95m, "1", "OPEN BUY 1 @ 95.00", "My Trades", "80"],
            ["Spinoff", "3M", "MMM.US", "STOCK", U(2024, 4, 3, 14, 0, 4), 16.78m, "2", "MMM.US USD 16.7800/ SHR", "My Trades", "80"],
            ["Total", null, null, null, null, -78.22m],
        ])));

        var result = _importer.Parse([usd]).WithDefaultRules(_importer);

        var spinoff = Assert.Single(result.Transactions, t => t.SourceLabel == "Spinoff");
        // Przychód ze zbycia papierów (XTB wykazuje go w PIT-8C), a nie dywidenda.
        Assert.Equal((TransactionType.CashInLieu, "MMM.US", 16.78m, false), (spinoff.Type, spinoff.InstrumentKey, spinoff.GrossAmount, spinoff.IsUnclassified));
        Assert.Equal(1m, result.Transactions.Single(t => t.Type == TransactionType.Buy).Quantity); // bez akcji nowej spółki
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
        // Wypłata dotyczy pozycji z wiersza (jej koszt nabycia przejmuje) - liczba akcji i stawka z komentarza, a dla znanego wydzielenia
        // 3M → Solventum także część kosztu (16,78 / 106,07) i współczynnik korekty ceny nabycia pozostałych akcji, jak w PIT-8C XTB.
        Assert.Equal(("xtb:80", 1m, 16.78m, 0.158197m, 0.8366m), (spinoff.LotKey, spinoff.Quantity, spinoff.Price, spinoff.CostShare, spinoff.SplitRatio));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("wydzielenie", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_cash_spinoff_is_imported_without_cost_and_reported()
    {
        var usd = new ImportFile("USD_9_2025-01-01_2025-12-31.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Preamble("9", "Cash Operations"),
            CashHeader,
            ["Stock purchase", "Acme", "ACME.US", "STOCK", U(2025, 1, 10, 15), -200m, "1", "OPEN BUY 2 @ 100.00", "My Trades", "81"],
            ["Spinoff", "Acme", "ACME.US", "STOCK", U(2025, 3, 3, 14), 5m, "2", "ACME.US USD 2.5000/ SHR", "My Trades", "81"],
            ["Spinoff", "Acme", "ACME.US", "STOCK", U(2025, 3, 3, 14), 2.5m, "3", "ACME.US USD 2.5000/ SHR", "My Trades", "82"],
            ["Total", null, null, null, null, -192.5m],
        ])));

        var result = _importer.Parse([usd]).WithDefaultRules(_importer);

        var payouts = result.Transactions.Where(t => t.Type == TransactionType.CashInLieu).OrderBy(t => t.LotKey).ToList();
        Assert.Equal([("xtb:81", 2m, null), ("xtb:82", 1m, null)], payouts.Select(t => (t.LotKey, t.Quantity, t.CostShare)));
        Assert.Single(result.Warnings, w => w.StartsWith("ACME.US: wydzielenie rozliczone gotówką 2025-03-03", StringComparison.Ordinal)); // raz na zdarzenie
    }

    [Fact]
    public void Stamp_duty_booked_a_day_after_the_purchase_is_added_to_the_purchase_named_in_its_comment()
    {
        var pln = new ImportFile("PLN_9_2024-03-01_2024-03-31.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Preamble("9", "Cash Operations"),
            CashHeader,
            ["Stock purchase", "Tesco", "TSCO.UK", "STOCK", U(2024, 3, 5, 9), -900m, "1", "OPEN BUY 10 @ 17.50", "My Trades", "91"],
            ["Stamp duty", "Tesco", "TSCO.UK", "STOCK", U(2024, 3, 6, 14), -4.50m, "2", "UK Stamp Duty adj TSCO.UK 20240305", "My Trades", null],
            ["Total", null, null, null, null, -904.50m],
        ])));

        var result = _importer.Parse([pln]).WithDefaultRules(_importer);

        var buy = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.Buy, 900m, 4.50m), (buy.Type, buy.GrossAmount, buy.Fee)); // koszt nabycia, nie osobna opłata
    }

    [Fact]
    public void Stamp_duty_charged_once_for_two_purchases_of_a_day_is_split_between_them_by_value()
    {
        var pln = new ImportFile("PLN_9_2024-04-01_2024-04-30.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Preamble("9", "Cash Operations"),
            CashHeader,
            ["Stock purchase", "Tesco", "TSCO.UK", "STOCK", U(2024, 4, 10, 9), -900m, "1", "OPEN BUY 10 @ 17.50", "My Trades", "92"],
            ["Stock purchase", "Tesco", "TSCO.UK", "STOCK", U(2024, 4, 10, 14), -300m, "2", "OPEN BUY 3 @ 17.40", "My Trades", "93"],
            ["Stamp duty", "Tesco", "TSCO.UK", "STOCK", U(2024, 4, 11, 15), -6.03m, "3", "UK Stamp Duty adj TSCO.UK 20240410", "My Trades", null],
            ["Total", null, null, null, null, -1206.03m],
        ])));

        var result = _importer.Parse([pln]).WithDefaultRules(_importer);

        Assert.Equal([(900m, 4.52m), (300m, 1.51m)], result.Transactions.OrderBy(t => t.Date).Select(t => (t.GrossAmount, t.Fee)));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Fee); // cała opłata w koszcie nabycia, co do grosza
    }

    [Fact]
    public void Withholding_tax_is_paired_with_the_dividend_row_it_was_computed_from()
    {
        // Dywidenda zaksięgowana osobno dla dwóch pozycji tej samej spółki: podatek 15% należy do wiersza, od którego go policzono,
        // także gdy w czasie bliżej mu do drugiego.
        var usd = new ImportFile("USD_9_2025-01-01_2025-12-31.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Preamble("9", "Cash Operations"),
            CashHeader,
            ["Withholding tax", "Acme", "ACME.US", "STOCK", U(2025, 6, 12, 10, 0, 3), -1.50m, "11", "ACME.US USD WHT 15%", "My Trades", null],
            ["Withholding tax", "Acme", "ACME.US", "STOCK", U(2025, 6, 12, 10, 0, 1), -0.30m, "12", "ACME.US USD WHT 15%", "My Trades", null],
            ["Dividend", "Acme", "ACME.US", "STOCK", U(2025, 6, 12, 10, 0, 2), 2.00m, "13", "ACME.US USD 2.0000/ SHR", "My Trades", null],
            ["Dividend", "Acme", "ACME.US", "STOCK", U(2025, 6, 12, 10, 0, 2), 10.00m, "14", "ACME.US USD 2.0000/ SHR", "My Trades", null],
            ["Total", null, null, null, null, 10.20m],
        ])));

        var result = _importer.Parse([usd]).WithDefaultRules(_importer);

        var dividends = result.Transactions.Where(t => t.Type == TransactionType.Dividend).OrderBy(t => t.GrossAmount).ToList();
        Assert.Equal([(2.00m, 0.30m), (10.00m, 1.50m)], dividends.Select(d => (d.GrossAmount, d.Tax)));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Tax);
    }

    private readonly XtbImporter _importer = new();

    [Fact]
    public void Reports_of_all_currency_accounts_form_separate_mappable_accounts_per_currency()
    {
        var result = _importer.Parse([PlnReport(), UsdReport()]).WithDefaultRules(_importer);

        Assert.Equal(2, result.Accounts.Count);
        var (pln, usd) = (result.Accounts[0], result.Accounts[1]);
        Assert.Equal(("xtb-PLN", "XTB PLN", BrokerKind.Xtb, "PLN", "1"), (pln.Key, pln.Name, pln.Broker, pln.BaseCurrency, pln.AccountNumber));
        Assert.Equal(["xtb-cash-PLN"], pln.CashAccounts.Select(c => c.Key));
        Assert.Equal(["xtb-sec-PLN"], pln.SecuritiesAccounts.Select(s => s.Key));
        Assert.Equal(("xtb-USD", "XTB USD", BrokerKind.Xtb, "USD", "2"), (usd.Key, usd.Name, usd.Broker, usd.BaseCurrency, usd.AccountNumber));
        Assert.Equal(["xtb-cash-USD"], usd.CashAccounts.Select(c => c.Key));
        Assert.Equal(["xtb-sec-USD"], usd.SecuritiesAccounts.Select(s => s.Key));
        Assert.Equal(new DateOnly(2025, 1, 1), result.PeriodFrom);
        Assert.Equal(new DateOnly(2025, 3, 31), result.PeriodTo);
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
        Assert.All(result.Transactions.Where(t => t.InstrumentKey is not null), t => Assert.Contains(result.Instruments, i => i.Key == t.InstrumentKey));
    }

    [Fact]
    public void Cash_operations_are_mapped_with_local_time_and_paired_taxes()
    {
        var result = _importer.Parse([PlnReport(), UsdReport()]).WithDefaultRules(_importer);
        var byId = result.Transactions.ToDictionary(t => t.ExternalId!);

        var deposit = byId["xtb:op:101"];
        Assert.Equal(TransactionType.Deposit, deposit.Type);
        Assert.Equal(new DateTime(2025, 1, 2, 9, 0, 0), deposit.Date); // UTC+1
        Assert.Equal(10000m, deposit.GrossAmount);

        var buy = byId["xtb:op:103||xtb:pos:501"]; // pierwsza część zakupu niesie numer pozycji
        Assert.Equal(TransactionType.Buy, buy.Type);
        Assert.Equal("PKN.PL", buy.InstrumentKey);
        Assert.Equal((10m, 62.30m, 623m, 1m), (buy.Quantity, buy.Price, buy.GrossAmount, buy.FxRate));
        Assert.Equal(("xtb-cash-PLN", "xtb-sec-PLN", "PLN"), (buy.CashKey, buy.SecuritiesKey, buy.PriceCurrency));

        var dividend = byId["xtb:op:105"];
        Assert.Equal((TransactionType.Dividend, 48m, 9m), (dividend.Type, dividend.GrossAmount, dividend.Tax));
        Assert.Equal("PZU.PL", dividend.InstrumentKey);
        Assert.DoesNotContain("xtb:op:106", byId.Keys); // podatek u źródła dołączony do dywidendy

        var interest = byId["xtb:op:107"];
        Assert.Equal((TransactionType.Interest, 3.62m, 0.69m), (interest.Type, interest.GrossAmount, interest.Tax));
        Assert.DoesNotContain("xtb:op:108", byId.Keys);

        // Wymiana z identyfikatorami obu stron - sama strona USD z innego importu nie zapisze się drugi raz jako wpłata.
        var exchange = byId["xtb:op:102||xtb:op:201"];
        Assert.Equal(TransactionType.CurrencyExchange, exchange.Type);
        Assert.Equal(("xtb-cash-PLN", 4000m, "xtb-cash-USD", 1000m), (exchange.CashKey, exchange.GrossAmount, exchange.CounterCashKey, exchange.CounterAmount));
        Assert.DoesNotContain("xtb:op:201", byId.Keys);

        Assert.Contains(result.Transactions, t => t.IsUnclassified && t.SourceLabel!.StartsWith("Mystery bonus", StringComparison.Ordinal));
    }

    [Fact]
    public void Positions_opened_before_the_report_are_recreated_as_deliveries_keyed_by_position()
    {
        var result = _importer.Parse([PlnReport(), UsdReport()]).WithDefaultRules(_importer);
        var byId = result.Transactions.ToDictionary(t => t.ExternalId!);

        // Sprzedaż z Cash Operations + partia z Closed Positions.
        var pzuLot = byId["xtb:pos:400"];
        Assert.Equal(TransactionType.DeliveryIn, pzuLot.Type);
        Assert.Equal((10m, 40m, 400m), (pzuLot.Quantity, pzuLot.Price, pzuLot.GrossAmount));
        Assert.Equal(new DateTime(2024, 6, 3, 10, 0, 0), pzuLot.Date); // UTC+2 (czas letni)
        var pzuSell = byId["xtb:op:104"];
        Assert.Equal((TransactionType.Sell, 10m, 45m, 450m), (pzuSell.Type, pzuSell.Quantity, pzuSell.Price, pzuSell.GrossAmount));
        Assert.DoesNotContain(result.Transactions, t => t.ExternalId!.StartsWith("xtb:close:400", StringComparison.Ordinal));

        // Pozycja zamknięta bez operacji gotówkowej w raporcie - sprzedaż z arkusza Closed Positions.
        Assert.Equal(TransactionType.DeliveryIn, byId["xtb:pos:402"].Type);
        var kghSell = Assert.Single(result.Transactions, t => t.ExternalId!.StartsWith("xtb:close:402:", StringComparison.Ordinal));
        Assert.Equal((TransactionType.Sell, 2m, 160m, 320m), (kghSell.Type, kghSell.Quantity, kghSell.Price, kghSell.GrossAmount));

        // Otwarta partia kupiona przed okresem: koszt = wartość - zysk brutto.
        var cdr = byId["xtb:pos:300"];
        Assert.Equal((TransactionType.DeliveryIn, 2m, 200m, 400m), (cdr.Type, cdr.Quantity, cdr.Price, cdr.GrossAmount));
        // Kupione w okresie - bez podwójnej partii z arkusza pozycji.
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.DeliveryIn && t.InstrumentKey is "PKN.PL" or "AAPL.US");
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Open Positions", StringComparison.Ordinal) || w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Instruments_get_yahoo_symbols_and_quote_currency_from_the_market_or_the_trades()
    {
        var result = _importer.Parse([PlnReport(), UsdReport()]).WithDefaultRules(_importer);
        var instruments = result.Instruments.ToDictionary(i => i.Key);

        Assert.Equal(("PKN", "PKN.WA", "WSE", "PLN", "PL"), (instruments["PKN.PL"].Symbol, instruments["PKN.PL"].QuoteSymbol, instruments["PKN.PL"].Exchange,
            instruments["PKN.PL"].Currency, instruments["PKN.PL"].Country));
        Assert.Equal(("AAPL", "US", "USD"), (instruments["AAPL.US"].QuoteSymbol, instruments["AAPL.US"].Exchange, instruments["AAPL.US"].Currency));
        Assert.Equal("Apple", instruments["AAPL.US"].Name);

        // GDR na LSE notowany w USD: rachunek USD i kurs 1 → waluta notowań USD (nie GBP z rynku), w Yahoo segment IOB (.IL).
        var samsung = instruments["SMSN.UK"];
        Assert.Equal(("SMSN.IL", "LSE", "USD"), (samsung.QuoteSymbol, samsung.Exchange, samsung.Currency));
        Assert.Equal("USD", result.Transactions.Single(t => t.ExternalId == "xtb:pos:616").PriceCurrency);

        var oil = instruments["OIL"];
        Assert.Equal(InstrumentType.Cfd, oil.Type);
        Assert.Null(oil.QuoteSymbol);
        var cfd = result.Transactions.Where(t => t.InstrumentKey == "OIL").OrderBy(t => t.ExternalId).ToList();
        // Pozycja 900: wynik +4,20 i swap 1,30 jako koszt tej samej operacji (netto +2,90); pozycja 901 bez zamknięcia - sam swap.
        Assert.Equal([("xtb:op:203||xtb:op:204", TransactionType.DerivativeGain, 4.2m, 1.3m), ("xtb:op:205", TransactionType.DerivativeLoss, 0.45m, 0m)],
            cfd.Select(t => (t.ExternalId!, t.Type, t.GrossAmount, t.Fee)));
        // Składowe scalonej operacji - nakładający się raport nie zdubluje swapu zapisanego wcześniej osobno.
        Assert.Equal([new ImportedPart("xtb:op:203", 4.2m, false), new ImportedPart("xtb:op:204", -1.3m, true)], cfd[0].Parts!);
        Assert.Contains("+4,20 USD, swap/koszty -1,30 USD", cfd[0].Note, StringComparison.Ordinal);
        Assert.Contains("pozycja 901", cfd[1].Note, StringComparison.Ordinal);
        Assert.All(cfd, t => Assert.Null(t.SecuritiesKey));
        // Numer pozycji przy każdej operacji, a wynik oznaczony jako zamknięcie - swap otwartej pozycji 901 poczeka w podatkach na jej zamknięcie.
        Assert.Equal([("xtb:900", PositionEffect.Close), ("xtb:901", PositionEffect.None)], cfd.Select(t => (t.LotKey!, t.PositionEffect)));
    }

    [Fact]
    public async Task Single_report_without_currency_prefix_uses_open_positions_summary_and_unpaired_transfer_is_a_deposit()
    {
        var usd = UsdReport();
        var result = (await _importer.ParseFilesAsync([usd with { FileName = "raport.xlsx" }])).WithDefaultRules(_importer);

        Assert.Equal(["USD"], result.Accounts.Single().CashAccounts.Select(c => c.Currency));
        var transfer = result.Transactions.Single(t => t.ExternalId == "xtb:op:201");
        Assert.Equal((TransactionType.Deposit, 1000m, "xtb-cash-USD"), (transfer.Type, transfer.GrossAmount, transfer.CashKey));
    }

    [Fact]
    public void Reports_of_two_accounts_in_the_same_currency_are_rejected()
    {
        // Zwykłe (7) i IKE (8) w PLN: rachunki rozróżnia tylko waluta - wszystko trafiłoby na jeden rachunek.
        var ike = new ImportFile("PLN_8_2024-01-01_2024-12-31.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Period("8", "Cash Operations", U(2023, 12, 31, 23), U(2024, 12, 31, 23)),
            CashHeader,
            ["Deposit", null, null, null, U(2024, 1, 2), 1000, "900", "Deposit", "My Trades", null],
        ])));

        var error = Assert.Throws<DomainException>(() => _importer.Parse([Pkn2024(), ike]));
        Assert.Contains("7 i 8", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Transfer_row_repeated_in_overlapping_reports_of_one_currency_is_paired_once()
    {
        var result = _importer.Parse([PlnReport(), UsdReport(), UsdReport() with { FileName = "USD_2_kopia.xlsx" }]).WithDefaultRules(_importer);

        Assert.Single(result.Transactions, t => t.Type == TransactionType.CurrencyExchange);
        Assert.DoesNotContain(result.Transactions, t => t.ExternalId == "xtb:op:201");
    }

    [Fact]
    public void Re_parsing_a_later_report_yields_the_same_identifiers_for_the_same_lots()
    {
        var first = _importer.Parse([PlnReport()]).WithDefaultRules(_importer);
        var second = _importer.Parse([PlnReport()]).WithDefaultRules(_importer);

        Assert.Equal(first.Transactions.Select(t => t.ExternalId), second.Transactions.Select(t => t.ExternalId));
    }

    [Fact]
    public void Numeric_position_ids_in_closed_positions_match_text_ids_from_cash_operations_and_open_positions()
    {
        // XTB w arkuszu Closed Positions zapisuje Position ID jako komórkę liczbową („… .0” albo zapis wykładniczy „1.800000002E9”),
        // a w Cash Operations i Open Positions jako tekst - bez ujednolicenia zamknięta pozycja dostawała inny identyfikator partii
        // i przy imporcie kolejnego raportu wracała jako „Przyjęcie papierów”, dublując ilość.
        var parsedOlder = _importer.Parse([KoOlder()]).WithDefaultRules(_importer);
        var parsedNewer = _importer.Parse([KoNewer()]).WithDefaultRules(_importer);

        // Część zamknięta (7 szt.) i otwarta reszta (5 szt.) łączą się w jedną partię 12 szt. pod czystym numerem pozycji.
        var lots = parsedNewer.Transactions.Where(t => t.Type == TransactionType.DeliveryIn).OrderBy(t => t.ExternalId).ToList();
        Assert.Equal([("xtb:pos:1800000001", "xtb:1800000001", 12m), ("xtb:pos:1800000002", "xtb:1800000002", 4m)],
            lots.Select(l => (l.ExternalId!, l.LotKey!, l.Quantity)));
        Assert.Equal(5m, Shares(parsedNewer, "KO.US"));

        // Wszystkie odtworzone partie z nowszego raportu mają identyfikatory znane już z zakupów starszego - przy kolejnym imporcie zostaną pominięte.
        var knownFromOlder = parsedOlder.Transactions.Where(t => t.ExternalId is not null).SelectMany(t => ImportedTransaction.IdParts(t.ExternalId!)).ToHashSet(StringComparer.Ordinal);
        Assert.All(lots, l => Assert.Contains(l.ExternalId!, knownFromOlder));
        Assert.Equal("5", parsedOlder.Accounts.Single().AccountNumber);

        // Starsza wersja zapisywała te partie pod numerem w postaci z pliku - odczyt podaje ją jako dawny identyfikator (zapis go zastąpi).
        Assert.Equal(["xtb:pos:1800000001.0"], lots[0].LegacyIds);
        Assert.Equal(["xtb:pos:1.800000002E9"], lots[1].LegacyIds);
        Assert.All(parsedOlder.Transactions, t => Assert.Null(t.LegacyIds)); // numery jako tekst - nic się nie zmieniło
    }

    [Fact]
    public void Sale_and_lot_known_only_from_closed_positions_carry_the_identifiers_of_the_older_reader()
    {
        // Okres operacji obejmuje zamknięcie, ale sprzedaży nie ma w Cash Operations - sprzedaż i partia powstają z arkusza pozycji.
        var report = new ImportFile("USD_5_2026-10-01_2026-11-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2026, 10, 1, 22), U(2026, 11, 30, 22)), CashHeader, ["Total", null, null, null, null, 0m]]),
            ("Closed Positions", [
                .. Period("5", "Closed Positions", U(2026, 10, 1, 22), U(2026, 11, 30, 22)),
                ClosedHeader,
                ["Coca-Cola", "KO.US", "STOCK", "BUY", 3m, 50m, U(2025, 2, 11, 15, 30), 72m, U(2026, 11, 5, 16), "My Trades", 66m, 66m, 150m, 216m, null, null, 0m, null, 0m, 0m,
                    null, null, "Android", 1800000009.0m, null],
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var lot = Assert.Single(result.Transactions, t => t.Type == TransactionType.DeliveryIn);
        Assert.Equal(("xtb:pos:1800000009", "xtb:1800000009", "xtb:pos:1800000009.0"), (lot.ExternalId, lot.LotKey, Assert.Single(lot.LegacyIds!)));
        var sale = Assert.Single(result.Transactions, t => t.Type == TransactionType.Sell);
        Assert.Equal(("xtb:close:1800000009:20261105160000", "xtb:1800000009", "xtb:close:1800000009.0:20261105160000"),
            (sale.ExternalId, sale.LotKey, Assert.Single(sale.LegacyIds!)));
    }

    [Fact]
    public void Expired_xtb_call_option_is_imported_as_option_open_and_expiry_without_polluting_underlying_stock()
    {
        var result = _importer.Parse([IntcOptionWholeLife()]).WithDefaultRules(_importer);

        var option = Assert.Single(result.Instruments, i => i.Type == InstrumentType.Option);
        Assert.Equal(("INTC 15JAN27 42.5 C", "INTC270115C00042500", "USD", "US"), (option.Symbol, option.QuoteSymbol, option.Currency, option.Exchange));
        Assert.Equal(new OptionContract("INTC", OptionRight.Call, 42.5m, new DateOnly(2027, 1, 15), 100m), option.Option);

        var optTx = result.Transactions.Where(t => t.InstrumentKey == option.Key).OrderBy(t => t.Date).ToList();
        Assert.Equal(2, optTx.Count);
        Assert.Equal((TransactionType.Buy, PositionEffect.Open, 3m, 0.70m, 2.10m, 1m, "xtb:900100200300402", "xtb:op:900100200300401||xtb:pos:900100200300402"),
            (optTx[0].Type, optTx[0].PositionEffect, optTx[0].Quantity, optTx[0].Price, optTx[0].GrossAmount, optTx[0].FxRate, optTx[0].LotKey, optTx[0].ExternalId));
        Assert.Equal((TransactionType.Sell, PositionEffect.Expiry, 3m, 0m, 0m, 1m, "xtb:900100200300402", "xtb:close:900100200300402:20270115211003"),
            (optTx[1].Type, optTx[1].PositionEffect, optTx[1].Quantity, optTx[1].Price, optTx[1].GrossAmount, optTx[1].FxRate, optTx[1].LotKey, optTx[1].ExternalId));
        Assert.Contains("Wygaśnięcie opcji", optTx[1].Note, StringComparison.Ordinal);
        Assert.False(optTx[1].InstrumentFromLot);

        // Akcje INTC.US nietknięte przez opcję; gotówka i ilości zgodne bez ostrzeżeń - poza informacją, że odczyt opcji jest w próbach.
        Assert.Equal(6m, Shares(result, "INTC.US"));
        Assert.Equal(0m, Shares(result, option.Key));
        Assert.DoesNotContain(result.Transactions, t => t.IsUnclassified);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal) || w.Contains("Open Positions", StringComparison.Ordinal)
                                                    || w.Contains("premia", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("w próbach", StringComparison.Ordinal));
    }

    [Fact]
    public void Option_that_expires_in_a_later_report_is_closed_with_the_instrument_taken_from_the_stored_position()
    {
        // Raport z otwarciem: kontrakt z komentarza operacji BTO, pozycja zostaje otwarta - bez uwag o brakującym opisie.
        var opened = _importer.Parse([IntcOptionOpened()]).WithDefaultRules(_importer);
        var open = Assert.Single(opened.Transactions, t => t.PositionEffect == PositionEffect.Open);
        Assert.Equal((TransactionType.Buy, "INTC 15JAN27 42.5 C", 3m, "xtb:900100200300402"), (open.Type, open.InstrumentKey, open.Quantity, open.LotKey));
        Assert.DoesNotContain(opened.Warnings, w => w.Contains("pozycja opcyjna", StringComparison.Ordinal));

        // Raport z wygaśnięciem wczytany osobno nie zna kontraktu: zamknięcie niesie numer pozycji, a walor da zapisane otwarcie.
        var expired = _importer.Parse([IntcOptionExpired()]).WithDefaultRules(_importer);
        Assert.DoesNotContain(expired.Instruments, i => i.Type == InstrumentType.Option);
        var expiry = Assert.Single(expired.Transactions, t => t.PositionEffect == PositionEffect.Expiry);
        Assert.Equal((TransactionType.Sell, true, null, 3m, 0m, "xtb:900100200300402", "xtb:close:900100200300402:20270115211003"),
            (expiry.Type, expiry.InstrumentFromLot, expiry.InstrumentKey, expiry.Quantity, expiry.GrossAmount, expiry.LotKey, expiry.ExternalId));
        Assert.Contains("pozycja 900100200300402", expiry.Note, StringComparison.Ordinal);
        Assert.Equal(6m, Shares(expired, "INTC.US"));
        Assert.DoesNotContain(expired.Warnings, w => w.Contains("pominięto", StringComparison.Ordinal) || w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Open_and_stc_closed_xtb_options_handle_commissions_and_leave_the_unknown_contract_to_the_stored_position()
    {
        var report = new ImportFile("USD_5_2027-02-01_2027-02-10.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 2, 1), U(2027, 2, 10, 20)),
                CashHeader,
                Option("Option BTO raw premium", U(2027, 2, 2, 15, 0, 1), -10.00m, "301", "INTC.US_270219_C_45"),
                Option("Option BTO commission", U(2027, 2, 2, 15, 0, 2), -0.50m, "302", "INTC.US_270219_C_45"),
                Option("Option STC raw premium", U(2027, 2, 5, 16, 0, 1), 15.00m, "303", "INTC.US_270219_C_45"),
                Option("Option BTO raw premium", U(2027, 2, 8, 15, 0, 1), -6.00m, "304", "INTC.US_270219_P_38"),
                ["Total", null, null, null, null, -1.50m],
            ]),
            ("Closed Positions", [
                .. Period("5", "Closed Positions", U(2027, 2, 1), U(2027, 2, 10, 20)),
                ClosedHeader,
                OptionClosed("BUY", 0.05m, 2.00m, U(2027, 2, 2, 15), 3.00m, U(2027, 2, 5, 16), 4.50m, 5.00m, 0.50m, "Web", "7001", ""),
                // Opcja kupiona przed okresem i wygasła bez operacji gotówkowej - brak opisu kontraktu, nie może zanieczyścić akcji INTC.US.
                OptionClosed("BUY", 0.01m, 1.00m, U(2027, 1, 10, 15), 0m, U(2027, 2, 4, 21), -1.00m, -1.00m, 0m, "Manager", "7002", "Exercise"),
            ]),
            ("Open Positions", [
                ["Account number", "5"],
                ["Open Positions"],
                ["Data as of report generated", U(2027, 2, 10, 20)],
                OpenHeader,
                ["My Trades", "Intel", "INTC.US", "STOCK", null, 6m, 252m, null, 40m, null, null, null, 0m, 12m, 12m],
                ["My Trades", "8001", "INTC.US", null, "BUY", 6m, 252m, 42m, 40m, U(2026, 12, 1, 14), null, null, 0m, 12m, 12m],
                OptionSummary(0.03m, 7.50m, 2.00m),
                OptionOpen("7003", "BUY", 0.03m, 7.50m, 2.50m, 2.00m, U(2027, 2, 8, 15), 1.50m),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var callTx = result.Transactions.Where(t => t.InstrumentKey == "INTC 19FEB27 45 C").OrderBy(t => t.Date).ToList();
        Assert.Equal(2, callTx.Count);
        Assert.Equal((TransactionType.Buy, PositionEffect.Open, 5m, 10m, 0.50m), (callTx[0].Type, callTx[0].PositionEffect, callTx[0].Quantity, callTx[0].GrossAmount, callTx[0].Fee));
        Assert.Equal((TransactionType.Sell, PositionEffect.Close, 5m, 15m, 0m), (callTx[1].Type, callTx[1].PositionEffect, callTx[1].Quantity, callTx[1].GrossAmount, callTx[1].Fee));

        var putOpen = Assert.Single(result.Transactions, t => t.InstrumentKey == "INTC 19FEB27 38 P");
        Assert.Equal((TransactionType.Buy, PositionEffect.Open, 3m, 2m, 6m, "xtb:7003"),
            (putOpen.Type, putOpen.PositionEffect, putOpen.Quantity, putOpen.Price, putOpen.GrossAmount, putOpen.LotKey));

        // Pozycja 7002 bez opisu kontraktu: samo wygaśnięcie z numerem pozycji - walor weźmie zapis z otwarcia zaimportowanego wcześniej.
        var orphan = Assert.Single(result.Transactions, t => t.InstrumentFromLot);
        Assert.Equal((TransactionType.Sell, PositionEffect.Expiry, 1m, "xtb:7002", null), (orphan.Type, orphan.PositionEffect, orphan.Quantity, orphan.LotKey, orphan.InstrumentKey));

        // Akcje INTC.US mają dokładnie 6 szt. (otwarta opcja i pozycja 7002 ich nie zmieniły).
        Assert.Equal(6m, Shares(result, "INTC.US"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal) || w.Contains("Open Positions", StringComparison.Ordinal)
                                                    || w.Contains("nie została zaimportowana", StringComparison.Ordinal));
    }

    [Fact]
    public void Equal_parts_of_an_option_closed_in_the_same_second_each_keep_their_own_cash_operation()
    {
        // Dwa identyczne wiersze Closed Positions (równe części jednego zlecenia) i dwie operacje STC o różnych identyfikatorach.
        var part = OptionClosed("BUY", 0.02m, 2.00m, U(2027, 3, 1, 15), 3.00m, U(2027, 3, 3, 16), 2.00m, 2.00m, 0m, "Web", "7101", "");
        var report = new ImportFile("USD_5_2027-03-01_2027-03-05.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 3, 1), U(2027, 3, 5, 20)),
                CashHeader,
                Option("Option BTO raw premium", U(2027, 3, 1, 15, 0, 1), -8.00m, "401", "INTC.US_270319_C_45"),
                Option("Option STC raw premium", U(2027, 3, 3, 16), 6.00m, "402", "INTC.US_270319_C_45"),
                Option("Option STC raw premium", U(2027, 3, 3, 16), 6.00m, "403", "INTC.US_270319_C_45"),
                ["Total", null, null, null, null, 4.00m],
            ]),
            ("Closed Positions", [.. Period("5", "Closed Positions", U(2027, 3, 1), U(2027, 3, 5, 20)), ClosedHeader, part, part])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var sells = result.Transactions.Where(t => t.Type == TransactionType.Sell).OrderBy(t => t.ExternalId).ToList();
        Assert.Equal([("xtb:op:402", 2m, 6.00m), ("xtb:op:403", 2m, 6.00m)], sells.Select(t => (t.ExternalId!, t.Quantity, t.GrossAmount)));
        Assert.Equal(0m, Shares(result, "INTC 19MAR27 45 C"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal) || w.Contains("nie została zaimportowana", StringComparison.Ordinal));
    }

    [Fact]
    public void Option_bought_before_the_report_takes_its_cost_from_the_gross_profit_so_the_closing_commission_counts_once()
    {
        // Kupno przed okresem za 200 USD, sprzedaż za 300 USD z prowizją 1 USD przy każdej operacji: „Profit/Loss” = 98, „Gross Profit” = 100.
        var report = new ImportFile("USD_5_2027-03-08_2027-03-12.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 3, 8), U(2027, 3, 12, 20)),
                CashHeader,
                Option("Option STC raw premium", U(2027, 3, 10, 16, 0, 1), 300.00m, "501", "INTC.US_270416_C_40"),
                Option("Option STC commission", U(2027, 3, 10, 16, 0, 2), -1.00m, "502", "INTC.US_270416_C_40"),
                ["Total", null, null, null, null, 299.00m],
            ]),
            ("Closed Positions", [
                .. Period("5", "Closed Positions", U(2027, 3, 8), U(2027, 3, 12, 20)),
                ClosedHeader,
                OptionClosed("BUY", 1m, 2.00m, U(2027, 1, 20, 15), 3.00m, U(2027, 3, 10, 16), 98.00m, 100.00m, 2.00m, "Web", "7201", ""),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var lot = Assert.Single(result.Transactions, t => t.Type == TransactionType.DeliveryIn);
        Assert.Equal((true, 100m, 200.00m, "xtb:pos:7201"), (lot.IsReconstructedLot, lot.Quantity, lot.GrossAmount, lot.ExternalId));
        var sale = Assert.Single(result.Transactions, t => t.Type == TransactionType.Sell);
        Assert.Equal((100m, 300.00m, 1.00m, "xtb:op:501||xtb:op:502"), (sale.Quantity, sale.GrossAmount, sale.Fee, sale.ExternalId));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Position_of_another_instrument_without_its_summary_row_does_not_inherit_the_option_category()
    {
        var report = new ImportFile("USD_5_2027-03-01_2027-03-05.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 3, 1), U(2027, 3, 5, 20)),
                CashHeader,
                Option("Option BTO raw premium", U(2027, 3, 2, 15, 0, 1), -2.00m, "601", "INTC.US_270319_C_45"),
                ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2027, 3, 2, 16), -180m, "602", "OPEN BUY 3 @ 60.00", "My Trades", "8101"],
                ["Total", null, null, null, null, -182.00m],
            ]),
            ("Open Positions", [
                ["Account number", "5"],
                ["Open Positions"],
                ["Data as of report generated", U(2027, 3, 5, 20)],
                OpenHeader,
                OptionSummary(0.01m, 2.20m, 2.00m),
                OptionOpen("7301", "BUY", 0.01m, 2.20m, 2.20m, 2.00m, U(2027, 3, 2, 15), 0.20m),
                // Pozycja akcji bez własnego wiersza podsumowania, zaraz po opcji innego waloru.
                ["My Trades", "8101", "KO.US", null, "BUY", 3m, 186m, 62m, 60m, U(2027, 3, 2, 16), null, null, 0m, 6m, 6m],
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Equal(3m, Shares(result, "KO.US"));
        Assert.Equal(1m, Shares(result, "INTC 19MAR27 45 C"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("KO.US", StringComparison.Ordinal) || w.Contains("8101", StringComparison.Ordinal));
    }

    [Fact]
    public void Commissions_with_a_position_number_stay_with_their_own_operation()
    {
        var report = new ImportFile("USD_5_2027-03-01_2027-03-05.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 3, 1), U(2027, 3, 5, 20)),
                CashHeader,
                Option("Option BTO raw premium", U(2027, 3, 1, 15, 0, 1), -10.00m, "701", "INTC.US_270319_C_45", "7401"),
                Option("Option BTO commission", U(2027, 3, 1, 15, 0, 2), -0.50m, "702", "INTC.US_270319_C_45", "7401"),
                Option("Option STC raw premium", U(2027, 3, 3, 16, 0, 1), 15.00m, "703", "INTC.US_270319_C_45", "7401"),
                Option("Option STC commission", U(2027, 3, 3, 16, 0, 2), -0.40m, "704", "INTC.US_270319_C_45", "7401"),
                ["Total", null, null, null, null, 4.10m],
            ]),
            ("Closed Positions", [
                .. Period("5", "Closed Positions", U(2027, 3, 1), U(2027, 3, 5, 20)),
                ClosedHeader,
                OptionClosed("BUY", 0.05m, 2.00m, U(2027, 3, 1, 15), 3.00m, U(2027, 3, 3, 16), 4.10m, 5.00m, 0.90m, "Web", "7401", ""),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var tx = result.Transactions.Where(t => t.InstrumentKey == "INTC 19MAR27 45 C").OrderBy(t => t.Date).ToList();
        Assert.Equal([(TransactionType.Buy, 10.00m, 0.50m), (TransactionType.Sell, 15.00m, 0.40m)], tx.Select(t => (t.Type, t.GrossAmount, t.Fee)));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Fee);
    }

    [Fact]
    public void Option_and_transfer_repeated_in_overlapping_reports_do_not_break_the_cash_check()
    {
        // Ta sama operacja opcyjna i ten sam przelew w dwóch nakładających się raportach: import bierze je raz, a każdy wiersz Total je liczy.
        ImportFile Report(string name, DateTime from, DateTime to) => new(name, XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", from, to),
                CashHeader,
                ["Transfer", null, null, null, U(2027, 4, 12, 10), 100m, "801", "Transfer from PLN account", "My Trades", null],
                Option("Option BTO raw premium", U(2027, 4, 15, 15, 0, 1), -4.00m, "802", "INTC.US_270521_C_45"),
                ["Total", null, null, null, null, 96.00m],
            ]),
            ("Open Positions", [
                ["Account number", "5"],
                ["Open Positions"],
                ["Data as of report generated", to],
                OpenHeader,
                OptionSummary(0.02m, 4.40m, 2.00m),
                OptionOpen("7501", "BUY", 0.02m, 4.40m, 2.20m, 2.00m, U(2027, 4, 15, 15), 0.40m),
            ])));

        var result = _importer.Parse([
            Report("USD_5_2027-04-01_2027-04-20.xlsx", U(2027, 4, 1), U(2027, 4, 20, 20)),
            Report("USD_5_2027-04-10_2027-04-30.xlsx", U(2027, 4, 10), U(2027, 4, 30, 20)),
        ]).WithDefaultRules(_importer);

        Assert.Single(result.Transactions, t => t.Type == TransactionType.Buy);
        Assert.Single(result.Transactions, t => t.Type == TransactionType.Deposit);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Premium_that_does_not_match_the_volume_from_the_position_sheets_is_reported()
    {
        // Premia 10 USD, a arkusz pozycji pokazuje już tylko 0,03 kontraktu po 2,00 (6 USD) - część pozycji zamknięto po okresie raportu.
        var report = new ImportFile("USD_5_2027-03-01_2027-03-05.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 3, 1), U(2027, 3, 5, 20)),
                CashHeader,
                Option("Option BTO raw premium", U(2027, 3, 2, 15, 0, 1), -10.00m, "901", "INTC.US_270319_C_45"),
                ["Total", null, null, null, null, -10.00m],
            ]),
            ("Open Positions", [
                ["Account number", "5"],
                ["Open Positions"],
                ["Data as of report generated", U(2027, 3, 9, 20)],
                OpenHeader,
                OptionSummary(0.03m, 6.60m, 2.00m),
                OptionOpen("7601", "BUY", 0.03m, 6.60m, 2.20m, 2.00m, U(2027, 3, 2, 15), 0.60m),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Equal(3m, Assert.Single(result.Transactions, t => t.Type == TransactionType.Buy).Quantity);
        Assert.Contains(result.Warnings, w => w.Contains("premia", StringComparison.Ordinal) && w.Contains("INTC 19MAR27 45 C", StringComparison.Ordinal));
    }

    [Fact]
    public void Written_option_is_a_sale_to_open_and_a_buy_to_close_and_without_its_opening_the_close_waits_for_the_stored_position()
    {
        var report = new ImportFile("USD_5_2027-05-01_2027-05-12.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 5, 1), U(2027, 5, 12, 20)),
                CashHeader,
                Option("Option STO raw premium", U(2027, 5, 3, 15, 0, 1), 12.00m, "1001", "INTC.US_270521_P_35"),
                Option("Option BTC raw premium", U(2027, 5, 6, 16, 0, 1), -8.00m, "1002", "INTC.US_270521_P_35"),
                // Odkup opcji wystawionej przed okresem raportu (pozycja 7702): operacji wystawienia w tym raporcie nie ma.
                Option("Option BTC raw premium", U(2027, 5, 10, 16, 0, 1), -3.00m, "1003", "INTC.US_270521_C_50"),
                ["Total", null, null, null, null, 1.00m],
            ]),
            ("Closed Positions", [
                .. Period("5", "Closed Positions", U(2027, 5, 1), U(2027, 5, 12, 20)),
                ClosedHeader,
                OptionClosed("SELL", 0.02m, 6.00m, U(2027, 5, 3, 15), 4.00m, U(2027, 5, 6, 16), 4.00m, 4.00m, 0m, "Web", "7701", ""),
                OptionClosed("SELL", 0.01m, 5.00m, U(2027, 4, 1, 15), 3.00m, U(2027, 5, 10, 16), 2.00m, 2.00m, 0m, "Web", "7702", ""),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var put = result.Transactions.Where(t => t.InstrumentKey == "INTC 21MAY27 35 P").OrderBy(t => t.Date).ToList();
        Assert.Equal([(TransactionType.Sell, PositionEffect.Open, 2m, 12.00m), (TransactionType.Buy, PositionEffect.Close, 2m, 8.00m)],
            put.Select(t => (t.Type, t.PositionEffect, t.Quantity, t.GrossAmount)));

        // Pozycja wystawiona wcześniej: bez odtwarzania jej otwarcia z arkusza - odkup z numerem pozycji, walor z zapisanego wystawienia.
        var cover = Assert.Single(result.Transactions, t => t.InstrumentFromLot);
        Assert.Equal((TransactionType.Buy, PositionEffect.Close, 1m, 3.00m, "xtb:7702", "xtb:op:1003"),
            (cover.Type, cover.PositionEffect, cover.Quantity, cover.GrossAmount, cover.LotKey, cover.ExternalId));
        Assert.DoesNotContain(result.Transactions, t => t.Type is TransactionType.DeliveryOut or TransactionType.DeliveryIn);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal) || w.Contains("nie została zaimportowana", StringComparison.Ordinal));
    }

    [Fact]
    public void Row_from_the_common_period_of_two_reports_gives_one_operation()
    {
        // Zakup z 15.06 jest w obu raportach (okresy nachodzą na siebie): operacja powstaje raz, z numerem pozycji.
        var result = _importer.Parse(KoOverlapping()).WithDefaultRules(_importer);

        Assert.Equal(["xtb:op:1101||xtb:pos:9101", "xtb:op:1102||xtb:pos:9102"], result.Transactions.Where(t => t.Type == TransactionType.Buy).Select(t => t.ExternalId));
        // Liczba akcji (5 szt.) zgadza się z arkuszem pozycji, a gotówka - z wierszami Total obu plików pomniejszonymi o powtórzony wiersz.
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Open Positions", StringComparison.Ordinal) || w.Contains("suma operacji", StringComparison.Ordinal));
        var reversed = _importer.Parse(KoOverlapping().Reverse().ToList()).WithDefaultRules(_importer);
        Assert.Equal(2, reversed.Transactions.Count(t => t.Type == TransactionType.Buy));
        Assert.DoesNotContain(reversed.Warnings, w => w.Contains("Open Positions", StringComparison.Ordinal) || w.Contains("suma operacji", StringComparison.Ordinal));

        // Prawdziwa różnica dalej jest zgłaszana: w arkuszu pozycji 2 akcje przy 3 kupionych w operacjach.
        var mismatch = _importer.Parse([new ImportFile("USD_5_2027-06-01_2027-06-20.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 6, 1), U(2027, 6, 20, 20)),
                CashHeader,
                ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2027, 6, 15, 15), -180m, "1101", "OPEN BUY KO.US 3 @ 60.00", "My Trades", "9101"],
                ["Total", null, null, null, null, -180m],
            ]),
            ("Open Positions", [
                ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 6, 20, 20)], OpenHeader,
                ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 2m, 124m, null, 60m, null, null, null, 0m, 4m, 4m],
                ["My Trades", "9101", "KO.US", null, "BUY", 2m, 124m, 62m, 60m, U(2027, 6, 15, 15), null, null, 0m, 4m, 4m],
            ])))]).WithDefaultRules(_importer);
        Assert.Contains(mismatch.Warnings, w => w.Contains("KO.US", StringComparison.Ordinal) && w.Contains("w arkuszu Open Positions", StringComparison.Ordinal));
    }

    [Fact]
    public void Sale_from_the_common_period_of_two_reports_gives_one_operation()
    {
        object?[] sale = ["Stock sell", "Coca-Cola", "KO.US", "STOCK", U(2027, 6, 15, 15), 65m, "1103", "CLOSE BUY KO.US 1 @ 65.00", "My Trades", "9101"];
        object?[] closed = ["Coca-Cola", "KO.US", "STOCK", "BUY", 1m, 60m, U(2027, 6, 5, 15), 65m, U(2027, 6, 15, 15), "My Trades", 5m, 5m, 60m, 65m, null, null, 0m, null, 0m, 0m,
            null, null, "Android", "9101", null];
        object?[][] Open(DateTime generated) =>
        [
            ["Account number", "5"], ["Open Positions"], ["Data as of report generated", generated], OpenHeader,
            ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 2m, 132m, null, 60m, null, null, null, 0m, 12m, 12m],
            ["My Trades", "9101", "KO.US", null, "BUY", 2m, 132m, 66m, 60m, U(2027, 6, 5, 15), null, null, 0m, 12m, 12m],
        ];
        var older = new ImportFile("USD_5_2027-06-01_2027-06-20.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 6, 1), U(2027, 6, 20, 20)),
                CashHeader,
                ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2027, 6, 5, 15), -180m, "1101", "OPEN BUY KO.US 3 @ 60.00", "My Trades", "9101"],
                sale,
                ["Total", null, null, null, null, -115m],
            ]),
            ("Closed Positions", [.. Period("5", "Closed Positions", U(2027, 6, 1), U(2027, 6, 20, 20)), ClosedHeader, closed]),
            ("Open Positions", Open(U(2027, 6, 20, 20)))));
        var newer = new ImportFile("USD_5_2027-06-10_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 6, 10), U(2027, 6, 30, 20)), CashHeader, sale, ["Total", null, null, null, null, 65m]]),
            ("Closed Positions", [.. Period("5", "Closed Positions", U(2027, 6, 10), U(2027, 6, 30, 20)), ClosedHeader, closed]),
            ("Open Positions", Open(U(2027, 6, 30, 20)))));

        foreach (var files in new[] { new[] { older, newer }, [newer, older] })
        {
            var result = _importer.Parse(files).WithDefaultRules(_importer);

            Assert.Equal("xtb:op:1103", Assert.Single(result.Transactions, t => t.Type == TransactionType.Sell).ExternalId);
            Assert.Equal(2m, Shares(result, "KO.US"));
            Assert.DoesNotContain(result.Warnings, w => w.Contains("Open Positions", StringComparison.Ordinal) || w.Contains("suma operacji", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dividend_and_its_tax_split_by_the_end_of_a_report_are_joined_when_both_reports_are_loaded(bool newerFirst)
    {
        // Starszy raport kończy się między wierszem dywidendy a wierszem podatku (księgowane kilka sekund po sobie); nowszy ma oba.
        object?[] dividend = ["Dividend", "PZU", "PZU.PL", "STOCK", U(2027, 3, 31, 9, 0, 0), 48m, "1501", "PZU.PL PLN 4.8000/ SHR", "My Trades", null];
        object?[] tax = ["Withholding tax", "PZU", "PZU.PL", "STOCK", U(2027, 3, 31, 9, 0, 5), -9m, "1502", "PZU.PL PLN WHT 19%", "My Trades", null];
        var older = new ImportFile("PLN_5_2027-01-01_2027-03-31.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 3, 31, 9, 0, 2)), CashHeader, dividend, ["Total", null, null, null, null, 48m]])));
        var newer = new ImportFile("PLN_5_2027-03-15_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 3, 15), U(2027, 6, 30, 20)), CashHeader, dividend, tax, ["Total", null, null, null, null, 39m]])));

        var result = _importer.Parse(newerFirst ? [newer, older] : [older, newer]).WithDefaultRules(_importer);

        var paid = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.Dividend, 48m, 9m, "xtb:op:1501"), (paid.Type, paid.GrossAmount, paid.Tax, paid.ExternalId));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Tax_row_repeated_at_the_start_of_the_next_report_is_not_counted_twice()
    {
        // Nowszy raport zaczyna się między dywidendą a jej podatkiem: ma tylko wiersz podatku, który jest też w starszym raporcie.
        object?[] dividend = ["Dividend", "PZU", "PZU.PL", "STOCK", U(2027, 3, 31, 9, 0, 0), 48m, "1501", "PZU.PL PLN 4.8000/ SHR", "My Trades", null];
        object?[] tax = ["Withholding tax", "PZU", "PZU.PL", "STOCK", U(2027, 3, 31, 9, 0, 5), -9m, "1502", "PZU.PL PLN WHT 19%", "My Trades", null];
        var older = new ImportFile("PLN_5_2027-01-01_2027-03-31.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 3, 31, 20)), CashHeader, dividend, tax, ["Total", null, null, null, null, 39m]])));
        var newer = new ImportFile("PLN_5_2027-03-31_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 3, 31, 9, 0, 2), U(2027, 6, 30, 20)), CashHeader, tax, ["Total", null, null, null, null, -9m]])));

        var result = _importer.Parse([older, newer]).WithDefaultRules(_importer);

        var paid = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.Dividend, 48m, 9m), (paid.Type, paid.GrossAmount, paid.Tax));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Row_corrected_in_the_newer_report_replaces_its_older_version(bool newerFirst)
    {
        // Ten sam identyfikator wiersza, inna kwota w raporcie o późniejszym końcu okresu - zostaje nowsza wersja, niezależnie od kolejności plików.
        ImportFile Report(string name, DateTime from, DateTime to, decimal amount) => new(name, XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", from, to),
                CashHeader,
                ["Deposit", null, null, null, U(2027, 4, 12, 10), amount, "1601", "Deposit via blik", "My Trades", null],
                ["Total", null, null, null, null, amount],
            ])));
        var older = Report("PLN_5_2027-04-01_2027-04-20.xlsx", U(2027, 4, 1), U(2027, 4, 20, 20), 100m);
        var newer = Report("PLN_5_2027-04-10_2027-04-30.xlsx", U(2027, 4, 10), U(2027, 4, 30, 20), 120m);

        var result = _importer.Parse(newerFirst ? [newer, older] : [older, newer]).WithDefaultRules(_importer);

        Assert.Equal(120m, Assert.Single(result.Transactions).GrossAmount);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Report_whose_total_row_is_not_the_sum_of_its_rows_is_reported_as_incomplete_not_as_skipped_operations()
    {
        // Eksport przycięty do części okresu: wiersz Total obejmuje operacje, których w arkuszu nie ma.
        var truncated = new ImportFile("PLN_5_2026-01-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2026, 1, 1), U(2027, 6, 30, 20)),
                CashHeader,
                ["Deposit", null, null, null, U(2026, 3, 2, 8), 1000m, "1201", "Deposit via blik", "My Trades", null],
                ["Withdrawal", null, null, null, U(2026, 11, 5, 8), -200m, "1202", "Withdrawal", "My Trades", null],
                ["Total", null, null, null, null, 1350.50m],
            ])));

        var result = _importer.Parse([truncated]).WithDefaultRules(_importer);

        var warning = Assert.Single(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
        Assert.StartsWith("PLN_5_2026-01-01_2027-06-30.xlsx: wiersz Total", warning, StringComparison.Ordinal);
        Assert.Contains("ostatnia operacja w arkuszu: 2026-11-05", warning, StringComparison.Ordinal);
        // Import niczego nie pominął - ogólne ostrzeżenie o sumie operacji (z odesłaniem do pominiętych operacji) się nie pojawia.
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
        Assert.Equal(2, result.Transactions.Count);

        // Ten sam plik wczytany razem z raportem, który ma brakujące operacje: import jest pełny, więc bez ostrzeżeń i bez rady o pełnym raporcie.
        var rest = new ImportFile("PLN_5_2027-01-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 6, 30, 20)),
                CashHeader,
                ["Deposit", null, null, null, U(2027, 2, 2, 8), 550.50m, "1203", "Deposit via blik", "My Trades", null],
                ["Total", null, null, null, null, 550.50m],
            ])));
        var complete = _importer.Parse([truncated, rest]).WithDefaultRules(_importer);
        Assert.Equal(3, complete.Transactions.Count);
        Assert.DoesNotContain(complete.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal) || w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Operation_skipped_by_the_import_still_shows_in_the_cash_check()
    {
        // Wiersz Total zgadza się z wierszami arkusza, ale zakupu z nieczytelnym opisem import nie przyjął.
        object?[] deposit = ["Deposit", null, null, null, U(2027, 3, 2, 8), 1000m, "1301", "Deposit via blik", "My Trades", null];
        object?[] unreadable = ["Stock purchase", "Orlen", "PKN.PL", "STOCK", U(2027, 3, 3, 9), -300m, "1302", "opis bez liczby i ceny", "My Trades", "9201"];
        ImportFile Report(decimal total) => new("PLN_5_2027-01-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 6, 30, 20)), CashHeader, deposit, unreadable, ["Total", null, null, null, null, total]])));

        var result = _importer.Parse([Report(700m)]).WithDefaultRules(_importer);

        Assert.Contains(result.Warnings, w => w.Contains("nie odczytano zakupu", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));

        // Obie rzeczy naraz - plik bez części operacji i zakup, którego import nie przyjął - dają oba ostrzeżenia.
        var both = _importer.Parse([Report(1350.50m)]).WithDefaultRules(_importer);
        Assert.Contains(both.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
        Assert.Contains(both.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Rows_that_cannot_be_read_are_reported_and_not_taken_for_a_truncated_file()
    {
        // Kwota wpisana tekstem i wiersz bez daty: plik jest pełny, tylko tych dwóch operacji import nie przyjmie.
        var report = new ImportFile("PLN_5_2027-01-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 6, 30, 20)),
                CashHeader,
                ["Deposit", null, null, null, U(2027, 3, 2, 8), 1000m, "1401", "Deposit via blik", "My Trades", null],
                ["Deposit", null, null, null, U(2027, 3, 5, 8), "tysiąc dwieście", "1402", "Deposit via blik", "My Trades", null],
                ["Withdrawal", null, null, null, null, -50m, "1403", "Withdrawal", "My Trades", null],
                ["Total", null, null, null, null, 2150m],
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var skipped = Assert.Single(result.Warnings, w => w.Contains("bez czytelnej daty, kwoty albo typu", StringComparison.Ordinal));
        Assert.Contains("liczba: 2", skipped, StringComparison.Ordinal);
        Assert.Contains("Deposit", skipped, StringComparison.Ordinal);
        Assert.Contains("Withdrawal", skipped, StringComparison.Ordinal);
        // Różnica sumy wskazuje na operacje, których import nie przyjął - a nie na brak operacji w pliku.
        Assert.Contains(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
        Assert.Single(result.Transactions);
    }

    [Fact]
    public void Several_total_rows_in_one_sheet_are_added_up()
    {
        var report = new ImportFile("PLN_5_2027-01-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 6, 30, 20)),
                CashHeader,
                ["Deposit", null, null, null, U(2027, 3, 2, 8), 400m, "1701", "Deposit via blik", "My Trades", null],
                ["Total", null, null, null, null, 400m],
                ["Deposit", null, null, null, U(2027, 4, 2, 8), 600m, "1702", "Deposit via blik", "Plan", null],
                ["Total", null, null, null, null, 600m],
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Equal(2, result.Transactions.Count);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal) || w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
    }

    private static ImportFile CashOnly(string name, DateTime from, DateTime to, params object?[][] rows) =>
        new(name, XlsxBuilder.Build(("Cash Operations", [.. Period("5", "Cash Operations", from, to), CashHeader, .. rows])));

    private static object?[] CashRow(string type, DateTime time, decimal amount, string id, string comment = "Deposit via blik") =>
        [type, null, null, null, time, amount, id, comment, "My Trades", null];

    private static object?[] TotalRow(decimal amount) => ["Total", null, null, null, null, amount];

    private static bool AboutSums(string warning) =>
        warning.Contains("suma operacji", StringComparison.Ordinal) || warning.Contains("których w arkuszu nie ma", StringComparison.Ordinal)
        || warning.Contains("bez czytelnej daty", StringComparison.Ordinal);

    [Fact]
    public void Summary_row_without_id_and_date_is_not_an_operation()
    {
        // Wiersz pod tabelą z liczbą w kolumnie kwoty, ale bez identyfikatora i daty (podsumowanie pod inną etykietą niż „Total”).
        var report = CashOnly("PLN_5_2027-01-01_2027-06-30.xlsx", U(2027, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2027, 3, 2, 8), 1000m, "2101"),
            ["Saldo końcowe", null, null, null, null, 5000m, null, null, null, null],
            TotalRow(1000m));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Single(result.Transactions);
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Same_identifier_on_a_different_operation_is_not_taken_for_a_repeated_row()
    {
        // Ten sam identyfikator, ale inna chwila i inny typ operacji w drugim raporcie: to nie powtórzenie z okresu wspólnego.
        var older = CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20), CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), TotalRow(100m));
        var newer = CashOnly("PLN_5_2027-05-01_2027-05-31.xlsx", U(2027, 5, 1), U(2027, 5, 31, 20),
            CashRow("Withdrawal", U(2027, 5, 20, 10), -5m, "1601", "Withdrawal"), TotalRow(-5m));

        var result = _importer.Parse([older, newer]).WithDefaultRules(_importer);

        // Obie operacje zostają w odczycie i w sumie gotówki, a ostrzeżenie mówi, że zapis przyjmie tylko pierwszą.
        Assert.Equal([100m, 5m], result.Transactions.Select(t => t.GrossAmount));
        var warning = Assert.Single(result.Warnings, w => w.Contains("identyfikator 1601 mają dwie różne operacje", StringComparison.Ordinal));
        Assert.Contains("Deposit z 2027-04-12", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Warnings, AboutSums);

        // Ten sam wiersz dwa razy w jednym arkuszu: w odczycie raz, z ostrzeżeniem, a suma arkusza (z obiema kopiami) się zgadza.
        var twice = CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20),
            CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), TotalRow(200m));
        var doubled = _importer.Parse([twice]).WithDefaultRules(_importer);
        Assert.Equal(100m, Assert.Single(doubled.Transactions).GrossAmount);
        Assert.Contains(doubled.Warnings, w => w.Contains("jest w arkuszu Cash Operations dwa razy - import liczy go raz", StringComparison.Ordinal));
        Assert.DoesNotContain(doubled.Warnings, AboutSums);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Row_repeated_in_another_report_under_a_translated_type_name_counts_once(bool translatedFirst)
    {
        // Ten sam wiersz (identyfikator i chwila) w dwóch nakładających się raportach, w jednym z nazwą typu po polsku.
        var english = CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20), CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), TotalRow(100m));
        var polish = CashOnly("PLN_5_2027-04-10_2027-05-31.xlsx", U(2027, 4, 10), U(2027, 5, 31, 20), CashRow("Wpłata", U(2027, 4, 12, 10), 100m, "1601"), TotalRow(100m));

        var result = _importer.Parse(translatedFirst ? [polish, english] : [english, polish]).WithDefaultRules(_importer);

        Assert.Equal(100m, Assert.Single(result.Transactions).GrossAmount);
        Assert.DoesNotContain(result.Warnings, w => AboutSums(w) || w.Contains("identyfikator", StringComparison.Ordinal));
    }

    [Fact]
    public void Operations_sharing_an_identifier_in_two_overlapping_reports_are_read_once_each()
    {
        // Wpłata i wypłata z jednym identyfikatorem, obie w dwóch nakładających się raportach: każda raz, ostrzeżenie raz.
        object?[][] pair = [CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), CashRow("Withdrawal", U(2027, 4, 20, 10), -5m, "1601", "Withdrawal")];
        var older = CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20), [.. pair, TotalRow(95m)]);
        var newer = CashOnly("PLN_5_2027-04-01_2027-05-31.xlsx", U(2027, 4, 1), U(2027, 5, 31, 20), [.. pair, TotalRow(95m)]);

        var result = _importer.Parse([older, newer]).WithDefaultRules(_importer);

        Assert.Equal([100m, 5m], result.Transactions.Select(t => t.GrossAmount));
        var warning = Assert.Single(result.Warnings, w => w.Contains("mają dwie różne operacje", StringComparison.Ordinal));
        Assert.Contains("z dwóch osobnych operacji zapisze tylko pierwszą", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Warnings, AboutSums);

        // Wiersz wpisany dwa razy w obu nakładających się raportach: nadal jedna operacja, ostrzeżenie przy każdym pliku.
        object?[][] twin = [CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601")];
        var doubled = _importer.Parse([
            CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20), [.. twin, TotalRow(200m)]),
            CashOnly("PLN_5_2027-04-01_2027-05-31.xlsx", U(2027, 4, 1), U(2027, 5, 31, 20), [.. twin, TotalRow(200m)]),
        ]).WithDefaultRules(_importer);
        Assert.Equal(100m, Assert.Single(doubled.Transactions).GrossAmount);
        Assert.Equal(2, doubled.Warnings.Count(w => w.Contains("dwa razy", StringComparison.Ordinal)));
        Assert.DoesNotContain(doubled.Warnings, AboutSums);
    }

    [Fact]
    public void Cfd_row_entered_twice_counts_once_and_rows_sharing_an_identifier_stay_in_the_result_of_the_position()
    {
        object?[] Cfd(string type, DateTime time, decimal amount, string id, string comment) => [type, "OIL", "OIL", "CFD", time, amount, id, comment, "My Trades", "9401"];
        // Wynik zamknięcia wpisany w arkuszu dwa razy: operacja pozycji liczy go raz.
        var twice = CashOnly("USD_5_2027-06-01_2027-06-30.xlsx", U(2027, 6, 1), U(2027, 6, 30, 20),
            Cfd("Close trade", U(2027, 6, 25, 13), 3.50m, "1802", "Profit of position #9401"), Cfd("Close trade", U(2027, 6, 25, 13), 3.50m, "1802", "Profit of position #9401"),
            TotalRow(7m));
        var doubled = _importer.Parse([twice]).WithDefaultRules(_importer);
        Assert.Equal((TransactionType.DerivativeGain, 3.50m), (Assert.Single(doubled.Transactions).Type, doubled.Transactions[0].GrossAmount));
        Assert.Contains(doubled.Warnings, w => w.Contains("dwa razy - import liczy go raz", StringComparison.Ordinal));
        Assert.DoesNotContain(doubled.Warnings, AboutSums);

        // Swap i wynik jednej pozycji z tym samym identyfikatorem: obie kwoty są w operacji pozycji, a ostrzeżenie to mówi.
        var result = _importer.Parse([XtbSamples.CfdSharedIdentifier()]).WithDefaultRules(_importer);
        var close = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.DerivativeGain, 3.50m, 0.40m), (close.Type, close.GrossAmount, close.Fee));
        Assert.Contains(result.Warnings, w => w.Contains("mają dwie różne operacje", StringComparison.Ordinal)
                                              && w.Contains("wynik i koszty jednej pozycji CFD łączy w jedną operację", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Two_tables_with_equal_totals_are_not_taken_for_a_subtotal_and_a_grand_total()
    {
        // Dwie tabele o równych sumach: drugi wiersz Total równa się pierwszemu, ale stoi po operacjach - to nie suma końcowa.
        var tables = CashOnly("PLN_5_2027-01-01_2027-06-30.xlsx", U(2027, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2027, 3, 2, 8), 500m, "1711"), TotalRow(500m),
            CashRow("Deposit", U(2027, 4, 2, 8), 500m, "1712"), TotalRow(500m));
        var result = _importer.Parse([tables]).WithDefaultRules(_importer);
        Assert.Equal(2, result.Transactions.Count);
        Assert.DoesNotContain(result.Warnings, AboutSums);

        // Jedna tabela, jej suma i zaraz po niej suma końcowa: liczy się raz.
        var grand = CashOnly("PLN_5_2027-01-01_2027-06-30.xlsx", U(2027, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2027, 3, 2, 8), 500m, "1713"), TotalRow(500m), TotalRow(500m));
        var single = _importer.Parse([grand]).WithDefaultRules(_importer);
        Assert.Single(single.Transactions);
        Assert.DoesNotContain(single.Warnings, AboutSums);
    }

    [Fact]
    public void Row_without_id_and_date_that_the_total_covers_is_reported_as_unreadable()
    {
        // Wiersz z typem i kwotą, bez identyfikatora i daty, a suma arkusza zgadza się dopiero razem z nim: to operacja, której nie da się
        // wczytać - nie brak operacji w pliku.
        var report = CashOnly("PLN_5_2027-01-01_2027-06-30.xlsx", U(2027, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2027, 3, 2, 8), 1000m, "2101"),
            ["Deposit", null, null, null, null, 500m, null, "Deposit via blik", "My Trades", null],
            TotalRow(1500m));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Single(result.Transactions);
        Assert.Contains(result.Warnings, w => w.Contains("bez czytelnej daty, kwoty albo typu operacji (liczba: 1; Deposit)", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("suma operacji gotówkowych", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
    }

    [Fact]
    public void Incomplete_file_warning_does_not_mention_other_reports_when_they_add_nothing()
    {
        // Jeden plik: suma większa od wierszy, a jeden wiersz (z identyfikatorem, bez daty) nie wszedł do importu.
        var report = CashOnly("PLN_5_2026-01-01_2027-06-30.xlsx", U(2026, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2026, 3, 2, 8), 1000m, "1201"),
            ["Deposit", null, null, null, null, 50m, "1204", "Deposit via blik", "My Trades", null],
            TotalRow(1350.50m));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var warning = Assert.Single(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
        Assert.DoesNotContain("z pozostałych wczytanych raportów", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Without_the_generation_time_in_one_report_the_later_period_end_decides(bool cashOnlyFirst)
    {
        // Raport z chwilą wygenerowania (1.05, okres do 20.04) i raport bez arkusza pozycji (okres do 30.04): chwili wygenerowania jednego
        // nie porównuje się z końcem okresu drugiego - o wersji wiersza decyduje koniec okresu obu.
        var withTime = new ImportFile("PLN_5_2027-04-01_2027-04-20.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 4, 1), U(2027, 4, 20, 20)), CashHeader, CashRow("Deposit", U(2027, 4, 12, 10), 100m, "1601"), TotalRow(100m)]),
            ("Open Positions", [["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 5, 1, 8)], OpenHeader])));
        var cashOnly = CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20), CashRow("Deposit", U(2027, 4, 12, 10), 120m, "1601"), TotalRow(120m));

        var result = _importer.Parse(cashOnlyFirst ? [cashOnly, withTime] : [withTime, cashOnly]).WithDefaultRules(_importer);

        Assert.Equal(120m, Assert.Single(result.Transactions).GrossAmount);
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Withholding_tax_without_a_dividend_gets_the_instrument_known_only_from_the_positions_sheet()
    {
        // Zwrot podatku za dywidendę sprzed okresu raportu; spółka jest tylko w arkuszu pozycji otwartych (kupiona wcześniej).
        var report = new ImportFile("USD_5_2027-01-01_2027-01-31.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 1, 1), U(2027, 1, 31, 20)),
                CashHeader,
                ["Withholding tax", "Coca-Cola", "KO.US", "STOCK", U(2027, 1, 12, 10), 1.50m, "3101", "KO.US USD WHT 15%", "My Trades", null],
                TotalRow(1.50m),
            ]),
            ("Open Positions", [
                ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 1, 31, 20)], OpenHeader,
                ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 5m, 365m, null, 50m, null, null, null, 0m, 115m, 115m],
                ["My Trades", "1800000001", "KO.US", null, "BUY", 5m, 365m, 73m, 50m, U(2025, 2, 11, 15, 30), null, null, 0m, 115m, 115m],
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var refund = Assert.Single(result.Transactions, t => t.Type == TransactionType.TaxRefund);
        Assert.Equal(("KO.US", 1.50m), (refund.InstrumentKey, refund.GrossAmount));
    }

    [Fact]
    public void Incomplete_file_warning_tells_what_is_still_missing_after_the_other_reports()
    {
        // Plik bez operacji na 550,50; drugi raport ma z nich tylko wpłatę 250,50 - nadal brakuje 300.
        var truncated = CashOnly("PLN_5_2026-01-01_2027-06-30.xlsx", U(2026, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2026, 3, 2, 8), 1000m, "1201"), CashRow("Withdrawal", U(2026, 11, 5, 8), -200m, "1202", "Withdrawal"), TotalRow(1350.50m));
        var part = CashOnly("PLN_5_2027-01-01_2027-03-31.xlsx", U(2027, 1, 1), U(2027, 3, 31, 20), CashRow("Deposit", U(2027, 2, 2, 8), 250.50m, "1203"), TotalRow(250.50m));

        var result = _importer.Parse([truncated, part]).WithDefaultRules(_importer);

        var warning = Assert.Single(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
        Assert.Contains("z pozostałych wczytanych raportów", warning, StringComparison.Ordinal);
        Assert.Contains("nadal brakuje 300", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("suma operacji", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Version_of_a_repeated_row_comes_from_the_report_generated_later_not_from_the_longer_period(bool laterFirst)
    {
        // Raport za dłuższy okres wygenerowany 1.05 i raport za krótszy okres wygenerowany 15.06 - poprawioną kwotę ma ten drugi.
        ImportFile Report(string name, DateTime to, DateTime generated, decimal amount) => new(name, XlsxBuilder.Build(
            ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 4, 1), to), CashHeader, CashRow("Deposit", U(2027, 4, 12, 10), amount, "1601"), TotalRow(amount)]),
            ("Open Positions", [["Account number", "5"], ["Open Positions"], ["Data as of report generated", generated], OpenHeader])));
        var longer = Report("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 30, 20), U(2027, 5, 1, 8), 100m);
        var later = Report("PLN_5_2027-04-01_2027-04-20.xlsx", U(2027, 4, 20, 20), U(2027, 6, 15, 8), 120m);

        var result = _importer.Parse(laterFirst ? [later, longer] : [longer, later]).WithDefaultRules(_importer);

        Assert.Equal(120m, Assert.Single(result.Transactions).GrossAmount);
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Unreadable_amount_in_an_incomplete_file_says_that_the_total_cannot_be_checked()
    {
        // Kwota wpisana tekstem i wiersz Total większy od wierszy: nie wiadomo, ile z różnicy to ta operacja, a ile brak operacji w pliku.
        var report = CashOnly("PLN_5_2026-01-01_2027-06-30.xlsx", U(2026, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2026, 3, 2, 8), 1000m, "2201"),
            ["Deposit", null, null, null, U(2026, 2, 5, 8), "tysiąc", "2202", "Deposit via blik", "My Trades", null],
            TotalRow(3000m));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        var warning = Assert.Single(result.Warnings, w => w.Contains("bez czytelnej daty, kwoty albo typu", StringComparison.Ordinal));
        Assert.Contains("Sumy arkusza nie da się przez to sprawdzić", warning, StringComparison.Ordinal);
        Assert.Contains("ostatnia operacja w arkuszu: 2026-03-02, okres raportu do 2027-06-30", warning, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Warnings, w => w.Contains("których w arkuszu nie ma", StringComparison.Ordinal));
    }

    [Fact]
    public void Grand_total_after_subtotals_is_not_added_to_them()
    {
        // Sumy dwóch tabel i suma końcowa: liczy się ostatni wiersz, a nie wszystkie trzy razem.
        var report = CashOnly("PLN_5_2027-01-01_2027-06-30.xlsx", U(2027, 1, 1), U(2027, 6, 30, 20),
            CashRow("Deposit", U(2027, 3, 2, 8), 400m, "1701"), TotalRow(400m),
            CashRow("Deposit", U(2027, 4, 2, 8), 600m, "1702"), TotalRow(600m),
            TotalRow(1000m));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Equal(2, result.Transactions.Count);
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Instrument_takes_its_name_from_the_cash_operation_and_from_the_closed_position_only_when_there_is_none()
    {
        object?[] Closed(string name, string ticker, string category, decimal volume, decimal open, DateTime openTime, decimal close, DateTime closeTime, string position) =>
            [name, ticker, category, "BUY", volume, open, openTime, close, closeTime, "My Trades", null, null, volume * open, volume * close, null, null, 0m, null, 0m, 0m,
                null, null, "Web", position, null];
        var report = new ImportFile("USD_5_2027-06-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 6, 1), U(2027, 6, 30, 20)),
                CashHeader,
                ["Stock purchase", "Coca-Cola Company", "KO.US", "STOCK", U(2027, 6, 5, 15), -180m, "2301", "OPEN BUY KO.US 3 @ 60.00", "My Trades", "9301"],
                ["Stock sell", "Coca-Cola Company", "KO.US", "STOCK", U(2027, 6, 15, 15), 195m, "2302", "CLOSE BUY KO.US 3 @ 65.00", "My Trades", "9301"],
                TotalRow(15m),
            ]),
            ("Closed Positions", [
                .. Period("5", "Closed Positions", U(2027, 6, 1), U(2027, 6, 30, 20)),
                ClosedHeader,
                Closed("Coca-Cola (pozycja)", "KO.US", "STOCK", 3m, 60m, U(2027, 6, 5, 15), 65m, U(2027, 6, 15, 15), "9301"),
                // Fundusz kupiony przed okresem raportu - bez operacji gotówkowej zakupu; rodzaj waloru zna tylko arkusz pozycji.
                Closed("iShares Core MSCI World", "IWDA.UK", "ETF", 2m, 80m, U(2026, 5, 5, 15), 90m, U(2027, 6, 20, 15), "9302"),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Equal("Coca-Cola Company", result.Instruments.Single(i => i.Key == "KO.US").Name);
        Assert.Equal(InstrumentType.Etf, result.Instruments.Single(i => i.Key == "IWDA.UK").Type);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cfd_costs_from_the_older_report_join_the_close_from_the_newer_one(bool newerFirst)
    {
        object?[] Cfd(string type, DateTime time, decimal amount, string id, string comment) => [type, "OIL", "OIL", "CFD", time, amount, id, comment, "My Trades", "9401"];
        var older = CashOnly("USD_5_2027-06-01_2027-06-20.xlsx", U(2027, 6, 1), U(2027, 6, 20, 20),
            Cfd("Swap", U(2027, 6, 10, 22), -1.10m, "1801", "Swap of position #9401"), TotalRow(-1.10m));
        var newer = CashOnly("USD_5_2027-06-21_2027-06-30.xlsx", U(2027, 6, 21), U(2027, 6, 30, 20),
            Cfd("Swap", U(2027, 6, 24, 22), -0.40m, "1803", "Swap of position #9401"),
            Cfd("Close trade", U(2027, 6, 25, 13), 3.50m, "1802", "Profit of position #9401"),
            TotalRow(3.10m));

        var result = _importer.Parse(newerFirst ? [newer, older] : [older, newer]).WithDefaultRules(_importer);

        // Jedna operacja: wynik zamknięcia, a swapy z obu raportów jako koszty - jak przy jednym raporcie obejmującym całą pozycję.
        var close = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.DerivativeGain, 3.50m, 1.50m, PositionEffect.Close, "xtb:9401"), (close.Type, close.GrossAmount, close.Fee, close.PositionEffect, close.LotKey));
        Assert.Equal(["xtb:op:1801", "xtb:op:1802", "xtb:op:1803"], close.Parts!.Select(part => part.ExternalId).Order());
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Corrections_from_a_later_report_cancel_the_operations_of_an_earlier_one()
    {
        // Korekta dywidendy i korekta zakupu przychodzą w raporcie za następny okres - znoszą operacje z raportu wcześniejszego.
        object?[] Dividend(DateTime time, decimal amount, string id, string comment) => ["Dividend", "PZU", "PZU.PL", "STOCK", time, amount, id, comment, "My Trades", null];
        object?[] Purchase(DateTime time, decimal amount, string id) =>
            ["Stock purchase", "Orlen", "PKN.PL", "STOCK", time, amount, id, "OPEN BUY 3 @ 60.00", "My Trades", "9501"];
        var older = CashOnly("PLN_5_2027-03-01_2027-03-31.xlsx", U(2027, 3, 1), U(2027, 3, 31, 20),
            Dividend(U(2027, 3, 10, 9), 48m, "1901", "PZU.PL PLN 4.8000/ SHR"), Purchase(U(2027, 3, 12, 9), -180m, "2001"), TotalRow(-132m));
        var newer = CashOnly("PLN_5_2027-04-01_2027-04-30.xlsx", U(2027, 4, 1), U(2027, 4, 30, 20),
            Dividend(U(2027, 4, 2, 9), -48m, "1902", "PZU.PL PLN correction"), Purchase(U(2027, 4, 3, 9), 180m, "2002"), TotalRow(132m));

        var result = _importer.Parse([older, newer]).WithDefaultRules(_importer);

        Assert.Equal(2, result.Transactions.Count);
        Assert.All(result.Transactions, t => Assert.True(t.IsCancellation));
        Assert.Equal([["xtb:op:1901", "xtb:op:1902"], ["xtb:op:2001", "xtb:op:2002", "xtb:pos:9501"]],
            result.Transactions.Select(t => t.Parts!.Select(part => part.ExternalId).Order().ToArray()).OrderBy(ids => ids[0], StringComparer.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("bez wypłaty do pary", StringComparison.Ordinal) || w.Contains("bez operacji do pary", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Same_file_loaded_twice_gives_the_operations_once()
    {
        var once = _importer.Parse([KoNewer()]).WithDefaultRules(_importer);
        var twice = _importer.Parse([KoNewer(), KoNewer()]).WithDefaultRules(_importer);

        Assert.Equal(once.Transactions.Select(t => (t.ExternalId, t.Type, t.Quantity, t.GrossAmount)), twice.Transactions.Select(t => (t.ExternalId, t.Type, t.Quantity, t.GrossAmount)));
        Assert.DoesNotContain(twice.Warnings, w => AboutSums(w) || w.Contains("Open Positions", StringComparison.Ordinal) || w.Contains("identyfikator", StringComparison.Ordinal));
    }

    [Fact]
    public void Distinct_transfers_and_option_cash_operations_sharing_an_id_are_not_silently_dropped()
    {
        // Dwa różne przelewy i dwie różne operacje opcyjne o wspólnym ID (różne daty) zostają w odczycie i sumie gotówki -
        // CollectCashRows ostrzega o wspólnym identyfikatorze, ale PairTransfers ani AddOptionTransactions nie usuwają drugiego wiersza.
        var report = new ImportFile("USD_5_2027-06-01_2027-06-30.xlsx", XlsxBuilder.Build(
            ("Cash Operations", [
                .. Period("5", "Cash Operations", U(2027, 6, 1), U(2027, 6, 30, 20)),
                CashHeader,
                CashRow("Transfer", U(2027, 6, 5, 10), 100m, "2501", "Transfer 1"),
                CashRow("Transfer", U(2027, 6, 12, 10), 200m, "2501", "Transfer 2"),
                Option("Option BTO raw premium", U(2027, 6, 6, 14), -50m, "2601", "INTC.US_270716_C_42.5", "9601"),
                Option("Option BTO raw premium", U(2027, 6, 14, 14), -75m, "2601", "INTC.US_270716_C_45", "9602"),
                TotalRow(175m),
            ]),
            ("Open Positions", [
                ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 6, 30, 20)], OpenHeader,
                OptionSummary(2m, 125m, 0.625m),
                OptionOpen("9601", "BUY", 1m, 50m, 0.50m, 0.50m, U(2027, 6, 6, 14), 0m),
                OptionOpen("9602", "BUY", 1m, 75m, 0.75m, 0.75m, U(2027, 6, 14), 0m),
            ])));

        var result = _importer.Parse([report]).WithDefaultRules(_importer);

        Assert.Equal([100m, 200m], result.Transactions.Where(t => t.Type == TransactionType.Deposit).Select(t => t.GrossAmount).Order());
        Assert.Equal([50m, 75m], result.Transactions.Where(t => t.Type == TransactionType.Buy).Select(t => t.GrossAmount).Order());
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Overlapping_repeat_across_half_second_boundary_is_deduplicated_while_operations_one_second_apart_stay_separate()
    {
        // Ten sam wiersz z różnicą 2 ms po obu stronach granicy 0,5 s (w nakładających się raportach oraz w jednym arkuszu) liczy się raz,
        // natomiast dwie operacje o tym samym ID oddalone o pełną sekundę pozostają rozdzielone.
        var t499 = new DateTime(2027, 5, 10, 12, 0, 0, 499, DateTimeKind.Utc);
        var t501 = new DateTime(2027, 5, 10, 12, 0, 0, 501, DateTimeKind.Utc);
        var older = CashOnly("PLN_5_2027-05-01_2027-05-20.xlsx", U(2027, 5, 1), U(2027, 5, 20, 20),
            CashRow("Deposit", t499, 100m, "2701"),
            CashRow("Deposit", t499, 50m, "2702"),
            CashRow("Deposit", t501, 50m, "2702"),
            CashRow("Deposit", U(2027, 5, 11, 12, 0, 0), 20m, "2703"),
            TotalRow(220m));
        var newer = CashOnly("PLN_5_2027-05-05_2027-05-31.xlsx", U(2027, 5, 5), U(2027, 5, 31, 20),
            CashRow("Deposit", t501, 100m, "2701"),
            CashRow("Deposit", U(2027, 5, 11, 12, 0, 1), 30m, "2703"),
            TotalRow(130m));

        var result = _importer.Parse([older, newer]).WithDefaultRules(_importer);

        Assert.Equal([20m, 30m, 50m, 100m], result.Transactions.Select(t => t.GrossAmount).Order());
        Assert.Single(result.Warnings, w => w.Contains("2702", StringComparison.Ordinal) && w.Contains("dwa razy", StringComparison.Ordinal));
        Assert.Single(result.Warnings, w => w.Contains("2703", StringComparison.Ordinal) && w.Contains("dwie różne operacje", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, AboutSums);
    }

    [Fact]
    public void Non_xtb_file_is_rejected_with_a_readable_message()
    {
        var ex = Assert.Throws<DomainException>(() => _importer.Parse([new ImportFile("x.xlsx", "nie zip"u8.ToArray())]));
        Assert.Contains("x.xlsx", ex.Message, StringComparison.Ordinal);

        var empty = XlsxBuilder.Build(("Arkusz1", [["a", "b"]]));
        Assert.Throws<DomainException>(() => _importer.Parse([new ImportFile("y.xlsx", empty)]));
    }

    [Fact]
    public void Investment_plan_subaccount_transfers_pair_as_zero_effect_cancellation_without_stealing_nearby_fx_exchange()
    {
        // Przewalutowanie PLN → EUR 30 s przed zasileniem Planu Inwestycyjnego w EUR (100 EUR) oraz drugie zasilenie 200 EUR w tej samej sekundzie.
        var pln = new ImportFile("100001/PLN_100001_2025-05-01_2025-05-15.xlsx", XlsxBuilder.Build(("Cash Operations", [
            ["Account number", "100001"],
            ["Cash Operations"],
            ["Date from (UTC)", U(2025, 5, 1)],
            ["Date to (UTC)", U(2025, 5, 15, 20)],
            ["Type", "Instrument", "Ticker", "Category", "Time", "Amount", "ID", "Comment", "Product", "Position ID"],
            ["Transfer", null, null, null, U(2025, 5, 15, 10, 0, 10), -430m, "1001", "Transfer to EUR", "My Trades", null],
            ["Total", null, null, null, null, -430m],
        ])));
        var eur = new ImportFile("100002/EUR_100002_2025-05-01_2025-05-15.xlsx", XlsxBuilder.Build(("Cash Operations", [
            ["Account number", "100002"],
            ["Cash Operations"],
            ["Date from (UTC)", U(2025, 5, 1)],
            ["Date to (UTC)", U(2025, 5, 15, 20)],
            ["Type", "Instrument", "Ticker", "Category", "Time", "Amount", "ID", "Comment", "Product", "Position ID"],
            ["Transfer", null, null, null, U(2025, 5, 15, 10, 0, 11), 100m, "2001", "Transfer from PLN", "My Trades", null],
            ["Subaccount transfer", null, null, null, U(2025, 5, 15, 10, 0, 48), -100m, "2002", "Transfer from 100002 to 900001", "My Trades", null],
            ["Subaccount transfer", null, null, null, U(2025, 5, 15, 10, 0, 48), -200m, "2003", "Transfer from 100002 to 900002", "My Trades", null],
            ["Subaccount transfer", null, null, null, U(2025, 5, 15, 10, 0, 48), 200m, "2004", "Transfer from 100002 to 900002", "Investment Plans", null],
            ["Subaccount transfer", null, null, null, U(2025, 5, 15, 10, 0, 48), 100m, "2005", "Transfer from 100002 to 900001", "Investment Plans", null],
            ["Stock purchase", "Demo Global ETF", "DEMO.DE", "ETF", U(2025, 5, 15, 10, 0, 49), -60m, "2006", "OPEN BUY DEMO.DE 4 @ 15", "Investment Plans", "9000001"],
            ["Total", null, null, null, null, 40m],
        ])));

        var result = _importer.Parse([pln, eur]).WithDefaultRules(_importer);

        Assert.DoesNotContain(result.Warnings, AboutSums);
        var exchange = Assert.Single(result.Transactions, t => t.Type == TransactionType.CurrencyExchange);
        Assert.Equal(("xtb-cash-PLN", 430m, "xtb-cash-EUR", 100m), (exchange.CashKey, exchange.GrossAmount, exchange.CounterCashKey, exchange.CounterAmount));
        var planTransfers = result.Transactions.Where(t => t.Type == TransactionType.CashTransfer).OrderBy(t => t.GrossAmount).ToList();
        Assert.Equal(2, planTransfers.Count);
        Assert.All(planTransfers, t =>
        {
            Assert.True(t.IsCancellation);
            Assert.Equal(("xtb-cash-EUR", "xtb-cash-EUR", t.GrossAmount), (t.CashKey, t.CounterCashKey, t.CounterAmount));
            Assert.Contains("planu inwestycyjnego", t.Note!, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, t.Parts!.Count);
        });
        Assert.Equal([100m, 200m], planTransfers.Select(t => t.GrossAmount));
        var buy = Assert.Single(result.Transactions, t => t.Type == TransactionType.Buy);
        Assert.Equal(("xtb-cash-EUR", "xtb-sec-EUR", "EUR", 60m), (buy.CashKey, buy.SecuritiesKey, buy.Currency, buy.GrossAmount));
    }

    [Fact]
    public void Subaccount_transfer_pairs_even_when_earlier_counterpart_row_is_plain_transfer()
    {
        var eur = new ImportFile("EUR_100002_2025-05-15.xlsx", XlsxBuilder.Build(("Cash Operations", [
            ["Account number", "100002"],
            ["Cash Operations"],
            ["Date from (UTC)", U(2025, 5, 1)],
            ["Date to (UTC)", U(2025, 5, 15, 20)],
            ["Type", "Instrument", "Ticker", "Category", "Time", "Amount", "ID", "Comment", "Product", "Position ID"],
            ["Transfer", null, null, null, U(2025, 5, 15, 10, 0, 48), -100m, "3001", "Transfer from 100002 to 900001", "My Trades", null],
            ["Subaccount transfer", null, null, null, U(2025, 5, 15, 10, 0, 49), 100m, "3002", "Transfer from 100002 to 900001", "Investment Plans", null],
            ["Total", null, null, null, null, 0m],
        ])));

        var result = _importer.Parse([eur]).WithDefaultRules(_importer);

        var transfer = Assert.Single(result.Transactions);
        Assert.True(transfer.IsCancellation);
        Assert.Equal((TransactionType.CashTransfer, 100m, "xtb-cash-EUR", "xtb-cash-EUR"),
            (transfer.Type, transfer.GrossAmount, transfer.CashKey, transfer.CounterCashKey));
    }
}
