using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>
/// Opcje w raportach Interactive Brokers (CSV i Flex Query) - zmyślone konto z pełnym cyklem opcji w 2025 r. (tests/samples/ibkr): opcja pokryta
/// wygasła, kupiona opcja kupna sprzedana, kupiona opcja sprzedaży wygasła, wystawiona opcja sprzedaży przydzielona, wystawiona opcja kupna
/// odkupiona i wystawiona opcja otwarta na koniec roku.
/// </summary>
public class IbkrOptionImportTests
{
    private readonly IbkrImporter _csv = new();
    private readonly IbkrFlexImporter _flex = new();

    private ImportParseResult Csv() => _csv.Parse(File.ReadAllText(SampleFiles.Path("ibkr", "ibkr-opcje-2025.csv")), "ibkr-opcje-2025.csv").WithDefaultRules(_csv);

    private ImportParseResult Flex()
    {
        using var stream = File.OpenRead(SampleFiles.Path("ibkr", "ibkr-opcje-2025.xml"));
        return _flex.Parse(stream, "ibkr-opcje-2025.xml").WithDefaultRules(_flex);
    }

    [Fact]
    public void Option_trades_are_shares_with_price_per_share_and_position_effect_from_the_codes()
    {
        var result = Csv();
        var options = result.Transactions.Where(t => result.Instruments.Any(i => i.Key == t.InstrumentKey && i.Type == InstrumentType.Option)).ToList();

        Assert.Equal(11, options.Count);
        var covered = options.Where(t => t.InstrumentKey == "TSTX 21MAR25 45 C").ToList();
        Assert.Equal([(TransactionType.Sell, 100m, 1.2m, 120m, 1.05m, PositionEffect.Open), (TransactionType.Buy, 100m, 0m, 0m, 0m, PositionEffect.Expiry)],
            covered.Select(t => (t.Type, t.Quantity, t.Price, t.GrossAmount, t.Fee, t.PositionEffect)));
        Assert.Equal("Wygaśnięcie opcji (1 kontrakt)", covered[1].Note);
        Assert.Equal(new DateTime(2025, 3, 21, 16, 20, 0), covered[1].Date);

        var longCall = options.Where(t => t.InstrumentKey == "TSTX 20JUN25 50 C").Select(t => (t.Type, t.Quantity, t.GrossAmount, t.PositionEffect));
        Assert.Equal([(TransactionType.Buy, 200m, 160m, PositionEffect.Open), (TransactionType.Sell, 200m, 300m, PositionEffect.Close)], longCall);

        // Przydzielenie: zamknięcie opcji po 0 i osobne kupno akcji po cenie wykonania w tej samej chwili.
        var assigned = options.Single(t => t.InstrumentKey == "TSTX 20JUN25 38 P" && t.Type == TransactionType.Buy);
        Assert.Equal((PositionEffect.Assignment, 0m), (assigned.PositionEffect, assigned.Price));
        var shares = result.Transactions.Single(t => t.InstrumentKey == "TSTX" && t.Date == assigned.Date);
        Assert.Equal((TransactionType.Buy, 100m, 38m, 3800m, PositionEffect.None), (shares.Type, shares.Quantity, shares.Price, shares.GrossAmount, shares.PositionEffect));

        // Walor opcji z warunkami i symbolem notowań OCC; kurs z pozycji na koniec okresu jako uzupełnienie notowań.
        var open = result.Instruments.Single(i => i.Key == "TSTX 16JAN26 45 C");
        Assert.Equal(("TSTX260116C00045000", "CBOE", new OptionContract("TSTX", OptionRight.Call, 45m, new DateOnly(2026, 1, 16))),
            (open.QuoteSymbol, open.Exchange, open.Option));
        Assert.Equal([(new DateOnly(2025, 12, 31), 0.8m)], open.Prices!);
        Assert.Equal(6, result.Instruments.Count(i => i.Type == InstrumentType.Option));

        // Konto bez stanu początkowego: wystawiona opcja otwarta na koniec roku to transakcja z okresu, a nie pozycja sprzed niego.
        Assert.DoesNotContain(result.Transactions, t => t.IsOpeningBalance && t.Type != TransactionType.Deposit);
        Assert.Contains(result.Warnings, w => w.Contains("w próbach", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("nieobsługiwana", StringComparison.Ordinal));
    }

    [Fact]
    public void Flex_query_with_options_gives_the_same_operations_and_identifiers_as_the_csv_statement()
    {
        var csv = Csv();
        var flex = Flex();

        static IEnumerable<string> Shape(ImportParseResult r) => r.Transactions
            .Select(t => $"{t.ExternalId}|{t.Type}|{t.Date:s}|{t.InstrumentKey}|{t.Quantity}|{t.Price}|{t.GrossAmount}|{t.Fee}|{t.Currency}|{t.PositionEffect}|{t.IsOpeningBalance}")
            .Where(s => !s.Contains("|Deposit|", StringComparison.Ordinal)) // wpłata ma w obu raportach inny opis (a z nim identyfikator)
            .Order(StringComparer.Ordinal);
        Assert.Equal(Shape(csv), Shape(flex));
        Assert.Equal(csv.Instruments.Where(i => i.Option is not null).OrderBy(i => i.Key).Select(i => (i.Key, i.QuoteSymbol, i.Option)),
            flex.Instruments.Where(i => i.Option is not null).OrderBy(i => i.Key).Select(i => (i.Key, i.QuoteSymbol, i.Option)));
    }

    [Fact]
    public void Trade_that_closes_and_opens_in_one_row_is_left_to_the_ledger()
    {
        const string statement = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2026 - March 31, 2026"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U7654321
            Account Information,Data,Base Currency,USD
            Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
            Trades,Data,Order,Equity and Index Options,USD,TSTX 20MAR26 40 P,"2026-01-05, 10:00:00",1,1,,-100,-1,101,0,0,O
            Trades,Data,Order,Equity and Index Options,USD,TSTX 20MAR26 40 P,"2026-01-06, 10:00:00",-3,1.5,,450,-2,-101,49,0,C;O
            """;

        var result = _csv.Parse(statement, "ibkr-2026q1.csv");

        // Sprzedaż 3 kontraktów przy 1 kupionym: silnik zamknie kupiony i wystawi 2 - bez oznaczenia zamknięcia, które blokowałoby wystawienie.
        var sale = result.Transactions.Single(t => t.Type == TransactionType.Sell);
        Assert.Equal((300m, PositionEffect.None), (sale.Quantity, sale.PositionEffect));
    }

    [Fact]
    public async Task Written_option_is_not_reconciled_across_a_gap_between_statements()
    {
        const string first = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2026 - March 31, 2026"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U7654321
            Account Information,Data,Base Currency,USD
            Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
            Open Positions,Data,Summary,Equity and Index Options,USD,TSTX 18DEC26 40 P,-1,100,1.99,-199,1.5,-150,49,
            Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
            Trades,Data,Order,Equity and Index Options,USD,TSTX 18DEC26 40 P,"2026-02-02, 10:00:00",-1,2,,200,-1,-199,0,0,O
            """;
        const string third = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"July 1, 2026 - September 30, 2026"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U7654321
            Account Information,Data,Base Currency,USD
            Mark-to-Market Performance Summary,Header,Asset Category,Symbol,Prior Quantity,Current Quantity,Prior Price,Current Price
            Mark-to-Market Performance Summary,Data,Equity and Index Options,TSTX 18DEC26 40 P,-1,-1,1.2,1.1
            Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
            Open Positions,Data,Summary,Equity and Index Options,USD,TSTX 18DEC26 40 P,-1,100,1.99,-199,1.1,-110,89,
            """;

        var merged = await _csv.ParseFilesAsync([new ImportFile("q1.csv", Encoding.UTF8.GetBytes(first)), new ImportFile("q3.csv", Encoding.UTF8.GetBytes(third))]);

        // Ta sama wystawiona opcja przed i po luce - bez przyjęcia „uzgadniającego”, które dodałoby partię kupioną obok wystawionej.
        Assert.DoesNotContain(merged.Transactions, t => t.InstrumentKey == "TSTX 18DEC26 40 P" && t.Type == TransactionType.DeliveryIn);
        Assert.Single(merged.Transactions, t => t.InstrumentKey == "TSTX 18DEC26 40 P");
    }

    [Fact]
    public void Written_option_from_before_the_period_is_an_opening_delivery_out_with_its_premium()
    {
        const string statement = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2026 - March 31, 2026"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U7654321
            Account Information,Data,Base Currency,USD
            Mark-to-Market Performance Summary,Header,Asset Category,Symbol,Prior Quantity,Current Quantity,Prior Price,Current Price
            Mark-to-Market Performance Summary,Data,Equity and Index Options,TSTX 16JAN26 45 C,-1,0,0.8,0
            Mark-to-Market Performance Summary,Data,Equity and Index Options,TSTX 20MAR26 40 P,2,2,1.1,0.9
            Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
            Open Positions,Data,Summary,Equity and Index Options,USD,TSTX 20MAR26 40 P,2,100,1.2035,240.7,0.9,180,-60.7,
            Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
            Trades,Data,Order,Equity and Index Options,USD,TSTX 16JAN26 45 C,"2026-01-16, 16:20:00",1,0,,0,0,118.95,118.95,0,C;Ep
            """;

        var result = _csv.Parse(statement, "ibkr-2026q1.csv");

        var written = result.Transactions.Single(t => t.IsOpeningBalance && t.InstrumentKey == "TSTX 16JAN26 45 C");
        // Koszt z zamknięcia w okresie (Basis wygaśnięcia = premia minus prowizja z wystawienia), bez gotówki - premię zaksięgował wcześniejszy raport.
        Assert.Equal((TransactionType.DeliveryOut, PositionEffect.Open, 100m, 118.95m, (string?)null), (written.Type, written.PositionEffect, written.Quantity, written.GrossAmount, written.CashKey));
        var bought = result.Transactions.Single(t => t.IsOpeningBalance && t.InstrumentKey == "TSTX 20MAR26 40 P");
        Assert.Equal((TransactionType.DeliveryIn, 200m, 240.7m), (bought.Type, bought.Quantity, bought.GrossAmount));
        Assert.Equal(PositionEffect.Expiry, result.Transactions.Single(t => !t.IsOpeningBalance).PositionEffect);
    }
}
