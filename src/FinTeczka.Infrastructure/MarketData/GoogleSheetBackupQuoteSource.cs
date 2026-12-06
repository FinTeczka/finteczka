using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Infrastructure.Import.Common;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.MarketData;

/// <summary>
/// Zapasowe źródło cen: arkusz Google z formułami GOOGLEFINANCE, opublikowany jako CSV (Plik → Udostępnij → Opublikuj
/// w internecie). Google nie udostępnia przez API historii z GOOGLEFINANCE, ale bieżące wartości z opublikowanego arkusza tak.
/// Arkusz ma kolumny: Symbol (symbol notowań w FinTeczka), Cena, Waluta, Zamknięcie poprz., Symbole Google.
/// </summary>
public sealed class GoogleSheetBackupQuoteSource(HttpClient http, ILogger<GoogleSheetBackupQuoteSource> logger) : IBackupQuoteSource
{
    public const string HttpClientName = "google-sheet";

    public string Name => "Arkusz Google";

    private static readonly string[] Header = ["Symbol", "Cena", "Waluta", "Zamknięcie poprz.", "Symbole Google"];

    public string BuildTemplate(IReadOnlyCollection<Instrument> instruments, char argumentSeparator)
    {
        var sb = new StringBuilder(string.Join('\t', Header)).Append('\n');
        foreach (var instrument in instruments.Where(i => !string.IsNullOrWhiteSpace(i.QuoteSymbol)).OrderBy(i => i.QuoteSymbol, StringComparer.Ordinal))
        {
            var candidates = GoogleFinanceSymbols.For(instrument);
            sb.Append(instrument.QuoteSymbol).Append('\t');
            if (instrument.BackupQuoteFormula is { Length: > 0 } custom)
            {
                // Pojedyncze wywołanie ceny walora - waluta z Google (Londyn podaje pensy GBX, przeliczane przy odczycie na funty);
                // formuła złożona (np. z przeliczeniem kursem) zwraca cenę w walucie instrumentu - waluta jako stała.
                var formula = GoogleSheetFormulas.Localize(custom, argumentSeparator);
                sb.Append(formula).Append('\t')
                  .Append(GoogleSheetFormulas.Currency(formula, argumentSeparator) ?? Currencies.Normalize(instrument.Currency)).Append('\t')
                  .Append(GoogleSheetFormulas.PreviousClose(formula, argumentSeparator)).Append('\t')
                  .Append("formuła z FinTeczki\n");
                continue;
            }

            if (candidates.Count == 0)
            {
                sb.Append("\t\t\tbrak odpowiednika w Google Finance\n");
                continue;
            }

            sb.Append(Formula(candidates, null, argumentSeparator)).Append('\t')
              .Append(Formula(candidates, "currency", argumentSeparator)).Append('\t')
              .Append(Formula(candidates, "closeyest", argumentSeparator)).Append('\t')
              .Append(string.Join(", ", candidates)).Append('\n');
        }

        return sb.ToString();
    }

    public string? AutomaticMapping(Instrument instrument) =>
        GoogleFinanceSymbols.For(instrument) is { Count: > 0 } candidates ? string.Join(", ", candidates) : null;

    /// <summary>=IFERROR(GOOGLEFINANCE("ETR:V80A"); IFERROR(GOOGLEFINANCE("AMS:V80A"); "")) - kolejne giełdy, gdy pierwszej nie ma.</summary>
    private static string Formula(IReadOnlyList<string> candidates, string? attribute, char separator)
    {
        var expression = "\"\"";
        foreach (var symbol in candidates.Reverse())
        {
            var call = attribute is null ? $"GOOGLEFINANCE(\"{symbol}\")" : $"GOOGLEFINANCE(\"{symbol}\"{separator}\"{attribute}\")";
            expression = $"IFERROR({call}{separator}{expression})";
        }

        return "=" + expression;
    }

