using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Pliki samych transakcji polskich biur (PKO supermakler, BM Pekao, mBank mInwestor) - układy z publicznych próbek, dane zmyślone.</summary>
public class TradeListImportersTests
{
    private static ImportFile File(string name, string text, bool bom = true) =>
        new(name, (bom ? Encoding.UTF8.GetPreamble() : []).Concat(Encoding.UTF8.GetBytes(text.Replace("\n", "\r\n", StringComparison.Ordinal))).ToArray());

    private const string PkoHistory = """
        Czas zawarcia;Walor(Portfel);Oferta;Ilość;Kurs;Kurs - waluta;Wartość;Wartość - waluta;Prowizja;Prowizja - waluta;Nr.transakcji;Data rozliczenia;Kwota nieopłacona;Status zlecenia;ID zlecenia;Giełda;Kurs przewalutowania;
        2025-03-14 10:21:07;PKNORLEN;K;15;42,10;PLN;631,50;PLN;3,00;PLN;T0000000000001;2025-03-18;Nie dotyczy;Wykonane;12345678;POL-GPW;;
        2025-04-02 15:05:44;PRZYKLAD-NC;S;20;10,50;PLN;210,00;PLN;0,82;PLN;T0000000000002;2025-04-04;Nie dotyczy;Wykonane;12345679;POL-GPW;;
        2025-04-03 09:00:01;PKNORLEN;K;5;43,00;PLN;215,00;PLN;3,00;PLN;T0000000000003;;Nie dotyczy;Anulowane;12345680;POL-GPW;;
        """;

    [Fact]
    public void Pko_supermakler_history_reads_buys_and_sells_with_the_gpw_ticker_and_skips_cancelled_orders()
    {
        var result = PkoSupermaklerImporter.Parse([File("historia_transakcji.csv", PkoHistory), File("historia_2.csv", PkoHistory)]);

        Assert.Equal(2, result.Transactions.Count); // ta sama transakcja w dwóch plikach - raz; anulowana - pominięta
        var (buy, sell) = (result.Transactions[0], result.Transactions[1]);
        Assert.Equal((TransactionType.Buy, 15m, 42.10m, 631.50m, 3m, "PLN"), (buy.Type, buy.Quantity, buy.Price, buy.GrossAmount, buy.Fee, buy.Currency));
        Assert.Equal((TransactionType.Sell, 210m, "pko-sm:T0000000000002"), (sell.Type, sell.GrossAmount, sell.ExternalId));
        var orlen = result.Instruments.Single(i => i.Key == "PKNORLEN");
        Assert.Equal(("PKN", "PKN.WA", "WSE"), (orlen.Symbol, orlen.QuoteSymbol, orlen.Exchange));
        Assert.Equal("PRZYKLAD", result.Instruments.Single(i => i.Key == "PRZYKLAD-NC").Name); // NewConnect bez przyrostka
        Assert.Equal((BrokerKind.PkoBp, "PKO BP - rachunek maklerski"), (result.Accounts.Single().Broker, result.Accounts.Single().Name));
        Assert.Contains(result.Warnings, w => w.Contains("Anulowane", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("tylko kupna i sprzedaże", StringComparison.Ordinal));
    }

    [Fact]
    public void Single_order_details_without_the_instrument_are_not_a_pko_history()
    {
        const string details = """
            Id transakcji;Ilość;Limit ceny;Waluta Limit ceny;Wartość;Waluta Wartość;Prowizja;Waluta Prowizja;Data rozliczenia;Data realizacji
            T0000000000009;10;50,00;PLN;500,00;PLN;3,00;PLN;02-06-2025;29-05-2025 13:48:42
            """;

        var error = Assert.Throws<DomainException>(() => PkoSupermaklerImporter.Parse([File("szczegoly.csv", details)]));
        Assert.Contains("Walor(Portfel)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Pekao_history_takes_the_filled_quantity_and_the_value_without_the_fee()
    {
        const string text = "Nr zlecenia\tData i czas\tData rozliczenia\tNazwa\tK/S\tRynek\tLiczba\tZrealizowano\tCena\tProwizja\tWartość\tWaluta\n"
                            + "10000001\t08-07-2025 09:37\t\tKGHM\tK\tGPW A\t400\t300\t150,00\t175,50\t45.175,50\tPLN\t\n"
                            + "10000002\t09-07-2025 12:19\t\tKGHM\tS\tGPW A\t300\t300\t160,00\t187,20\t47.812,80\tPLN\t\n";

        var result = PekaoBrokerImporter.Parse([File("historia.txt", text, bom: false)]);

        var (buy, sell) = (result.Transactions[0], result.Transactions[1]);
        Assert.Equal((TransactionType.Buy, 300m, 45_000m, 175.50m), (buy.Type, buy.Quantity, buy.GrossAmount, buy.Fee)); // 45 175,50 z prowizją
        Assert.Equal((TransactionType.Sell, 48_000m, new DateTime(2025, 7, 9, 12, 19, 0)), (sell.Type, sell.GrossAmount, sell.Date)); // 47 812,80 bez prowizji
        Assert.Equal("KGH.WA", result.Instruments.Single().QuoteSymbol);
        Assert.Equal(BrokerKind.Pekao, result.Accounts.Single().Broker);
    }

    [Fact]
    public void Minwestor_history_reads_names_of_foreign_shares_and_keeps_two_identical_fills()
    {
        const string text = """
            Walor;Giełda;K/S;Liczba;Kurs;Waluta;Wartość;Prowizja;Czas transakcji;Waluta rozliczenia;Kurs Przewalutowania
            PRZYKLADCORP;NSE;Kupno;10;120,50000000;USD;1205,00;3,50;28.05.2026 21:43:15;USD;
            PRZYKLADCORP;NSE;Kupno;10;120,50000000;USD;1205,00;3,50;28.05.2026 21:43:15;USD;
            PRZYKLADCORP;NSE;SPRZEDAŻ;5;130,00000000;USD;650,00;2,00;02.06.2026 16:00:01;PLN;3,7000
            """;

        var result = MBankMInwestorImporter.Parse([File("transakcje.csv", text)]);
        var again = MBankMInwestorImporter.Parse([File("transakcje.csv", text)]);

        Assert.Equal(3, result.Transactions.Count); // dwie realizacje po tej samej cenie - dwie transakcje
        Assert.Equal(result.Transactions.Select(t => t.ExternalId), again.Transactions.Select(t => t.ExternalId)); // ponowny import - te same identyfikatory
        var sell = result.Transactions[2];
        Assert.Equal((TransactionType.Sell, 130m, "USD", "PLN", 2405m, 3.70m), (sell.Type, sell.Price, sell.PriceCurrency, sell.Currency, sell.GrossAmount, sell.FxRate));
        var instrument = result.Instruments.Single();
        Assert.Equal(("PRZYKLADCORP", null, "USD"), (instrument.Name, instrument.QuoteSymbol, instrument.Currency)); // do rozpoznania online po nazwie
        Assert.Equal(["PLN", "USD"], result.Accounts.Single().CashAccounts.Select(c => c.Currency));
    }
}
