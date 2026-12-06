using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.NetWorth;

/// <summary>
/// Harmonogram kredytu: odsetki za rzeczywistą liczbę dni między ratami (rok 365 dni) od kapitału pozostałego do spłaty, rata równa ze wzoru
/// annuitetowego albo malejąca ze stałą częścią kapitałową. Zmiana oprocentowania przelicza ratę na pozostały okres; nadpłata zmniejsza kapitał
/// w swoim dniu (w dniu raty - po niej) i skraca okres (rata bez zmian) albo obniża ratę (okres bez zmian). Przybliżenie harmonogramu banku -
/// bank może liczyć dni i zaokrąglenia nieco inaczej.
/// </summary>
public static class LoanCalculator
{
    public const int MaxInstallments = 600;

    public static LoanSchedule Schedule(Loan loan)
    {
        var rows = new List<LoanInstallment>();
        var balances = new List<(DateOnly, decimal)>();
        var events = loan.Events.Where(e => e.Date >= loan.StartDate).OrderBy(e => e.Date).ThenBy(e => e.Kind).ToList();
        var next = 0;
        var balance = loan.Principal;
        var rate = loan.RatePercent / 100m;
        // Rata, do której kredyt ma być spłacony - nadpłata skracająca okres przesuwa ją bliżej.
        var lastPlanned = loan.Installments;
        var payment = Annuity(balance, rate, lastPlanned);
        var principalPart = lastPlanned > 0 ? MoneyMath.Round2(balance / lastPlanned) : balance;
        var previous = loan.StartDate;
        for (var number = 1; number <= MaxInstallments && balance > 0.004m; number++)
        {
            var date = loan.FirstInstallment.AddMonths(number - 1);
            var interest = 0m;
            var recalculate = false;
            // Zdarzenia sprzed dnia raty; te z dnia raty (np. nadpłata razem z ratą) działają po niej - bank księguje najpierw ratę.
            for (; next < events.Count && events[next].Date < date; next++)
            {
                var change = events[next];
                interest += Interest(balance, rate, previous, change.Date);
                previous = change.Date > previous ? change.Date : previous;
                if (change.Kind == LoanEventKind.RateChange)
                {
                    rate = change.Value / 100m;
                    recalculate = true;
                    continue;
                }

                balance -= Math.Min(change.Value, balance);
                balances.Add((change.Date, balance));
                var remaining = Math.Max(1, lastPlanned - number + 1);
                if (change.Effect == OverpaymentEffect.LowerInstallment)
                {
                    recalculate = true;
                }
                else
                {
                    // Krótszy okres: tyle rat, ile trzeba przy dotychczasowej racie (części kapitałowej).
                    lastPlanned = number - 1 + Math.Min(remaining, loan.Installment == InstallmentKind.Equal
                        ? InstallmentsNeeded(balance, rate, payment)
                        : principalPart > 0 ? (int)Math.Ceiling(balance / principalPart) : remaining);
                }
            }

            if (balance <= 0.004m)
            {
                break;
            }

            interest = MoneyMath.Round2(interest + Interest(balance, rate, previous, date));
            var left = Math.Max(1, lastPlanned - number + 1);
            if (recalculate)
            {
                payment = Annuity(balance, rate, left);
                principalPart = MoneyMath.Round2(balance / left);
            }

            // Ostatnia rata spłaca resztę kapitału (różnice zaokrągleń i dni).
            var principal = number >= lastPlanned ? balance
                : loan.Installment == InstallmentKind.Equal ? Math.Clamp(payment - interest, 0m, balance)
                : Math.Min(principalPart, balance);
            balance -= principal;
            rows.Add(new LoanInstallment(number, date, principal + interest, interest, principal, balance));
            balances.Add((date, balance));
            previous = date;
        }

        return new LoanSchedule(loan, rows, balances);
    }

    /// <summary>
    /// Symulacja nadpłaty od podanego dnia: jednorazowa i/albo comiesięczna (w dniu każdej kolejnej raty), z wybranym skutkiem - wobec
    /// harmonogramu bez niej.
    /// </summary>
    public static LoanSimulation Simulate(Loan loan, DateOnly from, decimal oneTime, decimal monthly, OverpaymentEffect effect)
    {
        var current = Schedule(loan);
        var extra = new List<LoanEvent>();
        if (oneTime > 0)
        {
            extra.Add(new LoanEvent(from, LoanEventKind.Overpayment, oneTime, effect));
        }

        if (monthly > 0)
        {
            extra.AddRange(current.Installments.Where(i => i.Date >= from).Select(i => new LoanEvent(i.Date, LoanEventKind.Overpayment, monthly, effect)));
        }

        return new LoanSimulation(current, Schedule(loan with { Events = [.. loan.Events, .. extra] }), from);
    }

    /// <summary>Rata równa: kapitał × r / (1 − (1 + r)^−n), r - oprocentowanie miesięczne; bez oprocentowania - kapitał / n.</summary>
    public static decimal Annuity(decimal balance, decimal annualRate, int installments)
    {
        if (installments <= 0 || balance <= 0)
        {
            return balance;
        }

        var r = (double)annualRate / 12;
        return r <= 0 ? MoneyMath.Round2(balance / installments) : MoneyMath.Round2((decimal)((double)balance * r / (1 - Math.Pow(1 + r, -installments))));
    }

    /// <summary>Liczba rat potrzebnych do spłaty kapitału przy danej racie równej (co najmniej jedna).</summary>
    private static int InstallmentsNeeded(decimal balance, decimal annualRate, decimal payment)
    {
        var r = (double)annualRate / 12;
        if (payment <= 0)
        {
            return MaxInstallments;
        }

        if (r <= 0)
        {
            return Math.Max(1, (int)Math.Ceiling(balance / payment));
        }

        var ratio = (double)balance * r / (double)payment;
        // Rata nie pokrywa nawet odsetek - bez końca; ograniczenie harmonogramu.
        return ratio >= 1 ? MaxInstallments : Math.Max(1, (int)Math.Ceiling(-Math.Log(1 - ratio) / Math.Log(1 + r) - 1e-9));
    }

    private static decimal Interest(decimal balance, decimal annualRate, DateOnly from, DateOnly to) =>
        to > from ? balance * annualRate * (to.DayNumber - from.DayNumber) / 365m : 0m;
}
