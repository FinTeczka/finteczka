using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Users;

/// <summary>
/// Udostępnienie portfela innemu użytkownikowi wyłącznie do podglądu - zawsze całego (wszystkie konta, także założone później),
/// np. mąż udostępnia portfel żonie. Czerwona teczka - tylko gdy właściciel ją dołączy.
/// </summary>
public class PortfolioShare : Entity
{
    public Guid OwnerUserId { get; set; }
    public Guid GranteeUserId { get; set; }
    public bool IncludeRedFolder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
