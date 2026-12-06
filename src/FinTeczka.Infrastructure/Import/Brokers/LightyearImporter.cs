using System.Globalization;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Lightyear - „Transaction report” w CSV: <c>Date, Reference, Ticker, ISIN, Type, Quantity, CCY, Price/share, Gross Amount, FX Rate, Fee, Net Amt., Tax Amt.</c>
/// Data „dd/MM/yyyy HH:mm:ss”; dywidenda z kwotą brutto, podatkiem i netto; wymiana walut (<c>Conversion</c>) to dwa wiersze z tym samym numerem.
/// Środki w walucie operacji (portfele EUR, USD, GBP). Układ z otwartego kodu (DeclaRenta, Portfolio Performance).
/// </summary>
public sealed class LightyearImporter : ITransactionImporter
{
    private static readonly string[] Required = ["Date", "Reference", "Ticker", "ISIN", "Type", "Quantity", "CCY", "Gross Amount", "Net Amt."];

    public string Key => "lightyear";
    public string DisplayName => "Lightyear";
    public string Description => "Raport transakcji z Lightyear (Account → Statements → Transaction report, CSV).";
    public BrokerKind Broker => BrokerKind.Lightyear;
    public IReadOnlyList<string> FileExtensions => [".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;
    public bool IsUnverified => true;

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public static ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var import = new BrokerImportBuilder("Lightyear", "lightyear", "Lightyear", BrokerKind.Lightyear);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var conversions = new Dictionary<string, List<(DateTime Date, string Currency, decimal Net, decimal Gross, decimal Fee)>>(StringComparer.Ordinal);
        // Plik, z którego pochodzą nogi wymiany - ta sama wymiana w nakładających się raportach liczy się raz (z pierwszego).
        var conversionFile = new Dictionary<string, ImportFile>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0]) : [], Required, file.FileName, "raport transakcji z Lightyear");
            var ids = new RowIds();
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line);
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                decimal Number(string name) => CsvTools.Number(Get(name)) ?? 0m;
                var type = Get("Type");
                if (type.Length == 0 || Date(Get("Date")) is not { } date)
                {
                    continue;
                }

                var reference = Get("Reference");
                var currency = Currencies.Normalize(Get("CCY") is { Length: 3 } ccy ? ccy : Currencies.Eur);
                if (type.Equals("Conversion", StringComparison.OrdinalIgnoreCase))
                {
                    if (conversionFile.TryAdd(reference, file) || ReferenceEquals(conversionFile[reference], file))
                    {
                        (conversions.TryGetValue(reference, out var legs) ? legs : conversions[reference] = []).Add((date, currency, Number("Net Amt."), Number("Gross Amount"), Math.Abs(Number("Fee"))));
                    }

                    continue;
                }

                var id = ids.Next($"lightyear:{(reference.Length > 0 ? reference : CsvTools.Hash(Get("Date"), type, Get("ISIN"), Get("Net Amt.")))}");
                if (!seen.Add(id))
                {
                    continue;
                }

                var gross = Math.Abs(Number("Gross Amount"));
                ImportedTransaction Cash(TransactionType txType, decimal amount) => import.Cash(id, txType, date, amount, currency, type);
                ImportedInstrument Instrument() => import.Instrument(Get("ISIN"), Get("Ticker"), Get("Ticker"), currency);
                switch (type.ToLowerInvariant())
                {
                    case "buy" or "sell":
                        var quantity = Math.Abs(Number("Quantity"));
                        if (quantity <= 0)
                        {
                            import.Result.Warnings.Add($"{file.FileName}: {type} {Get("Ticker")} {date:dd.MM.yyyy} bez liczby akcji - pominięto.");
                            continue;
                        }

                        import.Add(Cash(type.Equals("buy", StringComparison.OrdinalIgnoreCase) ? TransactionType.Buy : TransactionType.Sell, gross) with
                        {
                            SecuritiesKey = import.SecuritiesKey, InstrumentKey = Instrument().Key, Quantity = quantity,
                            Price = Number("Price/share") is > 0 and var price ? price : Math.Round(gross / quantity, 6), PriceCurrency = currency,
                            Fee = Math.Abs(Number("Fee")),
                        });
                        break;
                    case "dividend" or "distribution":
                        import.Add(Cash(TransactionType.Dividend, gross > 0 ? gross : Math.Abs(Number("Net Amt.")) + Math.Abs(Number("Tax Amt."))) with
                        {
                            SecuritiesKey = import.SecuritiesKey, InstrumentKey = Instrument().Key, Tax = Math.Abs(Number("Tax Amt.")),
                        });
                        break;
                    case "interest":
                        import.Add(Cash(TransactionType.Interest, gross > 0 ? gross : Number("Net Amt.")) with { Tax = Math.Abs(Number("Tax Amt.")) });
                        break;
                    case "deposit" or "reward":
                        import.Add(Cash(TransactionType.Deposit, gross > 0 ? gross : Number("Net Amt.")) with { Note = type.Equals("reward", StringComparison.OrdinalIgnoreCase) ? "Nagroda" : null });
                        break;
                    case "withdrawal":
                        import.Add(Cash(TransactionType.Withdrawal, gross > 0 ? gross : Number("Net Amt.")));
                        break;
                    default:
                        import.Skip(type);
                        break;
                }
            }
        }

        // Wymiana walut: noga z ujemną kwotą to waluta sprzedana (bez znaków - pierwsza w pliku); kwoty brutto, opłata osobno.
        foreach (var (reference, legs) in conversions.Where(c => c.Value.Count == 2 && c.Value[0].Currency != c.Value[1].Currency))
        {
            var (from, to) = legs[1].Net < 0 && legs[0].Net >= 0 ? (legs[1], legs[0]) : (legs[0], legs[1]);
            import.Add(new ImportedTransaction
            {
                ExternalId = $"lightyear:{reference}", Type = TransactionType.CurrencyExchange, Date = from.Date, CashKey = import.CashKey(from.Currency),
                CounterCashKey = import.CashKey(to.Currency), GrossAmount = Math.Abs(from.Gross != 0 ? from.Gross : from.Net),
                CounterAmount = Math.Abs(to.Gross != 0 ? to.Gross : to.Net), Currency = from.Currency,
                CounterCurrency = to.Currency, Fee = from.Fee + to.Fee, SourceLabel = "Conversion",
            });
        }

        foreach (var single in conversions.Where(c => c.Value.Count != 2 || c.Value[0].Currency == c.Value[1].Currency))
        {
            import.Result.Warnings.Add($"Wymiana walut {single.Key} bez pary wierszy - pominięta.");
        }

        return import.Build(Currencies.Eur, "operacje nieznanego rodzaju");
    }

    private static DateTime? Date(string value) =>
        DateTime.TryParseExact(value, ["dd/MM/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm", "dd/MM/yyyy"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
}
