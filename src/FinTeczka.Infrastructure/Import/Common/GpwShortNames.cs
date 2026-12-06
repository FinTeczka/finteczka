namespace FinTeczka.Infrastructure.Import.Common;

/// <summary>
/// Skrócone nazwy spółek z GPW używane przez polskie biura maklerskie (np. "PKNORLEN", "KETY") → tickery.
/// Wyszukiwarka notowań nie zna skrótów, więc bez tej mapy instrument trzeba by dopasować ręcznie.
/// </summary>
public static class GpwShortNames
{
    private static readonly Dictionary<string, string> Tickers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PKNORLEN"] = "PKN", ["ORLEN"] = "PKN", ["PKOBP"] = "PKO", ["PEKAO"] = "PEO", ["PZU"] = "PZU", ["KGHM"] = "KGH",
        ["CDPROJEKT"] = "CDR", ["DINOPL"] = "DNP", ["ALLEGRO"] = "ALE", ["LPP"] = "LPP", ["SANPL"] = "SPL", ["MBANK"] = "MBK",
        ["ORANGEPL"] = "OPL", ["CYFRPLSAT"] = "CPS", ["KRUK"] = "KRU", ["PGE"] = "PGE", ["TAURONPE"] = "TPE", ["ENEA"] = "ENA",
        ["ENERGA"] = "ENG", ["JSW"] = "JSW", ["BUDIMEX"] = "BDX", ["KETY"] = "KTY", ["ASSECOPOL"] = "ACP", ["MILLENNIUM"] = "MIL",
        ["ALIOR"] = "ALR", ["PEPCO"] = "PCO", ["ZABKA"] = "ZAB", ["INGBSK"] = "ING", ["BNPPPL"] = "BNP", ["HANDLOWY"] = "BHW",
        ["CCC"] = "CCC", ["TEXT"] = "TXT", ["LIVECHAT"] = "TXT", ["DOMDEV"] = "DOM", ["XTB"] = "XTB", ["GPW"] = "GPW",
        ["ASBIS"] = "ASB", ["BENEFIT"] = "BFT", ["GRUPAAZOTY"] = "ATT", ["KERNEL"] = "KER", ["AMREST"] = "EAT", ["MODIVO"] = "MDV",
        ["AUTOPARTN"] = "APR", ["PLAYWAY"] = "PLW", ["11BIT"] = "11B", ["CIGAMES"] = "CIG", ["TSGAMES"] = "TEN", ["HUUUGE"] = "HUG",
        ["GRUPRACUJ"] = "GPP", ["NEUCA"] = "NEU", ["EUROCASH"] = "EUR", ["WIRTUALNA"] = "WPL", ["STALPROD"] = "STP", ["ATAL"] = "1AT",
        ["BORYSZEW"] = "BRS", ["COMARCH"] = "CMR", ["MABION"] = "MAB", ["ORZBIALY"] = "OBL", ["DEVELIA"] = "DVL", ["BOGDANKA"] = "LWB",
        ["TAURON"] = "TPE", ["PKPCARGO"] = "PKP", ["ANSWEAR"] = "ANR", ["PCFGROUP"] = "PCF", ["GRUPAKETY"] = "KTY",
        // Spółki przejęte (już nienotowane) - potrzebne do historii sprzed połączenia.
        ["LOTOS"] = "LTS", ["PGNIG"] = "PGN",
    };

    private static readonly string[] OfferingSuffixes = ["-IPO", "IPO", "-PDA", "PDA"];

    /// <summary>Ticker GPW dla skróconej nazwy (także z oferty publicznej, np. „ALLEGRO-IPO”, „ENERGA4”) albo null.</summary>
    public static string? Ticker(string? shortName)
    {
        if (string.IsNullOrWhiteSpace(shortName))
        {
            return null;
        }

        var name = shortName.Trim().Replace(" ", string.Empty);
        return Tickers.TryGetValue(name, out var ticker) || Tickers.TryGetValue(BaseName(name), out ticker) ? ticker : null;
    }

    /// <summary>
    /// Nazwa spółki bez oznaczenia zapisu w ofercie publicznej: „ALLEGRO-IPO”, „PKPCARGOIPO”, „PDA” (prawa do akcji)
    /// i cyfra serii zapisów („ENERGA4”, „TAURON1”, „JSW1”) - akcje z oferty to te same akcje, które później się sprzedaje.
    /// </summary>
    public static string BaseName(string shortName)
    {
        var name = shortName.Trim().Replace(" ", string.Empty).ToUpperInvariant();
        foreach (var suffix in OfferingSuffixes)
        {
            if (name.Length > suffix.Length + 1 && name.EndsWith(suffix, StringComparison.Ordinal))
            {
                name = name[..^suffix.Length];
                break;
            }
        }

        // Pojedyncza cyfra po literze (nie „ETFSP500”); znane skróty z cyfrą zostają.
        return name.Length > 3 && char.IsDigit(name[^1]) && char.IsLetter(name[^2]) && !Tickers.ContainsKey(name) ? name[..^1] : name;
    }
}
