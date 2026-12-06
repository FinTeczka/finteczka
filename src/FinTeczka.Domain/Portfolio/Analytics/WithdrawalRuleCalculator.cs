using FinTeczka.Domain.Common;
using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Średnie miesięczne wydatki w wybranym roku - podstawa zasady 3% / 4%. W kolejnych latach kwota rośnie o inflację.</summary>
public sealed record ExpensePlan(int BaseYear, decimal MonthlyExpenses);

/// <summary>Kapitał potrzebny przy danej stopie wypłat i stan portfela względem niego.</summary>
public sealed record WithdrawalTarget(double Rate, decimal RequiredCapital, decimal PortfolioValue)
{
    /// <summary>Ile brakuje do wymaganego kapitału (0 - zasada spełniona).</summary>
    public decimal Missing => Math.Max(0, RequiredCapital - PortfolioValue);
    public decimal Surplus => Math.Max(0, PortfolioValue - RequiredCapital);
    public double? Coverage => RequiredCapital > 0 ? (double)(PortfolioValue / RequiredCapital) : null;
    /// <summary>Miesięczna wypłata, na którą portfel dziś pozwala przy tej stopie.</summary>
    public decimal SafeMonthlyWithdrawal => MoneyMath.Round2(PortfolioValue * (decimal)Rate / 12);
    public bool Met => RequiredCapital > 0 && PortfolioValue >= RequiredCapital;
}

/// <summary>Wydatki i wymagany kapitał w roku; inflacja = poprzedni rok (grudzień do grudnia), o którą wzrosły wydatki.</summary>
public sealed record WithdrawalYear(int Year, double? Inflation, decimal MonthlyExpenses, decimal Capital3, decimal Capital4, decimal? PortfolioValue, bool Preliminary)
{
    public double? Coverage3 => PortfolioValue is { } v && Capital3 > 0 ? (double)(v / Capital3) : null;
    public double? Coverage4 => PortfolioValue is { } v && Capital4 > 0 ? (double)(v / Capital4) : null;
}

public sealed record WithdrawalPoint(DateOnly Date, decimal Value, decimal Capital3, decimal Capital4);

public sealed record WithdrawalReport
{
    public required ExpensePlan Plan { get; init; }
    public int Year { get; init; }
    /// <summary>Średnie miesięczne wydatki w bieżącym roku (kwota z roku bazowego powiększona o inflację).</summary>
    public decimal MonthlyExpenses { get; init; }
    public decimal AnnualExpenses => MonthlyExpenses * 12;
    public decimal PortfolioValue { get; init; }
    public required WithdrawalTarget Rule3 { get; init; }
    public required WithdrawalTarget Rule4 { get; init; }
    /// <summary>Inflacja doliczona od roku bazowego do bieżącego (łącznie).</summary>
    public double? InflationSinceBase { get; init; }
    /// <summary>Wydatki bieżącego roku opierają się na niepełnych danych GUS za poprzedni rok.</summary>
    public bool Preliminary { get; init; }
    public (int Year, int Month)? CpiUntil { get; init; }
    /// <summary>Lata od bazowego do bieżącego.</summary>
    public IReadOnlyList<WithdrawalYear> Years { get; init; } = [];
    /// <summary>Wartość portfela na koniec miesięcy okresu na tle wymaganego kapitału (lata przed bazowym - wydatki pomniejszone o inflację).</summary>
    public IReadOnlyList<WithdrawalPoint> Series { get; init; } = [];
}

/// <summary>
/// Zasada 3% (i 4%): portfel wystarcza na życie, gdy roczne wydatki to najwyżej 3% (4%) jego wartości - potrzebny kapitał
/// = wydatki roczne / 3% (≈ 33,3 × wydatki roczne). Wydatki podane dla roku bazowego rosną co rok o inflację GUS z roku
/// poprzedniego (grudzień do grudnia): wydatki(R) = wydatki(bazowy) × poziom cen XII(R-1) / poziom cen XII(bazowy-1).
/// </summary>
public static class WithdrawalRuleCalculator
{
    public const double Rate3 = 0.03;
    public const double Rate4 = 0.04;

