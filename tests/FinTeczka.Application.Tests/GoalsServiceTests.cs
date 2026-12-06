using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Goals;
using FinTeczka.Domain.Portfolio;

namespace FinTeczka.Application.Tests;

/// <summary>Cele finansowe z projekcją (Opis.txt pkt 58).</summary>
public class GoalsServiceTests
{
    private static GoalsService Service(TestHost host) => host.Get<GoalsService>();

    private static GoalInput Input(string name, GoalKind kind = GoalKind.Custom, decimal amount = 0, decimal expenses = 0, decimal rate = 3, int months = 6,
        decimal price = 0, decimal downPayment = 20, GoalCapital capital = GoalCapital.Manual, decimal manual = 0, decimal contribution = 0, decimal returns = 0,
        DateOnly? deadline = null) =>
        new(name, kind, amount, expenses, rate, months, price, downPayment, capital, manual, contribution, returns, deadline);

    [Fact]
    public async Task Goal_takes_its_capital_from_the_portfolio_and_is_projected_from_today()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var broker = await host.CreateAccountAsync(jan.Id, "Maklerskie");
        await host.DepositAsync(jan.Id, broker, 60_000m, new DateTime(2025, 9, 1));
        await host.Settings.SetExpensePlanAsync(jan.Id, new ExpensePlan(2025, 5_000m), 2025);
        var service = Service(host);

        await service.SaveAsync(jan.Id, null, Input("Niezależność", GoalKind.FinancialIndependence, expenses: 5_000m, rate: 4m, capital: GoalCapital.Portfolio, contribution: 2_000m));
        await service.SaveAsync(jan.Id, null, Input("Poduszka", GoalKind.EmergencyFund, expenses: 5_000m, months: 6, manual: 12_000m, contribution: 1_500m));

        var view = await service.GetAsync(jan.Id);

        Assert.Equal((60_000m, 0m, 60_000m, 5_000m), (view.Portfolio, view.Bank, view.NetWorth, view.MonthlyExpensesHint));
        var independence = view.Goals.Single(g => g.Goal.Name == "Niezależność");
        Assert.Equal((1_500_000m, 60_000m, 720), (independence.Target, independence.Capital, independence.Months)); // 60 000 zł rocznie / 4%; 1 440 000 zł po 2 000 zł
        var cushion = view.Goals.Single(g => g.Goal.Name == "Poduszka");
        Assert.Equal((30_000m, 12_000m, 12, new DateOnly(2026, 10, 15)), (cushion.Target, cushion.Capital, cushion.Months, cushion.ReachedOn));
    }

    [Fact]
    public async Task Goal_can_be_changed_and_deleted_and_unused_fields_of_another_kind_are_dropped()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var service = Service(host);

        var goal = await service.SaveAsync(jan.Id, null, Input("Mieszkanie", GoalKind.DownPayment, price: 600_000m, downPayment: 20m, manual: 30_000m, contribution: 3_000m,
            returns: 2m, deadline: new DateOnly(2028, 6, 30)));
        Assert.Equal(120_000m, goal.Target);

        var changed = await service.SaveAsync(jan.Id, goal.Id, Input("Mieszkanie", GoalKind.Custom, amount: 90_000m, price: 600_000m, manual: 30_000m, contribution: 3_000m));
        Assert.Equal((goal.Id, GoalKind.Custom, 90_000m, 0m, null), (changed.Id, changed.Kind, changed.Target, changed.PropertyPrice, changed.Deadline));
        Assert.Equal(20, (await service.GetAsync(jan.Id)).Goals.Single().Months); // 60 000 zł po 3 000 zł

        Assert.Empty((await service.GetAsync(ola.Id)).Goals); // cele są prywatne
        await service.DeleteAsync(jan.Id, goal.Id);
        Assert.Empty(await service.GetGoalsAsync(jan.Id));
    }

    [Fact]
    public async Task Invalid_goals_and_the_demo_account_are_rejected()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var service = Service(host);

        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("X", amount: 1_000m)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("Bez kwoty")));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("Wypłaty", GoalKind.FinancialIndependence, expenses: 5_000m, rate: 0m)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("Poduszka", GoalKind.EmergencyFund, expenses: 5_000m, months: 0)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("Stopa", amount: 1_000m, returns: 80m)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("Termin", amount: 1_000m, deadline: new DateOnly(2025, 10, 15))));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, Guid.NewGuid(), Input("Nieistniejący", amount: 1_000m)));

        await service.SaveAsync(jan.Id, null, Input("Wakacje", amount: 10_000m));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, Input("wakacje", amount: 5_000m))); // ta sama nazwa

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SaveAsync(demo.Id, null, Input("Demo", amount: 1_000m)));
    }
}
