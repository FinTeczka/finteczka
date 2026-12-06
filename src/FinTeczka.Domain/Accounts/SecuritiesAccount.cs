using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Accounts;

/// <summary>Rachunek papierów wartościowych (depozyt instrumentów).</summary>
public class SecuritiesAccount : Entity, ISealedEntity
{
    public Guid BrokerAccountId { get; set; }
    /// <summary>Właściciel konta maklerskiego - powtórzony w rachunku, bo nazwa jest szyfrowana jego kluczem portfela.</summary>
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Rachunek pieniężny używany domyślnie przy kupnie/sprzedaży.</summary>
    public Guid? DefaultCashAccountId { get; set; }
    public bool IsArchived { get; set; }

    /// <summary>Nazwa (można ją zmienić ręcznie) - kluczem portfela właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}
