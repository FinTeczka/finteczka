using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Users;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Notifications;

/// <summary>
/// Powiadomienia e-mail i Pushover (Opis.txt pkt 55): alerty cenowe, terminy (wykup obligacji, przeglądy i ubezpieczenia nieruchomości, ryczałt
/// od najmu, zeznanie PIT) i podsumowanie miesiąca.
/// <para>
/// Dane użytkownika są zaszyfrowane jego kluczami, a wysyłka działa w tle - dlatego terminy trafiają do planu (<see cref="RefreshPlanAsync"/>),
/// przygotowanego, gdy klucze są otwarte, i zapisanego kluczem serwera. Zadanie w tle (<see cref="DispatchAsync(CancellationToken)"/>) czyta tylko
/// plan, ustawienia i publiczne notowania.
/// </para>
/// </summary>
public sealed class NotificationService(
    SettingsService settings,
    IUserRepository users,
    MailService mail,
    IPushoverClient pushover,
    InstrumentCatalog catalog,
    BondService bonds,
    EstateService estates,
    PerformanceService performance,
    OkiService oki,
    DataSourceMonitor sources,
    UserKeyStore keys,
    IAppClock clock,
    ITransactionRepository transactions,
    ILogger<NotificationService> logger)
{
    public const int MaxAlerts = 100;
    public const int MaxLeadDays = 30;
    /// <summary>Terminy dalsze niż tyle dni nie trafiają do planu - zdążą przy kolejnym otwarciu kluczy.</summary>
    private const int HorizonDays = 400;
    /// <summary>Powiadomienia o terminach i podsumowanie wychodzą w dzień (czas polski) - nie budzą w nocy; alerty cenowe od razu.</summary>
    private const int DayStartsAtHour = 8;
    private const int DayEndsAtHour = 21;
    private const int PushoverMessageLimit = 1024;

    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    // ---------------------------------------------------------------- ustawienia

    public async Task<NotificationSettings> GetSettingsAsync(Guid userId, CancellationToken ct = default) =>
        await ReadAsync<NotificationSettings>(userId, SettingKeys.NotifySettings, ct) ?? new NotificationSettings();

    public async Task SaveSettingsAsync(Guid userId, NotificationSettings value, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (value.LeadDays is < 0 or > MaxLeadDays)
        {
            throw new DomainException($"Wyprzedzenie powiadomień - od 0 do {MaxLeadDays} dni.");
        }

        var (token, user) = (value.PushoverToken?.Trim(), value.PushoverUser?.Trim());
        if (value.Pushover && (!IsPushoverKey(token) || !IsPushoverKey(user)))
        {
            throw new DomainException("Pushover: wpisz token aplikacji i klucz użytkownika - oba mają po 30 liter i cyfr.");
        }

        if (value.Email)
        {
            if ((await users.GetByIdAsync(userId, ct))?.Email is not { Length: > 0 })
            {
                throw new DomainException("Powiadomienia e-mail trafiają na adres z profilu - wpisz go najpierw (Ustawienia → Profil).");
            }

            if (!(await mail.GetSettingsAsync(ct)).IsConfigured)
            {
                throw new DomainException("Poczta wychodząca nie jest skonfigurowana - ustawia ją administrator (Ustawienia → Serwer i poczta).");
            }
        }

        await WriteAsync(userId, SettingKeys.NotifySettings,
            value with { PushoverToken = string.IsNullOrEmpty(token) ? null : token, PushoverUser = string.IsNullOrEmpty(user) ? null : user }, ct);
        if (keys.CanRead(userId))
        {
            await RefreshPlanAsync(userId, ct);
        }
    }

    /// <summary>Powiadomienie próbne wszystkimi włączonymi kanałami - wynik: dokąd poszło. Błąd kanału (np. zły klucz Pushover) przerywa z wyjaśnieniem.</summary>
    public async Task<string> SendTestAsync(Guid userId, CancellationToken ct = default)
    {
        var current = await GetSettingsAsync(userId, ct);
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        if (!current.AnyChannel)
        {
            throw new DomainException("Włącz i zapisz przynajmniej jeden kanał powiadomień.");
        }

        const string title = "FinTeczka - powiadomienie próbne";
        const string text = "To jest powiadomienie próbne - ten kanał działa.";
        var link = await mail.GetPublicUrlAsync(ct);
        var channels = new List<string>();
        if (current.Email)
        {
            try
            {
                await mail.SendAsync(Email(user, title, [text], link), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not DomainException)
            {
                logger.LogWarning(ex, "Próbny e-mail z powiadomieniem użytkownika {UserId} nie został wysłany", userId);
                throw new DomainException("Nie udało się wysłać e-maila - sprawdź adres w profilu i pocztę wychodzącą.");
            }

            channels.Add("e-mail");
        }

        if (current.PushoverReady)
        {
            try
            {
                await pushover.SendAsync(Push(current, title, [text], link), ct);
            }
            catch (PushoverRejectedException ex)
            {
                throw new DomainException($"Pushover odrzucił wiadomość: {ex.Message}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new DomainException("Nie udało się połączyć z Pushover - spróbuj ponownie za chwilę.");
            }

            channels.Add("Pushover");
        }

        return string.Join(" i ", channels);
    }

    // ---------------------------------------------------------------- alerty cenowe

    public async Task<IReadOnlyList<PriceAlertView>> GetAlertsAsync(Guid userId, CancellationToken ct = default)
    {
        var alerts = await AlertsAsync(userId, ct);
        var instruments = (await catalog.GetAsync(userId, alerts.Select(a => a.InstrumentId).Distinct().ToList(), ct)).ToDictionary(i => i.Id);
        var today = clock.Today;
        return alerts.Select(a => new PriceAlertView(a, instruments.GetValueOrDefault(a.InstrumentId), IsArmed(a, today)))
            .OrderBy(v => v.Instrument?.Symbol, StringComparer.OrdinalIgnoreCase).ThenBy(v => v.Alert.Kind).ThenBy(v => v.Alert.Threshold)
            .ToList();
    }

    public async Task<PriceAlert> AddAlertAsync(Guid userId, Guid instrumentId, PriceAlertKind kind, decimal threshold, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var instrument = await catalog.GetAsync(userId, instrumentId, ct) ?? throw new DomainException("Instrument nie istnieje.");
        if (instrument.Type == InstrumentType.TreasuryBond)
        {
            throw new DomainException("Obligacje skarbowe nie mają notowań - alert cenowy by nie zadziałał.");
        }

        if (kind == PriceAlertKind.DayChange ? threshold is < 0.1m or > 100m : threshold is <= 0 or > 1_000_000_000m)
        {
            throw new DomainException(kind == PriceAlertKind.DayChange ? "Zmiana dzienna - od 0,1% do 100%." : "Próg kursu musi być większy od zera.");
        }

        // Próg, który kurs już spełnia, zadziałałby od razu - to raczej pomyłka w kwocie albo w kierunku.
        if (instrument.LastPrice is { } price && (kind == PriceAlertKind.Above && price >= threshold || kind == PriceAlertKind.Below && price <= threshold))
        {
            throw new DomainException(kind == PriceAlertKind.Above
                ? $"Kurs ({Price(price)}) już jest na tym progu albo wyżej - podaj wyższy próg."
                : $"Kurs ({Price(price)}) już jest na tym progu albo niżej - podaj niższy próg.");
        }

        var alerts = (await AlertsAsync(userId, ct)).ToList();
        if (alerts.Count >= MaxAlerts)
        {
            throw new DomainException($"Można mieć najwyżej {MaxAlerts} alertów - usuń te, które już zadziałały.");
        }

        if (alerts.Any(a => a.InstrumentId == instrumentId && a.Kind == kind && a.Threshold == threshold))
        {
            throw new DomainException("Taki alert już jest.");
        }

        var alert = new PriceAlert { Id = Guid.NewGuid(), InstrumentId = instrumentId, Kind = kind, Threshold = threshold, CreatedAtUtc = clock.UtcNow };
        alerts.Add(alert);
        await WriteAsync(userId, SettingKeys.NotifyAlerts, alerts, ct);
        return alert;
    }

    public async Task DeleteAlertAsync(Guid userId, Guid alertId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await WriteAsync(userId, SettingKeys.NotifyAlerts, (await AlertsAsync(userId, ct)).Where(a => a.Id != alertId).ToList(), ct);
    }

    /// <summary>Alert, który już zadziałał, czeka znowu na kurs.</summary>
    public async Task RearmAlertAsync(Guid userId, Guid alertId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await WriteAsync(userId, SettingKeys.NotifyAlerts,
            (await AlertsAsync(userId, ct)).Select(a => a.Id == alertId ? a with { TriggeredAtUtc = null } : a).ToList(), ct);
    }

    /// <summary>Alerty cenowe użytkownika; alert scalonego duplikatu dotyczy waloru docelowego (<see cref="InstrumentKeyedData"/>).</summary>
    private async Task<IReadOnlyList<PriceAlert>> AlertsAsync(Guid userId, CancellationToken ct)
    {
        var alerts = await ReadAsync<List<PriceAlert>>(userId, SettingKeys.NotifyAlerts, ct) ?? [];
        if (alerts.Count == 0)
        {
            return alerts;
        }

        var aliases = await transactions.GetInstrumentAliasesAsync(ct);
        return alerts.Select(a => a with { InstrumentId = InstrumentKeyedData.Resolve(a.InstrumentId, aliases) }).ToList();
    }

    private bool IsArmed(PriceAlert alert, DateOnly today) =>
        alert.TriggeredAtUtc is not { } triggered || alert.Kind == PriceAlertKind.DayChange && DateOnly.FromDateTime(clock.ToLocal(triggered)) < today;

    /// <summary>Treść alertu, gdy kurs spełnia warunek; zmiana dzienna tylko z dzisiejszego notowania (wczorajsza nie wraca rano).</summary>
    private string? Triggered(PriceAlert alert, Instrument instrument, DateOnly today)
    {
        if (instrument.LastPrice is not { } price)
        {
            return null;
        }

        var quote = $"{instrument.Symbol}: kurs {Price(price)} {instrument.Currency}";
        return alert.Kind switch
        {
            PriceAlertKind.Above when price >= alert.Threshold => $"{quote} - na progu {Price(alert.Threshold)} albo wyżej",
            PriceAlertKind.Below when price <= alert.Threshold => $"{quote} - na progu {Price(alert.Threshold)} albo niżej",
            PriceAlertKind.DayChange when instrument.DayChangePercent is { } change && Math.Abs(change) >= alert.Threshold
                                          && instrument.LastPriceTimeUtc is { } time && DateOnly.FromDateTime(clock.ToLocal(time)) == today =>
                $"{quote}, zmiana dzienna {change.ToString("+0.00;-0.00", Pl)}% (próg {alert.Threshold.ToString("0.##", Pl)}%)",
            _ => null,
        };
    }

    // ---------------------------------------------------------------- plan terminów

    /// <summary>Plany wszystkich użytkowników z włączonym kanałem, których dane da się teraz odczytać - zadanie w tle co kilka minut.</summary>
    public async Task<int> RefreshActivePlansAsync(CancellationToken ct = default)
    {
        var count = 0;
        foreach (var user in (await users.GetAllAsync(ct)).Where(u => u.IsActive && !u.IsDemo && keys.CanRead(u.Id)))
        {
            try
            {
                await RefreshPlanAsync(user.Id, ct);
                count++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Nie udało się przygotować planu powiadomień użytkownika {UserId}", user.Id);
            }
        }

        return count;
    }

    /// <summary>Należne, a niewysłane pozycje poprzedniego planu zostają w nowym najwyżej tyle dni (np. poza godzinami wysyłki, awaria poczty).</summary>
    private const int DueCarryOverDays = 7;

    /// <summary>
    /// Plan powiadomień o terminach z bieżących danych użytkownika (wymaga otwartych kluczy); bez włączonego kanału - pusty. Pozycje poprzedniego
    /// planu, których dzień już nadszedł, a nie zostały wysłane, przechodzą do nowego - plan przebudowany o północy nie zgubi podsumowania
    /// miesiąca (nowy plan ma już następny miesiąc) ani wykupu obligacji w dniu wykupu (wykupiona seria wypada z planu).
    /// </summary>
    public async Task RefreshPlanAsync(Guid userId, CancellationToken ct = default)
    {
        var current = await GetSettingsAsync(userId, ct);
        // Znacznik otwarcia kluczy - po zbudowaniu planu musi być ten sam: klucze zamknięte albo otwarte na nowo w trakcie dają wartości
        // neutralne zaszyfrowanych pól, a z nich plan bez terminów i kwot.
        var unlocked = keys.UnlockStamp(userId);
        var plan = current.AnyChannel ? await BuildPlanAsync(userId, current, ct) : [];
        if (keys.IsEnabled(userId) && keys.UnlockStamp(userId) != unlocked)
        {
            logger.LogInformation("Klucze użytkownika {UserId} zmieniły się w trakcie przygotowania planu powiadomień - plan bez zmian", userId);
            return;
        }

        if (current.AnyChannel && await ReadAsync<List<PlannedNotification>>(userId, SettingKeys.NotifyPlan, ct) is { Count: > 0 } previous)
        {
            var today = clock.Today;
            var sentLog = await ReadAsync<Dictionary<string, DateOnly>>(userId, SettingKeys.NotifySent, ct) ?? [];
            var planned = plan.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            plan = plan.Concat(previous.Where(p => p.NotifyOn <= today && p.NotifyOn >= today.AddDays(-DueCarryOverDays)
                                                    && !sentLog.ContainsKey(p.Key) && !planned.Contains(p.Key)))
                .OrderBy(p => p.NotifyOn).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
        }

        var json = JsonSerializer.Serialize(plan);
        // Zapis tylko po zmianie - zadanie w tle odświeża plan co kilka minut.
        if (json != (await settings.GetUserSettingAsync(userId, SettingKeys.NotifyPlan, ct) ?? "[]"))
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.NotifyPlan, json, ct);
        }
    }

    private async Task<List<PlannedNotification>> BuildPlanAsync(Guid userId, NotificationSettings current, CancellationToken ct)
    {
        var today = clock.Today;
        var plan = new List<PlannedNotification>();
        if (current.BondMaturities)
        {
            foreach (var series in (await bonds.GetHoldingsAsync(userId, userId, ct)).Where(h => h.Valuation is { IsMatured: false })
                         .GroupBy(h => (h.Instrument.Id, h.Instrument.Symbol, h.Valuation!.MaturityDate)))
            {
                plan.AddRange(Deadline($"bond:{series.Key.Id:N}", NotificationKind.BondMaturity, series.Key.MaturityDate, $"Wykup obligacji {series.Key.Symbol}",
                    $" ({series.Sum(h => h.Quantity).ToString("#,0.##", Pl)} szt.)", "bonds", current, today));
            }
        }

        if (current.EstateDeadlines || current.RentalTax)
        {
            foreach (var deadline in await estates.GetScheduleAsync(userId, ct))
            {
                var kind = deadline.Kind == EstateDeadlineKind.RentalTax ? NotificationKind.RentalTax : NotificationKind.EstateDeadline;
                if (!current.Wants(kind))
                {
                    continue;
                }

                // Termin ryczałtu ma kwotę po dwukropku („…za październik 2026: 255 zł”) - osobno, do treści bez kwot.
                var split = kind == NotificationKind.RentalTax ? deadline.What.LastIndexOf(": ", StringComparison.Ordinal) : -1;
                var (what, amount) = split > 0 ? (deadline.What[..split], deadline.What[split..]) : (deadline.What, null);
                plan.AddRange(Deadline($"estate:{deadline.EstateId:N}:{Hash(what)}", kind, deadline.Date, $"{what} ({deadline.EstateName})", amount,
                    $"estates/{deadline.EstateId}", current, today));
            }
        }

        if (current.TaxReturn)
        {
            // Zeznanie za poprzedni rok do 30 kwietnia (dzień wolny - najbliższy roboczy); po terminie - już za bieżący rok.
            var year = today <= ReturnDeadline(today.Year) ? today.Year - 1 : today.Year;
            plan.AddRange(Deadline($"pit:{year}", NotificationKind.TaxReturn, ReturnDeadline(year + 1), $"Roczne zeznanie PIT za {year} (PIT-38, przy najmie PIT-28)",
                null, "taxes", current, today));

            // Podatek od wartości aktywów OKI (OKI-ZR do 31 maja, od rozliczenia za 2027 r.) — trzeba zapłacić także bez sprzedaży walorów.
            if (await oki.HasAnyOkiAsync(userId, ct))
            {
                var okiYear = Math.Max(Domain.Tax.OkiTax.FirstYear, today <= Domain.Tax.OkiTax.DueDate(today.Year - 1) ? today.Year - 1 : today.Year);
                var okiDue = Domain.Tax.OkiTax.DueDate(okiYear);
                if (okiDue.DayNumber - today.DayNumber <= HorizonDays)
                {
                    var okiEst = await oki.GetEstimateAsync(userId, userId, okiYear, ct);
                    var okiAmount = okiEst is { Result.Tax: > 0 } ? $" (szacowany podatek: {okiEst.Result.Tax.ToString("N0", Pl)} zł)" : null;
                    plan.AddRange(Deadline($"oki:{okiYear}", NotificationKind.TaxReturn, okiDue,
                        $"Zeznanie OKI-ZR i zapłata podatku OKI za {okiYear} (e-Urząd Skarbowy, także bez sprzedaży walorów)",
                        okiAmount, "taxes", current, today));
                }
            }
        }

        if (current.MonthlySummary && await SummaryAsync(userId, today, ct) is { } summary)
        {
            plan.Add(summary);
        }

        return plan.OrderBy(p => p.NotifyOn).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();
    }

    private static DateOnly ReturnDeadline(int year) => Domain.Calendar.HolidayCalendars.TaxDeadline(new DateOnly(year, 4, 30));

    /// <summary>
    /// Powiadomienia o terminie: z wyprzedzeniem (<see cref="NotificationSettings.LeadDays"/>) i w dniu terminu; termin, który już minął - jedno
    /// (ten sam klucz co powiadomienie z dnia terminu, więc nie wraca).
    /// </summary>
    private static IEnumerable<PlannedNotification> Deadline(string key, NotificationKind kind, DateOnly date, string text, string? amount, string path,
        NotificationSettings current, DateOnly today)
    {
        var day = date.ToString("dd.MM.yyyy", Pl);
        var id = $"{key}:{date:yyyyMMdd}";
        if (date <= today)
        {
            yield return new PlannedNotification($"{id}:due", kind, date, date == today ? $"{text} - termin dziś ({day})" : $"{text} - po terminie od {day}", amount, path);
            yield break;
        }

        if (date.DayNumber - today.DayNumber > HorizonDays)
        {
            yield break;
        }

        if (current.LeadDays > 0)
        {
            yield return new PlannedNotification($"{id}:lead", kind, date.AddDays(-current.LeadDays), $"{text} - do {day}", amount, path);
        }

        yield return new PlannedNotification($"{id}:due", kind, date, $"{text} - termin {day}", amount, path);
    }

    /// <summary>
    /// Podsumowanie bieżącego miesiąca do wysłania pierwszego dnia następnego - z danych z ostatniego otwarcia kluczy (stan z podaną datą):
    /// wartość portfela i wynik miesiąca po odjęciu wpłat i wypłat.
    /// </summary>
    private async Task<PlannedNotification?> SummaryAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var history = await performance.GetHistoryAsync(userId, userId, null, ct);
        if (history.Count == 0)
        {
            return null;
        }

        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var opening = history.LastOrDefault(h => h.Date < monthStart)?.Value ?? 0m;
        var flows = history.Where(h => h.Date >= monthStart).Sum(h => h.NetFlow);
        var value = history[^1].Value;
        var result = value - opening - flows;
        // Stopa wobec wartości z początku miesiąca i połowy wpłat netto (uproszczony zmodyfikowany Dietz).
        var basis = opening + flows / 2;
        var percent = basis > 0 ? $" ({(result / basis * 100).ToString("+0.00;-0.00", Pl)}%)" : string.Empty;
        return new PlannedNotification($"summary:{today:yyyy-MM}", NotificationKind.MonthlySummary, monthStart.AddMonths(1),
            $"Podsumowanie miesiąca: {Pl.DateTimeFormat.MonthNames[today.Month - 1]} {today.Year}",
            $" - portfel {Money(value)}, wynik w miesiącu {(result > 0 ? "+" : string.Empty)}{Money(result)}{percent}; stan z {today.ToString("dd.MM.yyyy", Pl)}",
            "performance");
    }

    // ---------------------------------------------------------------- wysyłka

    /// <summary>Wysyłka w tle: alerty cenowe, których warunek spełnił kurs, i zaplanowane powiadomienia z nadejściem ich dnia. Wynik - liczba powiadomień.</summary>
    public async Task<int> DispatchAsync(CancellationToken ct = default)
    {
        var sent = 0;
        var link = await mail.GetPublicUrlAsync(ct);
        foreach (var user in (await users.GetAllAsync(ct)).Where(u => u.IsActive && !u.IsDemo))
        {
            try
            {
                sent += await DispatchAsync(user, link, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Powiadomienia użytkownika {UserId} nie zostały wysłane", user.Id);
            }
        }

        return sent;
    }

    /// <summary>
    /// Awarie źródeł danych (Opis.txt pkt 71): powiadomienie o awarii trwającej dłużej niż próg i o powrocie źródła - do aktywnych administratorów
    /// z włączonym kanałem i rodzajem „awarie źródeł danych”, w ciągu dnia. Wynik - liczba wysłanych powiadomień (po jednym na źródło i zdarzenie).
    /// </summary>
    public async Task<int> SendDataSourceNoticesAsync(CancellationToken ct = default)
    {
        if (clock.LocalNow.Hour is < DayStartsAtHour or >= DayEndsAtHour)
        {
            return 0;
        }

        var notices = await sources.DueNoticesAsync(ct);
        if (notices.Count == 0)
        {
            return 0;
        }

        var link = await mail.GetPublicUrlAsync(ct);
        var admins = new List<(User User, NotificationSettings Settings)>();
        foreach (var admin in (await users.GetAllAsync(ct)).Where(u => u is { IsAdmin: true, IsActive: true, IsDemo: false }))
        {
            if (await GetSettingsAsync(admin.Id, ct) is { AnyChannel: true, SourceAlerts: true } current)
            {
                admins.Add((admin, current));
            }
        }

        var sent = 0;
        foreach (var notice in notices)
        {
            var recipients = 0;
            foreach (var (admin, current) in admins)
            {
                recipients += await SendAsync(admin, current, notice.Title, notice.Lines, link, "settings", ct) ? 1 : 0;
            }

            // Bez odbiorcy powiadomienie czeka (np. aż administrator włączy kanał) - stan i dziennik i tak pokazują awarię w Ustawieniach.
            if (recipients > 0)
            {
                await sources.MarkNoticeSentAsync(notice, recipients, ct);
                sent++;
            }
        }

        return sent;
    }

    /// <summary>Po nieudanej wysyłce (kanał odrzuca wiadomości - np. zły klucz Pushover) kolejna próba dopiero po tym czasie, a nie co przebieg.</summary>
    private static readonly TimeSpan DeliveryRetry = TimeSpan.FromHours(1);

    /// <summary>Użytkownik → najwcześniejsza kolejna próba wysyłki po nieudanej (pamięć procesu).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTime> RetryAfter = new();

    private async Task<int> DispatchAsync(User user, string? link, CancellationToken ct)
    {
        var current = await GetSettingsAsync(user.Id, ct);
        if (!current.AnyChannel || RetryAfter.TryGetValue(user.Id, out var retry) && clock.UtcNow < retry)
        {
            return 0;
        }

        var sent = current.PriceAlerts ? await SendPriceAlertsAsync(user, current, link, ct) : 0;
        return clock.LocalNow.Hour is >= DayStartsAtHour and < DayEndsAtHour ? sent + await SendPlannedAsync(user, current, link, ct) : sent;
    }

    private async Task<int> SendPriceAlertsAsync(User user, NotificationSettings current, string? link, CancellationToken ct)
    {
        var today = clock.Today;
        var armed = (await AlertsAsync(user.Id, ct)).Where(a => IsArmed(a, today)).ToList();
        if (armed.Count == 0)
        {
            return 0;
        }

        var instruments = (await catalog.GetAsync(user.Id, armed.Select(a => a.InstrumentId).Distinct().ToList(), ct)).ToDictionary(i => i.Id);
        var hits = armed.Select(a => (Alert: a, Text: instruments.TryGetValue(a.InstrumentId, out var i) ? Triggered(a, i, today) : null))
            .Where(h => h.Text is not null).ToList();
        if (hits.Count == 0)
        {
            return 0;
        }

        var title = hits.Count == 1 ? "FinTeczka - alert cenowy" : $"FinTeczka - alerty cenowe ({hits.Count})";
        var path = hits.Select(h => h.Alert.InstrumentId).Distinct().Count() == 1 ? $"instruments/{hits[0].Alert.InstrumentId}" : "markets";
        if (!await SendAsync(user, current, title, hits.Select(h => h.Text!).ToList(), link, path, ct))
        {
            return 0;
        }

        // Lista odczytana jeszcze raz - użytkownik mógł w tym czasie dodać albo usunąć alert.
        var triggered = hits.Select(h => h.Alert.Id).ToHashSet();
        var now = clock.UtcNow;
        await WriteAsync(user.Id, SettingKeys.NotifyAlerts,
            (await AlertsAsync(user.Id, ct)).Select(a => triggered.Contains(a.Id) ? a with { TriggeredAtUtc = now } : a).ToList(), ct);
        return hits.Count;
    }

    private async Task<int> SendPlannedAsync(User user, NotificationSettings current, string? link, CancellationToken ct)
    {
        var plan = await ReadAsync<List<PlannedNotification>>(user.Id, SettingKeys.NotifyPlan, ct) ?? [];
        var log = await ReadAsync<Dictionary<string, DateOnly>>(user.Id, SettingKeys.NotifySent, ct) ?? [];
        var today = clock.Today;
        var due = plan.Where(p => p.NotifyOn <= today && current.Wants(p.Kind) && !log.ContainsKey(p.Key)).ToList();
        var sent = 0;
        // Terminy jedną wiadomością, podsumowanie miesiąca osobną.
        foreach (var group in due.GroupBy(p => p.Kind == NotificationKind.MonthlySummary))
        {
            var items = group.ToList();
            var title = group.Key ? "FinTeczka - podsumowanie miesiąca" : items.Count == 1 ? "FinTeczka - termin" : $"FinTeczka - terminy ({items.Count})";
            var path = items.Select(p => p.Path).Distinct().Count() == 1 ? items[0].Path : null;
            if (await SendAsync(user, current, title, items.Select(p => p.Text + (current.WithoutAmounts ? null : p.Amount)).ToList(), link, path, ct))
            {
                foreach (var item in items)
                {
                    log[item.Key] = today;
                }

                sent += items.Count;
            }
        }

        if (sent > 0)
        {
            // Po ponad roku wpisu nikt już nie potrzebuje - plan nie sięga tak daleko wstecz.
            await WriteAsync(user.Id, SettingKeys.NotifySent, log.Where(e => e.Value >= today.AddDays(-HorizonDays)).ToDictionary(e => e.Key, e => e.Value), ct);
        }

        return sent;
    }

    /// <summary>Wiadomość wszystkimi włączonymi kanałami; true - dotarła przynajmniej jednym (błąd kanału trafia do logu, kolejna próba przy następnym przebiegu).</summary>
    private async Task<bool> SendAsync(User user, NotificationSettings current, string title, IReadOnlyList<string> lines, string? link, string? path,
        CancellationToken ct)
    {
        var url = link is null ? null : path is null ? link : $"{link}/{path}";
        // Zwykłe spacje zamiast twardych z polskiego zapisu liczb („11 000 zł”) - treść jest zwykłym tekstem w poczcie i w Pushover.
        lines = lines.Select(l => l.Replace('\u00A0', ' ')).ToList();
        var delivered = false;
        if (current.Email && user.Email is { Length: > 0 })
        {
            try
            {
                await mail.SendAsync(Email(user, title, lines, url), ct);
                delivered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "E-mail z powiadomieniem użytkownika {UserId} nie został wysłany", user.Id);
            }
        }

        if (current.PushoverReady)
        {
            try
            {
                await pushover.SendAsync(Push(current, title, lines, url), ct);
                delivered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Powiadomienie Pushover użytkownika {UserId} nie zostało wysłane", user.Id);
            }
        }

        // Nie dotarła żadnym kanałem - przerwa w próbach (bez setek powtórzeń i wpisów w dzienniku); udana wysyłka zdejmuje przerwę.
        if (delivered)
        {
            RetryAfter.TryRemove(user.Id, out _);
        }
        else
        {
            RetryAfter[user.Id] = clock.UtcNow + DeliveryRetry;
        }

        return delivered;
    }

    private static EmailMessage Email(User user, string title, IReadOnlyList<string> lines, string? url) =>
        new(user.Email!, user.DisplayName, title,
            string.Join("\n", lines.Count == 1 ? lines : lines.Select(l => "- " + l)) + (url is null ? string.Empty : $"\n\n{url}")
            + "\n\nPowiadomienia włączasz i wyłączasz w FinTeczce: Ustawienia → Powiadomienia.");

    private static PushoverMessage Push(NotificationSettings current, string title, IReadOnlyList<string> lines, string? url)
    {
        var text = string.Join("\n", lines);
        return new PushoverMessage(current.PushoverToken!, current.PushoverUser!, title,
            text.Length <= PushoverMessageLimit ? text : text[..(PushoverMessageLimit - 1)] + "…", url, url is null ? null : "Otwórz FinTeczkę");
    }

    // ---------------------------------------------------------------- pomocnicze

    private static bool IsPushoverKey(string? value) => value is { Length: 30 } && value.All(char.IsAsciiLetterOrDigit);

    private static string Price(decimal value) => value.ToString("#,0.00##", Pl);

    private static string Money(decimal value) => value.ToString("#,0", Pl) + " zł";

    /// <summary>Krótki stały skrót tekstu do klucza zdarzenia.</summary>
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)), 0, 6);

    private async Task<T?> ReadAsync<T>(Guid userId, string key, CancellationToken ct) where T : class
    {
        if (await settings.GetUserSettingAsync(userId, key, ct) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null; // uszkodzony zapis - jak brak
        }
    }

    private Task WriteAsync<T>(Guid userId, string key, T value, CancellationToken ct) =>
        settings.SetUserSettingAsync(userId, key, JsonSerializer.Serialize(value), ct);
}
