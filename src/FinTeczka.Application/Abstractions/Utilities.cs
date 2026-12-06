using FinTeczka.Domain.Utilities;

namespace FinTeczka.Application.Abstractions;

/// <summary>Liczniki i odczyty mediów - prywatne, każdy widzi tylko swoje.</summary>
public interface IUtilityRepository
{
    Task<IReadOnlyList<UtilityMeter>> GetMetersAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje licznik (klucz: Id).</summary>
    Task UpsertMeterAsync(UtilityMeter meter, CancellationToken ct = default);
    /// <summary>Usuwa licznik razem z jego odczytami.</summary>
    Task DeleteMeterAsync(Guid ownerUserId, Guid meterId, CancellationToken ct = default);
    Task<IReadOnlyList<UtilityReading>> GetReadingsAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje odczyty (klucz: Id).</summary>
    Task UpsertReadingsAsync(IReadOnlyCollection<UtilityReading> readings, CancellationToken ct = default);
    /// <summary>Usuwa podane odczyty właściciela i zapisuje nowe w jednej transakcji (poprawa dnia - wszystko albo nic).</summary>
    Task ReplaceReadingsAsync(Guid ownerUserId, IReadOnlyCollection<Guid> removedIds, IReadOnlyCollection<UtilityReading> readings, CancellationToken ct = default);
    Task DeleteReadingAsync(Guid ownerUserId, Guid readingId, CancellationToken ct = default);
}

/// <summary>Odczyt licznika z pliku (przy wymianie licznika - stan nowego licznika w tym dniu).</summary>
public sealed record ImportedReading(DateOnly Date, decimal Value, decimal? NewMeterValue = null)
{
    /// <summary>Stan, od którego liczy się zużycie do następnego odczytu.</summary>
    public decimal StartValue() => NewMeterValue ?? Value;
}

/// <summary>Licznik z pliku: nazwa z nagłówka kolumny, medium, jednostka i rola odgadnięte z nazwy.</summary>
public sealed record ImportedMeter(string Name, UtilityMedium Medium, string Unit, UtilityMeterRole Role, IReadOnlyList<ImportedReading> Readings);

public sealed record UtilityImportData(IReadOnlyList<ImportedMeter> Meters, IReadOnlyList<string> Warnings);

/// <summary>Odczyt arkusza z odczytami liczników (np. „Media zużycie.xlsx”).</summary>
public interface IUtilityImportParser
{
    UtilityImportData Parse(byte[] content, string fileName);
}

/// <summary>Zużycie licznika w okresie - do eksportu.</summary>
public sealed record UtilityExportData(IReadOnlyList<UtilityMeter> Meters, IReadOnlyList<UtilityReading> Readings);

/// <summary>Skoroszyt z licznikami, odczytami i zużyciem (roczne i miesięczne).</summary>
public interface IUtilityExporter
{
    byte[] RenderXlsx(UtilityExportData data);
}
