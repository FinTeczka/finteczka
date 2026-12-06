using FinTeczka.Domain.NetWorth;

namespace FinTeczka.Domain.Tests;

/// <summary>Harmonogram kredytu, nadpłaty i zmiany oprocentowania (Opis.txt pkt 56).</summary>
public class LoanCalculatorTests
{
    private static readonly Loan Mortgage = new()
    {
        Name = "Hipoteka", Kind = LoanKind.Mortgage, Principal = 300_000m, StartDate = new DateOnly(2026, 1, 1), FirstInstallment = new DateOnly(2026, 2, 1),
        Installments = 360, RatePercent = 6m, Installment = InstallmentKind.Equal,
    };

    [Fact]
    public void Equal_installments_follow_the_annuity_formula_with_interest_for_actual_days()
    {
        var schedule = LoanCalculator.Schedule(Mortgage);

        // 300 000 zł na 30 lat przy 6%: rata 1 798,65 zł; odsetki pierwszej raty za 31 dni stycznia.
        Assert.Equal(1_798.65m, LoanCalculator.Annuity(300_000m, 0.06m, 360));
        var first = schedule.Installments[0];
        Assert.Equal((1, new DateOnly(2026, 2, 1), 1_798.65m, 1_528.77m, 269.88m, 299_730.12m),
            (first.Number, first.Date, first.Payment, first.Interest, first.Principal, first.Balance));
        Assert.Equal((360, new DateOnly(2056, 1, 1), 0m), (schedule.Installments.Count, schedule.EndDate, schedule.Installments[^1].Balance));
        Assert.Equal(300_000m, schedule.Installments.Sum(i => i.Principal));
        // Suma odsetek blisko wyniku ze wzoru (360 × rata − kapitał = 347 514 zł) - różnicę robią rzeczywiste dni w miesiącach.
        Assert.InRange(schedule.TotalInterest, 344_000m, 352_000m);
        Assert.All(schedule.Installments.Take(359), i => Assert.Equal(1_798.65m, i.Payment));

        // Kapitał na dzień: przed uruchomieniem zero, potem maleje z każdą ratą.
        Assert.Equal((0m, 300_000m, 300_000m, 299_730.12m),
            (schedule.BalanceOn(new DateOnly(2025, 12, 31)), schedule.BalanceOn(new DateOnly(2026, 1, 1)), schedule.BalanceOn(new DateOnly(2026, 1, 31)),
                schedule.BalanceOn(new DateOnly(2026, 2, 1))));
        Assert.Equal(schedule.Installments[11], schedule.NextInstallment(new DateOnly(2026, 12, 15)));
    }

    [Fact]
    public void Decreasing_installments_repay_the_same_principal_each_month_and_a_loan_without_interest_is_split_evenly()
    {
        var decreasing = LoanCalculator.Schedule(Mortgage with { Principal = 120_000m, Installments = 120, Installment = InstallmentKind.Decreasing });
        Assert.Equal((1_000m, 611.51m, 1_611.51m), (decreasing.Installments[0].Principal, decreasing.Installments[0].Interest, decreasing.Installments[0].Payment));
        Assert.Equal((120, 0m), (decreasing.Installments.Count, decreasing.Installments[^1].Balance));
        Assert.True(decreasing.Installments[0].Payment > decreasing.Installments[60].Payment);

        var free = LoanCalculator.Schedule(Mortgage with { Principal = 12_000m, Installments = 12, RatePercent = 0m });
        Assert.All(free.Installments, i => Assert.Equal((1_000m, 0m), (i.Payment, i.Interest)));
        Assert.Equal(12, free.Installments.Count);
    }

    [Fact]
    public void Rate_change_recalculates_the_installment_for_the_remaining_term()
    {
        var schedule = LoanCalculator.Schedule(Mortgage with { Events = [new LoanEvent(new DateOnly(2027, 1, 15), LoanEventKind.RateChange, 8m)] });

        var before = schedule.Installments[11]; // rata 12 z 01.01.2027 - jeszcze po staremu
        var after = schedule.Installments[12];
        Assert.Equal(1_798.65m, before.Payment);
        // Nowa rata z kapitału po 12 ratach na pozostałe 348 rat przy 8%; odsetki raty 13: 14 dni po 6% i 17 dni po 8%.
        Assert.Equal(LoanCalculator.Annuity(before.Balance, 0.08m, 348), after.Payment);
        Assert.Equal(Math.Round(before.Balance * 0.06m * 14 / 365 + before.Balance * 0.08m * 17 / 365, 2), after.Interest);
        Assert.Equal((360, 0m), (schedule.Installments.Count, schedule.Installments[^1].Balance));
    }

