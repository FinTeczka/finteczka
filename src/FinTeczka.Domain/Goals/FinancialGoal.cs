using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Goals;

/// <summary>Rodzaj celu - od niego zależy, z czego wynika kwota docelowa.</summary>
public enum GoalKind
{
    /// <summary>Dowolna kwota wpisana przez użytkownika.</summary>
    Custom = 0,
    /// <summary>Kapitał, z którego da się żyć: roczne wydatki podzielone przez stopę wypłat (zasada 3% / 4%).</summary>
    FinancialIndependence = 1,
    /// <summary>Poduszka finansowa: wydatki z wybranej liczby miesięcy.</summary>
    EmergencyFund = 2,
    /// <summary>Wkład własny: procent ceny nieruchomości.</summary>
    DownPayment = 3,
}

/// <summary>Co liczy się jako kapitał już zebrany na cel.</summary>
public enum GoalCapital
{
    /// <summary>Kwota wpisana przez użytkownika.</summary>
    Manual = 0,
    /// <summary>Wartość portfela inwestycyjnego.</summary>
    Portfolio = 1,
    /// <summary>Konta bankowe i lokaty liczone do majątku.</summary>
    BankAccounts = 2,
    /// <summary>Majątek netto (inwestycje, konta i nieruchomości minus kredyty).</summary>
    NetWorth = 3,
}

public static class GoalNames
{
    public static string DisplayName(this GoalKind kind) => kind switch
    {
        GoalKind.FinancialIndependence => "Kapitał na wypłaty (zasada 3% / 4%)",
        GoalKind.EmergencyFund => "Poduszka finansowa",
        GoalKind.DownPayment => "Wkład własny",
        _ => "Własna kwota",
    };

    public static string DisplayName(this GoalCapital capital) => capital switch
    {
        GoalCapital.Portfolio => "Portfel inwestycyjny",
        GoalCapital.BankAccounts => "Konta bankowe i lokaty z Majątku",
        GoalCapital.NetWorth => "Majątek netto",
        _ => "Kwota wpisana ręcznie",
    };
}

/// <summary>
/// Cel finansowy (Opis.txt pkt 58): kwota do zebrania, kapitał już zebrany, miesięczne wpłaty i zakładana stopa zwrotu. Kwoty w dzisiejszych
/// złotych, a stopa zwrotu ponad inflację - cel i wpłaty nie tracą wtedy na wartości w projekcji.
/// </summary>
public sealed record FinancialGoal
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public GoalKind Kind { get; init; }
    /// <summary>Kwota celu wpisana wprost (<see cref="GoalKind.Custom"/>).</summary>
    public decimal Amount { get; init; }
    /// <summary>Miesięczne wydatki - podstawa kapitału na wypłaty i poduszki finansowej.</summary>
    public decimal MonthlyExpenses { get; init; }
    /// <summary>Stopa wypłat w procentach rocznie (3 albo 4, można wpisać inną).</summary>
    public decimal WithdrawalRatePercent { get; init; } = 3m;
    /// <summary>Poduszka finansowa: na ile miesięcy wydatków.</summary>
    public int Months { get; init; } = 6;
    public decimal PropertyPrice { get; init; }
    public decimal DownPaymentPercent { get; init; } = 20m;
    public GoalCapital Capital { get; init; }
    public decimal ManualCapital { get; init; }
    public decimal MonthlyContribution { get; init; }
    /// <summary>Zakładana stopa zwrotu rocznie, ponad inflację (w procentach).</summary>
    public decimal ReturnPercent { get; init; }
    /// <summary>Termin, w którym cel ma być osiągnięty (opcjonalnie) - do wyliczenia potrzebnej wpłaty miesięcznej.</summary>
    public DateOnly? Deadline { get; init; }

    /// <summary>Kwota docelowa wynikająca z rodzaju celu.</summary>
    public decimal Target => Kind switch
    {
        GoalKind.FinancialIndependence => WithdrawalRatePercent > 0 ? MoneyMath.Round2(MonthlyExpenses * 12m / (WithdrawalRatePercent / 100m)) : 0m,
        GoalKind.EmergencyFund => MoneyMath.Round2(MonthlyExpenses * Months),
        GoalKind.DownPayment => MoneyMath.Round2(PropertyPrice * DownPaymentPercent / 100m),
        _ => Amount,
    };
}

