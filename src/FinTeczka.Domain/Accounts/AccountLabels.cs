using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Accounts;

public static class AccountLabels
{
    /// <summary>
    /// Etykiety kont do filtrów i list wyboru: nazwa z rodzajem konta („mBank eMakler · IKE”, a przy <paramref name="includeStandardWrapper"/>
    /// także „… · Zwykły”); gdy dwa konta mają taką samą etykietę - z końcówką numeru konta („… · …4567”), a bez numeru z kolejnym numerem
    /// („… (2)”), żeby w liście wyboru nie zlewały się w jedną pozycję.
    /// </summary>
    public static Dictionary<Guid, string> For(IEnumerable<BrokerAccount> accounts, bool includeStandardWrapper = false) =>
        Distinct(accounts.OrderBy(a => a.SortOrder).ThenBy(a => a.CreatedAtUtc)
            .Select(a => (a.Id, !includeStandardWrapper && a.Wrapper == AccountWrapper.Standard ? a.Name : $"{a.Name} · {a.Wrapper.DisplayName()}", a.Name, a.AccountNumber)));

    /// <summary>Konta bankowe z Wydatków - sama nazwa, a przy powtórzonej tak samo: końcówka numeru rachunku albo kolejny numer.</summary>
    public static Dictionary<Guid, string> For(IEnumerable<BankAccount> accounts) =>
        Distinct(accounts.OrderBy(a => a.CreatedAtUtc).Select(a => (a.Id, a.Name, a.Name, a.AccountNumber)));

    private static Dictionary<Guid, string> Distinct(IEnumerable<(Guid Id, string Label, string Name, string? Number)> accounts)
    {
        var list = accounts.ToList();
        var labels = list.ToDictionary(a => a.Id, a => a.Label);
        foreach (var group in list.GroupBy(a => labels[a.Id]).Where(g => g.Count() > 1).Select(g => g.ToList()))
        {
            // Końcówka numeru tylko wtedy, gdy rozróżnia konta grupy i nie powtarza nazwy (np. numer „U15” w nazwie „IB U15”).
            var tails = group.Select(a => Tail(a.Number)).ToList();
            if (tails.All(t => t is not null) && tails.Distinct().Count() == group.Count
                && group.Zip(tails).All(p => !p.First.Name.Contains(p.Second!.TrimStart('…'), StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var (account, tail) in group.Zip(tails))
                {
                    labels[account.Id] += $" · {tail}";
                }
            }
        }

        foreach (var group in list.GroupBy(a => labels[a.Id]).Where(g => g.Count() > 1))
        {
            var index = 1;
            foreach (var account in group.Skip(1))
            {
                labels[account.Id] += $" ({++index})";
            }
        }

        return labels;

        static string? Tail(string? number) =>
            string.IsNullOrWhiteSpace(number) ? null : number.Trim() is var n && n.Length <= 4 ? n : $"…{n[^4..]}";
    }
}
