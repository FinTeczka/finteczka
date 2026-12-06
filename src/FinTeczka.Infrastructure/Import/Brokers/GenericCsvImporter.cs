using System.Globalization;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Uniwersalny CSV FinTeczka (separator ; lub ,, przecinek lub kropka dziesiętna):
/// <c>Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id</c>.
/// Typ: Wpłata, Wypłata, Kupno, Sprzedaż, Dywidenda, Odsetki, Opłata, Podatek, Zwrot podatku.
/// Symbol w notacji Yahoo (np. PKN.WA, AAPL, VWCE.DE) - wtedy kurs i logo pobiorą się automatycznie.
/// </summary>
public sealed class GenericCsvImporter : ITransactionImporter
{
    public const string Header = "Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id";

    public string Key => "csv";
    public string DisplayName => "Uniwersalny CSV (FinTeczka)";
    public string Description => $"Własny plik CSV z kolumnami: {Header}";
    public BrokerKind Broker => BrokerKind.Other;
    public IReadOnlyList<string> FileExtensions => [".csv", ".txt"];
    public bool IsMock => false;

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        // UTF-8 albo Windows-1250 (polski Excel: „CSV rozdzielany średnikami”).
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        return Parse(CsvTools.Decode(buffer.ToArray()), fileName);
    }

    public ImportParseResult Parse(string text, string fileName)
    {
        // Kolumna Id to zwykle numeracja wierszy pliku (1, 2, 3…) - unikalna tylko w obrębie konta.
        var result = new ImportParseResult { Source = "CSV", ExternalIdsScopedToAccount = true };
        var currencies = new HashSet<string>();
        var instruments = new Dictionary<string, ImportedInstrument>(StringComparer.OrdinalIgnoreCase);
        var ids = new RowIds();
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimStart('\uFEFF')).ToList();
        // Separator z pierwszego wiersza (nagłówka) - w danych przecinek bywa separatorem dziesiętnym albo tysięcy.
        var first = lines.FirstOrDefault(l => !l.TrimStart().StartsWith('#')) ?? string.Empty;
        var separator = first.Count(c => c == ';') >= first.Count(c => c == ',') ? ';' : ',';
        int? columns = null;
        var lineNo = 0;
        foreach (var line in lines)
        {
            lineNo++;
            var f = CsvTools.Split(line, separator).Select(x => x.Trim()).ToArray();
            if (f[0].StartsWith("Data", StringComparison.OrdinalIgnoreCase))
            {
                columns = f.Length;
                continue;
            }

            if (f.Length < 6 || f[0].StartsWith('#'))
            {
                continue;
            }

            try
            {
                if (f.Length > columns)
                {
                    throw new FormatException($"{f.Length} kolumn zamiast {columns} - sprawdź cudzysłowy wokół pól z separatorem „{separator}”");
                }

                var date = ParseDate(f[0]);
                var type = ParseType(f[1]);
                var symbol = f.Length > 2 && f[2].Length > 0 ? f[2].ToUpperInvariant() : null;
                var qty = Num(At(f, 3));
                var price = Num(At(f, 4));
                var currency = Currencies.Normalize(At(f, 5));
                if (currency.Length != 3 || !currency.All(char.IsAsciiLetter))
                {
                    throw new FormatException($"nieprawidłowa waluta „{At(f, 5)}”");
                }

                var amount = Num(At(f, 6));
                var fee = Math.Abs(Num(At(f, 7)));
                var tax = Math.Abs(Num(At(f, 8)));
                currencies.Add(currency);

                if (symbol is not null && !instruments.ContainsKey(symbol))
                {
                    var dot = symbol.LastIndexOf('.');
                    instruments[symbol] = new ImportedInstrument(symbol, dot > 0 && symbol.Length - dot <= 3 ? symbol[..dot] : symbol, symbol, currency,
                        InstrumentType.Stock, null, symbol, symbol.EndsWith(".WA", StringComparison.Ordinal) ? "WSE" : null,
                        symbol.EndsWith(".WA", StringComparison.Ordinal) ? "PL" : null);
                }

                var gross = type is TransactionType.Buy or TransactionType.Sell && amount == 0 ? Math.Round(qty * price, 2) : Math.Abs(amount);
                result.Transactions.Add(new ImportedTransaction
                {
                    // Bez kolumny Id - stabilny skrót wiersza, żeby ponowny import pliku nie dublował operacji.
                    ExternalId = At(f, 10) is { Length: > 0 } id
                        ? "csv:" + id
                        : ids.Next("csv:" + CsvTools.Hash(date, type, symbol, qty, price, currency, amount, fee, tax)),
                    Type = type,
                    Date = date,
                    CashKey = "csv-cash-" + currency,
                    SecuritiesKey = type.RequiresSecuritiesAccount() ? "csv-sec" : null,
                    InstrumentKey = symbol,
                    Quantity = Math.Abs(qty),
                    Price = price,
                    PriceCurrency = currency,
                    GrossAmount = gross,
                    Fee = fee,
                    Tax = tax,
                    Currency = currency,
                    Note = At(f, 9) is { Length: > 0 } note ? note : null,
                });
            }
            catch (Exception ex) when (ex is FormatException or DomainException)
            {
                result.Warnings.Add($"Wiersz {lineNo}: {ex.Message}");
            }
        }

        var cash = currencies.Order().Select(c => new ImportedCashAccount("csv-cash-" + c, "Środki " + c, c)).ToList();
        if (cash.Count == 0)
        {
            cash.Add(new ImportedCashAccount("csv-cash-PLN", "Środki PLN", "PLN"));
        }

        var baseCurrency = cash.Any(c => c.Currency == "PLN") ? "PLN" : cash[0].Currency;
        result.Accounts.Add(new ImportedBrokerAccount("csv-account", Path.GetFileNameWithoutExtension(fileName), BrokerKind.Other, baseCurrency, cash,
            [new ImportedSecuritiesAccount("csv-sec", "Papiery wartościowe", cash[0].Key)]));
        result.Instruments.AddRange(instruments.Values);
        return result;
    }

    private static string At(string[] f, int i) => i < f.Length ? f[i] : string.Empty;

    /// <summary>Liczba w zapisie polskim lub angielskim (separator dziesiętny - ostatni z przecinka i kropki).</summary>
    private static decimal Num(string s) => string.IsNullOrWhiteSpace(s)
        ? 0
        : CsvTools.Number(s) ?? throw new FormatException($"nieprawidłowa liczba „{s}”");

    private static DateTime ParseDate(string s)
    {
        string[] formats = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "dd.MM.yyyy", "dd.MM.yyyy HH:mm", "dd-MM-yyyy", "yyyy/MM/dd"];
        return DateTime.TryParseExact(s, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new FormatException($"nieprawidłowa data „{s}”");
    }

    private static TransactionType ParseType(string s) => s.Trim().ToLowerInvariant() switch
    {
        "wpłata" or "wplata" or "deposit" => TransactionType.Deposit,
        "wypłata" or "wyplata" or "withdrawal" => TransactionType.Withdrawal,
        "kupno" or "zakup" or "buy" => TransactionType.Buy,
        "sprzedaż" or "sprzedaz" or "sell" => TransactionType.Sell,
        "dywidenda" or "dividend" => TransactionType.Dividend,
        "odsetki" or "interest" => TransactionType.Interest,
        "opłata" or "oplata" or "prowizja" or "fee" => TransactionType.Fee,
        "podatek" or "tax" => TransactionType.Tax,
        "zwrot podatku" or "tax refund" => TransactionType.TaxRefund,
        _ => throw new FormatException($"nieznany typ operacji „{s}”"),
    };
}
