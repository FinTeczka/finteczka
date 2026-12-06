using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Tests;

public class OptionInstrumentTests
{
    private static InstrumentInput Put(string symbol = "") => new()
    {
        Symbol = symbol, Currency = "USD", Type = InstrumentType.Option, UnderlyingSymbol = " xyz ", OptionRight = OptionRight.Put, StrikePrice = 42.5m,
        ExpiryDate = new DateOnly(2026, 3, 20),
    };

    [Fact]
    public async Task Option_without_symbol_and_name_gets_them_from_its_terms()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");

        var option = await host.Instruments.CreateManualAsync(admin.Id, Put());

        Assert.Equal(("XYZ 20MAR26 42.5 P", "Opcja sprzedaży (put) XYZ, cena wykonania 42,5, termin 20.03.2026"), (option.Symbol, option.Name));
        Assert.Equal(new OptionContract("XYZ", OptionRight.Put, 42.5m, new DateOnly(2026, 3, 20), 100m), option.Option);
        var stored = (await host.Instruments.GetAsync(option.Id))!;
        Assert.Equal(option.Option, stored.Option);

        // Inny rodzaj - warunki opcji znikają.
        var input = InstrumentService.ToInput(stored);
        input.Type = InstrumentType.Stock;
        var stock = await host.Instruments.UpdateAsync(admin.Id, option.Id, input);
        Assert.Equal((null, null, null, null, null), (stock.UnderlyingSymbol, stock.OptionRight, stock.StrikePrice, stock.ExpiryDate, stock.ContractMultiplier));
    }

    [Fact]
    public async Task Incomplete_option_terms_are_rejected_with_a_message()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");

        var noStrike = Put();
        noStrike.StrikePrice = null;
        var noRight = Put();
        noRight.OptionRight = null;
        var noExpiry = Put();
        noExpiry.ExpiryDate = null;
        var hugeMultiplier = Put();
        hugeMultiplier.ContractMultiplier = 1_000_000m;

        Assert.Contains("cenę wykonania", (await Assert.ThrowsAsync<DomainException>(() => host.Instruments.CreateManualAsync(admin.Id, noStrike))).Message);
        Assert.Contains("rodzaj opcji", (await Assert.ThrowsAsync<DomainException>(() => host.Instruments.CreateManualAsync(admin.Id, noRight))).Message);
        Assert.Contains("termin", (await Assert.ThrowsAsync<DomainException>(() => host.Instruments.CreateManualAsync(admin.Id, noExpiry))).Message);
        Assert.Contains("Mnożnik", (await Assert.ThrowsAsync<DomainException>(() => host.Instruments.CreateManualAsync(admin.Id, hugeMultiplier))).Message);
    }

    [Fact]
    public async Task Merging_the_underlying_moves_the_link_of_its_options_to_the_target()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var target = await host.AddInstrumentAsync("XYZ", 40m, "USD", exchange: "NMS", name: "XYZ Corp");
        var duplicate = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "XYZ", Name = "XYZ (ręcznie)", Currency = "USD" });
        var input = Put();
        input.UnderlyingInstrumentId = duplicate.Id;
        var option = await host.Instruments.CreateManualAsync(admin.Id, input);

        await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);

        Assert.Equal(target.Id, (await host.Instruments.GetAsync(option.Id))!.UnderlyingInstrumentId);
    }
}
