namespace FinTeczka.Domain.Utilities;

/// <summary>Magazyn energii przy fotowoltaice - do rachunku zwrotu (działający albo symulowany).</summary>
public sealed record PvStorage
{
    /// <summary>Pojemność użytkowa (kWh) - tyle energii magazyn przyjmuje w jednym cyklu (po ograniczeniu głębokości rozładowania).</summary>
    public decimal CapacityKwh { get; init; }
    /// <summary>Sprawność cyklu ładowanie-rozładowanie łącznie z falownikiem (procent).</summary>
    public decimal EfficiencyPercent { get; init; } = PvStorageModel.DefaultEfficiencyPercent;
    /// <summary>Koszt magazynu brutto (z montażem).</summary>
    public decimal CostPln { get; init; }
    /// <summary>Dotacja (np. Mój Prąd).</summary>
    public decimal SubsidyPln { get; init; }
    /// <summary>Zwrot podatku z ulgi termomodernizacyjnej.</summary>
    public decimal TaxReliefPln { get; init; }
    /// <summary>Dzień uruchomienia działającego magazynu - odczyty liczników od tego dnia zawierają jego wpływ; null - magazynu nie ma, tylko symulacje.</summary>
    public DateOnly? StartDate { get; init; }
    /// <summary>
    /// Ładowanie z sieci w strefie pozaszczytowej i oddawanie w szczycie (taryfa dwustrefowa) - w dni robocze, gdy nadwyżka z paneli
    /// nie wypełni magazynu (zimą, w pochmurne dni).
    /// </summary>
    public bool GridCharging { get; init; }

    public decimal NetCostPln => Math.Max(0, CostPln - SubsidyPln - TaxReliefPln);
    public decimal Efficiency => Math.Clamp(EfficiencyPercent, 50m, 100m) / 100m;
}

/// <summary>
/// Energia przesunięta przez magazyn w okresie (kWh): ładowanie nadwyżką z paneli i oddanie tej energii (mniej o straty), ładowanie z sieci
/// w pozaszczycie i oddanie w szczycie.
/// </summary>
public sealed record StorageShift(decimal ChargedFromPv, decimal DeliveredFromPv, decimal ChargedFromGrid, decimal DeliveredFromGrid)
{
    public static readonly StorageShift None = new(0, 0, 0, 0);

    public decimal Delivered => DeliveredFromPv + DeliveredFromGrid;
    public bool IsEmpty => ChargedFromPv == 0 && ChargedFromGrid == 0;
}

/// <summary>
/// Model magazynu na przepływach z odczytów (zwykle rocznych - bez profilu godzinowego): okres rozkłada się na miesiące - oddanie
/// i autokonsumpcja według miesięcznego rozkładu produkcji PV (<see cref="MonthlyPvShare"/>), zużycie po równo na dni, a pobór to zużycie
/// minus autokonsumpcja. W dniu magazyn ładuje się nadwyżką, którą oddano by do sieci - ostrożnie, z uwzględnieniem dni pochmurnych:
/// oczekiwana wartość min(pojemność, nadwyżka dnia) przy wykładniczym rozkładzie nadwyżek o średniej z miesiąca - i oddaje ją
/// wieczorem i w nocy (najwyżej tyle, ile dziennie pobiera się z sieci), mniej o straty. Pojemność spada co roku
/// o <see cref="AnnualDegradation"/>. Opcjonalnie w dni robocze resztę pojemności ładuje z sieci w pozaszczycie i oddaje w szczycie
/// (gdy szczyt po stratach jest droższy). Strefy: ładowanie z paneli zmniejsza oddanie stref jak ich udział w oddaniu, oddanie z magazynu
/// zmniejsza pobór stref jak ich udział w poborze.
/// </summary>
public static class PvStorageModel
{
    /// <summary>Sprawność cyklu z falownikiem - Tesla Powerwall 3: 89%, badanie HTW Berlin 2026: zwykle 85-92%.</summary>
    public const decimal DefaultEfficiencyPercent = 88m;
    /// <summary>Roczny spadek pojemności ogniw - pomiary 21 domowych magazynów: 2-3 pkt proc. rocznie (Figgener i in., Nature Energy 2024).</summary>
    public const decimal AnnualDegradation = 0.02m;
    /// <summary>Okres rachunku magazynu - typowa gwarancja i żywotność magazynu domowego.</summary>
    public const int HorizonYears = 15;
    private const double WeekdayShare = 5d / 7d;

    /// <summary>
    /// Udział miesięcy w rocznej produkcji PV w Polsce, styczeń-grudzień: PVGIS 5.3 (SARAH3, lata 2005-2023), 52°N 19°E, panele na południe,
    /// nachylenie 35° - 1 076 kWh/kWp rocznie.
    /// </summary>
    public static readonly IReadOnlyList<decimal> MonthlyPvShare = [0.031m, 0.047m, 0.087m, 0.114m, 0.125m, 0.127m, 0.122m, 0.117m, 0.099m, 0.070m, 0.035m, 0.026m];

