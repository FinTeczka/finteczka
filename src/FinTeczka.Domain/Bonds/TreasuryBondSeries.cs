using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Bonds;

/// <summary>
/// Seria obligacji (np. EDO0435) z parametrami z listu emisyjnego. Wspólna dla wszystkich użytkowników.
/// </summary>
public partial class TreasuryBondSeries : Entity
{
    /// <summary>Kod serii: typ + miesiąc i rok wykupu, np. "EDO0435" = wykup w kwietniu 2035.</summary>
    public string Series { get; set; } = string.Empty;
    public TreasuryBondType BondType { get; set; }
    /// <summary>Oprocentowanie w pierwszym okresie odsetkowym, w %.</summary>
    public decimal FirstPeriodRate { get; set; }
    /// <summary>Marża ponad inflację od drugiego okresu, w %.</summary>
    public decimal Margin { get; set; }
    public decimal Nominal { get; set; } = 100m;
    /// <summary>Opłata za przedterminowy wykup jednej obligacji, w PLN.</summary>
    public decimal EarlyRedemptionFee { get; set; }
    /// <summary>Cena przy zakupie w drodze zamiany (np. 99,90 zł).</summary>
    public decimal RolloverPrice { get; set; } = 99.90m;
    public Guid? InstrumentId { get; set; }
    public string? Source { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public TreasuryBondDefinition Definition => TreasuryBondDefinition.For(BondType);

    /// <summary>Nazwa rodzaju obligacji - do filtrów tabel. Wyliczana, bez zapisu w bazie.</summary>
    public string KindName => Definition.Name;

    /// <summary>Pierwszy dzień miesiąca sprzedaży - do sortowania i filtrowania po dacie.</summary>
    public DateTime SaleDate => SaleMonth.ToDateTime(TimeOnly.MinValue);

    /// <summary>Miesiąc sprzedaży serii (pierwszy dzień miesiąca).</summary>
    public DateOnly SaleMonth => TryParse(Series, out _, out var maturity)
        ? maturity.AddMonths(-Definition.TotalMonths)
        : default;

    /// <summary>Opłata za przedterminowy wykup z listu emisyjnego wg miesiąca sprzedaży serii (przed 09.2024 niższe stawki).</summary>
    public decimal StandardEarlyRedemptionFee => SaleMonth == default
        ? Definition.DefaultEarlyRedemptionFee
        : Definition.EarlyRedemptionFeeFor(SaleMonth);

    public TreasuryBondParameters ToParameters() => new(BondType, FirstPeriodRate, Margin, Nominal);

    [GeneratedRegex(@"^(EDO|COI|ROS|ROD|TOS|OTS|ROR|DOR)(\d{2})(\d{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SeriesRegex();

    /// <summary>Rozbiera kod serii na typ i miesiąc wykupu.</summary>
    public static bool TryParse(string? series, out TreasuryBondType type, out DateOnly maturityMonth)
    {
        type = default;
        maturityMonth = default;
        var m = SeriesRegex().Match((series ?? string.Empty).Trim());
        if (!m.Success || !TreasuryBondDefinition.TryParseCode(m.Groups[1].Value, out type))
        {
            return false;
        }

        var month = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        var year = 2000 + int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        if (month is < 1 or > 12)
        {
            return false;
        }

        maturityMonth = new DateOnly(year, month, 1);
        return true;
    }

    /// <summary>Kod serii sprzedawanej w danym miesiącu, np. EDO + kwiecień 2025 => "EDO0435".</summary>
    public static string SeriesCodeFor(TreasuryBondType type, DateOnly saleDate)
    {
        var def = TreasuryBondDefinition.For(type);
        var maturity = new DateOnly(saleDate.Year, saleDate.Month, 1).AddMonths(def.TotalMonths);
        return $"{def.Code}{maturity.Month:00}{maturity.Year % 100:00}";
    }
}
