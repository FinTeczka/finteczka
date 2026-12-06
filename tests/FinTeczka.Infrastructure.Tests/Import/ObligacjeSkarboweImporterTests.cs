using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

public class ObligacjeSkarboweImporterTests
{
    private readonly ObligacjeSkarboweImporter _importer = new();

    private ImportParseResult ParseCsv(string csv = BondSamples.Csv) => _importer.Parse([new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]);

    /// <summary>Gotówka na rachunku po wszystkich operacjach z pliku.</summary>
    private static decimal Cash(ImportParseResult result) => result.Transactions.Sum(t => t.Type switch
    {
        TransactionType.Deposit => t.GrossAmount,
        TransactionType.Withdrawal or TransactionType.Buy or TransactionType.Tax => -t.GrossAmount,
        TransactionType.Redemption or TransactionType.Interest => t.GrossAmount - t.Tax - t.Fee,
        _ => 0m,
    });

    [Fact]
    public void Purchases_get_a_deposit_from_the_bank_account_dated_by_the_order()
    {
        var result = ParseCsv();
        var byId = result.Transactions.ToDictionary(t => t.ExternalId!);

        var account = Assert.Single(result.Accounts);
        Assert.Equal(("osp", "Obligacje skarbowe", BrokerKind.TreasuryBonds), (account.Key, account.Name, account.Broker));
        var deposit = byId["osp:wplata:EDO0335:111:20250303"];
        Assert.Equal((TransactionType.Deposit, 1000m, new DateTime(2025, 3, 2)), (deposit.Type, deposit.GrossAmount, deposit.Date));
        var buy = byId["osp:zakup:EDO0335:111:20250303||osp:partia:EDO0335:20250303"]; // druga strona - partia, którą odtworzyłby wykup bez zakupu
        Assert.Equal((TransactionType.Buy, "EDO0335", 10m, 100m, 1000m, new DateTime(2025, 3, 3)), (buy.Type, buy.InstrumentKey, buy.Quantity, buy.Price, buy.GrossAmount, buy.Date));
        Assert.Contains(result.Warnings, w => w.Contains("Pominięto 1 dyspozycji", StringComparison.Ordinal)); // anulowana
        Assert.DoesNotContain(result.Transactions, t => t.InstrumentKey == "COI0429");
    }

    [Fact]
    public void Rollover_redeems_old_series_with_interest_and_tax_and_buys_new_one_at_rollover_price()
    {
        var result = ParseCsv();
        var byId = result.Transactions.ToDictionary(t => t.ExternalId!);

        // Zakupu ROS0625 nie ma w historii - partia z miesiąca sprzedaży serii (06.2019) i dnia z kolumny SERIA (20).
        var lot = byId["osp:partia:ROS0625:20190620"];
        Assert.Equal((TransactionType.DeliveryIn, 30m, 100m, 3000m), (lot.Type, lot.Quantity, lot.Price, lot.GrossAmount));
        Assert.Contains(result.Warnings, w => w.Contains("ROS0625", StringComparison.Ordinal) && w.Contains("20.06.2019", StringComparison.Ordinal));

        var redemption = byId["osp:wykup:ROS0625:20250620"];
        Assert.Equal((TransactionType.Redemption, 30m, 4000m, 190m, new DateTime(2025, 6, 20)),
            (redemption.Type, redemption.Quantity, redemption.GrossAmount, redemption.Tax, redemption.Date));

        var rollover = byId["osp:zakup:EDO0635:2000:20250620||osp:partia:EDO0635:20250620"];
        Assert.Equal((38m, 99.90m, 3796.20m), (rollover.Quantity, rollover.Price, rollover.GrossAmount));
        Assert.Contains("ROS0625", rollover.Note, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Deposit && t.Date == new DateTime(2025, 6, 20)); // zamiana bez wpłaty
        Assert.Equal(13.80m, result.Transactions.Single(t => t.Type == TransactionType.Withdrawal).GrossAmount);

        // Wykup przed zakupem tego samego dnia - środki z wykupu finansują zamianę.
        Assert.True(result.Transactions.IndexOf(redemption) < result.Transactions.IndexOf(rollover));
    }

