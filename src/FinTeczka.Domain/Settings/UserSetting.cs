using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Settings;

/// <summary>
/// Ustawienie użytkownika (klucz-wartość). Wartość jest szyfrowana kluczem obszaru, którego dotyczy (<see cref="SettingKeys.AreaOf"/>) -
/// np. wydatki do zasady 3% / 4% kluczem portfela, bo widzi je też osoba, której właściciel udostępnił portfel.
/// </summary>
public class UserSetting : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Wartość - kluczem obszaru ustawienia (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}
