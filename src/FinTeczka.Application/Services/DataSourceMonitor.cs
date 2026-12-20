using System.Globalization;
using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Pobieranie danych z zewnętrznego źródła, którego stan program śledzi (Opis.txt pkt 71).</summary>
public enum DataSource
{
    /// <summary>Bieżące notowania - odświeżane co kilkanaście minut, więc najszybciej pokazują awarię źródła.</summary>
    Quotes = 0,
    /// <summary>Historia notowań (wykresy, wycena z przeszłości).</summary>
    History = 1,
    /// <summary>Dane spółek: terminy wyników, dywidendy (zadania dzienne).</summary>
    CompanyData = 2,
    /// <summary>Składy funduszy z gotowymi podziałami (Eulerpool, kluczem administratora) - zadania dzienne, raz w tygodniu dla funduszu.</summary>
    FundProfiles = 3,
    /// <summary>Notowania zapasowe (Eulerpool) dla walorów, których dostawca podstawowy nie zwrócił.</summary>
    BackupQuotes = 4,
    /// <summary>Dane spółek z zapasowego źródła (Eulerpool): wyniki, dywidendy, sektor, podziały - gdy dostawca podstawowy ich nie dał.</summary>
    BackupCompanyData = 5,
    /// <summary>Historia notowań z zapasowego źródła (Eulerpool) po błędzie dostawcy podstawowego.</summary>
    BackupHistory = 6,
    /// <summary>Własne źródła notowań administratora (Opis.txt pkt 86) - pliki z kursami wielu walorów, pobierane według harmonogramu.</summary>
    CustomQuotes = 7,
    /// <summary>Analizy spółek (ocena jakości, wskaźniki, sprawozdania, rekomendacje) i puls rynku z Eulerpool - pobierane na żądanie.</summary>
    CompanyInsights = 8,
}

public enum DataSourceEventKind
{
    /// <summary>Nieudane pobranie (kolejne z tym samym błędem zwiększają licznik wpisu).</summary>
    Failure = 0,
    /// <summary>Źródło znów działa.</summary>
    Recovered = 1,
    /// <summary>Wysłano powiadomienie o awarii.</summary>
    AlertSent = 2,
    /// <summary>Wysłano powiadomienie, że źródło działa ponownie.</summary>
    RecoveryNotified = 3,
}

/// <summary>Stan jednego źródła: ostatni sukces, trwająca awaria (od kiedy, ile prób, ostatni błąd) i wysłane o niej powiadomienie.</summary>
public sealed record DataSourceState
{
    /// <summary>Nazwa dostawcy (np. „Yahoo Finance”).</summary>
    public string Provider { get; init; } = string.Empty;
    public DateTime? LastSuccessUtc { get; init; }
    public DateTime? LastFailureUtc { get; init; }
    /// <summary>Początek trwającej awarii - pierwsze nieudane pobranie po ostatnim udanym; null - źródło działa.</summary>
    public DateTime? FailingSinceUtc { get; init; }
    /// <summary>Nieudane pobrania w trwającej awarii.</summary>
    public int Failures { get; init; }
    public string? LastError { get; init; }
    /// <summary>
    /// Kiedy wysłano powiadomienie o awarii (po powrocie źródła - czeka na powiadomienie o powrocie). Wcześniejsze niż początek trwającej awarii -
    /// dotyczyło poprzedniej: o tej powiadamia się po progu, a po jej szybkim końcu wychodzi zaległe powiadomienie o powrocie.
    /// </summary>
    public DateTime? AlertSentUtc { get; init; }

    /// <summary>Powiadomienie o trwającej awarii już wysłane.</summary>
    public bool AlertedAboutCurrentFailure => AlertSentUtc is { } sent && FailingSinceUtc is { } since && sent >= since;

    public bool IsFailing => FailingSinceUtc is not null;
}

/// <summary>Wpis dziennika źródeł danych; ten sam błąd powtarzany pod rząd zwiększa licznik zamiast dopisywać wiersze.</summary>
public sealed record DataSourceLogEntry(DateTime AtUtc, DataSource Source, DataSourceEventKind Kind, string Message)
{
    public DateTime LastAtUtc { get; init; } = AtUtc;
    public int Count { get; init; } = 1;
}

/// <summary>Stan źródeł i dziennik (ustawienie globalne <see cref="SettingKeys.DataSourceHealth"/>, JSON).</summary>
public sealed record DataSourceHealth
{
    public Dictionary<DataSource, DataSourceState> Sources { get; init; } = [];
    /// <summary>Od najstarszego; najwyżej <see cref="DataSourceMonitor.MaxLogEntries"/> wpisów.</summary>
    public List<DataSourceLogEntry> Log { get; init; } = [];
}

