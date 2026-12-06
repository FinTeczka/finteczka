namespace FinTeczka.Domain.Tax;

/// <summary>Roczne limity wpłat na IKE/IKZE (obwieszczenia MRPiPS).</summary>
public static class RetirementAccountLimits
{
    private static readonly Dictionary<int, (decimal Ike, decimal Ikze, decimal IkzeSelfEmployed)> Limits = new()
    {
        [2023] = (20_805m, 8_322m, 12_483m),
        [2024] = (23_472m, 9_388.80m, 14_083.20m),
        [2025] = (26_019m, 10_407.60m, 15_611.40m),
        [2026] = (28_260m, 11_304m, 16_956m),
    };

    /// <summary>Limity wpłat na IKZE sprzed powyższej tabeli (od 2012 r.; od 2021 r. wyższy dla prowadzących działalność).</summary>
    private static readonly Dictionary<int, (decimal Ikze, decimal IkzeSelfEmployed)> IkzeHistory = new()
    {
        [2012] = (4_030.80m, 4_030.80m),
        [2013] = (4_231.20m, 4_231.20m),
        [2014] = (4_495.20m, 4_495.20m),
        [2015] = (4_750.80m, 4_750.80m),
        [2016] = (4_866.00m, 4_866.00m),
        [2017] = (5_115.60m, 5_115.60m),
        [2018] = (5_331.60m, 5_331.60m),
        [2019] = (5_718.00m, 5_718.00m),
        [2020] = (6_272.40m, 6_272.40m),
        [2021] = (6_310.80m, 9_466.20m),
        [2022] = (7_106.40m, 10_659.60m),
    };

    /// <summary>
    /// Najwyższa możliwa wpłata na IKZE w roku (limit dla prowadzących działalność) - górna granica wpłat do ulgi w stopach po podatku:
    /// prawdziwe wpłaty jej nie przekroczą, a większa „wpłata” to zwykle przeniesienie IKZE z innej instytucji, bez ulgi.
    /// </summary>
    public static decimal MaxIkzeContribution(int year) =>
        year < 2012 ? 0 : IkzeHistory.TryGetValue(year, out var history) ? history.IkzeSelfEmployed : For(year).IkzeSelfEmployed;

    /// <summary>Limit dla roku; dla lat bez obwieszczenia - ostatni znany (limit nie może spaść r/r).</summary>
    public static (decimal Ike, decimal Ikze, decimal IkzeSelfEmployed, bool IsKnown) For(int year)
    {
        if (Limits.TryGetValue(year, out var l))
        {
            return (l.Ike, l.Ikze, l.IkzeSelfEmployed, true);
        }

        var last = Limits.Where(kv => kv.Key < year).OrderByDescending(kv => kv.Key).Select(kv => kv.Value).FirstOrDefault();
        return (last.Ike, last.Ikze, last.IkzeSelfEmployed, false);
    }
}
