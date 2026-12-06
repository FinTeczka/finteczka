namespace FinTeczka.Domain.Tax;

/// <summary>Stawka PIT, po której wpłaty na IKZE obniżają podatek (ulga - odliczenie wpłat od dochodu, art. 26 ust. 1 pkt 2b ustawy o PIT).</summary>
public enum IkzeReliefBracket
{
    /// <summary>Ulga nieuwzględniana w stopach zwrotu.</summary>
    None = 0,
    /// <summary>Skala podatkowa, pierwszy próg - stawka zależna od roku.</summary>
    ScaleLower = 1,
    /// <summary>Skala podatkowa, drugi próg.</summary>
    ScaleUpper = 2,
    /// <summary>Podatek liniowy (działalność gospodarcza).</summary>
    Linear = 3,
}

/// <summary>
/// Stawki PIT do ulgi IKZE: domyślna dla wszystkich lat i wyjątki dla wybranych (np. rok w drugim progu skali) - stawka może się zmieniać
/// z roku na rok, a ulga i tak liczy się osobno dla każdego roku wpłat.
/// </summary>
public sealed record IkzeReliefPlan(IkzeReliefBracket Default, IReadOnlyDictionary<int, IkzeReliefBracket> Years)
{
    public static readonly IkzeReliefPlan None = new(IkzeReliefBracket.None, new Dictionary<int, IkzeReliefBracket>());

    public IkzeReliefBracket Bracket(int year) => Years.TryGetValue(year, out var bracket) ? bracket : Default;

    public decimal Rate(int year) => IkzeRelief.Rate(Bracket(year), year);

    /// <summary>Ulga liczona w którymkolwiek roku.</summary>
    public bool IsActive => Default != IkzeReliefBracket.None || Years.Values.Any(b => b != IkzeReliefBracket.None);
}

public static class IkzeRelief
{
    /// <summary>
    /// Stawka w rozliczeniu za rok: pierwszy próg skali 18% do 2018 r., 17,75% za 2019 r., 17% za lata 2020-2021 i 12% od 2022 r.;
    /// drugi próg 32%, podatek liniowy 19%.
    /// </summary>
    public static decimal Rate(IkzeReliefBracket bracket, int year) => bracket switch
    {
        IkzeReliefBracket.ScaleLower => year <= 2018 ? 0.18m : year == 2019 ? 0.1775m : year <= 2021 ? 0.17m : 0.12m,
        IkzeReliefBracket.ScaleUpper => 0.32m,
        IkzeReliefBracket.Linear => 0.19m,
        _ => 0m,
    };

    public static string DisplayName(this IkzeReliefBracket bracket) => bracket switch
    {
        IkzeReliefBracket.ScaleLower => "Skala podatkowa - I próg (12%, do 2021 r. 17-18%)",
        IkzeReliefBracket.ScaleUpper => "Skala podatkowa - II próg (32%)",
        IkzeReliefBracket.Linear => "Podatek liniowy (19%)",
        _ => "Nie uwzględniaj ulgi IKZE",
    };
}
