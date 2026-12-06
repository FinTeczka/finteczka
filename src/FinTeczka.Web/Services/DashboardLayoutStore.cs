using FinTeczka.Application.Services;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Web.Services;

/// <summary>
/// Własny układ Pulpitu użytkownika (<see cref="DashboardLayout"/>) w ustawieniu <see cref="SettingKeys.DashboardLayout"/> - układ należy do
/// oglądającego, więc ten sam jest przy własnym i przy udostępnionym portfelu. Konto demonstracyjne niczego nie zapisuje: jego układ trwa
/// do odświeżenia strony.
/// </summary>
public sealed class DashboardLayoutStore(SettingsService settings, UserContext ctx)
{
    private IReadOnlyList<DashboardTile>? _unsaved;

    public async Task<IReadOnlyList<DashboardTile>> LoadAsync()
    {
        await ctx.InitializeAsync();
        return Persistent
            ? DashboardLayout.Parse(await settings.GetUserSettingAsync(ctx.UserId, SettingKeys.DashboardLayout))
            : _unsaved ?? DashboardLayout.Default;
    }

    /// <summary>Zapis układu; układ domyślny zapisuje się jako brak własnego układu - wtedy nowe kafelki domyślne kolejnych wersji pojawią się same.</summary>
    public async Task SaveAsync(IReadOnlyList<DashboardTile> tiles)
    {
        await ctx.InitializeAsync();
        var isDefault = tiles.SequenceEqual(DashboardLayout.Default);
        if (Persistent)
        {
            await settings.SetUserSettingAsync(ctx.UserId, SettingKeys.DashboardLayout, isDefault ? "" : DashboardLayout.Serialize(tiles));
        }
        else
        {
            _unsaved = isDefault ? null : tiles;
        }
    }

    private bool Persistent => ctx.UserId != Guid.Empty && !ctx.IsDemo;
}
