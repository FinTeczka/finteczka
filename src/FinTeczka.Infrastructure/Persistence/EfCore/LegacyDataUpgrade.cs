using FinTeczka.Domain.Settings;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

/// <summary>
/// Dane zapisane przez starsze wersje, których migracje schematu nie przenoszą. Działa po migracjach przy starcie i po przywróceniu kopii
/// ze starszej wersji:
/// <list type="bullet">
/// <item>ustawienia użytkowników z tabeli ustawień globalnych (klucz <c>user:{id:N}:{nazwa}</c>) i reguły importu z plików brokerów
/// (<c>Import.Rules.{format}.{id:N}</c>) trafiają do <see cref="UserSetting"/>;</item>
/// <item>rachunki pieniężne i papierów dostają właściciela swojego konta maklerskiego (jego kluczem portfela szyfrowane są ich nazwy);</item>
/// <item>paczki importu rachunków usuniętych przez starsze wersje przechodzą na inny rachunek swojego pliku albo znikają
/// (<see cref="EfImportBatchRepository.DetachBrokerAccountsAsync"/>);</item>
/// <item>globalne dane kluczowane walorem (składy funduszy, wyniki i dywidendy, sprawdzenia ISIN) scalonych duplikatów przechodzą na walor
/// docelowy, a usuniętych walorów - znikają (<see cref="Application.Services.InstrumentKeyedData"/>);</item>
/// <item>ustawienia wycofanych funkcji znikają (<see cref="RetiredUserSettings"/>).</item>
/// </list>
/// Przeniesione wiersze są jawne - szyfruje je <see cref="Sealing.SealedDataMigrator"/> przy najbliższym otwarciu kluczy właściciela.
/// </summary>
internal static class LegacyDataUpgrade
{
    private const string UserSettingPrefix = "user:";
    private const int OwnerIdLength = 32;

    /// <summary>Ustawienia użytkowników wycofanych funkcji: instalacja w usłudze danych rynkowych (klucz podpisu żądań, usługa wycofana 6.12.2026).</summary>
    private static readonly string[] RetiredUserSettings = ["DataService.Installation"];

    public static async Task RunAsync(FinTeczkaDbContext db, CancellationToken ct)
    {
        var rawSealing = db.RawSealing;
        db.RawSealing = true; // klucze właścicieli są tu zamknięte - nowe wiersze zostają jawne, a istniejące pakiety bez zmian
        try
        {
            await MoveUserSettingsAsync(db, ct);
            await AssignSubAccountOwnersAsync(db, ct);
            await DetachDeletedAccountsAsync(db, ct);
            await RewriteInstrumentKeyedSettingsAsync(db, ct);
            await db.UserSettings.Where(s => RetiredUserSettings.Contains(s.Key)).ExecuteDeleteAsync(ct);
        }
        finally
        {
            db.RawSealing = rawSealing;
        }
    }

