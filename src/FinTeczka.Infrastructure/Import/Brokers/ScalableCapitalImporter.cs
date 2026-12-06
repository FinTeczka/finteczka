using System.Globalization;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Scalable Capital - eksport transakcji (Broker → Transaktionen) w CSV ze średnikiem i liczbami w zapisie niemieckim:
/// <c>date;time;status;reference;description;assetType;type;isin;shares;price;amount;fee;tax;currency</c>. Liczą się tylko wiersze „Executed”.
/// Bez symbolu - walory po ISIN. Układ z szablonu CSV Portfolio Performance i Export-To-Ghostfolio; czy kwota dywidendy jest brutto, źródła
/// nie mówią - przyjęte netto (wpływ na rachunek) plus podatek z kolumny <c>tax</c>.
/// </summary>
public sealed class ScalableCapitalImporter : ITransactionImporter
{
    private static readonly string[] Required = ["date", "status", "reference", "description", "type", "isin", "shares", "price", "amount", "currency"];

    public string Key => "scalable-capital";
    public string DisplayName => "Scalable Capital";
    public string Description => "Transakcje z Scalable Capital (Broker → Transaktionen → eksport CSV).";
    public BrokerKind Broker => BrokerKind.ScalableCapital;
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
        var import = new BrokerImportBuilder("Scalable Capital", "scalable", "Scalable Capital", BrokerKind.ScalableCapital);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var notExecuted = 0;
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0], ';') : [], Required, file.FileName, "eksport transakcji Scalable Capital");
            var ids = new RowIds();
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line, ';');
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                decimal Number(string name) => CsvTools.Number(Get(name)) ?? 0m;
                var type = Get("type");
                if (type.Length == 0 || Date(Get("date"), Get("time")) is not { } date)
                {
                    continue;
                }

                if (!Get("status").Equals("Executed", StringComparison.OrdinalIgnoreCase))
                {
                    notExecuted++;
                    continue;
                }

                var id = ids.Next($"scalable:{(Get("reference") is { Length: > 0 } reference ? reference : CsvTools.Hash(Get("date"), Get("time"), type, Get("isin"), Get("amount")))}");
                if (!seen.Add(id))
                {
                    continue;
                }

                var currency = Currencies.Normalize(Get("currency") is { Length: 3 } cur ? cur : Currencies.Eur);
                var amount = Number("amount");
                ImportedTransaction Cash(TransactionType txType, decimal value) => import.Cash(id, txType, date, value, currency, type, Get("description"));
                ImportedInstrument Instrument() => import.Instrument(Get("isin"), null, Get("description"), currency);
                switch (type.ToLowerInvariant())
                {
                    case "buy" or "savings plan" or "sell":
                        var quantity = Math.Abs(Number("shares"));
                        var price = Math.Abs(Number("price"));
                        if (quantity <= 0)
                        {
                            import.Result.Warnings.Add($"{file.FileName}: {type} {Get("description")} {date:dd.MM.yyyy} bez liczby akcji - pominięto.");
                            continue;
                        }

                        import.Add(Cash(type.Equals("sell", StringComparison.OrdinalIgnoreCase) ? TransactionType.Sell : TransactionType.Buy,
                            price > 0 ? quantity * price : amount) with
                        {
                            SecuritiesKey = import.SecuritiesKey, InstrumentKey = Instrument().Key, Quantity = quantity, Price = price, PriceCurrency = currency,
                            Fee = Math.Abs(Number("fee")), Tax = Math.Abs(Number("tax")), Note = null,
                        });
                        break;
                    case "distribution":
                        import.Add(Cash(TransactionType.Dividend, Math.Abs(amount) + Math.Abs(Number("tax"))) with
                        {
                            SecuritiesKey = import.SecuritiesKey, InstrumentKey = Instrument().Key, Tax = Math.Abs(Number("tax")),
                        });
                        break;
                    case "deposit" or "cash transfer in":
                        import.Add(Cash(TransactionType.Deposit, amount));
                        break;
                    case "withdrawal" or "cash transfer out":
                        import.Add(Cash(TransactionType.Withdrawal, amount));
                        break;
                    case "interest":
                        import.Add(Cash(TransactionType.Interest, amount));
                        break;
                    case "fee":
                        import.Add(Cash(amount <= 0 ? TransactionType.Fee : TransactionType.FeeRefund, amount));
                        break;
                    case "taxes":
                        import.Add(Cash(amount <= 0 ? TransactionType.Tax : TransactionType.TaxRefund, amount));
                        break;
                    default:
                        import.Skip(type);
                        break;
                }
            }
        }

        if (notExecuted > 0)
        {
            import.Result.Warnings.Add($"Pominięto {notExecuted} operacji niewykonanych (status inny niż „Executed”).");
        }

        return import.Build(Currencies.Eur, "operacje nieznanego rodzaju");
    }

    private static DateTime? Date(string day, string time) =>
        DateTime.TryParseExact($"{day} {(time.Length > 0 ? time : "00:00:00")}", ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : null;
}
