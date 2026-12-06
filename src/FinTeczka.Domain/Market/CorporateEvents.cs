using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Market;

/// <summary>Dywidenda na akcję z dniem, od którego akcje są notowane bez prawa do niej (dzień „ex”).</summary>
public sealed record DividendPayment(DateOnly ExDate, decimal Amount);

/// <summary>
/// Historyczny punkt ceny docelowej analityków (konsensus na dany dzień, np. z Eulerpool): średnia i - gdy źródło je podaje - najniższa i najwyższa
/// cena docelowa tego dnia.
/// </summary>
public sealed record AnalystTargetHistoryPoint(DateOnly Date, decimal Price, decimal? Low = null, decimal? High = null);

/// <summary>
/// Wydarzenia spółki ze źródła notowań (Opis.txt pkt 61 i 68): najbliższe ogłoszenie wyników z prognozami analityków, najbliższa dywidenda
/// (dzień bez prawa do dywidendy i dzień wypłaty) oraz historia dywidend na akcję. Dane publiczne waloru, wspólne dla wszystkich użytkowników.
/// Daty bywają szacunkowe albo spóźnione - to dane orientacyjne, nie zastępują komunikatów spółki.
/// </summary>
public sealed record CorporateEvents
{
    /// <summary>Dzień ogłoszenia wyników (najbliższy znany).</summary>
    public DateOnly? EarningsDate { get; init; }
    /// <summary>Data wyników jest szacunkiem źródła, a nie terminem potwierdzonym przez spółkę.</summary>
    public bool EarningsEstimated { get; init; }
    /// <summary>Prognoza zysku na akcję: średnia analityków i widełki (w walucie raportowania spółki).</summary>
    public decimal? EpsEstimate { get; init; }
    public decimal? EpsLow { get; init; }
    public decimal? EpsHigh { get; init; }
    /// <summary>Prognoza przychodów - średnia analityków.</summary>
    public decimal? RevenueEstimate { get; init; }
    /// <summary>Pierwszy dzień notowań bez prawa do najbliższej (albo ostatniej) dywidendy.</summary>
    public DateOnly? ExDividendDate { get; init; }
    public DateOnly? DividendPayDate { get; init; }
    /// <summary>Dywidenda roczna na akcję według źródła (w walucie notowania).</summary>
    public decimal? DividendRate { get; init; }
    /// <summary>Dywidendy na akcję z ostatnich lat, od najstarszej.</summary>
    public IReadOnlyList<DividendPayment> Dividends { get; init; } = [];
    /// <summary>Przewidywania cen docelowych analityków na 12 miesięcy (min / średnia / maks w walucie notowania) oraz liczba analityków.</summary>
    public decimal? AnalystTargetLow { get; init; }
    public decimal? AnalystTargetMean { get; init; }
    public decimal? AnalystTargetHigh { get; init; }
    public int? AnalystCount { get; init; }
    /// <summary>Źródło cen docelowych analityków (np. „Eulerpool”); null - podstawowe źródło notowań (Yahoo Finance).</summary>
    public string? AnalystTargetSource { get; init; }
    /// <summary>Waluta cen docelowych analityków (po przeliczeniu na walutę główną, np. GBP zamiast GBp).</summary>
    public string? AnalystTargetCurrency { get; init; }
    /// <summary>
    /// Historia cen docelowych analityków źródła <see cref="AnalystTargetSource"/>: punkty podane przez źródło (Eulerpool - kilka ostatnich migawek)
    /// i zebrane przez program przy kolejnych odświeżeniach (<see cref="WithTargetHistory"/>), od najstarszego.
    /// </summary>
    public IReadOnlyList<AnalystTargetHistoryPoint> AnalystTargetHistory { get; init; } = [];
    /// <summary>
    /// Historia cen docelowych innych źródeł (nazwa źródła, pusta - źródło podstawowe → punkty), przechowana na czas, gdy ceny docelowe są
    /// z innego źródła (np. dzień awarii Eulerpool i ceny z Yahoo) - wraca, gdy tamto źródło znowu je poda.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<AnalystTargetHistoryPoint>> AnalystTargetHistoryArchive { get; init; } =
        new Dictionary<string, IReadOnlyList<AnalystTargetHistoryPoint>>();
    public DateTime UpdatedAtUtc { get; init; }
    /// <summary>Symbol notowań waloru, dla którego pobrano wydarzenia - po zmianie symbolu poprzedni wpis dotyczy innej spółki.</summary>
    public string? QuoteSymbol { get; init; }
    /// <summary>Pochodzenie danych.</summary>
    public DataOrigin Origin { get; init; }

