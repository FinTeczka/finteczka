using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Services;

/// <summary>
/// Prywatne listy obserwowanych (tablica notowań, pasek kursów, pulpit). Przy pierwszym użyciu lista użytkownika powstaje
/// z listy domyślnej (instrumenty oznaczone przez administratora) - wcześniejsza wspólna lista nie ginie.
/// </summary>
public sealed class WatchlistService(
    IWatchlistRepository watchlist,
    IInstrumentRepository instruments,
    InstrumentCatalog catalog,
    IUserRepository users,
    AppEvents events,
    BackgroundSignals signals)
{
    public async Task<IReadOnlyList<Instrument>> GetAsync(Guid userId, CancellationToken ct = default)
    {
        var items = await EnsureAsync(userId, ct);
        var map = (await catalog.GetAsync(userId, items.Select(i => i.InstrumentId).ToList(), ct)).Where(i => i.IsVisibleTo(userId)).ToDictionary(i => i.Id);
        return items.OrderBy(i => i.Order).Where(i => map.ContainsKey(i.InstrumentId)).Select(i => map[i.InstrumentId]).ToList();
    }

    public async Task<IReadOnlySet<Guid>> GetIdsAsync(Guid userId, CancellationToken ct = default) =>
        (await EnsureAsync(userId, ct)).Select(i => i.InstrumentId).ToHashSet();

    public async Task SetAsync(Guid userId, Guid instrumentId, bool watched, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var items = await EnsureAsync(userId, ct);
        var present = items.Any(i => i.InstrumentId == instrumentId);
        if (watched && !present)
        {
            _ = await instruments.GetByIdAsync(instrumentId, ct) is { } found && found.IsVisibleTo(userId) ? found : throw new DomainException("Instrument nie istnieje.");
            await watchlist.AddAsync(new WatchlistItem { UserId = userId, InstrumentId = instrumentId, Order = items.Count == 0 ? 0 : items.Max(i => i.Order) + 1 }, ct);
            signals.RequestQuoteRefresh();
        }
        else if (!watched && present)
        {
            await watchlist.DeleteAsync(userId, instrumentId, ct);
        }

        events.RaiseMarketDataUpdated();
    }

    private async Task<IReadOnlyList<WatchlistItem>> EnsureAsync(Guid userId, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new AccessDeniedException();
        var items = await watchlist.GetByUserAsync(userId, ct);
        if (user.WatchlistInitialized)
        {
            return items;
        }

        var order = items.Count == 0 ? 0 : items.Max(i => i.Order) + 1;
        foreach (var instrument in (await instruments.GetWatchedAsync(ct)).Where(d => items.All(i => i.InstrumentId != d.Id)))
        {
            await watchlist.AddAsync(new WatchlistItem { UserId = userId, InstrumentId = instrument.Id, Order = order++ }, ct);
        }

        await users.PatchAsync(userId, u => u.WatchlistInitialized = true, ct);
        return await watchlist.GetByUserAsync(userId, ct);
    }
}
