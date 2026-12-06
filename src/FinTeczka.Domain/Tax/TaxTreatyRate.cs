using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Tax;

/// <summary>
/// Stawka podatku u źródła od dywidend z umowy o unikaniu podwójnego opodatkowania z danym krajem (dla osoby fizycznej - art. 10 umowy;
/// niższe stawki dla spółek z dużym udziałem nie dotyczą inwestora indywidualnego). Tyle najwyżej odliczysz w PIT-38. Tabela w bazie,
/// edytuje ją administrator.
/// </summary>
public class TaxTreatyRate : Entity
{
    /// <summary>Kraj emitenta (ISO 3166 alfa-2).</summary>
    public string CountryCode { get; set; } = string.Empty;
    /// <summary>Stawka jako ułamek, np. 0,15.</summary>
    public decimal DividendRate { get; set; }
    public string? Note { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Do jakiej wysokości PIT-38 odlicza podatek pobrany za granicą od dywidendy. Art. 30a ust. 9 ustawy o PIT zna tylko jeden limit - podatek
/// obliczony od tych przychodów według stawki 19%; ust. 2 każe stosować ust. 1 pkt 1-5 „z uwzględnieniem umów o unikaniu podwójnego
/// opodatkowania” i z niego organy podatkowe wywodzą drugi limit - stawkę z umowy. Wybiera właściciel portfela (ustawienie
/// <see cref="Settings.SettingKeys.ForeignTaxCreditLimit"/>).
/// </summary>
public enum ForeignTaxCreditLimit
{
    /// <summary>
    /// Najwyżej stawka z umowy z krajem emitenta (i nie więcej niż 19%) - stanowisko organów podatkowych w interpretacjach indywidualnych
    /// (np. Dyrektor KIS z 30.01.2025, 0115-KDIT1.4011.785.2024.2.MN); nadwyżkę odzyskuje się w kraju źródła.
    /// </summary>
    TreatyRate = 0,
    /// <summary>
    /// Tylko limit z ustawy: 19% przychodu - tak orzekają sądy administracyjne (NSA z 28.02.2023, II FSK 1171/22, i z 24.06.2025,
    /// II FSK 1302/22: odliczenie z art. 30a ust. 9 nie zależy od umowy).
    /// </summary>
    StatutoryRate = 1,
}

public static class ForeignTaxCreditLimitExtensions
{
    public static string DisplayName(this ForeignTaxCreditLimit limit) =>
        limit == ForeignTaxCreditLimit.StatutoryRate ? "Do 19% (limit z ustawy)" : "Do stawki z umowy";

    /// <summary>Dopisek przy kwocie odliczenia, np. „Podatek zapłacony za granicą (do odliczenia, …)”.</summary>
    public static string Caption(this ForeignTaxCreditLimit limit) =>
        limit == ForeignTaxCreditLimit.StatutoryRate ? "najwyżej 19% przychodu" : "najwyżej stawka z umowy";
}

/// <summary>
/// Stawki z umów (z bazy) i sposób liczenia limitu odliczenia (<see cref="ForeignTaxCreditLimit"/>) do obliczeń PIT-38; kraj spoza tabeli -
/// null (typowa stawka z ostrzeżeniem).
/// </summary>
public sealed class TreatyRates
{
    private readonly IReadOnlyDictionary<string, decimal> _dividend;

    public TreatyRates(IEnumerable<TaxTreatyRate> rates, ForeignTaxCreditLimit creditLimit = ForeignTaxCreditLimit.TreatyRate)
    {
        _dividend = rates.Where(r => r.CountryCode.Length > 0)
            .GroupBy(r => r.CountryCode.Trim().ToUpperInvariant())
            .ToDictionary(g => g.Key, g => g.Last().DividendRate);
        CreditLimit = creditLimit;
    }

    public ForeignTaxCreditLimit CreditLimit { get; }

    public decimal? Dividend(string? country) => country is not null && _dividend.TryGetValue(country, out var rate) ? rate : null;

    /// <summary>Stawka podatku od zysków kapitałowych (19%, art. 30a i 30b ustawy o PIT).</summary>
    public const decimal StatutoryTaxRate = 0.19m;

    /// <summary>Typowa stawka podatku u źródła od dywidend w umowach o unikaniu podwójnego opodatkowania (15%).</summary>
    public const decimal TypicalTreatyRate = 0.15m;

    /// <summary>Stawka z umowy z krajem emitenta przyjmowana do odliczenia: z tabeli, dla kraju spoza niej typowa; nie więcej niż 19%.</summary>
    public decimal DividendTreatyCreditRate(string? country) =>
        Math.Min(StatutoryTaxRate, Dividend(country) ?? TypicalTreatyRate);

    /// <summary>Stawka, do której odlicza się podatek pobrany za granicą od dywidendy - według wybranego limitu.</summary>
    public decimal DividendCreditRate(string? country) =>
        CreditLimit == ForeignTaxCreditLimit.StatutoryRate ? StatutoryTaxRate : DividendTreatyCreditRate(country);

    /// <summary>
    /// Wartości startowe - wpisywane do bazy raz, przy pierwszym uruchomieniu (potem obowiązuje tabela edytowana przez administratora).
    /// Wielka Brytania nie pobiera podatku u źródła od zwykłych dywidend (stawka ma znaczenie przy wypłatach z REIT - PID, 20%).
    /// </summary>
    public static IReadOnlyList<TaxTreatyRate> Seed { get; } =
    [
        .. new[] { "US", "DE", "CH", "FR", "NL", "IE", "LU", "CA", "ES", "SE", "DK", "NO", "FI", "AU", "BE", "AT" }
            .Select(c => new TaxTreatyRate { CountryCode = c, DividendRate = 0.15m }),
        // Art. 10 ust. 2 lit. b umowy z 2006 r. (bez osobnego ustępu dla REIT); HMRC traktuje PID jako dywidendę z art. 10 - zwrot 20% - 10%.
        new TaxTreatyRate
        {
            CountryCode = "GB", DividendRate = 0.10m,
            Note = "Zwykłe dywidendy: bez podatku u źródła. PID z REIT/PAIF: potrącane 20% - w PIT-38 odliczysz 10%, nadwyżkę zwraca HMRC "
                   + "(formularz UK-REIT DT-Individual, poświadczony przez polski urząd skarbowy).",
        },
        .. new[] { "JP", "IT", "CN", "HK", "KR", "TW", "SK" }.Select(c => new TaxTreatyRate { CountryCode = c, DividendRate = 0.10m }),
        // Art. 10 ust. 2 umowy z 13.09.2011 (Dz.U. 2012 poz. 991): 5% dywidend brutto, bez osobnej stawki dla udziałowców kwalifikowanych.
        new TaxTreatyRate
        {
            CountryCode = "CZ", DividendRate = 0.05m,
            Note = "Czechy pobierają 15% - w PIT-38 odliczysz 5% (stawka z umowy), nadwyżkę zwraca czeski urząd skarbowy na wniosek.",
        },
    ];

    /// <summary>Tabela startowa - dla obliczeń bez dostępu do bazy (testy domeny, wywołania bez przekazanej tabeli).</summary>
    public static TreatyRates Defaults { get; } = new(Seed);

    /// <summary>Dawne uwagi domyślne - w istniejących bazach zastępowane aktualną z <see cref="Seed"/> (uwagi zmienione przez administratora zostają).</summary>
    public static IReadOnlyDictionary<string, string[]> OutdatedNotes { get; } = new Dictionary<string, string[]>
    {
        ["GB"] = ["Zwykłe dywidendy bez podatku u źródła; wypłaty z REIT (PID) - 20%."],
    };

    /// <summary>Dawne błędne stawki domyślne - w istniejących bazach zastępowane aktualną z <see cref="Seed"/> razem z jej uwagą
    /// (stawka zmieniona przez administratora na inną zostaje). Czechy: 10% zamiast 5% z umowy z 2011 r.</summary>
    public static IReadOnlyDictionary<string, decimal[]> OutdatedRates { get; } = new Dictionary<string, decimal[]>
    {
        ["CZ"] = [0.10m],
    };
}
