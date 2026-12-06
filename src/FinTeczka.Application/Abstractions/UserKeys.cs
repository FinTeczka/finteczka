using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Abstractions;

/// <summary>Klucze danych użytkowników: zawinięcia klucza głównego, klucze obszarów i sesje kluczy.</summary>
public interface IUserKeyRepository
{
    Task<UserKeySet?> GetKeySetAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Użytkownicy z włączonym szyfrowaniem danych.</summary>
    Task<IReadOnlyList<Guid>> GetEnabledUserIdsAsync(CancellationToken ct = default);

    /// <summary>Zestawy kluczy z kluczem awaryjnym (zgoda użytkownika na reset hasła przez administratora bez utraty dostępu do danych) - jednym zapytaniem.</summary>
    Task<IReadOnlyList<UserKeySet>> GetEmergencyKeySetsAsync(CancellationToken ct = default);

    /// <summary>Zapis zestawu kluczy (nowy albo zmiana zawinięć).</summary>
    Task SaveKeySetAsync(UserKeySet keySet, CancellationToken ct = default);

    Task<IReadOnlyList<UserAreaKey>> GetAreaKeysAsync(Guid userId, CancellationToken ct = default);
    Task AddAreaKeysAsync(IReadOnlyCollection<UserAreaKey> keys, CancellationToken ct = default);

    Task AddSessionAsync(UserKeySession session, CancellationToken ct = default);
    Task<UserKeySession?> GetSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task ExtendSessionAsync(Guid sessionId, DateTime expiresAtUtc, CancellationToken ct = default);
    Task DeleteSessionAsync(Guid sessionId, CancellationToken ct = default);
    Task DeleteSessionsAsync(Guid userId, CancellationToken ct = default);
    Task<int> DeleteExpiredSessionsAsync(DateTime nowUtc, CancellationToken ct = default);

    /// <summary>Publiczne klucze ECDH użytkowników (tylko ci, którzy je mają) - do zawijania kluczy udostępnianych obszarów.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetPublicKeysAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default);
    Task<IReadOnlyList<ShareKey>> GetShareKeysForOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<ShareKey>> GetShareKeysForGranteeAsync(Guid granteeUserId, CancellationToken ct = default);
    Task AddShareKeysAsync(IReadOnlyCollection<ShareKey> keys, CancellationToken ct = default);
    Task DeleteShareKeysAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);

    /// <summary>Wszystkie klucze użytkownika: zestaw, klucze obszarów, sesje i zawinięcia udostępnień jego i dla niego (zaczynanie od nowa).</summary>
    Task DeleteAllKeysAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>Pierwsze zaszyfrowanie jawnych wierszy (<see cref="ISealedEntity"/>) - po włączeniu szyfrowania użytkownika i dla kluczy serwera.</summary>
public interface ISealedDataMigrator
{
    /// <summary>Szyfruje jawne wiersze właściciela we wszystkich obszarach jego kluczy (klucze muszą być otwarte). Wynik - liczba wierszy.</summary>
    Task<int> SealOwnerAsync(Guid ownerId, CancellationToken ct = default);

    /// <summary>
    /// Czy właściciel ma wiersze zaszyfrowane swoimi kluczami (w którymkolwiek obszarze); false - wszystkie jego dane są jeszcze jawne
    /// (np. pierwsze zaszyfrowanie po włączeniu szyfrowania się nie udało), więc da się je odczytać bez jego kluczy.
    /// </summary>
    Task<bool> HasSealedOwnerRowsAsync(Guid ownerId, CancellationToken ct = default);

    /// <summary>Szyfruje kluczem serwera jawne wiersze obszaru <see cref="KeyArea.Server"/> (adresy e-mail, nazwy). Wynik - liczba wierszy.</summary>
    Task<int> SealServerAreaAsync(CancellationToken ct = default);

    /// <summary>
    /// Usuwa dane właściciela zaszyfrowane jego kluczami - po utracie hasła i kodu odzyskiwania nikt ich nie otworzy - oraz odpowiedzi bliskich
    /// zaszyfrowane kluczem jego teczki. Jawne wiersze zostają (zaszyfruje je nowy klucz). Wynik - liczba usuniętych wierszy.
    /// </summary>
    Task<int> DiscardOwnerAsync(Guid ownerId, CancellationToken ct = default);

    /// <summary>
    /// Po utracie klucza serwera (porzucone klucze sejfu): wiersze zaszyfrowane nim są nie do odczytania - nazwy użytkowników wracają do loginów,
    /// adresy e-mail, kody z aplikacji uwierzytelniającej (z kodami zapasowymi), wiadomości osobiste i szczegóły dziennika teczek znikają,
    /// nazwy passkeys wracają do „Passkey”, a osoby z czerwonych teczek i przygotowane PDF są usuwane.
    /// Wiersze zostają jawne - nowy klucz serwera szyfruje je przy wczytaniu.
    /// </summary>
    Task<ServerAreaReset> ResetServerAreaAsync(CancellationToken ct = default);
}

/// <param name="Users">Użytkownicy z nazwą przywróconą do loginu i bez adresu e-mail.</param>
/// <param name="Recipients">Usunięte osoby z czerwonych teczek (imię, adres i pytania były nieczytelne).</param>
/// <param name="OtherRows">Wiadomości osobiste i wpisy dziennika teczek bez nieczytelnej treści.</param>
public sealed record ServerAreaReset(int Users, int Recipients, int OtherRows)
{
    public static ServerAreaReset None { get; } = new(0, 0, 0);
}