    public async Task<BackupQuoteReadout> ReadAsync(string url, IReadOnlyCollection<Instrument> instruments, CancellationToken ct = default)
    {
        string text;
        try
        {
            text = CsvTools.Decode(await http.GetByteArrayAsync(url, ct));
        }
        catch (HttpRequestException ex)
        {
            throw new DomainException(ex.StatusCode is { } status
                ? $"Nie udało się pobrać arkusza ({(int)status}). Sprawdź, czy jest opublikowany jako CSV."
                : "Nie udało się połączyć z adresem arkusza - sprawdź link i połączenie z internetem.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // Przekroczony czas HttpClienta - nie może przerwać odświeżania (ceny z Yahoo są już pobrane).
            throw new DomainException("Arkusz nie odpowiedział w wyznaczonym czasie - spróbuj ponownie później.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            throw new DomainException("Nieprawidłowy link do arkusza.");
        }

        if (text.TrimStart().StartsWith('<'))
        {
            throw new DomainException("Link prowadzi do strony, a nie do pliku CSV - opublikuj arkusz w formacie CSV.");
        }

        var rows = CsvTools.Lines(text).Select(l => CsvTools.Split(l)).ToList();
        var header = rows.FindIndex(r => r.Length >= 2 && r[0].Trim().Equals("Symbol", StringComparison.OrdinalIgnoreCase));
        if (header < 0)
        {
            throw new DomainException("W arkuszu brak nagłówka „Symbol” - wklej listę wygenerowaną w Ustawieniach.");
        }

        var cells = rows.Skip(header + 1).Where(r => r.Length >= 2 && r[0].Trim().Length > 0)
            .GroupBy(r => r[0].Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var quotes = new List<QuoteResult>();
        var problems = new List<string>();
        foreach (var instrument in instruments.Where(i => !string.IsNullOrWhiteSpace(i.QuoteSymbol)))
        {
            var symbol = instrument.QuoteSymbol!;
            if (!cells.TryGetValue(symbol, out var row))
            {
                problems.Add($"{symbol}: brak w arkuszu (wygeneruj listę ponownie)");
                continue;
            }

            var price = CsvTools.Number(At(row, 1));
            if (price is not > 0)
            {
                problems.Add($"{symbol}: brak ceny ({(At(row, 1) is { Length: > 0 } raw ? raw : "puste")})");
                continue;
            }

            var previous = CsvTools.Number(At(row, 3));
            var rawCurrency = At(row, 2);
            // Londyn podaje ceny w pensach (GBX / GBp) - w FinTeczka, jak u Yahoo, w funtach.
            var (currency, divisor) = rawCurrency.Length == 0 ? (string.Empty, 1m) : Currencies.ToMajor(rawCurrency);
            (price, previous) = (price / divisor, previous / divisor);

            var expected = Currencies.Normalize(instrument.Currency);
            if (currency.Length == 3 && instrument.Type != InstrumentType.Index && Currencies.Normalize(currency) != expected)
            {
                problems.Add($"{symbol}: waluta w arkuszu {currency}, a instrumentu {expected} - pominięto");
                continue;
            }

            // Cena w innej skali (np. pensy opisane jako funty) albo inny walor - jak przy imporcie historii z CSV.
            if ((instrument.PreviousClose ?? instrument.LastPrice) is > 0 and var reference && Math.Abs(price.Value / reference - 1) > 0.5m)
            {
                problems.Add($"{symbol}: cena w arkuszu {price.Value.ToString("0.####", CultureInfo.InvariantCulture)} odbiega o ponad 50% od ostatniego kursu " +
                             $"{reference.ToString("0.####", CultureInfo.InvariantCulture)} - pominięto");
                continue;
            }

            quotes.Add(new QuoteResult(symbol, decimal.Round(price.Value, 6), previous is > 0 ? decimal.Round(previous.Value, 6) : null,
                null, null, null, expected, null, null, null, null));
        }

        logger.LogInformation("Arkusz Google: {Found} cen, {Problems} braków", quotes.Count, problems.Count);
        return new BackupQuoteReadout(quotes, problems);
    }

    private static string At(string[] row, int index) => index < row.Length ? row[index].Trim() : string.Empty;
}

/// <summary>Formuły wpisane przez użytkownika: dopasowanie do ustawień regionalnych arkusza i wariant „zamknięcie poprzedniej sesji”.</summary>
internal static partial class GoogleSheetFormulas
{
    [GeneratedRegex(@"(?<=\d),(?=\d)")]
    private static partial Regex DecimalComma();

    [GeneratedRegex(@"(?<=\d)\.(?=\d)")]
    private static partial Regex DecimalPoint();

    /// <summary>Wywołanie ceny walora (nie kursu waluty): GOOGLEFINANCE("X") lub GOOGLEFINANCE("X"; "price").</summary>
    [GeneratedRegex("""GOOGLEFINANCE\(\s*"(?!CURRENCY:)([^"]+)"\s*(?:[;,]\s*"price"\s*)?\)""", RegexOptions.IgnoreCase)]
    private static partial Regex PriceCall();

    /// <summary>
    /// Arkusz po polsku: argumenty rozdziela „;”, ułamki „,”; po angielsku: „,” i „.”. Formułę zapisaną w jednym stylu
    /// przepisuje na drugi (poza tekstem w cudzysłowach). Bez „;” formuła jest polska tylko wtedy, gdy każdy przecinek stoi między cyframi.
    /// </summary>
    public static string Localize(string formula, char separator)
    {
        var parts = formula.Split('"');
        var outside = parts.Where((_, i) => i % 2 == 0).ToList();
        var commas = outside.Sum(p => p.Count(c => c == ','));
        var polish = outside.Any(p => p.Contains(';')) || (commas > 0 && outside.Sum(p => DecimalComma().Count(p)) == commas);
        if (polish == (separator == ';'))
        {
            return formula;
        }

        for (var i = 0; i < parts.Length; i += 2)
        {
            parts[i] = polish
                ? DecimalComma().Replace(parts[i], ".").Replace(';', ',')
                : DecimalPoint().Replace(parts[i].Replace(',', ';'), ",");
        }

        return string.Join('"', parts);
    }

    /// <summary>Waluta notowania dla formuły będącej samym wywołaniem ceny walora: GOOGLEFINANCE("X"; "currency"); null dla formuł złożonych.</summary>
    public static string? Currency(string formula, char separator) =>
        PriceCall().Match(formula.Trim().TrimStart('=').Trim()) is { Success: true } m && m.Length == formula.Trim().TrimStart('=').Trim().Length
            ? $"=GOOGLEFINANCE(\"{m.Groups[1].Value}\"{separator}\"currency\")"
            : null;

    /// <summary>Ta sama formuła z ceną zamknięcia poprzedniej sesji („closeyest”); pusta, gdy nie ma w niej wywołania ceny walora.</summary>
    public static string PreviousClose(string formula, char separator) =>
        PriceCall().IsMatch(formula) ? PriceCall().Replace(formula, $"GOOGLEFINANCE(\"$1\"{separator}\"closeyest\")") : string.Empty;
}

/// <summary>Symbole Google Finance (GIEŁDA:SYMBOL) dla symboli notowań Yahoo - z zapasowymi giełdami tego samego papieru.</summary>
public static class GoogleFinanceSymbols
{
    private static readonly Dictionary<string, string> Indices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["^GSPC"] = "INDEXSP:.INX", ["^IXIC"] = "INDEXNASDAQ:.IXIC", ["^NDX"] = "INDEXNASDAQ:NDX", ["^DJI"] = "INDEXDJX:.DJI",
        ["^GDAXI"] = "INDEXDB:DAX", ["^FTSE"] = "INDEXFTSE:UKX", ["^STOXX50E"] = "INDEXSTOXX:SX5E", ["^N225"] = "INDEXNIKKEI:NI225",
        ["^FCHI"] = "INDEXEURO:PX1",
    };

    /// <summary>Sufiks Yahoo → giełdy Google w kolejności prób.</summary>
    private static readonly Dictionary<string, string[]> Suffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WA"] = ["WSE"], ["DE"] = ["ETR", "AMS", "FRA"], ["F"] = ["FRA", "ETR"], ["L"] = ["LON"], ["AS"] = ["AMS", "ETR"],
        ["PA"] = ["EPA"], ["MI"] = ["BIT"], ["MC"] = ["BME"], ["BR"] = ["EBR"], ["LS"] = ["ELI"], ["VI"] = ["VIE"], ["SW"] = ["SWX"],
        ["CO"] = ["CPH"], ["ST"] = ["STO"], ["OL"] = ["OSL"], ["HE"] = ["HEL"], ["TO"] = ["TSE"],
    };

    public static IReadOnlyList<string> For(Instrument instrument)
    {
        var symbol = instrument.QuoteSymbol?.Trim() ?? string.Empty;
        if (symbol.Length == 0)
        {
            return [];
        }

        if (Indices.TryGetValue(symbol, out var index))
        {
            return [index];
        }

        if (symbol.EndsWith("=X", StringComparison.OrdinalIgnoreCase))
        {
            return [$"CURRENCY:{symbol[..^2].ToUpperInvariant()}"]; // USDPLN=X → CURRENCY:USDPLN
        }

        if (instrument.Type == InstrumentType.Crypto || symbol.EndsWith("-USD", StringComparison.OrdinalIgnoreCase) || symbol.EndsWith("-EUR", StringComparison.OrdinalIgnoreCase))
        {
            return [$"CURRENCY:{symbol.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant()}"];
        }

        if (symbol.StartsWith('^') || symbol.EndsWith("=F", StringComparison.OrdinalIgnoreCase))
        {
            return []; // pozostałe indeksy i kontrakty terminowe - bez pewnego odpowiednika
        }

        var dot = symbol.LastIndexOf('.');
        if (dot > 0 && Suffixes.TryGetValue(symbol[(dot + 1)..], out var exchanges))
        {
            var baseSymbol = symbol[..dot].ToUpperInvariant();
            return exchanges.Select(e => $"{e}:{baseSymbol}").ToList();
        }

        if (dot > 0)
        {
            return [];
        }

        // Rynek amerykański: giełda z notowań Yahoo, potem pozostałe; klasy akcji BRK-B → BRK.B.
        var us = symbol.Replace('-', '.').ToUpperInvariant();
        string[] order = (instrument.Exchange ?? string.Empty).ToUpperInvariant() switch
        {
            "NMS" or "NGM" or "NCM" or "NAS" or "NASDAQ" => ["NASDAQ", "NYSE", "NYSEARCA"],
            "NYQ" or "NYS" or "NYSE" => ["NYSE", "NASDAQ", "NYSEARCA"],
            "PCX" or "ARCA" or "NYSEARCA" => ["NYSEARCA", "NASDAQ", "NYSE"],
            "ASE" or "AMEX" => ["NYSEAMERICAN", "NYSE"],
            "BTS" or "BATS" => ["BATS", "NYSEARCA"],
            _ => ["NASDAQ", "NYSE", "NYSEARCA"],
        };
        return order.Select(e => $"{e}:{us}").ToList();
    }
}
