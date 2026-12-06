using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Valuation;

/// <summary>Wynik kwartału: zysk na akcję (skorygowany, jak w konsensusie analityków) i przychody; koniec kwartału obrotowego.</summary>
public sealed class QuarterlyFigure
{
    public DateOnly FiscalEnd { get; set; }
    public DateOnly? ReportedDate { get; set; }
    public decimal? Eps { get; set; }
    public decimal? Revenue { get; set; }
}

/// <summary>Konsensus prognoz analityków na rok albo kwartał obrotowy kończący się <see cref="FiscalEnd"/>.</summary>
public sealed class ConsensusEstimate
{
    public DateOnly FiscalEnd { get; set; }
    public bool FiscalYear { get; set; }
    public decimal? Eps { get; set; }
    public decimal? Revenue { get; set; }
    public int? EpsAnalysts { get; set; }
}

/// <summary>Liczba akcji (rozwodniona) na dzień.</summary>
public sealed class SharesFigure
{
    public DateOnly Date { get; set; }
    public decimal Diluted { get; set; }
}

/// <summary>Podział akcji: od <see cref="Date"/> jedna stara akcja to <see cref="Ratio"/> nowych (scalenie - ułamek).</summary>
public sealed class StockSplit
{
    public DateOnly Date { get; set; }
    public decimal Ratio { get; set; }
}

/// <summary>Dane spółki potrzebne do ceny docelowej: wyniki kwartalne, prognozy, liczba akcji i splity.</summary>
public sealed class CompanyFundamentals
{
    public List<QuarterlyFigure> Quarters { get; set; } = [];
    public List<ConsensusEstimate> Estimates { get; set; } = [];
    public List<SharesFigure> Shares { get; set; } = [];
    public List<StockSplit> Splits { get; set; } = [];
    /// <summary>
    /// Podziałów akcji nie udało się pobrać (błąd źródła notowań) - <see cref="Splits"/> to ostatnie znane, kolejna próba od tej chwili;
    /// null - podziały aktualne.
    /// </summary>
    public DateTime? SplitsRetryAfterUtc { get; set; }
    /// <summary>Waluta sprawozdań (przychodów); null - nieznana.</summary>
    public string? Currency { get; set; }
    /// <summary>Średnia cena docelowa analityków (konsensus na 12 miesięcy); null - brak.</summary>
    public decimal? AnalystTargetPrice { get; set; }
    /// <summary>Najniższa i najwyższa cena docelowa analityków (widełki konsensusu na 12 miesięcy); null - brak.</summary>
    public decimal? AnalystTargetLow { get; set; }
    public decimal? AnalystTargetHigh { get; set; }
    /// <summary>Historyczna seria średniej ceny docelowej analityków (z Eulerpool).</summary>
    public List<Market.AnalystTargetHistoryPoint>? AnalystTargetHistory { get; set; }
    /// <summary>Źródło średniej ceny docelowej, gdy to nie dostawca prognoz (np. „Eulerpool”); null - dostawca prognoz.</summary>
    public string? AnalystTargetSource { get; set; }
    /// <summary>Dzień, na który źródło podało średnią cenę docelową (null - nieznany albo bieżący).</summary>
    public DateOnly? AnalystTargetDate { get; set; }
    /// <summary>Dostawca nie udostępnia średniej ceny docelowej (np. tylko w płatnym planie).</summary>
    public bool AnalystTargetUnavailable { get; set; }
    /// <summary>Dane pobrane z pytaniem o średnią cenę docelową (zapisane przez starszą wersję - bez niego).</summary>
    public bool AnalystTargetRequested { get; set; }
}

/// <summary>
/// Dane spółki pobrane od dostawcy (wspólne dla wszystkich użytkowników, jak katalog walorów) - zapisane, bo darmowy limit zapytań
/// jest dzienny, a prognozy zmieniają się wolno. <see cref="DataJson"/> to <see cref="CompanyFundamentals"/> w JSON-ie.
/// </summary>
public class InstrumentFundamentals : Entity
{
    public Guid InstrumentId { get; set; }
    /// <summary>Symbol u dostawcy - po zmianie symbolu notowań waloru dane trzeba pobrać od nowa.</summary>
    public string Symbol { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public DateTime FetchedAtUtc { get; set; }
    /// <summary>Pochodzenie danych spółki.</summary>
    public Instruments.DataOrigin Origin { get; set; }
    public string? DataJson { get; set; }
    /// <summary>Dostawca nie ma danych spółki - kolejna próba dopiero po kilku dniach.</summary>
    public string? Error { get; set; }
}

/// <summary>
/// Założenia użytkownika do ceny docelowej waloru - nadpisują wartości wyliczone z danych dostawcy (puste = automatycznie).
/// Prywatne: każdy użytkownik ma własne.
/// </summary>
public class TargetPriceAssumption : Entity, ISealedEntity
{
    public Guid UserId { get; set; }
    public Guid InstrumentId { get; set; }
    public decimal? Eps { get; set; }
    public decimal? RevenuePerShare { get; set; }
    public decimal? PeMedian { get; set; }
    public decimal? PeHigh { get; set; }
    public decimal? PeLow { get; set; }
    public decimal? PsMedian { get; set; }
    public decimal? PsHigh { get; set; }
    /// <summary>Sposób odczytu historycznych mnożników (null - domyślny: kanał trendu).</summary>
    public MultipleMethod? Method { get; set; }
    /// <summary>Okres historii mnożników w latach (null - domyślne 10).</summary>
    public int? HistoryYears { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Prognozy i mnożniki - kluczem profilu użytkownika (<see cref="ISealedEntity"/>); sposób odczytu i okres historii są jawne.</summary>
    public string? Sealed { get; set; }

    public bool IsEmpty => Eps is null && RevenuePerShare is null && PeMedian is null && PeHigh is null && PeLow is null && PsMedian is null && PsHigh is null
                           && Method is null && HistoryYears is null;
}
