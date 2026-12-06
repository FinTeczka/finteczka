using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

/// <summary>Przepływy pieniędzy okresu do wykresu Sankeya (Wydatki → „Skąd i dokąd”).</summary>
public class BudgetFlowsTests
{
    private static readonly Dictionary<string, (string Name, string Group)> Categories = new()
    {
        ["salary"] = ("Wynagrodzenie", "Wpływy"),
        ["interest"] = ("Odsetki", "Wpływy"),
        ["refund"] = ("Zwroty", "Wpływy"),
        ["food"] = ("Żywność", "Codzienne"),
        ["chemist"] = ("Drogeria", "Codzienne"),
        ["power"] = ("Prąd", "Dom"),
        ["gas"] = ("Gaz", "Dom"),
        ["water"] = ("Woda", "Dom"),
        ["internet"] = ("Internet", "Dom"),
        ["tv"] = ("Telewizja", "Dom"),
        ["rent"] = ("Czynsz", "Dom"),
        ["insurance"] = ("Ubezpieczenia", "Dom"),
        ["fuel"] = ("Paliwo", "Paliwo"),
    };

    [Fact]
    public void Income_flows_through_the_budget_to_groups_and_the_rest_stays()
    {
        var chart = Build(
            new() { ["salary"] = 10_000m, ["interest"] = 120m, ["refund"] = 80m },
            new() { ["food"] = 2_000m, ["chemist"] = 300m, ["power"] = 400m, ["fuel"] = 600m },
            withCategories: false);

        Assert.Equal((10_200m, 3_300m), (chart.Income, chart.Expenses));
        Assert.Equal(
            [
                "in:salary→budget 10000", "in:*→budget 200", // odsetki i zwroty poniżej 2% wpływów - razem jako „Inne wpływy”
                "budget→grp:Codzienne 2300", "budget→grp:Paliwo 600", "budget→grp:Dom 400", "budget→surplus 6900",
            ],
            chart.Flows.Select(Text));
        Assert.Equal("Inne wpływy", chart.Flows[1].SourceLabel);
        Assert.Equal(
            [BudgetFlowNode.Income, BudgetFlowNode.Budget, BudgetFlowNode.Income, BudgetFlowNode.Group, BudgetFlowNode.Group, BudgetFlowNode.Group, BudgetFlowNode.Surplus],
            chart.Nodes.Select(n => n.Kind));
        // Wpływy do budżetu i z budżetu - po równo.
        Assert.Equal(chart.Flows.Where(f => f.Target == BudgetFlows.BudgetId).Sum(f => f.Value), chart.Flows.Where(f => f.Source == BudgetFlows.BudgetId).Sum(f => f.Value));
    }

    [Fact]
    public void Spending_above_income_comes_from_savings_and_groups_show_their_largest_categories()
    {
        var chart = Build(
            new() { ["salary"] = 3_000m },
            new()
            {
                ["food"] = 1_000m, ["power"] = 700m, ["gas"] = 600m, ["water"] = 500m, ["internet"] = 400m, ["tv"] = 300m, ["rent"] = 200m,
                ["insurance"] = 100m, ["fuel"] = 400m,
            },
            withCategories: true);

        Assert.Contains("deficit→budget 1200", chart.Flows.Select(Text));
        Assert.DoesNotContain(chart.Flows, f => f.Target == BudgetFlows.SurplusId);
        var home = chart.Flows.Where(f => f.Source == "grp:Dom").Select(Text).ToList();
        Assert.Equal(["grp:Dom→cat:power 700", "grp:Dom→cat:gas 600", "grp:Dom→cat:water 500", "grp:Dom→cat:internet 400", "grp:Dom→cat:tv 300",
            "grp:Dom→cat:*Dom 300"], home); // czynsz i ubezpieczenia razem jako „Dom - pozostałe”
        Assert.Equal("Dom - pozostałe", chart.Flows.Single(f => f.Target == "cat:*Dom").TargetLabel);
        // Grupa z jedną kategorią o tej samej nazwie (Paliwo) - bez czwartej kolumny; Codzienne z jedną kategorią - z nią.
        Assert.DoesNotContain(chart.Flows, f => f.Source == "grp:Paliwo");
        Assert.Contains("grp:Codzienne→cat:food 1000", chart.Flows.Select(Text));
    }

    [Fact]
    public void Period_without_operations_has_no_flows()
    {
        var chart = Build([], [], withCategories: true);

        Assert.Empty(chart.Flows);
        Assert.Empty(chart.Nodes);
        Assert.Equal(0m, chart.Total);
    }

    [Fact]
    public void List_view_reads_the_same_flows_as_where_from_where_to_and_group_parts()
    {
        // Wpływy ponad wydatki: budżet to wpływy, po stronie „dokąd” jest „Zostaje”.
        var surplus = Build(
            new() { ["salary"] = 10_000m, ["interest"] = 120m, ["refund"] = 80m },
            new() { ["food"] = 2_000m, ["chemist"] = 300m, ["power"] = 400m, ["fuel"] = 600m },
            withCategories: true);

        Assert.Equal(10_200m, surplus.Total);
        Assert.Equal(["in:salary 10000", "in:* 200"], surplus.Inflows.Select(f => $"{f.Source} {f.Value:0.##}"));
        Assert.Equal(["grp:Codzienne 2300", "grp:Paliwo 600", "grp:Dom 400", "surplus 6900"], surplus.Outflows.Select(f => $"{f.Target} {f.Value:0.##}"));
        Assert.Equal(surplus.Total, surplus.Inflows.Sum(f => f.Value));
        Assert.Equal(surplus.Total, surplus.Outflows.Sum(f => f.Value));
        Assert.Equal(["cat:food 2000", "cat:chemist 300"], surplus.Parts("grp:Codzienne").Select(f => $"{f.Target} {f.Value:0.##}"));
        Assert.Empty(surplus.Parts("grp:Paliwo"));           // jedna kategoria o nazwie grupy - bez rozbicia
        Assert.Empty(surplus.Parts(BudgetFlows.SurplusId));  // „Zostaje” nie ma części
        Assert.Empty(surplus.Parts(BudgetFlows.BudgetId));   // budżet to nie grupa - jego wypływy to „dokąd”, nie części

        // Wydatki ponad wpływy: budżet to wydatki, po stronie „skąd” jest „Z oszczędności”.
        var deficit = Build(new() { ["salary"] = 3_000m }, new() { ["food"] = 1_000m, ["fuel"] = 3_200m }, withCategories: false);

        Assert.Equal(4_200m, deficit.Total);
        Assert.Equal(["in:salary 3000", "deficit 1200"], deficit.Inflows.Select(f => $"{f.Source} {f.Value:0.##}"));
        Assert.Equal(["grp:Paliwo 3200", "grp:Codzienne 1000"], deficit.Outflows.Select(f => $"{f.Target} {f.Value:0.##}"));
        Assert.Empty(deficit.Parts("grp:Codzienne"));        // wykres bez kategorii
    }

    private static BudgetFlowChart Build(Dictionary<string, decimal> income, Dictionary<string, decimal> expenses, bool withCategories) =>
        BudgetFlows.Build(income, expenses, key => Categories[key].Name, key => Categories[key].Group, withCategories);

    private static string Text(BudgetFlow f) => $"{f.Source}→{f.Target} {f.Value:0.##}";
}
