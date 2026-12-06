using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

/// <summary>Własne kursy użytkownika nałożone na notowania (Opis.txt pkt 83).</summary>
public class OwnPricesTests
{
    private static readonly Guid Id = Guid.NewGuid();

    [Fact]
    public void Own_price_replaces_the_quoted_day_and_fills_a_day_without_quotes()
    {
        PricePoint[] history =
        [
            new() { InstrumentId = Id, Date = new DateOnly(2025, 10, 1), Close = 100m, Open = 98m, High = 101m, Low = 97m, Volume = 1_000 },
            new() { InstrumentId = Id, Date = new DateOnly(2025, 10, 3), Close = 104m },
        ];

        var merged = OwnPrices.Merge(Id, history, [new OwnPrice(new DateOnly(2025, 10, 1), 99m), new OwnPrice(new DateOnly(2025, 10, 2), 102m)]);

        Assert.Equal([(1, 99m), (2, 102m), (3, 104m)], merged.Select(p => (p.Date.Day, p.Close)));
        Assert.Equal((99m, 99m, 99m, (long?)null), (merged[0].Open!.Value, merged[0].High!.Value, merged[0].Low!.Value, merged[0].Volume)); // świeca płaska
        Assert.Same(history, OwnPrices.Merge(Id, history, [new OwnPrice(new DateOnly(2025, 9, 1), 1m)], from: new DateOnly(2025, 10, 1))); // przed zakresem
    }

    [Fact]
    public void Latest_own_price_is_the_current_price_unless_the_quote_is_newer()
    {
        OwnPrice[] own = [new(new DateOnly(2025, 10, 10), 180m), new(new DateOnly(2025, 10, 15), 210m)];

        Assert.Equal((210m, (decimal?)180m, new DateOnly(2025, 10, 15)), OwnPrices.Current(own, 200m, 190m, new DateOnly(2025, 10, 15))); // z dnia notowania - własny
        Assert.Null(OwnPrices.Current(own, 200m, 190m, new DateOnly(2025, 10, 16)));                                                       // notowanie nowsze
        // Jeden własny kurs nowszy od notowania: poprzednie zamknięcie to ostatnie notowanie.
        Assert.Equal((210m, (decimal?)200m, new DateOnly(2025, 10, 15)), OwnPrices.Current([own[1]], 200m, 190m, new DateOnly(2025, 10, 14)));
    }
}
