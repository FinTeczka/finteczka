using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

public sealed record EstateInput(
    string Name,
    EstateKind Kind,
    string? Address = null,
    string? LandRegistryNumber = null,
    string? PlotNumber = null,
    decimal? Area = null,
    int? YearBuilt = null,
    DateOnly? PurchaseDate = null,
    decimal? PurchasePrice = null,
    decimal? EstimatedValue = null,
    bool IsRented = false,
    string? Notes = null,
    decimal? PlotArea = null);

/// <param name="IntervalMonths">Następny przegląd po tylu miesiącach (0 - bez następnego).</param>
public sealed record InspectionInput(Guid EstateId, InspectionKind Kind, DateOnly Date, int IntervalMonths, string? Title = null, string? Performer = null,
    decimal? Cost = null, string? Note = null);

public sealed record InsuranceInput(Guid EstateId, string Insurer, DateOnly StartDate, DateOnly EndDate, string? PolicyNumber = null, string? Scope = null,
    decimal? Premium = null, decimal? SumInsured = null, string? Note = null);

public sealed record EstateEntryInput(Guid EstateId, DateOnly Date, EstateEntryKind Kind, decimal Amount, string? Note = null);

/// <summary>Kafelek nieruchomości: liczniki, terminy wymagające uwagi, ochrona ubezpieczeniowa i najem z ostatnich 12 miesięcy.</summary>
public sealed record EstateSummary(Estate Estate, int Meters, IReadOnlyList<EstateDeadline> Deadlines, InsuranceCoverage? Coverage, RentalYear? Rental,
    decimal? RentalYield);

/// <summary>Szczegóły nieruchomości ze wszystkimi przeglądami, polisami i wpisami najmu (najnowsze pierwsze).</summary>
public sealed record EstateView(
    Estate Estate,
    int Meters,
    IReadOnlyList<EstateInspection> Inspections,
    IReadOnlyList<InspectionStatus> InspectionStatuses,
    IReadOnlyList<EstateInsurance> Insurances,
    InsuranceCoverage? Coverage,
    IReadOnlyList<EstateEntry> Entries,
    IReadOnlyList<RentalYear> RentalYears,
    RentalYear TrailingRental,
    decimal? RentalYield,
    RentalTaxView RentalTax);

/// <summary>Ryczałt od najmu właściciela w roku (Opis.txt pkt 54): okresy wpłat ze wszystkich nieruchomości i przychód wobec limitu stawki 8,5%.</summary>
/// <param name="Limit">Przychód w roku, do którego obowiązuje stawka 8,5% (przed 2018 r. bez limitu).</param>
/// <param name="Years">Lata z przychodem z najmu, od najnowszego - do wyboru roku.</param>
public sealed record RentalTaxView(RentalTaxSettings Settings, int Year, IReadOnlyList<RentalTaxPeriod> Periods, decimal Limit, IReadOnlyList<int> Years)
{
    public decimal Income => Periods.Sum(p => p.Income);
    public decimal Tax => Periods.Sum(p => p.Tax);
    public bool HasLimit => Limit < decimal.MaxValue;
    /// <summary>Termin zeznania PIT-28 za rok (od 2023 r. za rok 2022 i późniejsze: 30 kwietnia), z dnia wolnego - na dzień roboczy.</summary>
    public DateOnly ReturnDeadline => Domain.Calendar.HolidayCalendars.TaxDeadline(new DateOnly(Year + 1, 4, 30));
}

/// <summary>
/// Nieruchomości (Opis.txt pkt 48): dane podstawowe, liczniki mediów (<see cref="UtilityService"/>), przeglądy z terminami następnych,
/// ubezpieczenia i najem (przychody, koszty, podatek - netto trafia do Wskaźników → Dochód pasywny). Dane prywatne - każdy widzi tylko swoje.
/// </summary>
public sealed class EstateService(IEstateRepository repository, IUtilityRepository utilities, IUserRepository users, SettingsService settings, AppEvents events, IAppClock clock)
{
    /// <summary>Największa powierzchnia działki w m² (10 tys. ha) - chroni przed literówką.</summary>
    private const decimal MaxPlotArea = 100_000_000m;

