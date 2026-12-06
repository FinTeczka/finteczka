using System.Text.Json;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>
/// Zapis wpisanych stanów kont bankowych (<see cref="SettingKeys.NetWorthBankStates"/>: konto → stany od najstarszego) - wspólny dla majątku
/// (<see cref="NetWorthService"/>) i usuwania konta (<see cref="BankService.DeleteAccountAsync"/>), które nie może sięgać do serwisu majątku
/// (ten zależy od serwisu kont).
/// </summary>
internal static class BankStatesStore
{
    public static async Task<Dictionary<Guid, IReadOnlyList<BalanceAnchor>>> ReadAsync(SettingsService settings, Guid userId, CancellationToken ct)
    {
        var states = (Read<Dictionary<Guid, List<BalanceAnchor>>>(await settings.GetUserSettingAsync(userId, SettingKeys.NetWorthBankStates, ct)) ?? [])
            .Where(s => s.Value is { Count: > 0 })
            .ToDictionary(s => s.Key, s => (IReadOnlyList<BalanceAnchor>)s.Value.OrderBy(x => x.Date).ToList());
        // Starszy zapis (jeden stan na konto) obowiązuje do pierwszej zmiany stanów - wtedy przechodzi do nowego.
        foreach (var (accountId, anchor) in Read<Dictionary<Guid, BalanceAnchor>>(await settings.GetUserSettingAsync(userId, SettingKeys.NetWorthBankBalances, ct)) ?? [])
        {
            states.TryAdd(accountId, [anchor]);
        }

        return states;
    }

    public static async Task WriteAsync(SettingsService settings, Guid userId, IReadOnlyDictionary<Guid, IReadOnlyList<BalanceAnchor>> states, CancellationToken ct)
    {
        await settings.SetUserSettingAsync(userId, SettingKeys.NetWorthBankStates, JsonSerializer.Serialize(states), ct);
        // Stany ze starszego zapisu są już w nowym (odczyt je dołączył) - starszy zapis znika, żeby usunięte konto nie wróciło.
        if (await settings.GetUserSettingAsync(userId, SettingKeys.NetWorthBankBalances, ct) is { Length: > 0 })
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.NetWorthBankBalances, string.Empty, ct);
        }
    }

    /// <summary>Usuwa stany usuniętego konta.</summary>
    public static async Task RemoveAccountAsync(SettingsService settings, Guid userId, Guid accountId, CancellationToken ct)
    {
        var states = await ReadAsync(settings, userId, ct);
        if (states.Remove(accountId))
        {
            await WriteAsync(settings, userId, states, ct);
        }
    }

    private static T? Read<T>(string? json) where T : class
    {
        if (json is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null; // uszkodzony zapis - jak brak
        }
    }
}