/// <summary>Powiadomienie do wysłania: awaria trwająca dłużej niż próg albo powrót źródła po awarii, o której już powiadomiono.</summary>
public sealed record DataSourceNotice(DataSource Source, bool Recovered, string Title, IReadOnlyList<string> Lines);

public sealed record DataSourceReport(IReadOnlyList<(DataSource Source, DataSourceState State)> Sources, IReadOnlyList<DataSourceLogEntry> Log, int AlertHours);

/// <summary>
/// Śledzenie zewnętrznych źródeł danych (Opis.txt pkt 71): każde odświeżenie zapisuje sukces albo błąd, trwająca awaria ma początek, licznik prób
/// i ostatni błąd, a dziennik zbiera awarie, powroty i wysłane powiadomienia. Awaria dłuższa niż próg administratora (domyślnie
/// <see cref="DefaultAlertHours"/> h) daje powiadomienie administratorom (<see cref="Notifications.NotificationService.SendDataSourceNoticesAsync"/>),
/// a powrót źródła - drugie. Błąd z odpowiedzią 4xx albo w nieznanym formacie opisuje jako możliwą zmianę interfejsu źródła.
/// Dane są publiczne i wspólne - ustawienie globalne, czytane i zapisywane w tle bez kluczy użytkowników.
/// </summary>
public sealed class DataSourceMonitor(ISettingsRepository settings, IUserRepository users, IAppClock clock, ILogger<DataSourceMonitor> logger)
{
    public const int DefaultAlertHours = 6;
    public const int MaxAlertHours = 168;
    public const int MaxLogEntries = 200;
    private const int MaxMessageLength = 300;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static string Name(DataSource source) => source switch
    {
        DataSource.Quotes => "notowania bieżące",
        DataSource.History => "historia notowań",
        DataSource.CompanyData => "dane spółek (wyniki, dywidendy)",
        DataSource.FundProfiles => "składy funduszy (kraje, sektory)",
        DataSource.BackupQuotes => "notowania zapasowe",
        DataSource.BackupCompanyData => "dane spółek - zapas (wyniki, dywidendy, sektor, podziały)",
        DataSource.CustomQuotes => "własne źródła notowań",
        DataSource.CompanyInsights => "analizy spółek i puls rynku",
        _ => "historia notowań - zapas",
    };

    public Task RecordSuccessAsync(DataSource source, string provider, CancellationToken ct = default) =>
        UpdateAsync(health =>
        {
            var now = clock.UtcNow;
            var state = health.Sources.GetValueOrDefault(source) ?? new DataSourceState();
            if (state.IsFailing)
            {
                health.Log.Add(new DataSourceLogEntry(now, source, DataSourceEventKind.Recovered,
                    $"{provider}: działa ponownie po {Duration(now - state.FailingSinceUtc!.Value)} ({Attempts(state.Failures)})."));
                logger.LogInformation("Źródło {Source} ({Provider}) działa ponownie", source, provider);
            }

            health.Sources[source] = state with { Provider = provider, LastSuccessUtc = now, FailingSinceUtc = null, Failures = 0 };

            // Jeśli klucz/limit dostawcy znów działa, zdejmujemy wspólny błąd limitu/klucza z jego pozostałych podźródeł -
            // zapobiega to wysłaniu spóźnionego alertu z poprzedniego miesiąca dla podźródła, które jeszcze nie wykonało przebiegu.
            foreach (var (otherSource, otherState) in health.Sources.ToList())
            {
                if (otherSource != source && otherState.IsFailing
                    && string.Equals(otherState.Provider, provider, StringComparison.OrdinalIgnoreCase)
                    && IsProviderWideQuotaOrAuthError(otherState.LastError))
                {
                    health.Sources[otherSource] = otherState with { FailingSinceUtc = null, Failures = 0 };
                }
            }
        }, ct);

