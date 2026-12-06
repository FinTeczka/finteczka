using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Notifications;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests;

/// <summary>Powiadomienia e-mail i Pushover (Opis.txt pkt 55).</summary>
public class NotificationServiceTests
{
    private static readonly string Token = new('t', 30);
    private static readonly string UserKey = new('u', 30);

    private static DateTimeOffset Warsaw(int year, int month, int day, int hour) =>
        new(year, month, day, hour, 0, 0, AppClock.ResolveZone().GetUtcOffset(new DateTime(year, month, day, hour, 0, 0)));

    private static async Task<User> RegisterWithMailAsync(TestHost host)
    {
        var jan = await host.RegisterAsync("jan"); // pierwszy - administrator
        await host.Users.UpdateProfileAsync(jan.Id, "Jan", "jan@example.com", "auto");
        await host.Get<MailService>().SaveSettingsAsync(jan.Id,
            new MailSettingsInput("smtp.example.com", 587, true, null, null, "finteczka@example.com", null, "https://finteczka.example.com/"));
        return jan;
    }

    [Fact]
    public async Task Channels_are_checked_on_save_and_a_test_message_goes_through_each_of_them()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Notifications;

        Assert.False((await service.GetSettingsAsync(jan.Id)).AnyChannel);
        await Assert.ThrowsAsync<DomainException>(() => service.SendTestAsync(jan.Id)); // żaden kanał
        await Assert.ThrowsAsync<DomainException>(() => service.SaveSettingsAsync(jan.Id, new NotificationSettings { Pushover = true, PushoverToken = "abc", PushoverUser = UserKey }));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveSettingsAsync(jan.Id, new NotificationSettings { LeadDays = 31 }));
        // E-mail: adres z profilu i skonfigurowana poczta wychodząca.
        var noAddress = await Assert.ThrowsAsync<DomainException>(() => service.SaveSettingsAsync(jan.Id, new NotificationSettings { Email = true }));
        Assert.Contains("z profilu", noAddress.Message, StringComparison.Ordinal);
        await host.Users.UpdateProfileAsync(jan.Id, "Jan", "jan@example.com", "auto");
        var noSmtp = await Assert.ThrowsAsync<DomainException>(() => service.SaveSettingsAsync(jan.Id, new NotificationSettings { Email = true }));
        Assert.Contains("Poczta wychodząca", noSmtp.Message, StringComparison.Ordinal);
        await host.Get<MailService>().SaveSettingsAsync(jan.Id,
            new MailSettingsInput("smtp.example.com", 587, true, null, null, "finteczka@example.com", null, "https://finteczka.example.com/"));

        await service.SaveSettingsAsync(jan.Id, new NotificationSettings { Email = true, Pushover = true, PushoverToken = $" {Token} ", PushoverUser = UserKey });
        Assert.Equal("e-mail i Pushover", await service.SendTestAsync(jan.Id));
        var mail = Assert.Single(host.Mail.Sent);
        Assert.Equal(("jan@example.com", "FinTeczka - powiadomienie próbne"), (mail.ToAddress, mail.Subject));
        Assert.Contains("https://finteczka.example.com", mail.Body, StringComparison.Ordinal);
        var push = Assert.Single(host.Pushover.Sent);
        Assert.Equal((Token, UserKey, "FinTeczka - powiadomienie próbne", "https://finteczka.example.com"), (push.Token, push.User, push.Title, push.Url));

        // Odmowa Pushover (np. zły token) - powód w komunikacie.
        host.Pushover.Failure = new PushoverRejectedException("application token is invalid");
        var rejected = await Assert.ThrowsAsync<DomainException>(() => service.SendTestAsync(jan.Id));
        Assert.Contains("application token is invalid", rejected.Message, StringComparison.Ordinal);

        // Ustawienia zapisane kluczem serwera - czytelne także przy zamkniętych kluczach użytkownika; konto demonstracyjne ich nie zmienia.
        host.Get<UserKeyStore>().Lock(jan.Id);
        Assert.True((await service.GetSettingsAsync(jan.Id)).PushoverReady);
        var anna = await host.RegisterAsync("anna");
        await host.Get<IUserRepository>().PatchAsync(anna.Id, u => u.IsDemo = true);
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SaveSettingsAsync(anna.Id, new NotificationSettings()));
    }

    [Fact]
    public async Task Price_alert_fires_once_at_its_threshold_and_a_day_change_alert_once_a_day()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Notifications;
        var instruments = host.Get<IInstrumentRepository>();
        var aapl = await host.AddInstrumentAsync("AAPL", 110m, "USD", previousClose: 108m);
        async Task QuoteAsync(decimal price, decimal previousClose)
        {
            var stored = (await instruments.GetByIdAsync(aapl.Id))!;
            (stored.LastPrice, stored.PreviousClose, stored.LastPriceTimeUtc) = (price, previousClose, host.Time.GetUtcNow().UtcDateTime);
            await instruments.UpdateAsync(stored);
        }

        await QuoteAsync(110m, 108m);
        await service.SaveSettingsAsync(jan.Id, new NotificationSettings { Pushover = true, PushoverToken = Token, PushoverUser = UserKey });

        // Próg, który kurs już spełnia, to pomyłka; obligacja skarbowa nie ma notowań.
        await Assert.ThrowsAsync<DomainException>(() => service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.Above, 105m));
        await Assert.ThrowsAsync<DomainException>(() => service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.Below, 110m));
        await Assert.ThrowsAsync<DomainException>(() => service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.DayChange, 0m));
        var bond = new Instrument { Symbol = "EDO0934", Name = "EDO0934", Type = InstrumentType.TreasuryBond, Currency = "PLN" };
        await instruments.AddAsync(bond);
        await Assert.ThrowsAsync<DomainException>(() => service.AddAlertAsync(jan.Id, bond.Id, PriceAlertKind.Above, 200m));

        var above = await service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.Above, 120m);
        await service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.Below, 100m);
        await service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.DayChange, 1.5m);
        await Assert.ThrowsAsync<DomainException>(() => service.AddAlertAsync(jan.Id, aapl.Id, PriceAlertKind.Above, 120m)); // drugi taki sam
        Assert.Equal(["kurs ≥ 120,00 USD", "kurs ≤ 100,00 USD", "zmiana dzienna ≥ 1,5%"], (await service.GetAlertsAsync(jan.Id)).Select(a => a.Condition));

        // Zmiana dzienna +1,85% - raz dziennie; progi jeszcze nie.
        Assert.Equal(1, await service.DispatchAsync());
        var change = Assert.Single(host.Pushover.Sent);
        Assert.Equal(("FinTeczka - alert cenowy", "AAPL: kurs 110,00 USD, zmiana dzienna +1,85% (próg 1,5%)"), (change.Title, change.Message));
        Assert.Equal(0, await service.DispatchAsync());

        // Kurs 121 - alert „powyżej” działa raz i czeka na ponowne włączenie.
        await QuoteAsync(121m, 120.5m);
        Assert.Equal(1, await service.DispatchAsync());
        Assert.Equal("AAPL: kurs 121,00 USD - na progu 120,00 albo wyżej", host.Pushover.Sent[^1].Message);
        Assert.Equal(0, await service.DispatchAsync());
        Assert.False((await service.GetAlertsAsync(jan.Id)).Single(a => a.Alert.Id == above.Id).Armed);
        await service.RearmAlertAsync(jan.Id, above.Id);
        Assert.Equal(1, await service.DispatchAsync());

        // Następnego dnia rano kurs jest jeszcze wczorajszy - zmiana dzienna nie wraca; dopiero z nowym notowaniem. Alerty idą też nocą.
        host.Time.SetUtcNow(Warsaw(2025, 10, 16, 3));
        await QuoteAsync(121m, 118m);
        var stale = (await instruments.GetByIdAsync(aapl.Id))!;
        stale.LastPriceTimeUtc = Warsaw(2025, 10, 15, 22).UtcDateTime;
        await instruments.UpdateAsync(stale);
        Assert.Equal(0, await service.DispatchAsync());
        await QuoteAsync(121m, 118m);
        Assert.Equal(1, await service.DispatchAsync());
        Assert.Equal("AAPL: kurs 121,00 USD, zmiana dzienna +2,54% (próg 1,5%)", host.Pushover.Sent[^1].Message);

        // Wyłączone alerty cenowe i usunięty alert.
        await service.DeleteAlertAsync(jan.Id, above.Id);
        Assert.Equal(2, (await service.GetAlertsAsync(jan.Id)).Count);
        await service.SaveSettingsAsync(jan.Id, (await service.GetSettingsAsync(jan.Id)) with { PriceAlerts = false });
        await QuoteAsync(90m, 121m);
        Assert.Equal(0, await service.DispatchAsync());
    }

    [Fact]
    public async Task Deadlines_are_planned_while_the_keys_are_open_and_sent_in_the_background_on_their_day()
    {
        using var host = new TestHost(); // 15.10.2025, 12:00 w Warszawie
        var jan = await RegisterWithMailAsync(host);
        var service = host.Notifications;

        // Mieszkanie: przegląd gazowy do 25.10, polisa do 20.10, ryczałt za wrzesień do 20.10; obligacje 3-miesięczne z wykupem 01.11.
        var flat = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Mieszkanie", EstateKind.Apartment, IsRented: true));
        await host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(flat.Id, InspectionKind.Gas, new DateOnly(2024, 10, 25), 12));
        await host.Estates.SaveInsuranceAsync(jan.Id, null, new InsuranceInput(flat.Id, "TU Przykład", new DateOnly(2024, 10, 21), new DateOnly(2025, 10, 20)));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 10), EstateEntryKind.Income, 3_000m));
        var account = await host.CreateAccountAsync(jan.Id, "Obligacje", BrokerKind.TreasuryBonds);
        await host.DepositAsync(jan.Id, account, 2_000m, new DateTime(2025, 7, 30));
        await host.Bonds.SaveSeriesAsync(jan.Id, new TreasuryBondSeries { Series = "OTS1125", FirstPeriodRate = 3.00m });
        await host.Bonds.PurchaseAsync(jan.Id, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "OTS1125", Quantity = 10, PurchaseDate = new DateOnly(2025, 8, 1) });

        // Zapis ustawień przygotowuje plan (klucze otwarte); dalej wysyłka działa bez kluczy użytkownika - jak zadanie w tle po wylogowaniu.
        await service.SaveSettingsAsync(jan.Id, new NotificationSettings { Email = true, MonthlySummary = true, LeadDays = 7 });
        host.Get<UserKeyStore>().Lock(jan.Id);

        // 15.10: tydzień przed 20.10 już minął - polisa i ryczałt jedną wiadomością.
        Assert.Equal(2, await service.DispatchAsync());
        var first = Assert.Single(host.Mail.Sent);
        Assert.Equal(("jan@example.com", "FinTeczka - terminy (2)"), (first.ToAddress, first.Subject));
        Assert.Contains("- Koniec ubezpieczenia (Mieszkanie) - do 20.10.2025", first.Body, StringComparison.Ordinal);
        Assert.Contains("- Ryczałt od najmu za wrzesień 2025 (Mieszkanie) - do 20.10.2025: 255 zł", first.Body, StringComparison.Ordinal);
        Assert.Contains($"https://finteczka.example.com/estates/{flat.Id}", first.Body, StringComparison.Ordinal);
        Assert.Equal(0, await service.DispatchAsync()); // to samo zdarzenie tylko raz

        // 18.10: tydzień przed przeglądem.
        host.Time.SetUtcNow(Warsaw(2025, 10, 18, 12));
        Assert.Equal(1, await service.DispatchAsync());
        Assert.Equal(("FinTeczka - termin", true), (host.Mail.Sent[^1].Subject,
            host.Mail.Sent[^1].Body.StartsWith("Przegląd: Instalacja gazowa (Mieszkanie) - do 25.10.2025", StringComparison.Ordinal)));

        // 20.10: dzień terminu polisy i ryczałtu.
        host.Time.SetUtcNow(Warsaw(2025, 10, 20, 12));
        Assert.Equal(2, await service.DispatchAsync());
        Assert.Contains("Ryczałt od najmu za wrzesień 2025 (Mieszkanie) - termin 20.10.2025: 255 zł", host.Mail.Sent[^1].Body, StringComparison.Ordinal);

        // 25.10 w nocy nic nie wychodzi; rano - dzień przeglądu i tydzień przed wykupem obligacji (różne strony - odnośnik do aplikacji).
        host.Time.SetUtcNow(Warsaw(2025, 10, 25, 2));
        Assert.Equal(0, await service.DispatchAsync());
        host.Time.SetUtcNow(Warsaw(2025, 10, 25, 9));
        Assert.Equal(2, await service.DispatchAsync());
        var morning = host.Mail.Sent[^1].Body;
        Assert.Contains("- Przegląd: Instalacja gazowa (Mieszkanie) - termin 25.10.2025", morning, StringComparison.Ordinal);
        Assert.Contains("- Wykup obligacji OTS1125 - do 01.11.2025 (10 szt.)", morning, StringComparison.Ordinal);
        Assert.Contains("\n\nhttps://finteczka.example.com\n", morning, StringComparison.Ordinal);

        // 1.11: dzień wykupu i osobno podsumowanie października - ze stanu z 15.10, kiedy klucze były otwarte.
        host.Time.SetUtcNow(Warsaw(2025, 11, 1, 9));
        Assert.Equal(2, await service.DispatchAsync());
        Assert.Equal(["FinTeczka - termin", "FinTeczka - podsumowanie miesiąca"], host.Mail.Sent.TakeLast(2).Select(m => m.Subject));
        Assert.StartsWith("Wykup obligacji OTS1125 - termin 01.11.2025 (10 szt.)\n", host.Mail.Sent[^2].Body, StringComparison.Ordinal);
        Assert.StartsWith("Podsumowanie miesiąca: październik 2025 - portfel ", host.Mail.Sent[^1].Body, StringComparison.Ordinal);
        Assert.Contains("; stan z 15.10.2025\n", host.Mail.Sent[^1].Body, StringComparison.Ordinal);
        Assert.Equal(0, await service.DispatchAsync());
    }

    [Fact]
    public async Task A_plan_rebuilt_after_midnight_keeps_the_due_month_summary_and_the_redemption_day()
    {
        using var host = new TestHost();
        var jan = await RegisterWithMailAsync(host);
        var service = host.Notifications;
        var account = await host.CreateAccountAsync(jan.Id, "Obligacje", BrokerKind.TreasuryBonds);
        await host.DepositAsync(jan.Id, account, 2_000m, new DateTime(2025, 7, 30));
        await host.Bonds.SaveSeriesAsync(jan.Id, new TreasuryBondSeries { Series = "OTS1125", FirstPeriodRate = 3.00m });
        await host.Bonds.PurchaseAsync(jan.Id, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "OTS1125", Quantity = 10, PurchaseDate = new DateOnly(2025, 8, 1) });
        await service.SaveSettingsAsync(jan.Id, new NotificationSettings
        {
            Email = true, MonthlySummary = true, LeadDays = 0, EstateDeadlines = false, RentalTax = false, TaxReturn = false,
        });

        // Zadanie w tle przebudowuje plan tuż po północy 1.11 (klucze otwarte): nowy plan ma już podsumowanie listopada, a seria jest wykupiona -
        // należne pozycje starego planu zostają do porannej wysyłki.
        host.Time.SetUtcNow(Warsaw(2025, 11, 1, 0).AddMinutes(30));
        Assert.Equal(1, await service.RefreshActivePlansAsync());
        host.Time.SetUtcNow(Warsaw(2025, 11, 1, 9));
        Assert.Equal(2, await service.DispatchAsync());
        Assert.Equal(["FinTeczka - termin", "FinTeczka - podsumowanie miesiąca"], host.Mail.Sent.TakeLast(2).Select(m => m.Subject));
        Assert.StartsWith("Podsumowanie miesiąca: październik 2025", host.Mail.Sent[^1].Body, StringComparison.Ordinal);

        // Wysłane nie wracają przy kolejnych przebudowach.
        Assert.Equal(1, await service.RefreshActivePlansAsync());
        Assert.Equal(0, await service.DispatchAsync());
    }

    [Fact]
    public async Task Plan_follows_the_data_and_the_chosen_kinds_and_a_summary_carries_the_month_result()
    {
        using var host = new TestHost();
        var jan = await RegisterWithMailAsync(host);
        var service = host.Notifications;
        var flat = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Mieszkanie", EstateKind.Apartment, IsRented: true));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 10), EstateEntryKind.Income, 3_000m));
        var account = await host.CreateAccountAsync(jan.Id, "Główne");
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 1));
        await host.DepositAsync(jan.Id, account, 1_000m, new DateTime(2025, 10, 3));

        // Tylko podsumowanie miesiąca: wysyłka 1.11 ze stanu z 15.10 - portfel 11 000 zł, wynik bez wpłaty 1 000 zł to 0 zł.
        await service.SaveSettingsAsync(jan.Id, new NotificationSettings { Email = true, MonthlySummary = true, EstateDeadlines = false, RentalTax = false, TaxReturn = false });
        Assert.Equal(0, await service.DispatchAsync());
        host.Time.SetUtcNow(Warsaw(2025, 11, 1, 9));
        Assert.Equal(1, await service.DispatchAsync());
        Assert.StartsWith("Podsumowanie miesiąca: październik 2025 - portfel 11 000 zł, wynik w miesiącu 0 zł (+0,00%); stan z 15.10.2025\n", host.Mail.Sent[^1].Body,
            StringComparison.Ordinal);

        // Ryczałt włączony później: plan odświeża zadanie w tle dla użytkowników z czytelnymi danymi; oznaczenie wpłaty zdejmuje termin z planu.
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 10, 10), EstateEntryKind.Income, 3_000m));
        await service.SaveSettingsAsync(jan.Id, (await service.GetSettingsAsync(jan.Id)) with { RentalTax = true, MonthlySummary = false, WithoutAmounts = true });
        // Wrzesień (termin 20.10) jest już po terminie - jedno powiadomienie; treść bez kwot to sama informacja o terminie.
        Assert.Equal(1, await service.DispatchAsync());
        Assert.StartsWith("Ryczałt od najmu za wrzesień 2025 (Mieszkanie) - po terminie od 20.10.2025\n", host.Mail.Sent[^1].Body, StringComparison.Ordinal);
        // Październik: tydzień przed terminem 20.11.
        host.Time.SetUtcNow(Warsaw(2025, 11, 13, 9));
        Assert.Equal(1, await service.DispatchAsync());
        Assert.StartsWith("Ryczałt od najmu za październik 2025 (Mieszkanie) - do 20.11.2025\n", host.Mail.Sent[^1].Body, StringComparison.Ordinal);
        await host.Estates.SetRentalTaxPaidAsync(jan.Id, "2025-10", true);
        Assert.Equal(1, await service.RefreshActivePlansAsync());
        host.Time.SetUtcNow(Warsaw(2025, 11, 20, 9));
        Assert.Equal(0, await service.DispatchAsync());

        // Bez kanału nic nie wychodzi i plan jest pusty.
        await service.SaveSettingsAsync(jan.Id, (await service.GetSettingsAsync(jan.Id)) with { Email = false });
        Assert.Equal("[]", await host.Settings.GetUserSettingAsync(jan.Id, FinTeczka.Domain.Settings.SettingKeys.NotifyPlan));
    }
}