    /// <summary>
    /// Energia przesunięta przez magazyn w okresie <paramref name="period"/> w dniach od <paramref name="activeFrom"/> do <paramref name="activeTo"/>
    /// (poza nimi magazynu nie ma). Przepływy okresu - bez magazynu.
    /// </summary>
    /// <param name="installedOn">Dzień uruchomienia magazynu - od niego liczy się spadek pojemności.</param>
    /// <param name="price">Ceny okresu - ładowanie z sieci tylko wtedy, gdy szczyt × sprawność jest droższy od pozaszczytu.</param>
    public static StorageShift Shift(PvFlowPeriod period, PvStorage storage, DateOnly activeFrom, DateOnly activeTo, DateOnly installedOn,
        ElectricityPrice price)
    {
        var from = activeFrom > period.From ? activeFrom : period.From;
        var to = activeTo < period.To ? activeTo : period.To;
        if (storage.CapacityKwh <= 0 || to < from)
        {
            return StorageShift.None;
        }

        var eta = (double)storage.Efficiency;
        var exported = (double)period.Exported;
        var self = (double)period.SelfConsumed;
        var imported = (double)period.Imported;
        var consumption = imported + self;
        var peakImport = (double)period.Zones.Where(z => z.TariffZone == TariffZone.Peak).Sum(z => z.Imported);
        var peakShare = imported > 0 ? peakImport / imported : 0;
        var twoZones = period.Zones.Any(z => z.TariffZone == TariffZone.Peak) && period.Zones.Any(z => z.TariffZone == TariffZone.OffPeak);
        var arbitrage = storage.GridCharging && twoZones && (double)price.Peak * eta > (double)price.OffPeak;

        var months = Months(period.From, period.To);
        var pvWeight = months.Sum(m => m.PvWeight);
        var totalDays = (double)period.Days;
        var rawImport = months.Select(m => Math.Max(0, consumption * m.Days / totalDays - self * Share(m.PvWeight, pvWeight, m.Days, totalDays))).ToList();
        var rawSum = rawImport.Sum();

        double chargedPv = 0, deliveredPv = 0, chargedGrid = 0, deliveredGrid = 0;
        for (var i = 0; i < months.Count; i++)
        {
            var month = months[i];
            var active = Overlap(month.Start, month.End, from, to);
            if (active == 0)
            {
                continue;
            }

            var exportDay = exported * Share(month.PvWeight, pvWeight, month.Days, totalDays) / month.Days;
            var importDay = (rawSum > 0 ? imported * rawImport[i] / rawSum : imported * month.Days / totalDays) / month.Days;
            var middle = month.Start.AddDays(month.Days / 2);
            var age = Math.Max(0, (middle.DayNumber - installedOn.DayNumber) / 365.25);
            var capacity = (double)storage.CapacityKwh * Math.Pow(1 - (double)AnnualDegradation, age);

            // Oczekiwane min(pojemność, nadwyżka dnia) przy wykładniczym rozkładzie nadwyżek - dni pochmurne ładują magazyn mniej niż średnia.
            var charge = exportDay > 0 ? exportDay * (1 - Math.Exp(-capacity / exportDay)) : 0;
            var deliver = Math.Min(charge * eta, importDay);
            charge = eta > 0 ? deliver / eta : 0;
            chargedPv += charge * active;
            deliveredPv += deliver * active;

            if (arbitrage)
            {
                // Szczyt jest tylko w dni robocze - jego pobór (po energii z paneli z magazynu, w strefach jak pobór) skupia się w nich;
                // magazyn oddaje w szczycie najwyżej to, czego nie pokryła energia z paneli.
                var peakLeftPerWeekday = Math.Max(0, (importDay - deliver) * peakShare / WeekdayShare);
                var gridDeliver = Math.Min(Math.Max(0, capacity - charge) * eta, peakLeftPerWeekday);
                chargedGrid += gridDeliver / eta * active * WeekdayShare;
                deliveredGrid += gridDeliver * active * WeekdayShare;
            }
        }

        return new StorageShift(Kwh(chargedPv), Kwh(deliveredPv), Kwh(chargedGrid), Kwh(deliveredGrid));
    }

    /// <summary>
    /// Przepływy z magazynem: oddanie mniejsze o ładowanie z paneli (strefy jak ich udział w oddaniu), pobór mniejszy o oddanie z magazynu
    /// (strefy jak udział w poborze), autokonsumpcja większa o energię z paneli oddaną z magazynu; ładowanie z sieci - pobór pozaszczytowy
    /// większy o ładowanie, szczytowy mniejszy o oddanie (zużycie stref bez zmian - różnica w <see cref="PvZoneFlow.GridShift"/>).
    /// </summary>
    public static PvFlowPeriod With(PvFlowPeriod period, StorageShift shift) => Apply(period, shift, 1m);

    /// <summary>Odwrotność <see cref="With"/> - przepływy bez magazynu z przepływów z magazynem (odczyty po uruchomieniu magazynu).</summary>
    public static PvFlowPeriod Without(PvFlowPeriod period, StorageShift shift) => Apply(period, shift, -1m);

