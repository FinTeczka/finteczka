using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Historia transakcji i historia finansowa z eMaklera (CSV, Windows-1250).</summary>
public class MBankImporterTests
{
    private readonly MBankImporter _importer = new();

    private ImportParseResult ParseBoth(string tradesName = "eMAKLER_historia_transakcji.csv") => _importer.Parse(MBankSamples.Files(tradesName)).WithDefaultRules(_importer);

    [Fact]
    public void Both_files_form_one_account_with_number_and_period()
    {
        var result = ParseBoth();

        var account = Assert.Single(result.Accounts);
        Assert.Equal(("mbank-00012345", "mBank eMakler", BrokerKind.MBank, "00012345", AccountWrapper.Standard),
            (account.Key, account.Name, account.Broker, account.AccountNumber, account.Wrapper));
        Assert.Equal(["PLN"], account.CashAccounts.Select(c => c.Currency));
        Assert.Equal((new DateOnly(2025, 1, 1), new DateOnly(2025, 3, 31)), (result.PeriodFrom, result.PeriodTo));
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
        Assert.Contains(result.Warnings, w => w.Contains("IKE", StringComparison.Ordinal)); // polska dywidenda bez podatku
    }

    [Fact]
    public void Trades_are_in_pln_with_fx_rate_and_commission()
    {
        var trades = ParseBoth().Transactions.Where(t => t.Type is TransactionType.Buy or TransactionType.Sell).OrderBy(t => t.Date).ToList();

        Assert.Equal(4, trades.Count);
        var pzu = trades[0];
        Assert.Equal((TransactionType.Buy, "PZU|WSE", 10m, 45.30m, 453m, 3m, 1m, "PLN"),
            (pzu.Type, pzu.InstrumentKey, pzu.Quantity, pzu.Price, pzu.GrossAmount, pzu.Fee, pzu.FxRate, pzu.Currency));
        Assert.Equal(new DateTime(2025, 3, 3, 10, 15, 11), pzu.Date);

        var intel = trades[1];
        Assert.Equal(("USD", 2750m, 37.32m), (intel.PriceCurrency, intel.GrossAmount, intel.Fee)); // z podatkiem transakcyjnym zagranicznym
        Assert.Equal(Math.Round(2750m / (30 * 23.50m), 6), intel.FxRate);
        Assert.Equal((TransactionType.Sell, 5m, 235.50m), (trades[2].Type, trades[2].Quantity, trades[2].GrossAmount));
    }

    [Fact]
    public void Instruments_carry_candidate_symbols_for_online_resolution()
    {
        var instruments = ParseBoth().Instruments.ToDictionary(i => i.Key);

        Assert.Equal(("PZU", "PZU.WA", "WSE", "PLN", "PL"), (instruments["PZU|WSE"].Symbol, instruments["PZU|WSE"].QuoteSymbol, instruments["PZU|WSE"].Exchange,
            instruments["PZU|WSE"].Currency, instruments["PZU|WSE"].Country));
        // Skrócona nazwa z GPW → ticker z mapy skrótów.
        Assert.Equal(("CDR", "CDR.WA"), (instruments["CDR|WSE"].Symbol, instruments["CDR|WSE"].QuoteSymbol));
        var intel = instruments["INTEL CORP|US"];
        Assert.Equal(("INTEL", "INTEL CORP", "US", "USD"), (intel.Symbol, intel.Name, intel.Exchange, intel.Currency));
        Assert.Null(intel.QuoteSymbol);

        var imperial = instruments["GB0004544929"]; // z opisu dywidendy
        Assert.Equal(("GB0004544929", "IMPERIAL BRA", "GBP", "GB"), (imperial.Isin, imperial.Name, imperial.Currency, imperial.Country));
        Assert.Equal(("PLPZU0000011", "PZU.WA"), (instruments["PLPZU0000011"].Isin, instruments["PLPZU0000011"].QuoteSymbol));
    }

