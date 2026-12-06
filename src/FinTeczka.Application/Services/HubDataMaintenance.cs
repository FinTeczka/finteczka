using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>
/// Dane pobrane dawniej z usługi danych rynkowych (pochodzenie <see cref="Domain.Instruments.DataOrigin.Hub"/>) - usługi już nie ma, a dane
/// w starszych instalacjach zostają w bazie (kopia zapasowa ich nie zawiera). Usunąć je może administrator (<see cref="RemoveAllAsync"/>):
/// historia tych walorów pobierze się wtedy od nowa z wbudowanych źródeł.
/// </summary>
public sealed class HubDataMaintenance(IHubDataStore store, CorporateCalendarService calendar, FundProfileService funds,
    IUserRepository users, BackgroundSignals signals, AppEvents appEvents, ILogger<HubDataMaintenance> logger)
{
    /// <summary>Czy w instalacji są dane z usługi (kursy, logotypy, dane spółek, ostatnie notowania, wydarzenia spółek, składy funduszy).</summary>
    public async Task<bool> AnyAsync(CancellationToken ct = default) =>
        await store.AnyAsync(ct) || (await calendar.GetAllAsync(ct)).Values.Any(e => e.Origin == Domain.Instruments.DataOrigin.Hub)
        || (await funds.GetAllAsync(ct)).Values.Any(p => p.Origin == Domain.Instruments.DataOrigin.Hub);

    /// <summary>
    /// Usuwa wszystkie dane z usługi (administrator): walory z usuniętymi kursami pobierają historię od nowa z wbudowanych źródeł, więc w historii
    /// nie zostają luki; wydarzenia spółek i składy funduszy pobiorą się przy najbliższych zadaniach dziennych.
    /// </summary>
    public async Task<string> RemoveAllAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var deleted = await store.DeleteAllAsync(ct);
        var removedEvents = await calendar.RemoveHubDataAsync(ct);
        var profiles = await funds.RemoveHubDataAsync(ct);
        logger.LogInformation("Usunięto dane z usługi danych: {Prices} notowań, wydarzenia {Events} i składy {Profiles} walorów", deleted, removedEvents, profiles);
        signals.RequestQuoteRefresh(); // odświeżenie notowań pobiera też historię walorów ze zerowanym znacznikiem - od razu, bez czekania na cykl
        appEvents.RaiseMarketDataUpdated();
        return $"Usunięto dane z usługi danych: {deleted} notowań, wydarzenia spółek {removedEvents} i składy {profiles} walorów - historia pobierze się od nowa.";
    }
}
