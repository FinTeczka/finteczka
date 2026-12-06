namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Wynik pobrania składanego z kilku zapytań: dane (null - źródło nic nie ma) i błąd pierwszego nieudanego zapytania (null - odpowiedziały
/// wszystkie). Z błędem dane bywają niepełne - wołający zostawia wtedy to, co miał wcześniej, i pyta ponownie przed zwykłym terminem.
/// </summary>
public sealed record SourceFetch<T>(T? Value, Exception? Error = null) where T : class;

/// <summary>
/// Przegląd spółki z Eulerpool (<c>equity/overview/{ISIN}</c>). Stopa dywidendy w procentach, kapitalizacja w milionach waluty spółki -
/// tak jak podaje je źródło.
/// </summary>
public sealed record CompanyOverviewInfo(
    string? Currency,
    decimal? Pe,
    decimal? Ps,
    decimal? DividendYieldPercent,
    decimal? MarketCap,
    decimal? Week52Low,
    decimal? Week52High,
    decimal? FairValueIncome,
    decimal? FairValueRevenue,
    int? AaqsScore,
    int? Employees,
    DateOnly? IpoDate,
    string? Industry,
    string? Description);

/// <summary>Rozbicie jakości spółki AAQS (<c>equity/aaqs/{ISIN}</c>); stopy wzrostu i rentowności w procentach.</summary>
public sealed record CompanyAaqsInfo(
    int Score,
    decimal? RevenueGrowth10Y,
    decimal? RevenueGrowth3Y,
    decimal? EbitGrowth10Y,
    decimal? EbitGrowth3Y,
    int? ProfitContinuity10Y,
    decimal? EbitMaxDrawdown10Y,
    decimal? NetDebtToEbit,
    decimal? ReturnOnEquity,
    decimal? Roce,
    decimal? ExpectedReturn);

/// <summary>Ocena literowa spółki i podoceny 1–5 (<c>datasets/rating/{ISIN}</c>).</summary>
public sealed record CompanyRatingInfo(
    DateOnly? Date,
    string Grade,
    int? PeScore,
    int? PbScore,
    int? DebtToEquityScore,
    int? RoeScore,
    int? RoaScore,
    int? DcfScore);

/// <summary>Kluczowe wskaźniki TTM (<c>datasets/ratios/{ISIN}</c>); marże i rentowności w procentach.</summary>
public sealed record CompanyRatiosInfo(
    DateOnly? AsOf,
    decimal? GrossMargin,
    decimal? EbitMargin,
    decimal? EbitdaMargin,
    decimal? NetMargin,
    decimal? CurrentRatio,
    decimal? QuickRatio,
    decimal? CashRatio,
    decimal? CashPerShare,
    decimal? AssetTurnover,
    decimal? DebtToEquity,
    decimal? ReturnOnEquity,
    decimal? ReturnOnAssets,
    decimal? FreeCashFlowPerShare);

/// <summary>Rok obrotowy z połączonych sprawozdań (<c>incomestatement</c>, <c>balancesheet</c>, <c>cashflowstatement</c>).</summary>
public sealed record AnnualFinancialRow(
    int Year,
    DateOnly Period,
    decimal? Revenue,
    decimal? GrossIncome,
    decimal? Ebit,
    decimal? NetIncome,
    decimal? DilutedEps,
    decimal? OperatingCashFlow,
    decimal? Capex,
    decimal? FreeCashFlow,
    decimal? Cash,
    decimal? Equity,
    decimal? TotalAssets,
    decimal? TotalDebt);

/// <summary>Zaskoczenie wynikowe EPS za kwartał (<c>calendar/earnings-surprises/{symbol}</c>).</summary>
public sealed record EarningsSurpriseRow(
    DateOnly Date,
    int? Year,
    int? Quarter,
    decimal? EpsEstimate,
    decimal? EpsActual,
    decimal? EpsDifference,
    decimal? SurprisePercent);

/// <summary>Ruch rekomendacyjny biura maklerskiego (<c>equity/analyst-grades/{ISIN}</c>).</summary>
public sealed record AnalystGradeRow(
    DateOnly Date,
    string Company,
    string Action,
    string? PreviousGrade,
    string? NewGrade);

/// <summary>Transakcja insidera (<c>equity/insider-trades/{ISIN}</c>).</summary>
public sealed record InsiderTradeRow(
    DateOnly Date,
    DateOnly? AnnouncementDate,
    string Name,
    decimal Shares,
    decimal Price,
    decimal Volume);

/// <summary>Znaczący akcjonariusz 13G/13D (<c>equity/beneficial-ownership/{ISIN}</c>).</summary>
public sealed record BeneficialOwnerRow(
    DateOnly? FilingDate,
    string ReportingPerson,
    decimal? PercentOfClass,
    string? SharesOwned,
    string? PersonType,
    string? Url);

/// <summary>Komplet danych analitycznych spółki z Eulerpool (Moduły B + C), pamiętany na 7 dni.</summary>
public sealed record CompanyInsights
{
    public string Isin { get; init; } = string.Empty;
    public string? Symbol { get; init; }
    public DateTime FetchedAtUtc { get; init; }

    /// <summary>
    /// Wersja odczytu, którą powstał pakiet (zapis sprzed tego pola - 0). Pakiet starszej wersji jest do odświeżenia od razu, bez czekania
    /// na termin: 1 - stopa dywidendy bez mnożenia przez 100 (starsze pakiety pokazywały np. 30% zamiast 0,3%).
    /// </summary>
    public int Version { get; init; }

    public const int CurrentVersion = 1;

    public CompanyOverviewInfo? Overview { get; init; }
    public CompanyAaqsInfo? Aaqs { get; init; }
    public CompanyRatingInfo? Rating { get; init; }
    public CompanyRatiosInfo? Ratios { get; init; }
    public IReadOnlyList<AnnualFinancialRow> Annuals { get; init; } = [];
    public IReadOnlyList<EarningsSurpriseRow> Surprises { get; init; } = [];
    public IReadOnlyList<AnalystGradeRow> AnalystGrades { get; init; } = [];
    public IReadOnlyList<InsiderTradeRow> InsiderTrades { get; init; } = [];
    public IReadOnlyList<BeneficialOwnerRow> BeneficialOwners { get; init; } = [];

    /// <summary>Po nieudanym albo niepełnym pobraniu: kiedy pytać ponownie (przed zwykłym terminem); null - pobranie było pełne.</summary>
    public DateTime? RetryAfterUtc { get; init; }

    /// <summary>Pakiet z brakami uzupełnionymi z poprzedniego - po nieudanej części zapytań nowe dane nie kasują tego, co było.</summary>
    public CompanyInsights WithMissingFrom(CompanyInsights? previous) => previous is null ? this : this with
    {
        Symbol = Symbol ?? previous.Symbol,
        Overview = Overview ?? previous.Overview,
        Aaqs = Aaqs ?? previous.Aaqs,
        Rating = Rating ?? previous.Rating,
        Ratios = Ratios ?? previous.Ratios,
        Annuals = Annuals.Count > 0 ? Annuals : previous.Annuals,
        Surprises = Surprises.Count > 0 ? Surprises : previous.Surprises,
        AnalystGrades = AnalystGrades.Count > 0 ? AnalystGrades : previous.AnalystGrades,
        InsiderTrades = InsiderTrades.Count > 0 ? InsiderTrades : previous.InsiderTrades,
        BeneficialOwners = BeneficialOwners.Count > 0 ? BeneficialOwners : previous.BeneficialOwners,
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAnyData => Overview is not null || Aaqs is not null || Rating is not null || Ratios is not null
        || Annuals.Count > 0 || Surprises.Count > 0 || AnalystGrades.Count > 0 || InsiderTrades.Count > 0 || BeneficialOwners.Count > 0;
}

/// <summary>Aktualny odczyt indeksu Fear &amp; Greed.</summary>
public sealed record FearGreedInfo(decimal Value, string Rating, DateTime UpdatedAtUtc);

/// <summary>Punkt dzienny historii Fear &amp; Greed.</summary>
public sealed record FearGreedPoint(DateOnly Date, decimal Value, string Rating);

/// <summary>Nadchodzące wydarzenie makroekonomiczne (<c>calendar/economic-calendar</c>).</summary>
public sealed record EconomicEventRow(DateOnly Date, string Name, string? Notes);

/// <summary>Puls rynku z Eulerpool (Moduł D): Fear &amp; Greed + kalendarz makro.</summary>
public sealed record MarketPulse
{
    public DateTime FetchedAtUtc { get; init; }
    public FearGreedInfo? FearGreed { get; init; }
    public IReadOnlyList<FearGreedPoint> History { get; init; } = [];
    public IReadOnlyList<EconomicEventRow> EconomicEvents { get; init; } = [];

    /// <summary>Puls z brakami uzupełnionymi z poprzedniego (nieudana część zapytań nie kasuje tego, co było).</summary>
    public MarketPulse WithMissingFrom(MarketPulse? previous) => previous is null ? this : this with
    {
        FearGreed = FearGreed ?? previous.FearGreed,
        History = History.Count > 0 ? History : previous.History,
        EconomicEvents = EconomicEvents.Count > 0 ? EconomicEvents : previous.EconomicEvents,
    };

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAnyData => FearGreed is not null || History.Count > 0 || EconomicEvents.Count > 0;
}

/// <summary>
/// Dostawca danych analitycznych i pulsu rynku z Eulerpool (darmowy klucz administratora). Pyta go tylko źródło danych
/// (<c>LocalMarketDataSource</c>), które zapisuje wynik w dzienniku źródeł. Odrzucony klucz i wyczerpany limit to wyjątki; błąd pojedynczego
/// zapytania (sieć, odpowiedź nie do odczytania) trafia do <see cref="SourceFetch{T}.Error"/> razem z tym, co udało się pobrać.
/// </summary>
public interface IEulerpoolInsightsProvider
{
    /// <summary>Nazwa dostawcy w dzienniku źródeł.</summary>
    string Name => "Eulerpool";

    Task<bool> IsEnabledAsync(CancellationToken ct = default);

    Task<SourceFetch<CompanyInsights>> GetCompanyInsightsAsync(string isin, string? quoteSymbol, CancellationToken ct = default);

    Task<SourceFetch<MarketPulse>> GetMarketPulseAsync(DateOnly today, CancellationToken ct = default);
}
