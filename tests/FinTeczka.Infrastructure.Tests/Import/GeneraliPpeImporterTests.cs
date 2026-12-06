using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

public class GeneraliPpeImporterTests
{
    /// <summary>Wiersz rejestru jak w wydruku „Moje inwestycje” (kwoty z twardą spacją, menu „⋮” w komórce wartości).</summary>
    private static string Register(string number, string fund, string price, string units, string profit, string value, bool loss = false) => $"""
        <tr class="wiersz_n">
          <td><a href="https://example.test/szczegolyRejestru.do?nrRejestru=1">{number}</a></td>
          <td><span class="fundusz">
              {fund}
          </span></td>
          <td class="right" nowrap="">{price}
            PLN</td>
          <td class="right" nowrap="">{units} j.u.</td>
          <td class="right zysk {(loss ? "minus" : "plus")}" nowrap="">{profit}
            PLN</td>
          <td class="lastCol right wartosc" nowrap="">{value}
            PLN
            <span class="lr-dots dots-menu"><span>⋮</span><div class="dots-menu-popup"></div></span>
          </td>
        </tr>
        """;

    private static string Product(string name, string contract, params string[] rows) => $"""
        <tr>
          <th colspan="6" class="lastCol fundusz_produkt szczeUmowy">
            <span class="lr-dots"><span>⋮</span><div class="dots-menu-popup">
              <input type="button" onclick="location.href='/dyspozPpe/wyplata.do?umowaTypId={contract}'" value="Wypłata">
            </div></span>
            <span class="produkt">
              {name}
            </span>
          </th>
        </tr>
        {string.Concat(rows)}
        """;

    private static string Group(string name) => $"""<tr><th colspan="6" class="lastCol fundusz_produkt">{name}</th></tr>""";

    private static string Page(string date, string body, string total) => $"""
        <html><head><script>var x = "<tr>";</script></head><body>
        <table><tbody><tr><td><div class="subtitle">Generali Investments TFI S.A.</div></td><td>2026-03-02 10:00</td></tr>
        <tr><td colspan="2"><b>Podsumowanie stanu rejestrów</b></td></tr>
        <tr><td colspan="2"><table class="tab_lista"><tbody>
          <tr class="tytul tytul_lista_rejestrow"><td colspan="6">Moje inwestycje - wykaz wg produktów</td></tr>
          <tr><td class="naglowek">Nr rejestru</td><td class="naglowek">Subfundusz/Fundusz</td><td class="naglowek">Cena jednostki</td>
              <td class="naglowek">Saldo jednostek</td><td class="naglowek">Zysk/strata</td><td class="naglowek">Wartość wg ostatniej wyceny</td></tr>
          <tr class="tytul tytul_typ_rejestru"><td colspan="6">Rejestry indywidualne Data wyceny: {date}</td></tr>
          {body}
          <tr class="wiersz_n"><td colspan="4" class="summary_row">Wartość PLN</td><td class="right summary_row">0,00 PLN</td>
              <td class="lastCol right summary_row summary_row_sum">{total} PLN</td></tr>
        </tbody></table></td></tr></tbody></table></body></html>
        """;

    private static readonly string Sample = Page("2026-02-27",
        Product("PPE Testowa Spółka", "PPE777",
            Group("Składka podstawowa"),
            Register("100-000-001", "Generali Akcje Małych i Średnich Spółek kat. C/Generali Fundusze FIO", "200,00", "10,5000", "300,00", "2&nbsp;100,00"),
            Register("100-000-002", "Generali Korona Obligacje kat. C/Generali Fundusze FIO", "150,50", "4,0000", "12,50", "602,00", loss: true),
            Group("Składka dodatkowa"),
            Register("100-000-003", "Generali Złota kat. C/Generali Fundusze SFIO", "120,00", "2,5000", "-20,00", "300,00")),
        "3&nbsp;002,00");

    private static ImportParseResult Parse(string html) =>
        new GeneraliPpeImporter().ParseAsync(new MemoryStream(Encoding.UTF8.GetBytes(html)), "moje-inwestycje.html").GetAwaiter().GetResult();