    /// <summary>Średnie miesięczne wydatki w roku (null - brak danych o inflacji dla tego roku).</summary>
    public static decimal? MonthlyExpenses(ExpensePlan plan, int year, PriceLevel level)
    {
        if (year == plan.BaseYear)
        {
            return plan.MonthlyExpenses;
        }

        return DecemberLevel(year - 1, level) is { } now && DecemberLevel(plan.BaseYear - 1, level) is { } baseLevel && baseLevel > 0
            ? MoneyMath.Round2(plan.MonthlyExpenses * now / baseLevel)
            : null;
    }

    /// <summary>Inflacja w roku, grudzień do grudnia (dla roku bieżącego - do ostatniego odczytu).</summary>
    public static double? YearInflation(int year, PriceLevel level) =>
        DecemberLevel(year, level) is { } end && DecemberLevel(year - 1, level) is { } start && start > 0 ? (double)(end / start) - 1 : null;

    public static decimal RequiredCapital(decimal monthlyExpenses, double rate) => Math.Round(monthlyExpenses * 12 / (decimal)rate, 0, MidpointRounding.AwayFromZero);

    /// <param name="history">Pełna historia wartości portfela (stan na koniec lat).</param>
    /// <param name="period">Wycinek z wybranego okresu (wykres i wartość bieżąca).</param>
    public static WithdrawalReport Calculate(ExpensePlan plan, PriceLevel level, IReadOnlyList<DailyValue> history, IReadOnlyList<DailyValue> period,
        DateOnly today)
    {
        var portfolio = period.Count > 0 ? period[^1].Value : history.Count > 0 ? history[^1].Value : 0;
        var monthly = MonthlyExpenses(plan, today.Year, level) ?? plan.MonthlyExpenses;

        var years = new List<WithdrawalYear>();
        for (var year = plan.BaseYear; year <= today.Year; year++)
        {
            var expenses = MonthlyExpenses(plan, year, level) ?? plan.MonthlyExpenses;
            var yearEnd = year == today.Year ? today : new DateOnly(year, 12, 31);
            decimal? value = history.LastOrDefault(h => h.Date <= yearEnd) is { } last && last.Date.Year == year ? last.Value : null;
            years.Add(new WithdrawalYear(year, year > plan.BaseYear ? YearInflation(year - 1, level) : null, expenses,
                RequiredCapital(expenses, Rate3), RequiredCapital(expenses, Rate4), value, year > plan.BaseYear && IsPartial(year - 1, level)));
        }

        var series = new List<WithdrawalPoint>();
        var expensesByYear = new Dictionary<int, decimal?>();
        for (var i = 0; i < period.Count; i++)
        {
            var day = period[i];
            if (i != period.Count - 1 && period[i + 1].Date.Month == day.Date.Month && period[i + 1].Date.Year == day.Date.Year)
            {
                continue;
            }

            if (!expensesByYear.TryGetValue(day.Date.Year, out var expenses))
            {
                expenses = expensesByYear[day.Date.Year] = MonthlyExpenses(plan, day.Date.Year, level);
            }

            if (expenses is { } e)
            {
                series.Add(new WithdrawalPoint(day.Date, day.Value, RequiredCapital(e, Rate3), RequiredCapital(e, Rate4)));
            }
        }

        return new WithdrawalReport
        {
            Plan = plan,
            Year = today.Year,
            MonthlyExpenses = monthly,
            PortfolioValue = portfolio,
            Rule3 = new WithdrawalTarget(Rate3, RequiredCapital(monthly, Rate3), portfolio),
            Rule4 = new WithdrawalTarget(Rate4, RequiredCapital(monthly, Rate4), portfolio),
            InflationSinceBase = plan.MonthlyExpenses > 0 && today.Year > plan.BaseYear ? (double)(monthly / plan.MonthlyExpenses) - 1 : null,
            Preliminary = today.Year > plan.BaseYear && IsPartial(today.Year - 1, level),
            CpiUntil = level.Latest,
            Years = years,
            Series = series,
        };
    }

    private static decimal? DecemberLevel(int year, PriceLevel level) => level.At(new DateOnly(year, 12, 31));

    /// <summary>GUS nie opublikował jeszcze grudnia tego roku - inflacja roczna wstępna (do ostatniego odczytu).</summary>
    private static bool IsPartial(int year, PriceLevel level) => level.Latest is { } latest && (latest.Year < year || latest.Year == year && latest.Month < 12);
}
