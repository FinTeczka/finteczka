using System.Text.RegularExpressions;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Trading 212 - historia z aplikacji w CSV (przecinek, nagłówki po angielsku, czas w UTC). Kolumny zmieniają się między wersjami pliku i są tylko
/// te z danymi, więc czytane po nazwie: dawniej waluta w nazwie kolumny („Total (GBP)”), dziś w osobnej („Currency (Total)”), od 2026 r.
/// „Time (UTC)”. <c>Total</c> to gotówka w walucie konta z opłatami; <c>Exchange rate</c> - jednostki waluty waloru za 1 jednostkę waluty
/// konta; dywidenda - kwota netto, podatek u źródła osobno (zwykle w walucie waloru). Układ z otwartego kodu (cgt-calc, Export-To-Ghostfolio).
/// </summary>
public sealed partial class Trading212Importer : ITransactionImporter
{
    private const string AccountKey = "t212";

    /// <summary>Opłaty i podatki od transakcji - każda z własną walutą, już wliczone w <c>Total</c>.</summary>
    private static readonly string[] FeeColumns =
        ["Transaction fee", "Finra fee", "Stamp duty reserve tax", "Stamp duty", "French transaction tax", "Currency conversion fee", "Charge amount"];

    public string Key => "trading212";
    public string DisplayName => "Trading 212";
    public string Description => "Historia z aplikacji Trading 212 (Historia → Eksportuj → CSV, najwyżej rok w pliku - można wczytać kilka; operacje po identyfikatorze).";
    public BrokerKind Broker => BrokerKind.Trading212;
    public IReadOnlyList<string> FileExtensions => [".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;
    public bool IsUnverified => true;

    public IReadOnlyList<ImportRuleInfo> FixedRules =>
    [
        new("Market / Limit / Stop buy i sell", "Kupno / Sprzedaż (opłaty z kolumn opłat, kurs waluty z pliku)"),
        new("Dividend (…)", "Dywidenda: brutto = netto z „Total” + podatek u źródła przeliczony na walutę konta"),
        new("Deposit, Withdrawal, Interest on cash, Lending interest, Currency conversion, karta", "Wpłata, wypłata, odsetki, wymiana walut"),
    ];

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public static ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var import = new BrokerImportBuilder("Trading 212", AccountKey, "Trading 212", BrokerKind.Trading212);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accountCurrencies = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var (columns, implied) = Header(lines.Count > 0 ? CsvTools.Split(lines[0]) : []);
            if (!columns.ContainsKey("Action") || !columns.ContainsKey("Time") || !columns.ContainsKey("Total") || !columns.ContainsKey("ID"))
            {
                throw new DomainException($"{file.FileName}: to nie jest historia z Trading 212 (brak kolumn Action, Time, Total, ID).");
            }

            var ids = new RowIds();
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line);
                string Get(string name) => columns.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                decimal? Number(string name) => CsvTools.Number(Get(name));
                string? CurrencyOf(string name) =>
                    Get($"Currency ({name})") is { Length: 3 } c ? Currencies.Normalize(c) : implied.TryGetValue(name, out var fromHeader) ? fromHeader : null;

                var action = Get("Action");
                if (action.Length == 0 || BrokerImportBuilder.UtcDate(Get("Time")) is not { } date)
                {
                    continue;
                }

                var id = ids.Next($"t212:{(Get("ID") is { Length: > 0 } given ? given : CsvTools.Hash(Get("Time"), action, Get("Total")))}");
                if (!seen.Add(id))
                {
                    continue; // nakładające się eksporty
                }

                var accountCurrency = CurrencyOf("Total") ?? Currencies.Eur;
                accountCurrencies[accountCurrency] = accountCurrencies.GetValueOrDefault(accountCurrency) + 1;
                var total = Math.Abs(Number("Total") ?? 0m);
                var kind = action.ToLowerInvariant();
                ImportedTransaction Cash(TransactionType type, decimal amount) =>
                    import.Cash(id, type, date, amount, accountCurrency, action, Get("Notes") is { Length: > 0 } n ? n : null);

