using System.Globalization;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>Kupno albo sprzedaż z pliku samych transakcji (bez historii finansowej): wartość przed prowizją, w walucie rozliczenia.</summary>
internal sealed record TradeLine(
    string Id,
    DateTime Date,
    string Name,
    string? Exchange,
    bool Buy,
    decimal Quantity,
    decimal Price,
    string PriceCurrency,
    decimal Gross,
    decimal Fee,
    string Currency,
    decimal FxRate = 1m,
    string? Note = null);

/// <summary>
/// Wspólna część importerów plików z samymi transakcjami (PKO supermakler, BM Pekao, mBank mInwestor): jeden rachunek bez numeru, środki w walutach
/// rozliczeń, walory po nazwie z pliku - skrót GPW zamieniany na ticker (<see cref="GpwShortNames"/>), a pozostałe do rozpoznania online po nazwie.
/// Plik nie ma wpłat, dywidend ani podatków - ostrzeżenie mówi, że trzeba je dopisać, bo inaczej saldo gotówki wyjdzie ujemne.
/// </summary>
internal static class TradeListImport
{
    /// <summary>Kody giełd w plikach polskich biur - notowania na GPW (także NewConnect).</summary>
    private static readonly HashSet<string> WarsawExchanges = new(StringComparer.OrdinalIgnoreCase) { "GPW", "POL-GPW", "WSE", "NC", "NEWCONNECT", "GPW A", "GPW B" };

    public static ImportParseResult Build(string source, string accountKey, string accountName, BrokerKind broker, IReadOnlyList<TradeLine> trades,
        IEnumerable<string> warnings)
    {
        var result = new ImportParseResult { Source = source };
        result.Warnings.AddRange(warnings);
        var instruments = new Dictionary<string, ImportedInstrument>(StringComparer.OrdinalIgnoreCase);
        var currencies = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var trade in trades)
        {
            var instrument = Instrument(instruments, trade.Name, trade.Exchange, trade.PriceCurrency);
            currencies.Add(trade.Currency);
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = trade.Id,
                Type = trade.Buy ? TransactionType.Buy : TransactionType.Sell,
                Date = trade.Date,
                CashKey = $"{accountKey}-cash-{trade.Currency}",
                SecuritiesKey = $"{accountKey}-sec",
                InstrumentKey = instrument.Key,
                Quantity = trade.Quantity,
                Price = trade.Price,
                PriceCurrency = trade.PriceCurrency,
                FxRate = trade.FxRate,
                GrossAmount = Math.Round(trade.Gross, 2),
                Fee = Math.Abs(trade.Fee),
                Currency = trade.Currency,
                Note = trade.Note,
            });
            var day = DateOnly.FromDateTime(trade.Date);
            result.PeriodFrom = result.PeriodFrom is { } from && from < day ? from : day;
            result.PeriodTo = result.PeriodTo is { } to && to > day ? to : day;
        }

        if (trades.Count == 0)
        {
            return result;
        }

        var ordered = currencies.OrderBy(c => c == Currencies.Pln ? 0 : 1).ToList();
        result.Accounts.Add(new ImportedBrokerAccount(accountKey, accountName, broker, ordered[0],
            ordered.Select(c => new ImportedCashAccount($"{accountKey}-cash-{c}", $"Środki {c}", c)).ToList(),
            [new ImportedSecuritiesAccount($"{accountKey}-sec", "Papiery wartościowe", $"{accountKey}-cash-{ordered[0]}")]));
        result.Instruments.AddRange(instruments.Values);
        result.Warnings.Add("Plik ma tylko kupna i sprzedaże - wpłaty, wypłaty, dywidendy i podatki dopisz ręcznie albo z wyciągu, inaczej saldo gotówki wyjdzie ujemne.");
        return result;
    }

    /// <summary>
    /// Walor z nazwy w pliku: na GPW skrót spółki (np. „PKNORLEN”, „SIMFABRIC-NC” z NewConnect) - ticker z mapy skrótów z przyrostkiem .WA;
    /// inne giełdy i nieznane skróty - sama nazwa, rozpoznawana przy zapisie w wyszukiwarce notowań.
    /// </summary>
    private static ImportedInstrument Instrument(Dictionary<string, ImportedInstrument> known, string rawName, string? exchange, string currency)
    {
        var name = rawName.Trim();
        if (known.TryGetValue(name, out var existing))
        {
            return existing;
        }

        var warsaw = exchange is not null ? WarsawExchanges.Contains(exchange.Trim()) : Currencies.IsPln(currency);
        var baseName = name.EndsWith("-NC", StringComparison.OrdinalIgnoreCase) ? name[..^3] : name;
        var ticker = warsaw ? GpwShortNames.Ticker(baseName) : null;
        var type = name.Contains("ETF", StringComparison.OrdinalIgnoreCase) || name.Contains("UCITS", StringComparison.OrdinalIgnoreCase)
            ? InstrumentType.Etf
            : InstrumentType.Stock;
        var symbol = (ticker ?? baseName).ToUpper(CultureInfo.InvariantCulture);
        var instrument = new ImportedInstrument(name, symbol.Length <= 16 ? symbol : symbol[..16], baseName, warsaw ? Currencies.Pln : currency, type,
            QuoteSymbol: ticker is null ? null : ticker + ".WA", Exchange: warsaw ? "WSE" : exchange?.Trim(), Country: warsaw ? "PL" : null);
        known[name] = instrument;
        return instrument;
    }

    /// <summary>Kolumny nagłówka po nazwie (bez względu na wielkość liter) - brak którejś z wymaganych to inny plik.</summary>
    public static Dictionary<string, int> Columns(string[] header, string[] required, string fileName, string format)
    {
        var columns = header.Select((h, i) => (Name: h.Trim().TrimStart('﻿'), i)).Where(x => x.Name.Length > 0)
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().i, StringComparer.OrdinalIgnoreCase);
        var missing = required.Where(r => !columns.ContainsKey(r)).ToList();
        return missing.Count == 0
            ? columns
            : throw new DomainException($"{fileName}: to nie jest {format} (brak kolumn {string.Join(", ", missing)}).");
    }

    /// <summary>Data i czas w zapisach polskich biur: „2021-10-06 16:26:34”, „28.05.2026 21:43:15”, „08-07-2021 09:37”.</summary>
    public static DateTime? Date(string value) =>
        DateTime.TryParseExact(value.Trim(), ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy HH:mm", "dd.MM.yyyy",
                "dd-MM-yyyy HH:mm:ss", "dd-MM-yyyy HH:mm", "dd-MM-yyyy HH-mm-ss", "dd-MM-yyyy"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : null;
}
