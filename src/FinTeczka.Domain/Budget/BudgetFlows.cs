namespace FinTeczka.Domain.Budget;

/// <summary>Rodzaj węzła wykresu przepływów - do koloru.</summary>
public enum BudgetFlowNode
{
    /// <summary>Kategoria wpływów (np. wynagrodzenie).</summary>
    Income,
    /// <summary>Węzeł środkowy - wszystkie pieniądze okresu.</summary>
    Budget,
    /// <summary>Grupa wydatków (np. „Dom i rachunki”).</summary>
    Group,
    /// <summary>Kategoria wydatków w grupie.</summary>
    Category,
    /// <summary>Wpływy ponad wydatki - zostaje.</summary>
    Surplus,
    /// <summary>Wydatki ponad wpływy - z oszczędności.</summary>
    Deficit,
}

/// <summary>Przepływ między dwoma węzłami (identyfikatory i nazwy węzłów, kwota w złotych).</summary>
public sealed record BudgetFlow(string Source, string SourceLabel, string Target, string TargetLabel, decimal Value);

/// <summary>Węzeł wykresu przepływów: identyfikator z <see cref="BudgetFlow"/>, nazwa i rodzaj.</summary>
public sealed record BudgetFlowNodeInfo(string Id, string Label, BudgetFlowNode Kind);

/// <summary>Przepływy okresu i węzły w kolejności pierwszego pojawienia się w przepływach (tak numeruje je wykres).</summary>
public sealed record BudgetFlowChart(IReadOnlyList<BudgetFlow> Flows, IReadOnlyList<BudgetFlowNodeInfo> Nodes, decimal Income, decimal Expenses)
{
    /// <summary>Wszystkie pieniądze okresu - tyle wpływa do węzła „Budżet” i tyle z niego wypływa (większa z kwot: wpływy albo wydatki).</summary>
    public decimal Total => Math.Max(Income, Expenses);

    /// <summary>Skąd: kategorie wpływów i - przy wydatkach ponad wpływy - „Z oszczędności”.</summary>
    public IEnumerable<BudgetFlow> Inflows => Flows.Where(f => f.Target == BudgetFlows.BudgetId);

    /// <summary>Dokąd: grupy wydatków i - przy wpływach ponad wydatki - „Zostaje”.</summary>
    public IEnumerable<BudgetFlow> Outflows => Flows.Where(f => f.Source == BudgetFlows.BudgetId);

    /// <summary>Kategorie grupy wydatków (puste, gdy wykres jest bez kategorii albo grupa ma jedną kategorię o swojej nazwie).</summary>
    public IEnumerable<BudgetFlow> Parts(string groupId) => groupId == BudgetFlows.BudgetId ? [] : Flows.Where(f => f.Source == groupId);
}

/// <summary>
/// Przepływy pieniędzy w okresie do wykresu Sankeya (Wydatki → Podsumowanie, „Skąd i dokąd”): kategorie wpływów → budżet → grupy wydatków
/// (z kategoriami w grupie, gdy wybrane) oraz „Zostaje” (wpływy ponad wydatki) albo „Z oszczędności” (wydatki ponad wpływy). Drobne kategorie
/// wpływów (poniżej <see cref="SmallShare"/> wpływów) są razem jako „Inne wpływy”, a w grupie widać najwyżej <see cref="CategoriesPerGroup"/>
/// kategorii - reszta jako „pozostałe”, żeby wykres był czytelny.
/// </summary>
public static class BudgetFlows
{
    public const string BudgetId = "budget";
    public const string SurplusId = "surplus";
    public const string DeficitId = "deficit";
    public const decimal SmallShare = 0.02m;
    public const int CategoriesPerGroup = 5;

