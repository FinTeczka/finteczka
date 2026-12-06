using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Import;

/// <summary>Pobieranie raportów IBKR tokenem - to, co widzi strona Importu (bez samego tokenu).</summary>
public sealed record IbkrFlexState(bool HasToken, string QueryId, bool Auto, bool AutoOwnPeriod, bool Suspended, DateTime? LastRunUtc, bool LastFailed,
    string? LastResult, IReadOnlyList<string> LastWarnings, DateTime? NextAutoUtc)
{
    public bool IsConfigured => HasToken && QueryId.Length > 0;
}

/// <summary>Raporty pobrane na żądanie (po jednym na okres) i okresy, których usługa nie wydała - z powodem.</summary>
public sealed record IbkrFlexDownload(IReadOnlyList<ImportFile> Files, IReadOnlyList<string> Failed);

/// <summary>
/// Samoczynny dopływ operacji z Interactive Brokers (Opis.txt pkt 63): raport Flex Query pobierany tokenem Flex Web Service - na żądanie
/// (do zwykłego podglądu importu) albo raz dziennie bez udziału użytkownika. Token i numer zapytania są ustawieniem użytkownika (klucz portfela).
/// Okres raportu: zapisany w zapytaniu albo podany w żądaniu - na żądanie dowolny zakres dni (dłuższy niż rok pobierany w częściach i scalany
/// w jednym podglądzie), samoczynnie - dni od poprzedniego pobrania.
/// <para>
/// Pobieranie samoczynne zapisuje operacje właściciela, więc działa tylko wtedy, gdy jego dane da się odczytać: zawsze, gdy ich nie szyfruje,
/// a przy szyfrowaniu - w czasie jego sesji (zadanie w tle sprawdza to co kilka minut). Zapisuje wyłącznie na kontach, które już są
/// w programie; pierwszy import nowego konta idzie przez podgląd z wyborem konta.
/// </para>
/// </summary>
public sealed class IbkrFlexService(
    SettingsService settings,
    IIbkrFlexClient client,
    ImportService import,
    AccessService access,
    IUserRepository users,
    UserKeyStore keys,
    IFeatureGate licenses,
    IAppClock clock,
    ILogger<IbkrFlexService> logger)
{
    /// <summary>Klucz formatu importu plików Flex Query (ten sam plik wydaje usługa).</summary>
    public const string ImporterKey = "ibkr-flex";

    /// <summary>Dane dnia są w raportach IBKR rano następnego dnia - kolejne pobranie samoczynne nie wcześniej niż o tej godzinie (czas polski).</summary>
    private const int NextDayHour = 7;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromHours(2);
    private const int MaxWarnings = 10;

    /// <summary>Najwięcej raportów w jednym pobraniu na żądanie (około dziesięciu lat) - każdy to osobne zlecenie w usłudze z limitem żądań.</summary>
    public const int MaxReports = 12;
    /// <summary>Przerwa między kolejnymi raportami jednego pobrania - usługa przyjmuje dziesięć żądań na minutę na token.</summary>
    private static readonly TimeSpan BetweenReports = TimeSpan.FromSeconds(15);
    /// <summary>Pobieranie samoczynne z własnym okresem: co najmniej tyle ostatnich dni…</summary>
    private const int AutoDays = 30;
    /// <summary>…a po przerwie - od poprzedniego udanego pobrania z zakładką (IBKR księguje korekty z datą wsteczną).</summary>
    private const int AutoOverlapDays = 7;

    /// <summary>Przerwa między raportami - podmieniana w testach.</summary>
    public Func<TimeSpan, CancellationToken, Task> Pause { get; set; } = Task.Delay;

    private sealed record Stored
    {
        public string Token { get; init; } = string.Empty;
        public string QueryId { get; init; } = string.Empty;
        public bool Auto { get; init; }
        /// <summary>
        /// Pobieranie samoczynne podaje okres samo (dni od poprzedniego pobrania) zamiast brać zapisany w zapytaniu - zapytanie ze sztywnym
        /// zakresem dat zwracałoby codziennie to samo.
        /// </summary>
        public bool AutoOwnPeriod { get; init; } = true;
        public DateTime? LastAutoSuccessUtc { get; init; }
        /// <summary>Błąd, którego ponawianie nie naprawi (np. token wygasł) - pobieranie samoczynne czeka na zmianę ustawień.</summary>
        public bool Suspended { get; init; }
        public DateTime? LastRunUtc { get; init; }
        public bool LastFailed { get; init; }
        public string? LastResult { get; init; }
        public List<string> LastWarnings { get; init; } = [];
        public DateTime? NextAutoUtc { get; init; }

        public bool IsConfigured => Token.Length > 0 && QueryId.Length > 0;
    }

    public async Task<IbkrFlexState> GetAsync(Guid userId, CancellationToken ct = default)
    {
        var stored = await ReadAsync(userId, ct);
        return new IbkrFlexState(stored.Token.Length > 0, stored.QueryId, stored.Auto, stored.AutoOwnPeriod, stored.Suspended, stored.LastRunUtc, stored.LastFailed,
            stored.LastResult, stored.LastWarnings, stored is { Auto: true, Suspended: false, IsConfigured: true } ? stored.NextAutoUtc ?? clock.UtcNow : null);
    }

    /// <summary>Zapis ustawień; pusty token zostawia zapisany. Zmiana tokenu albo zapytania wznawia wstrzymane pobieranie samoczynne.</summary>
    public async Task SaveAsync(Guid userId, string? token, string? queryId, bool auto, bool autoOwnPeriod = true, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var stored = await ReadAsync(userId, ct);
        token = string.IsNullOrWhiteSpace(token) ? stored.Token : token.Trim();
        queryId = (queryId ?? string.Empty).Trim();
        if (token.Length is < 6 or > 128 || !token.All(char.IsAsciiLetterOrDigit))
        {
            throw new DomainException("Wpisz token Flex Web Service z Client Portal (Performance & Reports → Flex Queries → Flex Web Service Configuration) - same cyfry i litery.");
        }

        if (queryId.Length is < 1 or > 20 || !queryId.All(char.IsAsciiDigit))
        {
            throw new DomainException("Wpisz numer zapytania (Query ID) - liczbę widoczną przy zapytaniu na liście Flex Queries.");
        }

        var changed = token != stored.Token || queryId != stored.QueryId;
        await WriteAsync(userId, stored with
        {
            Token = token,
            QueryId = queryId,
            Auto = auto,
            AutoOwnPeriod = autoOwnPeriod,
            Suspended = !changed && stored.Suspended,
            // Nowe ustawienia albo dopiero włączone pobieranie - pierwsza próba przy najbliższym przebiegu zadania.
            NextAutoUtc = changed || (auto && !stored.Auto) ? null : stored.NextAutoUtc,
        }, ct);
    }

    /// <summary>Usuwa token, numer zapytania i historię pobrań.</summary>
    public async Task RemoveAsync(Guid userId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await settings.SetUserSettingAsync(userId, SettingKeys.IbkrFlex, string.Empty, ct);
        await settings.SetUserSettingAsync(userId, SettingKeys.IbkrFlexLegacy, string.Empty, ct);
    }

    /// <summary>
    /// Raporty pobrane teraz - jako pliki do zwykłego importu z podglądem. Bez dat: jeden raport za okres zapisany w zapytaniu. Z datami:
    /// podany zakres dni (koniec najpóźniej wczoraj - dzisiejszych danych raporty nie mają), pocięty na raporty po roku kalendarzowym.
    /// Okres, którego usługa chwilowo nie wydała, trafia na listę nieudanych, o ile udał się choć jeden; odmowa trwała przerywa pobieranie.
    /// </summary>
    public async Task<IbkrFlexDownload> DownloadAsync(Guid userId, DateOnly? from = null, DateOnly? to = null, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var stored = await ReadAsync(userId, ct);
        if (!stored.IsConfigured)
        {
            throw new DomainException("Najpierw zapisz token Flex Web Service i numer zapytania.");
        }

        var periods = Periods(from, to);
        var files = new List<ImportFile>();
        var failed = new List<string>();
        for (var i = 0; i < periods.Count; i++)
        {
            var period = periods[i];
            if (i > 0)
            {
                await Pause(BetweenReports, ct);
            }

            progress?.Report(periods.Count == 1 ? "Pobieranie raportu z IBKR (do półtorej minuty)…" : $"Pobieranie okresu {Describe(period!)} ({i + 1} z {periods.Count})…");
            try
            {
                files.Add(new ImportFile(FileName(period), await client.DownloadAsync(stored.Token, stored.QueryId, period, ct)));
            }
            catch (IbkrFlexException ex) when (!ex.IsPermanent && periods.Count > 1)
            {
                failed.Add($"{Describe(period!)}: {ex.Message}");
            }
            catch (IbkrFlexException ex)
            {
                await SaveOutcomeAsync(userId, stored, current => Failed(current, ex.Message) with { Suspended = ex.IsPermanent }, ct);
                throw;
            }
        }

        if (files.Count == 0)
        {
            await SaveOutcomeAsync(userId, stored, current => Failed(current, "IBKR nie wydał raportu za żaden z okresów.") with { LastWarnings = failed.Take(MaxWarnings).ToList() }, ct);
            throw new DomainException($"IBKR nie wydał raportu za żaden z okresów - {failed[0]}");
        }

        await SaveOutcomeAsync(userId, stored, current => current with
        {
            LastRunUtc = clock.UtcNow,
            LastFailed = false,
            LastResult = periods.Count == 1 ? "Pobrano raport do podglądu." : $"Pobrano do podglądu raporty z {files.Count} okresów ({Describe(new FlexPeriod(periods[0]!.From, periods[^1]!.To))}).",
            LastWarnings = failed.Take(MaxWarnings).Select(f => $"Nie pobrano okresu {f}").ToList(),
            Suspended = false,
        }, ct);
        return new IbkrFlexDownload(files, failed);
    }

    /// <summary>Okresy raportów dla pobrania na żądanie; jeden pusty - okres zapisany w zapytaniu.</summary>
    private IReadOnlyList<FlexPeriod?> Periods(DateOnly? from, DateOnly? to)
    {
        if (from is null && to is null)
        {
            return [null];
        }

        if (from is not { } start)
        {
            throw new DomainException("Podaj początek okresu raportu (koniec bez początku to za mało).");
        }

        // Raporty aktywności kończą się na wczorajszym dniu.
        var yesterday = clock.Today.AddDays(-1);
        var end = to is { } given && given < yesterday ? given : yesterday;
        if (start > end)
        {
            throw new DomainException(start > yesterday
                ? "Raporty IBKR obejmują dni do wczoraj - początek okresu musi być wcześniejszy niż dzisiaj."
                : "Początek okresu raportu jest późniejszy niż jego koniec.");
        }

        var periods = FlexPeriod.Split(start, end);
        return periods.Count <= MaxReports ? periods
            : throw new DomainException($"Okres jest za długi na jedno pobranie ({periods.Count} raportów rocznych, limit {MaxReports}) - pobierz historię w dwóch turach.");
    }

    /// <summary>
    /// Okres pobrania samoczynnego: dni od poprzedniego udanego pobrania (z zakładką), nie mniej niż ostatni miesiąc i nie więcej, niż usługa
    /// wydaje w jednym raporcie - dłuższa przerwa między sesjami nie zostawia luki. Pusty - okres zapisany w zapytaniu.
    /// </summary>
    private FlexPeriod? AutoPeriod(Stored stored)
    {
        if (!stored.AutoOwnPeriod)
        {
            return null;
        }

        var yesterday = clock.Today.AddDays(-1);
        var month = yesterday.AddDays(-(AutoDays - 1));
        var since = stored.LastAutoSuccessUtc is { } last ? DateOnly.FromDateTime(clock.ToLocal(last)).AddDays(-AutoOverlapDays) : month;
        var earliest = yesterday.AddDays(-(FlexPeriod.MaxDays - 1));
        return new FlexPeriod(new[] { since, month }.Min() is var from && from < earliest ? earliest : from, yesterday);
    }

    /// <summary>
    /// Pobrania samoczynne, na które przyszła pora - u użytkowników, których dane da się teraz odczytać. Zadanie w tle; zwraca liczbę prób.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken ct = default)
    {
        var count = 0;
        foreach (var user in (await users.GetAllAsync(ct)).Where(u => u.IsActive && !u.IsDemo && keys.CanRead(u.Id)))
        {
            try
            {
                if (!await licenses.HasProAsync(user.Id, Domain.Licensing.ProFeature.IbkrAutoSync, ct))
                {
                    continue;
                }

                var stored = await ReadAsync(user.Id, ct);
                if (stored is { Auto: true, Suspended: false, IsConfigured: true } && (stored.NextAutoUtc is not { } next || clock.UtcNow >= next))
                {
                    await AutoImportAsync(user.Id, stored, ct);
                    count++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Także zamknięcie kluczy w trakcie (koniec sesji) - następna próba przy kolejnym przebiegu.
                logger.LogError(ex, "Samoczynne pobranie raportu IBKR użytkownika {UserId} nie powiodło się", user.Id);
            }
        }

        return count;
    }

    private async Task AutoImportAsync(Guid userId, Stored stored, CancellationToken ct)
    {
        var tomorrow = clock.ToUtc(clock.Today.AddDays(1).ToDateTime(new TimeOnly(NextDayHour, 0)));
        var period = AutoPeriod(stored);
        byte[] report;
        try
        {
            report = await client.DownloadAsync(stored.Token, stored.QueryId, period, ct);
        }
        catch (IbkrFlexException ex)
        {
            await SaveOutcomeAsync(userId, stored, current => Failed(current, ex.Message) with { Suspended = ex.IsPermanent, NextAutoUtc = clock.UtcNow + RetryAfter }, ct);
            return;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Inny błąd pobrania - kolejna próba za kilka godzin, a nie przy każdym przebiegu zadania (pełne pobranie z IB co kilka minut).
            logger.LogWarning(ex, "Pobranie raportu IBKR użytkownika {UserId} nie powiodło się", userId);
            await SaveOutcomeAsync(userId, stored, current => Failed(current, "Nie udało się pobrać raportu z IBKR - spróbuję później.")
                with { NextAutoUtc = clock.UtcNow + RetryAfter }, ct);
            return;
        }

        try
        {
            var fileName = FileName(period);
            var parsed = await import.ParseAsync(ImporterKey, [new ImportFile(fileName, report)], userId, ct);
            var own = (await access.GetOwnAccountsAsync(userId, ct)).Where(a => !a.IsArchived).ToList();
            var mapping = parsed.Accounts.ToDictionary(a => a.Key, a => ImportService.FindExistingAccount(own, a)?.Id);
            if (parsed.Accounts.FirstOrDefault(a => mapping[a.Key] is null) is { } unknown)
            {
                await SaveOutcomeAsync(userId, stored, current => Failed(current, $"Raport dotyczy konta „{unknown.Name}”, którego nie ma jeszcze "
                    + "w programie - pierwszy import zrób przyciskiem „Pobierz raport” (z podglądem i wyborem konta).") with { NextAutoUtc = tomorrow }, ct);
                return;
            }

            var result = await import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = userId,
                FileName = $"{fileName} (samoczynnie)",
                Parsed = parsed,
                AccountMapping = mapping,
                SkipDuplicates = true,
                ImportPriceHistory = false,
                IncludeOpeningBalances = false,
            }, ct);
            await SaveOutcomeAsync(userId, stored, current => current with
            {
                LastRunUtc = clock.UtcNow,
                LastFailed = false,
                LastResult = result.Imported > 0
                    ? $"Zapisano nowe operacje: {result.Imported} (znane już wcześniej: {result.SkippedDuplicates}). Import można wycofać w historii importów."
                    : "Brak nowych operacji w raporcie.",
                LastWarnings = result.Warnings.Take(MaxWarnings).ToList(),
                LastAutoSuccessUtc = clock.UtcNow,
                NextAutoUtc = tomorrow,
            }, ct);
        }
        catch (Exception ex) when (ex is DomainException or AccessDeniedException)
        {
            await SaveOutcomeAsync(userId, stored, current => Failed(current, $"Raport pobrany, ale import się nie powiódł: {ex.Message}") with { NextAutoUtc = tomorrow }, ct);
        }
        catch (KeysLockedException)
        {
            throw; // klucze zamknięte w trakcie (koniec sesji) - wynik i tak by się nie zapisał; próba przy kolejnym otwarciu kluczy
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Błąd programu przy imporcie - jutro, a nie co kilka minut (każda próba to pełne pobranie raportu z IB).
            logger.LogError(ex, "Import raportu IBKR użytkownika {UserId} nie powiódł się", userId);
            await SaveOutcomeAsync(userId, stored, current => Failed(current, "Raport pobrany, ale import się nie powiódł - szczegóły w dzienniku serwera.")
                with { NextAutoUtc = tomorrow }, ct);
        }
    }

    /// <summary>
    /// Wynik pobrania dopisany do bieżących ustawień - pobieranie trwa do półtorej minuty, a użytkownik mógł w tym czasie zapisać nowy token
    /// albo numer zapytania; wynik dotyczy wtedy poprzednich i nie wstrzymuje ani nie odkłada pobierania z nowymi.
    /// </summary>
    private async Task SaveOutcomeAsync(Guid userId, Stored used, Func<Stored, Stored> outcome, CancellationToken ct)
    {
        var current = await ReadAsync(userId, ct);
        var result = outcome(current);
        if (current.Token != used.Token || current.QueryId != used.QueryId)
        {
            result = result with { Suspended = current.Suspended, NextAutoUtc = current.NextAutoUtc };
        }

        await WriteAsync(userId, result, ct);
    }

    private Stored Failed(Stored stored, string message) => stored with { LastRunUtc = clock.UtcNow, LastFailed = true, LastResult = message, LastWarnings = [] };

    private string FileName(FlexPeriod? period) => period is null
        ? $"IBKR-Flex-{clock.Today:yyyy-MM-dd}.xml"
        : $"IBKR-Flex-{period.From:yyyy-MM-dd}_{period.To:yyyy-MM-dd}.xml";

    private static string Describe(FlexPeriod period) => $"{period.From:dd.MM.yyyy} - {period.To:dd.MM.yyyy}";

    private async Task<Stored> ReadAsync(Guid userId, CancellationToken ct)
    {
        var json = await settings.GetUserSettingAsync(userId, SettingKeys.IbkrFlex, ct);
        if (json is not { Length: > 0 } && await settings.GetUserSettingAsync(userId, SettingKeys.IbkrFlexLegacy, ct) is { Length: > 0 } legacy)
        {
            // Zapis starszych wersji kluczem portfela - token czytałaby też osoba z udostępnionym portfelem; przeniesienie do klucza profilu.
            await settings.SetUserSettingAsync(userId, SettingKeys.IbkrFlex, legacy, ct);
            await settings.SetUserSettingAsync(userId, SettingKeys.IbkrFlexLegacy, string.Empty, ct);
            json = legacy;
        }

        if (json is not { Length: > 0 })
        {
            return new Stored();
        }

        try
        {
            return JsonSerializer.Deserialize<Stored>(json) ?? new Stored();
        }
        catch (JsonException)
        {
            return new Stored();
        }
    }

    private Task WriteAsync(Guid userId, Stored stored, CancellationToken ct) =>
        settings.SetUserSettingAsync(userId, SettingKeys.IbkrFlex, JsonSerializer.Serialize(stored), ct);
}
