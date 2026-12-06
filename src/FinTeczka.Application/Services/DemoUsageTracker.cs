using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using FinTeczka.Application.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>
/// Licznik wejść na ekran logowania i logowań na konto demonstracyjne (bez adresów IP i danych odwiedzających). Zdarzenia liczą się w pamięci,
/// a do ustawienia globalnego trafiają zbiorczo po chwili (<see cref="FlushDelay"/>): ekran logowania nie czeka na zapis do bazy i nie zależy
/// od jego powodzenia, a seria wejść (np. robot) to jeden zapis zamiast zapisu przy każdym żądaniu. Zdarzenia z ostatnich sekund przed
/// zatrzymaniem programu przepadają - to licznik orientacyjny.
/// </summary>
public sealed class DemoUsageTracker(IServiceScopeFactory scopes, IAppClock clock, TimeProvider time, ILogger<DemoUsageTracker> logger) : IDisposable
{
    /// <summary>Tyle od pierwszego niezapisanego zdarzenia do zapisu.</summary>
    public static readonly TimeSpan FlushDelay = TimeSpan.FromSeconds(10);
    private const int RetentionDays = 30;

    private readonly Lock _sync = new();
    private readonly SemaphoreSlim _storeGate = new(1, 1);
    private StoredDemoUsage _pending = new();
    private bool _flushScheduled;

    public void Dispose() => _storeGate.Dispose();

    /// <summary>Dolicza udane logowanie na konto demonstracyjne.</summary>
    public void RecordLogin() => Record((data, dayKey, nowUtc) =>
    {
        data.TotalLogins++;
        data.LastLoginAtUtc = nowUtc;
        data.DailyLogins[dayKey] = data.DailyLogins.GetValueOrDefault(dayKey) + 1;
    });

    /// <summary>Dolicza otwarcie ekranu logowania przy włączonym koncie demonstracyjnym.</summary>
    public void RecordLoginPageView() => Record((data, dayKey, _) =>
    {
        data.TotalLoginPageViews++;
        data.DailyLoginPageViews[dayKey] = data.DailyLoginPageViews.GetValueOrDefault(dayKey) + 1;
    });

    /// <summary>Stan licznika: zapisany i jeszcze niezapisany razem.</summary>
    public async Task<DemoUsageStats> GetStatsAsync(CancellationToken ct = default)
    {
        StoredDemoUsage data;
        await _storeGate.WaitAsync(ct);
        try
        {
            data = await ReadStoredAsync(ct);
            lock (_sync)
            {
                data.Add(_pending);
            }
        }
        finally
        {
            _storeGate.Release();
        }

        var today = clock.Today;
        var todayKey = DayKey(today);
        return new DemoUsageStats(
            TotalLogins: data.TotalLogins,
            TodayLogins: data.DailyLogins.GetValueOrDefault(todayKey),
            Last7DaysLogins: SumRecentDays(data.DailyLogins, today, 7),
            Last30DaysLogins: SumRecentDays(data.DailyLogins, today, 30),
            TotalLoginPageViews: data.TotalLoginPageViews,
            TodayLoginPageViews: data.DailyLoginPageViews.GetValueOrDefault(todayKey),
            LastLoginAtUtc: data.LastLoginAtUtc);
    }

    /// <summary>Zeruje licznik - także zdarzenia jeszcze niezapisane.</summary>
    public async Task ResetAsync(CancellationToken ct = default)
    {
        await _storeGate.WaitAsync(ct);
        try
        {
            lock (_sync)
            {
                _pending = new StoredDemoUsage();
            }

            await WriteStoredAsync(new StoredDemoUsage(), ct);
        }
        finally
        {
            _storeGate.Release();
        }
    }

