using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Instruments;

/// <summary>
/// Walor scalony przez administratora z innym (identyfikator - walor usunięty). Kopie operacji zapamiętane do wycofania importu są zaszyfrowane
/// kluczami właścicieli, więc scalenie nie może w nich podmienić waloru - robi to wycofanie importu, przenosząc operacje na walor docelowy.
/// </summary>
public class InstrumentAlias : Entity
{
    public Guid TargetInstrumentId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