    /// <summary>Nieruchomości użytkownika; liczniki sprzed nieruchomości trafiają najpierw do domyślnej (dawne menu Media).</summary>
    public async Task<IReadOnlyList<Estate>> GetEstatesAsync(Guid userId, CancellationToken ct = default)
    {
        await repository.AdoptOrphanMetersAsync(userId, clock.UtcNow, ct);
        var estates = await repository.GetEstatesAsync(userId, ct);
        if (estates.Count == 0 && await users.GetByIdAsync(userId, ct) is { IsDemo: true })
        {
            // Konto demonstracyjne powstało przed nieruchomościami (i jest tylko do podglądu) - przykładowe dane przy pierwszym wejściu.
            await SeedDemoAsync(userId, ct);
            estates = await repository.GetEstatesAsync(userId, ct);
        }

        return estates;
    }

    /// <summary>Jednorazowe uzupełnienie przykładowych nieruchomości podczas zakładania konta demonstracyjnego.</summary>
    public async Task<IReadOnlyList<Estate>> EnsureDemoEstatesAsync(Guid userId, CancellationToken ct = default)
    {
        var estates = await repository.GetEstatesAsync(userId, ct);
        if (estates.Count == 0)
        {
            await SeedDemoAsync(userId, ct);
            estates = await repository.GetEstatesAsync(userId, ct);
        }

        return estates;
    }

    private async Task SeedDemoAsync(Guid userId, CancellationToken ct)
    {
        var demo = DemoEstates.Create(userId, clock.Today, clock.UtcNow);
        foreach (var estate in demo.Estates)
        {
            await repository.UpsertEstateAsync(estate, ct);
        }

        foreach (var meter in demo.Meters)
        {
            await utilities.UpsertMeterAsync(meter, ct);
        }

        await utilities.UpsertReadingsAsync(demo.Readings, ct);
        foreach (var inspection in demo.Inspections)
        {
            await repository.UpsertInspectionAsync(inspection, ct);
        }

        foreach (var insurance in demo.Insurances)
        {
            await repository.UpsertInsuranceAsync(insurance, ct);
        }

        foreach (var entry in demo.Entries)
        {
            await repository.UpsertEntryAsync(entry, ct);
        }
    }

    public async Task<IReadOnlyList<EstateSummary>> GetSummariesAsync(Guid userId, CancellationToken ct = default)
    {
        var estates = await GetEstatesAsync(userId, ct);
        var meters = await utilities.GetMetersAsync(userId, ct);
        var inspections = (await repository.GetInspectionsAsync(userId, ct)).ToLookup(i => i.EstateId);
        var insurances = (await repository.GetInsurancesAsync(userId, ct)).ToLookup(i => i.EstateId);
        var allEntries = await repository.GetEntriesAsync(userId, ct);
        var taxSettings = await settings.GetRentalTaxSettingsAsync(userId, ct);
        // Podatek w podsumowaniach: wyliczony ryczałt zamiast ręcznych wpisów (tryb automatyczny).
        var entries = RentalTax.EffectiveEntries(allEntries, taxSettings).ToLookup(e => e.EstateId);
        var today = clock.Today;
        var taxDeadlines = RentalTax.Deadlines(estates, allEntries, taxSettings, today).ToLookup(d => d.EstateId);
        return estates.Select(e =>
        {
            var rental = e.IsRented || entries[e.Id].Any() ? EstateCalculator.TrailingYear(entries[e.Id], today) : null;
            var deadlines = EstateCalculator.Deadlines(e, inspections[e.Id].ToList(), insurances[e.Id].ToList(), today).Concat(taxDeadlines[e.Id]).OrderBy(d => d.Date).ToList();
            return new EstateSummary(e, meters.Count(m => m.EstateId == e.Id), deadlines,
                EstateCalculator.Coverage(insurances[e.Id], today), rental, rental is null ? null : EstateCalculator.Yield(rental, e));
        }).ToList();
    }

