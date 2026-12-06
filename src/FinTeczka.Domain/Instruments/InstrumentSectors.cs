namespace FinTeczka.Domain.Instruments;

/// <summary>
/// Sektory spółek po polsku - do zakładki Struktura. Nazwy z kilku klasyfikacji (Yahoo / Morningstar dla spółek, GICS i ICB w składach
/// funduszy od emitentów, klucze Yahoo w składach funduszy) trafiają pod te same jedenaście nazw.
/// </summary>
public static class InstrumentSectors
{
    private static readonly Dictionary<string, string> Polish = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Basic Materials"] = "Surowce i materiały",
        ["Communication Services"] = "Komunikacja i media",
        ["Consumer Cyclical"] = "Dobra konsumpcyjne cykliczne",
        ["Consumer Defensive"] = "Dobra konsumpcyjne podstawowe",
        ["Energy"] = "Energia",
        ["Financial Services"] = "Finanse",
        ["Healthcare"] = "Ochrona zdrowia",
        ["Industrials"] = "Przemysł",
        ["Real Estate"] = "Nieruchomości",
        ["Technology"] = "Technologia",
        ["Utilities"] = "Użyteczność publiczna",
        // GICS i ICB (składy funduszy od emitentów).
        ["Materials"] = "Surowce i materiały",
        ["Communication"] = "Komunikacja i media",
        ["Telecommunications"] = "Komunikacja i media",
        ["Telecommunication Services"] = "Komunikacja i media",
        ["Consumer Discretionary"] = "Dobra konsumpcyjne cykliczne",
        ["Consumer Staples"] = "Dobra konsumpcyjne podstawowe",
        ["Financials"] = "Finanse",
        ["Health Care"] = "Ochrona zdrowia",
        ["Information Technology"] = "Technologia",
        // Klucze sektorów w składzie funduszu według Yahoo.
        ["basic_materials"] = "Surowce i materiały",
        ["communication_services"] = "Komunikacja i media",
        ["consumer_cyclical"] = "Dobra konsumpcyjne cykliczne",
        ["consumer_defensive"] = "Dobra konsumpcyjne podstawowe",
        ["financial_services"] = "Finanse",
        ["realestate"] = "Nieruchomości",
    };

    /// <summary>Polska nazwa sektora; nieznany zostaje w oryginale.</summary>
    public static string ToPolish(string sector) => Polish.TryGetValue(sector.Trim(), out var name) ? name : sector.Trim();
}
