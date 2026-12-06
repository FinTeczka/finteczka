using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Domain.Calendar;

namespace FinTeczka.Domain.Market;

/// <summary>Miejsce własnego źródła notowań w kolejności źródeł (Opis.txt pkt 86).</summary>
public enum CustomQuotePlacement
{
    /// <summary>Przed dostawcą podstawowym (Yahoo) - główne źródło walorów, które zna (np. GPW z pliku domu maklerskiego).</summary>
    BeforePrimary = 0,
    /// <summary>Zapas: tylko dla walorów bez kursu od dostawcy podstawowego i Eulerpool (przed arkuszem Google).</summary>
    Backup = 1,
}

/// <summary>
/// Kolumny wskazane ręcznie: nazwa pola JSON albo nagłówka tabeli (wielkość liter, znaki diakrytyczne i interpunkcja bez znaczenia).
/// Puste pole - rozpoznanie samoczynne po typowych nazwach.
/// </summary>
public sealed record CustomQuoteColumns
{
    public string? Ticker { get; init; }
    public string? Isin { get; init; }
    public string? Price { get; init; }
    public string? PreviousClose { get; init; }
    public string? Currency { get; init; }
    public string? Time { get; init; }
}

/// <summary>
/// Własne źródło notowań (Opis.txt pkt 86): adres pliku z kursami wielu walorów naraz (JSON, tabela HTML, arkusz XLS/XLSX, CSV) dodany przez
/// administratora instalacji - program nie zna adresów żadnego dostawcy. Jedno zapytanie na cykl daje kursy wszystkich walorów z pliku,
/// a harmonogram (<see cref="CustomQuoteSchedule"/>) chroni serwer dostawcy: co najmniej co <see cref="CustomQuoteSchedule.MinIntervalMinutes"/> minut,
/// z losowym opóźnieniem, domyślnie tylko w godzinach sesji.
/// </summary>
public sealed record CustomQuoteSource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public bool Enabled { get; init; } = true;
    public CustomQuotePlacement Placement { get; init; } = CustomQuotePlacement.BeforePrimary;
    public int IntervalMinutes { get; init; } = CustomQuoteSchedule.MinIntervalMinutes;
    /// <summary>Pobieranie tylko w dni sesji GPW między <see cref="SessionStart"/> a <see cref="SessionEnd"/> (czas polski).</summary>
    public bool SessionOnly { get; init; } = true;
    public TimeOnly SessionStart { get; init; } = new(9, 0);
    public TimeOnly SessionEnd { get; init; } = new(17, 30);
    /// <summary>Waluta kursów, gdy plik nie ma kolumny waluty (albo jest pusta).</summary>
    public string Currency { get; init; } = "PLN";
    /// <summary>Przyrostek symbolu notowań walorów z tego źródła (np. „.WA”): symbol z pliku + przyrostek = symbol waloru, gdy plik nie ma ISIN.</summary>
    public string SymbolSuffix { get; init; } = ".WA";
    public CustomQuoteColumns Columns { get; init; } = new();
    /// <summary>
    /// Adres pliku z kursami na wybrany dzień - do uzupełniania brakujących dni w historii walorów, które źródło zna: w miejscu daty
    /// <c>{data}</c> (rrrr-mm-dd) albo <c>{data:format}</c> (np. <c>{data:dd.MM.yyyy}</c>); puste - bez uzupełniania (<see cref="CustomQuoteSchedule.HistoryUrlFor"/>).
    /// </summary>
    public string? HistoryUrl { get; init; }
    /// <summary>Luki w historii uzupełniane najwyżej tyle dni wstecz.</summary>
    public int HistoryDays { get; init; } = CustomQuoteSchedule.DefaultHistoryDays;
    /// <summary>
    /// Adres świec z ciągu dnia jednego waloru - wykresy „1D” i „1T” na stronie waloru (<see cref="CustomQuoteSchedule.IntradayUrlFor"/>):
    /// <c>{symbol}</c> - symbol waloru w pliku źródła, <c>{interwal}</c> - minuty świecy (5 dla „1D”, 30 dla „1T”), <c>{od}</c> i <c>{do}</c> -
    /// zakres w sekundach od 1970; puste - wykresy z Yahoo.
    /// </summary>
    public string? IntradayUrl { get; init; }
}

