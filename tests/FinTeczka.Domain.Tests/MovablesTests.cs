using FinTeczka.Domain.NetWorth;

namespace FinTeczka.Domain.Tests;

/// <summary>Ruchomości w Majątku: wycena kruszców z notowań, własna wycena, cena zakupu i wartość w czasie (zmyślone przedmioty i ceny).</summary>
public class MovablesTests
{
    [Fact]
    public void Metal_is_worth_its_fine_weight_times_the_ounce_price_and_own_value_wins()
    {
        var coins = new Movable { Name = "Krugerrand", Kind = MovableKind.Gold, Pieces = 4, FineWeight = 1m, WeightUnit = MetalWeightUnit.TroyOunce, PurchasePrice = 30_000m };
        Assert.Equal((4m, "4 × 1 oz"), (coins.TroyOunces, coins.WeightText));
        Assert.Equal(new MovableValue(40_000m, MovableValueSource.Market), PreciousMetals.Value(coins, 10_000m));

        // Sztabka 100 g: 100 / 31,1034768 = 3,2150747 oz.
        var bar = new Movable { Name = "Sztabka", Kind = MovableKind.Silver, FineWeight = 100m, WeightUnit = MetalWeightUnit.Gram };
        Assert.Equal("100 g", bar.WeightText);
        Assert.Equal(new MovableValue(385.81m, MovableValueSource.Market), PreciousMetals.Value(bar, 120m));

        // Własna wycena (np. cena odkupu mennicy) zastępuje notowanie; bez notowania zostaje cena zakupu, bez niej - brak wartości.
        Assert.Equal(new MovableValue(38_000m, MovableValueSource.Own), PreciousMetals.Value(coins with { OwnValue = 38_000m }, 10_000m));
        Assert.Equal(new MovableValue(30_000m, MovableValueSource.Purchase), PreciousMetals.Value(coins, null));
        Assert.Equal(new MovableValue(null, MovableValueSource.None), PreciousMetals.Value(bar, null));
        Assert.Equal(new MovableValue(null, MovableValueSource.None), PreciousMetals.Value(bar with { FineWeight = null }, 120m));
    }

    [Fact]
    public void Only_metals_have_weight_and_quotes()
    {
        var ring = new Movable { Name = "Pierścionek", Kind = MovableKind.Jewelry, FineWeight = 5m, PurchasePrice = 2_000m };
        Assert.Null(ring.TroyOunces);
        Assert.Null(ring.WeightText);
        Assert.Equal(new MovableValue(2_000m, MovableValueSource.Purchase), PreciousMetals.Value(ring, 10_000m));
        Assert.Null(PreciousMetals.QuoteSymbol(MovableKind.Vehicle));
        Assert.Equal(["GC=F", "SI=F", "PL=F", "PA=F"],
            new[] { MovableKind.Gold, MovableKind.Silver, MovableKind.Platinum, MovableKind.Palladium }.Select(PreciousMetals.QuoteSymbol));
        Assert.All(Enum.GetValues<MovableKind>(), k => Assert.Equal(k.IsMetal(), PreciousMetals.QuoteSymbol(k) is not null));
        Assert.Equal(1m, PreciousMetals.TroyOunces(PreciousMetals.GramsPerTroyOunce, MetalWeightUnit.Gram));
    }

    [Fact]
    public void Value_over_time_goes_from_the_purchase_price_to_todays_value()
    {
        var today = new DateOnly(2026, 1, 1);
        var car = new Movable { Name = "Samochód", Kind = MovableKind.Vehicle, PurchaseDate = new DateOnly(2025, 1, 1), PurchasePrice = 100_000m };

        // Samochód tanieje: przed zakupem zero, w dniu zakupu cena zakupu, w połowie drogi średnia, dziś dzisiejsza wartość.
        Assert.Equal(0m, NetWorthCalculator.MovableValueOn(car, 80_000m, new DateOnly(2024, 12, 31), today));
        Assert.Equal(100_000m, NetWorthCalculator.MovableValueOn(car, 80_000m, new DateOnly(2025, 1, 1), today));
        Assert.Equal(90_027.40m, NetWorthCalculator.MovableValueOn(car, 80_000m, new DateOnly(2025, 7, 2), today)); // 182 z 365 dni
        Assert.Equal(80_000m, NetWorthCalculator.MovableValueOn(car, 80_000m, today, today));

        // Bez dnia zakupu - cały czas dzisiejsza wartość; bez wartości - zero.
        Assert.Equal(80_000m, NetWorthCalculator.MovableValueOn(car with { PurchaseDate = null }, 80_000m, new DateOnly(2020, 1, 1), today));
        Assert.Equal(0m, NetWorthCalculator.MovableValueOn(car, null, new DateOnly(2025, 7, 2), today));
    }
}
