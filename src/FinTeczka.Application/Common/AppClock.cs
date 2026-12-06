using FinTeczka.Application.Abstractions;

namespace FinTeczka.Application.Common;

/// <summary>Zegar aplikacji w strefie Europe/Warsaw (daty sesji, "dzisiaj" dla obligacji i podatków).</summary>
public sealed class AppClock : IAppClock
{
    private readonly TimeProvider _time;
    private readonly TimeZoneInfo _zone;

    public AppClock(TimeProvider time)
    {
        _time = time;
        _zone = ResolveZone();
    }

    public DateTime UtcNow => _time.GetUtcNow().UtcDateTime;
    public DateTime LocalNow => TimeZoneInfo.ConvertTimeFromUtc(UtcNow, _zone);
    public DateOnly Today => DateOnly.FromDateTime(LocalNow);

    public DateTime ToUtc(DateTime local)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // Godzina, której nie ma (zmiana na czas letni) - pierwsza istniejąca po niej.
        return TimeZoneInfo.ConvertTimeToUtc(_zone.IsInvalidTime(unspecified) ? unspecified.AddHours(1) : unspecified, _zone);
    }

    public DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), _zone);

    public static TimeZoneInfo ResolveZone()
    {
        foreach (var id in new[] { "Europe/Warsaw", "Central European Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.Local;
    }
}