    /// <summary>
    /// Wszystkie terminy nieruchomości z datą - także odległe: następne przeglądy, koniec ubezpieczenia i wpłaty ryczałtu od najmu (z okresów
    /// trwających i wpisanych naprzód). Do powiadomień wysyłanych z wyprzedzeniem (Opis.txt pkt 55).
    /// </summary>
    public async Task<IReadOnlyList<EstateDeadline>> GetScheduleAsync(Guid userId, CancellationToken ct = default)
    {
        var estates = await GetEstatesAsync(userId, ct);
        var inspections = (await repository.GetInspectionsAsync(userId, ct)).ToLookup(i => i.EstateId);
        var insurances = (await repository.GetInsurancesAsync(userId, ct)).ToLookup(i => i.EstateId);
        var today = clock.Today;
        return estates.SelectMany(e => EstateCalculator.Schedule(e, inspections[e.Id].ToList(), insurances[e.Id].ToList(), today))
            .Concat(RentalTax.Schedule(estates, await repository.GetEntriesAsync(userId, ct), await settings.GetRentalTaxSettingsAsync(userId, ct), today))
            .OrderBy(d => d.Date).ToList();
    }

    /// <summary>Terminy wymagające uwagi we wszystkich nieruchomościach (przeglądy, ubezpieczenia, wpłata ryczałtu od najmu) - najbliższe pierwsze.</summary>
    public async Task<IReadOnlyList<EstateDeadline>> GetDeadlinesAsync(Guid userId, CancellationToken ct = default) =>
        EstateCalculator.ByUrgency((await GetSummariesAsync(userId, ct)).SelectMany(s => s.Deadlines));

    public async Task<EstateView> GetDetailsAsync(Guid userId, Guid estateId, CancellationToken ct = default)
    {
        var estate = await OwnEstateAsync(userId, estateId, ct);
        var inspections = (await repository.GetInspectionsAsync(userId, ct)).Where(i => i.EstateId == estateId).OrderByDescending(i => i.Date).ToList();
        var insurances = (await repository.GetInsurancesAsync(userId, ct)).Where(i => i.EstateId == estateId).OrderByDescending(i => i.EndDate).ToList();
        var allEntries = await repository.GetEntriesAsync(userId, ct);
        var entries = allEntries.Where(e => e.EstateId == estateId).OrderByDescending(e => e.Date).ToList();
        var taxSettings = await settings.GetRentalTaxSettingsAsync(userId, ct);
        // Podsumowania z wyliczonym ryczałtem (limit stawki 8,5% liczy się z przychodów wszystkich nieruchomości); lista wpisów - jak zapisano.
        var effective = RentalTax.EffectiveEntries(allEntries, taxSettings).Where(e => e.EstateId == estateId).ToList();
        var today = clock.Today;
        var trailing = EstateCalculator.TrailingYear(effective, today);
        return new EstateView(estate, (await utilities.GetMetersAsync(userId, ct)).Count(m => m.EstateId == estateId), inspections,
            EstateCalculator.Inspections(inspections, today), insurances, EstateCalculator.Coverage(insurances, today), entries,
            EstateCalculator.RentalYears(effective), trailing, EstateCalculator.Yield(trailing, estate), RentalTaxOf(taxSettings, allEntries, null));
    }

    /// <summary>Ryczałt od najmu w roku (domyślnie bieżący, a bez przychodu w nim - ostatni rok z przychodem).</summary>
    public async Task<RentalTaxView> GetRentalTaxAsync(Guid userId, int? year = null, CancellationToken ct = default) =>
        RentalTaxOf(await settings.GetRentalTaxSettingsAsync(userId, ct), await repository.GetEntriesAsync(userId, ct), year);

