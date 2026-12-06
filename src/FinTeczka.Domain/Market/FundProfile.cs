using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Market;

/// <summary>Rodzaj pozycji w składzie funduszu.</summary>
public enum FundAssetClass
{
    Stock,
    Bond,
    Cash,
    Other,
    /// <summary>Inny fundusz (fundusz funduszy) - źródło rozwija go na jego własne pozycje, o ile potrafi.</summary>
    Fund,
}

/// <summary>
/// Pozycja funduszu według źródła: udział w aktywach funduszu (ułamek) oraz - o ile źródło je podaje - kraj (ISO 3166 alfa-2),
/// sektor (polska nazwa z <see cref="InstrumentSectors"/>) i identyfikatory.
/// </summary>
public sealed record FundPosition(string Name, decimal Weight)
{
    public string? Isin { get; init; }
    public string? Ticker { get; init; }
    public string? Country { get; init; }
    public string? Sector { get; init; }
    public FundAssetClass Class { get; init; } = FundAssetClass.Stock;
}

/// <summary>
/// Skład funduszu albo ETF-u „na wskroś”: udziały krajów, sektorów i klas aktywów w aktywach funduszu (ułamki) oraz największe pozycje.
/// Dane publiczne - wspólne dla wszystkich użytkowników (ustawienie globalne <see cref="Settings.SettingKeys.FundProfiles"/>).
/// </summary>
public sealed record FundProfile
{
    /// <summary>Tyle największych pozycji zostaje w zapisie.</summary>
    public const int TopCount = 30;
    public const string BondSector = "Obligacje";
    public const string CashSector = "Gotówka i inne";
    /// <summary>Akcje, których sektora źródło nie podało (ta sama etykieta co dla spółek bez sektora w katalogu).</summary>
    public const string NoSector = Portfolio.ExposureCalculator.NoSector;

    /// <summary>Skąd pochodzi skład, np. „Vanguard”, „iShares”, „Yahoo”.</summary>
    public string Source { get; init; } = string.Empty;
    /// <summary>Dzień, na który źródło podało skład.</summary>
    public DateOnly? AsOf { get; init; }
    public DateTime UpdatedAtUtc { get; init; }
    /// <summary>Pochodzenie danych.</summary>
    public DataOrigin Origin { get; init; }
    /// <summary>ISIN waloru w chwili pobrania składu: po jego dopisaniu albo zmianie skład pobiera się od nowa (emitent jest pytany po ISIN).</summary>
    public string? QueriedIsin { get; init; }
    /// <summary>
    /// Liczba różnych pozycji (akcji i obligacji) w składzie źródła; ten sam papier z kilku funduszy składowych liczy się raz - po ISIN,
    /// a gdy źródło go nie podaje, po nazwie emitenta (wtedy wszystkie obligacje jednego emitenta to jedna pozycja). 0 - źródło podaje same
    /// podziały, bez listy pozycji.
    /// </summary>
    public int Holdings { get; init; }
    /// <summary>Kraj (ISO) → udział w aktywach funduszu.</summary>
    public IReadOnlyDictionary<string, decimal> Countries { get; init; } = new Dictionary<string, decimal>();
    /// <summary>Sektor (akcje według sektorów, obligacje i gotówka pod własnymi nazwami) → udział w aktywach funduszu.</summary>
    public IReadOnlyDictionary<string, decimal> Sectors { get; init; } = new Dictionary<string, decimal>();
    /// <summary>Klasa aktywów (nazwa z <see cref="FundAssetClass"/>) → udział w aktywach funduszu.</summary>
    public IReadOnlyDictionary<string, decimal> Classes { get; init; } = new Dictionary<string, decimal>();
    public IReadOnlyList<FundPosition> Top { get; init; } = [];
    /// <summary>Kraje wpisane ręcznie przez właściciela portfela (zastępują kraje ze źródła).</summary>
    public bool ManualCountries { get; init; }

