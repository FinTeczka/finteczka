using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Instruments;

/// <summary>Instrument na liście obserwowanych użytkownika (tablica notowań, pasek kursów, pulpit) - lista prywatna.</summary>
public class WatchlistItem : Entity
{
    public Guid UserId { get; set; }
    public Guid InstrumentId { get; set; }
    public int Order { get; set; }
}
