namespace FinTeczka.Domain.Portfolio;

/// <summary>
/// Harmonogram podatku od zysków kapitałowych (PIT-38 i IKZE) na potrzeby stóp zwrotu po podatku (<see cref="RealReturnCalculator"/>).
/// Wersja Podstawowa bez modułu Plus pozostawia harmonogram jako null; moduł FinTeczka Plus dostarcza pełną implementację.
/// </summary>
public interface ITaxSchedule
{
    bool HasTax { get; }
    bool HasTaxableAccounts { get; }
    bool HasIkze { get; }
    bool HasIkzeRelief { get; }
    IReadOnlyList<int> IkzeYearsOverLimit { get; }
    decimal Liability(DateOnly date);
    decimal IkzeTax(DateOnly date);
    decimal IkzeReliefDue(DateOnly date);
    IReadOnlyList<(DateOnly Date, decimal Amount)> Payments(DateOnly after, DateOnly until);
}