    [Fact]
    public void Coupons_are_interest_with_tax_and_cash_adds_up()
    {
        var result = ParseCsv();

        var coupon = result.Transactions.Single(t => t.Type == TransactionType.Interest);
        Assert.Equal(("COI0828", 150m, 28.5m), (coupon.InstrumentKey, coupon.GrossAmount, coupon.Tax));
        Assert.Contains(result.Warnings, w => w.Contains("tajemnicza operacja", StringComparison.Ordinal));

        Assert.Equal(121.50m, Cash(result)); // tylko kupon netto - reszta się bilansuje

        Assert.Equal(["COI0828", "EDO0335", "EDO0635", "ROD0537", "ROS0625"], result.Instruments.Select(i => i.Key));
        Assert.All(result.Instruments, i => Assert.Equal((InstrumentType.TreasuryBond, "PLN", "PL"), (i.Type, i.Currency, i.Country)));
        Assert.Equal((new DateOnly(2025, 3, 2), new DateOnly(2025, 9, 9)), (result.PeriodFrom, result.PeriodTo));
    }

    [Fact]
    public void Coupon_tax_listed_before_the_interest_row_is_counted_once()
    {
        const string interest = "2025-08-01;wypłata odsetek;COI0828;0;1;0;150;zrealizowana;";
        const string tax = "2025-08-01;podatek;COI0828;0;;0;-28,5;zrealizowana;";
        Assert.Contains(interest + "\n" + tax, BondSamples.Csv.ReplaceLineEndings("\n"), StringComparison.Ordinal);
        var csv = BondSamples.Csv.ReplaceLineEndings("\n").Replace(interest + "\n" + tax, tax + "\n" + interest, StringComparison.Ordinal);

        var result = _importer.Parse([new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]);

        var coupon = result.Transactions.Single(t => t.Type == TransactionType.Interest);
        Assert.Equal((150m, 28.5m), (coupon.GrossAmount, coupon.Tax));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Tax && t.Note == "Podatek COI0828");
    }

    [Fact]
    public void Two_lots_of_one_series_redeemed_on_the_same_day_are_separate_with_their_own_interest_tax_and_fee()
    {
        const string csv = """
            DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
            2026-01-08;naliczenie wykupu na 2026-01-15;EDO0335;201;3;10;1000;zrealizowana;
            2026-01-08;wykup - odsetki;EDO0335;201;3;0;80;zrealizowana;
            2026-01-08;naliczenie wykupu na 2026-01-15;EDO0335;202;17;5;500;zrealizowana;
            2026-01-08;wykup - odsetki;EDO0335;202;17;0;35;zrealizowana;
            2026-01-15;opłata za przedterminowy wykup;EDO0335;0;;0;-15;zrealizowana;
            2026-01-15;podatek;EDO0335;0;;0;-9,5;zrealizowana;
            2026-01-15;opłata za przedterminowy wykup;EDO0335;0;;0;-30;zrealizowana;
            2026-01-15;podatek;EDO0335;0;;0;-3,8;zrealizowana;
            """;

        var result = _importer.Parse([new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]);

        // Partie z 3.03 i 17.03 (SERIA 3 i 17), opłata 3 zł za obligację: 19% × (80 - 30) = 9,50 i 19% × (35 - 15) = 3,80.
        var redemptions = result.Transactions.Where(t => t.Type == TransactionType.Redemption).ToList();
        Assert.Equal([(10m, 1080m, 30m, 9.5m), (5m, 535m, 15m, 3.8m)], redemptions.Select(t => (t.Quantity, t.GrossAmount, t.Fee, t.Tax)));
        Assert.Equal(2, redemptions.Select(t => t.ExternalId).Distinct().Count());
        Assert.Equal([10m, 5m], result.Transactions.Where(t => t.Type == TransactionType.DeliveryIn).Select(t => t.Quantity));
    }

    [Fact]
    public void Early_redemption_takes_interest_and_fee_from_the_rows_without_a_date_below_it_and_points_at_the_lot_of_its_purchase_day()
    {
        var result = ParseCsv(BondSamples.EarlyRedemptionCsv);

        // Wykup młodszej partii (SERIA 19 = zakup 19.05.2023): nominał + odsetki z wiersza bez daty, opłata 0,70 zł za obligację,
        // bez podatku - odsetki niższe od opłaty.
        var redemption = Assert.Single(result.Transactions, t => t.Type == TransactionType.Redemption);
        Assert.Equal((new DateTime(2024, 6, 12), "COI0527", 10m, 1004.5m, 7m, 0m),
            (redemption.Date, redemption.InstrumentKey, redemption.Quantity, redemption.GrossAmount, redemption.Fee, redemption.Tax));
        Assert.Equal("osp:partia:COI0527:20230519", redemption.LotKey); // ta partia, nie najstarsza
        Assert.Equal(["osp:partia:COI0527:20230504", "osp:partia:COI0527:20230519"],
            result.Transactions.Where(t => t.Type == TransactionType.Buy).Select(t => t.LotKey));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.DeliveryIn); // obie partie są w historii zakupów
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Nieobsługiwany", StringComparison.Ordinal));
        Assert.Equal(0m, Cash(result)); // wpłaty na zakupy, kupony i wykup wypłacone przelewem
        Assert.DoesNotContain(result.Warnings, MissingMoney);
        Assert.Equal(new DateOnly(2024, 6, 12), result.PeriodTo);
    }

    [Fact]
    public void Payment_on_a_day_off_settled_on_the_next_working_day_keeps_rollover_funding_and_coupon_tax_together()
    {
        // Wykup ROS w sobotę 22.07.2023: zakup EDO w drodze zamiany z dnia wykupu, a środki z wykupu, podatek i reszta - w poniedziałek.
        // Kupon ROR z wypłatą w sobotę 15.10.2022, podatek i wypłata w poniedziałek.
        const string csv = """
            DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
            2022-10-08;naliczenie odsetek na 2022-10-15;ROR1023;0;1;0;50;zrealizowana;
            2022-10-17;podatek;ROR1023;0;;0;-9,5;zrealizowana;
            2022-10-17;wypłata przelewem;ROR1023;0;;0;-40,5;zrealizowana;
            2023-07-14;zamiana obligacji;ROS0723;0;8;0;2000;zrealizowana;
            2023-07-14;zamiana obligacji;ROS0723;0;8;20;2000;zrealizowana;
            2023-07-17;naliczenie wykupu na 2023-07-22;ROS0723;9;8;0;2000;zrealizowana;
            2023-07-17;wykup - odsetki;ROS0723;9;8;0;400;zrealizowana;
            2023-07-22;zakup papierów;EDO0733;3100;8;23;2297,7;zrealizowana;
            2023-07-24;zakup papierów - zamiana;ROS0723;0;8;0;2297,7;zrealizowana;
            2023-07-24;podatek;ROS0723;0;;0;-76;zrealizowana;
            2023-07-24;wypłata przelewem;ROS0723;0;;0;-26,3;zrealizowana;
            """;

        var result = ParseCsv(csv);

        // Dotąd zakup bez środków z zamiany z tego samego dnia dostawał wpłatę z banku, a 2297,70 zł z wykupu zostawało na rachunku.
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Deposit);
        var buy = Assert.Single(result.Transactions, t => t.Type == TransactionType.Buy);
        Assert.Equal((new DateTime(2023, 7, 22), 23m, 99.90m), (buy.Date, buy.Quantity, buy.Price));
        Assert.Contains("ROS0723", buy.Note, StringComparison.Ordinal);
        Assert.Equal((2400m, 76m), result.Transactions.Where(t => t.Type == TransactionType.Redemption).Select(t => (t.GrossAmount, t.Tax)).Single());
        var coupon = Assert.Single(result.Transactions, t => t.Type == TransactionType.Interest);
        Assert.Equal((new DateTime(2022, 10, 15), 50m, 9.5m), (coupon.Date, coupon.GrossAmount, coupon.Tax));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Tax);
        Assert.Equal(0m, Cash(result));
        Assert.DoesNotContain(result.Warnings, MissingMoney);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Two_lots_of_one_series_redeemed_early_at_once_get_their_own_interest_and_fee_in_order(bool secondRowDated)
    {
        // Jak w eksporcie: najpierw wiersze z kwotami nominalnymi obu partii, potem pary odsetek i opłat w tej samej kolejności, jeden podatek
        // i jedna wypłata. Podatek ma tylko pierwsza partia: 19% × (30 - 7); druga - odsetki 2 zł niższe od opłaty 2,80 zł.
        var csv = $"""
            DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
            2024-06-03;dyspozycja przedterminowego wykupu;COI0627;0;5;10;0;zrealizowana;
            2024-06-03;dyspozycja przedterminowego wykupu;COI0627;0;20;4;0;zrealizowana;
            2024-06-12;przedterminowy wykup;COI0627;0;5;0;1000;zrealizowana;
            {(secondRowDated ? "2024-06-12" : "")};przedterminowy wykup;COI0627;0;20;0;400;zrealizowana;
            ;odsetki;COI0627;0;;0;30;zrealizowana;
            ;opłata za przedterminowy wykup;COI0627;0;;0;-7;zrealizowana;
            ;odsetki;COI0627;0;;0;2;zrealizowana;
            ;opłata za przedterminowy wykup;COI0627;0;;0;-2,8;zrealizowana;
            ;podatek;COI0627;0;;0;-4,37;zrealizowana;
            2024-06-12;wypłata przelewem;COI0627;0;;0;-1417,83;zrealizowana;
            """;

        var result = ParseCsv(csv);

        Assert.Equal([(10m, 1030m, 7m, 4.37m, "osp:partia:COI0627:20230605"), (4m, 402m, 2.8m, 0m, "osp:partia:COI0627:20230620")],
            result.Transactions.Where(t => t.Type == TransactionType.Redemption).Select(t => (t.Quantity, t.GrossAmount, t.Fee, t.Tax, t.LotKey)));
        Assert.Equal(0m, Cash(result));
        Assert.DoesNotContain(result.Warnings, MissingMoney);
    }

    [Fact]
    public void Money_left_on_the_register_pays_purchases_first_and_only_the_rest_comes_from_the_bank()
    {
        // Kupon bez wypłaty przelewem (środki zostają na rachunku rejestrowym): pierwszy zakup opłacony w całości z nich, drugi - resztą z nich
        // i przelewem z banku na brakującą część (z datą zlecenia), trzeci - przy pustym rachunku - w całości przelewem. Wykup wypłacony
        // przelewem w dniu zlecenia drugiego zakupu go nie opłaca.
        const string csv = """
            DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
            2024-05-03;naliczenie odsetek na 2024-05-10;COI0527;0;10;0;700;zrealizowana;
            2024-05-10;podatek;COI0527;0;;0;-133;zrealizowana;
            2024-05-13;dyspozycja zakupu;ROD0536;501;13;3;300;zrealizowana;
            2024-05-13;zakup papierów;ROD0536;501;13;3;300;zrealizowana;
            2024-05-20;przedterminowy wykup;COI0527;0;10;0;10000;zrealizowana;
            ;odsetki;COI0527;0;;0;5;zrealizowana;
            ;opłata za przedterminowy wykup;COI0527;0;;0;-70;zrealizowana;
            2024-05-20;wypłata przelewem;COI0527;0;;0;-9935;zrealizowana;
            2024-05-20;dyspozycja zakupu;EDO0534;502;21;50;5000;zrealizowana;
            2024-05-21;zakup papierów;EDO0534;502;21;50;5000;zrealizowana;
            2024-06-12;dyspozycja zakupu;ROD0636;503;12;3;300;zrealizowana;
            2024-06-12;zakup papierów;ROD0636;503;12;3;300;zrealizowana;
            """;

        var result = ParseCsv(csv);

        // 700 - 133 = 567 zł na rachunku; po zakupie za 300 zostaje 267, więc na zakup za 5000 przelew 4733.
        var deposits = result.Transactions.Where(t => t.Type == TransactionType.Deposit).ToList();
        Assert.Equal([(new DateTime(2024, 5, 20), 4733m), (new DateTime(2024, 6, 12), 300m)], deposits.Select(t => (t.Date, t.GrossAmount)));
        Assert.Contains("reszta ze środków na rachunku", deposits[0].Note, StringComparison.Ordinal);
        Assert.Equal(["osp:wplata:EDO0534:502:20240521", "osp:wplata:ROD0636:503:20240612"], deposits.Select(t => t.ExternalId));
        Assert.True(result.Transactions.IndexOf(deposits[0]) == result.Transactions.FindIndex(t => t.Type == TransactionType.Buy && t.InstrumentKey == "EDO0534") - 1);
        Assert.Equal(0m, Cash(result));
        Assert.DoesNotContain(result.Warnings, MissingMoney);
    }

    [Fact]
    public void Payout_without_its_inflow_in_the_file_is_reported_as_missing_money()
    {
        // Bez wierszy przedterminowego wykupu - wypłata przelewem nie ma z czego zejść.
        const string redemption = "2024-06-12;przedterminowy wykup;COI0527;0;19;0;1000;zrealizowana;\n;odsetki;COI0527;0;;0;4,5;zrealizowana;\n" +
                                  ";opłata za przedterminowy wykup;COI0527;0;;0;-7;zrealizowana;\n";
        var full = BondSamples.EarlyRedemptionCsv.ReplaceLineEndings("\n");
        Assert.Contains(redemption, full, StringComparison.Ordinal);

        var result = ParseCsv(full.Replace(redemption, string.Empty, StringComparison.Ordinal));

        var warning = Assert.Single(result.Warnings, MissingMoney);
        Assert.Contains("12.06.2024 brakuje 997,50 zł", warning, StringComparison.Ordinal);
    }

    /// <summary>Ostrzeżenie o ujemnym saldzie rachunku rejestrowego (brakujące operacje w pliku).</summary>
    private static bool MissingMoney(string warning) => warning.StartsWith("Na rachunku rejestrowym", StringComparison.Ordinal);

    [Fact]
    public void Coupon_accrued_a_week_before_payment_is_interest_on_the_payment_day_with_that_days_tax()
    {
        var result = ParseCsv(BondSamples.EarlyRedemptionCsv);

        // Identyfikator z dnia naliczenia - jak przed księgowaniem w dniu wypłaty, więc kupon zaimportowany wcześniej się nie zdubluje.
        Assert.Equal([("osp:odsetki:COI0527:20240427", new DateTime(2024, 5, 4), 140m, 26.6m), ("osp:odsetki:COI0527:20240512", new DateTime(2024, 5, 19), 70m, 13.3m)],
            result.Transactions.Where(t => t.Type == TransactionType.Interest).Select(t => (t.ExternalId, t.Date, t.GrossAmount, t.Tax)));
        Assert.DoesNotContain(result.Transactions, t => t.Type == TransactionType.Tax); // podatek przy kuponie, nie osobno
    }

    [Fact]
    public void Equal_rows_of_one_export_are_separate_operations_and_the_same_export_twice_is_read_once()
    {
        const string csv = """
            DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
            2025-02-10;przedterminowy wykup;EDO0234;0;3;0;500;zrealizowana;
            ;odsetki;EDO0234;0;;0;20;zrealizowana;
            ;opłata za przedterminowy wykup;EDO0234;0;;0;-10;zrealizowana;
            ;podatek;EDO0234;0;;0;-1,9;zrealizowana;
            2025-02-10;przedterminowy wykup;EDO0234;0;17;0;500;zrealizowana;
            ;odsetki;EDO0234;0;;0;20;zrealizowana;
            ;opłata za przedterminowy wykup;EDO0234;0;;0;-10;zrealizowana;
            ;podatek;EDO0234;0;;0;-1,9;zrealizowana;
            2025-02-10;wypłata przelewem;EDO0234;0;;0;-1016,2;zrealizowana;
            """;
        var file = Encoding.UTF8.GetBytes(csv);

        var once = _importer.Parse([new ImportFile("a.csv", file)]);
        var twice = _importer.Parse([new ImportFile("a.csv", file), new ImportFile("b.csv", file)]);
        var sheet = _importer.Parse([new ImportFile("a.xlsx", BondSamples.Xlsx(csv))]);

        // Dwie partie po 5 obligacji kupione przed okresem historii (3.02 i 17.02.2024) - każda ze swoimi odsetkami, opłatą i podatkiem
        // z wierszy pod nią, choć te wiersze są jednakowe.
        Assert.Equal([(5m, 520m, 10m, 1.9m, "osp:partia:EDO0234:20240203"), (5m, 520m, 10m, 1.9m, "osp:partia:EDO0234:20240217")],
            once.Transactions.Where(t => t.Type == TransactionType.Redemption).Select(t => (t.Quantity, t.GrossAmount, t.Fee, t.Tax, t.LotKey)));
        Assert.Equal(["osp:partia:EDO0234:20240203", "osp:partia:EDO0234:20240217"],
            once.Transactions.Where(t => t.Type == TransactionType.DeliveryIn).Select(t => t.LotKey));
        Assert.Equal(0m, Cash(once));
        Assert.Equal(once.Transactions.Select(t => (t.ExternalId, t.GrossAmount)), twice.Transactions.Select(t => (t.ExternalId, t.GrossAmount)));
        Assert.Equal(once.Transactions.Select(t => (t.ExternalId, t.GrossAmount)), sheet.Transactions.Select(t => (t.ExternalId, t.GrossAmount)));
    }

    [Fact]
    public void Spreadsheet_export_gives_the_same_result_and_overlapping_files_are_merged()
    {
        var csv = ParseCsv();
        var xlsx = _importer.Parse([new ImportFile("historia.xlsx", BondSamples.Xlsx())]);
        var both = _importer.Parse([new ImportFile("a.xlsx", BondSamples.Xlsx()), new ImportFile("b.csv", Encoding.UTF8.GetBytes(BondSamples.Csv))]);

        Assert.Equal(csv.Transactions.Select(t => (t.ExternalId, t.GrossAmount)), xlsx.Transactions.Select(t => (t.ExternalId, t.GrossAmount)));
        Assert.Equal(csv.Transactions.Select(t => t.ExternalId), both.Transactions.Select(t => t.ExternalId));
        Assert.Equal(csv.Transactions.Count, csv.Transactions.Select(t => t.ExternalId).Distinct().Count());
    }

    [Fact]
    public void Other_files_are_rejected()
    {
        var ex = Assert.Throws<DomainException>(() => _importer.Parse([new ImportFile("x.csv", "Data;Opis\n2025-01-01;x"u8.ToArray())]));
        Assert.Contains("RODZAJ DYSPOZYCJI", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Ror_and_dor_purchases_and_redemptions_get_an_instrument()
    {
        const string csv = """
            DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI
            2025-05-09;dyspozycja zakupu;ROR0526;70;10;100;10000;zrealizowana;
            2025-05-10;zakup papierów;ROR0526;70;10;100;10000;zrealizowana;
            2025-06-10;wypłata odsetek;ROR0526;0;10;0;50;zrealizowana;
            2025-06-10;podatek;ROR0526;0;;0;-9,5;zrealizowana;
            2025-05-12;zakup papierów;DOR0527;71;12;10;1000;zrealizowana;
            """;
        var result = _importer.Parse([new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]);

        Assert.Contains(result.Instruments, i => i.Key == "ROR0526" && i.Type == InstrumentType.TreasuryBond);
        Assert.Contains(result.Instruments, i => i.Key == "DOR0527");
        Assert.Contains(result.Transactions, t => t.Type == TransactionType.Buy && t.InstrumentKey == "ROR0526" && t.Quantity == 100);
        Assert.Contains(result.Transactions, t => t.Type == TransactionType.Interest && t.InstrumentKey == "ROR0526" && t.GrossAmount == 50 && t.Tax == 9.5m);
    }

}
