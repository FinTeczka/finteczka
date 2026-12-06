using System.Globalization;
using System.Text.Json;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Tax;

/// <summary>
/// Strata z kapitałów pieniężnych z danego roku (wpisana ręcznie lub wyliczona) wraz z kwotą już odliczoną.
/// </summary>
public class TaxLoss : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public int Year { get; set; }
    public decimal Amount { get; set; }
    /// <summary>Kwota tej straty odliczona już w zeznaniach za kolejne lata (łącznie; przy podziale na lata - suma <see cref="DeductionsByYear"/>).</summary>
    public decimal AlreadyDeducted { get; set; }
    /// <summary>
    /// Odliczenia tej straty w zeznaniach za poszczególne lata: JSON <c>{"rok": kwota}</c> (starsze wersje: „rok=kwota;…”, nadal czytane).
    /// Puste - znana jest tylko łączna kwota <see cref="AlreadyDeducted"/>, traktowana jak odliczona przed każdym liczonym rokiem.
    /// </summary>
    public string? DeductionsByYear { get; set; }
    public string? Note { get; set; }

    /// <summary>Kwota straty, odliczenia i notatka - kluczem portfela właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    public decimal Remaining => Math.Max(0, Amount - AlreadyDeducted);

    public IReadOnlyDictionary<int, decimal> GetDeductions()
    {
        var text = DeductionsByYear?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return new Dictionary<int, decimal>();
        }

        if (text.StartsWith('{'))
        {
            return JsonSerializer.Deserialize<Dictionary<int, decimal>>(text) ?? [];
        }

        // Zapis starszych wersji: „rok=kwota;…” (kultura niezmienna) - zmienia się na JSON przy kolejnym zapisie odliczeń.
        return text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(entry => entry.Split('='))
            .Where(parts => parts.Length == 2)
            .ToDictionary(
                parts => int.Parse(parts[0], CultureInfo.InvariantCulture),
                parts => decimal.Parse(parts[1], NumberStyles.Number, CultureInfo.InvariantCulture));
    }

    /// <summary>Zapisuje odliczenia z podziałem na lata (pomija zera) i ustawia <see cref="AlreadyDeducted"/> na ich sumę.</summary>
    public void SetDeductions(IReadOnlyDictionary<int, decimal> deductions)
    {
        var entries = deductions.Where(d => d.Value != 0).OrderBy(d => d.Key).ToDictionary(d => d.Key, d => d.Value);
        DeductionsByYear = entries.Count == 0 ? null : JsonSerializer.Serialize(entries);
        AlreadyDeducted = entries.Values.Sum();
    }

    /// <summary>Strata pozostała do odliczenia w zeznaniu za <paramref name="taxYear"/>: bez odliczeń z tego roku i lat późniejszych.</summary>
    public decimal RemainingIn(int taxYear) => DeductionsByYear is null
        ? Remaining
        : Math.Max(0, Amount - GetDeductions().Where(d => d.Key < taxYear).Sum(d => d.Value));
}

/// <summary>
/// Odliczanie strat z lat ubiegłych (art. 9 ust. 3 ustawy o PIT): stratę ze źródła odlicza się od dochodu z tego źródła w 5 kolejnych latach -
/// w każdym najwyżej 50% jej kwoty (pkt 1) albo raz, w jednym z tych lat, do 5 mln zł, a resztę w pozostałych latach do 50% (pkt 2).
/// Wariant jednorazowy przysługuje osobno dla każdej straty poniesionej od 2019 r. Nigdy nie jest gorszy od pierwszego, więc program przyjmuje
/// go, dopóki żadne zapisane odliczenie tej straty nie przekroczyło 50% jej kwoty (takie odliczenie oznacza, że wariant już wykorzystano).
/// </summary>
public static class LossCarryForward
{
    public const int YearsBack = 5;
    public const decimal AnnualShareLimit = 0.5m;
    public const decimal OneTimeLimit = 5_000_000m;
    /// <summary>Pierwszy rok straty, dla której przysługuje wariant jednorazowy (zmiana art. 9 ust. 3 od 2019 r.).</summary>
    public const int OneTimeFromLossYear = 2019;

    /// <summary>Najwyżej tyle tej straty można odliczyć w jednym roku w wariancie „do 50% rocznie”.</summary>
    public static decimal AnnualCap(TaxLoss loss) => MoneyMath.Round2(loss.Amount * AnnualShareLimit);

    /// <summary>Czy stratę wolno odliczyć w zeznaniu za <paramref name="taxYear"/> (5 kolejnych lat po roku straty).</summary>
    public static bool IsDeductibleIn(TaxLoss loss, int taxYear) => loss.Year < taxYear && loss.Year >= taxYear - YearsBack && loss.Amount > 0;

    /// <summary>
    /// Czy wariant jednorazowy tej straty wykorzystano w zeznaniu za inny rok niż <paramref name="taxYear"/>: odliczenie ponad 50% straty
    /// w którymś roku - także późniejszym (przysługuje raz, więc korekta zeznania za wcześniejszy rok ma już tylko 50%). Odliczenia wpisane
    /// bez podziału na lata nie pozwalają tego ustalić - wtedy ostrożnie przyjmujemy, że tak (o ile coś odliczono).
    /// </summary>
    public static bool OneTimeUsedInOtherYear(TaxLoss loss, int taxYear) => loss.DeductionsByYear is null
        ? loss.AlreadyDeducted > 0
        : loss.GetDeductions().Any(d => d.Key != taxYear && d.Value > AnnualCap(loss));

    /// <summary>Limit odliczenia tej straty w roku: 50% straty, a przy niewykorzystanym wariancie jednorazowym - do 5 mln zł (większy z nich).</summary>
    public static decimal YearCap(TaxLoss loss, bool oneTimeAvailable) =>
        oneTimeAvailable && loss.Year >= OneTimeFromLossYear ? Math.Max(AnnualCap(loss), OneTimeLimit) : AnnualCap(loss);

    /// <summary>Rok zeznania, w którym wykorzystano wariant jednorazowy (odliczenie ponad 50% straty); null - nie widać takiego odliczenia.</summary>
    public static int? OneTimeUsedIn(TaxLoss loss) =>
        loss.GetDeductions().Where(d => d.Value > AnnualCap(loss)).Select(d => (int?)d.Key).FirstOrDefault();

    /// <summary>Kwota tej straty możliwa do odliczenia w zeznaniu za <paramref name="taxYear"/>.</summary>
    public static decimal MaxDeduction(TaxLoss loss, int taxYear) => IsDeductibleIn(loss, taxYear)
        ? Math.Min(loss.RemainingIn(taxYear), YearCap(loss, !OneTimeUsedInOtherYear(loss, taxYear)))
        : 0;

    /// <summary>Maksymalna kwota odliczenia strat z lat ubiegłych w zeznaniu za <paramref name="taxYear"/>.</summary>
    public static decimal MaxDeduction(int taxYear, IEnumerable<TaxLoss> losses) => losses.Sum(l => MaxDeduction(l, taxYear));
}
