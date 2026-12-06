namespace FinTeczka.Domain.Bonds;

/// <summary>Parametry wyceny jednej obligacji.</summary>
/// <param name="Type">Typ obligacji.</param>
/// <param name="FirstPeriodRate">Stopa 1. okresu odsetkowego w % (np. 6.55).</param>
/// <param name="Margin">Marża od 2. okresu w % (np. 1.50); ignorowana dla obligacji stałoprocentowych.</param>
/// <param name="Nominal">Wartość nominalna jednej obligacji (domyślnie 100 zł).</param>
public sealed record TreasuryBondParameters(
    TreasuryBondType Type,
    decimal FirstPeriodRate,
    decimal Margin,
    decimal Nominal = 100m);

/// <summary>Okres odsetkowy z ustaloną stopą.</summary>
/// <param name="RatePercent">Oprocentowanie w skali roku, w % (za 3-miesięczny okres OTS nalicza się 3/12 tej stopy).</param>
public sealed record BondInterestPeriod(
    int Number,
    DateOnly Start,
    DateOnly End,
    int Days,
    decimal RatePercent,
    int? CpiYear,
    int? CpiMonth,
    decimal? CpiIndex,
    bool IsRateEstimated);

/// <summary>Wypłacony kupon (COI) - wartość na jedną obligację.</summary>
public sealed record BondCoupon(int PeriodNumber, DateOnly PaymentDate, decimal Amount);

/// <summary>Wycena jednej obligacji na dzień.</summary>
/// <param name="Type">Rodzaj obligacji - od niego zależy m.in. opłata za przedterminowy wykup (<see cref="TreasuryBondDefinition.EarlyRedemptionFeeCharged"/>).</param>
/// <param name="Value">Wartość obligacji (nominał + narosłe, niewypłacone odsetki), zaokrąglona do grosza.</param>
/// <param name="AccruedInterest">Odsetki narosłe i niewypłacone na dany dzień.</param>
/// <param name="NextPeriodStart">Początek kolejnego okresu, jeśli jego stopa jest już znana (CPI opublikowany).</param>
public sealed record BondValuation(
    TreasuryBondType Type,
    DateOnly Date,
    DateOnly PurchaseDate,
    DateOnly MaturityDate,
    decimal Nominal,
    decimal Value,
    decimal AccruedInterest,
    int CurrentPeriod,
    decimal CurrentRatePercent,
    bool IsMatured,
    IReadOnlyList<BondInterestPeriod> Periods,
    IReadOnlyList<BondCoupon> PaidCoupons,
    IReadOnlyList<string> Warnings,
    DateOnly? NextPeriodStart = null,
    decimal? NextPeriodRatePercent = null)
{
    public decimal TotalCouponsPaid => PaidCoupons.Sum(c => c.Amount);
}

/// <summary>Symulacja wykupu (przedterminowego lub w terminie) pakietu obligacji.</summary>
public sealed record BondRedemptionQuote(
    decimal Quantity,
    decimal GrossValue,
    decimal Interest,
    decimal Fee,
    decimal TaxableIncome,
    decimal Tax,
    decimal NetProceeds,
    bool IsEarly);
