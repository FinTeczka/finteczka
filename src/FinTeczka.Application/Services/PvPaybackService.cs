using System.Globalization;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Utilities;

namespace FinTeczka.Application.Services;

/// <summary>
/// Rok w tabeli cen: cena prądu wbudowana (TAURON G12W) i wpisana przez użytkownika oraz cena rynkowa 1 kWh oddanej wbudowana
/// (<see cref="ExportPrices"/>) i wpisana - liczą się wpisane.
/// </summary>
public sealed record PvPriceRow(int Year, ElectricityPrice? Default, ElectricityPrice? Own, decimal? DefaultExport = null, decimal? OwnExport = null)
{
    public ElectricityPrice? Effective => Own ?? Default;
    public decimal? EffectiveExport => OwnExport ?? DefaultExport;
}

/// <summary>
/// Zwrot z fotowoltaiki do zakładki Media nieruchomości: instalacja (null - jeszcze nie podana), wynik w jej systemie rozliczeń, tabela cen,
/// założony wzrost cen, magazyn energii (null - nie podany) i porównanie systemów rozliczeń z magazynem.
/// </summary>
public sealed record PvPaybackView(PvInstallation? Installation, PvPaybackResult? Result, IReadOnlyList<PvPriceRow> Prices, decimal PriceGrowthPercent,
    bool PriceGrowthIsDefault, string? BondSeries, PvStorage? Storage = null, PvComparison? Comparison = null, string? StorageSource = null);

