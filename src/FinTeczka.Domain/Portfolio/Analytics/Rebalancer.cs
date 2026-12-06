using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Portfolio.Analytics;

/// <summary>Klasy aktywów docelowej struktury portfela: rodzaje walorów i gotówka - klucz stały (nazwa rodzaju), etykieta do wyświetlenia.</summary>
public static class AllocationClasses
{
    public const string Cash = "Cash";

    /// <summary>Klasy do wyboru w docelowej strukturze - rodzaje walorów, które można mieć w portfelu, i gotówka.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        Key(InstrumentType.Stock), Key(InstrumentType.Etf), Key(InstrumentType.TreasuryBond), Key(InstrumentType.Bond), Key(InstrumentType.Fund),
        Key(InstrumentType.Commodity), Key(InstrumentType.Crypto), Key(InstrumentType.Other), Cash,
    ];

    /// <summary>
    /// Klasy, na które można rozłożyć fundusz albo ETF (Opis.txt pkt 66): to, co fundusz ma w środku - akcje, obligacje, surowce, kryptowaluty,
    /// gotówka albo inne.
    /// </summary>
    public static readonly IReadOnlyList<string> Components =
    [
        Key(InstrumentType.Stock), Key(InstrumentType.Bond), Key(InstrumentType.Commodity), Key(InstrumentType.Crypto), Key(InstrumentType.Other), Cash,
    ];

    /// <summary>Walor, któremu można podać skład: ETF albo fundusz.</summary>
    public static bool CanSplit(InstrumentType type) => type is InstrumentType.Etf or InstrumentType.Fund;

    public static string Key(InstrumentType type) => type.ToString();

    public static string Label(string key) => Enum.TryParse<InstrumentType>(key, out var type) && Enum.IsDefined(type) ? type.DisplayName() : "Gotówka";
}

/// <summary>Partia pozycji w kolejności FIFO: wartość dziś i koszt nabycia w złotych.</summary>
public sealed record RebalanceLot(decimal ValuePln, decimal CostPln);

/// <summary>Pozycja na jednym koncie do rebalansowania.</summary>
/// <param name="Taxable">Sprzedaż podlega podatkowi (konto zwykłe) - IKE, IKZE, PPK i podobne nie.</param>
public sealed record RebalanceHolding(string Symbol, string Account, string Class, decimal ValuePln, bool Taxable, IReadOnlyList<RebalanceLot> Lots)
{
    public decimal CostPln => Lots.Sum(l => l.CostPln);

    /// <summary>
    /// Skład funduszu albo ETF-u: klasa składnika → procent (razem 100). Z podanym składem wartość pozycji liczy się do klas składników
    /// (np. ETF na akcje i obligacje - do akcji i do obligacji), a nie do klasy „ETF”.
    /// </summary>
    public IReadOnlyDictionary<string, decimal>? Composition { get; init; }

    /// <summary>Walor pozycji - do linku przy symbolu.</summary>
    public Guid? InstrumentId { get; init; }

    /// <summary>Wartość pozycji w podziale na klasy: bez składu - cała w klasie rodzaju waloru.</summary>
    public IEnumerable<(string Class, decimal ValuePln)> Parts => Composition is { Count: > 0 } composition && composition.Values.Sum() > 0
        ? composition.Where(c => c.Value > 0).Select(c => (c.Key, ValuePln * c.Value / composition.Values.Sum()))
        : [(Class, ValuePln)];

    /// <summary>Klasa, do której pozycja należy przy podpowiedziach sprzedaży: przy podanym składzie - składnik o największym udziale.</summary>
    public string MainClass => Composition is { Count: > 0 } composition && composition.Values.Sum() > 0 ? composition.MaxBy(c => c.Value).Key : Class;
}

