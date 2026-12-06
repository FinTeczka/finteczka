using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Abstractions;

/// <summary>Passkeys użytkowników (WebAuthn).</summary>
public interface IPasskeyRepository
{
    Task<IReadOnlyList<UserPasskey>> GetByUserAsync(Guid userId, CancellationToken ct = default);
    Task<UserPasskey?> FindByCredentialIdAsync(string credentialId, CancellationToken ct = default);
    Task<int> CountAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Użytkownicy z co najmniej jednym passkeyem (lista użytkowników u administratora).</summary>
    Task<IReadOnlyCollection<Guid>> GetUserIdsAsync(CancellationToken ct = default);
    Task AddAsync(UserPasskey passkey, CancellationToken ct = default);

    /// <summary>Zmiana bieżącego wiersza (licznik podpisów, ostatnie użycie, zawinięcie PRF) w jednej transakcji; null - nie ma takiego passkeya.</summary>
    Task<UserPasskey?> UpdateAsync(Guid id, Action<UserPasskey> change, CancellationToken ct = default);

    Task DeleteAsync(Guid userId, Guid id, CancellationToken ct = default);
    Task DeleteAllAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Passkeys przestają otwierać dane i zostają drugim składnikiem: po zaczęciu od nowa (nowy klucz główny - zawinięcia nie pasują) i po zmianie
    /// hasła przez użytkownika (passkey dodany z przejętej sesji nie przetrwa zmiany hasła).
    /// </summary>
    Task ClearPrfWrapsAsync(Guid userId, CancellationToken ct = default);
}
