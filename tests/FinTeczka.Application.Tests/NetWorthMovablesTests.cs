using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.NetWorth;

namespace FinTeczka.Application.Tests;

/// <summary>Ruchomości w Majątku: kruszce wyceniane z notowań, kamienie, biżuteria i pojazdy (zmyślone przedmioty i ceny).</summary>
public class NetWorthMovablesTests
{
    [Fact]
    public async Task Movables_count_to_net_worth_with_metals_valued_from_quotes()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<NetWorthService>();
        await host.Get<FxService>().RefreshCurrentTableAsync(); // dolar po 4,00 zł
        host.Quotes.Set("GC=F", 2_500m, "USD", type: "FUTURE", exchange: "CMX");

        // Złote monety: 4 sztuki po uncji, kupione rok temu za 30 000 zł. Zapis zakłada walor notowań złota i dokłada go do odświeżania notowań.
        var coins = await service.SaveMovableAsync(jan.Id, null, new MovableInput(" Krugerrand 1 oz ", MovableKind.Gold, 4, 1m, MetalWeightUnit.TroyOunce,
            new DateOnly(2024, 10, 15), 30_000m, Location: "Sejf w domu", Registration: "nie dla kruszcu"));
        Assert.Equal(("Krugerrand 1 oz", null), (coins.Name, coins.Registration));
        var gold = await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("GC=F");
        Assert.NotNull(gold);
        Assert.Equal((InstrumentType.Commodity, "USD", false), (gold.Type, gold.Currency, gold.IsWatched));
        var marketData = host.Get<MarketDataService>();
        Assert.Contains(await marketData.GetRefreshSetAsync(), i => i.Id == gold.Id);
        Assert.Equal(gold.Id, (await marketData.EnsureMetalQuoteAsync(MovableKind.Gold))!.Id); // drugi raz ten sam walor
        Assert.Null(await marketData.EnsureMetalQuoteAsync(MovableKind.Vehicle));

        // Przed pobraniem notowania wartością jest cena zakupu.
        var before = Assert.Single((await service.GetAsync(jan.Id)).Movables);
        Assert.Equal(new MovableValue(30_000m, MovableValueSource.Purchase), before.Value);
        await marketData.RefreshQuotesAsync();

        // Pierścionek bez notowań - cena zakupu; samochód z własną wyceną. Pojazd to zawsze jedna sztuka bez wagi kruszcu.
        var ring = await service.SaveMovableAsync(jan.Id, null, new MovableInput("Pierścionek", MovableKind.Jewelry, PurchasePrice: 9_500m));
        var car = await service.SaveMovableAsync(jan.Id, null, new MovableInput("Samochód", MovableKind.Vehicle, 3, 5m, MetalWeightUnit.Gram,
            new DateOnly(2025, 4, 15), 100_000m, 80_000m, Registration: " WPI 12345 ", Insurer: "Ubezpieczenia Przykład"));
        Assert.Equal((1, null, "WPI 12345", TestHost.Today), (car.Pieces, car.FineWeight, car.Registration, car.OwnValueDate));

        var view = await service.GetAsync(jan.Id);

        Assert.Equal([coins.Id, ring.Id, car.Id], view.Movables.Select(m => m.Movable.Id)); // według rodzaju
        var coinsView = view.Movables[0];
        Assert.Equal((10_000m, new MovableValue(40_000m, MovableValueSource.Market), 10_000m), (coinsView.OuncePln, coinsView.Value, coinsView.Gain));
        Assert.Equal((new MovableValue(9_500m, MovableValueSource.Purchase), (decimal?)null), (view.Movables[1].Value, view.Movables[1].Gain));
        Assert.Equal((new MovableValue(80_000m, MovableValueSource.Own), -20_000m), (view.Movables[2].Value, view.Movables[2].Gain));
        Assert.Equal(129_500m, view.MovablesPln);
        Assert.Equal(129_500m, view.Assets);
        Assert.Equal(129_500m, view.Net);

        // Historia od zakupu monet: liniowo od ceny zakupu (16 z 365 dni), pierścionek bez dnia zakupu cały czas, samochód od kwietnia.
        Assert.Equal((new DateOnly(2024, 10, 31), 39_938.36m), (view.History[0].Date, view.History[0].Movables));
        Assert.Equal(129_500m, view.History[^1].Movables);

        // Edycja: własna wycena pierścionka bez dnia - dziś; usunięcie samochodu.
        await service.SaveMovableAsync(jan.Id, ring.Id, new MovableInput("Pierścionek", MovableKind.Jewelry, PurchasePrice: 9_500m, OwnValue: 12_000m));
        await service.DeleteMovableAsync(jan.Id, car.Id);
        var movables = await service.GetMovableViewsAsync(jan.Id);
        Assert.Equal([coins.Id, ring.Id], movables.Select(m => m.Movable.Id));
        Assert.Equal((new MovableValue(12_000m, MovableValueSource.Own), TestHost.Today), (movables[1].Value, movables[1].Movable.OwnValueDate));

        // Kurs kruszcu w widoku użytkownika: własny kurs złota Oli (z dzisiaj) zastępuje u niej notowanie, u Jana zostaje notowanie.
        var ola = await host.RegisterAsync("ola");
        await service.SaveMovableAsync(ola.Id, null, new MovableInput("Sztabka 1 oz", MovableKind.Gold, 1, 1m, MetalWeightUnit.TroyOunce));
        await host.Get<OwnPriceService>().SaveAsync(ola.Id, gold.Id, TestHost.Today, 2_600m);
        Assert.Equal(new MovableValue(10_400m, MovableValueSource.Market), Assert.Single(await service.GetMovableViewsAsync(ola.Id)).Value);
        Assert.Equal(10_000m, (await service.GetMovableViewsAsync(jan.Id))[0].OuncePln);
    }

    [Fact]
    public async Task Movable_input_is_validated()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<NetWorthService>();

        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, null, new MovableInput("A", MovableKind.Other)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, null, new MovableInput("Coś", (MovableKind)42)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, null, new MovableInput("Monety", MovableKind.Silver, 0)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, null, new MovableInput("Sztabka", MovableKind.Gold, FineWeight: 0m)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, null, new MovableInput("Obraz", MovableKind.Collection, PurchasePrice: -1m)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, null,
            new MovableInput("Obraz", MovableKind.Collection, PurchaseDate: TestHost.Today.AddDays(1))));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveMovableAsync(jan.Id, Guid.NewGuid(), new MovableInput("Obraz", MovableKind.Collection)));
        Assert.Empty(await service.GetMovablesAsync(jan.Id));
        // Kamienie nie mają wagi kruszcu ani notowań - walor notowań nie powstaje.
        var stone = await service.SaveMovableAsync(jan.Id, null, new MovableInput("Szafir", MovableKind.Gemstone, FineWeight: 2m, PurchasePrice: 4_000m));
        Assert.Null(stone.FineWeight);
        Assert.DoesNotContain(await host.Get<IInstrumentRepository>().GetAllAsync(), i => i.Type == InstrumentType.Commodity);
    }
}