    /// <summary>Zapisuje zdarzenia zebrane w pamięci; po błędzie zapisu zostają w pamięci do kolejnej próby.</summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        await _storeGate.WaitAsync(ct);
        try
        {
            StoredDemoUsage batch;
            lock (_sync)
            {
                (batch, _pending, _flushScheduled) = (_pending, new StoredDemoUsage(), false);
            }

            if (batch.IsEmpty)
            {
                return;
            }

            try
            {
                var stored = await ReadStoredAsync(ct);
                stored.Add(batch);
                var today = clock.Today;
                PruneOldDays(stored.DailyLogins, today);
                PruneOldDays(stored.DailyLoginPageViews, today);
                await WriteStoredAsync(stored, ct);
            }
            catch
            {
                lock (_sync)
                {
                    _pending.Add(batch);
                }

                throw;
            }
        }
        finally
        {
            _storeGate.Release();
        }
    }

    private void Record(Action<StoredDemoUsage, string, DateTime> mutate)
    {
        bool schedule;
        lock (_sync)
        {
            mutate(_pending, DayKey(clock.Today), clock.UtcNow);
            (schedule, _flushScheduled) = (!_flushScheduled, true);
        }

        if (schedule)
        {
            _ = FlushLaterAsync();
        }
    }

    private async Task FlushLaterAsync()
    {
        try
        {
            await Task.Delay(FlushDelay, time);
            await FlushAsync();
        }
        catch (Exception ex)
        {
            // Np. zablokowana baza albo zatrzymywanie programu - licznik jest pomocniczy; niezapisane zdarzenia spróbuje zapisać kolejne.
            logger.LogWarning(ex, "Nie udało się zapisać licznika konta demonstracyjnego");
        }
    }

    private async Task<StoredDemoUsage> ReadStoredAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var json = await scope.ServiceProvider.GetRequiredService<SettingsService>().GetDemoUsageJsonAsync(ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new StoredDemoUsage();
        }

        try
        {
            var data = JsonSerializer.Deserialize<StoredDemoUsage>(json) ?? new StoredDemoUsage();
            data.DailyLogins ??= [];
            data.DailyLoginPageViews ??= [];
            return data;
        }
        catch (JsonException)
        {
            return new StoredDemoUsage();
        }
    }

    private async Task WriteStoredAsync(StoredDemoUsage data, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SettingsService>().SetDemoUsageJsonAsync(JsonSerializer.Serialize(data), ct);
    }

    private static string DayKey(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static bool TryDay(string key, out DateOnly day) => DateOnly.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static int SumRecentDays(Dictionary<string, int> daily, DateOnly today, int days)
    {
        var cutoff = today.AddDays(-(days - 1));
        return daily.Where(e => TryDay(e.Key, out var day) && day >= cutoff && day <= today).Sum(e => e.Value);
    }

    private static void PruneOldDays(Dictionary<string, int> daily, DateOnly today)
    {
        var cutoff = today.AddDays(-RetentionDays);
        foreach (var key in daily.Keys.Where(k => !TryDay(k, out var day) || day < cutoff).ToList())
        {
            daily.Remove(key);
        }
    }

    private sealed class StoredDemoUsage
    {
        public int TotalLogins { get; set; }
        public int TotalLoginPageViews { get; set; }
        public DateTime? LastLoginAtUtc { get; set; }
        public Dictionary<string, int> DailyLogins { get; set; } = [];
        public Dictionary<string, int> DailyLoginPageViews { get; set; } = [];

        [JsonIgnore]
        public bool IsEmpty => TotalLogins == 0 && TotalLoginPageViews == 0;

        public void Add(StoredDemoUsage other)
        {
            TotalLogins += other.TotalLogins;
            TotalLoginPageViews += other.TotalLoginPageViews;
            LastLoginAtUtc = other.LastLoginAtUtc > (LastLoginAtUtc ?? DateTime.MinValue) ? other.LastLoginAtUtc : LastLoginAtUtc;
            foreach (var (day, count) in other.DailyLogins)
            {
                DailyLogins[day] = DailyLogins.GetValueOrDefault(day) + count;
            }

            foreach (var (day, count) in other.DailyLoginPageViews)
            {
                DailyLoginPageViews[day] = DailyLoginPageViews.GetValueOrDefault(day) + count;
            }
        }
    }
}
