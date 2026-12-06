using System.Text.Json;
using System.Text.Json.Nodes;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>
/// Ustawienia JSON kluczowane identyfikatorem waloru (walor → dane). Scalanie walorów przenosi dane w tabelach od razu i zapamiętuje alias
/// (identyfikator duplikatu → walor docelowy, <c>InstrumentAlias</c>), ale ustawień zaszyfrowanych kluczami innych użytkowników przenieść
/// nie może - ich odczyt podmienia więc identyfikatory duplikatów na docelowe (<see cref="Remap{T}"/>), a kolejny zapis utrwala zmianę.
/// Ustawienia globalne (dane publiczne) przepisuje od razu scalanie, a przy starcie - porządki po starszych wersjach (<see cref="RewriteJson"/>).
/// </summary>
public static class InstrumentKeyedData
{
    /// <summary>Globalne ustawienia kluczowane walorem: składy funduszy, wyniki i dywidendy spółek, sprawdzenia ISIN.</summary>
    public static readonly IReadOnlyList<string> GlobalKeys = [SettingKeys.FundProfiles, SettingKeys.CorporateCalendar, SettingKeys.IsinChecks];

    /// <summary>
    /// Słownik z identyfikatorami scalonych walorów zamienionymi na docelowe. Gdy walor docelowy ma już wpis, łączy je <paramref name="combine"/>
    /// (pierwszy argument - wpis docelowy). Bez aliasów w kluczach - ten sam słownik.
    /// </summary>
    public static IReadOnlyDictionary<Guid, T> Remap<T>(IReadOnlyDictionary<Guid, T> items, IReadOnlyDictionary<Guid, Guid> aliases, Func<T, T, T> combine)
    {
        if (aliases.Count == 0 || !items.Keys.Any(aliases.ContainsKey))
        {
            return items;
        }

        var result = items.Where(i => !aliases.ContainsKey(i.Key)).ToDictionary(i => i.Key, i => i.Value);
        foreach (var (id, value) in items.Where(i => aliases.ContainsKey(i.Key)))
        {
            var target = aliases[id];
            result[target] = result.TryGetValue(target, out var existing) ? combine(existing, value) : value;
        }

        return result;
    }

    /// <summary>Identyfikator waloru po scaleniu: docelowy dla duplikatu, inaczej ten sam.</summary>
    public static Guid Resolve(Guid instrumentId, IReadOnlyDictionary<Guid, Guid> aliases) =>
        aliases.TryGetValue(instrumentId, out var target) ? target : instrumentId;

    /// <summary>
    /// Obiekt JSON kluczowany walorem po scaleniu i usunięciu walorów: wpis duplikatu przechodzi na walor docelowy (gdy ten nie ma własnego),
    /// a wpisy walorów spoza <paramref name="existing"/> znikają (null - bez tego sprawdzania). Null - nic się nie zmieniło albo zapis
    /// nie jest obiektem JSON.
    /// </summary>
    public static string? RewriteJson(string json, IReadOnlyDictionary<Guid, Guid> aliases, IReadOnlySet<Guid>? existing)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null; // uszkodzony zapis - zostaje, jak dotąd czytany jako brak danych
        }

        if (root is null)
        {
            return null;
        }

        var entries = root.Select(p => (Name: p.Key, Id: Guid.TryParse(p.Key, out var id) ? id : (Guid?)null)).ToList();
        // Walory z własnym wpisem - wpis duplikatu ich nie zastępuje.
        var taken = entries.Where(e => e.Id is { } id && !aliases.ContainsKey(id)).Select(e => e.Id!.Value).ToHashSet();
        var changed = false;
        foreach (var (name, id) in entries)
        {
            if (id is not { } instrumentId)
            {
                continue;
            }

            var target = Resolve(instrumentId, aliases);
            var keep = existing is null || existing.Contains(target);
            if (target == instrumentId && keep)
            {
                continue;
            }

            var value = root[name];
            root.Remove(name);
            changed = true;
            if (target != instrumentId && keep && taken.Add(target))
            {
                root[target.ToString()] = value;
            }
        }

        return changed ? root.ToJsonString() : null;
    }
}
