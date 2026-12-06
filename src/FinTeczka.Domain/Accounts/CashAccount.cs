using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Accounts;

/// <summary>Rachunek pieniężny ("środki finansowe") w jednej walucie.</summary>
public class CashAccount : Entity, ISealedEntity
{
    public Guid BrokerAccountId { get; set; }
    /// <summary>Właściciel konta maklerskiego - powtórzony w rachunku, bo nazwa jest szyfrowana jego kluczem portfela.</summary>
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Currency { get; set; } = Currencies.Pln;
    public bool IsArchived { get; set; }

    /// <summary>Nazwa (można ją zmienić ręcznie) - kluczem portfela właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}