/// <summary>Stan projekcji po kolejnym roku: wartość, suma wpłat od dziś i zysk z inwestowania od dziś.</summary>
public sealed record GoalYear(DateOnly Date, decimal Value, decimal Contributions, decimal Growth);

/// <summary>Wariant stopy zwrotu: kiedy cel zostanie osiągnięty (null - nie w ciągu <see cref="GoalProjector.MaxMonths"/> miesięcy).</summary>
public sealed record GoalScenario(string Name, decimal ReturnPercent, int? Months, DateOnly? ReachedOn);

public sealed record GoalProjection(
    FinancialGoal Goal,
    decimal Capital,
    decimal Target,
    int? Months,
    DateOnly? ReachedOn,
    IReadOnlyList<GoalYear> Years,
    IReadOnlyList<GoalScenario> Scenarios,
    decimal? RequiredMonthly,
    decimal? ValueAtDeadline)
{
    public decimal Missing => Math.Max(0m, Target - Capital);
    public bool Reached => Target > 0 && Capital >= Target;
    /// <summary>Zebrana część celu (0-1, powyżej celu 1).</summary>
    public decimal Progress => Target > 0 ? Math.Clamp(Capital / Target, 0m, 1m) : 0m;
    /// <summary>Czy przy obecnych wpłatach cel zostanie osiągnięty w terminie; null - bez terminu.</summary>
    public bool? OnTrack => Goal.Deadline is null ? null : Reached || (ValueAtDeadline is { } value && value >= Target);
}

/// <summary>
/// Projekcja celu: kapitał rośnie co miesiąc o stopę zwrotu (roczna stopa rozłożona na miesiące procentem składanym), a wpłata dochodzi
/// na koniec miesiąca. Daje miesiąc osiągnięcia celu, ścieżkę rok po roku, warianty stopy zwrotu (2 punkty procentowe w dół i w górę)
/// oraz wpłatę potrzebną, żeby zdążyć w terminie.
/// </summary>
public static class GoalProjector
{
    /// <summary>Horyzont projekcji - 100 lat; dalej cel uznaje się za nieosiągalny przy tych założeniach.</summary>
    public const int MaxMonths = 1200;
    /// <summary>Odchylenie stopy zwrotu w wariantach ostrożnym i optymistycznym (punkty procentowe).</summary>
    public const decimal ScenarioSpread = 2m;

    public static GoalProjection Project(FinancialGoal goal, decimal capital, DateOnly today)
    {
        var target = goal.Target;
        var months = MonthsToReach(capital, target, goal.MonthlyContribution, goal.ReturnPercent);
        var scenarios = new[] { ("Ostrożny", goal.ReturnPercent - ScenarioSpread), ("Zakładany", goal.ReturnPercent), ("Optymistyczny", goal.ReturnPercent + ScenarioSpread) }
            .Select(s =>
            {
                var m = MonthsToReach(capital, target, goal.MonthlyContribution, s.Item2);
                return new GoalScenario(s.Item1, s.Item2, m, m is { } n ? today.AddMonths(n) : null);
            }).ToList();

        // Ścieżka: do roku, w którym cel jest osiągnięty (z zapasem roku), bez celu w zasięgu - 30 lat; termin zawsze widoczny.
        var deadlineMonths = goal.Deadline is { } deadline && deadline > today ? MonthsBetween(today, deadline) : (int?)null;
        var horizon = Math.Max(months is { } reached ? reached + 12 : 360, deadlineMonths ?? 0);
        var years = Math.Clamp((horizon + 11) / 12, 1, 60);
        var rate = MonthlyRate(goal.ReturnPercent);
        var path = new List<GoalYear> { new(today, MoneyMath.Round2(capital), 0m, 0m) };
        var value = capital;
        for (var month = 1; month <= years * 12; month++)
        {
            value = value * (1m + rate) + goal.MonthlyContribution;
            if (month % 12 == 0)
            {
                var paid = goal.MonthlyContribution * month;
                path.Add(new GoalYear(today.AddMonths(month), MoneyMath.Round2(value), paid, MoneyMath.Round2(value - capital - paid)));
            }
        }

        return new GoalProjection(goal, capital, target, months, months is { } n ? today.AddMonths(n) : null, path, scenarios,
            deadlineMonths is { } left && capital < target ? RequiredMonthly(capital, target, left, goal.ReturnPercent) : null,
            deadlineMonths is { } until ? MoneyMath.Round2(ValueAfter(capital, goal.MonthlyContribution, until, goal.ReturnPercent)) : null);
    }

