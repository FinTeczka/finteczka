using System.Text.Json;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Settings;
using Radzen;

namespace FinTeczka.Web.Services;

/// <summary>
/// Zapamiętany wygląd tabel użytkownika (<see cref="Components.Ui.AppGrid{TItem}"/> z kluczem): ustawienia tabeli Radzen w ustawieniu
/// <see cref="SettingKeys.GridSettings"/> (JSON: klucz tabeli → ustawienia), szyfrowane jak inne ustawienia profilu. Bez numeru strony - tabela
/// otwiera się zawsze na pierwszej. Konto demonstracyjne niczego nie zapisuje (ustawienia trwają do odświeżenia strony); uszkodzony zapis
/// tabeli to wygląd domyślny. Zapis czyta ustawienie od nowa i zmienia tylko swoją tabelę - zapisy z kilku kart przeglądarki się nie nadpisują.
/// </summary>
public sealed class GridSettingsStore(SettingsService settings, UserContext ctx) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, string>? _grids;

    public void Dispose() => _gate.Dispose();

    /// <summary>Zapamiętane ustawienia tabeli; null - wygląd domyślny.</summary>
    public async Task<DataGridSettings?> LoadAsync(string key) =>
        (await GridsAsync()).TryGetValue(key, out var json) ? Unpack(json) : null;

    /// <summary>Zapis ustawień tabeli; null - powrót do wyglądu domyślnego (usunięcie zapisu).</summary>
    public async Task SaveAsync(string key, DataGridSettings? value)
    {
        await _gate.WaitAsync();
        try
        {
            // Zapis od nowa z bazy, nie z pamięci obwodu - druga karta przeglądarki mogła w międzyczasie zapisać inne tabele (konto demo nie zapisuje,
            // więc u niego zostaje pamięć obwodu).
            await ctx.InitializeAsync();
            var grids = ctx.IsDemo ? await GridsAsync() : _grids = Parse(await settings.GetUserSettingAsync(ctx.UserId, SettingKeys.GridSettings));
            if (value is null)
            {
                if (!grids.Remove(key))
                {
                    return;
                }
            }
            else
            {
                grids[key] = Pack(value);
            }

            if (ctx.UserId != Guid.Empty && !ctx.IsDemo)
            {
                await settings.SetUserSettingAsync(ctx.UserId, SettingKeys.GridSettings, JsonSerializer.Serialize(grids));
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Zapis ustawień jednej tabeli: kolumny (sortowanie, filtry, widoczność, kolejność, szerokość), grupy i liczba wierszy - bez strony.</summary>
    public static string Pack(DataGridSettings value) =>
        JsonSerializer.Serialize(new DataGridSettings { Columns = value.Columns, Groups = value.Groups, PageSize = value.PageSize });

    /// <summary>Ustawienia jednej tabeli z zapisu; uszkodzony zapis - null (wygląd domyślny).</summary>
    public static DataGridSettings? Unpack(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<DataGridSettings>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Zapisy tabel z ustawienia użytkownika (klucz tabeli → <see cref="Pack"/>); uszkodzone ustawienie - bez zapisów.</summary>
    public static Dictionary<string, string> Parse(string? json)
    {
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                if (JsonSerializer.Deserialize<Dictionary<string, string>>(json) is { } stored)
                {
                    return new Dictionary<string, string>(stored, StringComparer.Ordinal);
                }
            }
            catch (JsonException)
            {
                // Uszkodzony zapis - wszystkie tabele w wyglądzie domyślnym.
            }
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private async Task<Dictionary<string, string>> GridsAsync()
    {
        if (_grids is not null)
        {
            return _grids;
        }

        // Tabela może się wczytać przed stroną, która zwykle przygotowuje kontekst użytkownika.
        await ctx.InitializeAsync();
        return _grids = Parse(await settings.GetUserSettingAsync(ctx.UserId, SettingKeys.GridSettings));
    }
}
