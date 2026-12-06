using System.Security.Cryptography;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Utilities;

namespace FinTeczka.Application.Services;

/// <summary>
/// Przykładowe nieruchomości konta demonstracyjnego (fikcyjne dane, daty względem dnia założenia): dom z licznikami mediów, przeglądami
/// (jeden po terminie, jeden wkrótce) i polisą kończącą się za kilka tygodni oraz wynajmowane mieszkanie z czynszami, podatkiem i kosztami
/// z ostatnich dwóch lat. Identyfikatory wynikają z identyfikatora konta - równoległe pierwsze wejścia zapisują te same wiersze.
/// </summary>
internal static class DemoEstates
{
    public sealed record Data(
        IReadOnlyList<Estate> Estates,
        IReadOnlyList<UtilityMeter> Meters,
        IReadOnlyList<UtilityReading> Readings,
        IReadOnlyList<EstateInspection> Inspections,
        IReadOnlyList<EstateInsurance> Insurances,
        IReadOnlyList<EstateEntry> Entries);

    public static Data Create(Guid userId, DateOnly today, DateTime nowUtc)
    {
        var sequence = 0;
        Guid NextId() => Derive(userId, ++sequence);

        var house = new Estate
        {
            Id = NextId(), OwnerUserId = userId, Name = "Dom", Kind = EstateKind.House, Address = "ul. Słoneczna 12, 05-500 Piaseczno",
            LandRegistryNumber = "WA5M/00012345/6", PlotNumber = "123/4", Area = 148m, PlotArea = 920m, YearBuilt = 2012, PurchaseDate = new DateOnly(2012, 9, 1),
            PurchasePrice = 780_000m, EstimatedValue = 1_250_000m, SortOrder = 0, CreatedAtUtc = nowUtc, Notes = "Fikcyjne dane konta demonstracyjnego.",
        };
        var flat = new Estate
        {
            Id = NextId(), OwnerUserId = userId, Name = "Mieszkanie na wynajem", Kind = EstateKind.Apartment, Address = "ul. Długa 7 m. 15, 31-147 Kraków",
            LandRegistryNumber = "KR1P/00098765/4", Area = 48.5m, YearBuilt = 2018, PurchaseDate = new DateOnly(2019, 3, 15), PurchasePrice = 420_000m,
            EstimatedValue = 610_000m, IsRented = true, SortOrder = 1, CreatedAtUtc = nowUtc,
        };

        // Liczniki domu: stan na koniec czterech ostatnich lat i na początek bieżącego miesiąca.
        var meters = new List<UtilityMeter>();
        var readings = new List<UtilityReading>();
        foreach (var (name, medium, start, perYear) in new[]
                 {
                     ("Prąd", UtilityMedium.Electricity, 18_200m, 3_900m), ("Gaz", UtilityMedium.Gas, 8_500m, 1_650m), ("Woda", UtilityMedium.Water, 1_240m, 140m),
                 })
        {
            var meter = new UtilityMeter
            {
                Id = NextId(), OwnerUserId = userId, EstateId = house.Id, Name = name, Medium = medium, Unit = medium.DefaultUnit(),
                Role = UtilityMeterRole.Consumption, SortOrder = meters.Count, CreatedAtUtc = nowUtc,
            };
            meters.Add(meter);
            for (var i = 0; i < 4; i++)
            {
                readings.Add(new UtilityReading
                {
                    Id = NextId(), OwnerUserId = userId, MeterId = meter.Id, Date = new DateOnly(today.Year - 4 + i, 12, 31), Value = start + perYear * i,
                });
            }

            var monthStart = new DateOnly(today.Year, today.Month, 1);
            readings.Add(new UtilityReading
            {
                Id = NextId(), OwnerUserId = userId, MeterId = meter.Id, Date = monthStart,
                Value = start + perYear * 3 + Math.Round(perYear * (monthStart.DayOfYear - 1) / 365m),
            });
        }

        EstateInspection Inspection(Estate estate, InspectionKind kind, DateOnly date, string performer, decimal cost) => new()
        {
            Id = NextId(), OwnerUserId = userId, EstateId = estate.Id, Kind = kind, Date = date, IntervalMonths = kind.DefaultIntervalMonths(),
            Performer = performer, Cost = cost,
        };
        var inspections = new List<EstateInspection>
        {
            Inspection(house, InspectionKind.Chimney, today.AddMonths(-11).AddDays(-10), "Zakład Kominiarski Jan Kowal", 250m),
            Inspection(house, InspectionKind.Gas, today.AddMonths(-13), "Gazownik Serwis s.c.", 200m),
            Inspection(house, InspectionKind.Electrical, today.AddYears(-3), "Elektro-Pomiar Anna Nowak", 600m),
            Inspection(house, InspectionKind.Building, today.AddYears(-3), "inż. Piotr Budowlany", 500m),
            Inspection(house, InspectionKind.Heating, today.AddMonths(-5), "Serwis pomp ciepła", 450m),
            Inspection(flat, InspectionKind.Gas, today.AddMonths(-4), "zarządca budynku", 0m),
            Inspection(flat, InspectionKind.Chimney, today.AddMonths(-4), "zarządca budynku", 0m),
        };

        var houseStart = today.AddMonths(-11).AddDays(-5);
        var flatStart = today.AddMonths(-2);
        var insurances = new List<EstateInsurance>
        {
            new()
            {
                Id = NextId(), OwnerUserId = userId, EstateId = house.Id, Insurer = "Bezpieczny Dom TU S.A.", PolicyNumber = $"DOM/{houseStart.Year}/001234",
                Scope = "mury, ruchomości, OC w życiu prywatnym", StartDate = houseStart, EndDate = houseStart.AddYears(1).AddDays(-1), Premium = 1_380m,
                SumInsured = 1_200_000m,
            },
            new()
            {
                Id = NextId(), OwnerUserId = userId, EstateId = house.Id, Insurer = "Bezpieczny Dom TU S.A.", PolicyNumber = $"DOM/{houseStart.Year - 1}/000987",
                Scope = "mury, ruchomości, OC w życiu prywatnym", StartDate = houseStart.AddYears(-1), EndDate = houseStart.AddDays(-1), Premium = 1_290m,
                SumInsured = 1_100_000m,
            },
            new()
            {
                Id = NextId(), OwnerUserId = userId, EstateId = flat.Id, Insurer = "Bezpieczny Dom TU S.A.", PolicyNumber = $"MIE/{flatStart.Year}/005678",
                Scope = "mury, OC wynajmującego", StartDate = flatStart, EndDate = flatStart.AddYears(1).AddDays(-1), Premium = 420m, SumInsured = 450_000m,
            },
        };

        // Najem: czynsz 10. dnia miesiąca (podwyżka rok temu), ryczałt 8,5% 20. dnia, do tego dwie naprawy i składka polisy.
        var entries = new List<EstateEntry>();
        void Entry(DateOnly date, EstateEntryKind kind, decimal amount, string note)
        {
            if (date <= today)
            {
                entries.Add(new EstateEntry { Id = NextId(), OwnerUserId = userId, EstateId = flat.Id, Date = date, Kind = kind, Amount = amount, Note = note });
            }
        }

        for (var m = 23; m >= 0; m--)
        {
            var month = new DateOnly(today.Year, today.Month, 1).AddMonths(-m);
            var rent = m < 12 ? 2_750m : 2_600m;
            Entry(month.AddDays(9), EstateEntryKind.Income, rent, $"czynsz za {month:MM.yyyy}");
            Entry(month.AddDays(19), EstateEntryKind.Tax, Math.Round(rent * 0.085m, 2), $"ryczałt 8,5% za {month:MM.yyyy}");
        }

        Entry(today.AddMonths(-15), EstateEntryKind.Cost, 650m, "malowanie po poprzednim najemcy");
        Entry(today.AddMonths(-7), EstateEntryKind.Cost, 1_850m, "wymiana bojlera");
        Entry(flatStart, EstateEntryKind.Cost, 420m, "składka ubezpieczenia");

        return new Data([house, flat], meters, readings, inspections, insurances, entries);
    }

    /// <summary>Stały identyfikator n-tego wiersza danych demonstracyjnych konta.</summary>
    private static Guid Derive(Guid userId, int n)
    {
        Span<byte> input = stackalloc byte[20];
        userId.TryWriteBytes(input);
        BitConverter.TryWriteBytes(input[16..], n);
        return new Guid(SHA256.HashData(input).AsSpan(0, 16));
    }
}
