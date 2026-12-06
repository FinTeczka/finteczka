using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Importer demonstracyjny brokera: generuje powtarzalny zestaw operacji typowych dla danego brokera
/// (dane konta demonstracyjnego w środowisku deweloperskim). Nie jest rejestrowany w aplikacji - prawdziwe
/// importery czytają eksporty brokerów. Zawartość pliku jest ignorowana.
/// </summary>
public abstract class MockBrokerImporterBase(DateOnly? asOf = null) : ITransactionImporter
{
    public abstract string Key { get; }
    public abstract string DisplayName { get; }
    public abstract BrokerKind Broker { get; }
    public string Description => $"Importer demonstracyjny {DisplayName} - generuje przykładowe operacje. Właściwy parser zostanie dodany po dostarczeniu wzoru pliku eksportu.";
    public virtual IReadOnlyList<string> FileExtensions => [".csv", ".xlsx", ".xml", ".pdf"];
    public bool IsMock => true;

    protected abstract string BaseCurrency { get; }
    protected abstract IReadOnlyList<string> Currencies { get; }
    protected abstract IReadOnlyList<ImportedInstrument> Instruments { get; }

    /// <summary>Operacje z poprzedniego roku: (dni od 2 stycznia poprzedniego roku, typ, waluta, symbol, ilość, cena, kwota, prowizja, podatek).</summary>
    protected abstract IEnumerable<(int Day, TransactionType Type, string Currency, string? Symbol, decimal Qty, decimal Price, decimal Amount, decimal Fee, decimal Tax)> Script();

    /// <summary>
    /// Operacje z bieżącego roku (aby PIT-38, dywidendy zagraniczne i symulator podatkowy były od razu wypełnione także w bieżącym roku):
    /// pozycja w roku 0..1 (ułamek przedziału od 2 stycznia do dziś), typ, waluta, symbol, ilość, cena, kwota, prowizja, podatek.
    /// </summary>
    protected virtual IEnumerable<(double YearFraction, TransactionType Type, string Currency, string? Symbol, decimal Qty, decimal Price, decimal Amount, decimal Fee, decimal Tax)> CurrentYearScript() => [];

    public Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        var result = new ImportParseResult { Source = DisplayName + " (demo)", IsMockData = true };
        var cash = Currencies.Select(c => new ImportedCashAccount($"{Key}-cash-{c}", $"{DisplayName} {c}", c)).ToList();
        result.Accounts.Add(new ImportedBrokerAccount($"{Key}-account", $"{DisplayName} (demo)", Broker, BaseCurrency, cash,
            [new ImportedSecuritiesAccount($"{Key}-sec", "Papiery wartościowe", cash[0].Key)]));
        result.Instruments.AddRange(Instruments);

        var today = (asOf ?? DateOnly.FromDateTime(DateTime.Today)).ToDateTime(TimeOnly.MinValue);
        var prevStart = new DateTime(today.Year - 1, 1, 2, 10, 0, 0);
        var currentStart = new DateTime(today.Year, 1, 2, 10, 0, 0);
        var currentSpanDays = Math.Max(0, (today - currentStart.Date).Days);

        var n = 0;
        void Add(DateTime date, TransactionType type, string currency, string? symbol, decimal qty, decimal price, decimal amount, decimal fee, decimal tax)
        {
            n++;
            var instrument = symbol is null ? null : Instruments.First(i => i.Key == symbol);
            var gross = type is TransactionType.Buy or TransactionType.Sell ? decimal.Round(qty * price, 2) : amount;
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"demo-{Key}-{n}",
                Type = type,
                Date = date,
                CashKey = $"{Key}-cash-{currency}",
                SecuritiesKey = type is TransactionType.Buy or TransactionType.Sell ? $"{Key}-sec" : null,
                InstrumentKey = instrument?.Key,
                Quantity = qty,
                Price = price,
                PriceCurrency = instrument?.Currency,
                GrossAmount = gross,
                Fee = fee,
                Tax = tax,
                Currency = currency,
            });
        }

        foreach (var (day, type, currency, symbol, qty, price, amount, fee, tax) in Script())
        {
            Add(prevStart.AddDays(day), type, currency, symbol, qty, price, amount, fee, tax);
        }

        var currentMinute = 0;
        foreach (var (fraction, type, currency, symbol, qty, price, amount, fee, tax) in CurrentYearScript())
        {
            var offsetDays = currentSpanDays == 0 ? 0 : (int)Math.Round(Math.Clamp(fraction, 0d, 1d) * currentSpanDays);
            var date = currentStart.AddDays(offsetDays).AddMinutes(currentMinute++);
            if (date.Date > today)
            {
                date = today.AddHours(10).AddMinutes(currentMinute);
            }

            Add(date, type, currency, symbol, qty, price, amount, fee, tax);
        }

        result.Warnings.Add($"To dane przykładowe - importer {DisplayName} działa w trybie demonstracyjnym.");
        return Task.FromResult(result);
    }

    protected static ImportedInstrument Stock(string quoteSymbol, string name, string currency, string country, InstrumentType type = InstrumentType.Stock)
    {
        var dot = quoteSymbol.LastIndexOf('.');
        var symbol = dot > 0 ? quoteSymbol[..dot] : quoteSymbol;
        return new ImportedInstrument(quoteSymbol, symbol, name, currency, type, null, quoteSymbol,
            quoteSymbol.EndsWith(".WA", StringComparison.Ordinal) ? "WSE" : quoteSymbol.EndsWith(".DE", StringComparison.Ordinal) ? "GER" : "NMS", country);
    }
}

