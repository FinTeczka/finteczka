using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Goals;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>Dane celu z formularza - pola nieużywane przez wybrany rodzaj są pomijane.</summary>
public sealed record GoalInput(
    string Name,
    GoalKind Kind,
    decimal Amount,
    decimal MonthlyExpenses,
    decimal WithdrawalRatePercent,
    int Months,
    decimal PropertyPrice,
    decimal DownPaymentPercent,
    GoalCapital Capital,
    decimal ManualCapital,
    decimal MonthlyContribution,
    decimal ReturnPercent,
    DateOnly? Deadline);

/// <summary>Cele z projekcją i dzisiejsze kwoty, z których można brać zebrany kapitał.</summary>
/// <param name="MonthlyExpensesHint">Miesięczne wydatki wpisane do zasady 3% - podpowiedź do nowych celów.</param>
public sealed record GoalsView(IReadOnlyList<GoalProjection> Goals, decimal Portfolio, decimal Bank, decimal NetWorth, decimal? MonthlyExpensesHint, DateOnly Today)
{
    public decimal CapitalOf(GoalCapital source, decimal manual) => source switch
    {
        GoalCapital.Portfolio => Portfolio,
        GoalCapital.BankAccounts => Bank,
        GoalCapital.NetWorth => NetWorth,
        _ => manual,
    };
}

/// <summary>
/// Cele finansowe z projekcją (Opis.txt pkt 58): kapitał na wypłaty z zasady 3% / 4%, poduszka finansowa, wkład własny albo własna kwota -
/// kiedy cel zostanie osiągnięty przy założonych wpłatach i stopie zwrotu. Zebrany kapitał bierze się z portfela, kont bankowych z Majątku,
/// majątku netto albo wpisuje ręcznie. Dane prywatne (każdy widzi swoje), zapisane w ustawieniach użytkownika kluczem wydatków, jak Majątek.
/// </summary>
public sealed class GoalsService(SettingsService settings, NetWorthService netWorth, IUserRepository users, IAppClock clock)
{
    public const int MaxGoals = 30;

    public async Task<GoalsView> GetAsync(Guid userId, CancellationToken ct = default)
    {
        var today = clock.Today;
        var wealth = await netWorth.GetAsync(userId, ct);
        var view = new GoalsView([], wealth.Investments, wealth.BankPln, wealth.Net, (await settings.GetExpensePlanAsync(userId, ct))?.MonthlyExpenses, today);
        var goals = await GetGoalsAsync(userId, ct);
        return view with { Goals = goals.Select(g => GoalProjector.Project(g, view.CapitalOf(g.Capital, g.ManualCapital), today)).ToList() };
    }

    public async Task<IReadOnlyList<FinancialGoal>> GetGoalsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await settings.GetUserSettingAsync(userId, SettingKeys.Goals, ct) is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<FinancialGoal>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<FinancialGoal> SaveAsync(Guid userId, Guid? goalId, GoalInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length is < 2 or > 80)
        {
            throw new DomainException("Nazwa celu - od 2 do 80 znaków (np. „Wkład własny na mieszkanie”).");
        }

        if (!Enum.IsDefined(input.Kind) || !Enum.IsDefined(input.Capital))
        {
            throw new DomainException("Nieznany rodzaj celu albo źródło kapitału.");
        }

        if (input.MonthlyContribution is < 0 or > 10_000_000m || input.ManualCapital is < 0 or > 1_000_000_000_000m)
        {
            throw new DomainException("Wpłata miesięczna i zebrany kapitał nie mogą być ujemne.");
        }

        if (input.ReturnPercent is < -20m or > 50m)
        {
            throw new DomainException("Stopa zwrotu - od -20% do 50% rocznie.");
        }

        var today = clock.Today;
        if (input.Deadline is { } deadline && (deadline <= today || deadline > today.AddYears(100)))
        {
            throw new DomainException("Termin celu musi być w przyszłości.");
        }

        // Pola spoza wybranego rodzaju wracają do wartości domyślnych - zmiana rodzaju nie zostawia starych liczb.
        var goal = input.Kind switch
        {
            GoalKind.FinancialIndependence => new FinancialGoal
            {
                MonthlyExpenses = Positive(input.MonthlyExpenses, "Miesięczne wydatki"),
                WithdrawalRatePercent = input.WithdrawalRatePercent is >= 0.5m and <= 20m ? input.WithdrawalRatePercent
                    : throw new DomainException("Stopa wypłat - od 0,5% do 20% rocznie (zwykle 3% albo 4%)."),
            },
            GoalKind.EmergencyFund => new FinancialGoal
            {
                MonthlyExpenses = Positive(input.MonthlyExpenses, "Miesięczne wydatki"),
                Months = input.Months is >= 1 and <= 120 ? input.Months : throw new DomainException("Poduszka finansowa - od 1 do 120 miesięcy wydatków."),
            },
            GoalKind.DownPayment => new FinancialGoal
            {
                PropertyPrice = Positive(input.PropertyPrice, "Cena nieruchomości"),
                DownPaymentPercent = input.DownPaymentPercent is > 0 and <= 100m ? input.DownPaymentPercent
                    : throw new DomainException("Wkład własny - od 0 do 100% ceny."),
            },
            _ => new FinancialGoal { Amount = Positive(input.Amount, "Kwota celu") },
        };

        var goals = (await GetGoalsAsync(userId, ct)).ToList();
        if (goals.Any(g => g.Id != goalId && string.Equals(g.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new DomainException($"Cel „{name}” już jest.");
        }

        var index = goalId is { } id ? goals.FindIndex(g => g.Id == id) : -1;
        if (goalId is not null && index < 0)
        {
            throw new DomainException("Cel nie istnieje.");
        }

        if (index < 0 && goals.Count >= MaxGoals)
        {
            throw new DomainException($"Najwyżej {MaxGoals} celów.");
        }

        goal = goal with
        {
            Id = goalId ?? Guid.NewGuid(),
            Name = name,
            Kind = input.Kind,
            Capital = input.Capital,
            ManualCapital = input.Capital == GoalCapital.Manual ? MoneyMath.Round2(input.ManualCapital) : 0m,
            MonthlyContribution = MoneyMath.Round2(input.MonthlyContribution),
            ReturnPercent = input.ReturnPercent,
            Deadline = input.Deadline,
        };
        if (index < 0)
        {
            goals.Add(goal);
        }
        else
        {
            goals[index] = goal;
        }

        await WriteAsync(userId, goals, ct);
        return goal;
    }

    public async Task DeleteAsync(Guid userId, Guid goalId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await WriteAsync(userId, (await GetGoalsAsync(userId, ct)).Where(g => g.Id != goalId).ToList(), ct);
    }

    private static decimal Positive(decimal value, string what) =>
        value is > 0 and <= 1_000_000_000_000m ? MoneyMath.Round2(value) : throw new DomainException($"{what} - podaj kwotę większą od zera.");

    private Task WriteAsync(Guid userId, List<FinancialGoal> goals, CancellationToken ct) =>
        settings.SetUserSettingAsync(userId, SettingKeys.Goals, JsonSerializer.Serialize(goals), ct);
}
