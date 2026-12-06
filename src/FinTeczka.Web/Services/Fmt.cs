using System.Globalization;
using FinTeczka.Domain.Common;

namespace FinTeczka.Web.Services;

/// <summary>Formatowanie liczb i dat po polsku.</summary>
public static class Fmt
{
    public static readonly CultureInfo Pl = new("pl-PL");

    public static string Money(decimal value, string currency = "PLN", int decimals = 2) =>
        value.ToString("N" + decimals, Pl) + " " + (Currencies.IsPln(currency) ? "zł" : currency);

    public static string Money(decimal? value, string currency = "PLN") => value is null ? "—" : Money(value.Value, currency);

    public static string SignedMoney(decimal value, string currency = "PLN") => (value > 0 ? "+" : string.Empty) + Money(value, currency);

    public static string Pct(decimal? value, int decimals = 2) =>
        value is null ? "—" : (value > 0 ? "+" : string.Empty) + value.Value.ToString("N" + decimals, Pl) + "%";

    /// <summary>NaN, nieskończoność i wartości spoza zakresu decimal jako „—” - rzutowanie rzuciłoby wyjątek w czasie renderowania strony.</summary>
    public static string Pct(double? value, int decimals = 2) =>
        value is { } v && double.IsFinite(v) && Math.Abs(v * 100) < 7.9e27 ? Pct((decimal)(v * 100), decimals) : "—";

    public static string Num(decimal value, int decimals = 2) => value.ToString("N" + decimals, Pl);

    /// <summary>Liczba z rzeczownikiem w polskiej odmianie: 1 operacja, 2 operacje, 5 operacji, 22 operacje, 12 operacji.</summary>
    public static string Count(int n, string one, string few, string many)
    {
        var lastTwo = Math.Abs(n) % 100;
        var last = lastTwo % 10;
        var word = n == 1 ? one : last is >= 2 and <= 4 && lastTwo is < 12 or > 14 ? few : many;
        return $"{n.ToString("N0", Pl)} {word}";
    }

    /// <summary>Ilość do 8 miejsc po przecinku (jak w oknie operacji) - ułamki kryptowalut i akcji z planów oszczędzania nie są „0 szt.”.</summary>
    public static string Qty(decimal value) => value.ToString(value == Math.Round(value) ? "N0" : "#,0.########", Pl);

    /// <summary>Ilość w tabeli pozycji: najwyżej 4 miejsca po przecinku (pełna wartość w partiach i w podpowiedzi); ułamek mniejszy niż 0,0001 - w całości, żeby nie był „0”.</summary>
    public static string QtyShort(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero) is var rounded && (rounded != 0 || value == 0) ? Qty(rounded) : Qty(value);

    /// <summary>Pełna ilość do podpowiedzi - tylko gdy <see cref="QtyShort"/> ją zaokrągla.</summary>
    public static string? QtyFullTitle(decimal value) => QtyShort(value) == Qty(value) ? null : $"{Qty(value)} szt.";

    /// <summary>Cena z groszami, a poniżej 1 - z czterema cyframi znaczącymi (tanie tokeny nie są „0,00”).</summary>
    public static string Price(decimal? value)
    {
        if (value is not { } v)
        {
            return "—";
        }

        var abs = Math.Abs(v);
        if (abs >= 1000)
        {
            return v.ToString("N2", Pl);
        }

        var decimals = abs is > 0 and < 1 ? Math.Min(12, (int)Math.Ceiling(-Math.Log10((double)abs)) + 3) : 4;
        return v.ToString("#,0.00" + new string('#', Math.Max(2, decimals) - 2), Pl);
    }

    public static string Date(DateTime value) => value.ToString("dd.MM.yyyy", Pl);
    public static string Date(DateOnly value) => value.ToString("dd.MM.yyyy", Pl);
    public static string Date(DateOnly? value) => value is null ? "—" : Date(value.Value);
    public static string DateTimeShort(DateTime value) => value.ToString("dd.MM.yyyy HH:mm", Pl);

    public static string Sign(decimal? value) => value switch { > 0 => "pos", < 0 => "neg", _ => "flat" };
    public static string Sign(double? value) => value switch { > 0 => "pos", < 0 => "neg", _ => "flat" };

    public static string Ago(DateTime? utc)
    {
        if (utc is null)
        {
            return "nigdy";
        }

        var span = DateTime.UtcNow - utc.Value;
        return span.TotalMinutes < 1 ? "przed chwilą"
            : span.TotalMinutes < 60 ? $"{(int)span.TotalMinutes} min temu"
            : span.TotalHours < 24 ? $"{(int)span.TotalHours} godz. temu"
            : $"{(int)span.TotalDays} dni temu";
    }
}