    private RentalTaxView RentalTaxOf(RentalTaxSettings taxSettings, IReadOnlyList<EstateEntry> entries, int? year)
    {
        var years = entries.Where(e => e.Kind == EstateEntryKind.Income).Select(e => e.Date.Year).Distinct().OrderByDescending(y => y).ToList();
        var shown = year ?? (years.Count == 0 || years.Contains(clock.Today.Year) ? clock.Today.Year : years[0]);
        return new RentalTaxView(taxSettings, shown, RentalTax.Periods(entries, shown, taxSettings), RentalTax.LimitFor(shown, taxSettings.SpousesJointLimit), years);
    }

    /// <summary>Tryb ryczałtu, limit dla małżonków, wpłaty kwartalne i przypomnienia - okresy oznaczone jako zapłacone zostają.</summary>
    public async Task SaveRentalTaxSettingsAsync(Guid userId, bool automatic, bool spousesJointLimit, bool quarterly, bool remind, CancellationToken ct = default)
    {
        var current = await settings.GetRentalTaxSettingsAsync(userId, ct);
        await settings.SetRentalTaxSettingsAsync(userId,
            current with { Automatic = automatic, SpousesJointLimit = spousesJointLimit, Quarterly = quarterly, Remind = remind }, ct);
    }

    /// <summary>
    /// Udział w przychodzie nieruchomości (1-100%) - ryczałt liczy się od tej części: użytkownika (z jego własnym limitem 100 000 zł)
    /// albo, przy oświadczeniu małżonków (<paramref name="spouses"/>), łączny udział małżonków (<see cref="RentalTaxSettings.SpousesIncomeShares"/>).
    /// </summary>
    public async Task SetRentalIncomeShareAsync(Guid userId, Guid estateId, decimal sharePercent, bool spouses = false, CancellationToken ct = default)
    {
        if (sharePercent is <= 0 or > 100)
        {
            throw new DomainException("Udział w przychodzie musi być większy od 0% i nie większy niż 100%.");
        }

        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await OwnEstateAsync(userId, estateId, ct);
        var current = await settings.GetRentalTaxSettingsAsync(userId, ct);
        var shares = (spouses ? current.SpousesIncomeShares : current.IncomeShares).Where(s => s.Key != estateId).ToDictionary();
        if (sharePercent < 100)
        {
            shares[estateId] = Math.Round(sharePercent, 2);
        }

        await settings.SetRentalTaxSettingsAsync(userId, spouses ? current with { SpousesIncomeShares = shares } : current with { IncomeShares = shares }, ct);
    }

    /// <summary>Oznacza okres ryczałtu (<see cref="RentalTaxPeriod.Key"/>) jako zapłacony albo zdejmuje oznaczenie.</summary>
    public async Task SetRentalTaxPaidAsync(Guid userId, string periodKey, bool paid, CancellationToken ct = default)
    {
        var current = await settings.GetRentalTaxSettingsAsync(userId, ct);
        var keys = current.Paid.Where(k => k != periodKey).ToList();
        if (paid)
        {
            keys.Add(periodKey);
        }

        await settings.SetRentalTaxSettingsAsync(userId, current with { Paid = keys }, ct);
    }

