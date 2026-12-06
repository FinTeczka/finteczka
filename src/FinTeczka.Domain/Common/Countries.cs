namespace FinTeczka.Domain.Common;

/// <summary>
/// Kraje: polskie nazwy do wyświetlania i rozpoznawanie kraju z tekstu źródła (kod ISO 3166 alfa-2, nazwa angielska albo polska,
/// pisownie spotykane w składach funduszy). Lista obejmuje kraje z indeksów akcji i obligacji oraz typowe siedziby spółek.
/// </summary>
public static class Countries
{
    private sealed record Country(string Code, string Polish, string English, params string[] Aliases);

    private static readonly Country[] All =
    [
        new("US", "Stany Zjednoczone", "United States", "USA", "United States of America", "U.S.", "Stany Zjednoczone Ameryki"),
        new("GB", "Wielka Brytania", "United Kingdom", "UK", "Great Britain", "Zjednoczone Królestwo",
            "United Kingdom of Great Britain and Northern Ireland"),
        new("PL", "Polska", "Poland"),
        new("IE", "Irlandia", "Ireland"),
        new("DE", "Niemcy", "Germany", "Deutschland"),
        new("CA", "Kanada", "Canada"),
        new("FR", "Francja", "France"),
        new("NL", "Holandia", "Netherlands", "The Netherlands", "Niderlandy", "Netherlands (Kingdom of the)"),
        new("CH", "Szwajcaria", "Switzerland"),
        new("LU", "Luksemburg", "Luxembourg"),
        new("JP", "Japonia", "Japan"),
        new("CN", "Chiny", "China", "People's Republic of China"),
        new("HK", "Hongkong", "Hong Kong", "Hong Kong SAR"),
        new("ES", "Hiszpania", "Spain"),
        new("IT", "Włochy", "Italy"),
        new("SE", "Szwecja", "Sweden"),
        new("DK", "Dania", "Denmark"),
        new("NO", "Norwegia", "Norway"),
        new("FI", "Finlandia", "Finland"),
        new("AU", "Australia", "Australia"),
        new("BE", "Belgia", "Belgium"),
        new("AT", "Austria", "Austria"),
        new("CZ", "Czechy", "Czech Republic", "Czechia"),
        new("SK", "Słowacja", "Slovakia", "Slovak Republic"),
        new("HU", "Węgry", "Hungary"),
        new("TW", "Tajwan", "Taiwan", "Taiwan (Republic of China)", "Taiwan, Province of China"),
        new("KR", "Korea Płd.", "South Korea", "Korea (South)", "Korea, Republic of", "Republic of Korea", "Korea", "Korea Południowa"),
        new("IN", "Indie", "India"),
        new("SG", "Singapur", "Singapore"),
        new("IL", "Izrael", "Israel"),
        new("BR", "Brazylia", "Brazil"),
        new("MX", "Meksyk", "Mexico"),
        new("ZA", "RPA", "South Africa", "Republika Południowej Afryki"),
        new("NZ", "Nowa Zelandia", "New Zealand"),
        new("PT", "Portugalia", "Portugal"),
        new("GR", "Grecja", "Greece"),
        new("TR", "Turcja", "Turkey", "Türkiye", "Turkiye"),
        new("RO", "Rumunia", "Romania"),
        new("BG", "Bułgaria", "Bulgaria"),
        new("HR", "Chorwacja", "Croatia"),
        new("SI", "Słowenia", "Slovenia"),
        new("LT", "Litwa", "Lithuania"),
        new("LV", "Łotwa", "Latvia"),
        new("EE", "Estonia", "Estonia"),
        new("CY", "Cypr", "Cyprus"),
        new("MT", "Malta", "Malta"),
        new("IS", "Islandia", "Iceland"),
        new("UA", "Ukraina", "Ukraine"),
        new("AE", "Zjednoczone Emiraty Arabskie", "United Arab Emirates", "UAE", "Emiraty Arabskie"),
        new("JE", "Jersey", "Jersey"),
        new("GG", "Guernsey", "Guernsey"),
        new("IM", "Wyspa Man", "Isle of Man"),
        new("BM", "Bermudy", "Bermuda"),
        new("KY", "Kajmany", "Cayman Islands"),
        new("SA", "Arabia Saudyjska", "Saudi Arabia"),
        new("QA", "Katar", "Qatar"),
        new("KW", "Kuwejt", "Kuwait"),
        new("BH", "Bahrajn", "Bahrain"),
        new("OM", "Oman", "Oman"),
        new("EG", "Egipt", "Egypt"),
        new("MA", "Maroko", "Morocco"),
        new("NG", "Nigeria", "Nigeria"),
        new("KE", "Kenia", "Kenya"),
        new("TH", "Tajlandia", "Thailand"),
        new("MY", "Malezja", "Malaysia"),
        new("ID", "Indonezja", "Indonesia"),
        new("PH", "Filipiny", "Philippines"),
        new("VN", "Wietnam", "Vietnam", "Viet Nam"),
        new("PK", "Pakistan", "Pakistan"),
        new("BD", "Bangladesz", "Bangladesh"),
        new("LK", "Sri Lanka", "Sri Lanka"),
        new("KZ", "Kazachstan", "Kazakhstan"),
        new("MO", "Makau", "Macau", "Macao"),
        new("CL", "Chile", "Chile"),
        new("CO", "Kolumbia", "Colombia"),
        new("PE", "Peru", "Peru"),
        new("AR", "Argentyna", "Argentina"),
        new("UY", "Urugwaj", "Uruguay"),
        new("PA", "Panama", "Panama"),
        new("CR", "Kostaryka", "Costa Rica"),
        new("DO", "Dominikana", "Dominican Republic"),
        new("PR", "Portoryko", "Puerto Rico"),
        new("RU", "Rosja", "Russia", "Russian Federation"),
        new("RS", "Serbia", "Serbia"),
        new("GE", "Gruzja", "Georgia"),
        new("LI", "Liechtenstein", "Liechtenstein"),
        new("MC", "Monako", "Monaco"),
        new("VG", "Brytyjskie Wyspy Dziewicze", "British Virgin Islands", "Virgin Islands, British"),
        new("BS", "Bahamy", "Bahamas"),
        new("CW", "Curaçao", "Curacao", "Curaçao"),
        new("MU", "Mauritius", "Mauritius"),
        new("JO", "Jordania", "Jordan"),
        new("PG", "Papua-Nowa Gwinea", "Papua New Guinea"),
        new("FO", "Wyspy Owcze", "Faroe Islands"),
        new("GI", "Gibraltar", "Gibraltar"),
    ];

