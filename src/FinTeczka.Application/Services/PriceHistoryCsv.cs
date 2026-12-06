using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Services;

/// <summary>
/// Historia notowań z pliku CSV - format stooq („Pobierz dane w pliku csv”): Data,Otwarcie,Najwyzszy,Najnizszy,Zamkniecie,Wolumen
/// (lub nagłówki angielskie Date,Open,High,Low,Close,Volume). Separator przecinek albo średnik (wtedy przecinek dziesiętny).
/// </summary>
public static class PriceHistoryCsv
{
    private static readonly string[] DateNames = ["data", "date"];
    private static readonly string[] OpenNames = ["otwarcie", "open"];
    private static readonly string[] HighNames = ["najwyzszy", "najwyższy", "high"];
    private static readonly string[] LowNames = ["najnizszy", "najniższy", "low"];
    private static readonly string[] CloseNames = ["zamkniecie", "zamknięcie", "close"];
    private static readonly string[] VolumeNames = ["wolumen", "volume"];

    public static IReadOnlyList<PriceBar> Parse(string text)
    {
        var lines = text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            throw new DomainException("Plik jest pusty.");
        }

        var separator = lines[0].Contains(';', StringComparison.Ordinal) ? ';' : ',';
        var header = lines[0].Split(separator).Select(h => h.Trim().Trim('"').ToLowerInvariant()).ToList();
        int Column(string[] names) => header.FindIndex(names.Contains);
        var (date, open, high, low, close, volume) = (Column(DateNames), Column(OpenNames), Column(HighNames), Column(LowNames), Column(CloseNames), Column(VolumeNames));
        if (date < 0 || close < 0)
        {
            throw new DomainException("Nie rozpoznano pliku - oczekiwane kolumny Data i Zamkniecie (format stooq: Data,Otwarcie,Najwyzszy,Najnizszy,Zamkniecie,Wolumen).");
        }

        var bars = new Dictionary<DateOnly, PriceBar>();
        foreach (var line in lines.Skip(1))
        {
            var cells = line.Split(separator);
            string? Cell(int index) => index >= 0 && index < cells.Length ? cells[index].Trim().Trim('"') : null;
            decimal? Number(int index) => Cell(index) is { Length: > 0 } raw
                && decimal.TryParse(separator == ';' ? raw.Replace(',', '.') : raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                    ? value
                    : null;

            if (!DateOnly.TryParseExact(Cell(date), ["yyyy-MM-dd", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || Number(close) is not { } closeValue || closeValue <= 0)
            {
                continue;
            }

            bars[day] = new PriceBar(day, closeValue, Number(open), Number(high), Number(low), Number(volume) is { } v ? (long)v : null);
        }

        if (bars.Count == 0)
        {
            throw new DomainException("W pliku nie ma notowań (wiersze z datą i ceną zamknięcia).");
        }

        return bars.Values.OrderBy(b => b.Date).ToList();
    }
}
