using System.Globalization;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Wspólna część importerów brokerów z jednym rachunkiem (Trading 212, Revolut, Schwab, Freetrade, Lightyear, Scalable Capital): środki
/// w walutach operacji, walory po kluczu, okres raportu i pominięte rodzaje operacji zebrane w jedno ostrzeżenie.
/// </summary>
internal sealed class BrokerImportBuilder(string source, string accountKey, string accountName, BrokerKind broker)
{
    private readonly HashSet<string> _currencies = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImportedInstrument> _instruments = new(StringComparer.OrdinalIgnoreCase);
    private readonly SortedDictionary<string, int> _skipped = new(StringComparer.Ordinal);

    /// <summary>ETF z nazwy: oznaczenie funduszu albo emitent (plik bez rodzaju waloru, np. „iShares Core MSCI World”).</summary>
    private static readonly string[] EtfWords =
        ["ETF", "UCITS", "iShares", "Vanguard", "Xtrackers", "Amundi", "SPDR", "Invesco", "VanEck", "WisdomTree", "Lyxor", "HSBC MSCI"];

    public ImportParseResult Result { get; } = new() { Source = source };

    public string SecuritiesKey => $"{accountKey}-sec";

    public string CashKey(string currency)
    {
        _currencies.Add(currency);
        return $"{accountKey}-cash-{currency}";
    }

    /// <summary>Operacja gotówkowa w walucie <paramref name="currency"/>.</summary>
    public ImportedTransaction Cash(string id, TransactionType type, DateTime date, decimal amount, string currency, string? label, string? note = null) => new()
    {
        ExternalId = id, Type = type, Date = date, CashKey = CashKey(currency), GrossAmount = Math.Round(Math.Abs(amount), 2), Currency = currency,
        SourceLabel = label, Note = note,
    };

    public void Add(ImportedTransaction transaction)
    {
        Result.Transactions.Add(transaction);
        var day = DateOnly.FromDateTime(transaction.Date);
        Result.PeriodFrom = Result.PeriodFrom is { } from && from < day ? from : day;
        Result.PeriodTo = Result.PeriodTo is { } to && to > day ? to : day;
    }

    public void Skip(string label) => _skipped[label] = _skipped.GetValueOrDefault(label) + 1;

    /// <summary>
    /// Walor po ISIN (albo tickerze z walutą, gdy pliku bez ISIN); akcje i ETF-y z USA w dolarach - symbol notowań = ticker, pozostałe rozpoznaje
    /// wyszukiwarka notowań po ISIN albo nazwie.
    /// </summary>
    public ImportedInstrument Instrument(string? isin, string? ticker, string? name, string currency)
    {
        isin = isin?.Trim().ToUpperInvariant();
        ticker = ticker?.Trim().ToUpperInvariant();
        var key = isin is { Length: 12 } ? isin : $"{ticker}:{currency}";
        if (_instruments.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var title = string.IsNullOrWhiteSpace(name) ? ticker ?? key : name.Trim();
        var etf = EtfWords.Any(w => title.Contains(w, StringComparison.OrdinalIgnoreCase));
        var us = currency == Currencies.Usd && ticker is { Length: > 0 } && (isin is null || isin.Length != 12 || isin.StartsWith("US", StringComparison.Ordinal));
        var instrument = new ImportedInstrument(key, ticker is { Length: > 0 } ? ticker : key, title, currency, etf ? InstrumentType.Etf : InstrumentType.Stock,
            isin is { Length: 12 } ? isin : null, us ? ticker : null, Country: isin is { Length: 12 } ? isin[..2] : null);
        _instruments[key] = instrument;
        return instrument;
    }

    /// <summary>Wynik z rachunkiem (najpierw waluta <paramref name="mainCurrency"/>) i ostrzeżeniem o pominiętych rodzajach operacji.</summary>
    public ImportParseResult Build(string mainCurrency, string skippedWhat = "podziały akcji, przeniesienia, zdarzenia korporacyjne")
    {
        if (_skipped.Count > 0)
        {
            Result.Warnings.Add($"Pominięte operacje ({skippedWhat} - dopisz je ręcznie): "
                                + string.Join(", ", _skipped.Select(s => $"{s.Key} ({s.Value})")) + ".");
        }

        if (Result.Transactions.Count > 0)
        {
            var ordered = _currencies.OrderBy(c => c == mainCurrency ? 0 : 1).ThenBy(c => c, StringComparer.Ordinal).ToList();
            Result.Accounts.Add(new ImportedBrokerAccount(accountKey, accountName, broker, ordered[0],
                ordered.Select(c => new ImportedCashAccount($"{accountKey}-cash-{c}", $"Środki {c}", c)).ToList(),
                [new ImportedSecuritiesAccount(SecuritiesKey, "Papiery wartościowe", $"{accountKey}-cash-{ordered[0]}")]));
        }

        Result.Instruments.AddRange(_instruments.Values);
        return Result;
    }

    /// <summary>Czas w UTC (ISO albo „2024-01-01 16:10:05.175”) jako czas polski - dzień operacji jak w innych importach.</summary>
    public static DateTime? UtcDate(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), AppClock.ResolveZone())
            : null;

    /// <summary>Kwota z walutą albo symbolem w polu: „$52.07”, „-$30.93”, „($12.00)”, „€88.94”, „USD 1,749.45”, „-USD 529.68”, „$25 001,75”.</summary>
    public static decimal? Money(string value)
    {
        var text = value.Trim();
        var negative = text.StartsWith('-') || text.StartsWith('(') && text.EndsWith(')');
        var digits = new string(text.Where(ch => char.IsDigit(ch) || ch is ',' or '.').ToArray());
        return Import.Common.CsvTools.Number(digits) is { } number ? negative ? -number : number : null;
    }

    /// <summary>
    /// Kwota albo liczba w zapisie USA (np. Schwab): przecinek jest zawsze separatorem tysięcy - „1,500” akcji to 1500, a nie 1,5 jak w zapisie
    /// polskim, który <see cref="Money"/> też przyjmuje.
    /// </summary>
    public static decimal? UsMoney(string value) => Money(value.Replace(",", string.Empty, StringComparison.Ordinal));
}
