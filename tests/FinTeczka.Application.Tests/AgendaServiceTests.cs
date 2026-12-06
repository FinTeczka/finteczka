using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Goals;
using FinTeczka.Domain.NetWorth;

namespace FinTeczka.Application.Tests;

/// <summary>Kalendarz terminów: obligacje, podatki, kredyty, pojazdy, lokaty i cele właściciela; oglądający udostępniony portfel widzi tylko terminy portfela.</summary>
public class AgendaServiceTests
{
    private static readonly DateOnly From = new(2025, 10, 1);
    private static readonly DateOnly To = new(2026, 12, 31);

    [Fact]
    public async Task Owner_sees_bond_tax_loan_vehicle_deposit_and_goal_dates_and_a_viewer_only_the_portfolio_ones()
    {
        using var host = new TestHost();
        var owner = await host.RegisterAsync("ola");
        var viewer = await host.RegisterAsync("bartek");
        var agenda = host.Get<AgendaService>();

        // Obligacje: COI z kuponem co rok i EDO z kapitalizacją (nowy okres z inflacją); rachunek IKE - koniec roku dla wpłat w limicie.
        host.Offer.SeriesPages["COI0329"] = new TreasuryBondSeries { Series = "COI0329", BondType = TreasuryBondType.Coi, FirstPeriodRate = 5.75m, Margin = 1.50m };
        host.Offer.SeriesPages["EDO0235"] = new TreasuryBondSeries { Series = "EDO0235", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.25m, Margin = 2.00m };
        var bondsAccount = await host.CreateAccountAsync(owner.Id, "Obligacje", BrokerKind.TreasuryBonds, AccountWrapper.Ike);
        await host.CreateAccountAsync(owner.Id, "OKI", BrokerKind.Xtb, AccountWrapper.Oki); // OKI bez limitu wpłat - bez wpisu na koniec roku
        await host.DepositAsync(owner.Id, bondsAccount, 2000m, new DateTime(2025, 2, 1));
        foreach (var (series, date, quantity) in new[] { ("COI0329", new DateOnly(2025, 3, 10), 5), ("EDO0235", new DateOnly(2025, 2, 3), 3) })
        {
            await host.Bonds.PurchaseAsync(owner.Id, new BondPurchaseInput
            {
                BrokerAccountId = bondsAccount.Id, Series = series, Quantity = quantity, PurchaseDate = date,
                FirstPeriodRate = host.Offer.SeriesPages[series].FirstPeriodRate, Margin = host.Offer.SeriesPages[series].Margin,
            });
        }

        // Dane prywatne: kredyt na 12 rat, lokata do połowy stycznia i cel z terminem.
        await host.Get<NetWorthService>().SaveLoanAsync(owner.Id, null,
            new LoanInput("Samochód", LoanKind.Car, 12_000m, new DateOnly(2025, 9, 1), 12, 6m, FirstInstallment: new DateOnly(2025, 10, 5)));
        var bankAccount = await host.Bank.SaveAccountAsync(owner.Id, null, new BankAccountInput("Konto osobiste", BankKind.Other, "PLN", null));
        await host.Bank.SaveDepositAsync(owner.Id, null, new BankDepositInput(bankAccount.Id, "Lokata zimowa", 10_000m, new DateOnly(2025, 10, 15), new DateOnly(2026, 1, 15), 5m));
        await host.Get<GoalsService>().SaveAsync(owner.Id, null, new GoalInput("Wakacje", GoalKind.Custom, 20_000m, 0m, 3m, 6, 0m, 20m, GoalCapital.Manual,
            0m, 500m, 3m, new DateOnly(2026, 6, 30)));
        // Pojazd z Majątku: koniec ubezpieczenia i badanie techniczne; kruszec terminów nie ma.
        await host.Get<NetWorthService>().SaveMovableAsync(owner.Id, null, new MovableInput("Auto rodzinne", MovableKind.Vehicle, PurchasePrice: 60_000m,
            Registration: "WPI 00000", Insurer: "Ubezpieczenia Przykład", InsuranceEnd: new DateOnly(2026, 3, 1), InspectionDue: new DateOnly(2025, 12, 1)));
        await host.Get<NetWorthService>().SaveMovableAsync(owner.Id, null, new MovableInput("Sztabka", MovableKind.Gold, FineWeight: 100m, PurchasePrice: 30_000m));

        var items = await agenda.GetAsync(owner.Id, owner.Id, From, To);

        Assert.Equal(
            [
                "2026-02-03 BondInterest Nowy okres odsetkowy: EDO0235 (3 szt.)",
                "2026-03-10 BondInterest Odsetki: COI0329 (5 szt.)",
            ],
            items.Where(i => i.Kind is AgendaKind.BondInterest or AgendaKind.BondMaturity).Select(Text));
        Assert.Equal(
            ["2025-12-31 Tax Ostatni dzień wpłat w limicie za 2025: IKE", "2026-04-30 Tax PIT-38 za 2025 - termin złożenia i zapłaty",
                "2026-12-31 Tax Ostatni dzień wpłat w limicie za 2026: IKE"],
            items.Where(i => i.Kind == AgendaKind.Tax).Select(Text));
        var installments = items.Where(i => i.Kind == AgendaKind.Loan).ToList();
        Assert.Equal(12, installments.Count);
        Assert.Equal(("2025-10-05 Loan Rata: Samochód (rata 1 z 12)", "2026-09-05"), (Text(installments[0]), installments[^1].Date.ToString("yyyy-MM-dd")));
        Assert.Equal(["2026-01-15 Deposit Koniec lokaty: Lokata zimowa (Konto osobiste)"], items.Where(i => i.Kind == AgendaKind.Deposit).Select(Text));
        Assert.Equal(10_000m, items.Single(i => i.Kind == AgendaKind.Deposit).Amount);
        Assert.Equal(["2026-06-30 Goal Termin celu: Wakacje"], items.Where(i => i.Kind == AgendaKind.Goal).Select(Text));
        Assert.Equal(["2025-12-01 Vehicle Badanie techniczne: Auto rodzinne (WPI 00000)", "2026-03-01 Vehicle Koniec ubezpieczenia: Auto rodzinne (Ubezpieczenia Przykład)"],
            items.Where(i => i.Kind == AgendaKind.Vehicle).Select(Text));
        Assert.Equal(items.OrderBy(i => i.Date).Select(i => i.Date), items.Select(i => i.Date)); // od najwcześniejszego

        // Oglądający udostępniony portfel: obligacje i podatki portfela, bez kredytów, lokat i celów właściciela; obcy - odmowa.
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false);
        var shared = await agenda.GetAsync(viewer.Id, owner.Id, From, To);
        Assert.Equal([AgendaKind.BondInterest, AgendaKind.Tax], shared.Select(i => i.Kind).Distinct().Order());
        var stranger = await host.RegisterAsync("celina");
        await Assert.ThrowsAsync<AccessDeniedException>(() => agenda.GetAsync(stranger.Id, owner.Id, From, To));
    }

    private static string Text(AgendaItem item) =>
        $"{item.Date:yyyy-MM-dd} {item.Kind} {item.Title}{(item.Detail is null ? "" : $" ({item.Detail})")}";

    [Fact]
    public void Bond_items_include_new_period_rate_when_known_from_periods_or_published_cpi()
    {
        var edo = new Domain.Instruments.Instrument { Id = Guid.NewGuid(), Symbol = "EDO1134", Name = "EDO1134" };
        var coi = new Domain.Instruments.Instrument { Id = Guid.NewGuid(), Symbol = "COI1128", Name = "COI1128" };
        var startedPeriod = new BondInterestPeriod(2, new DateOnly(2025, 11, 10), new DateOnly(2026, 11, 10), 365, 6.20m, 2025, 9, 4.20m, false);
        var edoVal = new BondValuation(TreasuryBondType.Edo, new DateOnly(2026, 10, 20), new DateOnly(2024, 11, 10), new DateOnly(2034, 11, 10),
            100m, 112m, 12m, 2, 6.20m, false, [startedPeriod], [], [], NextPeriodStart: new DateOnly(2026, 11, 10), NextPeriodRatePercent: 5.50m);
        var coiVal = new BondValuation(TreasuryBondType.Coi, new DateOnly(2026, 10, 20), new DateOnly(2024, 11, 12), new DateOnly(2028, 11, 12),
            100m, 105m, 5m, 2, 5.70m, false, [], [], [], NextPeriodStart: new DateOnly(2026, 11, 12), NextPeriodRatePercent: 5.00m);
        var edoLot = new Domain.Portfolio.Lot { InstrumentId = edo.Id, Quantity = 10m };
        var coiLot = new Domain.Portfolio.Lot { InstrumentId = coi.Id, Quantity = 5m };

        var items = AgendaService.BondItems(
        [
            new BondHoldingView(edoLot, edo, null, "Obligacje", edoVal, null, null),
            new BondHoldingView(coiLot, coi, null, "Obligacje", coiVal, null, null),
        ], new DateOnly(2025, 11, 1), new DateOnly(2027, 12, 31)).ToList();

        Assert.Contains(items, i => i.Date == new DateOnly(2025, 11, 10) && i.Title == "Nowy okres odsetkowy: EDO1134 (6,20%)");
        Assert.Contains(items, i => i.Date == new DateOnly(2026, 11, 10) && i.Title == "Nowy okres odsetkowy: EDO1134 (5,50%)");
        Assert.Contains(items, i => i.Date == new DateOnly(2026, 11, 12) && i.Title == "Odsetki: COI1128 (nowy okres 5,00%)");
        // Przyszły okres bez opublikowanego CPI - bez wymyślonej stopy %.
        Assert.Contains(items, i => i.Date == new DateOnly(2027, 11, 10) && i.Title == "Nowy okres odsetkowy: EDO1134");
    }
}
