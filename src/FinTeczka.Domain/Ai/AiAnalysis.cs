using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Ai;

/// <summary>
/// Analiza waloru przygotowana przez model AI na prośbę użytkownika - zapisana, żeby wrócić do niej bez ponownego (płatnego) zapytania.
/// Pytanie i odpowiedź są szyfrowane kluczem profilu właściciela (<see cref="ISealedEntity"/>); jawne zostają walor, data, dostawca i model.
/// </summary>
public class AiAnalysis : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid InstrumentId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public AiProvider Provider { get; set; }

    /// <summary>Model, który odpowiedział (z odpowiedzi dostawcy - przy przekierowaniu na model zapasowy inny niż wybrany).</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Scenariusz analizy (np. „technical”, „custom” - własne pytanie).</summary>
    public string Scenario { get; set; } = string.Empty;

    /// <summary>Własne pytanie użytkownika (scenariusz „custom”) - szyfrowane.</summary>
    public string? Question { get; set; }

    /// <summary>Czy do danych dołączono pozycję użytkownika (ilość, średnią cenę, wynik).</summary>
    public bool IncludedPosition { get; set; }

    /// <summary>Odpowiedź modelu (JSON w ustalonym formacie albo zwykły tekst, gdy model go nie dotrzymał) - szyfrowana.</summary>
    public string Answer { get; set; } = string.Empty;

    public int InputTokens { get; set; }
    public int OutputTokens { get; set; }
    public int DurationMs { get; set; }

    /// <summary>Pytanie i odpowiedź - kluczem profilu właściciela.</summary>
    public string? Sealed { get; set; }
}
