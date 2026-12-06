namespace FinTeczka.Domain.Common;

/// <summary>Bazowa encja z identyfikatorem GUID - niezależna od rodzaju bazy danych.</summary>
public abstract class Entity
{
    public Guid Id { get; set; } = Guid.NewGuid();
}
