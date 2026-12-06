using FinTeczka.Application.Import;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>
/// Pozostałe sekcje raportów IB z przykładów IB (zmyślone konto, tests/samples/ibkr/ibkr-dodatki-2025.csv): fundusz, obligacja z odsetkami narosłymi,
/// kuponami i wykupem, połączenie spółek, przejęcie za gotówkę, prawa poboru, ujemna płatność zastępcza, zlecenie z wykonaniami, saldo końcowe.
/// </summary>
public class IbkrExtrasImportTests
{
    private readonly IbkrImporter _importer = new();

    private ImportParseResult Parse() =>
        _importer.Parse(File.ReadAllText(SampleFiles.Path("ibkr", "ibkr-dodatki-2025.csv")), "ibkr-dodatki-2025.csv").WithDefaultRules(_importer);

    [Fact]
    public void Order_with_execution_rows_is_counted_once()
    {
        var result = Parse();

        var buy = Assert.Single(result.Transactions, t => t.InstrumentKey == "TSTA" && t.Type == TransactionType.Buy);
        Assert.Equal((1000m, 10000m, 1m), (buy.Quantity, buy.GrossAmount, buy.Fee));
    }

    [Fact]
    public void Mutual_fund_and_bond_trades_get_their_kinds_and_the_bond_is_counted_in_nominal()
    {
        var result = Parse();

        var fund = result.Instruments.Single(i => i.Key == "TSTFX");
        Assert.Equal((InstrumentType.Fund, "TSTFX", "FUNDSERV"), (fund.Type, fund.QuoteSymbol, fund.Exchange)); // fundusz z USA - notowania Yahoo po symbolu
        var bond = result.Instruments.Single(i => i.Key == "TSTGOV 4 1/2 12/15/25");
        Assert.Equal((InstrumentType.Bond, (decimal?)1m, (string?)null, "TSTGOV 4 1/2 12/15/25"), (bond.Type, bond.NominalValue, bond.QuoteSymbol, bond.Symbol));
        // Odsetki narosłe zapłacone przy zakupie (40) - część kosztu nabycia: doliczone do prowizji zakupu obligacji z tego dnia.
        var purchase = Assert.Single(result.Transactions, t => t.InstrumentKey == bond.Key && t.Type == TransactionType.Buy);
        Assert.Equal((10000m, 0.995m, 9950m, 45m), (purchase.Quantity, purchase.Price, purchase.GrossAmount, purchase.Fee));
        Assert.DoesNotContain(result.Transactions, t => t.SourceLabel?.Contains("Purchased Accrued Interest", StringComparison.Ordinal) == true);
        var redemption = Assert.Single(result.Transactions, t => t.InstrumentKey == bond.Key && t.Type == TransactionType.Redemption);
        Assert.Equal((10000m, 10000m, new DateTime(2025, 12, 15, 20, 25, 0)), (redemption.Quantity, redemption.GrossAmount, redemption.Date));

        // Kupony - odsetki.
        Assert.Equal(2, result.Transactions.Count(t => t.Type == TransactionType.Interest && t.GrossAmount == 225m));
    }

    [Fact]
    public void Fund_known_only_from_the_opening_position_keeps_its_kind()
    {
        // Okres bez transakcji funduszem i bez wiersza w „Financial Instrument Information” - rodzaj wynika tylko z kategorii pozycji.
        const string statement = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Title,Activity Statement
            Statement,Data,Period,"January 1, 2025 - December 31, 2025"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U7654323
            Account Information,Data,Base Currency,USD
            Open Positions,Header,DataDiscriminator,Asset Category,Currency,Symbol,Quantity,Mult,Cost Price,Cost Basis,Close Price,Value,Unrealized P/L,Code
            Open Positions,Data,Summary,Mutual Funds,USD,TSTFX,100,1,20,2000,22,2200,200,
            """;

        var result = _importer.Parse(statement, "ibkr-fundusz.csv");

        var fund = Assert.Single(result.Instruments);
        Assert.Equal((InstrumentType.Fund, "TSTFX"), (fund.Type, fund.QuoteSymbol));
        var opening = Assert.Single(result.Transactions, t => t.InstrumentKey == fund.Key);
        Assert.Equal((100m, 2000m), (opening.Quantity, opening.GrossAmount));
    }

    [Fact]
    public void Mergers_rights_and_payment_in_lieu_become_their_operations()
    {
        var result = Parse();

        var merger = Assert.Single(result.Transactions, t => t.Type == TransactionType.Conversion);
        Assert.Equal(("TSTB", "TSTA", 1123m, 1.123m), (merger.InstrumentKey, merger.RelatedInstrumentKey, merger.Quantity, merger.SplitRatio));
        var cashMerger = Assert.Single(result.Transactions, t => t.InstrumentKey == "TSTC" && t.Type == TransactionType.Sell);
        Assert.Equal((200m, 18.5m, 3700m), (cashMerger.Quantity, cashMerger.Price, cashMerger.GrossAmount));
        var rights = Assert.Single(result.Transactions, t => t.InstrumentKey == "TSTB.RT");
        Assert.Equal((TransactionType.DeliveryIn, 112m, 0m), (rights.Type, rights.Quantity, rights.GrossAmount));
        Assert.Equal(InstrumentType.Other, result.Instruments.Single(i => i.Key == "TSTB.RT").Type);
        var lieu = Assert.Single(result.Transactions, t => t.Note?.Contains("Payment in Lieu", StringComparison.Ordinal) == true);
        Assert.Equal((TransactionType.Fee, 15m, "TSTB"), (lieu.Type, lieu.GrossAmount, lieu.InstrumentKey));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("ręcznej weryfikacji", StringComparison.Ordinal));
        Assert.Equal([new ImportedCashBalance("ibkr-U7654322-cash-USD", new DateOnly(2025, 12, 31), 39138m)], result.CashBalances);
    }

    [Fact]
    public void Statement_of_several_accounts_is_refused()
    {
        const string statement = """
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2025 - March 31, 2025"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U7654321
            Account Information,Data,Account,U7654322
            """;

        var error = Assert.Throws<DomainException>(() => _importer.Parse(statement, "rodzina.csv"));
        Assert.Contains("kilka kont (U7654321, U7654322)", error.Message, StringComparison.Ordinal);
    }
}