    /// <param name="income">Wpływy okresu według kategorii (klucz kategorii → kwota w złotych).</param>
    /// <param name="expenses">Wydatki okresu według kategorii (klucz → kwota, dodatnia).</param>
    /// <param name="name">Nazwa kategorii z klucza.</param>
    /// <param name="group">Grupa kategorii wydatków z klucza.</param>
    /// <param name="withCategories">Czwarta kolumna: kategorie w grupach.</param>
    public static BudgetFlowChart Build(IReadOnlyDictionary<string, decimal> income, IReadOnlyDictionary<string, decimal> expenses,
        Func<string, string> name, Func<string, string> group, bool withCategories)
    {
        var flows = new List<BudgetFlow>();
        var totalIncome = income.Values.Where(v => v > 0).Sum();
        var totalExpenses = expenses.Values.Where(v => v > 0).Sum();
        const string BudgetLabel = "Budżet";

        // Wpływy: kategorie od największej, drobne razem.
        var incomeRows = income.Where(e => e.Value > 0).OrderByDescending(e => e.Value).ToList();
        var bigIncome = incomeRows.Where(e => e.Value >= totalIncome * SmallShare).ToList();
        var smallIncome = incomeRows.Except(bigIncome).ToList();
        flows.AddRange(bigIncome.Select(e => new BudgetFlow("in:" + e.Key, name(e.Key), BudgetId, BudgetLabel, e.Value)));
        if (smallIncome.Count == 1)
        {
            flows.Add(new BudgetFlow("in:" + smallIncome[0].Key, name(smallIncome[0].Key), BudgetId, BudgetLabel, smallIncome[0].Value));
        }
        else if (smallIncome.Count > 1)
        {
            flows.Add(new BudgetFlow("in:*", "Inne wpływy", BudgetId, BudgetLabel, smallIncome.Sum(e => e.Value)));
        }

        if (totalExpenses > totalIncome)
        {
            flows.Add(new BudgetFlow(DeficitId, "Z oszczędności", BudgetId, BudgetLabel, totalExpenses - totalIncome));
        }

        // Wydatki: grupy od największej, w grupie kategorie od największej.
        var groups = expenses.Where(e => e.Value > 0)
            .GroupBy(e => group(e.Key))
            .Select(g => (Group: g.Key, Total: g.Sum(e => e.Value), Categories: g.OrderByDescending(e => e.Value).ToList()))
            .OrderByDescending(g => g.Total)
            .ToList();
        foreach (var (groupName, total, _) in groups)
        {
            flows.Add(new BudgetFlow(BudgetId, BudgetLabel, "grp:" + groupName, groupName, total));
        }

        if (totalIncome > totalExpenses)
        {
            flows.Add(new BudgetFlow(BudgetId, BudgetLabel, SurplusId, "Zostaje", totalIncome - totalExpenses));
        }

        if (withCategories)
        {
            foreach (var (groupName, _, categories) in groups)
            {
                // Grupa z jedną kategorią o tej samej nazwie nie potrzebuje czwartej kolumny.
                if (categories.Count == 1 && name(categories[0].Key) == groupName)
                {
                    continue;
                }

                var shown = categories.Count > CategoriesPerGroup + 1 ? categories.Take(CategoriesPerGroup).ToList() : categories;
                flows.AddRange(shown.Select(e => new BudgetFlow("grp:" + groupName, groupName, "cat:" + e.Key, name(e.Key), e.Value)));
                if (shown.Count < categories.Count)
                {
                    flows.Add(new BudgetFlow("grp:" + groupName, groupName, "cat:*" + groupName, $"{groupName} - pozostałe",
                        categories.Skip(shown.Count).Sum(e => e.Value)));
                }
            }
        }

        var nodes = flows.SelectMany(f => new[] { (f.Source, f.SourceLabel), (f.Target, f.TargetLabel) })
            .DistinctBy(n => n.Item1)
            .Select(n => new BudgetFlowNodeInfo(n.Item1, n.Item2, KindOf(n.Item1)))
            .ToList();
        return new BudgetFlowChart(flows, nodes, totalIncome, totalExpenses);
    }

    private static BudgetFlowNode KindOf(string id) => id switch
    {
        BudgetId => BudgetFlowNode.Budget,
        SurplusId => BudgetFlowNode.Surplus,
        DeficitId => BudgetFlowNode.Deficit,
        _ when id.StartsWith("in:", StringComparison.Ordinal) => BudgetFlowNode.Income,
        _ when id.StartsWith("grp:", StringComparison.Ordinal) => BudgetFlowNode.Group,
        _ => BudgetFlowNode.Category,
    };
}
