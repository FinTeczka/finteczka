using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Tax;

/// <summary>Grupy aktywów OKI ze zwolnieniem (art. 26 ustawy o osobistych kontach inwestycyjnych).</summary>
public enum OkiAssetGroup
{
    /// <summary>Do 25 000 zł: złotówki na rachunku bankowym i rachunku obligacji oszczędnościowych, obligacje skarbowe oszczędnościowe, bony skarbowe.</summary>
    Savings = 0,
    /// <summary>Do 100 000 zł (łącznie z pierwszą grupą): akcje spółek z kapitałem w złotych, obligacje w złotych, fundusze z co najmniej 70% aktywów
    /// kwalifikowanych, złotówki na pozostałych rachunkach pieniężnych.</summary>
    Domestic = 1,
    /// <summary>Bez zwolnienia: waluty obce, akcje spółek z kapitałem w innej walucie, fundusze bez 70% aktywów kwalifikowanych.</summary>
    Other = 2,
}

/// <summary>Dzień wyceny OKI: wartość aktywów na koniec dnia w grupach (PLN) oraz wpłaty i wypłaty dnia.</summary>
public sealed record OkiDay(DateOnly Date, IReadOnlyList<decimal> Values, decimal Inflow, decimal Outflow);

/// <summary>Podatek od średniej wartości aktywów OKI za rok.</summary>
public sealed record OkiTaxResult(int Year, IReadOnlyList<decimal> Averages, decimal SavingsExemption, decimal DomesticExemption, decimal TaxBase,
    decimal Rate, bool RateKnown, decimal Tax, DateOnly DueDate,
    decimal SavingsLimit = OkiTax.SavingsExemption, decimal TotalLimit = OkiTax.TotalExemption, bool LimitsKnown = true)
{
    public decimal AverageTotal => Averages.Sum();

    /// <summary>Próg rocznej stopy zwrotu z nadwyżki ponad limit (lub aktywów bez zwolnienia), powyżej którego OKI jest tańsze niż 19% podatku Belki (ułamek).</summary>
    public decimal BreakEvenReturn => Rate / 0.19m;
}

/// <summary>
/// Podatek od wartości aktywów OKI (ustawa z 3.07.2026 o osobistych kontach inwestycyjnych, Dz.U. 2026 poz. 1098, od 1.01.2027, oki.gov.pl):
/// zyski na OKI są poza PIT (art. 2 ust. 1 pkt 10 ustawy o PIT), a podatnik płaci co roku podatek od sumy średnich wartości aktywów ze wszystkich
/// swoich OKI (art. 23 ust. 1) pomniejszonej o zwolnienia (art. 26): grupa „OKI do 25 000 zł” (oszczędnościowa — także lokaty bankowe i fundusze SRI 1),
/// potem grupa „OKI do 100 000 zł” (inwestycyjna/krajowa) do łącznie 100 000 zł (waloryzowane od 2030 r. o inflację).
/// Średnia OKI = (suma dziennych wycen + wpłaty dnia do wysokości wypłat tego dnia) / liczba dni roku, w których podatnik je miał (art. 23 ust. 2
/// i 4); wpłaty dzieli się między grupy według sum dziennych wycen (art. 26 ust. 3). Stawka: 19% stopy referencyjnej NBP z 31.10 roku poprzedniego,
/// zaokrąglone w dół do 0,01 pkt proc., najmniej 0,1% (art. 25; na 2027 r. 0,85% - art. 43). Zeznanie OKI-ZR i zapłata do 31 maja (art. 29).
/// </summary>
public static class OkiTax
{
    public const decimal SavingsExemption = 25_000m;
    public const decimal TotalExemption = 100_000m;
    public const decimal MinimumRate = 0.001m;
    public const int FirstYear = 2027;
    /// <summary>Od 1.01.2030 r. progi zwolnienia 25 000 zł i 100 000 zł podlegają corocznej waloryzacji o inflację.</summary>
    public const int FirstIndexedYear = 2030;

    /// <summary>Stawki ogłoszone (art. 43 na 2027 r.; kolejne - obwieszczenie MF do 30 listopada roku poprzedniego).</summary>
    public static IReadOnlyDictionary<int, decimal> KnownRates { get; } = new Dictionary<int, decimal> { [2027] = 0.0085m };

    /// <summary>Ogłoszone progi zwolnienia (oszczędnościowe, łącznie) dla lat z waloryzacją (od 2030 r.).</summary>
    public static IReadOnlyDictionary<int, (decimal Savings, decimal Total)> KnownLimits { get; } = new Dictionary<int, (decimal, decimal)>();

    /// <summary>Progi zwolnienia na dany rok: ustawowe 25/100 tys. zł na lata 2027–2029, od 2030 r. z obwieszczeń (lub ostatnie znane przed ogłoszeniem).</summary>
    public static (decimal Savings, decimal Total, bool Known) ExemptionsFor(int year)
    {
        if (KnownLimits.TryGetValue(year, out var known))
        {
            return (known.Savings, known.Total, true);
        }

        if (year < FirstIndexedYear)
        {
            return (SavingsExemption, TotalExemption, true);
        }

        var latest = KnownLimits.Where(kv => kv.Key <= year).OrderBy(kv => kv.Key).Select(kv => kv.Value).LastOrDefault();
        return latest.Total > 0 ? (latest.Savings, latest.Total, false) : (SavingsExemption, TotalExemption, false);
    }