    [Fact]
    public void Ppe_contract_becomes_a_pension_account_with_a_securities_account_per_contribution_type()
    {
        var result = Parse(Sample);

        var account = Assert.Single(result.Accounts);
        Assert.Equal(("generali:PPE777", "PPE Testowa Spółka", BrokerKind.Generali, AccountWrapper.Ppe, "PPE777"),
            (account.Key, account.Name, account.Broker, account.Wrapper, account.AccountNumber));
        Assert.Equal(["Składka podstawowa", "Składka dodatkowa"], account.SecuritiesAccounts.Select(s => s.Name));
        Assert.Equal("PLN", Assert.Single(account.CashAccounts).Currency);
        Assert.Equal(new DateOnly(2026, 2, 27), result.HoldingsDate);
        Assert.Empty(result.Transactions);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Registers_give_units_price_value_and_net_payments_as_value_minus_profit()
    {
        var result = Parse(Sample);

        Assert.Equal(
            [("100-000-001", "generali:PPE777:Składka podstawowa", 10.5m, 200m, 2100m, 1800m),
             ("100-000-002", "generali:PPE777:Składka podstawowa", 4m, 150.5m, 602m, 614.5m), // strata w klasie „minus” bez znaku
             ("100-000-003", "generali:PPE777:Składka dodatkowa", 2.5m, 120m, 300m, 320m)],
            result.Holdings.Select(h => (h.Register!, h.SecuritiesKey, h.Quantity, h.Price, h.Value, h.Cost)));
    }

    [Fact]
    public void Funds_are_instruments_without_quotes_with_the_valuation_as_their_price()
    {
        var result = Parse(Sample);

        Assert.Equal(["GEN-AMISS-C", "GEN-KO-C", "GEN-Z-C"], result.Instruments.Select(i => i.Symbol));
        var fund = result.Instruments[0];
        Assert.Equal(("Generali Akcje Małych i Średnich Spółek kat. C", InstrumentType.Fund, "PLN", GeneraliPpeImporter.Exchange, true),
            (fund.Name, fund.Type, fund.Currency, fund.Exchange, fund.WithoutQuotes));
        Assert.Equal([(new DateOnly(2026, 2, 27), 200m)], fund.Prices!);
        Assert.Null(fund.QuoteSymbol);
    }

    [Fact]
    public void Inconsistent_values_and_totals_are_reported_and_other_contracts_skipped()
    {
        var html = Page("2026-02-27",
            Product("PPE Testowa Spółka", "PPE777", Group("Składka podstawowa"),
                Register("100-000-001", "Generali Akcje Małych i Średnich Spółek kat. C/Generali Fundusze FIO", "200,00", "10,5000", "300,00", "2&nbsp;500,00"),
                Register("100-000-002", "Generali Korona Obligacje kat. C/Generali Fundusze FIO", "100,00", "2,0000", "250,00", "200,00")) +
            Product("Rejestr zwykły", "STD1", Register("200-000-001", "Generali Korona Obligacje kat. A/Generali Fundusze FIO", "100,00", "1,0000", "0,00", "100,00")),
            "9&nbsp;999,00");

        var result = Parse(html);

        Assert.Equal([2200m, 0m], result.Holdings.Select(h => h.Cost)); // zysk większy niż wartość - wpłaty 0 zł, jednostki zostają
        Assert.Contains(result.Warnings, w => w.Contains("Zysk większy niż wartość rejestru (100-000-002)", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("100-000-001", StringComparison.Ordinal) && w.Replace('\u00a0', ' ').Contains("2 100,00", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("Rejestr zwykły", StringComparison.Ordinal));
        Assert.Throws<DomainException>(() => Parse(Page("2026-02-27", Product("Rejestr zwykły", "STD1",
            Register("200-000-001", "Generali Korona Obligacje kat. A/Generali Fundusze FIO", "100,00", "1,0000", "0,00", "100,00")), "100,00")));
    }

    [Fact]
    public void Other_files_are_rejected()
    {
        Assert.Throws<DomainException>(() => Parse("<html><body>Wyciąg z rachunku</body></html>"));
    }

    [Theory]
    [InlineData("Generali Akcji: Megatrendy kat. C", "GEN-AM-C")]
    [InlineData("Generali Korona Obligacji Uniwersalny kat. C", "GEN-KOU-C")]
    [InlineData("Generali Złota", "GEN-Z")]
    public void Fund_symbol_is_built_from_initials_and_unit_category(string subfund, string symbol) =>
        Assert.Equal(symbol, GeneraliPpeImporter.FundSymbol(subfund));
}