    /// <summary>
    /// Przesunięcie działającego magazynu, gdy brak licznika jego rozładowania: szacunek modelem na przepływach bez magazynu, które same
    /// zależą od przesunięcia - kilka przybliżeń (przesunięcie jest ograniczone, ciąg szybko się ustala).
    /// </summary>
    public static StorageShift EstimateFromObserved(PvFlowPeriod observed, PvStorage storage, DateOnly activeFrom, DateOnly activeTo, DateOnly installedOn,
        ElectricityPrice price)
    {
        var shift = StorageShift.None;
        for (var i = 0; i < 12; i++)
        {
            var next = Shift(Without(observed, shift), storage, activeFrom, activeTo, installedOn, price);
            if (Math.Abs(next.Delivered - shift.Delivered) < 0.01m)
            {
                return next;
            }

            shift = next;
        }

        return shift;
    }

    /// <summary>Udział dni od <paramref name="from"/> do <paramref name="to"/> w produkcji PV okresu (miesiące według <see cref="MonthlyPvShare"/>).</summary>
    public static decimal PvFraction(DateOnly periodFrom, DateOnly periodTo, DateOnly from, DateOnly to)
    {
        var months = Months(periodFrom, periodTo);
        var total = months.Sum(m => m.PvWeight);
        if (total <= 0)
        {
            return 0m;
        }

        var part = months.Sum(m => m.PvWeight * Overlap(m.Start, m.End, from, to) / m.Days);
        return (decimal)(part / total);
    }

    private static PvFlowPeriod Apply(PvFlowPeriod period, StorageShift shift, decimal sign)
    {
        if (shift.IsEmpty)
        {
            return period;
        }

        var exported = period.Exported;
        var imported = period.Imported;
        var peak = period.Zones.Where(z => z.TariffZone == TariffZone.Peak).ToList();
        var offPeak = period.Zones.Where(z => z.TariffZone == TariffZone.OffPeak).ToList();
        decimal ShareOf(PvZoneFlow zone, IReadOnlyCollection<PvZoneFlow> group, Func<PvZoneFlow, decimal> amount)
        {
            var sum = group.Sum(amount);
            return sum > 0 ? amount(zone) / sum : group.Contains(zone) ? 1m / group.Count : 0m;
        }

        var all = period.Zones.ToList();
        return period with
        {
            Zones = period.Zones.Select(z =>
            {
                var exportShare = exported > 0 ? z.Exported / exported : 1m / all.Count;
                var importShare = ShareOf(z, all, f => f.Imported);
                var gridIn = z.TariffZone == TariffZone.OffPeak ? shift.ChargedFromGrid * ShareOf(z, offPeak, f => f.Imported) : 0m;
                var gridOut = z.TariffZone == TariffZone.Peak ? shift.DeliveredFromGrid * ShareOf(z, peak, f => f.Imported) : 0m;
                return z with
                {
                    Exported = Math.Max(0, z.Exported - sign * shift.ChargedFromPv * exportShare),
                    Imported = Math.Max(0, z.Imported - sign * (shift.DeliveredFromPv * importShare + gridOut - gridIn)),
                    SelfConsumed = Math.Max(0, z.SelfConsumed + sign * shift.DeliveredFromPv * importShare),
                    GridShift = z.GridShift + sign * (gridIn - gridOut),
                };
            }).ToList(),
        };
    }

    private sealed record Month(DateOnly Start, DateOnly End, int Days, double PvWeight);

    /// <summary>Miesiące (części miesięcy) okresu z wagą produkcji PV: udział miesiąca × część jego dni w okresie.</summary>
    private static List<Month> Months(DateOnly from, DateOnly to)
    {
        var result = new List<Month>();
        for (var first = new DateOnly(from.Year, from.Month, 1); first <= to; first = first.AddMonths(1))
        {
            var start = first > from ? first : from;
            var last = first.AddMonths(1).AddDays(-1);
            var end = last < to ? last : to;
            var days = end.DayNumber - start.DayNumber + 1;
            result.Add(new Month(start, end, days, (double)MonthlyPvShare[first.Month - 1] * days / DateTime.DaysInMonth(first.Year, first.Month)));
        }

        return result;
    }

    /// <summary>Udział miesiąca w produkcji okresu (bez wag - według dni).</summary>
    private static double Share(double weight, double total, int days, double totalDays) => total > 0 ? weight / total : days / totalDays;

    private static int Overlap(DateOnly start, DateOnly end, DateOnly from, DateOnly to)
    {
        var a = start > from ? start : from;
        var b = end < to ? end : to;
        return b < a ? 0 : b.DayNumber - a.DayNumber + 1;
    }

    private static decimal Kwh(double value) => Math.Round((decimal)value, 3);

    /// <summary>Przesunięcie bez ładowania z sieci (ta sama energia z paneli).</summary>
    public static StorageShift PvOnly(this StorageShift shift) => shift with { ChargedFromGrid = 0, DeliveredFromGrid = 0 };
}