    public Task RecordFailureAsync(DataSource source, string provider, string error, CancellationToken ct = default) =>
        UpdateAsync(health =>
        {
            var now = clock.UtcNow;
            var message = Shorten($"{provider}: {error}");
            var state = health.Sources.GetValueOrDefault(source) ?? new DataSourceState();
            health.Sources[source] = state with
            {
                Provider = provider,
                LastFailureUtc = now,
                FailingSinceUtc = state.FailingSinceUtc ?? now,
                Failures = state.Failures + 1,
                LastError = message,
                // Nowa awaria, zanim wyszło powiadomienie o powrocie po poprzedniej: znacznik zostaje - po progu wychodzi powiadomienie o tej
                // awarii (znacznik sprzed jej początku), a po jej szybkim końcu - zaległe powiadomienie o powrocie.
            };

            // Ten sam błąd pod rząd - licznik w ostatnim wpisie zamiast setek wierszy co kwadrans.
            var last = health.Log.LastOrDefault(e => e.Source == source);
            if (last is { Kind: DataSourceEventKind.Failure } && last.Message == message && state.IsFailing)
            {
                health.Log[health.Log.LastIndexOf(last)] = last with { LastAtUtc = now, Count = last.Count + 1 };
            }
            else
            {
                health.Log.Add(new DataSourceLogEntry(now, source, DataSourceEventKind.Failure, message));
            }

            logger.LogWarning("Źródło {Source}: {Message}", source, message);
        }, ct);

    /// <summary>Opis błędu dla dziennika i powiadomienia - z podpowiedzią, gdy wygląda na zmianę interfejsu źródła, a nie na chwilową awarię.</summary>
    public static string Describe(Exception ex) => ex switch
    {
        ApiKeyRejectedException rejected => $"klucz odrzucony (odpowiedź {(int)rejected.StatusCode!.Value}) - sprawdź klucz {rejected.Provider} w Ustawieniach",
        ApiQuotaExhaustedException => ex.Message,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "ograniczenie liczby zapytań (odpowiedź 429) - zwykle mija samo",
        HttpRequestException { StatusCode: { } code } when (int)code >= 500 => $"błąd serwera źródła (odpowiedź {(int)code})",
        HttpRequestException { StatusCode: { } code } => $"źródło odrzuca zapytania (odpowiedź {(int)code}) - możliwa zmiana interfejsu",
        HttpRequestException => $"brak połączenia ze źródłem ({ex.Message})",
        IOException => $"połączenie ze źródłem przerwane w trakcie odpowiedzi ({ex.Message})",
        TaskCanceledException or TimeoutException => "źródło nie odpowiedziało na czas",
        JsonException or FormatException or InvalidDataException or KeyNotFoundException or InvalidOperationException =>
            $"odpowiedź w nieznanym formacie - możliwa zmiana interfejsu ({ex.Message})",
        _ => ex.Message,
    };

    public async Task<DataSourceReport> GetAsync(CancellationToken ct = default)
    {
        var health = await ReadAsync(ct);
        return new DataSourceReport(health.Sources.OrderBy(s => s.Key).Select(s => (s.Key, s.Value)).ToList(),
            health.Log.AsEnumerable().Reverse().ToList(), await GetAlertHoursAsync(ct));
    }

