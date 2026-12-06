using FinTeczka.Domain.Estates;

namespace FinTeczka.Application.Abstractions;

/// <summary>Nieruchomości z przeglądami, ubezpieczeniami i wpisami najmu - prywatne, każdy widzi tylko swoje.</summary>
public interface IEstateRepository
{
    Task<IReadOnlyList<Estate>> GetEstatesAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<Estate?> GetEstateAsync(Guid id, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje nieruchomość (klucz: Id).</summary>
    Task UpsertEstateAsync(Estate estate, CancellationToken ct = default);
    /// <summary>Usuwa nieruchomość właściciela razem z jej przeglądami, ubezpieczeniami, wpisami najmu oraz licznikami mediów i ich odczytami.</summary>
    Task DeleteEstateAsync(Guid ownerUserId, Guid estateId, CancellationToken ct = default);

    /// <summary>
    /// Liczniki właściciela bez nieruchomości (sprzed nieruchomości albo z dawnej kopii zapasowej) trafiają do jego domyślnej nieruchomości,
    /// tworzonej, gdy jej nie ma - jako wiersz jawny (bez danych wrażliwych; szyfruje go pierwsze otwarcie kluczy). Zwraca liczbę przypisanych liczników.
    /// </summary>
    Task<int> AdoptOrphanMetersAsync(Guid ownerUserId, DateTime nowUtc, CancellationToken ct = default);

    Task<IReadOnlyList<EstateInspection>> GetInspectionsAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje przegląd (klucz: Id).</summary>
    Task UpsertInspectionAsync(EstateInspection inspection, CancellationToken ct = default);
    Task DeleteInspectionAsync(Guid ownerUserId, Guid inspectionId, CancellationToken ct = default);

    Task<IReadOnlyList<EstateInsurance>> GetInsurancesAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje polisę (klucz: Id).</summary>
    Task UpsertInsuranceAsync(EstateInsurance insurance, CancellationToken ct = default);
    Task DeleteInsuranceAsync(Guid ownerUserId, Guid insuranceId, CancellationToken ct = default);

    Task<IReadOnlyList<EstateEntry>> GetEntriesAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje wpis najmu (klucz: Id).</summary>
    Task UpsertEntryAsync(EstateEntry entry, CancellationToken ct = default);
    Task DeleteEntryAsync(Guid ownerUserId, Guid entryId, CancellationToken ct = default);
}
