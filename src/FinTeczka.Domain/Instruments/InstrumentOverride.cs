using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Instruments;

/// <summary>
/// Własna wersja waloru z bazy głównej u jednego użytkownika (Opis.txt pkt 32): pola zmienione przez niego zastępują dane bazy głównej,
/// a niezmienione idą za nią. <see cref="QuoteInstrumentId"/> - inne źródło notowań (np. ten sam papier z innej giełdy z Yahoo albo
/// prywatna kopia z własnymi notowaniami); kursy przeliczane na walutę waloru, więc operacje i koszty zostają bez zmian.
/// </summary>
public class InstrumentOverride : Entity
{
    public Guid UserId { get; set; }
    public Guid InstrumentId { get; set; }
    public string? Symbol { get; set; }
    public string? Name { get; set; }
    public string? Isin { get; set; }
    public string? Exchange { get; set; }
    public InstrumentType? Type { get; set; }
    public string? Country { get; set; }
    public string? Sector { get; set; }
    public string? Website { get; set; }
    public Guid? QuoteInstrumentId { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public bool IsEmpty => Symbol is null && Name is null && Isin is null && Exchange is null && Type is null && Country is null && Sector is null
                           && Website is null && QuoteInstrumentId is null;

    /// <summary>Zmiany opisowe na kopii waloru z bazy głównej (notowania - osobno, ze źródła <see cref="QuoteInstrumentId"/>).</summary>
    public void ApplyTo(Instrument view)
    {
        view.Symbol = Symbol ?? view.Symbol;
        view.Name = Name ?? view.Name;
        view.Isin = Isin ?? view.Isin;
        view.Exchange = Exchange ?? view.Exchange;
        view.Type = Type ?? view.Type;
        view.Country = Country ?? view.Country;
        view.Sector = Sector ?? view.Sector;
        view.Website = Website ?? view.Website;
    }
}