    /// <summary>Liczba miesięcy do osiągnięcia celu; 0 - już osiągnięty, null - nie w horyzoncie (np. bez wpłat i bez zysku).</summary>
    public static int? MonthsToReach(decimal capital, decimal target, decimal monthly, decimal annualReturnPercent)
    {
        if (target <= 0 || capital >= target)
        {
            return 0;
        }

        var rate = MonthlyRate(annualReturnPercent);
        var value = capital;
        for (var month = 1; month <= MaxMonths; month++)
        {
            var next = value * (1m + rate) + monthly;
            if (next >= target)
            {
                return month;
            }

            if (next <= value)
            {
                return null; // kapitał nie rośnie - cel się oddala
            }

            value = next;
        }

        return null;
    }

    /// <summary>Wartość po <paramref name="months"/> miesiącach przy stałej wpłacie na koniec miesiąca.</summary>
    public static decimal ValueAfter(decimal capital, decimal monthly, int months, decimal annualReturnPercent)
    {
        var rate = MonthlyRate(annualReturnPercent);
        var value = capital;
        for (var month = 0; month < months; month++)
        {
            value = value * (1m + rate) + monthly;
        }

        return value;
    }

    /// <summary>
    /// Wpłata miesięczna (na koniec miesiąca), z którą kapitał dojdzie do celu w <paramref name="months"/> miesięcy:
    /// (cel - kapitał × (1+r)^n) × r / ((1+r)^n - 1), przy r = 0: (cel - kapitał) / n. Zero - sam wzrost kapitału wystarczy.
    /// </summary>
    public static decimal RequiredMonthly(decimal capital, decimal target, int months, decimal annualReturnPercent)
    {
        if (months <= 0)
        {
            return Math.Max(0m, target - capital);
        }

        var rate = MonthlyRate(annualReturnPercent);
        var growth = (decimal)Math.Pow((double)(1m + rate), months);
        var gap = target - capital * growth;
        if (gap <= 0)
        {
            return 0m;
        }

        return MoneyMath.Round2(rate == 0 ? gap / months : gap * rate / (growth - 1m));
    }

    /// <summary>
    /// Wpłaty do terminu: tyle końców miesiąca przypada od <paramref name="from"/> do <paramref name="to"/> włącznie (wpłata na koniec miesiąca,
    /// jak w projekcji). Rozpoczęty miesiąc po ostatnim końcu nie daje już wpłaty - liczenie go zaniżało potrzebną wpłatę (np. o 1/13).
    /// </summary>
    public static int MonthsBetween(DateOnly from, DateOnly to)
    {
        var firstEnd = new DateOnly(from.Year, from.Month, DateTime.DaysInMonth(from.Year, from.Month));
        if (to < firstEnd)
        {
            return 0;
        }

        var lastEnd = to.Day == DateTime.DaysInMonth(to.Year, to.Month) ? to : new DateOnly(to.Year, to.Month, 1).AddDays(-1);
        return (lastEnd.Year - firstEnd.Year) * 12 + lastEnd.Month - firstEnd.Month + 1;
    }

    private static decimal MonthlyRate(decimal annualPercent) =>
        annualPercent == 0 ? 0m : (decimal)(Math.Pow((double)(1m + Math.Max(-99m, annualPercent) / 100m), 1d / 12d) - 1d);
}