/// <summary>Klasa aktywów w planie: wartość i udział dziś, cel i kwota do kupienia (dodatnia) albo sprzedania (ujemna).</summary>
/// <param name="TargetPercent">Cel udziału wśród klas z planu; null - klasa poza planem (zostaje bez zmian).</param>
public sealed record RebalanceLine(string Class, decimal ValuePln, decimal SharePercent, decimal? TargetPercent, decimal TradePln)
{
    /// <summary>Część wartości klasy trzymana przez fundusze i ETF-y z podanym składem - w strukturze nadal widać, że to fundusze.</summary>
    public decimal ViaFundsPln { get; init; }

    /// <summary>Odchylenie od celu w punktach procentowych (dodatnie - za dużo).</summary>
    public decimal? DeviationPoints => TargetPercent is { } target ? SharePercent - target : null;
}

/// <summary>Podpowiedź sprzedaży: ile z pozycji i jaki wynik zrealizuje (partie od najstarszej).</summary>
public sealed record RebalanceSale(string Symbol, string Account, string Class, decimal AmountPln, decimal GainPln, bool Taxable)
{
    /// <summary>Walor pozycji - do linku przy symbolu.</summary>
    public Guid? InstrumentId { get; init; }
}

/// <param name="ManagedPln">Wartość klas objętych planem po dopłacie - od niej liczą się cele.</param>
public sealed record RebalancePlan(IReadOnlyList<RebalanceLine> Lines, decimal ManagedPln, decimal Contribution, bool WithSales, IReadOnlyList<RebalanceSale> Sales)
{
    /// <summary>Wynik ze sprzedaży na kontach opodatkowanych (straty pomniejszają zyski).</summary>
    public decimal TaxableGainPln => Sales.Where(s => s.Taxable).Sum(s => s.GainPln);

    /// <summary>Szacunek podatku od sprzedaży: 19% dodatniego wyniku z kont opodatkowanych.</summary>
    public decimal TaxPln => MoneyMath.Round2(Math.Max(0m, TaxableGainPln) * Rebalancer.TaxRate);

    /// <summary>Największe odchylenie od celu w punktach procentowych - czy rebalansowanie w ogóle jest potrzebne.</summary>
    public decimal MaxDeviationPoints => Lines.Select(l => Math.Abs(l.DeviationPoints ?? 0m)).DefaultIfEmpty(0m).Max();
}

/// <summary>
/// Rebalansowanie portfela do docelowych udziałów klas aktywów (Opis.txt pkt 57). Cele dotyczą klas z planu - pozostałe zostają bez zmian.
/// Bez sprzedaży: dopłata i nadwyżka gotówki idą na klasy poniżej celu, proporcjonalnie do braków. Ze sprzedażą: każda klasa dokładnie do celu,
/// a sprzedaż zaczyna się od pozycji o najniższym podatku (strata, konto bez podatku, najmniejszy zysk), partiami od najstarszej (FIFO).
/// </summary>
public static class Rebalancer
{
    public const decimal TaxRate = 0.19m;

