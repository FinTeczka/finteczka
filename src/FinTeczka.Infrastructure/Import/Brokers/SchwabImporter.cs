using System.Globalization;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Charles Schwab - historia rachunku w CSV: <c>Date, Action, Symbol, Description, Quantity, Price, Fees &amp; Comm, Amount</c>, wszystko w USD.
/// Starszy plik ma wiersz „Transactions for account …” przed nagłówkiem, oba - stopkę „Transactions Total”. Daty „MM/DD/YYYY”, czasem
/// „MM/DD/YYYY as of MM/DD/YYYY”; kwoty „-$694.48”, „$1,259.59”. Podatek nierezydenta (NRA) to osobny wiersz z symbolem waloru.
/// Układ z otwartego kodu (cgt-calc, Export-To-Ghostfolio, opensteuerauszug).
/// </summary>
public sealed class SchwabImporter : ITransactionImporter
{
    private static readonly string[] Required = ["Date", "Action", "Symbol", "Description", "Quantity", "Price", "Amount"];

    public string Key => "schwab";
    public string DisplayName => "Charles Schwab";
    public string Description => "Historia rachunku Schwab (History → Export, CSV). Kwoty w USD; podatek nierezydenta z osobnych wierszy NRA.";
    public BrokerKind Broker => BrokerKind.Schwab;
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
        var import = new BrokerImportBuilder("Charles Schwab", "schwab", "Charles Schwab", BrokerKind.Schwab);
        var seenInFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var headerRow = lines.FindIndex(l => l.TrimStart('"').StartsWith("Date", StringComparison.Ordinal));
            var c = TradeListImport.Columns(headerRow >= 0 ? CsvTools.Split(lines[headerRow]) : [], Required, file.FileName, "historia rachunku Schwab");
            var ids = new RowIds();
            var fileIds = new List<string>();
            foreach (var line in lines.Skip(headerRow + 1))
            {
                var f = CsvTools.Split(line);
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                var action = Get("Action");
                if (action.Length == 0 || Date(Get("Date")) is not { } date)
                {
                    continue; // stopka „Transactions Total”
                }

                var symbol = Get("Symbol").ToUpperInvariant();
                var amount = BrokerImportBuilder.UsMoney(Get("Amount")) ?? 0m;
                var id = ids.Next($"schwab:{CsvTools.Hash(Get("Date"), action, symbol, Get("Quantity"), Get("Amount"), Get("Description"))}");
                fileIds.Add(id);
                if (seenInFiles.Contains(id))
                {
                    continue;
                }

                ImportedTransaction Cash(TransactionType type, decimal value) => import.Cash(id, type, date, value, Currencies.Usd, action, Get("Description"));
                ImportedTransaction WithInstrument(ImportedTransaction tx) => symbol.Length == 0 ? tx : tx with
                {
                    SecuritiesKey = import.SecuritiesKey, InstrumentKey = import.Instrument(null, symbol, Get("Description"), Currencies.Usd).Key,
                };

                switch (action.ToLowerInvariant())
                {
                    case "buy" or "sell" or "reinvest shares":
                        var buy = !action.Equals("sell", StringComparison.OrdinalIgnoreCase);
                        var quantity = Math.Abs(BrokerImportBuilder.UsMoney(Get("Quantity")) ?? 0m);
                        var price = Math.Abs(BrokerImportBuilder.UsMoney(Get("Price")) ?? 0m);
                        var fee = Math.Abs(BrokerImportBuilder.UsMoney(Get("Fees & Comm")) ?? 0m);
                        if (quantity <= 0 || symbol.Length == 0)
                        {
                            import.Result.Warnings.Add($"{file.FileName}: {action} {symbol} {date:dd.MM.yyyy} bez liczby akcji - pominięto.");
                            continue;
                        }

                        // Kwota z prowizją: przy kupnie wyższa, przy sprzedaży niższa niż wartość transakcji.
                        var gross = amount != 0 ? Math.Abs(amount) + (buy ? -fee : fee) : quantity * price;
                        import.Add(WithInstrument(Cash(buy ? TransactionType.Buy : TransactionType.Sell, gross)) with
                        {
                            Quantity = quantity, Price = price, PriceCurrency = Currencies.Usd, Fee = fee, Note = null,
                        });
                        break;
                    case "cash dividend" or "qualified dividend" or "non-qualified div" or "special qual div" or "pr yr cash div" or "reinvest dividend"
                        or "special dividend" or "long term cap gain" or "short term cap gain":
                        import.Add(WithInstrument(Cash(TransactionType.Dividend, amount)));
                        break;
                    case "nra withholding" or "nra tax adj" or "nra withhold" or "foreign tax paid":
                        import.Add(WithInstrument(Cash(amount < 0 ? TransactionType.Tax : TransactionType.TaxRefund, amount)));
                        break;
                    case "credit interest" or "bond interest" or "bank interest":
                        import.Add(Cash(TransactionType.Interest, amount));
                        break;
                    case "adr mgmt fee" or "service fee":
                        import.Add(WithInstrument(Cash(amount < 0 ? TransactionType.Fee : TransactionType.FeeRefund, amount)));
                        break;
                    case "moneylink transfer" or "wire funds" or "wire funds received" or "journal" or "moneylink deposit" or "wire received":
                        import.Add(Cash(amount < 0 ? TransactionType.Withdrawal : TransactionType.Deposit, amount));
                        break;
                    default:
                        import.Skip(action);
                        break;
                }
            }

            seenInFiles.UnionWith(fileIds);
        }

        return import.Build(Currencies.Usd, "podziały akcji, fuzje, wydzielenia, zmiany nazw");
    }

    /// <summary>„10/15/2025” albo „10/15/2025 as of 10/14/2025” - dzień zaksięgowania (pierwsza data).</summary>
    private static DateTime? Date(string value) =>
        DateTime.TryParseExact(value.Split(" as of ", StringSplitOptions.TrimEntries)[0], ["MM/dd/yyyy", "M/d/yyyy"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var date)
            ? date
            : null;
}
