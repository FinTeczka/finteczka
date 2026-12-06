using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Freetrade - „All Activity” w CSV: jeden wiersz na operację z rodzajem (<c>ORDER</c>, <c>DIVIDEND</c>, <c>TOP_UP</c>…), czasem ISO w UTC,
/// kwotą w walucie konta, kupnem/sprzedażą, ISIN-em, liczbą i ceną w walucie waloru oraz pełnymi kolumnami dywidendy (brutto, podatek, netto).
/// Nowsze pliki mają „Total Amount in Account Currency” zamiast „Total Amount”. Układ z otwartego kodu (Export-To-Ghostfolio, cgt-calc).
/// </summary>
public sealed class FreetradeImporter : ITransactionImporter
{
    private static readonly string[] Required = ["Title", "Type", "Timestamp", "Account Currency", "Buy / Sell", "ISIN", "Quantity"];

    public string Key => "freetrade";
    public string DisplayName => "Freetrade";
    public string Description => "Historia z aplikacji Freetrade (Activity → All Activity → eksport CSV).";
    public BrokerKind Broker => BrokerKind.Freetrade;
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
        var import = new BrokerImportBuilder("Freetrade", "freetrade", "Freetrade", BrokerKind.Freetrade);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accountCurrency = Currencies.Gbp;
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0]) : [], Required, file.FileName, "historia z Freetrade");
            var ids = new RowIds();
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line);
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                decimal Number(string name) => CsvTools.Number(Get(name)) ?? 0m;
                var type = Get("Type").ToUpperInvariant();
                if (type is "" or "MONTHLY_STATEMENT" or "TAX_CERTIFICATE" || BrokerImportBuilder.UtcDate(Get("Timestamp")) is not { } date)
                {
                    continue;
                }

                accountCurrency = Currencies.Normalize(Get("Account Currency") is { Length: 3 } ac ? ac : accountCurrency);
                var total = Math.Abs(CsvTools.Number(Get("Total Amount in Account Currency")) ?? Number("Total Amount"));
                var id = ids.Next($"freetrade:{(Get("Order ID") is { Length: > 0 } order ? order : CsvTools.Hash(Get("Timestamp"), type, Get("ISIN"), Get("Total Amount")))}");
                if (!seen.Add(id))
                {
                    continue;
                }

                var instrumentCurrency = Currencies.Normalize(Get("Instrument Currency") is { Length: 3 } ic ? ic : accountCurrency);
                ImportedInstrument Instrument() => import.Instrument(Get("ISIN"), Get("Ticker"), Get("Title"), instrumentCurrency);
                ImportedTransaction Cash(TransactionType txType, decimal amount) => import.Cash(id, txType, date, amount, accountCurrency, type);
                switch (type)
                {
                    case "ORDER" or "FREESHARE_ORDER":
                        var buy = !Get("Buy / Sell").Equals("SELL", StringComparison.OrdinalIgnoreCase);
                        var quantity = Math.Abs(Number("Quantity"));
                        var price = Number("Price per Share");
                        if (quantity <= 0)
                        {
                            import.Result.Warnings.Add($"{file.FileName}: {Get("Title")} {date:dd.MM.yyyy} bez liczby akcji - pominięto.");
                            continue;
                        }

                        // Opłaty (opłata skarbowa, przewalutowanie) w walucie konta - wliczone w kwotę.
                        var fees = Math.Abs(Number("Stamp Duty")) + Math.Abs(Number("FX Fee Amount"));
                        var gross = total > 0 ? (buy ? total - fees : total + fees) : Math.Abs(Number("Total Shares Amount"));
                        var fx = instrumentCurrency == accountCurrency || price <= 0 ? 1m : Math.Round(gross / (quantity * price), 10);
                        import.Add(Cash(buy ? TransactionType.Buy : TransactionType.Sell, gross) with
                        {
                            SecuritiesKey = import.SecuritiesKey, InstrumentKey = Instrument().Key, Quantity = quantity, Price = price,
                            PriceCurrency = instrumentCurrency, FxRate = fx, Fee = Math.Round(fees, 2),
                            Note = type == "FREESHARE_ORDER" ? "Darmowa akcja Freetrade" : null,
                        });
                        break;
                    case "DIVIDEND" or "PROPERTY":
                        // Kwota netto w walucie konta; brutto i podatek z kolumn dywidendy (w walucie waloru) w tej samej proporcji.
                        var net = Math.Abs(Number("Dividend Net Distribution Amount"));
                        var tax = Math.Abs(Number("Dividend Withheld Tax Amount"));
                        var taxInAccount = net > 0 && total > 0 ? tax * total / net : tax;
                        import.Add(Cash(TransactionType.Dividend, total + taxInAccount) with
                        {
                            SecuritiesKey = import.SecuritiesKey, InstrumentKey = Instrument().Key, Tax = Math.Round(taxInAccount, 2),
                        });
                        break;
                    case "INTEREST_FROM_CASH":
                        import.Add(Cash(TransactionType.Interest, total));
                        break;
                    case "TOP_UP":
                        import.Add(Cash(TransactionType.Deposit, total));
                        break;
                    case "WITHDRAWAL":
                        import.Add(Cash(TransactionType.Withdrawal, total));
                        break;
                    default:
                        import.Skip(type);
                        break;
                }
            }
        }

        return import.Build(accountCurrency, "podziały akcji i inne zdarzenia");
    }
}
