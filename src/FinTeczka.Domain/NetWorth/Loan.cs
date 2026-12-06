namespace FinTeczka.Domain.NetWorth;

public enum LoanKind
{
    Mortgage = 0,
    Cash = 1,
    Car = 2,
    Other = 3,
}

/// <summary>Raty równe (annuitetowe) albo malejące (stała część kapitałowa).</summary>
public enum InstallmentKind
{
    Equal = 0,
    Decreasing = 1,
}

public enum LoanEventKind
{
    /// <summary>Nowe oprocentowanie roczne w % od tego dnia.</summary>
    RateChange = 0,
    /// <summary>Nadpłata kapitału w złotych.</summary>
    Overpayment = 1,
}

/// <summary>Skutek nadpłaty: krótszy okres przy tej samej racie albo niższa rata przy tym samym okresie.</summary>
public enum OverpaymentEffect
{
    ShortenTerm = 0,
    LowerInstallment = 1,
}

public static class LoanExtensions
{
    public static string DisplayName(this LoanKind kind) => kind switch
    {
        LoanKind.Mortgage => "Kredyt hipoteczny",
        LoanKind.Cash => "Kredyt gotówkowy",
        LoanKind.Car => "Kredyt samochodowy / leasing",
        _ => "Inne zobowiązanie",
    };

    public static string DisplayName(this InstallmentKind kind) => kind == InstallmentKind.Equal ? "raty równe" : "raty malejące";

    public static string DisplayName(this OverpaymentEffect effect) => effect == OverpaymentEffect.ShortenTerm ? "krótszy okres" : "niższa rata";
}

/// <summary>Zdarzenie w trakcie spłaty: zmiana oprocentowania albo nadpłata.</summary>
/// <param name="Value">Nowe oprocentowanie w % albo kwota nadpłaty w złotych.</param>
public sealed record LoanEvent(DateOnly Date, LoanEventKind Kind, decimal Value, OverpaymentEffect Effect = OverpaymentEffect.ShortenTerm);

/// <summary>
/// Kredyt albo pożyczka (Opis.txt pkt 56). Można wpisać od początku umowy albo od dzisiejszego stanu z harmonogramu banku: kapitał do spłaty
/// na dzień <see cref="StartDate"/>, liczba pozostałych rat i bieżące oprocentowanie.
/// </summary>
public sealed record Loan
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public LoanKind Kind { get; init; }
    public string? Lender { get; init; }
    /// <summary>Instytucja z listy użytkownika, która udzieliła kredytu (nazwa w <see cref="Lender"/>); null - nieprzypisana.</summary>
    public Guid? InstitutionId { get; init; }
    /// <summary>Nieruchomość, której dotyczy kredyt (opcjonalnie).</summary>
    public Guid? EstateId { get; init; }
    /// <summary>Kapitał do spłaty na dzień <see cref="StartDate"/>.</summary>
    public decimal Principal { get; init; }
    public DateOnly StartDate { get; init; }
    /// <summary>Dzień pierwszej raty; kolejne co miesiąc w tym samym dniu.</summary>
    public DateOnly FirstInstallment { get; init; }
    /// <summary>Liczba rat od <see cref="FirstInstallment"/>.</summary>
    public int Installments { get; init; }
    /// <summary>Oprocentowanie roczne w % na dzień <see cref="StartDate"/>.</summary>
    public decimal RatePercent { get; init; }
    public InstallmentKind Installment { get; init; }
    public IReadOnlyList<LoanEvent> Events { get; init; } = [];
    public string? Notes { get; init; }

    /// <summary>Oprocentowanie obowiązujące w danym dniu: z ostatniej zmiany do tego dnia albo początkowe.</summary>
    public decimal RateOn(DateOnly date) =>
        Events.Where(e => e.Kind == LoanEventKind.RateChange && e.Date <= date).OrderBy(e => e.Date).Select(e => (decimal?)e.Value).LastOrDefault() ?? RatePercent;
}

/// <summary>Rata harmonogramu: płatność, jej część odsetkowa i kapitałowa oraz kapitał pozostały po racie.</summary>
public sealed record LoanInstallment(int Number, DateOnly Date, decimal Payment, decimal Interest, decimal Principal, decimal Balance);

/// <summary>Harmonogram spłaty z nadpłatami: raty, kapitał w czasie i sumy.</summary>
/// <param name="Balances">Kapitał po każdej racie i nadpłacie, kolejno po dacie - do salda na dowolny dzień.</param>
public sealed record LoanSchedule(Loan Loan, IReadOnlyList<LoanInstallment> Installments, IReadOnlyList<(DateOnly Date, decimal Balance)> Balances)
{
    public decimal TotalInterest => Installments.Sum(i => i.Interest);
    public DateOnly EndDate => Installments.Count > 0 ? Installments[^1].Date : Loan.StartDate;

    /// <summary>Kapitał do spłaty na koniec dnia; przed <see cref="Loan.StartDate"/> - zero (zobowiązania jeszcze nie było).</summary>
    public decimal BalanceOn(DateOnly date)
    {
        if (date < Loan.StartDate)
        {
            return 0m;
        }

        var balance = Loan.Principal;
        foreach (var point in Balances)
        {
            if (point.Date > date)
            {
                break;
            }

            balance = point.Balance;
        }

        return balance;
    }

    /// <summary>Najbliższa rata od podanego dnia (włącznie); null - kredyt spłacony.</summary>
    public LoanInstallment? NextInstallment(DateOnly from) => Installments.FirstOrDefault(i => i.Date >= from);

    /// <summary>Odsetki rat od podanego dnia (włącznie) do końca.</summary>
    public decimal InterestFrom(DateOnly from) => Installments.Where(i => i.Date >= from).Sum(i => i.Interest);
}

/// <summary>Wynik symulacji nadpłaty: harmonogram bez niej i z nią.</summary>
public sealed record LoanSimulation(LoanSchedule Current, LoanSchedule WithOverpayment, DateOnly From)
{
    public decimal InterestSaved => Current.InterestFrom(From) - WithOverpayment.InterestFrom(From);
    /// <summary>O ile rat krócej.</summary>
    public int InstallmentsSaved => Current.Installments.Count - WithOverpayment.Installments.Count;
    /// <summary>Rata po nadpłacie: pierwsza zwykła rata po podanym dniu w harmonogramie z nadpłatą.</summary>
    public decimal? NewPayment => WithOverpayment.NextInstallment(From.AddMonths(1))?.Payment;
    public decimal? CurrentPayment => Current.NextInstallment(From.AddMonths(1))?.Payment;
}