    [Fact]
    public void Finance_history_maps_cash_operations_and_skips_blocks_and_settlements()
    {
        var result = ParseBoth();
        var cash = result.Transactions.Where(t => t.SecuritiesKey is null).OrderBy(t => t.Date).ToList();

        // Wpłaty mają w opisie tytuł przelewu (dowolny) - blokady, rozliczenia („WYC:”) pominięte, podatek od zakupu za granicą w prowizji zakupu.
        Assert.Equal(
            [(TransactionType.Deposit, 10000m), (TransactionType.Deposit, 2000m), (TransactionType.Deposit, 500m), (TransactionType.Dividend, 46.84m),
             (TransactionType.Dividend, 48m), (TransactionType.Fee, 5m), (TransactionType.Deposit, 1m), (TransactionType.Withdrawal, 2m), (TransactionType.Withdrawal, 100m)],
            cash.Select(t => (t.Type, t.GrossAmount)));
        var dividend = cash[4];
        Assert.Equal(("PLPZU0000011", "Dywidenda (dzień prawa 2025-02-17)"), (dividend.InstrumentKey, dividend.Note));
        Assert.All(cash, t => Assert.Equal("mbank-00012345-cash", t.CashKey));
        var title = cash[6];
        Assert.Equal("Coś zupełnie nowego", title.SourceLabel); // Windows-1250 odczytany poprawnie
        Assert.Contains("każdy opis, kwota dodatnia → Wpłata", title.RuleApplied, StringComparison.Ordinal);
        Assert.True(cash[7].IsUnclassified); // inny opis z kwotą ujemną - do reguły użytkownika
        Assert.Equal("ZASILENIE IKE", cash[2].SourceLabel);
        var intel = result.Transactions.Single(t => t.Type == TransactionType.Buy && t.PriceCurrency == "USD");
        Assert.Equal(37.32m, intel.Fee); // 31,82 prowizji + 5,50 podatku transakcyjnego zagranicznego
    }

    [Fact]
    public void Default_rules_describe_the_finance_history_mapping_and_can_be_replaced()
    {
        var rules = ((ITransactionImporter)_importer).DefaultRules;

        Assert.Contains(rules, r => r.Pattern == "wyc:" && r.Action == ImportRuleAction.Skip);
        Assert.Equal((ImportRuleMatch.Any, ImportRuleSign.Positive, ImportRuleAction.Deposit), (rules[^1].Match, rules[^1].Sign, rules[^1].Action));
        Assert.Equal("każdy opis, kwota dodatnia", rules[^1].Describe());

        // Bez reguły „blokada” blokady stają się nierozpoznane; reguła „przelew” jako opłata zmienia wpłaty.
        var custom = rules.Where(r => !r.Pattern.StartsWith("blokada", StringComparison.Ordinal)).Prepend(new ImportRule { Pattern = "PRZELEW", Match = ImportRuleMatch.Equals, Action = ImportRuleAction.Fee }).ToList();
        var result = _importer.Parse(MBankSamples.Files());
        ImportRules.Apply(result, custom);

        Assert.Contains(result.Transactions, t => t.IsUnclassified && t.SourceLabel!.StartsWith("Blokada", StringComparison.Ordinal));
        var transfer = Assert.Single(result.Transactions, t => t.SourceLabel == "PRZELEW");
        Assert.Equal((TransactionType.Fee, "Reguła 1: opis jest równy „PRZELEW” → Opłata"), (transfer.Type, transfer.RuleApplied));
        Assert.Contains(result.Skipped, t => t.SourceLabel!.StartsWith("WYC:", StringComparison.Ordinal));
    }