    public async Task<Estate> SaveEstateAsync(Guid userId, Guid? estateId, EstateInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var name = Text(input.Name, "Nazwa nieruchomości", 80) ?? throw new DomainException("Podaj nazwę nieruchomości (np. „Dom”, „Mieszkanie na Mokotowie”).");
        if (name.Length < 2)
        {
            throw new DomainException("Nazwa nieruchomości musi mieć co najmniej 2 znaki.");
        }

        var today = clock.Today;
        if (input.Area is < 0 or > 1_000_000 || input.PlotArea is < 0 or > MaxPlotArea || input.PurchasePrice < 0 || input.EstimatedValue < 0)
        {
            throw new DomainException("Powierzchnie i kwoty nie mogą być ujemne (powierzchnia użytkowa do 1 mln m², działki do 10 tys. ha).");
        }

        if (input.YearBuilt is { } year && (year < 1500 || year > today.Year + 5))
        {
            throw new DomainException($"Rok budowy musi być między 1500 a {today.Year + 5}.");
        }

        if (input.PurchaseDate > today)
        {
            throw new DomainException("Data zakupu nie może być z przyszłości.");
        }

        var estates = await repository.GetEstatesAsync(userId, ct);
        if (estates.Any(e => e.Id != estateId && string.Equals(e.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new DomainException($"Nieruchomość „{name}” już jest.");
        }

        var estate = estateId is { } id ? estates.FirstOrDefault(e => e.Id == id) ?? throw new DomainException("Nieruchomość nie istnieje.")
            : new Estate { OwnerUserId = userId, CreatedAtUtc = clock.UtcNow, SortOrder = estates.Count == 0 ? 0 : estates.Max(e => e.SortOrder) + 1 };
        estate.Name = name;
        estate.Kind = input.Kind;
        estate.Address = Text(input.Address, "Adres", 300);
        estate.LandRegistryNumber = Text(input.LandRegistryNumber, "Numer księgi wieczystej", 40);
        estate.PlotNumber = Text(input.PlotNumber, "Numer działki", 100);
        estate.Area = input.Area;
        estate.PlotArea = input.PlotArea;
        estate.YearBuilt = input.YearBuilt;
        estate.PurchaseDate = input.PurchaseDate;
        estate.PurchasePrice = input.PurchasePrice;
        estate.EstimatedValue = input.EstimatedValue;
        estate.IsRented = input.IsRented;
        estate.Notes = Text(input.Notes, "Notatki", 2000);
        await repository.UpsertEstateAsync(estate, ct);
        events.RaiseNetWorthChanged(userId);
        return estate;
    }

    /// <summary>Usuwa nieruchomość z licznikami i odczytami, przeglądami, polisami, wpisami najmu oraz opisem instalacji PV i magazynu energii.</summary>
    public async Task DeleteEstateAsync(Guid userId, Guid estateId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await OwnEstateAsync(userId, estateId, ct);
        await repository.DeleteEstateAsync(userId, estateId, ct);
        events.RaiseNetWorthChanged(userId);
        foreach (var key in new[] { SettingKeys.PvInstallationOf(estateId), SettingKeys.PvStorageOf(estateId) })
        {
            if (await settings.GetUserSettingAsync(userId, key, ct) is { Length: > 0 })
            {
                await settings.SetUserSettingAsync(userId, key, string.Empty, ct);
            }
        }
    }

    public async Task<EstateInspection> SaveInspectionAsync(Guid userId, Guid? inspectionId, InspectionInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await OwnEstateAsync(userId, input.EstateId, ct);
        var title = Text(input.Title, "Nazwa przeglądu", 80);
        if (input.Kind == InspectionKind.Other && title is not { Length: >= 2 })
        {
            throw new DomainException("Podaj nazwę przeglądu (co najmniej 2 znaki).");
        }

        if (input.IntervalMonths is < 0 or > 240)
        {
            throw new DomainException("Następny przegląd: od 0 (bez następnego) do 240 miesięcy.");
        }

        if (input.Date > clock.Today)
        {
            throw new DomainException("Data przeglądu nie może być z przyszłości - wpisz przegląd po jego wykonaniu.");
        }

        if (input.Cost < 0)
        {
            throw new DomainException("Koszt przeglądu nie może być ujemny.");
        }

        var inspection = inspectionId is { } id
            ? (await repository.GetInspectionsAsync(userId, ct)).FirstOrDefault(i => i.Id == id) ?? throw new DomainException("Przegląd nie istnieje.")
            : new EstateInspection { OwnerUserId = userId };
        inspection.EstateId = input.EstateId;
        inspection.Kind = input.Kind;
        inspection.Title = title;
        inspection.Date = input.Date;
        inspection.IntervalMonths = input.IntervalMonths;
        inspection.Performer = Text(input.Performer, "Wykonawca", 120);
        inspection.Cost = input.Cost;
        inspection.Note = Text(input.Note, "Notatka", 500);
        await repository.UpsertInspectionAsync(inspection, ct);
        return inspection;
    }

    public async Task DeleteInspectionAsync(Guid userId, Guid inspectionId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await repository.DeleteInspectionAsync(userId, inspectionId, ct);
    }

    public async Task<EstateInsurance> SaveInsuranceAsync(Guid userId, Guid? insuranceId, InsuranceInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await OwnEstateAsync(userId, input.EstateId, ct);
        var insurer = Text(input.Insurer, "Ubezpieczyciel", 120) ?? throw new DomainException("Podaj ubezpieczyciela.");
        if (input.EndDate < input.StartDate)
        {
            throw new DomainException("Koniec ochrony nie może być wcześniej niż jej początek.");
        }

        if (input.Premium < 0 || input.SumInsured < 0)
        {
            throw new DomainException("Składka i suma ubezpieczenia nie mogą być ujemne.");
        }

        var insurance = insuranceId is { } id
            ? (await repository.GetInsurancesAsync(userId, ct)).FirstOrDefault(i => i.Id == id) ?? throw new DomainException("Polisa nie istnieje.")
            : new EstateInsurance { OwnerUserId = userId };
        insurance.EstateId = input.EstateId;
        insurance.Insurer = insurer;
        insurance.PolicyNumber = Text(input.PolicyNumber, "Numer polisy", 60);
        insurance.Scope = Text(input.Scope, "Zakres", 300);
        insurance.StartDate = input.StartDate;
        insurance.EndDate = input.EndDate;
        insurance.Premium = input.Premium;
        insurance.SumInsured = input.SumInsured;
        insurance.Note = Text(input.Note, "Notatka", 500);
        await repository.UpsertInsuranceAsync(insurance, ct);
        return insurance;
    }

    public async Task DeleteInsuranceAsync(Guid userId, Guid insuranceId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await repository.DeleteInsuranceAsync(userId, insuranceId, ct);
    }

    public async Task<EstateEntry> SaveEntryAsync(Guid userId, Guid? entryId, EstateEntryInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await OwnEstateAsync(userId, input.EstateId, ct);
        if (input.Amount <= 0)
        {
            throw new DomainException("Kwota musi być większa od zera - przychód, koszt albo podatek wybiera się rodzajem wpisu.");
        }

        if (input.Date > clock.Today.AddYears(1))
        {
            throw new DomainException("Data wpisu może być najwyżej rok naprzód.");
        }

        var entry = entryId is { } id
            ? (await repository.GetEntriesAsync(userId, ct)).FirstOrDefault(e => e.Id == id) ?? throw new DomainException("Wpis nie istnieje.")
            : new EstateEntry { OwnerUserId = userId };
        entry.EstateId = input.EstateId;
        entry.Date = input.Date;
        entry.Kind = input.Kind;
        entry.Amount = MoneyMath.Round2(input.Amount);
        entry.Note = Text(input.Note, "Opis", 300);
        await repository.UpsertEntryAsync(entry, ct);
        return entry;
    }

    public async Task DeleteEntryAsync(Guid userId, Guid entryId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await repository.DeleteEntryAsync(userId, entryId, ct);
    }

    private async Task<Estate> OwnEstateAsync(Guid userId, Guid estateId, CancellationToken ct) =>
        await repository.GetEstateAsync(estateId, ct) is { } estate && estate.OwnerUserId == userId
            ? estate
            : throw new AccessDeniedException("Nieruchomość nie istnieje albo należy do innego użytkownika.");

    /// <summary>Tekst bez odstępów na brzegach (pusty - null), najwyżej <paramref name="max"/> znaków.</summary>
    private static string? Text(string? value, string field, int max)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        return text.Length <= max ? text : throw new DomainException($"{field}: najwyżej {max} znaków.");
    }
}
