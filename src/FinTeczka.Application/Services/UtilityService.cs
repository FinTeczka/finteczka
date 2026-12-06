using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Utilities;

namespace FinTeczka.Application.Services;

/// <param name="BalanceMeterId">Energia oddana: licznik zużycia do bilansu fotowoltaiki.</param>
/// <param name="NetMeteringRatio">Energia oddana: współczynnik opustu (null - 0,8).</param>
/// <param name="EstateId">Nieruchomość licznika (null - bez zmiany, a przy nowym liczniku - nieprzypisany, trafi do domyślnej nieruchomości).</param>
public sealed record UtilityMeterInput(string Name, UtilityMedium Medium, string? Unit, UtilityMeterRole Role, Guid? BalanceMeterId = null, decimal? NetMeteringRatio = null,
    Guid? EstateId = null);

/// <summary>Odczyt do zapisu; <see cref="NewMeterValue"/> - wymiana licznika w tym dniu (stan nowego licznika).</summary>
public sealed record UtilityReadingInput(Guid MeterId, DateOnly Date, decimal Value, decimal? NewMeterValue = null, string? Note = null);

/// <summary>Poprawiany dzień odczytów: dzień i liczniki z okna poprawy (np. jednej nieruchomości) - tylko ich odczyty z tego dnia mogą zniknąć.</summary>
public sealed record ReplacedReadingsDay(DateOnly Day, IReadOnlyCollection<Guid> MeterIds);

/// <summary>Licznik z pliku w podglądzie importu: istniejący licznik o tej nazwie (null - nowy), nowe odczyty i już zapisane.</summary>
public sealed record UtilityImportMeterPreview(ImportedMeter Meter, Guid? ExistingMeterId, int NewReadings, int KnownReadings)
{
    public int Replacements => Meter.Readings.Count(r => r.NewMeterValue is not null);
    public DateOnly? From => Meter.Readings.Count > 0 ? Meter.Readings.Min(r => r.Date) : null;
    public DateOnly? To => Meter.Readings.Count > 0 ? Meter.Readings.Max(r => r.Date) : null;
}

public sealed record UtilityImportPreview(IReadOnlyList<UtilityImportMeterPreview> Meters, IReadOnlyList<string> Warnings);

public sealed record UtilityImportResult(int MetersCreated, int ReadingsAdded, int ReadingsSkipped);

