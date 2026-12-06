using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests;

public class AccessAndShareTests
{
    private sealed record Setup(TestHost Host, User Owner, User Viewer, BrokerAccount First, BrokerAccount Second);

    private static async Task<Setup> CreateAsync()
    {
        var host = new TestHost();
        var owner = await host.RegisterAsync("anna", "Anna Nowak");
        var viewer = await host.RegisterAsync("bartek");
        var first = await host.CreateAccountAsync(owner.Id, "XTB");
        var second = await host.CreateAccountAsync(owner.Id, "mBank");
        await host.DepositAsync(owner.Id, first, 1000, new DateTime(2025, 9, 1));
        await host.DepositAsync(owner.Id, second, 2000, new DateTime(2025, 9, 1));
        return new Setup(host, owner, viewer, first, second);
    }

    [Fact]
    public async Task User_cannot_see_accounts_of_another_user_without_a_share()
    {
        var (host, owner, viewer, first, _) = await CreateAsync();
        using var _ = host;

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Access.GetVisibleAccountsAsync(viewer.Id, owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Access.GetViewableAsync(viewer.Id, first.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Portfolio.GetSnapshotAsync(viewer.Id, owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.GetAsync(viewer.Id, owner.Id, null));
        Assert.False(await host.Access.CanViewRedFolderAsync(viewer.Id, owner.Id));
        Assert.Empty(await host.Access.GetSharedWithMeAsync(viewer.Id));

        var deposit = (await host.Transactions.GetAsync(owner.Id, owner.Id, null))[0];
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.GetByIdAsync(viewer.Id, deposit.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.DeleteAsync(viewer.Id, deposit.Id));
    }

    [Fact]
    public async Task Share_gives_read_only_view_of_the_whole_portfolio_including_tax_losses()
    {
        var (host, owner, viewer, first, second) = await CreateAsync();
        using var _ = host;

        await host.Shares.ShareAsync(owner.Id, " BARTEK ", includeRedFolder: false);

        Assert.Equal(new[] { first.Id, second.Id }.Order(), (await host.Access.GetVisibleAccountsAsync(viewer.Id, owner.Id)).Select(a => a.Id).Order());
        Assert.Equal(second.Id, (await host.Access.GetViewableAsync(viewer.Id, second.Id)).Id);
        var shared = Assert.Single(await host.Access.GetSharedWithMeAsync(viewer.Id));
        Assert.Equal(owner.Id, shared.OwnerUserId);
        Assert.Equal("Anna Nowak", shared.OwnerDisplayName);
        Assert.False(shared.IncludesRedFolder);
        Assert.False(await host.Access.CanViewRedFolderAsync(viewer.Id, owner.Id));

        var txs = await host.Transactions.GetAsync(viewer.Id, owner.Id, null);
        Assert.Equal([1000m, 2000m], txs.Select(t => t.GrossAmount).Order());

        // Podgląd nie daje prawa edycji ani importu.
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Access.GetEditableAsync(viewer.Id, first.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.DepositAsync(viewer.Id, first, 1, new DateTime(2025, 9, 2)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Accounts.AddCashAccountAsync(viewer.Id, first.Id, "USD", null));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Accounts.DeleteAsync(viewer.Id, first.Id, deleteTransactions: true));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.DeleteAsync(viewer.Id, txs[0].Id));
        Assert.NotNull(await host.Transactions.GetByIdAsync(viewer.Id, txs[0].Id));
    }

    [Fact]
    public async Task Share_includes_accounts_created_later_and_resharing_changes_only_the_red_folder()
    {
        var (host, owner, viewer, _, _) = await CreateAsync();
        using var _ = host;

        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false);
        var third = await host.CreateAccountAsync(owner.Id, "IKE");
        Assert.Contains(third.Id, (await host.Access.GetVisibleAccountsAsync(viewer.Id, owner.Id)).Select(a => a.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Access.GetEditableAsync(viewer.Id, third.Id));
        Assert.False(await host.Access.CanViewRedFolderAsync(viewer.Id, owner.Id));

        await Assert.ThrowsAsync<DomainException>(() => host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false)); // już jest
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: true);

        Assert.True(await host.Access.CanViewRedFolderAsync(viewer.Id, owner.Id));
        Assert.True(Assert.Single(await host.Access.GetSharedWithMeAsync(viewer.Id)).IncludesRedFolder);
        var incoming = Assert.Single(await host.Shares.GetIncomingAsync(viewer.Id));
        Assert.Equal("anna", incoming.OtherUserName);
        Assert.True(incoming.IncludeRedFolder);
        var outgoing = Assert.Single(await host.Shares.GetOutgoingAsync(owner.Id));
        Assert.Equal("bartek", outgoing.OtherUserName);
        Assert.True(outgoing.IncludeRedFolder);
    }

    [Fact]
    public async Task Revoking_a_share_removes_access()
    {
        var (host, owner, viewer, first, _) = await CreateAsync();
        using var _ = host;
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false);
        var share = Assert.Single(await host.Shares.GetOutgoingAsync(owner.Id));

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Shares.RevokeAsync(viewer.Id, share.ShareId));
        await host.Shares.RevokeAsync(owner.Id, share.ShareId);

        Assert.Empty(await host.Shares.GetOutgoingAsync(owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Access.GetVisibleAccountsAsync(viewer.Id, owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Access.GetViewableAsync(viewer.Id, first.Id));
    }

    [Fact]
    public async Task Share_requests_are_validated()
    {
        var (host, owner, _, _, _) = await CreateAsync();
        using var _ = host;

        await Assert.ThrowsAsync<DomainException>(() => host.Shares.ShareAsync(owner.Id, "anna", false));
        await Assert.ThrowsAsync<DomainException>(() => host.Shares.ShareAsync(owner.Id, "nieznany", false));
        await host.Shares.ShareAsync(owner.Id, "bartek", false);
        Assert.Single(await host.Shares.GetOutgoingAsync(owner.Id));
    }
}