    [Fact]
    public void Overpayment_shortens_the_term_or_lowers_the_installment()
    {
        var day = new DateOnly(2027, 1, 1); // dzień 12. raty
        var plain = LoanCalculator.Schedule(Mortgage);
        var shorter = LoanCalculator.Schedule(Mortgage with { Events = [new LoanEvent(day, LoanEventKind.Overpayment, 50_000m)] });
        var lower = LoanCalculator.Schedule(Mortgage with { Events = [new LoanEvent(day, LoanEventKind.Overpayment, 50_000m, OverpaymentEffect.LowerInstallment)] });

        // Krótszy okres: rata bez zmian, mniej rat i odsetek; kapitał spada o nadpłatę w jej dniu.
        Assert.Equal(1_798.65m, shorter.Installments[12].Payment);
        Assert.True(shorter.Installments.Count < 300 && shorter.Installments[^1].Balance == 0m);
        Assert.True(shorter.TotalInterest < plain.TotalInterest - 100_000m);
        Assert.Equal(plain.BalanceOn(day) - 50_000m, shorter.BalanceOn(day));
        // Niższa rata: tyle samo rat; rata z dnia nadpłaty jeszcze po staremu, następna przeliczona z mniejszego kapitału na pozostałe 348 rat.
        Assert.Equal(360, lower.Installments.Count);
        Assert.Equal(1_798.65m, lower.Installments[11].Payment);
        Assert.Equal(LoanCalculator.Annuity(lower.Installments[11].Balance - 50_000m, 0.06m, 348), lower.Installments[12].Payment);
        Assert.True(lower.Installments[12].Payment < 1_798.65m - 250m);
        Assert.True(lower.TotalInterest < plain.TotalInterest && lower.TotalInterest > shorter.TotalInterest);

        // Nadpłata całego kapitału kończy kredyt; raty malejące skracają się o tyle rat, ile kapitału ubyło.
        var repaid = LoanCalculator.Schedule(Mortgage with { Events = [new LoanEvent(new DateOnly(2026, 3, 15), LoanEventKind.Overpayment, 1_000_000m)] });
        Assert.Equal((2, 0m), (repaid.Installments.Count, repaid.BalanceOn(new DateOnly(2026, 3, 15))));
        var decreasing = LoanCalculator.Schedule(Mortgage with
        {
            Principal = 120_000m, Installments = 120, Installment = InstallmentKind.Decreasing,
            Events = [new LoanEvent(new DateOnly(2026, 6, 15), LoanEventKind.Overpayment, 20_000m)],
        });
        Assert.Equal((100, 1_000m, 0m), (decreasing.Installments.Count, decreasing.Installments[10].Principal, decreasing.Installments[^1].Balance));
    }

    [Fact]
    public void Simulation_compares_the_schedule_with_and_without_an_overpayment()
    {
        var from = new DateOnly(2027, 1, 10);
        var oneTime = LoanCalculator.Simulate(Mortgage, from, 50_000m, 0m, OverpaymentEffect.ShortenTerm);
        Assert.True(oneTime.InterestSaved > 100_000m && oneTime.InstallmentsSaved > 60);
        Assert.Equal((1_798.65m, 1_798.65m), (oneTime.CurrentPayment, oneTime.NewPayment));

        // Co miesiąc 500 zł więcej - jeszcze krócej; z niższą ratą okres zostaje, a rata spada.
        var monthly = LoanCalculator.Simulate(Mortgage, from, 0m, 500m, OverpaymentEffect.ShortenTerm);
        Assert.True(monthly.InstallmentsSaved > 100 && monthly.InterestSaved > 120_000m);
        var lower = LoanCalculator.Simulate(Mortgage, from, 50_000m, 0m, OverpaymentEffect.LowerInstallment);
        Assert.Equal(0, lower.InstallmentsSaved);
        Assert.True(lower.NewPayment < lower.CurrentPayment - 250m && lower.InterestSaved > 0m);
    }
}