    // --- Metadane ETF-u (Eulerpool etf/profile): koszt roczny TER, aktywa AUM, emitent, domicyl, indeks ---
    /// <summary>Roczny koszt funduszu TER w procentach (np. 0,22 = 0,22% rocznie); null - nieznany.</summary>
    public decimal? ExpenseRatioPercent { get; init; }
    /// <summary>Wartość aktywów pod zarządzaniem (AUM) w <see cref="AumCurrency"/>.</summary>
    public decimal? Aum { get; init; }
    public string? AumCurrency { get; init; }
    public string? Issuer { get; init; }
    public string? Domicile { get; init; }
    public string? TrackingIndex { get; init; }
    /// <summary>Stopa dywidendy funduszu w procentach.</summary>
    public decimal? DividendYieldPercent { get; init; }
    public DateOnly? InceptionDate { get; init; }
    public bool IsLeveraged { get; init; }
    public bool IsInverse { get; init; }

    public bool HasCountries => Countries.Count > 0;
    public bool HasSectors => Sectors.Count > 0;
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasMetadata => ExpenseRatioPercent is not null || Aum is not null || Issuer is not null || TrackingIndex is not null || Domicile is not null;
    /// <summary>Udział akcji, których sektora źródło nie podało.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public decimal UnassignedSectorShare => Sectors.GetValueOrDefault(NoSector);
    /// <summary>Wpis bez danych: żadne źródło nie zna funduszu (zapisany, żeby nie pytać o niego przy każdym odświeżeniu).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Countries.Count == 0 && Sectors.Count == 0 && Top.Count == 0 && !HasMetadata;

    /// <summary>Dopisuje parametry ETF-u (TER, AUM, emitent, indeks…) bez nadpisywania składu krajów/sektorów/pozycji.</summary>
    public FundProfile WithMetadata(FundProfile meta) => this with
    {
        ExpenseRatioPercent = meta.ExpenseRatioPercent ?? ExpenseRatioPercent,
        Aum = meta.Aum ?? Aum,
        AumCurrency = meta.AumCurrency ?? AumCurrency,
        Issuer = meta.Issuer ?? Issuer,
        Domicile = meta.Domicile ?? Domicile,
        TrackingIndex = meta.TrackingIndex ?? TrackingIndex,
        DividendYieldPercent = meta.DividendYieldPercent ?? DividendYieldPercent,
        InceptionDate = meta.InceptionDate ?? InceptionDate,
        IsLeveraged = meta.IsLeveraged || IsLeveraged,
        IsInverse = meta.IsInverse || IsInverse,
    };

    /// <summary>
    /// Składa profil z listy pozycji. Udziały ujemne (np. druga noga kontraktu walutowego) i zerowe są pomijane; pozostałe nie są
    /// przeliczane do 100% - reszta to gotówka i pozycje bez kraju albo sektora.
    /// </summary>
    public static FundProfile FromHoldings(string source, DateOnly? asOf, IEnumerable<FundPosition> holdings, DateTime updatedAtUtc)
    {
        var countries = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var sectors = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var classes = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var positions = new Dictionary<string, FundPosition>(StringComparer.OrdinalIgnoreCase);
        foreach (var holding in holdings.Where(h => h.Weight > 0))
        {
            var kind = holding.Class == FundAssetClass.Fund ? FundAssetClass.Other : holding.Class;
            Add(classes, kind.ToString(), holding.Weight);
            if (kind is FundAssetClass.Stock or FundAssetClass.Bond && holding.Country is { Length: 2 } country)
            {
                Add(countries, country, holding.Weight);
            }

            var sector = kind switch
            {
                FundAssetClass.Bond => BondSector,
                FundAssetClass.Stock => holding.Sector is { Length: > 0 } ? holding.Sector : NoSector,
                _ => CashSector,
            };
            if (sector is { Length: > 0 })
            {
                Add(sectors, sector, holding.Weight);
            }

            if (kind is FundAssetClass.Stock or FundAssetClass.Bond)
            {
                // Ta sama spółka z kilku funduszy składowych (fundusz funduszy) to jedna pozycja.
                var key = holding.Isin ?? holding.Name;
                positions[key] = positions.TryGetValue(key, out var known) ? known with { Weight = known.Weight + holding.Weight } : holding;
            }
        }

        return new FundProfile
        {
            Source = source,
            AsOf = asOf,
            UpdatedAtUtc = updatedAtUtc,
            Holdings = positions.Count,
            Countries = Rounded(countries),
            Sectors = Rounded(sectors),
            Classes = Rounded(classes),
            Top = positions.Values.OrderByDescending(h => h.Weight).Take(TopCount).Select(h => h with { Weight = Math.Round(h.Weight, 6) }).ToList(),
        };

        static void Add(Dictionary<string, decimal> target, string key, decimal weight) => target[key] = target.GetValueOrDefault(key) + weight;
        static Dictionary<string, decimal> Rounded(Dictionary<string, decimal> source) =>
            source.Where(p => p.Value >= 0.00005m).OrderByDescending(p => p.Value).ToDictionary(p => p.Key, p => Math.Round(p.Value, 4));
    }

