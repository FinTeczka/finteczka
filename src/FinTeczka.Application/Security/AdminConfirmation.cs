using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Security;

/// <summary>
/// Działania administratora na cudzych kontach i kluczach serwera (uprawnienia administratora, nowe konto, reset hasła, wyłączenie drugiego
/// składnika, porzucenie kluczy sejfu) wymagają jego bieżącego hasła: samo ciasteczko sesji nie wystarcza - przejęta sesja administratora
/// dawałaby trwały dostęp (własne konto administratora, nowe hasło ofiary). Limit prób wspólny z logowaniem (<see cref="PasswordAttempts"/>).
/// </summary>
public sealed class AdminConfirmation(IUserRepository users, IPasswordHasher hasher, PasswordAttempts attempts)
{
    public const string WrongPasswordMessage = "Twoje hasło jest nieprawidłowe.";

    /// <summary>Administrator (aktywny, nie konto demonstracyjne) z poprawnym bieżącym hasłem; inaczej <see cref="AccessDeniedException"/> albo <see cref="DomainException"/>.</summary>
    public async Task EnsureAsync(Guid adminId, string? password, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var admin = await users.GetByIdAsync(adminId, ct) ?? throw new AccessDeniedException("Operacja wymaga uprawnień administratora.");
        await attempts.ConfirmAsync(adminId, password, p => hasher.Verify(admin.PasswordHash, p, out _) ? admin : null, WrongPasswordMessage, ct);
    }
}