    public bool HasEarnings(DateOnly today) => EarningsDate is { } date && date >= today;

    public bool HasAnalystTarget => AnalystTargetMean is > 0 || AnalystTargetHigh is > 0 || AnalystTargetLow is > 0;

    /// <summary>
    /// Ceny docelowe analityków są w walucie <paramref name="currency"/> (porównanie walut głównych - GBp i GBP to ta sama waluta). Bez zapisanej
    /// waluty - false: takich cen nie da się sprawdzić.
    /// </summary>
    public bool AnalystTargetsIn(string? currency) =>
        AnalystTargetCurrency is { Length: > 0 } own
        && string.Equals(Currencies.ToMajor(own).Currency, Currencies.ToMajor(currency).Currency, StringComparison.OrdinalIgnoreCase);

    /// <summary>Kopia bez cen docelowych analityków i ich historii (np. ceny w innej walucie niż walor).</summary>
    public CorporateEvents WithoutAnalystTargets() => this with
    {
        AnalystTargetLow = null, AnalystTargetMean = null, AnalystTargetHigh = null, AnalystCount = null, AnalystTargetSource = null,
        AnalystTargetCurrency = null, AnalystTargetHistory = [], AnalystTargetHistoryArchive = new Dictionary<string, IReadOnlyList<AnalystTargetHistoryPoint>>(),
    };

    /// <summary>Najwięcej punktów historii cen docelowych jednego źródła (zmiany konsensusu - od kilku do kilkuset rocznie).</summary>
    public const int MaxTargetHistory = 400;

    /// <summary>
    /// Historia cen docelowych zbierana przez program: punkty zapisane wcześniej dla tego samego źródła cen docelowych zostają (źródło podaje tylko
    /// kilka ostatnich - Eulerpool trzy migawki, Yahoo żadnej), punkty z tej odpowiedzi je uzupełniają albo poprawiają (ten sam dzień), a dzisiejsze
    /// ceny docelowe dochodzą jako punkt z dnia <paramref name="today"/>, gdy różnią się od ostatniego punktu (schodki - zmiany konsensusu).
    /// Historia innych źródeł z poprzedniego wpisu przechodzi do <see cref="AnalystTargetHistoryArchive"/>. Bez cen docelowych w tej odpowiedzi - bez zmian.
    /// </summary>
    public CorporateEvents WithTargetHistory(CorporateEvents? previous, DateOnly today)
    {
        if (!HasAnalystTarget)
        {
            return this;
        }

        static string Key(string? source) => source ?? string.Empty;
        var bySource = new Dictionary<string, IReadOnlyList<AnalystTargetHistoryPoint>>();
        if (previous is not null)
        {
            foreach (var (source, points) in previous.AnalystTargetHistoryArchive)
            {
                bySource[source] = points;
            }

            if (previous.AnalystTargetHistory.Count > 0)
            {
                bySource[Key(previous.AnalystTargetSource)] = previous.AnalystTargetHistory;
            }
        }

        var key = Key(AnalystTargetSource);
        var history = new SortedDictionary<DateOnly, AnalystTargetHistoryPoint>();
        foreach (var point in (bySource.GetValueOrDefault(key) ?? []).Concat(AnalystTargetHistory))
        {
            history[point.Date] = point;
        }

        // Dzisiejsza migawka (gdy źródło samo nie podało punktu z dziś): nowy punkt, gdy ceny różnią się od ostatniego punktu sprzed dziś;
        // kolejne odświeżenie tego samego dnia poprawia dzisiejszy punkt albo go usuwa, gdy ceny wróciły.
        if (AnalystTargetMean is > 0 and var mean && AnalystTargetHistory.All(p => p.Date != today))
        {
            var before = history.Values.LastOrDefault(p => p.Date < today);
            if (before is null || before.Price != mean || before.Low != AnalystTargetLow || before.High != AnalystTargetHigh)
            {
                history[today] = new AnalystTargetHistoryPoint(today, mean, AnalystTargetLow, AnalystTargetHigh);
            }
            else
            {
                history.Remove(today);
            }
        }

        bySource.Remove(key);
        return this with
        {
            AnalystTargetHistory = history.Values.TakeLast(MaxTargetHistory).ToList(),
            AnalystTargetHistoryArchive = bySource.ToDictionary(e => e.Key, e => (IReadOnlyList<AnalystTargetHistoryPoint>)e.Value.TakeLast(MaxTargetHistory).ToList()),
        };
    }

