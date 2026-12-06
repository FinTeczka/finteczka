using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Opis.txt pkt 37: obligacje poza portfelem (np. kupione dla dzieci) - do wglądu z etykietą, ale bez udziału w wartości, wynikach i wskaźnikach
/// portfela, przy niezmienionej gotówce na rachunku (w szacunku podatku - jak w PIT-38).
/// </summary>
public sealed class OutsidePortfolioTests
{
    private static readonly DateOnly PurchaseDate = new(2024, 9, 10);

    private static async Task<Transaction> BuyAsync(TestHost host, Guid userId, BrokerAccount account, int quantity, bool outside = false, string? label = null,
        DateOnly? date = null) =>
        (await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "COI0928", Quantity = quantity, PurchaseDate = date ?? PurchaseDate, OutsidePortfolio = outside, HolderLabel = label,
        })).Value;

    /// <summary>Właściciel bez obligacji dziecka: te same własne obligacje, a 500 zł z dnia zakupu dla dziecka - po prostu wypłacone.</summary>
    private static async Task<(TestHost Host, Guid UserId, BrokerAccount Account)> BaselineAsync()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        await BuyAsync(host, userId, account, 10);
        await host.CashAsync(userId, account, TransactionType.Withdrawal, 500m, PurchaseDate.ToDateTime(TimeOnly.MinValue));
        return (host, userId, account);
    }

    [Fact]
    public async Task Bonds_bought_for_a_child_stay_visible_with_a_label_but_do_not_count_in_the_portfolio_value_flows_income_performance_or_tax()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        using var disposeHost = host;
        await BuyAsync(host, userId, account, 10);
        var child = await BuyAsync(host, userId, account, 5, outside: true, label: "  Zosia  ");
        Assert.Equal(1, await host.Bonds.BookCouponsAsync(userId)); // kupon za 1. rok zbiorczo dla 15 obligacji: 93 zł, podatek 17,67 zł

        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        // W portfelu tylko obligacje właściciela, a gotówka bez zmian: 2000 - 1000 - 500 + kupon netto 75,33 zł.
        var mine = Assert.Single(snapshot.Holdings);
        Assert.Equal((10m, 1004.40m), (mine.Quantity, mine.ValuePln));
        Assert.Equal(575.33m, snapshot.CashPln);
        Assert.Equal(1004.40m + 575.33m, snapshot.TotalPln);
        // Zakup dla dziecka to wypłata z portfela, a część kuponu dziecka (1/3: 31 zł - 5,89 zł podatku) - wpłata.
        Assert.Equal(2000m - 500m + 25.11m, snapshot.NetDepositsPln);
        Assert.Equal(50.22m, snapshot.InterestPln); // kupon tylko od 10 obligacji właściciela
        // Do wglądu: partia dziecka z etykietą (bez zbędnych odstępów) i własną wyceną.
        var outside = Assert.Single(snapshot.OutsideLots);
        Assert.Equal((child.Id, "Zosia", 5m, 502.20m, 500m), (outside.TransactionId, outside.Label, outside.Quantity, outside.ValuePln, outside.CostPln));
        var lots = await host.Bonds.GetHoldingsAsync(userId, userId);
        Assert.Equal(("Zosia", BondHoldingView.MyHolder), (lots.Single(l => l.OutsidePortfolio).Holder, lots.Single(l => !l.OutsidePortfolio).Holder));

        // Wartość w czasie i przepływy (podstawa TWR i XIRR) oraz szacunek podatku - jak u właściciela, który obligacji dziecka nie kupował.
        var (baseline, baseUser, baseAccount) = await BaselineAsync();
        using var disposeBaseline = baseline;
        Assert.Equal(1, await baseline.Bonds.BookCouponsAsync(baseUser));
        await baseline.CashAsync(baseUser, baseAccount, TransactionType.Deposit, 25.11m, new DateTime(2025, 9, 10));
        static IEnumerable<(DateOnly, decimal, decimal, decimal)> Days(IReadOnlyList<DailyValue> history) =>
            history.Select(d => (d.Date, d.Value, d.NetFlow, d.CashValue));
        Assert.Equal(Days(await baseline.Performance.GetHistoryAsync(baseUser, baseUser, null)), Days(await host.Performance.GetHistoryAsync(userId, userId, null)));

        // Zasada 3% i porównanie z alternatywami (Opis.txt pkt 42, 44, 47) - także bez obligacji dziecka.
        var (analytics, baseAnalytics) = (host.Get<PortfolioAnalyticsService>(), baseline.Get<PortfolioAnalyticsService>());
        await analytics.SaveExpensePlanAsync(userId, new ExpensePlan(2025, 1000m));
        await baseAnalytics.SaveExpensePlanAsync(baseUser, new ExpensePlan(2025, 1000m));
        var request = new PerformanceRequest { ViewerId = userId, OwnerId = userId };
        var baseRequest = new PerformanceRequest { ViewerId = baseUser, OwnerId = baseUser };
        var withdrawal = (await analytics.GetWithdrawalRuleAsync(request)).Report!;
        var baseWithdrawal = (await baseAnalytics.GetWithdrawalRuleAsync(baseRequest)).Report!;
        Assert.Equal(baseWithdrawal.Series, withdrawal.Series);
        Assert.Equal(baseWithdrawal.PortfolioValue, withdrawal.PortfolioValue);
        var comparison = await analytics.CompareAsync(request);
        var baseComparison = await baseAnalytics.CompareAsync(baseRequest);
        Assert.Equal((baseComparison.PortfolioEndValue, baseComparison.PortfolioXirr), (comparison.PortfolioEndValue, comparison.PortfolioXirr));
        Assert.Equal(baseComparison.Alternatives.Select(a => (a.Name, a.EndValue)), comparison.Alternatives.Select(a => (a.Name, a.EndValue)));

        // Powrót do portfela: wszystko liczy się jak zwykle, etykieta znika.
        await host.Transactions.SetOutsidePortfolioAsync(userId, child.Id, false, "Zosia");
        snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        Assert.Equal((15m, 2000m, 75.33m), (Assert.Single(snapshot.Holdings).Quantity, snapshot.NetDepositsPln, snapshot.InterestPln));
        Assert.Empty(snapshot.OutsideLots);
        Assert.Null((await host.Get<ITransactionRepository>().GetByIdAsync(child.Id))!.HolderLabel);
    }

    [Fact]
    public async Task Corporate_bonds_outside_the_portfolio_count_in_the_tax_estimate_like_in_pit38_but_not_in_the_portfolio_value()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Dom maklerski");
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var bond = await host.AddInstrumentAsync("KGH0730.WA", 1_000m, "PLN", exchange: "WSE");
        bond.Type = Domain.Instruments.InstrumentType.Bond;
        await host.Get<IInstrumentRepository>().UpdateAsync(bond);
        var child = await host.TradeAsync(user.Id, account, bond, TransactionType.Buy, 2, 900m, new DateTime(2025, 2, 3));
        await host.TradeAsync(user.Id, account, bond, TransactionType.Buy, 2, 950m, new DateTime(2025, 2, 4));
        await host.Transactions.SetOutsidePortfolioAsync(user.Id, child.Id, true, "Zosia");
        await host.TradeAsync(user.Id, account, bond, TransactionType.Sell, 1, 1_000m, new DateTime(2025, 6, 2)); // FIFO: z partii dziecka

        // Wartość portfela - bez partii dziecka.
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(2m, Assert.Single(snapshot.Holdings).Quantity);
        Assert.Equal(1m, Assert.Single(snapshot.OutsideLots).Quantity);
    }

    [Fact]
    public async Task Redemption_from_the_childs_row_takes_only_that_lot_and_a_joint_redemption_splits_proceeds_between_the_child_and_the_owner()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        using var disposeHost = host;
        var mine = await BuyAsync(host, userId, account, 10);
        var child = await BuyAsync(host, userId, account, 5, outside: true, label: "Staś");
        var securities = account.SecuritiesAccounts[0].Id;
        var instrumentId = child.InstrumentId!.Value;

        // Wykup z wiersza partii dziecka: więcej, niż ma partia - odmowa zamiast wykupu partii właściciela.
        var tooMany = await Assert.ThrowsAsync<DomainException>(() => host.Bonds.QuoteRedeemAsync(userId, securities, instrumentId, 6, TestHost.Today, child.Id));
        Assert.Contains("Ta partia ma 5", tooMany.Message, StringComparison.Ordinal);
        var redemption = (await host.Bonds.RedeemAsync(userId, account.Id, securities, instrumentId, 5, TestHost.Today, null, child.Id)).Value;
        Assert.Equal(LotKeys.ForAcquisition(child.Id), redemption.LotKey);
        var left = Assert.Single(await host.Bonds.GetHoldingsAsync(userId, userId));
        Assert.Equal((mine.Id, 10m), (left.Lot.OpenTransactionId, left.Quantity));
        // Pieniądze z wykupu partii dziecka to wpłata, nie zysk właściciela.
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        Assert.Equal((0m, 2000m - 500m + redemption.CashEffect), (snapshot.RealizedPln, snapshot.NetDepositsPln));
        Assert.Empty(snapshot.OutsideLots);

        // Wspólny wykup (FIFO, np. w terminie albo z importu) partii dziecka i właściciela: część dziecka - wpłata, reszta - wykup właściciela,
        // z takim samym wynikiem jak bez obligacji dziecka. Dzień przed kuponem narosłe odsetki przewyższają opłatę, więc wykup daje zysk.
        var redemptionDate = new DateOnly(2025, 9, 9);
        var (joint, jointUser, jointAccount) = await BondServiceTests.CreateAsync();
        using var disposeJoint = joint;
        await BuyAsync(joint, jointUser, jointAccount, 10);
        var jointBond = (await BuyAsync(joint, jointUser, jointAccount, 5, outside: true, label: "Staś")).InstrumentId!.Value; // walor tej instancji
        var all = (await joint.Bonds.RedeemAsync(jointUser, jointAccount.Id, jointAccount.SecuritiesAccounts[0].Id, jointBond, 15, redemptionDate, null)).Value;
        var (baseline, baseUser, baseAccount) = await BaselineAsync();
        using var disposeBaseline = baseline;
        var baseBond = Assert.Single(await baseline.Bonds.GetHoldingsAsync(baseUser, baseUser)).Instrument.Id;
        var own = (await baseline.Bonds.RedeemAsync(baseUser, baseAccount.Id, baseAccount.SecuritiesAccounts[0].Id, baseBond, 10, redemptionDate, null)).Value;
        var jointSnapshot = await joint.Portfolio.GetSnapshotAsync(jointUser, jointUser);
        var baseSnapshot = await baseline.Portfolio.GetSnapshotAsync(baseUser, baseUser);
        Assert.True(baseSnapshot.RealizedPln > 0);
        // Kwoty wykupu dzielone według liczby sztuk - z dokładnością do grosza z zaokrągleń (opłata i podatek liczone u PKO od każdej partii).
        Assert.InRange(jointSnapshot.RealizedPln - baseSnapshot.RealizedPln, -0.02m, 0.02m);
        Assert.InRange(jointSnapshot.NetDepositsPln - (2000m - 500m + all.CashEffect - own.CashEffect), -0.02m, 0.02m);
        Assert.Equal(baseSnapshot.TotalPln + all.CashEffect - own.CashEffect, jointSnapshot.TotalPln); // gotówka dziecka czeka na rachunku
        Assert.Empty(jointSnapshot.Warnings);
    }

    [Fact]
    public async Task Coupon_paid_on_the_owners_purchase_anniversary_stays_the_owners_and_the_childs_coupon_on_its_own_anniversary_is_the_childs()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        using var disposeHost = host;
        await BuyAsync(host, userId, account, 10, date: new DateOnly(2024, 9, 3));
        await BuyAsync(host, userId, account, 5, outside: true, label: "Zosia", date: new DateOnly(2024, 9, 20));
        Assert.Equal(2, await host.Bonds.BookCouponsAsync(userId)); // kupony w rocznice zakupów: 3.09 (10 szt.) i 20.09 (5 szt.)

        // Kupon z 3.09 - cały właściciela (partia dziecka ma rocznicę 20.09), kupon z 20.09 - cały dziecka (wpłata).
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        Assert.Equal(62m - 11.78m, snapshot.InterestPln);
        Assert.Equal(2000m - 500m + 31m - 5.89m, snapshot.NetDepositsPln);
    }

    [Fact]
    public async Task Only_bonds_bought_on_an_ordinary_account_can_be_moved_outside_and_the_label_is_sealed_with_the_portfolio_key()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        using var disposeHost = host;
        await host.OpenKeysAsync((await host.Users.GetAsync(userId))!); // szyfrowanie danych użytkownika
        var bond = await BuyAsync(host, userId, account, 5);

        // Akcje - nie.
        var stocks = await host.CreateAccountAsync(userId, "Akcje");
        await host.DepositAsync(userId, stocks, 1000m, new DateTime(2024, 9, 2));
        var share = await host.TradeAsync(userId, stocks, await host.AddInstrumentAsync("CDR.WA", 100m, "PLN"), TransactionType.Buy, 2, 100m,
            new DateTime(2024, 9, 3));
        var notBond = await Assert.ThrowsAsync<DomainException>(() => host.Transactions.SetOutsidePortfolioAsync(userId, share.Id, true, "Zosia"));
        Assert.Contains("tylko zakup", notBond.Message, StringComparison.Ordinal);

        // IKE - zawsze pieniądze właściciela: odmowa także przy zakupie, zanim cokolwiek zostanie zapisane.
        var ike = await host.CreateAccountAsync(userId, "IKE obligacje", BrokerKind.TreasuryBonds, AccountWrapper.Ike);
        await host.DepositAsync(userId, ike, 1000m, new DateTime(2024, 9, 2));
        Assert.Contains("IKE", (await Assert.ThrowsAsync<DomainException>(() => BuyAsync(host, userId, ike, 5, outside: true, label: "Zosia"))).Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(await host.Bonds.GetHoldingsAsync(userId, userId), h => h.Lot.BrokerAccountId == ike.Id);
        var ikeBond = await BuyAsync(host, userId, ike, 5);
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.SetOutsidePortfolioAsync(userId, ikeBond.Id, true, null));
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.SetOutsidePortfolioAsync(userId, bond.Id, true, new string('x', 61)));

        // Etykieta (np. imię i nazwisko dziecka) tylko w zaszyfrowanym pakiecie - jak notatka; flaga jawna (zaszyfrowany pakiet przyjmuje tekst i kwoty).
        await host.Transactions.SetOutsidePortfolioAsync(userId, bond.Id, true, "Zosia Kowalska");
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            var stored = await db.Transactions.AsNoTracking().SingleAsync(t => t.Id == bond.Id);
            Assert.Equal((true, null, true), (stored.OutsidePortfolio, stored.HolderLabel, SealedValue.IsSealed(stored.Sealed)));
        }

        var outside = Assert.Single((await host.Portfolio.GetSnapshotAsync(userId, userId)).OutsideLots);
        Assert.Equal("Zosia Kowalska", outside.Label);
    }

    [Fact]
    public async Task Purchase_from_an_older_export_replacing_a_recreated_lot_keeps_it_outside_the_portfolio_with_its_label()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        const string header = "DATA DYSPOZYCJI;RODZAJ DYSPOZYCJI;KOD OBLIGACJI;NR ZAPISU;SERIA;LICZBA OBLIGACJI;KWOTA OPERACJI;STATUS;UWAGI\n";
        var redemption = header + "2025-06-13;naliczenie wykupu na 2025-06-20;ROS0625;6;20;0;3000;zrealizowana;\n2025-06-13;wykup - odsetki;ROS0625;6;20;0;1000;zrealizowana;\n"
                         + "2025-06-20;podatek;ROS0625;0;;0;-190;zrealizowana;\n2025-06-20;wypłata przelewem;ROS0625;0;;0;-3810;zrealizowana;\n";
        var purchase = header + "2019-06-19;dyspozycja zakupu;ROS0625;50;20;30;3000;zrealizowana;\n2019-06-20;zakup papierów;ROS0625;50;20;30;3000;zrealizowana;\n";
        async Task Import(string csv)
        {
            var owned = await host.Access.GetOwnAccountsAsync(user.Id);
            await host.Import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = user.Id, FileName = "historia.csv", ResolveInstrumentsOnline = false,
                Parsed = await host.Import.ParseAsync("obligacje-skarbowe", [new ImportFile("historia.csv", Encoding.UTF8.GetBytes(csv))]),
                AccountMapping = owned.Count > 0 ? new() { ["osp"] = owned[0].Id } : [],
            });
        }

        // Najpierw wykup (partia odtworzona z dnia zakupu), oznaczona jako obligacje dziecka; potem starszy eksport z samym zakupem.
        await Import(redemption);
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var repository = host.Get<ITransactionRepository>();
        var recreated = Assert.Single(await repository.GetByBrokerAccountsAsync([account.Id]), t => t.Type == TransactionType.DeliveryIn);
        await host.Transactions.SetOutsidePortfolioAsync(user.Id, recreated.Id, true, "Zosia");
        await Import(purchase);

        var buy = Assert.Single(await repository.GetByBrokerAccountsAsync([account.Id]), t => t.Type.IsAcquisition());
        Assert.Equal((TransactionType.Buy, true, "Zosia"), (buy.Type, buy.OutsidePortfolio, buy.HolderLabel));
    }

    [Fact]
    public async Task Outside_groups_and_account_summary_compute_result_percent_day_change_percent_and_weights()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        using var disposeHost = host;
        await BuyAsync(host, userId, account, 10);
        await BuyAsync(host, userId, account, 4, outside: true, label: "Ania", date: PurchaseDate);
        await BuyAsync(host, userId, account, 6, outside: true, label: "Ania", date: PurchaseDate.AddDays(5));
        await BuyAsync(host, userId, account, 5, outside: true, label: null, date: PurchaseDate);

        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);

        // Konto w portfelu ma policzone Wynik % i Dziś %.
        var acc = Assert.Single(snapshot.Accounts);
        Assert.NotNull(acc.UnrealizedPercent);
        Assert.Equal(acc.UnrealizedPln / acc.CostPln * 100m, acc.UnrealizedPercent);
        Assert.NotNull(acc.DayChangePercent);
        Assert.Equal(acc.DayChangePln / (acc.SecuritiesPln - acc.DayChangePln) * 100m, acc.DayChangePercent);

        // Poza portfelem pogrupowane wg etykiety „Dla kogo” z kompletem metryk grupy i partii.
        Assert.Equal(2, snapshot.OutsideGroups.Count);
        var ania = Assert.Single(snapshot.OutsideGroups, g => g.Label == "Ania");
        var unlabeled = Assert.Single(snapshot.OutsideGroups, g => g.Label == OutsideLotView.NoLabel);

        Assert.Equal(2, ania.Lots.Count);
        Assert.Equal(1000m, ania.CostPln);
        Assert.Equal(ania.Lots.Sum(l => l.ValuePln), ania.ValuePln);
        Assert.Equal(ania.ValuePln - ania.CostPln, ania.ResultPln);
        Assert.Equal(ania.ResultPln / ania.CostPln * 100m, ania.ResultPercent);
        Assert.Equal(ania.Lots.Sum(l => l.DayChangePln), ania.DayChangePln);
        Assert.Equal(ania.DayChangePln / (ania.ValuePln - ania.DayChangePln) * 100m, ania.DayChangePercent);
        Assert.Equal(100m, ania.Lots.Sum(l => l.WeightPercent));

        foreach (var lot in ania.Lots)
        {
            Assert.NotNull(lot.Price);
            Assert.Equal(100m, lot.AveragePrice);
            Assert.NotNull(lot.ResultPercent);
            Assert.NotNull(lot.DayChangePercent);
            Assert.True(lot.WeightPercent is > 0m and < 100m);
        }

        var singleLot = Assert.Single(unlabeled.Lots);
        Assert.Equal(100m, singleLot.WeightPercent);
        Assert.Equal(unlabeled.ResultPercent, singleLot.ResultPercent);
        Assert.Equal(unlabeled.DayChangePercent, singleLot.DayChangePercent);
    }

    [Fact]
    public async Task Several_lots_move_outside_the_portfolio_together_with_one_label_or_none_of_them_does()
    {
        var (host, userId, account) = await BondServiceTests.CreateAsync();
        using var disposeHost = host;
        var first = await BuyAsync(host, userId, account, 3);
        var second = await BuyAsync(host, userId, account, 4, date: PurchaseDate.AddDays(2));
        var third = await BuyAsync(host, userId, account, 5, date: PurchaseDate.AddDays(4));
        var ike = await host.CreateAccountAsync(userId, "IKE obligacje", BrokerKind.TreasuryBonds, AccountWrapper.Ike);
        await host.DepositAsync(userId, ike, 1000m, new DateTime(2024, 9, 2));
        var ikeBond = await BuyAsync(host, userId, ike, 2);
        var changes = 0;
        host.Get<AppEvents>().PortfolioChanged += _ => changes++;

        async Task<List<(bool Outside, string? Label)>> StateAsync() => (await host.Bonds.GetHoldingsAsync(userId, userId))
            .OrderBy(h => h.Lot.OpenDate).ThenBy(h => h.Quantity).Select(h => (h.OutsidePortfolio, h.HolderLabel)).ToList();

        // Zaznaczone razem z partią z IKE: odmowa, żadna partia się nie zmienia i strony nie dostają zdarzenia.
        var refused = await Assert.ThrowsAsync<DomainException>(() =>
            host.Transactions.SetOutsidePortfolioAsync(userId, [first.Id, second.Id, ikeBond.Id], true, "Zosia"));
        Assert.Contains("IKE", refused.Message, StringComparison.Ordinal);
        Assert.All(await StateAsync(), lot => Assert.Equal((false, null), lot));
        Assert.Equal(0, changes);

        // Dwie partie naraz (jedna podana dwa razy): jedna etykieta, jedno zdarzenie zmiany portfela.
        Assert.Equal(2, await host.Transactions.SetOutsidePortfolioAsync(userId, [first.Id, second.Id, first.Id], true, "  Zosia "));
        Assert.Equal(1, changes);
        Assert.Equal([(false, null), (true, "Zosia"), (true, "Zosia"), (false, null)], await StateAsync());
        // Ponownie to samo - bez zmian i bez zdarzenia; z trzecią partią zmienia się tylko ona.
        Assert.Equal(0, await host.Transactions.SetOutsidePortfolioAsync(userId, [first.Id, second.Id], true, "Zosia"));
        Assert.Equal(1, changes);
        Assert.Equal(1, await host.Transactions.SetOutsidePortfolioAsync(userId, [first.Id, second.Id, third.Id], true, "Zosia"));
        Assert.Equal(2, changes);

        // Powrót wszystkich do portfela - także jednym zapisem.
        Assert.Equal(3, await host.Transactions.SetOutsidePortfolioAsync(userId, [first.Id, second.Id, third.Id], false, "bez znaczenia"));
        Assert.Equal(3, changes);
        Assert.All(await StateAsync(), lot => Assert.Equal((false, null), lot));

        // Cudza partia wśród zaznaczonych - odmowa bez zmian.
        var other = await host.RegisterAsync("ola");
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.SetOutsidePortfolioAsync(other.Id, [first.Id], true, "Ola"));
        Assert.All(await StateAsync(), lot => Assert.Equal((false, null), lot));
    }
}
