using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Kursy na dziś: kursy posiadanych walorów na dzień wpisywane naraz.</summary>
public class TodayPricesTests
{
    private static readonly DateTime Bought = new(2025, 10, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Held_instruments_are_listed_and_their_prices_saved_at_once_as_own_prices()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy - administrator
        var jan = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        var aapl = await host.AddInstrumentAsync("AAPL", 200m, "USD");
        var msft = await host.AddInstrumentAsync("MSFT", 400m, "USD");
        var sold = await host.AddInstrumentAsync("NVDA", 100m, "USD");
        await host.DepositAsync(jan.Id, account, 10_000m, Bought.AddDays(-1));
        await host.TradeAsync(jan.Id, account, aapl, TransactionType.Buy, 2, 200m, Bought);
        await host.TradeAsync(jan.Id, account, msft, TransactionType.Buy, 1, 400m, Bought);
        await host.TradeAsync(jan.Id, account, sold, TransactionType.Buy, 1, 100m, Bought);
        await host.TradeAsync(jan.Id, account, sold, TransactionType.Sell, 1, 110m, Bought.AddDays(1));
        var service = host.Get<TodayPricesService>();
        var today = host.Get<FinTeczka.Application.Abstractions.IAppClock>().Today;

        var rows = await service.GetAsync(jan.Id, today);

        Assert.Equal(new[] { aapl.Id, msft.Id }.Order(), rows.Select(r => r.InstrumentId).Order()); // sprzedany - poza listą
        var row = rows.Single(r => r.InstrumentId == aapl.Id);
        Assert.Equal((2m, 200m, (decimal?)null), (row.Quantity, row.LastPrice, row.OwnPrice));

        Assert.Equal(2, await service.SaveAsync(jan.Id, today, new Dictionary<Guid, decimal> { [aapl.Id] = 210m, [msft.Id] = 405.5m }));

        var after = await service.GetAsync(jan.Id, today);
        Assert.Equal((210m, 210m, today), (after.Single(r => r.InstrumentId == aapl.Id).OwnPrice, after.Single(r => r.InstrumentId == aapl.Id).LastPrice,
            after.Single(r => r.InstrumentId == aapl.Id).LastPriceDate));
        Assert.Equal(405.5m, after.Single(r => r.InstrumentId == msft.Id).OwnPrice);
        var catalog = host.Get<InstrumentCatalog>();
        Assert.Equal(200m, (await catalog.GetAsync(admin.Id, aapl.Id))!.LastPrice); // własne kursy Jana - tylko u niego

        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, today.AddDays(1), new Dictionary<Guid, decimal> { [aapl.Id] = 1m }));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, today, new Dictionary<Guid, decimal> { [aapl.Id] = 0m }));
        Assert.Equal(0, await service.SaveAsync(jan.Id, today, new Dictionary<Guid, decimal>()));
    }
}

/// <summary>Kursy z pliku: podgląd z dopasowaniem walorów i zapis jako kursy własne.</summary>
public class PriceFileTests
{
    [Fact]
    public async Task File_rows_are_matched_by_isin_quote_symbol_or_symbol_and_only_matched_ones_are_saved()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        var aapl = await host.AddInstrumentAsync("AAPL", 200m, "USD");
        var cdr = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE");
        var cdrFrankfurt = await host.AddInstrumentAsync("CDR.F", 70m, "EUR", exchange: "FRA");
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 30, 10, 0, 0, DateTimeKind.Utc));
        await host.TradeAsync(jan.Id, account, cdr, TransactionType.Buy, 1, 300m, new DateTime(2025, 10, 1, 10, 0, 0, DateTimeKind.Utc));
        var stored = (await host.Get<FinTeczka.Application.Abstractions.IInstrumentRepository>().GetByIdAsync(aapl.Id))!;
        stored.Isin = "US0378331005";
        await host.Get<FinTeczka.Application.Abstractions.IInstrumentRepository>().UpdateAsync(stored);
        var csv = """
            Data;Symbol;Kurs;Waluta
            14.10.2025;US0378331005;205,50;USD
            14.10.2025;CDR.F;71;EUR
            15.10.2025;CDR;305;
            15.10.2025;AAPL;210;PLN
            15.10.2025;NIEMA;1;
            16.10.2025;AAPL;211;USD
            """;
        var service = host.Get<PriceFileService>();

        var preview = await service.PreviewAsync(jan.Id, System.Text.Encoding.UTF8.GetBytes(csv));

        Assert.Equal([aapl.Id, cdrFrankfurt.Id, cdr.Id, null, null, aapl.Id], preview.Lines.Select(l => l.InstrumentId));
        Assert.Equal(3, preview.ReadyCount); // „CDR” - dwa notowania, wybrany walor z operacji Jana
        Assert.Equal("Waluta pliku PLN, a walor „AAPL” jest notowany w USD.", preview.Lines[3].Problem);
        Assert.StartsWith("Nie ma waloru „NIEMA”", preview.Lines[4].Problem, StringComparison.Ordinal);
        Assert.StartsWith("Dzień w przyszłości", preview.Lines[5].Problem, StringComparison.Ordinal);

        Assert.Equal(3, await service.ApplyAsync(jan.Id, preview));

        var catalog = host.Get<InstrumentCatalog>();
        Assert.Contains((await catalog.GetHistoryAsync(jan.Id, aapl.Id)), p => p is { Close: 205.50m } && p.Date == new DateOnly(2025, 10, 14));
        Assert.Equal(305m, (await catalog.GetAsync(jan.Id, cdr.Id))!.LastPrice);
        Assert.Equal(300m, (await catalog.GetAsync(admin.Id, cdr.Id))!.LastPrice); // u innych bez zmian
    }
}