/// <summary>Stan pobierania własnego źródła - osobno od ustawień, żeby zapis ustawień nie gubił harmonogramu i odwrotnie.</summary>
public sealed record CustomQuoteSourceState
{
    public DateTime? LastAttemptUtc { get; init; }
    public DateTime? LastSuccessUtc { get; init; }
    /// <summary>Najwcześniejsza chwila kolejnego zapytania (odstęp, losowe opóźnienie, przerwa po błędzie).</summary>
    public DateTime? NextAttemptUtc { get; init; }
    /// <summary>Nieudane pobrania pod rząd - wydłużają przerwę (<see cref="CustomQuoteSchedule.NextAttempt"/>).</summary>
    public int Failures { get; init; }
    public string? LastError { get; init; }
    /// <summary>Znaczniki odpowiedzi do zapytania warunkowego - serwer odpowiada „bez zmian” bez przesyłania pliku.</summary>
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    /// <summary>Rozpoznany format i liczba wierszy z kursem przy ostatnim udanym pobraniu.</summary>
    public string? Format { get; init; }
    public int Rows { get; init; }

    /// <summary>Najwcześniejsza chwila kolejnego zapytania o dzień z przeszłości (osobny harmonogram, ten sam odstęp i okno co kursy bieżące).</summary>
    public DateTime? HistoryNextAttemptUtc { get; init; }
    public DateTime? HistoryLastSuccessUtc { get; init; }
    public int HistoryFailures { get; init; }
    public string? HistoryLastError { get; init; }
    /// <summary>Dni już pobrane z adresu z datą - o ten sam dzień program nie pyta drugi raz (także gdy plik nie miał kursu brakującego waloru).</summary>
    public IReadOnlyList<DateOnly> HistoryDone { get; init; } = [];
    /// <summary>
    /// Walory znane źródłu, gdy ostatnio nie było luk do uzupełnienia - nowy walor z luką (np. obligacja po wpisaniu nominału) zaczyna przegląd dni
    /// od nowa (<see cref="HistoryDone"/> pobierano bez niego).
    /// </summary>
    public IReadOnlyList<Guid> HistoryKnown { get; init; } = [];
    /// <summary>Notowania dopisane do historii z adresu z datą (łącznie).</summary>
    public int HistoryPoints { get; init; }
}

/// <summary>
/// Harmonogram własnych źródeł notowań (Opis.txt pkt 86) - żeby instalacje wielu użytkowników nie pytały serwera dostawcy w tej samej sekundzie
/// i częściej, niż to potrzebne. Czas polski (sesja GPW).
/// </summary>
public static partial class CustomQuoteSchedule
{
    /// <summary>Najkrótszy odstęp między zapytaniami do jednego źródła - ustawienia krótszego nie da się zapisać.</summary>
    public const int MinIntervalMinutes = 15;
    public const int MaxIntervalMinutes = 1440;
    /// <summary>Losowe opóźnienie dokładane do każdego odstępu: 0 - tyle sekund.</summary>
    public const int MaxJitterSeconds = 180;
    /// <summary>Najdłuższa przerwa po kolejnych błędach.</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(6);
    public const int DefaultHistoryDays = 30;
    public const int MaxHistoryDays = 365;
    /// <summary>Tyle ostatnich pobranych dni pamięta stan źródła (<see cref="CustomQuoteSourceState.HistoryDone"/>).</summary>
    public const int MaxHistoryDone = 400;

    /// <summary>Odstęp źródła w dozwolonym zakresie (starszy zapis albo ręcznie zmieniona baza nie skróci go poniżej minimum).</summary>
    public static int Interval(CustomQuoteSource source) => Math.Clamp(source.IntervalMinutes, MinIntervalMinutes, MaxIntervalMinutes);

