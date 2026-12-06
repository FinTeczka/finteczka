namespace FinTeczka.Domain.Valuation;

/// <summary>Siedem liczb ceny docelowej: prognozy na 12 miesięcy (na akcję) i historyczne mnożniki (null - brak).</summary>
public sealed record TargetPriceInputs(
    decimal? Eps,
    decimal? RevenuePerShare,
    decimal? PeMedian,
    decimal? PeHigh,
    decimal? PeLow,
    decimal? PsMedian,
    decimal? PsHigh);

/// <summary>Cena docelowa przy przesunięciu mnożnika (wiersze) i rewizji prognozy (kolumny).</summary>
public sealed record SensitivityGrid(IReadOnlyList<decimal> MultipleShifts, IReadOnlyList<decimal> ForecastChanges, IReadOnlyList<IReadOnlyList<decimal>> Values);

public sealed record TargetPriceResult(
    decimal? PeConservative,
    decimal? PeOptimistic,
    decimal? PsConservative,
    decimal? PsOptimistic,
    decimal? Conservative,
    decimal? Optimistic,
    decimal? WarningPrice,
    SensitivityGrid? PeGrid,
    SensitivityGrid? PsGrid)
{
    /// <summary>Potencjał względem kursu (0,34 = +34%); null - brak ceny docelowej albo kursu.</summary>
    public static decimal? Potential(decimal? target, decimal? price) => target is { } t && price is > 0 ? t / price.Value - 1 : null;
}

/// <summary>
/// Cena docelowa na 12 miesięcy metodą odwróconego mnożnika: cena = mnożnik × prognoza na akcję.
/// Konserwatywna - mediana historycznego P/E (P/S), optymistyczna - poziom z dobrych czasów; wynik to średnia z metody P/E i P/S.
/// Spółka bez zysku (prognoza EPS ≤ 0) - tylko metoda P/S. Cena ostrzegawcza - najniższy typowy P/E × prognoza EPS.
/// </summary>
public static class TargetPriceCalculator
{
    public static IReadOnlyList<decimal> ForecastChanges { get; } = [-0.10m, -0.05m, 0m, 0.05m, 0.10m];
    public static IReadOnlyList<decimal> PeShifts { get; } = [-2m, -1m, 0m, 1m, 2m];
    public static IReadOnlyList<decimal> PsShifts { get; } = [-0.5m, -0.25m, 0m, 0.25m, 0.5m];

    public static TargetPriceResult Calculate(TargetPriceInputs inputs)
    {
        var eps = inputs.Eps is > 0 ? inputs.Eps : null;
        var rps = inputs.RevenuePerShare is > 0 ? inputs.RevenuePerShare : null;
        static decimal? Times(decimal? multiple, decimal? perShare) => multiple is > 0 && perShare is { } v ? multiple.Value * v : null;

        var peConservative = Times(inputs.PeMedian, eps);
        var peOptimistic = Times(inputs.PeHigh, eps);
        var psConservative = Times(inputs.PsMedian, rps);
        var psOptimistic = Times(inputs.PsHigh, rps);
        return new TargetPriceResult(
            peConservative, peOptimistic, psConservative, psOptimistic,
            Average(peConservative, psConservative), Average(peOptimistic, psOptimistic),
            Times(inputs.PeLow, eps),
            peConservative is null ? null : Grid(inputs.PeMedian!.Value, eps!.Value, PeShifts),
            psConservative is null ? null : Grid(inputs.PsMedian!.Value, rps!.Value, PsShifts));
    }

    private static decimal? Average(decimal? a, decimal? b) => (a, b) switch
    {
        ({ } x, { } y) => (x + y) / 2,
        ({ } x, null) => x,
        (null, { } y) => y,
        _ => null,
    };

    private static SensitivityGrid Grid(decimal multiple, decimal perShare, IReadOnlyList<decimal> shifts) =>
        new(shifts, ForecastChanges,
            shifts.Select(s => (IReadOnlyList<decimal>)ForecastChanges.Select(c => (multiple + s) * perShare * (1 + c)).ToList()).ToList());
}