public sealed class XtbMockImporter(DateOnly? asOf = null) : MockBrokerImporterBase(asOf)
{
    public override string Key => "xtb-demo";
    public override string DisplayName => "XTB";
    public override BrokerKind Broker => BrokerKind.Xtb;
    protected override string BaseCurrency => "PLN";
    protected override IReadOnlyList<string> Currencies => ["PLN", "EUR"];
    protected override IReadOnlyList<ImportedInstrument> Instruments =>
    [
        Stock("PKN.WA", "Orlen SA", "PLN", "PL"),
        Stock("CDR.WA", "CD Projekt SA", "PLN", "PL"),
        Stock("ALR.WA", "Alior Bank SA", "PLN", "PL"),
        Stock("VWCE.DE", "Vanguard FTSE All-World UCITS ETF (Acc)", "EUR", "IE", InstrumentType.Etf),
    ];

    protected override IEnumerable<(int, TransactionType, string, string?, decimal, decimal, decimal, decimal, decimal)> Script() =>
    [
        (0, TransactionType.Deposit, "PLN", null, 0, 0, 26_000m, 0, 0),
        (1, TransactionType.Buy, "PLN", "PKN.WA", 80, 62.30m, 0, 0, 0),
        (1, TransactionType.Buy, "PLN", "CDR.WA", 35, 118.40m, 0, 0, 0),
        (2, TransactionType.Buy, "PLN", "ALR.WA", 45, 98.50m, 0, 0, 0),
        (5, TransactionType.Deposit, "EUR", null, 0, 0, 3_500m, 0, 0),
        (6, TransactionType.Buy, "EUR", "VWCE.DE", 28, 112.80m, 0, 0, 0),
        (160, TransactionType.Dividend, "PLN", "PKN.WA", 80, 0, 336m, 0, 63.84m),
        (200, TransactionType.Sell, "PLN", "CDR.WA", 10, 142.10m, 0, 0, 0),
        (230, TransactionType.Interest, "PLN", null, 0, 0, 31.45m, 0, 5.98m),
    ];

    protected override IEnumerable<(double, TransactionType, string, string?, decimal, decimal, decimal, decimal, decimal)> CurrentYearScript() =>
    [
        (0.08, TransactionType.Deposit, "PLN", null, 0, 0, 6_000m, 0, 0),
        (0.12, TransactionType.Deposit, "EUR", null, 0, 0, 1_500m, 0, 0),
        (0.15, TransactionType.Buy, "EUR", "VWCE.DE", 12, 124.50m, 0, 0, 0),
        (0.28, TransactionType.Sell, "PLN", "PKN.WA", 30, 74.80m, 0, 0, 0),    // zysk w bieżącym roku (PIT-38)
        (0.45, TransactionType.Sell, "PLN", "ALR.WA", 20, 86.20m, 0, 0, 0),    // strata częściowo kompensująca zysk w PIT-38
        (0.62, TransactionType.Dividend, "PLN", "PKN.WA", 50, 0, 215m, 0, 40.85m),
        (0.75, TransactionType.Buy, "PLN", "PKN.WA", 20, 68.40m, 0, 0, 0),
        (0.88, TransactionType.Interest, "PLN", null, 0, 0, 24.60m, 0, 4.67m),
    ];
}

public sealed class IbkrMockImporter(DateOnly? asOf = null) : MockBrokerImporterBase(asOf)
{
    public override string Key => "ibkr-demo";
    public override string DisplayName => "Interactive Brokers";
    public override BrokerKind Broker => BrokerKind.InteractiveBrokers;
    protected override string BaseCurrency => "USD";
    protected override IReadOnlyList<string> Currencies => ["USD"];
    protected override IReadOnlyList<ImportedInstrument> Instruments =>
    [
        Stock("AAPL", "Apple Inc.", "USD", "US"),
        Stock("MSFT", "Microsoft Corp.", "USD", "US"),
        Stock("JNJ", "Johnson & Johnson", "USD", "US"),
        Stock("KO", "The Coca-Cola Company", "USD", "US"),
    ];