    /// <summary>Czy o tej porze (czas polski) wolno pytać źródło: zawsze albo w dzień sesji GPW w godzinach okna.</summary>
    public static bool InWindow(CustomQuoteSource source, DateTime localNow)
    {
        if (!source.SessionOnly)
        {
            return true;
        }

        var time = TimeOnly.FromDateTime(localNow);
        return HolidayCalendars.IsWseSessionDay(DateOnly.FromDateTime(localNow)) && time >= source.SessionStart && time <= source.SessionEnd;
    }

    /// <summary>Początek najbliższego okna od chwili <paramref name="localNow"/> (ona sama, gdy okno trwa) - do uśpienia zadania poza sesją.</summary>
    public static DateTime NextWindowStart(CustomQuoteSource source, DateTime localNow)
    {
        if (InWindow(source, localNow))
        {
            return localNow;
        }

        var day = DateOnly.FromDateTime(localNow);
        if (TimeOnly.FromDateTime(localNow) > source.SessionStart)
        {
            day = day.AddDays(1);
        }

        while (!HolidayCalendars.IsWseSessionDay(day))
        {
            day = day.AddDays(1);
        }

        return day.ToDateTime(source.SessionStart);
    }

    /// <summary>
    /// Chwila następnego zapytania po zapytaniu o <paramref name="attemptLocal"/>: odstęp źródła z losowym opóźnieniem <paramref name="jitterSeconds"/>,
    /// po <paramref name="failures"/> błędach pod rząd odstęp podwajany (najwyżej <see cref="MaxBackoff"/>) i nie krótszy niż czas z odpowiedzi
    /// serwera (Retry-After); poza oknem - początek następnego okna z tym samym opóźnieniem.
    /// </summary>
    public static DateTime NextAttempt(CustomQuoteSource source, DateTime attemptLocal, int failures, TimeSpan? retryAfter, int jitterSeconds)
    {
        var gap = TimeSpan.FromMinutes(Interval(source));
        if (failures > 0)
        {
            var backoff = TimeSpan.FromTicks(gap.Ticks * (1L << Math.Min(failures - 1, 10)));
            gap = backoff > MaxBackoff ? (MaxBackoff > gap ? MaxBackoff : gap) : backoff;
        }

        // Czas z Retry-After - nawet dłuższy niż przerwa po błędach i odstęp źródła (najwyżej doba: dłuższy to raczej błąd serwera).
        if (retryAfter is { } wait && wait > gap)
        {
            var cap = TimeSpan.FromMinutes(MaxIntervalMinutes);
            gap = wait > cap ? cap : wait;
        }

        var jitter = TimeSpan.FromSeconds(Math.Clamp(jitterSeconds, 0, MaxJitterSeconds));
        var next = attemptLocal + gap;
        return (InWindow(source, next) ? next : NextWindowStart(source, next)) + jitter;
    }

    /// <summary>Adres pliku na dzień <paramref name="day"/>: <c>{data}</c> → rrrr-mm-dd, <c>{data:format}</c> → data w podanym zapisie.</summary>
    /// <exception cref="FormatException">Niepoprawny zapis daty.</exception>
    public static string HistoryUrlFor(string template, DateOnly day) =>
        DatePlaceholder().Replace(template, m => day.ToString(m.Groups[1].Success ? m.Groups[1].Value : "yyyy-MM-dd", CultureInfo.InvariantCulture));

    /// <summary>Czy adres ma miejsce na datę (<c>{data}</c> albo <c>{data:format}</c>).</summary>
    public static bool HasDatePlaceholder(string? template) => template is not null && DatePlaceholder().IsMatch(template);

    /// <summary>Minuty świecy wykresu „1D” i „1T” (jak z Yahoo).</summary>
    public const int DayCandleMinutes = 5;
    public const int WeekCandleMinutes = 30;

