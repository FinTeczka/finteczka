using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Tax;

/// <summary>Czy walor jest „położony w USA” (US-situs) w podatku od spadków USA.</summary>
public enum UsSitus
{
    No = 0,
    /// <summary>Akcje i fundusze spółek z siedzibą w USA - liczą się do majątku spadkowego w USA bez względu na broker i kraj rachunku.</summary>
    Yes = 1,
    /// <summary>Kwit depozytowy (ADR) spółki spoza USA - ISIN z USA, emitent z innego kraju; przepisy nie rozstrzygają jednoznacznie.</summary>
    Uncertain = 2,
}

/// <summary>
/// Podatek od spadków USA (US Estate Tax) dla zmarłego, który nie był obywatelem ani rezydentem USA - Internal Revenue Code:
/// <list type="bullet">
/// <item>§ 2101 - podatek od majątku położonego w USA, skala z § 2001(c) (18% do 40% nadwyżki ponad 1 mln USD);</item>
/// <item>§ 2102(b)(1) - kredyt 13 000 USD, czyli zwolnienie pierwszych 60 000 USD (kwota stała, bez waloryzacji);</item>
/// <item>§ 2104(a) - akcje spółek z USA są majątkiem w USA, także na rachunku u brokera za granicą; § 2105(b) - depozyty bankowe i dłużne
/// papiery zwolnione z podatku od odsetek (portfolio interest) nie są;</item>
/// <item>zeznanie Form 706-NA do 9 miesięcy od śmierci, gdy majątek w USA przekracza 60 000 USD; broker z USA wydaje papiery spadkobiercom
/// po zaświadczeniu IRS (transfer certificate, § 6325 i Reg. § 20.6325-1).</item>
/// </list>
/// Polska nie ma z USA umowy o podatku od spadków (lista umów IRS: m.in. Niemcy, Francja, Wielka Brytania, Irlandia) - obowiązuje sam próg
/// 60 000 USD. ETF-y z siedzibą w Irlandii albo Luksemburgu (UCITS) nie są majątkiem w USA, nawet gdy kupują akcje amerykańskie.
/// Szacunek: bez odliczeń (długi, koszty pogrzebu, przypadająca część - § 2106), wartość według ostatnich kursów, nie z dnia śmierci.
/// </summary>
public static class UsEstateTax
{
    /// <summary>Kwota wolna dla nierezydenta: podatek od niej z § 2001(c) równa się kredytowi 13 000 USD.</summary>
    public const decimal ExemptionUsd = 60_000m;
    public const decimal UnifiedCreditUsd = 13_000m;
    /// <summary>Miesiące od śmierci na złożenie Form 706-NA.</summary>
    public const int ReturnDueMonths = 9;

    /// <summary>Skala § 2001(c): (od kwoty, podatek do tej kwoty, stawka nadwyżki).</summary>
    private static readonly (decimal From, decimal Base, decimal Rate)[] Brackets =
    [
        (0m, 0m, 0.18m), (10_000m, 1_800m, 0.20m), (20_000m, 3_800m, 0.22m), (40_000m, 8_200m, 0.24m), (60_000m, 13_000m, 0.26m),
        (80_000m, 18_200m, 0.28m), (100_000m, 23_800m, 0.30m), (150_000m, 38_800m, 0.32m), (250_000m, 70_800m, 0.34m),
        (500_000m, 155_800m, 0.37m), (750_000m, 248_300m, 0.39m), (1_000_000m, 345_800m, 0.40m),
    ];

    /// <summary>Podatek wstępny z § 2001(c) od majątku podlegającego opodatkowaniu.</summary>
    public static decimal TentativeTax(decimal taxableUsd)
    {
        if (taxableUsd <= 0)
        {
            return 0m;
        }

        var bracket = Brackets.Last(b => taxableUsd > b.From || b.From == 0m);
        return Math.Round(bracket.Base + (taxableUsd - bracket.From) * bracket.Rate, 2);
    }

    /// <summary>
    /// Broker z USA (Schwab, Interactive Brokers - sprawy spadkowe prowadzi z USA): wydaje papiery spadkobiercom dopiero po zaświadczeniu IRS
    /// (Form 5173), więc podatek jest egzekwowany przy wydaniu. Brokerzy spoza USA trzymają akcje na koncie zbiorczym u depozytariusza
    /// i spadek prowadzą według prawa swojego kraju - obowiązek podatkowy jest ten sam, różni się tylko to, kto pilnuje zaświadczenia.
    /// </summary>
    public static bool ReleasedAfterIrsCertificate(BrokerKind broker) => broker is BrokerKind.Schwab or BrokerKind.InteractiveBrokers;

    /// <summary>Szacowany podatek: podatek wstępny pomniejszony o kredyt nierezydenta (do 60 000 USD - zero).</summary>
    public static decimal Tax(decimal usSitusUsd) => Math.Max(0m, TentativeTax(usSitusUsd) - UnifiedCreditUsd);

    /// <summary>
    /// Walor w majątku spadkowym USA: akcje, ETF-y i fundusze spółek z USA - kraj emitenta „US”, a bez kraju - ISIN zaczynający się od „US”.
    /// ISIN z USA przy emitencie z innego kraju albo z zagraniczną formą prawną w nazwie (plc, N.V., AG… - kraj z prefiksu ISIN-u wychodzi
    /// wtedy „US”) to kwit depozytowy (ADR) - niepewne; tak samo walor bez ISIN-u z krajem „US” (zgadniętym z giełdy w Nowym Jorku) i zagraniczną
    /// formą prawną w nazwie. Obligacje (zwolnione jako portfolio interest), skarbowe, kryptowaluty, waluty i pozostałe - poza.
    /// </summary>
    public static UsSitus Situs(Instrument instrument)
    {
        if (instrument.Type is not (InstrumentType.Stock or InstrumentType.Etf or InstrumentType.Fund))
        {
            return UsSitus.No;
        }

        var country = instrument.Country?.Trim().ToUpperInvariant();
        var usIsin = instrument.Isin?.Trim().StartsWith("US", StringComparison.OrdinalIgnoreCase) == true;
        var noIsin = string.IsNullOrWhiteSpace(instrument.Isin);
        var receipt = (usIsin || noIsin && country == "US") && DepositaryReceipts.HasForeignLegalForm(instrument.Name);
        return receipt ? UsSitus.Uncertain
            : country == "US" ? UsSitus.Yes
            : usIsin && country is null or "" ? UsSitus.Yes
            : usIsin ? UsSitus.Uncertain
            : UsSitus.No;
    }
}
