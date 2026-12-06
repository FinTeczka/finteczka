using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Tests;

/// <summary>Ręczna edycja kursów (Opis.txt pkt 83).</summary>
public class OwnPriceServiceTests
{
    [Fact]
    public async Task User_price_is_seen_only_by_its_author_and_the_administrator_changes_the_shared_history()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var admin = await host.RegisterAsync("admin"); // pierwszy użytkownik - administrator
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var aapl = await host.AddInstrumentAsync("AAPL", 200m, "USD", previousClose: 190m);
        var service = host.Get<OwnPriceService>();
        var catalog = host.Get<InstrumentCatalog>();

        Assert.False((await service.GetAsync(jan.Id, aapl.Id)).EditsHistory);
        await service.SaveAsync(jan.Id, aapl.Id, new DateOnly(2025, 10, 15), 210m);
        await service.SaveAsync(jan.Id, aapl.Id, new DateOnly(2025, 10, 10), 180m);

        // Jan: kurs bieżący z własnego kursu z dzisiaj (pierwszeństwo przed notowaniem), w historii oba dni; Anna - bez zmian.
        var janView = (await catalog.GetAsync(jan.Id, aapl.Id))!;
        Assert.Equal((210m, 180m, "własny kurs"), (janView.LastPrice!.Value, janView.PreviousClose!.Value, janView.QuoteSource));
        Assert.Contains(await catalog.GetHistoryAsync(jan.Id, aapl.Id), p => p.Date == new DateOnly(2025, 10, 10) && p.Close == 180m);
        Assert.Equal(200m, (await catalog.GetAsync(anna.Id, aapl.Id))!.LastPrice);
        Assert.DoesNotContain(await catalog.GetHistoryAsync(anna.Id, aapl.Id), p => p.Date == new DateOnly(2025, 10, 10));
        Assert.Equal(2, (await service.GetAsync(jan.Id, aapl.Id)).OwnPrices.Count);

        // Usunięty dzisiejszy - wraca notowanie (własny kurs z 10.10 jest starszy).
        await service.DeleteAsync(jan.Id, aapl.Id, new DateOnly(2025, 10, 15));
        Assert.Equal(200m, (await catalog.GetAsync(jan.Id, aapl.Id))!.LastPrice);

        // Administrator zmienia historię waloru z bazy głównej - widzą ją wszyscy.
        Assert.True((await service.GetAsync(admin.Id, aapl.Id)).EditsHistory);
        await service.SaveAsync(admin.Id, aapl.Id, new DateOnly(2025, 10, 14), 195m);
        Assert.Contains(await catalog.GetHistoryAsync(anna.Id, aapl.Id), p => p.Date == new DateOnly(2025, 10, 14) && p.Close == 195m);
        Assert.Equal(200m, (await catalog.GetAsync(anna.Id, aapl.Id))!.LastPrice); // starszy od notowania - kurs bieżący bez zmian

        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, aapl.Id, new DateOnly(2025, 10, 16), 1m)); // jutro
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, aapl.Id, new DateOnly(2025, 10, 1), 0m));
    }
}