/// <summary>
/// Zużycie mediów: liczniki, odczyty (także z wymianą licznika), zużycie w okresach (rozkładane proporcjonalnie do dni między odczytami),
/// jednorazowy import z arkusza i eksport do Excela. Liczniki należą do nieruchomości (<see cref="EstateService"/>) - przy podanej
/// nieruchomości metody działają na jej licznikach, bez niej na wszystkich. Dane prywatne - każdy widzi tylko swoje liczniki.
/// </summary>
public sealed class UtilityService(IUtilityRepository repository, IEstateRepository estates, IUtilityImportParser parser, IUtilityExporter exporter,
    IUserRepository users, IAppClock clock)
{
    public const int MaxFileBytes = 10 * 1024 * 1024;

    public async Task<IReadOnlyList<UtilityMeter>> GetMetersAsync(Guid userId, Guid? estateId = null, CancellationToken ct = default)
    {
        var meters = await repository.GetMetersAsync(userId, ct);
        return estateId is { } id ? meters.Where(m => m.EstateId == id).ToList() : meters;
    }

    public async Task<IReadOnlyList<UtilityReading>> GetReadingsAsync(Guid userId, Guid? estateId = null, CancellationToken ct = default)
    {
        var readings = await repository.GetReadingsAsync(userId, ct);
        if (estateId is null)
        {
            return readings;
        }

        var meterIds = (await GetMetersAsync(userId, estateId, ct)).Select(m => m.Id).ToHashSet();
        return readings.Where(r => meterIds.Contains(r.MeterId)).ToList();
    }

    public async Task<UtilityMeter> SaveMeterAsync(Guid userId, Guid? meterId, UtilityMeterInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var name = input.Name?.Trim() ?? "";
        if (name.Length is < 2 or > 60)
        {
            throw new DomainException("Nazwa licznika musi mieć od 2 do 60 znaków.");
        }

        if (input.EstateId is { } estateId)
        {
            await EnsureOwnEstateAsync(userId, estateId, ct);
        }

        var all = await repository.GetMetersAsync(userId, ct);
        var meter = meterId is { } id ? all.FirstOrDefault(m => m.Id == id) ?? throw new DomainException("Licznik nie istnieje.")
            : new UtilityMeter { OwnerUserId = userId, CreatedAtUtc = clock.UtcNow, SortOrder = all.Count == 0 ? 0 : all.Max(m => m.SortOrder) + 1 };
        var estate = input.EstateId ?? meter.EstateId;
        // Nazwa i para do bilansu fotowoltaiki - w obrębie nieruchomości (w dwóch domach może być „Prąd”).
        var meters = all.Where(m => m.EstateId == estate).ToList();
        if (meters.Any(m => m.Id != meterId && string.Equals(m.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new DomainException($"Licznik „{name}” już jest.");
        }

        meter.EstateId = estate;
        (meter.Name, meter.Medium, meter.Role) = (name, input.Medium, input.Role);
        meter.Unit = string.IsNullOrWhiteSpace(input.Unit) ? input.Medium.DefaultUnit() : input.Unit.Trim();
        if (input.Role == UtilityMeterRole.Export)
        {
            if (input.BalanceMeterId is { } balanceId && meters.FirstOrDefault(m => m.Id == balanceId) is not { Role: UtilityMeterRole.Consumption })
            {
                throw new DomainException("Energię oddaną rozlicza się z licznikiem zużycia (np. „Prąd dzień”).");
            }

            if (input.NetMeteringRatio is { } ratio && ratio is <= 0 or > 1)
            {
                throw new DomainException("Współczynnik opustu to liczba od 0 do 1 (np. 0,8 dla instalacji do 10 kW, 0,7 powyżej).");
            }

            (meter.BalanceMeterId, meter.NetMeteringRatio) = (input.BalanceMeterId, input.NetMeteringRatio);
        }
        else
        {
            (meter.BalanceMeterId, meter.NetMeteringRatio) = (null, null);
        }
        await repository.UpsertMeterAsync(meter, ct);
        return meter;
    }

    public async Task DeleteMeterAsync(Guid userId, Guid meterId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await repository.DeleteMeterAsync(userId, meterId, ct);
        foreach (var linked in (await repository.GetMetersAsync(userId, ct)).Where(m => m.BalanceMeterId == meterId))
        {
            linked.BalanceMeterId = null;
            await repository.UpsertMeterAsync(linked, ct);
        }
    }

    /// <summary>Bilans fotowoltaiki (system opustów) w okresach - liczniki energii oddanej powiązane z licznikami zużycia.</summary>
    public async Task<IReadOnlyList<PvBalanceRow>> GetPvBalanceAsync(Guid userId, BudgetPeriod period, Guid? estateId = null, CancellationToken ct = default) =>
        UtilityConsumption.PvBalance(await GetMetersAsync(userId, estateId, ct), await GetReadingsAsync(userId, estateId, ct), period);

    /// <summary>
    /// Odczyty z jednego dnia dla kilku liczników (np. coroczny odczyt wszystkich) - istniejący odczyt z tego dnia jest zastępowany.
    /// Stan nie może spaść względem poprzedniego odczytu ani przekroczyć następnego - chyba że to wymiana licznika.
    /// </summary>
    /// <param name="replaced">
    /// Poprawa dnia: odczyty liczników z okna poprawy z tego dnia, których ten zapis nie zastępuje (przeniesione na inną datę albo wyczyszczone),
    /// znikają - ale dopiero razem z zapisem nowych, w jednej transakcji; błąd walidacji niczego nie kasuje. Odczyty innych liczników z tego dnia
    /// (np. innej nieruchomości) zostają.
    /// </param>
    public async Task SaveReadingsAsync(Guid userId, IReadOnlyCollection<UtilityReadingInput> inputs, ReplacedReadingsDay? replaced = null,
        CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var meters = (await repository.GetMetersAsync(userId, ct)).ToDictionary(m => m.Id);
        var all = (await repository.GetReadingsAsync(userId, ct)).ToList();
        var removed = replaced is { Day: var day, MeterIds: var scope }
            ? all.Where(r => r.Date == day && scope.Contains(r.MeterId) && !inputs.Any(i => i.MeterId == r.MeterId && i.Date == day)).ToList()
            : [];
        all.RemoveAll(removed.Contains);
        var changed = new List<UtilityReading>();
        foreach (var input in inputs)
        {
            var meter = meters.GetValueOrDefault(input.MeterId) ?? throw new DomainException("Licznik nie istnieje.");
            if (input.Value < 0 || input.NewMeterValue < 0)
            {
                throw new DomainException($"{meter.Name}: stan licznika nie może być ujemny.");
            }

            var reading = all.FirstOrDefault(r => r.MeterId == meter.Id && r.Date == input.Date)
                          ?? new UtilityReading { OwnerUserId = userId, MeterId = meter.Id, Date = input.Date };
            (reading.Value, reading.NewMeterValue, reading.Note) = (input.Value, input.NewMeterValue, string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim());
            var series = all.Where(r => r.MeterId == meter.Id && r.Id != reading.Id).Append(reading).OrderBy(r => r.Date).ToList();
            var index = series.IndexOf(reading);
            if (index > 0 && reading.Value < series[index - 1].StartValue)
            {
                throw new DomainException($"{meter.Name}: stan {input.Value:N2} jest niższy niż w poprzednim odczycie ({series[index - 1].StartValue:N2} z {series[index - 1].Date:dd.MM.yyyy}). "
                                          + "Jeśli licznik wymieniono, zaznacz wymianę i podaj stan starego licznika w dniu wymiany oraz stan nowego.");
            }

            if (index < series.Count - 1 && series[index + 1].Value < reading.StartValue)
            {
                throw new DomainException($"{meter.Name}: następny odczyt ({series[index + 1].Value:N2} z {series[index + 1].Date:dd.MM.yyyy}) jest niższy niż ten stan.");
            }

            if (!all.Contains(reading))
            {
                all.Add(reading);
            }

            changed.Add(reading);
        }

        await repository.ReplaceReadingsAsync(userId, removed.Select(r => r.Id).ToList(), changed, ct);
    }

    public async Task DeleteReadingAsync(Guid userId, Guid readingId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await repository.DeleteReadingAsync(userId, readingId, ct);
    }

    /// <summary>Zużycie każdego licznika w okresach (z oznaczeniem okresów szacowanych z rzadszych odczytów).</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<PeriodKey, PeriodConsumption>>> GetConsumptionAsync(Guid userId, BudgetPeriod period,
        CancellationToken ct = default)
    {
        var readings = (await repository.GetReadingsAsync(userId, ct)).ToLookup(r => r.MeterId);
        return (await repository.GetMetersAsync(userId, ct)).ToDictionary(m => m.Id, m => UtilityConsumption.ByPeriod(UtilityConsumption.Intervals(readings[m.Id]), period));
    }

    /// <summary>Zużycie medium (liczniki zużycia razem) w okresach - do nałożenia na wydatki.</summary>
    public async Task<IReadOnlyDictionary<PeriodKey, PeriodConsumption>> GetMediumConsumptionAsync(Guid userId, UtilityMedium medium, BudgetPeriod period,
        CancellationToken ct = default) =>
        UtilityConsumption.MediumByPeriod(await repository.GetMetersAsync(userId, ct), await repository.GetReadingsAsync(userId, ct), medium, period);

    /// <param name="estateId">Nieruchomość, do której trafią liczniki z pliku (liczniki dopasowuje się po nazwie wśród jej liczników).</param>
    public async Task<UtilityImportPreview> PreviewImportAsync(Guid userId, byte[] content, string fileName, Guid? estateId = null, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (estateId is { } id)
        {
            await EnsureOwnEstateAsync(userId, id, ct);
        }

        var data = Parse(content, fileName);
        var meters = await GetMetersAsync(userId, estateId, ct);
        var readings = await repository.GetReadingsAsync(userId, ct);
        return new UtilityImportPreview(data.Meters.Select(m =>
        {
            var existing = meters.FirstOrDefault(x => string.Equals(x.Name, m.Name, StringComparison.CurrentCultureIgnoreCase));
            var known = existing is null ? 0 : m.Readings.Count(r => readings.Any(x => x.MeterId == existing.Id && x.Date == r.Date));
            return new UtilityImportMeterPreview(m, existing?.Id, m.Readings.Count - known, known);
        }).ToList(), data.Warnings);
    }

    /// <summary>Import odczytów z arkusza: liczniki dopasowane po nazwie (brakujące tworzone), odczyty z dni już zapisanych pomijane.</summary>
    /// <param name="estateId">Nieruchomość, do której trafią liczniki z pliku (liczniki dopasowuje się po nazwie wśród jej liczników).</param>
    public async Task<UtilityImportResult> ImportAsync(Guid userId, byte[] content, string fileName, Guid? estateId = null, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (estateId is { } id)
        {
            await EnsureOwnEstateAsync(userId, id, ct);
        }

        var data = Parse(content, fileName);
        var all = await repository.GetMetersAsync(userId, ct);
        var meters = (estateId is null ? all : all.Where(m => m.EstateId == estateId)).ToList();
        var nextOrder = all.Count == 0 ? 0 : all.Max(m => m.SortOrder) + 1;
        var known = (await repository.GetReadingsAsync(userId, ct)).Select(r => (r.MeterId, r.Date)).ToHashSet();
        var (created, skipped) = (0, 0);
        var added = new List<UtilityReading>();
        foreach (var imported in data.Meters)
        {
            var meter = meters.FirstOrDefault(m => string.Equals(m.Name, imported.Name, StringComparison.CurrentCultureIgnoreCase));
            if (meter is null)
            {
                meter = new UtilityMeter
                {
                    OwnerUserId = userId, EstateId = estateId, Name = imported.Name.Length > 60 ? imported.Name[..60] : imported.Name, Medium = imported.Medium,
                    Unit = imported.Unit, Role = imported.Role, CreatedAtUtc = clock.UtcNow, SortOrder = nextOrder++,
                };
                await repository.UpsertMeterAsync(meter, ct);
                meters.Add(meter);
                created++;
            }

            foreach (var r in imported.Readings)
            {
                if (!known.Add((meter.Id, r.Date)))
                {
                    skipped++;
                    continue;
                }

                added.Add(new UtilityReading { OwnerUserId = userId, MeterId = meter.Id, Date = r.Date, Value = r.Value, NewMeterValue = r.NewMeterValue });
            }
        }

        if (added.Count > 0)
        {
            await repository.UpsertReadingsAsync(added, ct);
        }

        await PairExportMetersAsync(meters, ct);
        return new UtilityImportResult(created, added.Count, skipped);
    }

    /// <summary>
    /// Liczniki energii oddanej bez pary - z licznikiem zużycia o tej samej nazwie bez słowa „oddany” (np. „Prąd oddany dzień” → „Prąd dzień”),
    /// a przy jednym liczniku zużycia prądu - z nim.
    /// </summary>
    private async Task PairExportMetersAsync(IReadOnlyList<UtilityMeter> meters, CancellationToken ct)
    {
        static string Zone(string name) => string.Join(' ', BankTransactionClassifier.Normalize(name).Split(' ')
            .Where(w => !w.StartsWith("oddan", StringComparison.Ordinal) && !w.StartsWith("eksport", StringComparison.Ordinal) && w != "do" && w != "sieci"));
        foreach (var export in meters.Where(m => m.Role == UtilityMeterRole.Export && m.BalanceMeterId is null))
        {
            var candidates = meters.Where(m => m.Role == UtilityMeterRole.Consumption && m.Medium == export.Medium).ToList();
            var match = candidates.FirstOrDefault(c => Zone(c.Name) == Zone(export.Name)) ?? (candidates.Count == 1 ? candidates[0] : null);
            if (match is not null)
            {
                export.BalanceMeterId = match.Id;
                await repository.UpsertMeterAsync(export, ct);
            }
        }
    }

    /// <summary>Skoroszyt Excela: liczniki, odczyty, zużycie roczne i miesięczne (jednej nieruchomości albo wszystkich).</summary>
    public async Task<byte[]> ExportXlsxAsync(Guid userId, Guid? estateId = null, CancellationToken ct = default) =>
        exporter.RenderXlsx(new UtilityExportData(
            (await GetMetersAsync(userId, estateId, ct)).OrderBy(m => m.SortOrder).ThenBy(m => m.Name).ToList(),
            await GetReadingsAsync(userId, estateId, ct)));

    private async Task EnsureOwnEstateAsync(Guid userId, Guid estateId, CancellationToken ct)
    {
        if (await estates.GetEstateAsync(estateId, ct) is not { } estate || estate.OwnerUserId != userId)
        {
            throw new AccessDeniedException("Nieruchomość nie istnieje albo należy do innego użytkownika.");
        }
    }

    private UtilityImportData Parse(byte[] content, string fileName)
    {
        if (content.Length == 0 || content.Length > MaxFileBytes)
        {
            throw new DomainException($"Plik musi mieć od 1 bajta do {MaxFileBytes / 1024 / 1024} MB.");
        }

        var data = parser.Parse(content, fileName);
        return data.Meters.Count == 0 ? throw new DomainException("W pliku nie znaleziono odczytów liczników (kolumna „Data” i kolumny liczników).") : data;
    }
}
