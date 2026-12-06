namespace FinTeczka.Domain.Portfolio;

/// <summary>Wewnętrzna stopa zwrotu dla nieregularnych przepływów (MWR, jak XIRR w Excelu).</summary>
public static class Xirr
{
    /// <summary>Długość okresu (w dniach), od której stopę podaje się w skali roku - tak samo jak CAGR.</summary>
    public const int YearDays = 365;

    /// <summary>Okres krótszy niż rok - stopa roczna byłaby ekstrapolacją.</summary>
    public static bool IsShortPeriod(int days) => days > 0 && days < YearDays;

    /// <summary>
    /// Stopa do pokazania użytkownikowi. XIRR jest roczny z definicji, więc w okresie krótszym niż rok ekstrapoluje wynik (+5% w dwa miesiące
    /// to ok. +34% „rocznie”) - taki okres dostaje stopę za sam okres: (1 + r)^(dni / 365) - 1. Od roku wzwyż stopa roczna bez zmian.
    /// </summary>
    public static double? ForPeriod(double? annual, int days) =>
        annual is not { } r || !IsShortPeriod(days) ? annual : 1 + r <= 0 ? -1 : Math.Pow(1 + r, days / (double)YearDays) - 1;

    /// <param name="flows">Przepływy z perspektywy inwestora: wpłaty ujemne, wypłaty i wartość końcowa dodatnie.</param>
    /// <returns>Roczna stopa zwrotu (0.1 = 10%) lub null, gdy nie da się jej wyznaczyć.</returns>
    public static double? Calculate(IReadOnlyList<(DateOnly Date, decimal Amount)> flows)
    {
        var list = flows.Where(f => f.Amount != 0).OrderBy(f => f.Date).ToList();
        if (list.Count < 2 || !list.Any(f => f.Amount > 0) || !list.Any(f => f.Amount < 0))
        {
            return null;
        }

        var t0 = list[0].Date.DayNumber;
        var points = list.Select(f => ((f.Date.DayNumber - t0) / 365.0, (double)f.Amount)).ToArray();

        double Npv(double rate) => points.Sum(p => p.Item2 / Math.Pow(1 + rate, p.Item1));
        double Derivative(double rate) => points.Sum(p => -p.Item1 * p.Item2 / Math.Pow(1 + rate, p.Item1 + 1));

        // Newton-Raphson
        var r = 0.1;
        for (var i = 0; i < 100; i++)
        {
            var f = Npv(r);
            var d = Derivative(r);
            if (Math.Abs(d) < 1e-12)
            {
                break;
            }

            var next = r - f / d;
            if (double.IsNaN(next) || double.IsInfinity(next) || next <= -0.999999)
            {
                break;
            }

            if (Math.Abs(next - r) < 1e-10)
            {
                return next;
            }

            r = next;
        }

        // Bisekcja jako zabezpieczenie
        double lo = -0.9999, hi = 10;
        double flo = Npv(lo), fhi = Npv(hi);
        if (double.IsNaN(flo) || double.IsNaN(fhi) || Math.Sign(flo) == Math.Sign(fhi))
        {
            return null;
        }

        for (var i = 0; i < 300; i++)
        {
            var mid = (lo + hi) / 2;
            var fm = Npv(mid);
            if (Math.Abs(fm) < 1e-9 || hi - lo < 1e-12)
            {
                return mid;
            }

            if (Math.Sign(fm) == Math.Sign(flo))
            {
                lo = mid;
                flo = fm;
            }
            else
            {
                hi = mid;
            }
        }

        return (lo + hi) / 2;
    }
}