    public static RebalancePlan Plan(IReadOnlyCollection<RebalanceHolding> holdings, decimal cashPln, IReadOnlyDictionary<string, decimal> targets,
        decimal contribution, bool withSales)
    {
        // Fundusze i ETF-y z podanym składem liczą się do klas składników (Opis.txt pkt 66).
        var current = holdings.SelectMany(h => h.Parts).GroupBy(p => p.Class).ToDictionary(g => g.Key, g => g.Sum(p => p.ValuePln));
        var viaFunds = holdings.Where(h => h.Composition is { Count: > 0 }).SelectMany(h => h.Parts).GroupBy(p => p.Class).ToDictionary(g => g.Key, g => g.Sum(p => p.ValuePln));
        if (current.TryGetValue(AllocationClasses.Cash, out var fundCash))
        {
            cashPln += fundCash; // gotówka w funduszach razem z gotówką na kontach
        }

        if (cashPln != 0 || targets.ContainsKey(AllocationClasses.Cash))
        {
            current[AllocationClasses.Cash] = cashPln;
        }

        var total = current.Values.Sum();
        var targetSum = targets.Values.Sum();
        var managed = current.Where(c => targets.ContainsKey(c.Key)).Sum(c => c.Value) + contribution;
        decimal Desired(string key) => targetSum > 0 ? managed * targets[key] / targetSum : 0m;
        decimal Current(string key) => current.GetValueOrDefault(key);

        var trades = new Dictionary<string, decimal>();
        if (withSales)
        {
            foreach (var key in targets.Keys)
            {
                trades[key] = MoneyMath.Round2(Desired(key) - Current(key));
            }
        }
        else
        {
            // Do podziału: dopłata i gotówka ponad swój cel; każda klasa poniżej celu dostaje część proporcjonalną do braku.
            var excessCash = targets.ContainsKey(AllocationClasses.Cash) ? Math.Max(0m, Current(AllocationClasses.Cash) - Desired(AllocationClasses.Cash)) : 0m;
            var deficits = targets.Keys.ToDictionary(k => k, k => Math.Max(0m, Desired(k) - Current(k)));
            var missing = deficits.Values.Sum();
            var spend = Math.Min(contribution + excessCash, missing);
            foreach (var key in targets.Keys)
            {
                trades[key] = missing > 0 ? MoneyMath.Round2(spend * deficits[key] / missing) : 0m;
            }

            if (excessCash > 0)
            {
                trades[AllocationClasses.Cash] = -MoneyMath.Round2(Math.Max(0m, spend - contribution));
            }
        }

        var lines = targets.Keys.Concat(current.Keys.Where(k => !targets.ContainsKey(k)).OrderByDescending(Current))
            .Select(key => new RebalanceLine(key, Current(key), total > 0 ? Current(key) / total * 100m : 0m,
                targets.ContainsKey(key) && targetSum > 0 ? targets[key] / targetSum * 100m : null, trades.GetValueOrDefault(key))
            {
                ViaFundsPln = MoneyMath.Round2(viaFunds.GetValueOrDefault(key)),
            })
            .ToList();
        // Do sprzedaży w klasie kandydują pozycje, których jest ona głównym składnikiem (fundusz mieszany - według największego udziału).
        var sales = withSales
            ? trades.Where(t => t.Value < 0 && t.Key != AllocationClasses.Cash).SelectMany(t => Sales(holdings.Where(h => h.MainClass == t.Key), -t.Value)).ToList()
            : [];
        return new RebalancePlan(lines, managed, contribution, withSales, sales);
    }

    /// <summary>Sprzedaż kwoty z pozycji klasy - od najtańszej podatkowo; z pozycji schodzą partie od najstarszej.</summary>
    private static IEnumerable<RebalanceSale> Sales(IEnumerable<RebalanceHolding> holdings, decimal amount)
    {
        // Podatek na złotówkę sprzedaży: konto bez podatku - zero; strata na koncie zwykłym - ujemny (obniża podatek od innych sprzedaży).
        foreach (var holding in holdings.Where(h => h.ValuePln > 0).OrderBy(h => h.Taxable ? (h.ValuePln - h.CostPln) / h.ValuePln : 0m).ThenByDescending(h => h.ValuePln))
        {
            if (amount < 0.01m)
            {
                yield break;
            }

            var sold = Math.Min(amount, holding.ValuePln);
            var (left, cost) = (sold, 0m);
            foreach (var lot in holding.Lots.Where(l => l.ValuePln > 0))
            {
                var part = Math.Min(left, lot.ValuePln);
                cost += lot.CostPln * part / lot.ValuePln;
                left -= part;
                if (left <= 0)
                {
                    break;
                }
            }

            amount -= sold;
            yield return new RebalanceSale(holding.Symbol, holding.Account, holding.MainClass, MoneyMath.Round2(sold), MoneyMath.Round2(sold - cost), holding.Taxable)
            {
                InstrumentId = holding.InstrumentId,
            };
        }
    }
}
