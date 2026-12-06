using System.Globalization;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Trade Republic - „Eksport transakcji” (CSV z aplikacji): jeden wiersz na operację, z identyfikatorem transakcji,
/// ISIN-em w kolumnie <c>symbol</c>, kwotą w walucie rachunku oraz osobno prowizją i podatkiem.
/// </summary>
public sealed class TradeRepublicImporter : ITransactionImporter
{
    private const string AccountKey = "tr";
    private const string SecuritiesKey = "tr-sec";

    public string Key => "trade-republic";
    public string DisplayName => "Trade Republic";
    public string Description => "Eksport transakcji z aplikacji (Profil → Transakcje → Eksportuj, CSV). Można wczytać kilka plików - operacje rozpoznawane po identyfikatorze.";
    public BrokerKind Broker => BrokerKind.TradeRepublic;
    public IReadOnlyList<string> FileExtensions => [".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    public string RuleFieldName => "Typ operacji (np. „INTEREST_PAYMENT”, „CARD_TRANSACTION”)";

    public IReadOnlyList<ImportRule> DefaultRules =>
    [
        new() { Pattern = "INTEREST", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.InterestBySign },
        new() { Pattern = "DIVIDEND", Action = ImportRuleAction.Dividend },
        new() { Pattern = "DISTRIBUTION", Match = ImportRuleMatch.Equals, Action = ImportRuleAction.Dividend },
        new() { Pattern = "STOCKPERK|SAVEBACK|REFERRAL|BONUS|REWARD", Match = ImportRuleMatch.Equals, Action = ImportRuleAction.DepositOrWithdrawal },
        new() { Pattern = "TAX", Action = ImportRuleAction.TaxBySign },
        new() { Pattern = "FEE", Action = ImportRuleAction.FeeBySign },
        new() { Pattern = "INBOUND|INPAYMENT|OUTBOUND|PAYOUT|CARD|TRANSFER", Action = ImportRuleAction.DepositOrWithdrawal },
    ];

    public IReadOnlyList<ImportRuleInfo> FixedRules =>
    [
        new("kategoria TRADING (BUY, SELL, SAVINGS_PLAN…)", "Kupno / Sprzedaż (cena w walucie rachunku przeliczana kursem NBP)"),
        new("dywidenda z ISIN w kolumnie symbol", "spółka dywidendy z ISIN-u"),
    ];

    private static readonly string[] RequiredColumns = ["datetime", "category", "type", "amount", "currency", "transaction_id"];

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var result = new ImportParseResult { Source = "Trade Republic" };
        var instruments = new Dictionary<string, ImportedInstrument>(StringComparer.OrdinalIgnoreCase);
        var currencies = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var header = lines.Count > 0 ? CsvTools.Split(lines[0]).Select(h => h.Trim()).ToArray() : [];
            if (RequiredColumns.Any(c => !header.Contains(c, StringComparer.OrdinalIgnoreCase)))
            {
                throw new DomainException($"{file.FileName}: to nie jest eksport transakcji Trade Republic (brak kolumn {string.Join(", ", RequiredColumns)}).");
            }

            var col = header.Select((h, i) => (h, i)).ToDictionary(x => x.h, x => x.i, StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line);
                string Get(string name) => col.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;

                var id = Get("transaction_id");
                if (id.Length == 0 || !seen.Add(id))
                {
                    continue; // ta sama operacja w kilku eksportach
                }

                var date = ParseDate(Get("datetime"), Get("date"));
                var currency = Currencies.Normalize(Get("currency") is { Length: 3 } c ? c : Currencies.Eur);
                var amount = CsvTools.Number(Get("amount")) ?? 0m;
                var fee = Math.Abs(CsvTools.Number(Get("fee")) ?? 0m);
                var tax = Math.Abs(CsvTools.Number(Get("tax")) ?? 0m);
                var category = Get("category").ToUpperInvariant();
                var type = Get("type").ToUpperInvariant();
                var description = Get("description");
                if (date is null)
                {
                    result.Warnings.Add($"{file.FileName}: operacja {id} bez daty - pominięto.");
                    continue;
                }

                currencies[currency] = currencies.GetValueOrDefault(currency) + 1;
                UpdatePeriod(result, DateOnly.FromDateTime(date.Value));
                var cashKey = CashKey(currency);

                ImportedTransaction Cash(TransactionType txType, decimal gross, string? note = null) => new()
                {
                    ExternalId = $"tr:{id}",
                    Type = txType,
                    Date = date.Value,
                    CashKey = cashKey,
                    GrossAmount = Math.Round(Math.Abs(gross), 2),
                    Tax = tax,
                    Fee = fee, // np. opłata za wypłatę z bankomatu - kwota jak w wierszach TRADING jest bez opłaty
                    Currency = currency,
                    Note = note ?? (description.Length > 0 ? description : null),
                    SourceLabel = type,
                };

                if (category == "TRADING")
                {
                    var shares = CsvTools.Number(Get("shares")) ?? 0m;
                    var price = CsvTools.Number(Get("price")) ?? 0m;
                    var isin = Get("symbol");
                    if (shares == 0 || isin.Length == 0)
                    {
                        result.Warnings.Add($"{date:yyyy-MM-dd} {type} {Get("name")}: brak liczby papierów lub ISIN - pominięto.");
                        continue;
                    }

                    var sell = type.Contains("SELL", StringComparison.Ordinal) || shares < 0 || amount > 0;
                    var instrument = Instrument(instruments, isin, Get("name"), Get("asset_class"), currency);
                    result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = $"tr:{id}",
                        Type = sell ? TransactionType.Sell : TransactionType.Buy,
                        Date = date.Value,
                        CashKey = cashKey,
                        SecuritiesKey = SecuritiesKey,
                        InstrumentKey = instrument.Key,
                        Quantity = Math.Abs(shares),
                        Price = price,
                        // Cena w walucie rachunku - import przeliczy ją na walutę instrumentu kursem NBP.
                        PriceCurrency = currency,
                        GrossAmount = Math.Round(Math.Abs(amount), 2),
                        Fee = fee,
                        Tax = tax,
                        Currency = currency,
                        Note = type is "BUY" or "SELL" ? null : type,
                    });
                    continue;
                }

                if (amount == 0)
                {
                    // Bez kwoty, ale z papierami (przeniesienie od innego brokera, split, wydzielenie) - zmienia stan, którego import nie odtworzy.
                    var moved = CsvTools.Number(Get("shares")) ?? 0m;
                    if (moved != 0 || Get("symbol").Length > 0)
                    {
                        result.Warnings.Add($"{date:yyyy-MM-dd} {type} {Get("name")} ({Get("symbol")}): {moved:0.######} szt. bez kwoty - operacja na papierach " +
                                            "spoza handlu nie jest importowana, dodaj ją ręcznie (przyjęcie/wydanie papierów albo split).");
                    }

                    continue;
                }

                // Rodzaj operacji ustalą reguły importu (po typie) - tu kwota ze znakiem, opis i spółka (przy dywidendzie).
                var symbol = Get("symbol");
                var name = Get("name");
                var note = type.StartsWith("INTEREST", StringComparison.Ordinal) ? "Odsetki od wolnych środków"
                    : type is "STOCKPERK" or "SAVEBACK" or "REFERRAL" or "BONUS" or "REWARD" ? $"Bonus Trade Republic ({TitleCase(type)}{(name.Length > 0 ? $": {name}" : "")})"
                    : null;
                result.Transactions.Add(Cash(amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal, amount, note) with
                {
                    RuleDriven = true,
                    RuleInstrument = symbol.Length == 12 ? Instrument(instruments, symbol, name, Get("asset_class"), currency, register: false) : null,
                });
            }
        }

        // Waluta bazowa = waluta większości operacji (rachunek w PLN dla klientów z Polski, EUR w strefie euro).
        var ordered = currencies.Count == 0 ? [Currencies.Eur] : currencies.OrderByDescending(c => c.Value).ThenBy(c => c.Key).Select(c => c.Key).ToList();
        result.Accounts.Add(new ImportedBrokerAccount(AccountKey, "Trade Republic", BrokerKind.TradeRepublic, ordered[0],
            ordered.Select(c => new ImportedCashAccount(CashKey(c), $"Trade Republic {c}", c)).ToList(),
            [new ImportedSecuritiesAccount(SecuritiesKey, "Papiery wartościowe", CashKey(ordered[0]))]));
        result.Instruments.AddRange(instruments.Values);
        return result;
    }

    private static string CashKey(string currency) => $"tr-cash-{currency}";

    private static ImportedInstrument Instrument(Dictionary<string, ImportedInstrument> instruments, string isin, string name, string assetClass, string currency,
        bool register = true)
    {
        if (instruments.TryGetValue(isin, out var existing))
        {
            return existing;
        }

        var type = assetClass.ToUpperInvariant() switch
        {
            "ETF" or "FUND" => InstrumentType.Etf,
            "BOND" => InstrumentType.Bond,
            "CRYPTO" => InstrumentType.Crypto,
            _ => InstrumentType.Stock,
        };
        var symbol = new string(name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Where(char.IsLetterOrDigit).ToArray() ?? []).ToUpperInvariant();
        // Trade Republic wykonuje zlecenia na LS Exchange (rozrachunek T+2 w kalendarzu TARGET) - giełda potrzebna do daty podatkowej.
        var instrument = new ImportedInstrument(isin, symbol.Length > 0 ? symbol[..Math.Min(symbol.Length, 12)] : isin, name.Length > 0 ? name : isin,
            currency, type, isin.Length == 12 ? isin : null, Exchange: type is InstrumentType.Stock or InstrumentType.Etf ? "LSX" : null,
            Country: isin.Length == 12 ? isin[..2] : null);
        if (register)
        {
            instruments[isin] = instrument;
        }

        return instrument;
    }

    /// <summary>Czas operacji w UTC (ISO 8601) → czas lokalny; awaryjnie sama data.</summary>
    private static DateTime? ParseDate(string dateTime, string date)
    {
        if (DateTimeOffset.TryParse(dateTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return TimeZoneInfo.ConvertTimeFromUtc(dto.UtcDateTime, AppClock.ResolveZone());
        }

        return DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d.AddHours(12) : null;
    }

    private static string TitleCase(string type) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(type.ToLowerInvariant().Replace('_', ' '));

    private static void UpdatePeriod(ImportParseResult result, DateOnly day)
    {
        result.PeriodFrom = result.PeriodFrom is { } from && from < day ? from : day;
        result.PeriodTo = result.PeriodTo is { } to && to > day ? to : day;
    }
}
