using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Import;

/// <summary>Importer z pliku według schematu użytkownika (implementacja w warstwie infrastruktury - odczyt CSV i arkuszy).</summary>
public interface IImportSchemaImporterFactory
{
    ITransactionImporter Create(ImportSchema schema);
}

/// <summary>
/// Schematy importu użytkownika (Opis.txt pkt 49) - w ustawieniach użytkownika (<see cref="SettingKeys.ImportSchemas"/>), szyfrowane kluczem
/// portfela jak reguły importu. Każdy schemat to osobny format na stronie Import (klucz „schema:{id}”).
/// </summary>
public sealed class ImportSchemaService(SettingsService settings, IUserRepository users, IImportSchemaImporterFactory factory)
{
    public const string KeyPrefix = "schema:";
    public const int MaxSchemas = 50;

    public static string ImporterKey(Guid schemaId) => KeyPrefix + schemaId.ToString("N");

    public static Guid? SchemaId(string importerKey) =>
        importerKey.StartsWith(KeyPrefix, StringComparison.Ordinal) && Guid.TryParseExact(importerKey[KeyPrefix.Length..], "N", out var id) ? id : null;

    /// <summary>Schematy użytkownika; uszkodzony zapis (np. ręczna zmiana bazy) nie blokuje strony importu - jak brak schematów.</summary>
    public async Task<IReadOnlyList<ImportSchema>> GetAsync(Guid userId, CancellationToken ct = default) =>
        await ReadAsync(userId, ct) ?? [];

    /// <summary>
    /// Zapisane schematy; null - zapis jest nieczytelny. Zapisane przez FinTeczka po sprawdzeniu - schemat, którego nowsza wersja aplikacji już
    /// nie przyjmuje, nie znika, ale nie da się go użyć.
    /// </summary>
    private async Task<List<ImportSchema>?> ReadAsync(Guid userId, CancellationToken ct)
    {
        var raw = await settings.GetUserSettingAsync(userId, SettingKeys.ImportSchemas, ct);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        try
        {
            return (JsonSerializer.Deserialize<List<ImportSchema>>(raw) ?? []).OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Schematy do zmiany - nieczytelny zapis to odmowa, bo nadpisanie go nową listą skasowałoby wszystkie schematy.</summary>
    private async Task<List<ImportSchema>> ReadForChangeAsync(Guid userId, CancellationToken ct) =>
        await ReadAsync(userId, ct) ?? throw new DomainException(
            "Zapisanych schematów importu nie da się odczytać (uszkodzony zapis) - zmiana skasowałaby je wszystkie. Odtwórz dane z kopii zapasowej albo napisz do administratora.");

    /// <summary>Importery ze wszystkich poprawnych schematów użytkownika.</summary>
    public async Task<IReadOnlyList<ITransactionImporter>> GetImportersAsync(Guid userId, CancellationToken ct = default) =>
        (await GetAsync(userId, ct)).Where(s => ImportSchemas.Validate(s).Count == 0).Select(factory.Create).ToList();

    public async Task<ITransactionImporter> GetImporterAsync(Guid userId, Guid schemaId, CancellationToken ct = default)
    {
        var schema = (await GetAsync(userId, ct)).FirstOrDefault(s => s.Id == schemaId) ?? throw new DomainException("Schemat importu nie istnieje.");
        var errors = ImportSchemas.Validate(schema);
        return errors.Count == 0 ? factory.Create(schema) : throw new DomainException("Schemat importu jest nieprawidłowy: " + string.Join(" ", errors));
    }

    /// <summary>
    /// Zapis schematu z tekstu (np. odpowiedź AI) - nowy albo zastępujący <paramref name="replaceId"/>. Błędy schematu jako
    /// <see cref="DomainException"/> z listą do pokazania użytkownikowi.
    /// </summary>
    public async Task<ImportSchema> SaveAsync(Guid userId, string json, Guid? replaceId = null, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var (parsed, errors) = ImportSchemas.Parse(json);
        if (parsed is null || errors.Count > 0)
        {
            throw new DomainException(string.Join(Environment.NewLine, errors));
        }

        var schemas = await ReadForChangeAsync(userId, ct);
        if (replaceId is { } id && schemas.All(s => s.Id != id))
        {
            throw new DomainException("Schemat importu nie istnieje.");
        }

        var schema = parsed with { Id = replaceId ?? Guid.NewGuid(), Name = parsed.Name.Trim() };
        if (schemas.Any(s => s.Id != schema.Id && string.Equals(s.Name, schema.Name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new DomainException($"Schemat „{schema.Name}” już jest - zmień nazwę w polu „name” albo edytuj tamten schemat.");
        }

        schemas.RemoveAll(s => s.Id == schema.Id);
        if (schemas.Count >= MaxSchemas)
        {
            throw new DomainException($"Najwyżej {MaxSchemas} schematów importu.");
        }

        schemas.Add(schema);
        await settings.SetUserSettingAsync(userId, SettingKeys.ImportSchemas, JsonSerializer.Serialize(schemas), ct);
        return schema;
    }

    public async Task DeleteAsync(Guid userId, Guid schemaId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var schemas = (await ReadForChangeAsync(userId, ct)).Where(s => s.Id != schemaId).ToList();
        await settings.SetUserSettingAsync(userId, SettingKeys.ImportSchemas, JsonSerializer.Serialize(schemas), ct);
    }
}
