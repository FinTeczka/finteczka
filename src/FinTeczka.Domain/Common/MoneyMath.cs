namespace FinTeczka.Domain.Common;

public static class MoneyMath
{
    /// <summary>Zaokrąglenie do groszy "pół w górę" - zgodnie z praktyką podatkową.</summary>
    public static decimal Round2(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>Zaokrąglenie do pełnych złotych (art. 63 § 1 Ordynacji podatkowej).</summary>
    public static decimal RoundToZloty(decimal value) => Math.Round(value, 0, MidpointRounding.AwayFromZero);

    public static decimal SafeDivide(decimal numerator, decimal denominator) =>
        denominator == 0 ? 0 : numerator / denominator;
}
