using FinTeczka.Domain.Estates;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Components.Estates;

/// <summary>Teksty i kolory stanów nieruchomości - wspólne dla listy kafelków i stron szczegółów.</summary>
public static class EstateFormat
{
    /// <summary>Klasa etykiety (chip) dla stanu terminu.</summary>
    public static string Chip(DeadlineState state) => state switch
    {
        DeadlineState.Overdue => "neg",
        DeadlineState.DueSoon => "warn",
        _ => "pos",
    };

    /// <summary>Termin słownie: „po terminie od 05.09.2026”, „do 20.11.2026 (za 11 dni)” albo sama data.</summary>
    /// <param name="today">Dziś z <c>IAppClock.Today</c> (czas polski; testy ustawiają zegar).</param>
    public static string Due(DateOnly date, DeadlineState state, DateOnly today)
    {
        var days = date.DayNumber - today.DayNumber;
        return state switch
        {
            DeadlineState.Overdue => $"po terminie od {Fmt.Date(date)}",
            DeadlineState.DueSoon => days == 0 ? $"dziś ({Fmt.Date(date)})" : $"do {Fmt.Date(date)} (za {Fmt.Count(days, "dzień", "dni", "dni")})",
            _ => $"do {Fmt.Date(date)}",
        };
    }

    public static string Due(EstateDeadline deadline, DateOnly today) => Due(deadline.Date, deadline.State, today);

    /// <summary>Ochrona ubezpieczeniowa słownie: „do 30.11.2026”, „wygasła 31.10.2026”, „brak polisy”.</summary>
    public static string Coverage(InsuranceCoverage? coverage) => CoverageDate(coverage) is { } date
        ? $"{(coverage!.CoveredUntil is null ? "wygasła" : "do")} {Fmt.Date(date)}"
        : CoverageState(coverage);

    /// <summary>Ostatni dzień ochrony (trwającej albo wygasłej); null - brak polisy albo polisa jeszcze nieaktywna.</summary>
    public static DateOnly? CoverageDate(InsuranceCoverage? coverage) => coverage switch
    {
        { CoveredUntil: { } until } => until,
        { LapsedOn: { } lapsed } => lapsed.AddDays(-1),
        _ => null,
    };

    /// <summary>Stan ochrony do podpisu daty z <see cref="CoverageDate"/>: „koniec ochrony”, „ochrona wygasła”, „brak polisy”.</summary>
    public static string CoverageState(InsuranceCoverage? coverage) => coverage switch
    {
        null => "brak polisy",
        { CoveredUntil: not null } => "koniec ochrony",
        { LapsedOn: not null } => "ochrona wygasła",
        _ => "polisa jeszcze nieaktywna",
    };

    /// <summary>Stopa zwrotu (ułamek) w procentach bez znaku plus: „4,25%”.</summary>
    public static string Yield(decimal? value) => value is { } v ? (v * 100).ToString("N2", Fmt.Pl) + "%" : "—";

    /// <summary>Powierzchnia z częściami metra tylko wtedy, gdy są: „148 m²”, „48,5 m²”.</summary>
    public static string Area(decimal area) => area.ToString("#,0.##", Fmt.Pl) + " m²";

    /// <summary>Powierzchnie do podpisu kafelka: „148 m² · działka 920 m²”, sama użytkowa albo sama działka; null - brak obu.</summary>
    public static string? Areas(Estate estate) => (estate.Area, estate.PlotArea) switch
    {
        ({ } usable, { } plot) => $"{Area(usable)} · działka {Area(plot)}",
        ({ } usable, null) => Area(usable),
        (null, { } plot) => $"działka {Area(plot)}",
        _ => null,
    };

    /// <summary>Wartość nieruchomości z opisem źródła: szacowana albo cena zakupu.</summary>
    public static string ValueSource(Estate estate) =>
        estate.EstimatedValue is not null ? "szacowana wartość" : estate.PurchasePrice is not null ? "cena zakupu" : "wartość nieznana";
}
