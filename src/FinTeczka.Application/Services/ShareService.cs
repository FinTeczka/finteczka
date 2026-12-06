using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Services;

public sealed record ShareView(Guid ShareId, Guid OtherUserId, string OtherUserName, string OtherDisplayName, bool IncludeRedFolder, DateTime CreatedAtUtc);

/// <summary>Udostępnianie portfela do podglądu innym użytkownikom - zawsze całego, bez prawa zmian.</summary>
public sealed class ShareService(IShareRepository shares, IUserRepository users, Security.UserKeyService keys, AppEvents events)
{
    /// <summary>Udostępnia cały portfel; dla istniejącego udostępnienia zmienia tylko dostęp do czerwonej teczki.</summary>
    public async Task ShareAsync(Guid ownerUserId, string granteeUserName, bool includeRedFolder, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerUserId, ct);
        var grantee = await users.GetByUserNameAsync(User.NormalizeUserName(granteeUserName ?? string.Empty), ct);
        if (grantee is null || !grantee.IsActive)
        {
            throw new DomainException("Nie znaleziono aktywnego użytkownika o podanym loginie.");
        }

        if (grantee.IsDemo)
        {
            throw new DomainException("Konta demonstracyjnego nie można wybrać - jego login i hasło są podane na ekranie logowania, więc portfel zobaczyłby każdy.");
        }

        if (grantee.Id == ownerUserId)
        {
            throw new DomainException("Nie możesz udostępnić portfela samemu sobie.");
        }

        var existing = (await shares.GetByOwnerAsync(ownerUserId, ct)).Where(s => s.GranteeUserId == grantee.Id).ToList();
        if (existing.Count == 1 && existing[0].IncludeRedFolder == includeRedFolder)
        {
            throw new DomainException("Ten użytkownik ma już podgląd Twojego portfela.");
        }

        foreach (var old in existing)
        {
            await shares.DeleteAsync(old.Id, ct);
        }

        await shares.AddAsync(new PortfolioShare
        {
            OwnerUserId = ownerUserId,
            GranteeUserId = grantee.Id,
            IncludeRedFolder = includeRedFolder,
            CreatedAtUtc = existing.Count > 0 ? existing.Min(s => s.CreatedAtUtc) : DateTime.UtcNow,
        }, ct);
        if (!includeRedFolder && existing.Any(s => s.IncludeRedFolder))
        {
            // Teczka przestaje być udostępniona - jej klucz znika u odbiorcy także wtedy, gdy klucze właściciela są zamknięte.
            await keys.RevokeSharedKeysAsync(ownerUserId, grantee.Id, [KeyArea.RedFolder], ct);
        }

        await keys.SyncSharesAsync(ownerUserId, ct); // zaszyfrowane dane właściciela czytelne dla odbiorcy także pod jego nieobecność
        events.RaisePortfolioChanged(ownerUserId);
    }

    public async Task RevokeAsync(Guid ownerUserId, Guid shareId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerUserId, ct);
        var share = (await shares.GetByOwnerAsync(ownerUserId, ct)).FirstOrDefault(s => s.Id == shareId)
            ?? throw new AccessDeniedException("Udostępnienie nie istnieje.");
        await shares.DeleteAsync(share.Id, ct);
        // Odbiorca traci klucze obszarów właściciela - także w otwartej sesji i przy zamkniętych kluczach właściciela (bez nich SyncSharesAsync
        // nic nie robi, a zawinięcia zostawałyby w bazie).
        await keys.RevokeSharedKeysAsync(ownerUserId, share.GranteeUserId, null, ct);
        await keys.SyncSharesAsync(ownerUserId, ct);
        events.RaisePortfolioChanged(ownerUserId);
    }

    public async Task<IReadOnlyList<ShareView>> GetOutgoingAsync(Guid ownerUserId, CancellationToken ct = default) =>
        await ViewsAsync(await shares.GetByOwnerAsync(ownerUserId, ct), s => s.GranteeUserId, ct);

    public async Task<IReadOnlyList<ShareView>> GetIncomingAsync(Guid granteeUserId, CancellationToken ct = default) =>
        await ViewsAsync(await shares.GetByGranteeAsync(granteeUserId, ct), s => s.OwnerUserId, ct);

    private async Task<IReadOnlyList<ShareView>> ViewsAsync(IReadOnlyList<PortfolioShare> list, Func<PortfolioShare, Guid> other, CancellationToken ct)
    {
        var result = new List<ShareView>();
        foreach (var s in list)
        {
            var u = await users.GetByIdAsync(other(s), ct);
            result.Add(new ShareView(s.Id, other(s), u?.UserName ?? "?", u?.DisplayName ?? "?", s.IncludeRedFolder, s.CreatedAtUtc));
        }

        return result;
    }
}