    /// <summary>
    /// Akcje bez sektora (<see cref="NoSector"/>) rozłożone na sektory części akcyjnej z innego źródła, w ich proporcjach; obligacje, gotówka i akcje
    /// z sektorem zostają. Bez sektorów akcji w <paramref name="sectors"/> albo bez akcji bez sektora - profil bez zmian (ten sam obiekt).
    /// </summary>
    public FundProfile WithEquitySectors(IReadOnlyDictionary<string, decimal> sectors)
    {
        var equity = sectors.Where(s => s.Key is not (BondSector or CashSector or NoSector) && s.Value > 0).ToList();
        var total = equity.Sum(s => s.Value);
        if (total <= 0 || UnassignedSectorShare <= 0)
        {
            return this;
        }

        var result = Sectors.Where(s => s.Key != NoSector).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal);
        foreach (var (sector, share) in equity)
        {
            result[sector] = result.GetValueOrDefault(sector) + Math.Round(share / total * UnassignedSectorShare, 4);
        }

        return this with { Sectors = result.OrderByDescending(s => s.Value).ToDictionary(s => s.Key, s => s.Value, StringComparer.Ordinal) };
    }

    /// <summary>
    /// Czy pozycja to instrument pochodny albo kontrakt walutowy („CT.FOREX”, „FX”, „Futures”, „Swap”…): jej udział to wartość kontraktu,
    /// a nie ulokowane aktywa, więc do składu nie wchodzi.
    /// </summary>
    public static bool IsDerivative(string? raw)
    {
        var text = (raw ?? string.Empty).Trim().ToUpperInvariant();
        return text is "FX" || text.StartsWith("CT.", StringComparison.Ordinal) || text.StartsWith("DE.", StringComparison.Ordinal)
               || DerivativeWords.Any(p => text.Contains(p, StringComparison.Ordinal));
    }

    private static readonly string[] DerivativeWords = ["FOREX", "FORWARD", "FUTURE", "SWAP", "DERIVAT", "OPTION"];

    /// <summary>Rozpoznaje rodzaj pozycji z opisu źródła („Equity”, „Fixed Income”, „EQ.STOCK”, „Cash”…); nieznany - <paramref name="fallback"/>.</summary>
    public static FundAssetClass ParseClass(string? raw, FundAssetClass fallback = FundAssetClass.Other)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var text = raw.Trim().ToUpperInvariant();
        bool Has(params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.Ordinal));
        return text switch
        {
            _ when Has("ETF", "FUND", "INVESTMENT VEHICLE") && !Has("MONEY") => FundAssetClass.Fund,
            _ when text.StartsWith("EQ", StringComparison.Ordinal) || Has("STOCK", "SHARE", "REIT", "RECEIPT", "AKTIE") => FundAssetClass.Stock,
            _ when text.StartsWith("FI.", StringComparison.Ordinal) || Has("BOND", "FIXED", "DEBT", "NOTE", "BILL", "TREASUR", "GOVERN", "CORPORATE", "ANLEIHE") => FundAssetClass.Bond,
            _ when Has("CASH", "MONEY", "CRNY", "CURRENCY", "LIQUID") => FundAssetClass.Cash,
            _ => fallback,
        };
    }
}