    /// <summary>Stawka z referencyjnej stopy NBP (ułamek): 19%, w dół do 0,01 pkt proc., najmniej 0,1%.</summary>
    public static decimal RateFromReference(decimal referenceRate) => Math.Max(MinimumRate, Math.Floor(referenceRate * 0.19m * 10_000m) / 10_000m);

    /// <summary>Stawka na rok: ogłoszona albo - przed ogłoszeniem - ostatnia znana (szacunek).</summary>
    public static (decimal Rate, bool Known) RateFor(int year) => KnownRates.TryGetValue(year, out var rate)
        ? (rate, true)
        : (KnownRates.Where(r => r.Key <= year).OrderBy(r => r.Key).Select(r => r.Value).DefaultIfEmpty(KnownRates.Values.First()).Last(), false);

    public static DateOnly DueDate(int year) => HolidayCalendars.TaxDeadline(new DateOnly(year + 1, 5, 31));

    /// <summary>Średnie wartości jednego OKI w grupach (art. 23 ust. 2-4, art. 26 ust. 3).</summary>
    public static IReadOnlyList<decimal> Averages(IReadOnlyList<OkiDay> days)
    {
        var groups = Enum.GetValues<OkiAssetGroup>().Length;
        if (days.Count == 0)
        {
            return new decimal[groups];
        }

        var sums = Enumerable.Range(0, groups).Select(g => days.Sum(d => d.Values.Count > g ? d.Values[g] : 0m)).ToArray();
        var deposits = days.Sum(d => Math.Min(d.Inflow, d.Outflow));
        var total = sums.Sum();
        return sums.Select(sum => MoneyMath.Round2((sum + (total > 0 ? deposits * sum / total : 0m)) / days.Count)).ToList();
    }

    /// <summary>Podatek za rok od sum średnich ze wszystkich OKI podatnika (w grupach).</summary>
    public static OkiTaxResult Calculate(int year, IReadOnlyList<decimal> averages)
    {
        var (savingsLimit, totalLimit, limitsKnown) = ExemptionsFor(year);
        var savings = averages.Count > 0 ? averages[0] : 0m;
        var domestic = averages.Count > 1 ? averages[1] : 0m;
        var savingsExemption = Math.Min(Math.Max(0, savings), savingsLimit);
        var domesticExemption = Math.Min(Math.Max(0, domestic), totalLimit - savingsExemption);
        var taxBase = MoneyMath.RoundToZloty(Math.Max(0, averages.Sum() - savingsExemption - domesticExemption));
        var (rate, known) = RateFor(year);
        return new OkiTaxResult(year, averages, savingsExemption, domesticExemption, taxBase, rate, known,
            MoneyMath.RoundToZloty(taxBase * rate), DueDate(year), savingsLimit, totalLimit, limitsKnown);
    }

    /// <summary>
    /// Grupa waloru: ręczne oznaczenie (zgodne z oficjalnym symbolem OKI u brokera/TFI, np. fundusz SRI 1 albo spółka GPW z kapitałem w walucie obcej)
    /// ma pierwszeństwo; automatycznie: obligacje skarbowe - oszczędnościowa; akcje i obligacje w złotych spółek z Polski oraz fundusze w złotych
    /// z co najmniej 70% aktywów w Polsce - krajowa; reszta bez zwolnienia.
    /// </summary>
    public static OkiAssetGroup GroupOf(Instrument instrument, decimal? polishShare, OkiAssetGroup? manualGroup = null)
    {
        if (manualGroup is { } chosen)
        {
            return chosen;
        }

        if (instrument.Type == InstrumentType.TreasuryBond)
        {
            return OkiAssetGroup.Savings;
        }

        if (!Currencies.IsPln(instrument.Currency))
        {
            return OkiAssetGroup.Other;
        }

        return instrument.Type switch
        {
            InstrumentType.Stock or InstrumentType.Bond when instrument.Country is null or "PL" => OkiAssetGroup.Domestic,
            InstrumentType.Etf or InstrumentType.Fund when polishShare >= 0.7m => OkiAssetGroup.Domestic,
            _ => OkiAssetGroup.Other,
        };
    }

    /// <summary>Instrumenty pochodne i kryptowaluty nie są objęte ustawowym katalogiem aktywów OKI.</summary>
    public static bool IsUnsupportedOnOki(InstrumentType type) =>
        type is InstrumentType.Option or InstrumentType.Cfd or InstrumentType.Future or InstrumentType.Crypto;

    /// <summary>Etykieta grupy zgodna z trzema oficjalnymi oznaczeniami na oki.gov.pl.</summary>
    public static string GroupLabel(OkiAssetGroup group) => group switch
    {
        OkiAssetGroup.Savings => "OKI do 25 000 zł (oszczędnościowe)",
        OkiAssetGroup.Domestic => "OKI do 100 000 zł (inwestycyjne)",
        _ => "OKI bez zwolnienia",
    };

    /// <summary>Gotówka: złotówki u banku albo w rejestrze obligacji - oszczędnościowa, na innym rachunku pieniężnym - krajowa; waluty - bez zwolnienia.</summary>
    public static OkiAssetGroup CashGroupOf(string currency, BrokerKind broker) => !Currencies.IsPln(currency) ? OkiAssetGroup.Other
        : broker is BrokerKind.Bank or BrokerKind.TreasuryBonds ? OkiAssetGroup.Savings
        : OkiAssetGroup.Domestic;
}
