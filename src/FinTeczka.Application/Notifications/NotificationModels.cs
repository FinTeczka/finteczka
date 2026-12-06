using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Notifications;

/// <summary>Rodzaj powiadomienia - użytkownik włącza i wyłącza je osobno.</summary>
public enum NotificationKind
{
    PriceAlert = 0,
    BondMaturity = 1,
    EstateDeadline = 2,
    RentalTax = 3,
    TaxReturn = 4,
    MonthlySummary = 5,
}

/// <summary>
/// Powiadomienia użytkownika (Opis.txt pkt 55): kanały (e-mail z profilu, Pushover), rodzaje i wyprzedzenie. Zapisane kluczem serwera - wysyłka
/// działa w tle także wtedy, gdy klucze danych użytkownika są zamknięte.
/// </summary>
public sealed record NotificationSettings
{
    public bool Email { get; init; }
    public bool Pushover { get; init; }
    /// <summary>Token aplikacji Pushover (pushover.net → Create an Application/API Token).</summary>
    public string? PushoverToken { get; init; }
    /// <summary>Klucz użytkownika Pushover (User Key).</summary>
    public string? PushoverUser { get; init; }
    public bool PriceAlerts { get; init; } = true;
    public bool BondMaturities { get; init; } = true;
    public bool EstateDeadlines { get; init; } = true;
    public bool RentalTax { get; init; } = true;
    public bool TaxReturn { get; init; } = true;
    public bool MonthlySummary { get; init; }
    /// <summary>Administrator: awarie zewnętrznych źródeł danych (np. Yahoo) i ich koniec (Opis.txt pkt 71).</summary>
    public bool SourceAlerts { get; init; } = true;
    /// <summary>Ile dni przed terminem przychodzi pierwsze powiadomienie (drugie w dniu terminu); 0 - tylko w dniu terminu.</summary>
    public int LeadDays { get; init; } = 7;
    /// <summary>Treść bez kwot i liczby sztuk (wiadomości przechodzą przez serwery poczty i Pushover).</summary>
    public bool WithoutAmounts { get; init; }

    public bool PushoverReady => Pushover && !string.IsNullOrWhiteSpace(PushoverToken) && !string.IsNullOrWhiteSpace(PushoverUser);
    public bool AnyChannel => Email || PushoverReady;

    public bool Wants(NotificationKind kind) => kind switch
    {
        NotificationKind.PriceAlert => PriceAlerts,
        NotificationKind.BondMaturity => BondMaturities,
        NotificationKind.EstateDeadline => EstateDeadlines,
        NotificationKind.RentalTax => RentalTax,
        NotificationKind.TaxReturn => TaxReturn,
        _ => MonthlySummary,
    };
}

public enum PriceAlertKind
{
    /// <summary>Kurs osiągnął próg albo go przekroczył w górę.</summary>
    Above = 0,
    /// <summary>Kurs spadł do progu albo niżej.</summary>
    Below = 1,
    /// <summary>Zmiana dzienna (w górę albo w dół) co najmniej o próg w procentach.</summary>
    DayChange = 2,
}

/// <summary>
/// Alert cenowy waloru. Progowy działa raz i czeka na ponowne włączenie; alert zmiany dziennej działa najwyżej raz dziennie.
/// </summary>
public sealed record PriceAlert
{
    public Guid Id { get; init; }
    public Guid InstrumentId { get; init; }
    public PriceAlertKind Kind { get; init; }
    public decimal Threshold { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime? TriggeredAtUtc { get; init; }
}

/// <summary>Alert z walorem w widoku użytkownika (null - walor usunięto) i stanem: czeka na kurs albo już zadziałał.</summary>
public sealed record PriceAlertView(PriceAlert Alert, Instrument? Instrument, bool Armed)
{
    /// <summary>Warunek słownie: „kurs ≥ 250,00 USD”, „kurs ≤ 180,00 USD”, „zmiana dzienna ≥ 5%”.</summary>
    public string Condition
    {
        get
        {
            var pl = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
            return Alert.Kind switch
            {
                PriceAlertKind.Above => $"kurs ≥ {Alert.Threshold.ToString("#,0.00##", pl)} {Instrument?.Currency}".TrimEnd(),
                PriceAlertKind.Below => $"kurs ≤ {Alert.Threshold.ToString("#,0.00##", pl)} {Instrument?.Currency}".TrimEnd(),
                _ => $"zmiana dzienna ≥ {Alert.Threshold.ToString("0.##", pl)}%",
            };
        }
    }
}

/// <summary>
/// Zaplanowane powiadomienie o terminie - przygotowane przy otwartych kluczach użytkownika (z jego danych) i zapisane kluczem serwera, żeby
/// zadanie w tle mogło je wysłać w dniu <see cref="NotifyOn"/>.
/// </summary>
/// <param name="Key">Stały identyfikator zdarzenia - to samo zdarzenie wysyła się raz.</param>
/// <param name="Amount">Dopisek z kwotą albo liczbą sztuk - pomijany przy treści bez kwot.</param>
/// <param name="Path">Strona aplikacji do odnośnika, np. „estates/…”.</param>
public sealed record PlannedNotification(string Key, NotificationKind Kind, DateOnly NotifyOn, string Text, string? Amount = null, string? Path = null);

/// <summary>Wiadomość Pushover (api.pushover.net/1/messages.json).</summary>
public sealed record PushoverMessage(string Token, string User, string Title, string Message, string? Url = null, string? UrlTitle = null);

public interface IPushoverClient
{
    /// <exception cref="PushoverRejectedException">Serwis odrzucił wiadomość (np. zły token albo klucz) - ponowienie nic nie da.</exception>
    Task SendAsync(PushoverMessage message, CancellationToken ct = default);
}

/// <summary>Pushover odrzucił wiadomość - powód z odpowiedzi serwisu (bez tokenu i klucza).</summary>
public sealed class PushoverRejectedException(string reason) : Exception(reason);
