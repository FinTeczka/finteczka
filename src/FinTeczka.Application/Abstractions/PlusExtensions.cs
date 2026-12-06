using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Licensing;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Bramka funkcji modułu FinTeczka Plus. Wersja Podstawowa bez modułu Plus rejestruje domyślną implementację
/// <see cref="CoreOnlyFeatureGate"/> (<see cref="IsPlusInstalled"/> = false); moduł Plus podmienia ją na pełny serwis licencji.
/// </summary>
public interface IFeatureGate
{
    /// <summary>True, gdy w tej instalacji załadowany jest moduł FinTeczka Plus (niezależnie od stanu klucza).</summary>
    bool IsPlusInstalled { get; }

    Task<bool> HasProAsync(Guid ownerId, ProFeature feature, CancellationToken ct = default);

    Task EnsureProAsync(Guid ownerId, ProFeature feature, CancellationToken ct = default);

    /// <summary>Okresowe sprawdzenie kluczy uruchamiane z zadania dziennego; null w wydaniu bez modułu Plus.</summary>
    Task<string?> ValidateDueAsync(CancellationToken ct = default);
}

/// <summary>Domyślna bramka w wydaniu Podstawowym (bez załadowanego modułu FinTeczka Plus).</summary>
public sealed class CoreOnlyFeatureGate : IFeatureGate
{
    public bool IsPlusInstalled => false;

    public Task<bool> HasProAsync(Guid ownerId, ProFeature feature, CancellationToken ct = default) => Task.FromResult(false);

    public Task EnsureProAsync(Guid ownerId, ProFeature feature, CancellationToken ct = default) =>
        throw new ProRequiredException(feature, "Ta funkcja jest dostępna w wydaniu FinTeczka Plus.");

    public Task<string?> ValidateDueAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
}

/// <summary>Dane wejściowe do zbudowania harmonogramu podatku (<see cref="ITaxSchedule"/>) dla stóp zwrotu po podatku.</summary>
public sealed record TaxScheduleRequest(
    IReadOnlyList<Transaction> Transactions,
    AccountCatalog Catalog,
    IReadOnlyDictionary<Guid, Instrument> Instruments,
    IFxRateLookup Fx,
    Func<Guid, DateOnly, decimal?> UnitPrice,
    Func<Guid, DateOnly, DateOnly, decimal?>? LotUnitValue,
    DateOnly Until,
    IReadOnlyList<TaxLoss> DeclaredLosses,
    TreatyRates Treaties,
    ISet<Guid>? Scope,
    Func<int, decimal>? IkzeReliefRate);

/// <summary>Fabryka harmonogramu podatku do stóp zwrotu po podatku (implementowana przez moduł FinTeczka Plus).</summary>
public interface ITaxScheduleFactory
{
    ITaxSchedule? Create(TaxScheduleRequest request);
}

/// <summary>Domyślna fabryka w wydaniu Podstawowym - bez harmonogramu podatku PIT-38.</summary>
public sealed class NullTaxScheduleFactory : ITaxScheduleFactory
{
    public ITaxSchedule? Create(TaxScheduleRequest request) => null;
}

/// <summary>Skrócony wynik podatku za bieżący rok dla Pulpitu i Czerwonej teczki (dostarczany przez moduł FinTeczka Plus).</summary>
public sealed record CurrentYearTaxSnapshot(decimal TotalTaxDuePln, decimal TaxIfAllSoldPln);

/// <summary>Dostawca skróconego wyniku podatku za bieżący rok (null w wydaniu bez modułu FinTeczka Plus).</summary>
public interface ICurrentYearTaxProvider
{
    Task<CurrentYearTaxSnapshot?> GetCurrentYearAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default);
}

/// <summary>Domyślny dostawca w wydaniu Podstawowym - brak wyliczenia PIT-38.</summary>
public sealed class NullCurrentYearTaxProvider : ICurrentYearTaxProvider
{
    public Task<CurrentYearTaxSnapshot?> GetCurrentYearAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default) =>
        Task.FromResult<CurrentYearTaxSnapshot?>(null);
}

/// <summary>Dostawca źródła „Sprzedaże (wynik zrealizowany)” do tabeli przestawnej (moduł FinTeczka Plus).</summary>
public interface IPivotRealizedProvider
{
    Task<IReadOnlyList<PivotRow>> LoadAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default);
}

/// <summary>Domyślny dostawca w wydaniu Podstawowym - źródło sprzedaży niedostępne bez modułu Plus.</summary>
public sealed class NullPivotRealizedProvider : IPivotRealizedProvider
{
    public Task<IReadOnlyList<PivotRow>> LoadAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default) =>
        throw new ProRequiredException(ProFeature.PivotRealized, "Przekroje sprzedaży z wynikiem zrealizowanym są dostępne w wydaniu FinTeczka Plus.");
}

/// <summary>Dostawca raportów modułu FinTeczka Plus (roczny raport PDF i zestawienie XLSX dla księgowego).</summary>
public interface IPlusReportExporter
{
    Task<ExportedFile> ExportAnnualReportAsync(Guid viewerId, Guid ownerId, int year, CancellationToken ct = default);

    Task<ExportedFile> ExportAccountantAsync(Guid viewerId, Guid ownerId, int year, CancellationToken ct = default);
}

/// <summary>Domyślny eksporter raportów Plus w wydaniu Podstawowym.</summary>
public sealed class NullPlusReportExporter : IPlusReportExporter
{
    public Task<ExportedFile> ExportAnnualReportAsync(Guid viewerId, Guid ownerId, int year, CancellationToken ct = default) =>
        throw new ProRequiredException(ProFeature.AnnualReportPdf, "Roczny raport portfela PDF jest dostępny w wydaniu FinTeczka Plus.");

    public Task<ExportedFile> ExportAccountantAsync(Guid viewerId, Guid ownerId, int year, CancellationToken ct = default) =>
        throw new ProRequiredException(ProFeature.TaxAccountantExport, "Zestawienie dla księgowego jest dostępne w wydaniu FinTeczka Plus.");
}

/// <summary>Opcjonalna inicjalizacja danych startowych wykonywana przez moduł FinTeczka Plus (np. domyślna tabela stawek z umów podatkowych).</summary>
public interface IPlusStartupInitializer
{
    Task InitializeAsync(CancellationToken ct = default);
}

/// <summary>Słuchacz zmian kluczy szyfrowania użytkowników (np. czyszczenie pamięci podręcznej modułu Plus).</summary>
public interface IUserKeyChangeListener
{
    void OnKeysChanged(Guid userId);
}