    private static readonly Dictionary<string, string> PolishByCode = All.ToDictionary(c => c.Code, c => c.Polish, StringComparer.Ordinal);

    private static readonly Dictionary<string, string> CodeByName = All
        .SelectMany(c => new[] { c.Polish, c.English }.Concat(c.Aliases).Select(name => (Name: Key(name), c.Code)))
        .GroupBy(x => x.Name, StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => g.First().Code, StringComparer.Ordinal);

    /// <summary>Polska nazwa kraju; pusty kod - „Nieustalony”, kod spoza listy - sam kod.</summary>
    public static string PolishName(string code) => code.Length == 0 ? "Nieustalony" : PolishByCode.GetValueOrDefault(code, code);

    /// <summary>Normalizuje dwuliterowy kod ISO kraju („UK” → „GB”); dla niepoprawnego tekstu zwraca null.</summary>
    public static string? Normalize(string? value)
    {
        var code = (value ?? string.Empty).Trim().ToUpperInvariant();
        if (code == "UK")
        {
            code = "GB";
        }

        return code.Length == 2 && code.All(char.IsAsciiLetterUpper) ? code : null;
    }

    /// <summary>
    /// Kod ISO kraju z tekstu: dwuliterowy kod (także „UK”), nazwa angielska albo polska. Null - nie rozpoznano (np. „Supranational”,
    /// „Eurozone”, pusty tekst).
    /// </summary>
    public static string? ToIso(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var value = text.Trim();
        if (CodeByName.TryGetValue(Key(value), out var code))
        {
            return code;
        }

        var upper = value.ToUpperInvariant();
        return upper.Length == 2 && PolishByCode.ContainsKey(upper) ? upper : null;
    }

    /// <summary>Klucz porównania nazw: bez wielkości liter, kropek i powtórzonych odstępów.</summary>
    private static string Key(string name) =>
        string.Join(' ', name.ToUpperInvariant().Replace(".", string.Empty, StringComparison.Ordinal).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