    private static async Task MoveUserSettingsAsync(FinTeczkaDbContext db, CancellationToken ct)
    {
        var legacy = await db.Settings.AsNoTracking()
            .Where(s => s.Key.StartsWith(UserSettingPrefix) || s.Key.StartsWith(SettingKeys.ImportRulesPrefix)).ToListAsync(ct);
        if (legacy.Count == 0)
        {
            return;
        }

        var existing = (await db.UserSettings.AsNoTracking().Select(s => new { s.OwnerUserId, s.Key }).ToListAsync(ct))
            .Select(s => (s.OwnerUserId, s.Key)).ToHashSet();
        var moved = new List<string>();
        foreach (var setting in legacy)
        {
            if (UserSettingOf(setting.Key) is not { } target)
            {
                continue;
            }

            var (owner, key) = target;
            // Wpis, który już jest w nowej tabeli, wygrywa, a pusty (np. przywrócone reguły domyślne) nic nie znaczy - dawny tylko znika.
            if (setting.Value.Length > 0 && existing.Add((owner, key)))
            {
                db.UserSettings.Add(new UserSetting { OwnerUserId = owner, Key = key, Value = setting.Value, UpdatedAtUtc = setting.UpdatedAtUtc });
            }

            moved.Add(setting.Key);
        }

        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await db.Settings.Where(s => moved.Contains(s.Key)).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Właściciel i nazwa ustawienia użytkownika zapisanego przez starszą wersję w tabeli ustawień globalnych: <c>user:{id bez kresek}:{nazwa}</c>
    /// albo reguły importu <c>Import.Rules.{format}.{id bez kresek}</c> (nazwa <see cref="SettingKeys.ImportRules"/>); null - inny klucz.
    /// </summary>
    private static (Guid Owner, string Key)? UserSettingOf(string key)
    {
        if (key.StartsWith(UserSettingPrefix, StringComparison.Ordinal))
        {
            var rest = key[UserSettingPrefix.Length..];
            return rest.Length > OwnerIdLength + 1 && rest[OwnerIdLength] == ':' && Guid.TryParseExact(rest[..OwnerIdLength], "N", out var owner)
                ? (owner, rest[(OwnerIdLength + 1)..])
                : null;
        }

        return key.StartsWith(SettingKeys.ImportRulesPrefix, StringComparison.Ordinal) && key.Length > SettingKeys.ImportRulesPrefix.Length + OwnerIdLength + 1
               && key[^(OwnerIdLength + 1)] == '.' && Guid.TryParseExact(key[^OwnerIdLength..], "N", out var rulesOwner)
            ? (rulesOwner, key[..^(OwnerIdLength + 1)])
            : null;
    }

    private static async Task AssignSubAccountOwnersAsync(FinTeczkaDbContext db, CancellationToken ct)
    {
        var accountIds = (await db.CashAccounts.Where(c => c.OwnerUserId == Guid.Empty).Select(c => c.BrokerAccountId).ToListAsync(ct))
            .Concat(await db.SecuritiesAccounts.Where(s => s.OwnerUserId == Guid.Empty).Select(s => s.BrokerAccountId).ToListAsync(ct))
            .Distinct().ToList();
        if (accountIds.Count == 0)
        {
            return;
        }

        foreach (var account in await db.BrokerAccounts.Where(a => accountIds.Contains(a.Id)).Select(a => new { a.Id, a.OwnerUserId }).ToListAsync(ct))
        {
            await db.CashAccounts.Where(c => c.BrokerAccountId == account.Id && c.OwnerUserId == Guid.Empty)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerUserId, account.OwnerUserId), ct);
            await db.SecuritiesAccounts.Where(s => s.BrokerAccountId == account.Id && s.OwnerUserId == Guid.Empty)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.OwnerUserId, account.OwnerUserId), ct);
        }
    }

    /// <summary>Paczki importu rachunków, których już nie ma - także przed migracją kluczy obcych (<see cref="EfDataStoreInitializer"/>).</summary>
    internal static async Task DetachDeletedAccountsAsync(FinTeczkaDbContext db, CancellationToken ct)
    {
        var missing = await db.ImportBatches.Where(b => !db.BrokerAccounts.Any(a => a.Id == b.BrokerAccountId))
            .Select(b => b.BrokerAccountId).Distinct().ToListAsync(ct);
        if (missing.Count > 0)
        {
            await EfImportBatchRepository.DetachBrokerAccountsAsync(db, missing, ct);
        }
    }

    private static async Task RewriteInstrumentKeyedSettingsAsync(FinTeczkaDbContext db, CancellationToken ct)
    {
        var settings = await db.Settings.AsTracking().Where(s => Application.Services.InstrumentKeyedData.GlobalKeys.Contains(s.Key)).ToListAsync(ct);
        if (settings.Count == 0)
        {
            return;
        }

        var aliases = await db.InstrumentAliases.ToDictionaryAsync(a => a.Id, a => a.TargetInstrumentId, ct);
        var existing = (await db.Instruments.Select(i => i.Id).ToListAsync(ct)).ToHashSet();
        foreach (var setting in settings)
        {
            if (Application.Services.InstrumentKeyedData.RewriteJson(setting.Value, aliases, existing) is { } rewritten)
            {
                (setting.Value, setting.UpdatedAtUtc) = (rewritten, DateTime.UtcNow);
            }
        }

        db.ChangeTracker.DetectChanges(); // odtwarzanie kopii wyłącza samoczynne wykrywanie zmian - bez tego zmiany by nie zapisały się
        await db.SaveChangesAsync(ct);
    }
}