    protected override IEnumerable<(int, TransactionType, string, string?, decimal, decimal, decimal, decimal, decimal)> Script() =>
    [
        (0, TransactionType.Deposit, "USD", null, 0, 0, 13_500m, 0, 0),
        (2, TransactionType.Buy, "USD", "AAPL", 18, 185.20m, 0, 1.00m, 0),
        (2, TransactionType.Buy, "USD", "MSFT", 8, 372.10m, 0, 1.00m, 0),
        (3, TransactionType.Buy, "USD", "JNJ", 20, 158.75m, 0, 1.00m, 0),
        (4, TransactionType.Buy, "USD", "KO", 40, 61.50m, 0, 1.00m, 0),
        (70, TransactionType.Dividend, "USD", "JNJ", 20, 0, 23.80m, 0, 3.57m),
        (95, TransactionType.Dividend, "USD", "KO", 40, 0, 19.40m, 0, 2.91m),
        (130, TransactionType.Dividend, "USD", "AAPL", 18, 0, 4.50m, 0, 0.68m),
        (180, TransactionType.Sell, "USD", "MSFT", 3, 421.35m, 0, 1.00m, 0),
        (240, TransactionType.Fee, "USD", null, 0, 0, 10m, 0, 0),
    ];

    protected override IEnumerable<(double, TransactionType, string, string?, decimal, decimal, decimal, decimal, decimal)> CurrentYearScript() =>
    [
        (0.10, TransactionType.Deposit, "USD", null, 0, 0, 2_000m, 0, 0),
        (0.18, TransactionType.Dividend, "USD", "JNJ", 20, 0, 24.80m, 0, 3.72m),  // 15% WHT USA -> dopłata 4% w PIT-38
        (0.30, TransactionType.Dividend, "USD", "KO", 40, 0, 20.40m, 0, 3.06m),
        (0.42, TransactionType.Sell, "USD", "AAPL", 6, 224.50m, 0, 1.00m, 0),     // zysk w USD (PIT-38 i PIT/ZG USA)
        (0.55, TransactionType.Dividend, "USD", "AAPL", 12, 0, 3.12m, 0, 0.47m),
        (0.68, TransactionType.Dividend, "USD", "JNJ", 20, 0, 24.80m, 0, 3.72m),
        (0.76, TransactionType.Sell, "USD", "JNJ", 5, 166.40m, 0, 1.00m, 0),
        (0.84, TransactionType.Buy, "USD", "KO", 15, 66.20m, 0, 1.00m, 0),
        (0.92, TransactionType.Dividend, "USD", "KO", 55, 0, 28.05m, 0, 4.21m),
    ];
}

public sealed class MBankMockImporter(DateOnly? asOf = null) : MockBrokerImporterBase(asOf)
{
    public override string Key => "mbank-demo";
    public override string DisplayName => "mBank eMakler";
    public override BrokerKind Broker => BrokerKind.MBank;
    protected override string BaseCurrency => "PLN";
    protected override IReadOnlyList<string> Currencies => ["PLN"];
    protected override IReadOnlyList<ImportedInstrument> Instruments =>
    [
        Stock("KGH.WA", "KGHM Polska Miedź SA", "PLN", "PL"),
        Stock("PZU.WA", "PZU SA", "PLN", "PL"),
        Stock("DNP.WA", "Dino Polska SA", "PLN", "PL"),
        Stock("ETFBW20TR.WA", "Beta ETF WIG20TR", "PLN", "PL", InstrumentType.Etf),
    ];

    protected override IEnumerable<(int, TransactionType, string, string?, decimal, decimal, decimal, decimal, decimal)> Script() =>
    [
        (0, TransactionType.Deposit, "PLN", null, 0, 0, 22_000m, 0, 0),
        (1, TransactionType.Buy, "PLN", "KGH.WA", 25, 128.50m, 0, 12.53m, 0),
        (1, TransactionType.Buy, "PLN", "PZU.WA", 200, 46.10m, 0, 35.96m, 0),
        (2, TransactionType.Buy, "PLN", "ETFBW20TR.WA", 35, 112.00m, 0, 15.29m, 0),
        (3, TransactionType.Buy, "PLN", "DNP.WA", 10, 392.00m, 0, 15.29m, 0),
        (190, TransactionType.Dividend, "PLN", "PZU.WA", 200, 0, 646m, 0, 122.74m),
        (250, TransactionType.Sell, "PLN", "KGH.WA", 25, 151.20m, 0, 14.74m, 0),
    ];

    protected override IEnumerable<(double, TransactionType, string, string?, decimal, decimal, decimal, decimal, decimal)> CurrentYearScript() =>
    [
        (0.14, TransactionType.Deposit, "PLN", null, 0, 0, 5_000m, 0, 0),
        (0.20, TransactionType.Buy, "PLN", "KGH.WA", 20, 134.00m, 0, 10.45m, 0),
        (0.35, TransactionType.Buy, "PLN", "ETFBW20TR.WA", 20, 121.50m, 0, 9.48m, 0),
        (0.58, TransactionType.Dividend, "PLN", "PZU.WA", 200, 0, 680m, 0, 129.20m),
        (0.72, TransactionType.Sell, "PLN", "KGH.WA", 10, 156.50m, 0, 6.10m, 0),
    ];
}