    [Fact]
    public void Futures_are_settled_as_results_with_costs_and_expiry_from_daily_results()
    {
        var result = _importer.Parse([new ImportFile("eMAKLER_historia_transakcji.csv", MBankSamples.Cp1250(MBankSamples.FuturesTrades)),
            new ImportFile("eMAKLER_wyniki_na_kontraktach.csv", MBankSamples.Cp1250(MBankSamples.FuturesResults))]).WithDefaultRules(_importer);

        Assert.DoesNotContain(result.Transactions, t => t.InstrumentKey == "FW20H2520" && t.Type is TransactionType.Buy or TransactionType.Sell);
        var results = result.Transactions.Where(t => t.InstrumentKey == "FW20H2520").OrderBy(t => t.Date).ToList();
        // Zamknięcie 2 z 3 kontraktów: (2500 - 2450) × 2 × 20 zł, prowizje otwarcia i zamknięcia; reszta przy wygaśnięciu: 2800 - 2000.
        Assert.Equal(
            [(TransactionType.DerivativeGain, 2000m, 36m, new DateTime(2025, 3, 12, 10, 0, 0)), (TransactionType.DerivativeGain, 800m, 9m, new DateTime(2025, 3, 21))],
            results.Select(t => (t.Type, t.GrossAmount, t.Fee, t.Date)));
        var contract = result.Instruments.Single(i => i.Key == "FW20H2520");
        Assert.Equal((InstrumentType.Future, "PL0GF0099999"), (contract.Type, contract.Isin));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Open_futures_without_daily_results_are_reported_and_offering_names_merge_with_the_company()
    {
        var result = _importer.Parse([new ImportFile("eMAKLER_historia_transakcji.csv", MBankSamples.Cp1250(MBankSamples.FuturesTrades))]).WithDefaultRules(_importer);

        Assert.Contains(result.Warnings, w => w.Contains("FW20H2520: 1 kontraktów otwartych", StringComparison.Ordinal));
        var allegro = result.Transactions.Where(t => t.Type is TransactionType.Buy or TransactionType.Sell).Select(t => t.InstrumentKey).Distinct();
        Assert.Equal(["ALE|WSE"], allegro); // „ALLEGRO-IPO” i „ALLEGRO” - jedna spółka
    }

    [Fact]
    public void Futures_open_at_export_end_stay_open_until_the_series_expires()
    {
        var result = _importer.Parse([new ImportFile("eMAKLER_historia_transakcji.csv", MBankSamples.Cp1250(MBankSamples.OpenFuturesTrades)),
            new ImportFile("eMAKLER_wyniki_na_kontraktach.csv", MBankSamples.Cp1250(MBankSamples.OpenFuturesResults))]).WithDefaultRules(_importer);

        // Tylko zamknięty kontrakt: (2650 - 2600) × 20 zł; niezrealizowane 400 zł z dziennych wyników nie jest wynikiem wygaśnięcia.
        var results = result.Transactions.Where(t => t.InstrumentKey == "FW20M2520").ToList();
        Assert.Equal([(TransactionType.DerivativeGain, 1000m, 18m, new DateTime(2025, 3, 19, 10, 0, 0))], results.Select(t => (t.Type, t.GrossAmount, t.Fee, t.Date)));
        Assert.DoesNotContain(result.Transactions, t => t.ExternalId?.EndsWith(":expiry", StringComparison.Ordinal) == true);
        Assert.Contains(result.Warnings, w => w.Contains("FW20M2520: 1 kontraktów otwartych", StringComparison.Ordinal));
    }

    [Fact]
    public void Futures_expire_on_the_last_session_before_a_holiday_third_friday()
    {
        var result = _importer.Parse([new ImportFile("eMAKLER_historia_transakcji.csv", MBankSamples.Cp1250(MBankSamples.HolidayExpiryFuturesTrades)),
            new ImportFile("eMAKLER_wyniki_na_kontraktach.csv", MBankSamples.Cp1250(MBankSamples.HolidayExpiryFuturesResults))]).WithDefaultRules(_importer);

        var expiry = Assert.Single(result.Transactions, t => t.InstrumentKey == "FUSDQ25");
        Assert.Equal((TransactionType.DerivativeGain, 50m, 5m, new DateTime(2025, 8, 14), "mbank:fut:00012345:FUSDQ25:expiry"),
            (expiry.Type, expiry.GrossAmount, expiry.Fee, expiry.Date, expiry.ExternalId));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Older_finance_descriptions_map_dividends_with_withholding_tax_and_skip_margin_and_order_releases()
    {
        var result = _importer.Parse([new ImportFile("eMAKLER_historia_finansowa.csv", MBankSamples.Cp1250(MBankSamples.FinanceVariants))]).WithDefaultRules(_importer);

        var cash = result.Transactions.OrderBy(t => t.Date).Select(t => (t.Type, t.InstrumentKey, t.GrossAmount, t.Tax)).ToList();
        Assert.Equal(
        [
            (TransactionType.Withdrawal, null, 50m, 0m),
            (TransactionType.Deposit, null, 50m, 0m), // storno przelewu - środki wróciły
            (TransactionType.Dividend, "PLTAURN00011", 100m, 0m),
            (TransactionType.Tax, "PLTAURN00011", 19m, 0m),
            (TransactionType.Dividend, "US30231G1022", 40m, 6m), // brutto 10 × 1,00 USD × 4,00; netto 34 zł
        ], cash);
        Assert.Equal(3, result.Skipped.Count); // dopłata do depozytu, zwolnienie depozytu i niewykorzystanej blokady
        Assert.Equal(("EXXON MOBI", "USD"), (result.Instruments.Single(i => i.Key == "US30231G1022").Name, result.Instruments.Single(i => i.Key == "US30231G1022").Currency));
    }

    [Theory]
    [InlineData("ALLEGRO-IPO", "ALLEGRO")]
    [InlineData("PKPCARGOIPO", "PKPCARGO")]
    [InlineData("ENERGA4", "ENERGA")]
    [InlineData("JSW1", "JSW")]
    [InlineData("XYZ-PDA", "XYZ")]
    [InlineData("ETFSP500", "ETFSP500")]
    [InlineData("11BIT", "11BIT")]
    [InlineData("PZU", "PZU")]
    public void Offering_names_are_reduced_to_the_company_name(string name, string expected)
    {
        Assert.Equal(expected, Infrastructure.Import.Common.GpwShortNames.BaseName(name));
    }

    [Fact]
    public void Ike_in_file_name_marks_the_account_wrapper()
    {
        var result = ParseBoth("eMAKLER_IKE_historia_transakcji.csv");

        var account = Assert.Single(result.Accounts);
        Assert.Equal((AccountWrapper.Ike, "mBank eMakler IKE"), (account.Wrapper, account.Name));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("IKE lub IKZE", StringComparison.Ordinal));
    }

    [Fact]
    public void Files_of_different_accounts_are_rejected_and_ike_is_recognized_only_as_a_whole_word()
    {
        // Rachunek zwykły i IKE w jednym imporcie - trafiłyby na jedno konto (i jeden rodzaj rachunku).
        ImportFile[] mixed =
        [
            new("eMAKLER_historia_transakcji.csv", MBankSamples.Cp1250(MBankSamples.Trades)),
            new("eMAKLER_IKE_historia_finansowa.csv", MBankSamples.Cp1250(MBankSamples.Finance.Replace("00012345", "00099999", StringComparison.Ordinal))),
        ];
        var error = Assert.Throws<DomainException>(() => _importer.Parse(mixed));
        Assert.Contains("00012345, 00099999", error.Message, StringComparison.Ordinal);

        // „bike” w nazwie pliku to nie IKE.
        Assert.Equal(AccountWrapper.Standard, Assert.Single(ParseBoth("eMAKLER_bike_historia_transakcji.csv").Accounts).Wrapper);
    }

    [Fact]
    public async Task Single_utf8_file_via_stream_and_unknown_files_are_handled()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(MBankSamples.Trades));
        var result = (await _importer.ParseAsync(stream, "transakcje.csv")).WithDefaultRules(_importer);
        Assert.Equal(4, result.Transactions.Count);

        Assert.Throws<DomainException>(() => _importer.Parse([new ImportFile("inny.csv", "a;b;c\n1;2;3"u8.ToArray())]));
    }
}