/// <summary>
/// Zwrot z fotowoltaiki (<see cref="PvPaybackCalculator"/>): liczniki i odczyty z Mediów, ceny wbudowane (<see cref="ElectricityTariffs"/>) z cenami
/// wpisanymi przez użytkownika, a przy zakupie za gotówkę - porównanie z obligacjami EDO z miesiąca uruchomienia (inflacja z CPI GUS,
/// dalej założona; po 10 latach wykup i zakup kolejnych EDO o tych samych parametrach). Ustawienia - w ustawieniach użytkownika: instalacja
/// i magazyn osobno dla każdej nieruchomości (<see cref="SettingKeys.PvInstallationOf"/>), ceny i wzrost cen wspólne.
/// </summary>
public sealed class PvPaybackService(IUtilityRepository utilities, SettingsService settings, BondService bonds, IUserRepository users, IAppClock clock)
{
    private static readonly JsonSerializerOptions Json = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString };

    /// <summary>
    /// System rozliczeń instalacji nieruchomości z ustawień zwrotu PV (wybrany albo wynikający z dnia uruchomienia); null - instalacja nie jest
    /// jeszcze opisana. Dla widoków poza zakładką „Zwrot PV” (bilans fotowoltaiki w zużyciu), które zależą od tego, czy energia oddana jest
    /// odbierana (opusty), czy sprzedawana (net-billing).
    /// </summary>
    /// <param name="estateId">Nieruchomość z instalacją; null - instalacja opisana bez nieruchomości.</param>
    public async Task<PvSettlement?> GetSettlementAsync(Guid userId, Guid? estateId = null, CancellationToken ct = default) =>
        (await LoadOwnAsync<PvInstallation>(userId, estateId, InstallationKey, ct))?.EffectiveSettlement;

    /// <param name="estateId">Nieruchomość z instalacją (jej instalacja, magazyn i liczniki); null - wszystkie liczniki użytkownika.</param>
    public async Task<PvPaybackView> GetAsync(Guid userId, Guid? estateId = null, CancellationToken ct = default)
    {
        var installation = await LoadOwnAsync<PvInstallation>(userId, estateId, InstallationKey, ct);
        var own = await LoadAsync<Dictionary<int, ElectricityPrice>>(userId, SettingKeys.PvPrices, ct) ?? [];
        var ownExport = await LoadAsync<Dictionary<int, decimal>>(userId, SettingKeys.PvExportValues, ct) ?? [];
        var storage = await LoadOwnAsync<PvStorage>(userId, estateId, StorageKey, ct);
        if (storage is { StartDate: { } storageStart } && installation is not null && storageStart < installation.StartDate)
        {
            storage = storage with { StartDate = installation.StartDate }; // magazyn nie działa dłużej niż instalacja
        }

        var growthSetting = decimal.TryParse(await settings.GetUserSettingAsync(userId, SettingKeys.PvPriceGrowth, ct), NumberStyles.Number,
            CultureInfo.InvariantCulture, out var g) ? g : (decimal?)null;
        var growth = growthSetting ?? Math.Round(await bonds.GetDefaultAssumedInflationAsync(ct), 1);

        var today = clock.Today;
        var firstYear = Math.Min(installation?.StartDate.Year ?? int.MaxValue, ElectricityTariffs.TauronG12W.Keys.DefaultIfEmpty(today.Year).Min());
        var lastYear = Math.Max(today.Year, ElectricityTariffs.TauronG12W.Keys.DefaultIfEmpty(today.Year).Max());
        var rows = Enumerable.Range(firstYear, lastYear - firstYear + 1)
            .Select(y => new PvPriceRow(y, ElectricityTariffs.TauronG12W.GetValueOrDefault(y), own.GetValueOrDefault(y),
                ExportPrices.Default.TryGetValue(y, out var value) ? value : null, ownExport.TryGetValue(y, out var ownValue) ? ownValue : null))
            .ToList();
        if (installation is null)
        {
            return new PvPaybackView(null, null, rows, growth, growthSetting is null, null, storage);
        }

        var table = new PvPriceTable(rows.Where(r => r.Effective is not null).ToDictionary(r => r.Year, r => r.Effective!),
            rows.Where(r => r.EffectiveExport is not null).ToDictionary(r => r.Year, r => r.EffectiveExport!.Value), growth / 100m);
        var (bondValue, series, warning) = await BondAlternativeAsync(installation, growth, ct);
        var meters = (await utilities.GetMetersAsync(userId, ct)).Where(m => estateId is null || m.EstateId == estateId).ToList();
        var meterIds = meters.Select(m => m.Id).ToHashSet();
        var readings = (await utilities.GetReadingsAsync(userId, ct)).Where(r => meterIds.Contains(r.MeterId)).ToList();

        // Działający magazyn: lata z odczytów od jego uruchomienia cofnięte o jego przesunięcie - zwrot PV i porównania liczą się bez magazynu.
        var ownedShifts = new Dictionary<DateOnly, StorageShift>();
        var owned = storage is { StartDate: not null, CapacityKwh: > 0 } ? storage : null;
        var discharge = OwnedStorageMeter(meters, readings);
        var horizonYear = Math.Max(installation.StartDate.Year + PvPaybackCalculator.HorizonYears,
            Math.Max(today.Year, owned?.StartDate?.Year ?? today.Year) + PvStorageModel.HorizonYears);
        var flows = PvPaybackCalculator.Flows(installation, meters, readings, m => TariffZones.Guess(m.Name), horizonYear,
            owned is null ? null : period => WithoutOwnedStorage(period, owned, discharge, table, ownedShifts));
        var result = PvPaybackCalculator.Calculate(installation, flows, table, bondValue, table.Prices.Count == 0);
        if (warning is not null)
        {
            result = result with { Warnings = [.. result.Warnings, warning] };
        }

        var comparison = table.Prices.Count == 0 ? null : PvStorageCalculator.Compare(installation, flows, storage, ownedShifts, table, today);
        var storageSource = owned is null ? null
            : discharge is not null ? $"rozładowanie z licznika „{discharge.Value.Meter.Name}”"
            : "szacunek modelem (bez licznika rozładowania)";
        return new PvPaybackView(installation, result, rows, growth, growthSetting is null, series, storage, comparison, storageSource);
    }

    /// <summary>Licznik rozładowania magazynu (stan narastająco z falownika) z przedziałami między odczytami - pierwszy prądu.</summary>
    private static (UtilityMeter Meter, IReadOnlyList<ConsumptionInterval> Intervals)? OwnedStorageMeter(IReadOnlyList<UtilityMeter> meters,
        IReadOnlyList<UtilityReading> readings) =>
        meters.FirstOrDefault(m => m.Medium == UtilityMedium.Electricity && m.Role == UtilityMeterRole.StorageDischarge) is { } meter
            ? (meter, UtilityConsumption.Intervals(readings.Where(r => r.MeterId == meter.Id)))
            : null;

    /// <summary>
    /// Okres z odczytów po uruchomieniu działającego magazynu bez jego wpływu: przesunięcie z licznika rozładowania (gdy odczyty obejmują
    /// 90% dni magazynu w okresie; ładowanie = rozładowanie / sprawność, całe z paneli), inaczej szacunek modelem. Autokonsumpcja z licznika
    /// produkcji obejmuje energię ładującą magazyn - przed cofnięciem pomniejszona o straty magazynu.
    /// </summary>
    private static PvFlowPeriod WithoutOwnedStorage(PvFlowPeriod observed, PvStorage storage, (UtilityMeter Meter, IReadOnlyList<ConsumptionInterval> Intervals)? discharge,
        PvPriceTable prices, Dictionary<DateOnly, StorageShift> shifts)
    {
        var start = storage.StartDate!.Value;
        if (observed.To < start)
        {
            return observed;
        }

        var from = observed.From > start ? observed.From : start;
        var activeDays = observed.To.DayNumber - from.DayNumber + 1;
        var end = start.AddYears(PvStorageModel.HorizonYears).AddDays(-1);
        StorageShift shift;
        if (discharge is { } meter && UtilityConsumption.Between(meter.Intervals, from, observed.To) is var (amount, covered) && covered >= activeDays * 0.9m)
        {
            shift = new StorageShift(Math.Round(amount / storage.Efficiency, 3), Math.Round(amount, 3), 0, 0);
        }
        else
        {
            // Ładowania z sieci w odczytach nie da się odróżnić - szacunek tylko energii z paneli.
            shift = PvStorageModel.EstimateFromObserved(observed, storage with { GridCharging = false }, start, end, start, prices.Price(observed.Year));
        }

        shifts[observed.From] = shift;
        var corrected = observed.Source == PvSelfSource.Production && observed.SelfConsumed > 0
            ? observed with
            {
                Zones = observed.Zones.Select(z => z with
                {
                    SelfConsumed = Math.Max(0, z.SelfConsumed - (shift.ChargedFromPv - shift.DeliveredFromPv) * z.SelfConsumed / observed.SelfConsumed),
                }).ToList(),
            }
            : observed;
        return PvStorageModel.Without(corrected, shift);
    }

    /// <param name="ownPrices">Ceny wpisane przez użytkownika (lata bez wpisu - ceny wbudowane).</param>
    /// <param name="priceGrowthPercent">Założony roczny wzrost cen prądu i inflacja dla obligacji; null - z ostatniego odczytu CPI.</param>
    /// <param name="ownExportValues">Ceny rynkowe 1 kWh oddanej wpisane przez użytkownika (null - bez zmian).</param>
    /// <param name="estateId">Nieruchomość z instalacją; null - instalacja bez nieruchomości. Ceny są wspólne dla wszystkich instalacji.</param>
    public async Task SaveAsync(Guid userId, PvInstallation installation, IReadOnlyDictionary<int, ElectricityPrice> ownPrices, decimal? priceGrowthPercent,
        IReadOnlyDictionary<int, decimal>? ownExportValues = null, Guid? estateId = null, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (installation.StartDate.Year < 2000 || installation.StartDate > clock.Today)
        {
            throw new DomainException("Podaj dzień uruchomienia instalacji - nie później niż dziś.");
        }

        if (installation.CostPln <= 0 || installation.SubsidyPln < 0 || installation.TaxReliefPln < 0)
        {
            throw new DomainException("Podaj koszt instalacji większy od zera; dotacja i ulga nie mogą być ujemne.");
        }

        if (ownPrices.Values.Any(p => p.Peak is < 0 or > 20 || p.OffPeak is < 0 or > 20))
        {
            throw new DomainException("Cena prądu musi mieścić się w zakresie 0-20 zł za kWh.");
        }

        if (priceGrowthPercent is < -20 or > 50)
        {
            throw new DomainException("Założony wzrost cen musi mieścić się w zakresie od -20% do 50% rocznie.");
        }

        if (ownExportValues?.Values.Any(v => v is < 0 or > 5) == true)
        {
            throw new DomainException("Cena 1 kWh oddanej musi mieścić się w zakresie 0-5 zł.");
        }

        if (installation.Settlement is { } settlement && !Enum.IsDefined(settlement))
        {
            throw new DomainException("Nieznany system rozliczeń.");
        }

        await AdoptLegacyAsync(userId, estateId, ct);
        await settings.SetUserSettingAsync(userId, InstallationKey(estateId), JsonSerializer.Serialize(installation), ct);
        await settings.SetUserSettingAsync(userId, SettingKeys.PvPrices, JsonSerializer.Serialize(ownPrices.OrderBy(p => p.Key).ToDictionary()), ct);
        await settings.SetUserSettingAsync(userId, SettingKeys.PvPriceGrowth,
            priceGrowthPercent?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, ct);
        if (ownExportValues is not null)
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.PvExportValues, JsonSerializer.Serialize(ownExportValues.OrderBy(p => p.Key).ToDictionary()), ct);
        }
    }

    /// <summary>Zapis magazynu energii (null - usunięcie): działający (dzień uruchomienia) albo do symulacji (bez dnia).</summary>
    /// <param name="estateId">Nieruchomość z instalacją; null - instalacja bez nieruchomości.</param>
    public async Task SaveStorageAsync(Guid userId, PvStorage? storage, Guid? estateId = null, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (storage is not null)
        {
            if (storage.CapacityKwh is <= 0 or > 500)
            {
                throw new DomainException("Podaj pojemność użytkową magazynu - od 0,1 do 500 kWh.");
            }

            if (storage.EfficiencyPercent is < 50 or > 100)
            {
                throw new DomainException("Sprawność magazynu musi mieścić się w zakresie 50-100%.");
            }

            if (storage.CostPln <= 0 || storage.SubsidyPln < 0 || storage.TaxReliefPln < 0)
            {
                throw new DomainException("Podaj koszt magazynu większy od zera; dotacja i ulga nie mogą być ujemne.");
            }

            if (storage.StartDate is { } start && (start.Year < 2000 || start > clock.Today))
            {
                throw new DomainException("Dzień uruchomienia magazynu nie może być późniejszy niż dziś (puste pole - symulacja).");
            }
        }

        await AdoptLegacyAsync(userId, estateId, ct);
        await settings.SetUserSettingAsync(userId, StorageKey(estateId), storage is null ? string.Empty : JsonSerializer.Serialize(storage), ct);
    }

    private static string InstallationKey(Guid? estateId) => estateId is { } id ? SettingKeys.PvInstallationOf(id) : SettingKeys.PvInstallation;

    private static string StorageKey(Guid? estateId) => estateId is { } id ? SettingKeys.PvStorageOf(id) : SettingKeys.PvStorage;

    /// <summary>
    /// Instalacja albo magazyn nieruchomości; bez własnego zapisu - wspólny zapis starszych wersji (jeden na użytkownika), dopóki pierwszy zapis
    /// w którejś nieruchomości go nie przeniesie (<see cref="AdoptLegacyAsync"/>).
    /// </summary>
    private async Task<T?> LoadOwnAsync<T>(Guid userId, Guid? estateId, Func<Guid?, string> key, CancellationToken ct) where T : class =>
        estateId is not null && await LoadAsync<T>(userId, key(estateId), ct) is { } own ? own : await LoadAsync<T>(userId, key(null), ct);

    /// <summary>
    /// Pierwszy zapis instalacji albo magazynu w nieruchomości przenosi do niej wspólny zapis starszych wersji (instalację i magazyn - należą do
    /// jednej instalacji), żeby inne nieruchomości przestały go pokazywać jako swój.
    /// </summary>
    private async Task AdoptLegacyAsync(Guid userId, Guid? estateId, CancellationToken ct)
    {
        if (estateId is null)
        {
            return;
        }

        foreach (var key in new Func<Guid?, string>[] { InstallationKey, StorageKey })
        {
            if (await settings.GetUserSettingAsync(userId, key(null), ct) is { Length: > 0 } legacy)
            {
                if (await settings.GetUserSettingAsync(userId, key(estateId), ct) is not { Length: > 0 })
                {
                    await settings.SetUserSettingAsync(userId, key(estateId), legacy, ct);
                }

                await settings.SetUserSettingAsync(userId, key(null), string.Empty, ct);
            }
        }
    }

    private async Task<T?> LoadAsync<T>(Guid userId, string key, CancellationToken ct) where T : class
    {
        if (await settings.GetUserSettingAsync(userId, key, ct) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json, Json);
        }
        catch (JsonException)
        {
            return null; // uszkodzony zapis - jak brak ustawienia
        }
    }

    /// <summary>
    /// Wartość kosztu netto w obligacjach EDO kupionych w miesiącu uruchomienia: na dzień, po opłacie za wcześniejszy wykup i podatku Belki;
    /// po 10 latach wykup i zakup kolejnych EDO o tych samych parametrach. Bez parametrów serii (np. oprocentowania pierwszego roku) - brak porównania.
    /// </summary>
    private async Task<(Func<DateOnly, decimal?>? Value, string? Series, string? Warning)> BondAlternativeAsync(PvInstallation installation,
        decimal inflationPercent, CancellationToken ct)
    {
        if (!installation.PaidInCash || installation.NetCostPln <= 0)
        {
            return (null, null, null);
        }

        var start = installation.StartDate;
        var code = $"EDO{start.Month:00}{(start.Year + 10) % 100:00}";
        var series = await bonds.FindSeriesAsync(code, ct);
        string? note = null;
        if (series is null || series.FirstPeriodRate <= 0)
        {
            // Starsze serie bywają bez oprocentowania pierwszego roku w źródle - parametry najbliższej znanej serii EDO (do 12 miesięcy od uruchomienia).
            var month = start.Year * 12 + start.Month;
            var nearest = (await bonds.GetSeriesAsync(ct))
                .Where(s => s.BondType == TreasuryBondType.Edo && s.FirstPeriodRate > 0 && TreasuryBondSeries.TryParse(s.Series, out _, out _))
                .Select(s => (Series: s, Distance: Math.Abs(SaleMonth(s.Series) - month)))
                .Where(x => x.Distance <= 12)
                .OrderBy(x => x.Distance)
                .Select(x => x.Series)
                .FirstOrDefault();
            if (nearest is null)
            {
                return (null, code, $"Brak oprocentowania pierwszego roku obligacji {code} (z miesiąca uruchomienia) - porównanie z obligacjami pominięte. " +
                                    "Serię możesz uzupełnić w zakładce Obligacje skarbowe.");
            }

            note = $"{code} (parametry {nearest.Series})";
            series = nearest;
        }

        var parameters = series.ToParameters();
        var horizon = new DateOnly(start.Year + PvPaybackCalculator.HorizonYears + 1, 12, 31);
        var cpi = (await bonds.GetCpiTableAsync(ct)).WithProjection(100m + inflationPercent, horizon);
        var quantity = installation.NetCostPln / parameters.Nominal;

        decimal? Value(DateOnly date)
        {
            try
            {
                var (purchase, held) = (start, quantity);
                while (true)
                {
                    var maturity = TreasuryBondCalculator.MaturityDate(parameters.Type, purchase);
                    if (date < maturity)
                    {
                        var early = TreasuryBondCalculator.Value(parameters, purchase, date, cpi);
                        return TreasuryBondCalculator.QuoteRedemption(early, held, parameters.Nominal, series.EarlyRedemptionFee).NetProceeds;
                    }

                    var redeemed = TreasuryBondCalculator.Value(parameters, purchase, maturity, cpi);
                    held = TreasuryBondCalculator.QuoteRedemption(redeemed, held, parameters.Nominal, 0).NetProceeds / parameters.Nominal;
                    purchase = maturity;
                }
            }
            catch (DomainException)
            {
                return null;
            }
        }

        return (Value, note ?? code, null);
    }

    /// <summary>Miesiąc sprzedaży serii EDO (rok × 12 + miesiąc) - 10 lat przed wykupem z kodu „EDOmmrr”.</summary>
    private static int SaleMonth(string code) =>
        (2000 + int.Parse(code[5..7], CultureInfo.InvariantCulture) - 10) * 12 + int.Parse(code[3..5], CultureInfo.InvariantCulture);
}