    /// <summary>Adres świec waloru: <c>{symbol}</c>, <c>{interwal}</c> (minuty), <c>{od}</c> i <c>{do}</c> (sekundy od 1970, UTC).</summary>
    public static string IntradayUrlFor(string template, string symbol, int intervalMinutes, DateTime fromUtc, DateTime toUtc) =>
        IntradayPlaceholder().Replace(template, m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "symbol" => Uri.EscapeDataString(symbol),
            "interwal" => intervalMinutes.ToString(CultureInfo.InvariantCulture),
            "od" => Seconds(fromUtc),
            _ => Seconds(toUtc),
        });

    private static string Seconds(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>Czy adres świec ma miejsce na symbol waloru.</summary>
    public static bool HasSymbolPlaceholder(string? template) => template?.Contains("{symbol}", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Czy wykres z ciągu dnia pobrany o <paramref name="fetchedLocal"/> jest jeszcze aktualny: w trakcie okna - przez 5 minut („1D”) albo 15 minut
    /// („1T”); poza oknem - gdy pobrany po końcu ostatniej sesji (do następnej nic się nie zmieni). Wykres pobiera się dopiero przy oglądaniu waloru.
    /// </summary>
    public static bool IsIntradayFresh(CustomQuoteSource source, bool week, DateTime fetchedLocal, DateTime nowLocal)
    {
        if (!source.SessionOnly || InWindow(source, nowLocal))
        {
            return nowLocal - fetchedLocal < TimeSpan.FromMinutes(week ? 15 : 5);
        }

        // Koniec ostatniego okna przed teraz: dziś po końcu sesji, inaczej poprzedni dzień sesji.
        var day = DateOnly.FromDateTime(nowLocal);
        if (TimeOnly.FromDateTime(nowLocal) < source.SessionEnd)
        {
            day = day.AddDays(-1);
        }

        while (!HolidayCalendars.IsWseSessionDay(day))
        {
            day = day.AddDays(-1);
        }

        return fetchedLocal >= day.ToDateTime(source.SessionEnd);
    }

    /// <summary>Dni sesji GPW od <paramref name="from"/> do <paramref name="to"/> (włącznie), od najnowszego.</summary>
    public static IEnumerable<DateOnly> SessionDaysBackwards(DateOnly from, DateOnly to)
    {
        for (var day = to; day >= from; day = day.AddDays(-1))
        {
            if (HolidayCalendars.IsWseSessionDay(day))
            {
                yield return day;
            }
        }
    }

    /// <summary>
    /// Czy kursy pobrane o <paramref name="fetchedLocal"/> są jeszcze aktualne: w trakcie okna - z ostatnich czterech odstępów (dłuższa awaria źródła
    /// oddaje walory dostawcy podstawowemu), poza oknem - pobrane w ostatnich czterech odstępach przed końcem ostatniego okna (kurs zamknięcia aż do
    /// następnej sesji; kurs z rana po awarii źródła w ciągu dnia nie wraca po sesji jako zamknięcie).
    /// </summary>
    public static bool IsFresh(CustomQuoteSource source, DateTime fetchedLocal, DateTime nowLocal)
    {
        if (fetchedLocal > nowLocal)
        {
            return true;
        }

        if (!source.SessionOnly || InWindow(source, nowLocal))
        {
            return nowLocal - fetchedLocal <= TimeSpan.FromMinutes(4 * Interval(source));
        }

        // Ostatnie okno przed teraz: dzień sesji, w którym okno już się zaczęło.
        var day = DateOnly.FromDateTime(nowLocal);
        if (TimeOnly.FromDateTime(nowLocal) < source.SessionStart)
        {
            day = day.AddDays(-1);
        }

        while (!HolidayCalendars.IsWseSessionDay(day))
        {
            day = day.AddDays(-1);
        }

        var (start, end) = (day.ToDateTime(source.SessionStart), day.ToDateTime(source.SessionEnd));
        var recent = end - TimeSpan.FromMinutes(4 * Interval(source));
        return fetchedLocal >= (recent > start ? recent : start);
    }

    [GeneratedRegex(@"\{data(?::([^{}]+))?\}", RegexOptions.IgnoreCase)]
    private static partial Regex DatePlaceholder();

    [GeneratedRegex(@"\{(symbol|interwal|od|do)\}", RegexOptions.IgnoreCase)]
    private static partial Regex IntradayPlaceholder();
}