                if (kind.EndsWith(" buy", StringComparison.Ordinal) || kind.EndsWith(" sell", StringComparison.Ordinal))
                {
                    var buy = kind.EndsWith(" buy", StringComparison.Ordinal);
                    var quantity = Math.Abs(Number("No. of shares") ?? 0m);
                    var price = Number("Price / share") ?? 0m;
                    var priceCurrency = CurrencyOf("Price / share") ?? accountCurrency;
                    var rate = Number("Exchange rate") is > 0 and var r ? r : 1m;
                    if (quantity <= 0)
                    {
                        import.Result.Warnings.Add($"{file.FileName}: {action} {Get("Ticker")} {date:dd.MM.yyyy} bez liczby akcji - pominięto.");
                        continue;
                    }

                    // Opłaty w walucie konta albo waloru (Finra, opłata za przewalutowanie) - na walutę konta kursem z wiersza.
                    var fees = FeeColumns.Sum(c => Number(c) is { } fee && fee != 0
                        ? CurrencyOf(c) is { } feeCurrency && feeCurrency != accountCurrency && feeCurrency == priceCurrency ? Math.Abs(fee) / rate : Math.Abs(fee)
                        : 0m);
                    var gross = total > 0 ? (buy ? total - fees : total + fees) : quantity * price / rate;
                    import.Add(Cash(buy ? TransactionType.Buy : TransactionType.Sell, gross) with
                    {
                        SecuritiesKey = import.SecuritiesKey, InstrumentKey = import.Instrument(Get("ISIN"), Get("Ticker"), Get("Name"), priceCurrency).Key,
                        Quantity = quantity, Price = price, PriceCurrency = priceCurrency, FxRate = Math.Round(1m / rate, 10), Fee = Math.Round(fees, 2), Note = null,
                    });
                }
                else if (kind.StartsWith("dividend", StringComparison.Ordinal) && kind != "dividend adjustment")
                {
                    // Netto w walucie konta; podatek u źródła zwykle w walucie waloru - kurs z kwoty netto (liczba × netto na akcję w walucie waloru).
                    var tax = Math.Abs(Number("Withholding tax") ?? 0m);
                    var perShareNet = (Number("No. of shares") ?? 0m) * (Number("Price / share") ?? 0m);
                    var taxInAccount = CurrencyOf("Withholding tax") is { } taxCurrency && taxCurrency != accountCurrency && perShareNet > 0 && total > 0
                        ? tax * total / perShareNet
                        : tax;
                    import.Add(Cash(TransactionType.Dividend, total + taxInAccount) with
                    {
                        SecuritiesKey = import.SecuritiesKey,
                        InstrumentKey = import.Instrument(Get("ISIN"), Get("Ticker"), Get("Name"), CurrencyOf("Price / share") ?? accountCurrency).Key,
                        Tax = Math.Round(taxInAccount, 2),
                    });
                }
                else if (kind is "deposit" or "card credit" or "card refund" or "spending cashback")
                {
                    import.Add(Cash(TransactionType.Deposit, total));
                }
                else if (kind is "withdrawal" or "card debit" or "new card cost" or "spending")
                {
                    import.Add(Cash(TransactionType.Withdrawal, total));
                }
                else if (kind is "interest on cash" or "lending interest")
                {
                    import.Add(Cash(TransactionType.Interest, total));
                }
                else if (kind == "result adjustment")
                {
                    import.Add(Cash((Number("Total") ?? 0m) < 0 ? TransactionType.Withdrawal : TransactionType.Deposit, total));
                }
                else if (kind == "currency conversion" && CurrencyOf("Currency conversion from amount") is { } from
                         && CurrencyOf("Currency conversion to amount") is { } to && from != to)
                {
                    import.Add(new ImportedTransaction
                    {
                        ExternalId = id, Type = TransactionType.CurrencyExchange, Date = date, CashKey = import.CashKey(from), CounterCashKey = import.CashKey(to),
                        GrossAmount = Math.Abs(Number("Currency conversion from amount") ?? 0m), CounterAmount = Math.Abs(Number("Currency conversion to amount") ?? 0m),
                        Currency = from, CounterCurrency = to, Fee = Math.Abs(Number("Currency conversion fee") ?? 0m), SourceLabel = action,
                    });
                }
                else
                {
                    import.Skip(action);
                }
            }
        }

        // Rachunek w walucie konta Trading 212 (najczęstszej w kolumnie Total), pozostałe waluty - z wymian.
        return import.Build(accountCurrencies.OrderByDescending(c => c.Value).Select(c => c.Key).FirstOrDefault() ?? Currencies.Eur,
            "podziały akcji, przeniesienia, wydzielenia i inne zdarzenia");
    }

    /// <summary>Kolumny po nazwie bez przyrostka waluty („Total (GBP)” → „Total” z walutą GBP; „Time (UTC)” → „Time”).</summary>
    private static (Dictionary<string, int> Columns, Dictionary<string, string> Implied) Header(string[] header)
    {
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var implied = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < header.Length; i++)
        {
            var name = header[i].Trim().TrimStart('﻿');
            if (CodeSuffix().Match(name) is { Success: true } m)
            {
                name = m.Groups["name"].Value.Trim();
                if (m.Groups["code"].Value != "UTC")
                {
                    implied[name] = Currencies.Normalize(m.Groups["code"].Value);
                }
            }

            columns.TryAdd(name, i);
        }

        return (columns, implied);
    }

    [GeneratedRegex(@"^(?<name>.+) \((?<code>[A-Z]{3})\)$")]
    private static partial Regex CodeSuffix();
}
