using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;

namespace FinTeczka.Application.Services;

public sealed record SharedPortfolio(Guid OwnerUserId, string OwnerDisplayName, bool IncludesRedFolder);

/// <summary>
/// Reguły widoczności: użytkownik widzi wyłącznie własne konta oraz konta udostępnione mu do podglądu.
/// Edytować może tylko właściciel.
/// </summary>
public sealed class AccessService(IBrokerAccountRepository accounts, IShareRepository shares, IUserRepository users, Security.UserKeyStore keyStore)
{
    public Task<IReadOnlyList<BrokerAccount>> GetOwnAccountsAsync(Guid userId, CancellationToken ct = default) =>
        accounts.GetByOwnerAsync(userId, ct);

    /// <summary>Sprawdza, czy oglądający ma prawo widzieć portfel właściciela (bez pobierania listy kont).</summary>
    public async Task EnsureCanViewPortfolioAsync(Guid viewerUserId, Guid ownerUserId, CancellationToken ct = default)
    {
        if (viewerUserId != ownerUserId && !await IsSharedAsync(viewerUserId, ownerUserId, ct))
        {
            throw new AccessDeniedException("Ten portfel nie został Ci udostępniony.");
        }
    }

    /// <summary>
    /// Konta właściciela <paramref name="ownerUserId"/> widoczne dla <paramref name="viewerUserId"/>: wszystkie - dla właściciela
    /// i osoby, której udostępnił portfel do podglądu (udostępnienie zawsze obejmuje cały portfel).
    /// </summary>
    public async Task<IReadOnlyList<BrokerAccount>> GetVisibleAccountsAsync(Guid viewerUserId, Guid ownerUserId, CancellationToken ct = default)
    {
        await EnsureCanViewPortfolioAsync(viewerUserId, ownerUserId, ct);
        return await accounts.GetByOwnerAsync(ownerUserId, ct);
    }

    public async Task<IReadOnlyList<SharedPortfolio>> GetSharedWithMeAsync(Guid viewerUserId, CancellationToken ct = default)
    {
        var grants = await GrantsAsync(viewerUserId, ct);
        var result = new List<SharedPortfolio>();
        foreach (var group in grants.GroupBy(g => g.OwnerUserId))
        {
            var owner = await users.GetByIdAsync(group.Key, ct);
            if (owner is null || !owner.IsActive)
            {
                continue;
            }

            result.Add(new SharedPortfolio(owner.Id, string.IsNullOrWhiteSpace(owner.DisplayName) ? owner.UserName : owner.DisplayName,
                group.Any(g => g.IncludeRedFolder)));
        }

        return result;
    }

    public async Task<bool> CanViewRedFolderAsync(Guid viewerUserId, Guid ownerUserId, CancellationToken ct = default) =>
        viewerUserId == ownerUserId
        || (await GrantsAsync(viewerUserId, ct)).Any(s => s.OwnerUserId == ownerUserId && s.IncludeRedFolder);

    /// <summary>Konto do modyfikacji - wyłącznie właściciel (i nie konto demonstracyjne, które służy tylko do podglądu).</summary>
    public async Task<BrokerAccount> GetEditableAsync(Guid userId, Guid brokerAccountId, CancellationToken ct = default)
    {
        var account = await accounts.GetByIdAsync(brokerAccountId, ct) ?? throw new AccessDeniedException("Konto nie istnieje.");
        if (account.OwnerUserId != userId)
        {
            throw new AccessDeniedException("Możesz modyfikować wyłącznie własne konta.");
        }

        await EnsureCanModifyAsync(userId, ct);

        return account;
    }

    public async Task<BrokerAccount> GetViewableAsync(Guid viewerUserId, Guid brokerAccountId, CancellationToken ct = default)
    {
        var account = await accounts.GetByIdAsync(brokerAccountId, ct) ?? throw new AccessDeniedException("Konto nie istnieje.");
        if (account.OwnerUserId == viewerUserId)
        {
            return account;
        }

        return await IsSharedAsync(viewerUserId, account.OwnerUserId, ct) ? account : throw new AccessDeniedException();
    }

    /// <summary>
    /// Zapis własnych danych (konta, operacje, teczka, straty...) - nie dla konta demonstracyjnego i nie przy zamkniętych kluczach właściciela
    /// (np. wycofanie importu usunęłoby wtedy kopię zastąpionych operacji bez ich przywrócenia).
    /// </summary>
    public async Task EnsureCanModifyAsync(Guid userId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        keyStore.EnsureOpen(userId);
    }

    /// <summary>Udostępnienia dla oglądającego - konto demonstracyjne (publiczne hasło) nie widzi żadnych, także zapisanych wcześniej.</summary>
    private async Task<IReadOnlyList<Domain.Users.PortfolioShare>> GrantsAsync(Guid viewerUserId, CancellationToken ct) =>
        await users.GetByIdAsync(viewerUserId, ct) is { IsDemo: true } ? [] : await shares.GetByGranteeAsync(viewerUserId, ct);

    private async Task<bool> IsSharedAsync(Guid viewerUserId, Guid ownerUserId, CancellationToken ct) =>
        (await GrantsAsync(viewerUserId, ct)).Any(s => s.OwnerUserId == ownerUserId);
}
