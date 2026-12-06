using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Revolut - wyciąg z inwestycji w akcje („Account statement” z Invest → Documents, CSV): data ISO w UTC, ticker bez giełdy, rodzaj
/// („BUY - MARKET”, „DIVIDEND”, „CASH TOP-UP”…), liczba, cena i kwota z walutą w polu („$52.07”, „USD 1,749.45”), waluta. Bez ISIN
/// i bez podatku u źródła: dywidenda jest netto. Układ z otwartego kodu (cgt-calc, Export-To-Ghostfolio, pit-38). Wyciąg konta
/// bankowego Revolut to inny plik - import w Wydatkach.
/// </summary>
public sealed class RevolutInvestImporter : ITransactionImporter
{
    private const string AccountKey = "revolut";
    private const string SecuritiesKey = "revolut-sec";
    private static readonly string[] Required = ["Date", "Ticker", "Type", "Quantity", "Price per share", "Total Amount", "Currency"];

    public string Key => "revolut-invest";
    public string DisplayName => "Revolut - akcje";
    public string Description =>
        "Wyciąg z inwestycji w akcje (Invest → Documents → Stocks → Account statement, CSV, „All time”). Dywidendy są w nim netto - podatek u źródła dopisz z rocznego zestawienia.";
    public BrokerKind Broker => BrokerKind.Revolut;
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
        var import = new BrokerImportBuilder("Revolut", AccountKey, "Revolut - akcje", BrokerKind.Revolut);
        var seenInFiles = new HashSet<string>(StringComparer.Ordinal);
        var dividends = 0;
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0]) : [], Required, file.FileName, "wyciąg z inwestycji Revolut");
            var ids = new RowIds();
            var fileIds = new List<string>();
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line);
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                var type = Get("Type").ToUpperInvariant();
                if (type.Length == 0 || BrokerImportBuilder.UtcDate(Get("Date")) is not { } date)
                {
                    continue;
                }

                var currency = Currencies.Normalize(Get("Currency") is { Length: 3 } cur ? cur : Currencies.Usd);
                var signed = Money(Get("Total Amount")) ?? 0m;
                var ticker = Get("Ticker").ToUpperInvariant();
                var quantity = Math.Abs(CsvTools.Number(Get("Quantity")) ?? 0m);
                var id = ids.Next($"revolut:{CsvTools.Hash(Get("Date"), ticker, type, Get("Quantity"), Get("Total Amount"))}");
                fileIds.Add(id);
                if (seenInFiles.Contains(id))
                {
                    continue; // ten sam okres w dwóch wyciągach
                }

                ImportedTransaction Cash(TransactionType txType) => import.Cash(id, txType, date, signed, currency, type);
                if (type.StartsWith("BUY", StringComparison.Ordinal) || type.StartsWith("SELL", StringComparison.Ordinal))
                {
                    if (quantity <= 0 || ticker.Length == 0)
                    {
                        import.Result.Warnings.Add($"{file.FileName}: {type} {ticker} {date:dd.MM.yyyy} bez liczby akcji - pominięto.");
                        continue;
                    }

                    // Cena w pliku bywa zaokrąglona, a prowizja jest w kwocie - cena z kwoty.
                    var total = Math.Abs(signed);
                    import.Add(Cash(type.StartsWith("BUY", StringComparison.Ordinal) ? TransactionType.Buy : TransactionType.Sell) with
                    {
                        SecuritiesKey = import.SecuritiesKey, InstrumentKey = import.Instrument(null, ticker, null, currency).Key, Quantity = quantity,
                        Price = total > 0 ? Math.Round(total / quantity, 6) : Math.Abs(Money(Get("Price per share")) ?? 0m), PriceCurrency = currency,
                    });
                }
                else if (type == "DIVIDEND")
                {
                    dividends++;
                    import.Add(Cash(TransactionType.Dividend) with
                    {
                        SecuritiesKey = import.SecuritiesKey, InstrumentKey = import.Instrument(null, ticker, null, currency).Key,
                    });
                }
                else if (type.StartsWith("DIVIDEND TAX", StringComparison.Ordinal))
                {
                    import.Add(Cash(signed < 0 ? TransactionType.Tax : TransactionType.TaxRefund) with
                    {
                        SecuritiesKey = ticker.Length > 0 ? import.SecuritiesKey : null,
                        InstrumentKey = ticker.Length > 0 ? import.Instrument(null, ticker, null, currency).Key : null,
                    });
                }
                else if (type is "CASH TOP-UP" or "CASH WITHDRAWAL" or "CUSTODY FEE")
                {
                    import.Add(Cash(type switch { "CASH TOP-UP" => TransactionType.Deposit, "CASH WITHDRAWAL" => TransactionType.Withdrawal, _ => TransactionType.Fee }));
                }
                else
                {
                    // Podział akcji, przeniesienie pozycji między spółkami Revolut, nagroda w akcjach - bez zmiany gotówki, do sprawdzenia ręcznie.
                    import.Skip(type);
                }
            }

            seenInFiles.UnionWith(fileIds);
        }

        if (dividends > 0)
        {
            import.Result.Warnings.Add($"Revolut podaje dywidendy po potrąceniu podatku u źródła ({dividends}) - kwotę brutto i podatek do PIT-38 uzupełnij "
                                       + "z rocznego zestawienia Revolut (zaimportowano kwoty netto).");
        }

        return import.Build(Currencies.Usd, "podziały akcji, przeniesienia pozycji, nagrody - sprawdź liczbę akcji");
    }

    /// <summary>Kwota z walutą w polu: „$52.07”, „-$30.93”, „€88.94”, „USD 1,749.45”, „-USD 529.68”, „$25 001,75”.</summary>
    internal static decimal? Money(string value) => BrokerImportBuilder.Money(value);
}