    public async Task<int> GetAlertHoursAsync(CancellationToken ct = default) =>
        int.TryParse(await settings.GetAsync(SettingKeys.DataSourceAlertHours, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
        && hours is >= 1 and <= MaxAlertHours
            ? hours
            : DefaultAlertHours;

    public async Task SetAlertHoursAsync(Guid adminId, int hours, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (hours is < 1 or > MaxAlertHours)
        {
            throw new DomainException($"Powiadomienie o awarii źródła - po 1 do {MaxAlertHours} godzinach bez udanego pobrania.");
        }

        await settings.SetAsync(SettingKeys.DataSourceAlertHours, hours.ToString(CultureInfo.InvariantCulture), ct);
    }

    /// <summary>Błąd dotyczący całego klucza/konta dostawcy (wyczerpany miesięczny limit albo odrzucony klucz) - wspólny dla wszystkich jego podźródeł.</summary>
    internal static bool IsProviderWideQuotaOrAuthError(string? lastError) =>
        lastError is { Length: > 0 } && (
            lastError.Contains("wyczerpany zapas zapytań", StringComparison.OrdinalIgnoreCase)
            || lastError.Contains("wyczerpany limit zapytań", StringComparison.OrdinalIgnoreCase)
            || lastError.Contains("klucz odrzucony", StringComparison.OrdinalIgnoreCase));

    /// <summary>Powiadomienia, na które przyszła pora: awarie trwające co najmniej progową liczbę godzin i powroty po awarii, o której powiadomiono.</summary>
    public async Task<IReadOnlyList<DataSourceNotice>> DueNoticesAsync(CancellationToken ct = default)
    {
        var health = await ReadAsync(ct);
        var threshold = TimeSpan.FromHours(await GetAlertHoursAsync(ct));
        var now = clock.UtcNow;
        // Wyczerpany limit miesięczny albo odrzucony klucz dotyczy całego dostawcy (np. wszystkich 5 podźródeł Eulerpool) -
        // wystarczy jedno powiadomienie dla dostawcy zamiast osobnego maila z każdej gałęzi.
        var alertedQuotaProviders = health.Sources.Values
            .Where(s => s is { IsFailing: true, AlertedAboutCurrentFailure: true } && IsProviderWideQuotaOrAuthError(s.LastError))
            .Select(s => s.Provider)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var notices = new List<DataSourceNotice>();
        foreach (var (source, state) in health.Sources.OrderBy(s => s.Key))
        {
            if (state is { IsFailing: true, AlertedAboutCurrentFailure: false } && now - state.FailingSinceUtc!.Value >= threshold)
            {
                if (IsProviderWideQuotaOrAuthError(state.LastError) && !alertedQuotaProviders.Add(state.Provider))
                {
                    continue;
                }

                notices.Add(new DataSourceNotice(source, false, $"FinTeczka - nie działa źródło danych: {state.Provider}",
                [
                    $"{state.Provider} - {Name(source)}: brak udanego pobrania od {Local(state.FailingSinceUtc.Value)} ({Attempts(state.Failures)}).",
                    $"Ostatni błąd: {state.LastError}",
                    state.LastSuccessUtc is { } ok ? $"Ostatnie udane pobranie: {Local(ok)}." : "Udanego pobrania jeszcze nie było.",
                    "Szczegóły i dziennik: Ustawienia → Administracja → Źródła danych.",
                ]));
            }
            else if (state is { IsFailing: false, AlertSentUtc: not null })
            {
                notices.Add(new DataSourceNotice(source, true, $"FinTeczka - źródło danych działa ponownie: {state.Provider}",
                [
                    $"{state.Provider} - {Name(source)}: działa ponownie, ostatnie udane pobranie {Local(state.LastSuccessUtc ?? now)}.",
                ]));
            }
        }

        return notices;
    }

    /// <summary>Powiadomienie dotarło do <paramref name="recipients"/> administratorów - zapis w stanie źródła i w dzienniku.</summary>
    public Task MarkNoticeSentAsync(DataSourceNotice notice, int recipients, CancellationToken ct = default) =>
        UpdateAsync(health =>
        {
            if (health.Sources.GetValueOrDefault(notice.Source) is not { } state)
            {
                return;
            }

            var now = clock.UtcNow;
            health.Sources[notice.Source] = state with { AlertSentUtc = notice.Recovered ? null : now };
            health.Log.Add(new DataSourceLogEntry(now, notice.Source, notice.Recovered ? DataSourceEventKind.RecoveryNotified : DataSourceEventKind.AlertSent,
                $"{(notice.Recovered ? "Powiadomienie o powrocie źródła" : "Powiadomienie o awarii")} wysłane (administratorów: {recipients})."));
        }, ct);

    private async Task UpdateAsync(Action<DataSourceHealth> change, CancellationToken ct)
    {
        // Notowania, historia i zadania dzienne zapisują stan z różnych zadań w tle - odczyt i zapis po kolei, bez gubienia zmian.
        await Gate.WaitAsync(ct);
        try
        {
            var health = await ReadAsync(ct);
            change(health);
            if (health.Log.Count > MaxLogEntries)
            {
                health.Log.RemoveRange(0, health.Log.Count - MaxLogEntries);
            }

            await settings.SetAsync(SettingKeys.DataSourceHealth, JsonSerializer.Serialize(health), ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    private async Task<DataSourceHealth> ReadAsync(CancellationToken ct)
    {
        if (await settings.GetAsync(SettingKeys.DataSourceHealth, ct) is not { Length: > 0 } json)
        {
            return new DataSourceHealth();
        }

        try
        {
            return JsonSerializer.Deserialize<DataSourceHealth>(json) ?? new DataSourceHealth();
        }
        catch (JsonException)
        {
            return new DataSourceHealth(); // uszkodzony zapis - stan od nowa
        }
    }

    private string Local(DateTime utc) => clock.ToLocal(utc).ToString("dd.MM.yyyy HH:mm", CultureInfo.GetCultureInfo("pl-PL"));

    private static string Attempts(int count) => count == 1 ? "1 nieudana próba" : count % 10 is >= 2 and <= 4 && count % 100 is < 12 or > 14
        ? $"{count} nieudane próby"
        : $"{count} nieudanych prób";

    private static string Duration(TimeSpan span) => span.TotalMinutes < 90 ? $"{Math.Max(1, (int)span.TotalMinutes)} min"
        : span.TotalHours < 48 ? $"{(int)span.TotalHours} h"
        : $"{(int)span.TotalDays} dniach";

    private static string Shorten(string text) => text.Length <= MaxMessageLength ? text : text[..(MaxMessageLength - 1)] + "…";
}
