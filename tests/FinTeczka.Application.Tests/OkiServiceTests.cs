using FinTeczka.Application.Notifications;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Szacunek podatku od wartości aktywów OKI (Opis.txt pkt 80).</summary>
public class OkiServiceTests
{
    [Fact]
    public async Task Estimate_averages_daily_values_of_oki_accounts_from_their_opening()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var oki = await host.CreateAccountAsync(jan.Id, "OKI", BrokerKind.Xtb, AccountWrapper.Oki);
        await host.DepositAsync(jan.Id, oki, 150_000m, new DateTime(2025, 10, 1));
        var standard = await host.CreateAccountAsync(jan.Id, "Zwykłe");
        await host.DepositAsync(jan.Id, standard, 500_000m, new DateTime(2025, 1, 2)); // poza OKI - nie liczy się

        var estimate = (await host.Get<OkiService>().GetEstimateAsync(jan.Id, jan.Id))!;

        var account = Assert.Single(estimate.Accounts);
        Assert.Equal((15, 150_000m), (account.Days, account.Averages[1])); // złotówki na rachunku maklerskim - grupa krajowa, od 1.10
        Assert.Equal((50_000m, 425m), (estimate.Result.TaxBase, estimate.Result.Tax));
        Assert.Contains(estimate.Warnings, w => w.Contains("od 1.01.2027", StringComparison.Ordinal));
        Assert.Empty((await host.Get<OkiService>().GetEstimateAsync(jan.Id, jan.Id, 2024))!.Accounts); // rok przed otwarciem rachunku
    }

    [Fact]
    public async Task Closed_oki_account_counts_days_only_until_its_closure()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var oki = await host.CreateAccountAsync(jan.Id, "OKI", BrokerKind.Xtb, AccountWrapper.Oki);
        await host.DepositAsync(jan.Id, oki, 150_000m, new DateTime(2025, 10, 1));
        await host.CashAsync(jan.Id, oki, Domain.Transactions.TransactionType.Withdrawal, 150_000m, new DateTime(2025, 10, 10));
        await host.Accounts.SetArchivedAsync(jan.Id, oki.Id, true);

        var closed = Assert.Single((await host.Get<OkiService>().GetEstimateAsync(jan.Id, jan.Id))!.Accounts);
        await host.Accounts.SetArchivedAsync(jan.Id, oki.Id, false);
        var open = Assert.Single((await host.Get<OkiService>().GetEstimateAsync(jan.Id, jan.Id))!.Accounts);

        // Zlikwidowane: 1-10 października (do wypłaty), czynne: do dziś - dni z zerową wartością zaniżały średnią.
        Assert.Equal((10, 15), (closed.Days, open.Days));
        Assert.True(closed.Averages[1] > open.Averages[1]);
    }

    [Fact]
    public async Task Without_oki_account_there_is_no_estimate()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.CreateAccountAsync(jan.Id, "Zwykłe");
        Assert.Null(await host.Get<OkiService>().GetEstimateAsync(jan.Id, jan.Id));
    }

    [Fact]
    public async Task Bank_oki_with_deposit_enters_savings_group_and_manual_instrument_override_reclassifies_fund()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var bank = host.Get<BankService>();
        var wealth = host.Get<NetWorthService>();
        var oki = host.Get<OkiService>();

        // Bankowe OKI z lokatą 40 000 zł (ponad 25 000 zł zwolnienia oszczędnościowego → podstawa 15 000 zł).
        var bankAccount = await bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("OKI Bank", BankKind.PkoBp, "PLN", null));
        await bank.SetOkiAccountAsync(jan.Id, bankAccount.Id, true);
        await wealth.SetBankBalanceAsync(jan.Id, bankAccount.Id, new BalanceAnchor(new DateOnly(2025, 10, 1), 0m));
        await bank.SaveDepositAsync(jan.Id, null, new BankDepositInput(bankAccount.Id, "Lokata OKI", 40_000m, new DateOnly(2025, 10, 1), new DateOnly(2026, 4, 1), 5m));

        // Rachunek maklerski OKI z funduszem PLN bez składu (domyślnie Bez zwolnienia → ręcznie SRI 1 = Oszczędnościowe albo Krajowe).
        var brokerOki = await host.CreateAccountAsync(jan.Id, "DM OKI", BrokerKind.Bossa, AccountWrapper.Oki);
        var fund = await host.AddInstrumentAsync("SRI1.WA", 100m, "PLN", "ETF", "WSE", name: "Fundusz SRI 1");
        await host.DepositAsync(jan.Id, brokerOki, 10_000m, new DateTime(2025, 10, 1));
        await host.TradeAsync(jan.Id, brokerOki, fund, TransactionType.Buy, 100m, 100m, new DateTime(2025, 10, 1));

        var before = (await oki.GetEstimateAsync(jan.Id, jan.Id, 2025))!;
        Assert.Equal(2, before.Accounts.Count);
        var bankRow = Assert.Single(before.Accounts, a => a.IsBankAccount);
        Assert.Equal(40_000m, bankRow.Averages[0]); // grupa Oszczędnościowe (do 25 000 zł)
        Assert.Single(before.InstrumentRows, r => r.InstrumentId == fund.Id && r.EffectiveGroup == OkiAssetGroup.Other);

        // Ręczne przypisanie funduszu jako OKI do 100 000 zł (inwestycyjne) zdejmuje go z grupy bez zwolnienia.
        await oki.SetInstrumentGroupAsync(jan.Id, fund.Id, OkiAssetGroup.Domestic);
        var after = (await oki.GetEstimateAsync(jan.Id, jan.Id, 2025))!;
        Assert.Single(after.InstrumentRows, r => r.InstrumentId == fund.Id && r.ManualGroup == OkiAssetGroup.Domestic && r.EffectiveGroup == OkiAssetGroup.Domestic);
        Assert.True(after.Result.TaxBase < before.Result.TaxBase);
        Assert.DoesNotContain(after.Warnings, w => w.Contains("SRI1.WA", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Foreign_currency_bank_oki_without_any_rate_stays_out_of_the_average_with_a_warning()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var bank = host.Get<BankService>();
        var wealth = host.Get<NetWorthService>();
        // Konto w euro i konto w walucie, której „NBP” w testach nie podaje (ani w tabeli z dnia, ani w bieżącej).
        var eur = await bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("OKI euro", BankKind.PkoBp, "EUR", null));
        var huf = await bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("OKI forinty", BankKind.PkoBp, "HUF", null));
        foreach (var account in new[] { eur, huf })
        {
            await bank.SetOkiAccountAsync(jan.Id, account.Id, true);
            await wealth.SetBankBalanceAsync(jan.Id, account.Id, new BalanceAnchor(new DateOnly(2025, 10, 1), 10_000m));
        }

        var estimate = (await host.Get<OkiService>().GetEstimateAsync(jan.Id, jan.Id, 2025))!;

        // Euro po kursie 4,30 w grupie bez zwolnienia (rachunek walutowy); forinty poza średnią z uwagą - nie po kursie 1.
        var row = Assert.Single(estimate.Accounts);
        Assert.Equal((eur.Id, 43_000m), (row.AccountId, row.Averages[(int)OkiAssetGroup.Other]));
        Assert.Single(estimate.Warnings, w => w.Contains("OKI forinty", StringComparison.Ordinal) && w.Contains("brak kursu HUF", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Manual_oki_group_of_a_merged_duplicate_passes_to_the_target_instrument()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var oki = host.Get<OkiService>();
        var target = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE", name: "CD Projekt");
        var duplicate = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt (ręcznie)", Currency = "PLN", Country = "PL" });
        await oki.SetInstrumentGroupAsync(jan.Id, duplicate.Id, OkiAssetGroup.Other);

        await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);

        // Ustawień Jana scalanie administratora nie przepisuje - odczyt podmienia identyfikator duplikatu na walor docelowy.
        Assert.Equal([(target.Id, OkiAssetGroup.Other)], (await oki.GetInstrumentGroupsAsync(jan.Id)).Select(g => (g.Key, g.Value)));
    }

    [Fact]
    public async Task Calendar_and_notifications_remind_about_oki_zr_before_may_31_even_without_sales()
    {
        using var host = new TestHost();
        // 24 maja 2028, 10:00 czasu polskiego — 7 dni przed terminem OKI-ZR za 2027 r. (31.05.2028).
        var zone = FinTeczka.Application.Common.AppClock.ResolveZone();
        var now = new DateTimeOffset(2028, 5, 24, 10, 0, 0, zone.GetUtcOffset(new DateTime(2028, 5, 24, 10, 0, 0)));
        host.Time.SetUtcNow(now.ToUniversalTime());

        var jan = await host.RegisterAsync("jan");
        await host.Users.UpdateProfileAsync(jan.Id, "Jan", "jan@example.com", "auto");
        await host.Get<MailService>().SaveSettingsAsync(jan.Id,
            new MailSettingsInput("smtp.example.com", 587, true, null, null, "finteczka@example.com", null, "https://finteczka.example.com/"));

        var brokerOki = await host.CreateAccountAsync(jan.Id, "OKI", BrokerKind.Xtb, AccountWrapper.Oki);
        await host.DepositAsync(jan.Id, brokerOki, 150_000m, new DateTime(2027, 1, 2));

        // Kalendarz zawiera termin OKI-ZR na 31.05.2028.
        var agenda = await host.Get<AgendaService>().GetAsync(jan.Id, jan.Id, new DateOnly(2028, 5, 1), new DateOnly(2028, 6, 1));
        Assert.Contains(agenda, i => i.Date == new DateOnly(2028, 5, 31) && i.Title.Contains("OKI-ZR za 2027", StringComparison.Ordinal));

        // Powiadomienie e-mail + Pushover wychodzi z 7-dniowym wyprzedzeniem (24.05.2028) z kwotą szacowanego podatku (425 zł).
        var token = new string('t', 30);
        var userKey = new string('u', 30);
        await host.Notifications.SaveSettingsAsync(jan.Id, new NotificationSettings
        {
            Email = true,
            Pushover = true,
            PushoverToken = token,
            PushoverUser = userKey,
            TaxReturn = true,
            LeadDays = 7,
        });
        await host.Notifications.RefreshPlanAsync(jan.Id);
        var sent = await host.Notifications.DispatchAsync();

        Assert.True(sent > 0);
        Assert.Contains(host.Pushover.Sent, p => p.Message.Contains("OKI-ZR", StringComparison.Ordinal) && p.Message.Contains("425 zł", StringComparison.Ordinal));
        Assert.Contains(host.Mail.Sent, m => m.Body.Contains("OKI-ZR", StringComparison.Ordinal) && m.Body.Contains("425 zł", StringComparison.Ordinal));
    }
}