    /// <summary>
    /// Uzupełnia brakujące dane z drugiego źródła: najbliższe wyniki z prognozami, gdy tu nie ma przyszłego terminu, i dywidendy, gdy tu
    /// nie ma żadnej. Dane obecne zostają.
    /// </summary>
    public CorporateEvents Supplement(CorporateEvents other, DateOnly today)
    {
        var result = this;
        // Dane z usługi danych w wyniku - całość jak dane z usługi (poza kopią zapasową, usuwa je razem z nimi administrator).
        var origin = Origin == DataOrigin.Hub || other.Origin == DataOrigin.Hub ? DataOrigin.Hub : Origin;
        if (!HasEarnings(today) && other.HasEarnings(today))
        {
            result = result with
            {
                Origin = origin, EarningsDate = other.EarningsDate, EarningsEstimated = other.EarningsEstimated, EpsEstimate = other.EpsEstimate, EpsLow = other.EpsLow,
                EpsHigh = other.EpsHigh, RevenueEstimate = other.RevenueEstimate,
            };
        }

        if (Dividends.Count == 0 && other.Dividends.Count > 0)
        {
            result = result with
            {
                Origin = origin, Dividends = other.Dividends, ExDividendDate = ExDividendDate ?? other.ExDividendDate, DividendPayDate = DividendPayDate ?? other.DividendPayDate,
            };
        }

        if (!HasAnalystTarget && other.HasAnalystTarget)
        {
            result = result with
            {
                Origin = origin, AnalystTargetLow = other.AnalystTargetLow, AnalystTargetMean = other.AnalystTargetMean,
                AnalystTargetHigh = other.AnalystTargetHigh, AnalystCount = other.AnalystCount, AnalystTargetSource = other.AnalystTargetSource,
                AnalystTargetCurrency = other.AnalystTargetCurrency,
                AnalystTargetHistory = other.AnalystTargetHistory.Count > 0 ? other.AnalystTargetHistory : result.AnalystTargetHistory,
                AnalystTargetHistoryArchive = other.AnalystTargetHistoryArchive.Count > 0 ? other.AnalystTargetHistoryArchive : result.AnalystTargetHistoryArchive,
            };
        }
        else if (result.AnalystTargetHistory.Count == 0 && other.AnalystTargetHistory.Count > 0)
        {
            result = result with { Origin = origin, AnalystTargetHistory = other.AnalystTargetHistory };
        }

        return result;
    }

    /// <summary>Ostatnia wypłacona albo ogłoszona dywidenda na akcję.</summary>
    public decimal? LastDividend => Dividends.Count > 0 ? Dividends[^1].Amount : null;

    /// <summary>
    /// Dywidenda roczna na akcję: stawka roczna ze źródła (uwzględnia ostatnio ogłoszoną kwotę), a bez niej - suma z 12 miesięcy przed
    /// <paramref name="today"/> według dni „ex” (w dniu „ex” wypłata sprzed roku już z niej wypada, a nowej jeszcze nie ma w historii).
    /// </summary>
    public decimal? AnnualDividend(DateOnly today)
    {
        if (DividendRate is > 0)
        {
            return DividendRate;
        }

        var year = Dividends.Where(d => d.ExDate > today.AddYears(-1) && d.ExDate <= today).Sum(d => d.Amount);
        return year > 0 ? year : null;
    }

    /// <summary>
    /// Dywidendy oczekiwane w 12 miesiącach od <paramref name="today"/>: ogłoszona (dzień „ex” w przyszłości) i powtórzenie zeszłorocznych
    /// wypłat rok później - z tą samą kwotą na akcję. Wypłata ogłoszona zastępuje swoją zeszłoroczną odpowiedniczkę (ten sam termin ±45 dni).
    /// </summary>
    public IReadOnlyList<DividendPayment> ExpectedDividends(DateOnly today)
    {
        var until = today.AddYears(1);
        var expected = Dividends.Where(d => d.ExDate > today && d.ExDate <= until).ToList();
        if (ExDividendDate is { } announced && announced > today && announced <= until && expected.All(d => d.ExDate != announced)
            && (LastDividend ?? 0) > 0)
        {
            expected.Add(new DividendPayment(announced, LastDividend!.Value));
        }

        foreach (var past in Dividends.Where(d => d.ExDate > today.AddYears(-1) && d.ExDate <= today))
        {
            var repeat = past.ExDate.AddYears(1);
            if (repeat > today && repeat <= until && expected.All(d => Math.Abs(d.ExDate.DayNumber - repeat.DayNumber) > 45))
            {
                expected.Add(past with { ExDate = repeat });
            }
        }

        return expected.OrderBy(d => d.ExDate).ToList();
    }
}
