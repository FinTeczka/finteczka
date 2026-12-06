using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Znaczniki w menu przy stronach z ostrzeżeniem: podatek od spadków USA ponad próg, awaria źródła danych u administratora, stałe obciążenia
/// spoza prowadzonej listy.
/// </summary>
public class MenuAttentionServiceTests
{
    [Fact]
    public async Task Taxes_get_a_marker_when_us_assets_exceed_the_estate_tax_threshold_and_settings_when_a_data_source_is_down_for_the_admin()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy użytkownik - administrator
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<MenuAttentionService>();
        Assert.Empty(await service.GetAsync(jan.Id, jan.Id));

        var account = await host.CreateAccountAsync(jan.Id, "IBKR", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "USD");
        var foo = await host.AddInstrumentAsync("FOO", 500m, "USD");
        foo.Country = "US";
        await host.Get<IInstrumentRepository>().UpdateAsync(foo);
        var day = new DateTime(2025, 10, 1);
        await host.DepositAsync(jan.Id, account, 100_000m, day, "USD");
        await host.TradeAsync(jan.Id, account, foo, TransactionType.Buy, 130, 500m, day, cashCurrency: "USD"); // 65 000 USD

        Assert.Empty(await service.GetAsync(jan.Id, jan.Id)); // z pamięci - kilka minut bez liczenia od nowa
        var marker = Assert.Single(await service.GetAsync(jan.Id, jan.Id, refresh: true));
        Assert.Equal("taxes", marker.Href);
        Assert.Matches(@"65\D?000 USD", marker.Reason); // separator tysięcy według kultury (w aplikacji pl-PL)

        // Awaria źródła dłuższa niż próg powiadomień (domyślnie 6 h) - znacznik w Ustawieniach tylko u administratora.
        var monitor = host.Get<DataSourceMonitor>();
        await monitor.RecordFailureAsync(DataSource.Quotes, "Yahoo Finance", "HTTP 503");
        host.Time.Advance(TimeSpan.FromHours(7));
        await monitor.RecordFailureAsync(DataSource.Quotes, "Yahoo Finance", "HTTP 503");
        Assert.Contains(await service.GetAsync(admin.Id, admin.Id, refresh: true), m => m.Href == "settings" && m.Reason.Contains("Yahoo", StringComparison.Ordinal));
        Assert.DoesNotContain(await service.GetAsync(jan.Id, jan.Id, refresh: true), m => m.Href == "settings");
    }

    [Fact]
    public async Task Expenses_get_a_marker_when_recurring_charges_appear_outside_the_users_list()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<MenuAttentionService>();
        var charges = host.Get<RecurringChargeService>();
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", BankKind.Other, "PLN", null));
        async Task MonthlyAsync(DateOnly from, string description, decimal amount)
        {
            for (var i = 0; from.AddMonths(i) <= TestHost.Today; i++)
            {
                await host.Bank.SaveManualTransactionAsync(jan.Id, null,
                    new ManualBankTransactionInput(account.Id, from.AddMonths(i), -amount, BankTransactionKind.Expense, description));
            }
        }

        async Task<string?> MarkerAsync() =>
            (await service.GetAsync(jan.Id, jan.Id, refresh: true)).SingleOrDefault(m => m.Href == "expenses" && m.Reason.StartsWith("Stałe obciążenia", StringComparison.Ordinal))?.Reason;

        // Bez prowadzonej listy czerwona teczka bierze obciążenia wykryte samoczynnie - nie ma o czym przypominać.
        await MonthlyAsync(new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        Assert.Null(await MarkerAsync());
        Assert.Equal(1, await charges.DetectAsync(jan.Id));
        Assert.Null(await MarkerAsync());

        // Lista prowadzona rośnie tylko po „Wykryj”: dwie nowe usługi w operacjach dają znacznik przy Wydatkach z ich liczbą.
        await MonthlyAsync(new DateOnly(2025, 6, 9), "Klub sportowy karnet", 120m);
        await MonthlyAsync(new DateOnly(2025, 7, 11), "Gazeta cyfrowa", 19m);
        Assert.Equal("Stałe obciążenia spoza listy: 2 - zakładka „Stałe obciążenia”", await MarkerAsync());

        // Dopisana pozycja i pozycja usunięta jako „to nie jest stałe obciążenie” przestają się liczyć - znacznik znika.
        Assert.Equal(2, await charges.DetectAsync(jan.Id));
        Assert.Null(await MarkerAsync());
        var newspaper = (await charges.GetAsync(jan.Id)).Items.Single(i => i.Name == "Gazeta cyfrowa");
        await charges.DeleteAsync(jan.Id, newspaper.Id);
        Assert.Null(await MarkerAsync());

        // Wydatki są prywatne: oglądający cudzy portfel widzi znacznik tylko dla własnej listy.
        var ola = await host.RegisterAsync("ola");
        Assert.DoesNotContain(await service.GetAsync(ola.Id, jan.Id, refresh: true), m => m.Href == "expenses");
    }
}
