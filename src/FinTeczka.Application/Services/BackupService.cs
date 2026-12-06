using System.Reflection;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

public sealed record BackupCreated(string FileName, BackupManifest Manifest, IReadOnlyList<string> Warnings);

/// <param name="Compatible">Czy kopię da się przywrócić w tej wersji aplikacji (nie pochodzi z nowszej).</param>
public sealed record BackupInspection(BackupManifest Manifest, bool Compatible, string? Problem);

/// <param name="SafetyCopy">Kopia zabezpieczająca danych sprzed przywrócenia (na serwerze), null - instalacja była pusta.</param>
public sealed record BackupRestored(BackupManifest Manifest, string? SafetyCopy);

/// <summary>
/// Kopia zapasowa całej instalacji: wszystkie tabele w plikach XML, spakowane i zaszyfrowane hasłem podawanym przy każdym eksporcie
/// (serwer go nie przechowuje). Tworzy i przywraca administrator; w pustej instalacji (bez kont poza demonstracyjnym) przywrócić może
/// każdy - jak założyć pierwsze konto administratora. Przed zastąpieniem danych powstaje kopia zabezpieczająca na serwerze.
/// </summary>
public sealed class BackupService(
    IBackupStore store,
    IBackupFile files,
    IBackupArchive archive,
    IUserRepository users,
    ISecretProtector protector,
    Security.UserKeyMaintenance keys,
    EulerpoolInsightsCache insights,
    AppEvents events,
    IAppClock clock)
{
    public const int MinPasswordLength = 12;
    public const int SafetyCopiesKept = 3;
    public const string FileExtension = ".ftkopia";

    private const string SettingSecret = "ustawienie";
    private const string AnswersSecret = "odpowiedzi-teczki";
    private const string EmergencySecret = "klucz-awaryjny";

    /// <summary>Jedna operacja na raz - eksport w trakcie podmiany bazy zapisałby pół starych, pół nowych danych.</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly string AppVersion = ReadAppVersion();

    public async Task<BackupCreated> CreateAsync(Guid actorId, string password, string confirmation, Stream output, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, actorId, ct);
        ValidateNewPassword(password, confirmation);
        var actor = await users.GetByIdAsync(actorId, ct);

        await Gate.WaitAsync(ct);
        try
        {
            var (manifest, warnings) = await WriteCurrentAsync(actor?.UserName ?? string.Empty, password, output, ct);
            return new BackupCreated($"finteczka-kopia-{clock.LocalNow:yyyy-MM-dd_HH-mm}{FileExtension}", manifest, warnings);
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>Czy przywrócić można bez logowania - instalacja nie ma kont poza demonstracyjnym.</summary>
    public async Task<bool> IsEmptyInstallationAsync(CancellationToken ct = default) =>
        (await users.GetAllAsync(ct)).All(u => u.IsDemo);

    /// <summary>Odczyt opisu kopii (sprawdza hasło i zgodność wersji) - przed potwierdzeniem przywrócenia.</summary>
    public async Task<BackupInspection> InspectAsync(Guid? actorId, Stream input, string password, CancellationToken ct = default)
    {
        await EnsureCanRestoreAsync(actorId, ct);
        var manifest = await files.ReadManifestAsync(input, password, ct);
        var problem = CompatibilityProblem(manifest);
        return new BackupInspection(manifest, problem is null, problem);
    }

    public async Task<BackupRestored> RestoreAsync(Guid? actorId, Stream input, string password, CancellationToken ct = default)
    {
        await EnsureCanRestoreAsync(actorId, ct);

        await Gate.WaitAsync(ct);
        try
        {
            var (manifest, snapshot) = await files.ReadAsync(input, password, ct);
            if (CompatibilityProblem(manifest) is { } problem)
            {
                throw new DomainException(problem);
            }

            string? safetyCopy = null;
            if (!await IsEmptyInstallationAsync(ct))
            {
                // Obecne dane zaszyfrowane tym samym hasłem co przywracana kopia - administrator właśnie je podał.
                var actor = actorId is { } id ? await users.GetByIdAsync(id, ct) : null;
                await using (var stream = archive.Create($"przed-przywroceniem-{clock.LocalNow:yyyy-MM-dd_HH-mm-ss}{FileExtension}", out var savedAs))
                {
                    safetyCopy = savedAs;
                    await WriteCurrentAsync(actor?.UserName ?? string.Empty, password, stream, ct);
                }

                archive.Prune(SafetyCopiesKept);
            }

            ApplySecrets(snapshot);
            RestartRedFolderCountdowns(snapshot);
            await store.ReplaceAllAsync(snapshot, ct);
            // Klucz serwera, sekret do kluczy i lista użytkowników z szyfrowaniem pochodzą teraz z kopii; klucze w pamięci należały do starych danych.
            await keys.ReloadAfterRestoreAsync(ct);

            // Pamięć podręczna portfeli i wyników jest kluczowana wersjami danych i notowań - nowe wersje unieważniają stare wpisy.
            // Analizy spółek i puls rynku z pamięci należały do poprzednich danych (kopia ich nie zawiera - pobiorą się od nowa).
            insights.Clear();
            events.RaiseMarketDataUpdated();
            events.RaiseSettingsChanged();
            foreach (var user in snapshot.Users)
            {
                events.RaisePortfolioChanged(user.Id);
            }

            return new BackupRestored(manifest, safetyCopy);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task<IReadOnlyList<BackupArchiveFile>> GetSafetyCopiesAsync(Guid actorId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, actorId, ct);
        return archive.List();
    }

    public async Task<string> GetSafetyCopyPathAsync(Guid actorId, string fileName, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, actorId, ct);
        return archive.GetPath(fileName) ?? throw new DomainException("Nie ma takiej kopii zabezpieczającej.");
    }

    private async Task<(BackupManifest Manifest, IReadOnlyList<string> Warnings)> WriteCurrentAsync(string createdBy, string password, Stream output,
        CancellationToken ct)
    {
        var snapshot = await store.ReadAllAsync(ct);
        var warnings = ExtractSecrets(snapshot);
        var manifest = new BackupManifest
        {
            FormatVersion = files.FormatVersion,
            CreatedAtUtc = clock.UtcNow,
            AppVersion = AppVersion,
            SchemaVersion = await store.GetSchemaVersionAsync(ct),
            CreatedBy = createdBy,
            UserNames = snapshot.Users.Where(u => !u.IsDemo).Select(u => u.UserName).Order(StringComparer.OrdinalIgnoreCase).ToList(),
        };
        await files.WriteAsync(snapshot, manifest, password, output, ct);
        return (manifest, warnings);
    }

    private async Task EnsureCanRestoreAsync(Guid? actorId, CancellationToken ct)
    {
        if (actorId is { } id)
        {
            await AdminGuard.EnsureAsync(users, id, ct);
        }
        else if (!await IsEmptyInstallationAsync(ct))
        {
            throw new AccessDeniedException("Bez logowania kopię można przywrócić tylko w pustej instalacji. Zaloguj się jako administrator.");
        }
    }

    private string? CompatibilityProblem(BackupManifest manifest) =>
        store.IsKnownSchemaVersion(manifest.SchemaVersion)
            ? null
            : $"Kopia pochodzi z nowszej wersji aplikacji ({manifest.AppVersion}). Zaktualizuj aplikację i dopiero wtedy przywróć kopię.";

    private static void ValidateNewPassword(string password, string confirmation)
    {
        if ((password ?? string.Empty).Length < MinPasswordLength)
        {
            throw new DomainException($"Hasło do kopii musi mieć co najmniej {MinPasswordLength} znaków - chroni dane wszystkich użytkowników.");
        }

        if (password != confirmation)
        {
            throw new DomainException("Hasła do kopii nie są takie same.");
        }
    }

    /// <summary>
    /// Sekrety z kluczy tej instalacji trafiają do kopii odszyfrowane (cała kopia jest zaszyfrowana hasłem). Sekret, którego nie da się odczytać,
    /// zostaje zaszyfrowany jak w bazie - zadziała po przywróceniu w tej samej instalacji, a w innej trzeba go wpisać ponownie.
    /// </summary>
    private List<string> ExtractSecrets(BackupSnapshot snapshot)
    {
        var warnings = new List<string>();
        foreach (var setting in snapshot.Settings.Where(s => s.Value.Length > 0))
        {
            if (ProtectedSecrets.Find(setting.Key) is not { } definition)
            {
                continue;
            }

            if (ProtectedSecrets.Read(protector, definition, setting.Value) is { } plain)
            {
                snapshot.Secrets.Add(new BackupSecret { Kind = SettingSecret, Key = setting.Key, Value = plain });
                setting.Value = string.Empty;
            }
            else
            {
                warnings.Add(definition.UnreadableInBackup);
            }
        }

        foreach (var recipient in snapshot.RedFolderRecipients.Where(r => r.AnswersProtected.Length > 0))
        {
            if (protector.Unprotect(RedFolderAlertService.AnswersPurpose, recipient.AnswersProtected) is { } plain)
            {
                snapshot.Secrets.Add(new BackupSecret { Kind = AnswersSecret, Key = recipient.Id.ToString(), Value = plain });
                recipient.AnswersProtected = string.Empty;
            }
            else
            {
                warnings.Add($"Odpowiedzi osoby {recipient.Name} (czerwona teczka) nie da się odczytać - po przywróceniu w innej instalacji trzeba je ustawić ponownie.");
            }
        }

        // Klucz awaryjny (zgoda użytkownika) jest zaszyfrowany kluczami serwera - w kopii odszyfrowany, jak pozostałe sekrety.
        foreach (var keySet in snapshot.UserKeySets.Where(k => k.EmergencyWrap is { Length: > 0 }))
        {
            if (protector.Unprotect(Security.UserKeyService.EmergencyPurpose, keySet.EmergencyWrap!) is { } plain)
            {
                snapshot.Secrets.Add(new BackupSecret { Kind = EmergencySecret, Key = keySet.UserId.ToString(), Value = plain });
                keySet.EmergencyWrap = null;
            }
            else
            {
                warnings.Add("Klucza awaryjnego jednego z użytkowników nie da się odczytać - po przywróceniu w innej instalacji reset jego hasła będzie wymagał kodu odzyskiwania.");
            }
        }

        return warnings;
    }

    /// <summary>
    /// Daty aktywności z kopii są stare (np. sprzed miesiąca) - bez tego zadanie w tle uznałoby właścicieli za nieaktywnych od dnia kopii
    /// i wysłało czerwone teczki bliskim. Włączone powiadomienia (jeszcze niewysłane) odliczają od chwili przywrócenia, ostrzeżenia od nowa.
    /// Teczka wysłana przed zrobieniem kopii wraca unieważniona, jak po „Unieważnij linki”: linki z maili sprzed przywrócenia nie działają
    /// (właściciel mógł je potem unieważnić), teczka nie wychodzi od razu do osób, do których wtedy nie doszła, a karencja nie otwiera dostępu.
    /// Teczki próbne z terminem sprzed przywrócenia są odwołane - inaczej zaległe wyszłyby od razu.
    /// </summary>
    private void RestartRedFolderCountdowns(BackupSnapshot snapshot)
    {
        var now = clock.UtcNow;
        foreach (var alert in snapshot.RedFolderAlerts)
        {
            if (alert.TriggeredAtUtc is not null)
            {
                foreach (var recipient in snapshot.RedFolderRecipients.Where(r => r.OwnerUserId == alert.OwnerUserId))
                {
                    recipient.RevokeAccess();
                }

                alert.Revoke(now);
                snapshot.RedFolderAlertEvents.Add(new RedFolderAlertEvent
                {
                    OwnerUserId = alert.OwnerUserId, AtUtc = now, Kind = RedFolderAlertEventKind.Revoked,
                    Detail = "przywrócenie kopii zapasowej - teczka była już wysłana: linki unieważnione, odliczanie od nowa",
                });
            }
            else if (alert.Enabled)
            {
                alert.RestartCountdown(now);
                snapshot.RedFolderAlertEvents.Add(new RedFolderAlertEvent
                {
                    OwnerUserId = alert.OwnerUserId, AtUtc = now, Kind = RedFolderAlertEventKind.CheckIn, Detail = "przywrócenie kopii zapasowej - odliczanie od nowa",
                });
            }
        }

        foreach (var recipient in snapshot.RedFolderRecipients.Where(r => r.TestScheduledAtUtc < now))
        {
            (recipient.TestScheduledAtUtc, recipient.TestFailedAtUtc) = (null, null);
            snapshot.RedFolderAlertEvents.Add(new RedFolderAlertEvent
            {
                OwnerUserId = recipient.OwnerUserId, RecipientId = recipient.Id, AtUtc = now, Kind = RedFolderAlertEventKind.TestSkipped,
                Detail = "termin minął przed przywróceniem kopii zapasowej - zaplanuj próbę ponownie",
            });
        }
    }

    private void ApplySecrets(BackupSnapshot snapshot)
    {
        foreach (var secret in snapshot.Secrets)
        {
            switch (secret.Kind)
            {
                case SettingSecret when ProtectedSecrets.Find(secret.Key) is { } definition
                                        && snapshot.Settings.FirstOrDefault(s => s.Key == secret.Key) is { } setting:
                    setting.Value = protector.Protect(definition.Purpose, secret.Value);
                    break;
                case AnswersSecret when Guid.TryParse(secret.Key, out var id) && snapshot.RedFolderRecipients.FirstOrDefault(r => r.Id == id) is { } recipient:
                    recipient.AnswersProtected = protector.Protect(RedFolderAlertService.AnswersPurpose, secret.Value);
                    break;
                case EmergencySecret when Guid.TryParse(secret.Key, out var userId) && snapshot.UserKeySets.FirstOrDefault(k => k.UserId == userId) is { } keySet:
                    keySet.EmergencyWrap = protector.Protect(Security.UserKeyService.EmergencyPurpose, secret.Value);
                    break;
            }
        }

        snapshot.Secrets.Clear();
    }

    private static string ReadAppVersion()
    {
        var assembly = typeof(BackupService).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString() ?? "?";
        return version.Split('+')[0];
    }
}
