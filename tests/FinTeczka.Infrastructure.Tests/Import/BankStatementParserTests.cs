using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Budget;
using FinTeczka.Infrastructure.Import.Banks;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Zmyślone wyciągi w układach różnych banków (nie dane użytkownika).</summary>
public class BankStatementParserTests
{
    private static readonly BankStatementParser Parser = new();

    private static byte[] Utf8(string text) => Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(text)).ToArray();

    [Fact]
    public void Mbank_operations_list_reads_several_accounts_categories_and_amounts_with_currency()
    {
        const string csv = """
            mBank S.A. Bankowość Detaliczna;
            		www.mBank.pl;

            #Klient;
            JAN TESTOWY;

            #Waluta;#Wpływy;#Wydatki;
            PLN;1 500,00;-1 585,40;

            #Data operacji;#Opis operacji;#Rachunek;#Kategoria;#Kwota;
            2026-08-31;"SKLEP SPOŻYWCZY   ZAKUP PRZY UŻYCIU KARTY  ";"Konto osobiste 1111 ... 2222";"Żywność i chemia domowa";-85,40 PLN;;
            2026-08-30;"PRZELEW WŁASNY   11112222333344445555666677  ";"Konto osobiste 1111 ... 2222";"Nieistotne - inne";-1 500,00 PLN;;
            2026-08-30;"PRZELEW WEWNĘTRZNY PRZYCHODZĄCY";"eKonto oszczędnościowe 3333 ... 4444";"Nieistotne - inne";1 500,00 PLN;;


            """;

        var result = Parser.Parse(Utf8(csv), "lista_operacji.csv");

        Assert.Equal((BankKind.MBank, "mBank - lista operacji", false), (result.DetectedBank, result.Format, result.Unverified)); // sprawdzony na prawdziwym pliku
        Assert.Equal(["Konto osobiste 1111 ... 2222", "eKonto oszczędnościowe 3333 ... 4444"], result.SourceAccounts);
        Assert.Equal([-85.40m, -1500m, 1500m], result.Rows.Select(r => r.Amount));
        var shop = result.Rows[0];
        Assert.Equal((new DateOnly(2026, 8, 31), "PLN", "Żywność i chemia domowa"), (shop.Date, shop.Currency, shop.Category));
        Assert.Equal("SKLEP SPOŻYWCZY ZAKUP PRZY UŻYCIU KARTY", shop.Description);
        Assert.Equal("11112222333344445555666677", result.Rows[1].CounterpartyAccount); // numer z końca opisu
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Mbank_account_history_in_windows_1250_uses_the_operation_date_title_and_counterparty()
    {
        const string csv = """
            #Data księgowania;#Data operacji;#Opis operacji;#Tytuł;#Nadawca/Odbiorca;#Numer konta;#Kwota;#Saldo po operacji;
            2025-03-03;2025-03-01;ZAKUP PRZY UŻYCIU KARTY;"ŻABKA WARSZAWA";"  ";"''";-12,99;1 987,01;
            2025-03-02;2025-03-02;PRZELEW ZEWNĘTRZNY PRZYCHODZĄCY;"Wynagrodzenie 02/2025";"FIRMA SP. Z O.O.";"'12 3456 7890 1234 5678 9012 3456'";7 500,00;2 000,00;
            """;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        var result = Parser.Parse(Encoding.GetEncoding(1250).GetBytes(csv), "historia.csv");

        Assert.Equal("mBank - historia rachunku", result.Format);
        Assert.Equal([new DateOnly(2025, 3, 1), new DateOnly(2025, 3, 2)], result.Rows.Select(r => r.Date));
        Assert.Equal("ZAKUP PRZY UŻYCIU KARTY · ŻABKA WARSZAWA", result.Rows[0].Description);
        Assert.Equal((7500m, "FIRMA SP. Z O.O.", "12 3456 7890 1234 5678 9012 3456"), (result.Rows[1].Amount, result.Rows[1].Counterparty, result.Rows[1].CounterpartyAccount));
        Assert.Empty(result.SourceAccounts);
    }

    [Fact]
    public void Alior_like_export_takes_the_amount_in_account_currency_and_the_counterparty_account_by_direction()
    {
        const string csv = """
            Kryteria wyszukiwania;Wszystkie operacje
            Data transakcji;Data księgowania;Nazwa nadawcy;Nazwa odbiorcy;Szczegóły transakcji;Kwota operacji;Waluta operacji;Kwota w walucie rachunku;Waluta rachunku;Numer rachunku nadawcy;Numer rachunku odbiorcy
            05-09-2026;06-09-2026;Jan Testowy;Sklep XYZ;Płatność kartą;-20,00;EUR;-86,40;PLN;11 1111 1111 1111 1111 1111 1111;33 3333 3333 3333 3333 3333 3333
            10-09-2026;10-09-2026;Pracodawca SA;Jan Testowy;Wynagrodzenie;5000,00;PLN;5000,00;PLN;22 2222 2222 2222 2222 2222 2222;11 1111 1111 1111 1111 1111 1111
            """;

        var result = Parser.Parse(Utf8(csv), "historia_alior.csv");

        var (card, salary) = (result.Rows[0], result.Rows[1]);
        Assert.Equal((-86.40m, "PLN", new DateOnly(2026, 9, 5)), (card.Amount, card.Currency, card.Date));
        Assert.Equal("33 3333 3333 3333 3333 3333 3333", card.CounterpartyAccount); // przy wydatku - odbiorca
        Assert.Equal("22 2222 2222 2222 2222 2222 2222", salary.CounterpartyAccount); // przy wpływie - nadawca
        Assert.Equal(("Sklep XYZ", "Pracodawca SA"), (card.Counterparty, salary.Counterparty)); // bez właściciela konta - jak rachunek kontrahenta
        Assert.Equal("Płatność kartą", card.Description);
    }

    [Fact]
    public void Debit_and_credit_columns_with_comma_separator_and_currency_column()
    {
        const string csv = """
            Date,Description,Debit,Credit,Balance,Currency
            2026-01-05,"Rent, January",2500.00,,1000.00,EUR
            2026-01-06,Refund,,49.99,1049.99,EUR
            2026-01-31,Closing balance,,,1049.99,EUR
            """;

        var result = Parser.Parse(Utf8(csv), "zen.csv");

        Assert.Equal([-2500m, 49.99m], result.Rows.Select(r => r.Amount));
        Assert.All(result.Rows, r => Assert.Equal("EUR", r.Currency));
        Assert.Equal("Rent, January", result.Rows[0].Description);
        Assert.Single(result.Warnings); // wiersz salda bez kwoty
    }

    [Fact]
    public void Debit_and_credit_amount_columns_are_not_taken_for_a_signed_amount()
    {
        const string csv = """
            Data operacji;Opis operacji;Kwota obciążenia;Kwota uznania;Saldo po operacji
            2026-01-05;Czynsz za styczeń;2 500,00;;1 000,00
            2026-01-06;Zwrot za bilet;;49,99;1 049,99
            """;

        var result = Parser.Parse(Utf8(csv), "konto.csv");

        Assert.Equal([-2500m, 49.99m], result.Rows.Select(r => r.Amount));
        Assert.Equal((null, 2, 3), (result.Layout!.Amount, result.Layout.Debit, result.Layout.Credit));
    }

    [Fact]
    public void Unknown_columns_can_be_assigned_by_hand()
    {
        const string csv = """
            Kol1;Kol2;Kol3
            2026-02-01;Kino;-35,00
            2026-02-02;Zwrot;10,00
            """;

        var unknown = Parser.Parse(Utf8(csv), "inny.csv");
        Assert.Equal((false, 0, ';'), (unknown.Layout!.IsUsable, unknown.Layout.HeaderRow, unknown.Layout.Separator));
        Assert.Equal(["Kol1", "Kol2", "Kol3"], unknown.Headers);
        Assert.Equal(2, unknown.SampleRows.Count);

        var layout = new BankCsvLayout { HeaderRow = 0, Separator = ';', Date = 0, Description = [1], Amount = 2 };
        var manual = Parser.Parse(Utf8(csv), "inny.csv", layout);
        Assert.Equal("CSV - kolumny przypisane ręcznie", manual.Format);
        Assert.Equal([(-35m, "Kino"), (10m, "Zwrot")], manual.Rows.Select(r => (r.Amount, r.Description)));
    }

    /// <summary>Wyciąg MT940 jak z ZEN: dwa rachunki (EUR i PLN), opisy bez podpól, opis w dwóch wierszach.</summary>
    private const string ZenMt940 = """
        {1:F01ZENOLT21AXXX0000000000}{2:I940ZENOLT21XXXXN}{4:
        :20:STMT2026100001
        :25:/LT123456789012345678
        :28C:1/1
        :60F:C260930EUR250,00
        :61:2610021002D12,50NMSCNONREF//ZEN-001
        :86:Card payment SPAR BERLIN
        :61:2610050105C100,00NTRFNONREF//ZEN-002
        :86:Top up from PL61109010140000071219812874
         own account
        :62F:C261031EUR337,50
        -}
        :20:STMT2026100002
        :25:/LT987654321098765432
        :60F:C260930PLN1000,00
        :61:261010D49,99NMSCNONREF
        :86:Netflix.com
        :62F:C261031PLN950,01
        -
        """;

    [Fact]
    public void Mt940_statements_read_accounts_currencies_signs_and_multiline_descriptions()
    {
        var result = Parser.Parse(Utf8(ZenMt940), "zen_10_2026.sta");

        Assert.Equal(("MT940", BankKind.Zen), (result.Format, result.DetectedBank));
        Assert.Empty(result.Headers); // bez ręcznego przypisania kolumn
        Assert.Equal(["LT123456789012345678", "LT987654321098765432"], result.SourceAccounts);
        Assert.Equal([(-12.50m, "EUR"), (100m, "EUR"), (-49.99m, "PLN")], result.Rows.Select(r => (r.Amount, r.Currency)));
        Assert.Equal([new DateOnly(2026, 10, 2), new DateOnly(2026, 10, 5), new DateOnly(2026, 10, 10)], result.Rows.Select(r => r.Date));
        Assert.Equal("Card payment SPAR BERLIN", result.Rows[0].Description);
        Assert.Equal("Top up from PL61109010140000071219812874 own account", result.Rows[1].Description);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Mt940_with_polish_subfields_reads_title_counterparty_and_account_and_reversals()
    {
        const string mt940 = """
            :20:MT940
            :25:/PL61109010140000071219812874
            :60F:C261001PLN5000,00
            :61:2610031003D150,00S03412345//98765
            :86:020~00VE02PRZELEW ZEWNĘTRZNY~20Opłata za prąd~21październik 2026~30109010140~31000071219812999
            ~32ENERGIA SA~33ODDZIAŁ WARSZAWA~38PL83109010140000071219812999~6310/2026
            :61:2610041004RD150,00S034NONREF
            :86:020~00VE02STORNO~20Zwrot błędnego obciążenia
            :62F:C261031PLN5000,00
            """;

        var rows = Parser.Parse(Utf8(mt940), "wyciag.txt").Rows;

        Assert.Equal([-150m, 150m], rows.Select(r => r.Amount)); // RD - storno obciążenia, wpływ
        var power = rows[0];
        Assert.Equal("Opłata za prąd październik 2026 10/2026", power.Description);
        Assert.Equal(("ENERGIA SA ODDZIAŁ WARSZAWA", "PL83109010140000071219812999"), (power.Counterparty, power.CounterpartyAccount));
        Assert.Equal("PL61109010140000071219812874", power.AccountKey);
    }

    [Fact]
    public void Mt940_title_cut_every_27_characters_is_joined_without_extra_spaces()
    {
        const string first = "Zapłata za fakturę VAT nr F"; // dokładnie 27 znaków - ciąg dalszy w ~21
        Assert.Equal(27, first.Length);

        var (description, counterparty, account) = Mt940Parser.Details($"020~00PRZELEW~20{first}~21V/2026/10/123~32SKLEP~31123456");

        Assert.Equal(("Zapłata za fakturę VAT nr FV/2026/10/123", "SKLEP", "123456"), (description, counterparty, account));
        Assert.Equal(("Zwykły opis bez podpól", (string?)null, (string?)null), Mt940Parser.Details("Zwykły  opis bez podpól"));
    }

    [Theory]
    [InlineData("1 000,00 PLN", 1000.00, "PLN")]
    [InlineData("-18,00", -18.00, null)]
    [InlineData("−12,5 EUR", -12.5, "EUR")]
    [InlineData("(12,00)", -12.00, null)]
    [InlineData("1.234,56", 1234.56, null)]
    [InlineData("1,234.56 USD", 1234.56, "USD")]
    public void Amounts_in_bank_notations(string text, double expected, string? currency)
    {
        Assert.Equal((decimal)expected, BankStatementParser.Money(text, out var parsedCurrency));
        Assert.Equal(currency, parsedCurrency);
    }

    // Układy plików z publicznego kodu open source parsującego wyciągi (bank2ynab, konfiguracje Firefly III, konwertery CSV); dane zmyślone.

    [Fact]
    public void Pko_bp_history_takes_details_from_label_fields_and_the_card_payment_day_and_skips_a_blockade()
    {
        const string csv = """
            "Data operacji","Data waluty","Typ transakcji","Kwota","Waluta","Saldo po transakcji","Opis transakcji","","","",""
            "2026-10-12","2026-10-10","Płatność kartą","-23.40","PLN","+1876.60","Tytuł: 00000000000000000000001","Lokalizacja: Adres: SKLEP PRZYKŁADOWY Miasto: KRAKÓW Kraj: POLSKA","Data wykonania operacji: 2026-10-10","Oryginalna kwota operacji: 23.40","Numer karty: 400000******0000"
            "2026-10-13","2026-10-13","Przelew na konto","-150.00","PLN","+1726.60","Rachunek odbiorcy: 11 1111 1111 1111 1111 1111 1111","Nazwa odbiorcy: Jan Testowy","Adres odbiorcy: ul. Testowa 1","Tytuł: Za obiad",""
            "","2026-10-14","Blokada","-10.00","PLN","W rozliczeniu","Tytuł: 0001","","","",""
            "2026-10-15","2026-10-15","Przelew na rachunek","+5000.00","PLN","+6726.60","Rachunek nadawcy: 22 2222 2222 2222 2222 2222 2222","Nazwa nadawcy: Pracodawca SA","Tytuł: Wynagrodzenie","",""
            """;

        var result = Parser.Parse(MBankSamples.Cp1250(csv), "history_csv_20261016_101500.csv");

        Assert.Equal((BankKind.PkoBp, "PKO BP - historia rachunku", true), (result.DetectedBank, result.Format, result.Unverified));
        Assert.Equal(3, result.Rows.Count);
        var (card, transfer, salary) = (result.Rows[0], result.Rows[1], result.Rows[2]);
        Assert.Equal((new DateOnly(2026, 10, 10), -23.40m, "SKLEP PRZYKŁADOWY"), (card.Date, card.Amount, card.Counterparty)); // dzień płatności, nie księgowania
        Assert.Equal("Płatność kartą · SKLEP PRZYKŁADOWY KRAKÓW", card.Description);
        Assert.Equal(("Jan Testowy", "11 1111 1111 1111 1111 1111 1111", "Przelew na konto · Za obiad"), (transfer.Counterparty, transfer.CounterpartyAccount, transfer.Description));
        Assert.Equal((5000m, "22 2222 2222 2222 2222 2222 2222"), (salary.Amount, salary.CounterpartyAccount));
        Assert.Contains(result.Warnings, w => w.Contains("bez daty", StringComparison.Ordinal)); // blokada bez dnia księgowania
    }

    [Fact]
    public void Ing_transaction_list_finds_the_header_after_the_account_summary_and_ignores_blockades_and_the_footer()
    {
        const string csv = """
            "Lista transakcji";
            "Dokument nr 0000001";
            "Wybrane rachunki:";
            "Konto Przykładowe (PLN)";;"12 3456 7890 1234 5678 9012 3456";
            "Zakres dat:";"2026-10-01";"2026-10-31";

            "Data transakcji";"Data księgowania";"Dane kontrahenta";"Tytuł";"Nr rachunku";"Nazwa banku";"Szczegóły";"Nr transakcji";"Kwota transakcji (waluta rachunku)";"Waluta";"Kwota blokady/zwolnienie blokady";"Waluta";"Kwota płatności w walucie";"Waluta";"Konto";"Saldo po transakcji";"Waluta"
            "2026-10-03";"2026-10-05";"SKLEP PRZYKŁADOWY";"Płatność kartą 03.10.2026 Nr karty 4246xx0000";"";"";"";"'000000000000001'";"-45,90";"PLN";"";"";"";"";"Konto Przykładowe";"1234,56";"PLN"
            "2026-10-04";"";"SKLEP DRUGI";"Płatność kartą";"";"";"";"'000000000000002'";"";"";"-12,00";"PLN";"";"";"Konto Przykładowe";"";""
            "2026-10-06";"2026-10-06";"PRACODAWCA SA";"Wynagrodzenie";"'22222222222222222222222222'";"Bank Przykładowy";"";"'000000000000003'";"5 000,00";"PLN";"";"";"";"";"Konto Przykładowe";"6234,56";"PLN"
            "Dokument ma charakter informacyjny i nie stanowi dowodu księgowego."
            """;

        var result = Parser.Parse(MBankSamples.Cp1250(csv), "Lista_transakcji_nr_0000001_20261031.csv");

        Assert.Equal((BankKind.Ing, "ING Bank Śląski - lista transakcji"), (result.DetectedBank, result.Format));
        Assert.Equal([-45.90m, 5000m], result.Rows.Select(r => r.Amount));
        Assert.Equal(("SKLEP PRZYKŁADOWY", "PLN", "Konto Przykładowe"), (result.Rows[0].Counterparty, result.Rows[0].Currency, result.Rows[0].AccountKey));
        Assert.Equal("22222222222222222222222222", result.Rows[1].CounterpartyAccount);
    }

    [Fact]
    public void Millennium_history_reads_debits_credits_and_the_counterparty_columns()
    {
        const string csv = """
            "Numer rachunku/karty","Data transakcji","Data rozliczenia","Rodzaj transakcji","Na konto/Z konta","Odbiorca/Zleceniodawca","Opis","Obciążenia","Uznania","Saldo","Waluta"
            "PL00 1111 2222 3333 4444 5555 6666","2026-10-02","2026-10-03","PRZELEW WYCHODZĄCY","00 0000 0000 0000 0000 0000 0001","FIRMA PRZYKŁADOWA SP. Z O.O.","Faktura 1/10/2026","-150.00","","850.00","PLN"
            "PL00 1111 2222 3333 4444 5555 6666","2026-10-05","2026-10-05","PRZELEW PRZYCHODZĄCY","00 0000 0000 0000 0000 0000 0002","PRACODAWCA SA","Wynagrodzenie","","4000.00","4850.00","PLN"
            """;

        var result = Parser.Parse(Utf8(csv), "Historia_transakcji.csv");

        Assert.Equal((BankKind.Millennium, "Bank Millennium - historia transakcji"), (result.DetectedBank, result.Format));
        Assert.Equal([-150m, 4000m], result.Rows.Select(r => r.Amount));
        Assert.Equal(("FIRMA PRZYKŁADOWA SP. Z O.O.", "00 0000 0000 0000 0000 0000 0001"), (result.Rows[0].Counterparty, result.Rows[0].CounterpartyAccount));
        Assert.Equal(["PL00 1111 2222 3333 4444 5555 6666"], result.SourceAccounts);
    }

    [Fact]
    public void Revolut_statement_skips_pending_operations_and_takes_the_fee_off_the_amount_in_english_and_polish()
    {
        const string english = """
            Type,Product,Started Date,Completed Date,Description,Amount,Fee,Currency,State,Balance
            Card Payment,Current,2026-10-04 12:30:00,2026-10-05 09:00:00,Sklep Przykładowy,-24.35,0.00,PLN,COMPLETED,625.65
            Exchange,Current,2026-10-06 10:00:00,2026-10-06 10:00:00,Exchanged to EUR,-100.00,0.50,PLN,COMPLETED,525.15
            Card Payment,Current,2026-10-07 08:00:00,,Kawiarnia,-12.00,0.00,PLN,PENDING,
            Topup,Current,2026-10-08 09:00:00,2026-10-08 09:00:00,Payment from Jan Testowy,200.00,0.00,PLN,COMPLETED,725.15
            """;
        const string polish = """
            Rodzaj,Produkt,Data rozpoczęcia,Data zrealizowania,Opis,Kwota,Opłata,Waluta,State,Saldo
            Płatność kartą,Bieżące,2026-10-04 12:30:00,2026-10-05 09:00:00,Sklep Przykładowy,-24.35,0.00,PLN,ZAKOŃCZONO,625.65
            Płatność kartą,Bieżące,2026-10-07 08:00:00,,Kawiarnia,-12.00,0.00,PLN,OCZEKUJĄCE,
            """;

        var result = Parser.Parse(Utf8(english), "account-statement_2026-10-01_2026-10-31_pl-pl_000000.csv");
        var polishResult = Parser.Parse(Utf8(polish), "wyciag.csv");

        Assert.Equal((BankKind.Revolut, "Revolut - wyciąg konta"), (result.DetectedBank, result.Format));
        Assert.Equal([-24.35m, -100.50m, 200m], result.Rows.Select(r => r.Amount)); // wymiana z opłatą 0,50
        Assert.Equal((new DateOnly(2026, 10, 4), "Card Payment · Sklep Przykładowy"), (result.Rows[0].Date, result.Rows[0].Description));
        Assert.Contains(result.Warnings, w => w.Contains("niezakończonych", StringComparison.Ordinal));
        Assert.Equal(BankKind.Revolut, polishResult.DetectedBank);
        Assert.Equal([-24.35m], polishResult.Rows.Select(r => r.Amount));
    }

    [Fact]
    public void Wise_balance_statement_takes_the_merchant_or_payer_as_counterparty()
    {
        const string csv = """
            "TransferWise ID",Date,"Date Time",Amount,Currency,Description,"Payment Reference","Running Balance","Exchange From","Exchange To","Exchange Rate","Payer Name","Payee Name","Payee Account Number",Merchant,"Card Last Four Digits","Card Holder Full Name",Attachment,Note,"Total fees","Exchange To Amount","Transaction Type","Transaction Details Type"
            CARD-1000001,04-10-2026,"04-10-2026 12:30:00.000",-15.20,EUR,"Card transaction of 15.20 EUR issued by Cafe Test",,84.80,,,,,,,"Cafe Test",1234,"JAN TESTOWY",,,0.00,,DEBIT,CARD
            TRANSFER-1000002,05-10-2026,"05-10-2026 09:00:00.000",500.00,EUR,"Received money from Firma Test","Faktura 7",584.80,,,,"Firma Test",,,,,,,,0.00,,CREDIT,MONEY_ADDED
            """;

        var result = Parser.Parse(Utf8(csv), "statement_12345678_EUR_2026-10-01_2026-10-31.csv");

        Assert.Equal((BankKind.Wise, "Wise - wyciąg salda"), (result.DetectedBank, result.Format));
        Assert.Equal([(new DateOnly(2026, 10, 4), -15.20m, "EUR", "Cafe Test"), (new DateOnly(2026, 10, 5), 500m, "EUR", "Firma Test")],
            result.Rows.Select(r => (r.Date, r.Amount, r.Currency, r.Counterparty)));
    }

    [Fact]
    public void Nest_bank_history_reads_the_name_from_the_counterparty_with_address()
    {
        const string csv = """
            Numer rachunku: 11 1111 1111 1111 1111 1111 1111,
            Właściciel: JAN TESTOWY,
            Historia operacji za okres od 01.10.2026 do 31.10.2026,
            Liczba operacji: 2,
            Suma uznań: 100.00 PLN,
            Suma obciążeń: -19.17 PLN,
            Data księgowania,Data operacji,Rodzaj operacji,Kwota,Waluta,Dane kontrahenta,Numer rachunku kontrahenta,Tytuł operacji,Saldo po operacji,
            13-10-2026,11-10-2026,Płatności kartą,-19.17,PLN,"SKLEP PRZYKŁADOWY|ul. Przykładowa 1|00-001 Warszawa",,"Zakup kartą",1336.40,
            15-10-2026,15-10-2026,Przelew przychodzący,100.00,PLN,"Jan Testowy|ul. Testowa 2|00-002 Kraków",22 2222 2222 2222 2222 2222 2222,"Zwrot",1436.40,
            """;

        var result = Parser.Parse(Utf8(csv), "historia.csv");

        Assert.Equal((BankKind.Nest, "Nest Bank - historia operacji"), (result.DetectedBank, result.Format));
        Assert.Equal((new DateOnly(2026, 10, 11), -19.17m, "SKLEP PRZYKŁADOWY"), (result.Rows[0].Date, result.Rows[0].Amount, result.Rows[0].Counterparty));
        Assert.Equal(("Jan Testowy", "22 2222 2222 2222 2222 2222 2222"), (result.Rows[1].Counterparty, result.Rows[1].CounterpartyAccount));
    }

    [Fact]
    public void Erste_former_santander_history_without_a_header_row_is_read_in_its_fixed_layout()
    {
        const string csv = """
            01-10-2026,31-10-2026,'11111111111111111111111111,KONTO PRZYKŁADOWE,PLN,"850,00","1804,10",2,
            05-10-2026,03-10-2026,"PŁATNOŚĆ KARTĄ 45.90 PLN SKLEP PRZYKŁADOWY",,,"-45,90","804,10",1,
            06-10-2026,06-10-2026,"PRZELEW NA RACHUNEK",FIRMA TEST,'22222222222222222222222222,"1000,00","1804,10",2,
            """;

        var result = Parser.Parse(Utf8(csv), "historia_2026-10-31.csv");

        Assert.Equal((BankKind.Erste, "Erste Bank Polska (dawny Santander) - historia rachunku"), (result.DetectedBank, result.Format));
        Assert.Equal([(new DateOnly(2026, 10, 3), -45.90m), (new DateOnly(2026, 10, 6), 1000m)], result.Rows.Select(r => (r.Date, r.Amount)));
        Assert.Equal(("FIRMA TEST", "22222222222222222222222222"), (result.Rows[1].Counterparty, result.Rows[1].CounterpartyAccount));
        Assert.Equal("Kwota", result.Headers[5]);
    }

    [Fact]
    public void Bnp_paribas_spreadsheet_is_read_like_a_csv_and_a_rejected_operation_is_skipped()
    {
        object?[] header = ["Data transakcji", "Data zaksięgowania", "Data odrzucenia", "Kwota", "Waluta", "Nadawca", "Odbiorca", "Opis", "Produkt", "Typ transakcji",
            "Kwota zlecenia", "Waluta zlecenia", "Status", "Saldo po transakcji"];
        object?[] card = [new DateTime(2026, 10, 3), "2026-10-04", null, -45.90m, "PLN", "JAN TESTOWY", "SKLEP PRZYKŁADOWY", "Zakup kartą",
            "Konto Przykładowe\n12 3456", "Transakcja kartą", -45.90m, "PLN", "Zrealizowana", 954.10m];
        object?[] rejected = ["2026-10-05", null, "2026-10-05", -10m, "PLN", "JAN TESTOWY", "SKLEP DRUGI", "Zakup kartą", "Konto Przykładowe", "Transakcja kartą",
            -10m, "PLN", "Odrzucona", null];

        var result = Parser.Parse(TestSupport.XlsxBuilder.Build(("Zestawienie operacji", [header, card, rejected])), "Zestawienie_operacji.xlsx");

        Assert.Equal((BankKind.BnpParibas, "BNP Paribas - zestawienie operacji"), (result.DetectedBank, result.Format));
        var row = Assert.Single(result.Rows);
        Assert.Equal((new DateOnly(2026, 10, 3), -45.90m, "Zakup kartą · Transakcja kartą"), (row.Date, row.Amount, row.Description)); // data jako liczba seryjna
        Assert.Equal("SKLEP PRZYKŁADOWY", row.Counterparty); // przy wydatku odbiorca - nadawcą jest właściciel konta
        Assert.Contains(result.Warnings, w => w.Contains("niezakończonych", StringComparison.Ordinal));
    }
}
