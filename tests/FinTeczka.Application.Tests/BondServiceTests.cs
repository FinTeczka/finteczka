using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Licensing;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class BondServiceTests
{
    private static readonly DateOnly PurchaseDate = new(2024, 9, 10);

    /// <summary>Konto obligacji z wpłatą, CPI z GUS (atrapa) i seria COI0928 (6,20% w 1. roku, potem CPI + 1,50).</summary>
    internal static async Task<(TestHost Host, Guid UserId, BrokerAccount Account)> CreateAsync(bool saveSeries = true)
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Obligacje", BrokerKind.TreasuryBonds);
        await host.DepositAsync(user.Id, account, 2000m, new DateTime(2024, 9, 2));
        host.Inflation.Rates.AddRange(
        [
            new InflationRate { Year = 2024, Month = 7, CpiIndex = 104.2m },
            new InflationRate { Year = 2025, Month = 7, CpiIndex = 103.1m },
        ]);
        Assert.Equal("test", await host.Bonds.RefreshCpiAsync());
        if (saveSeries)
        {
            await host.Bonds.SaveSeriesAsync(user.Id, new TreasuryBondSeries { Series = " coi0928 ", FirstPeriodRate = 6.20m, Margin = 1.50m, EarlyRedemptionFee = 2.00m });
        }

        return (host, user.Id, account);
    }

    [Fact]
    public async Task SaveSeries_normalizes_code_creates_instrument_and_updates_existing_series()
    {
        var (host, userId, _) = await CreateAsync();
        using var disposeHost = host;

        var series = Assert.Single(await host.Bonds.GetSeriesAsync());
        Assert.Equal("COI0928", series.Series);
        Assert.Equal(TreasuryBondType.Coi, series.BondType);
        Assert.Equal(TestHost.DefaultNow.UtcDateTime, series.UpdatedAtUtc);
        Assert.NotNull(series.InstrumentId);
        var instrument = await host.Get<IInstrumentRepository>().GetByIdAsync(series.InstrumentId.Value);
        Assert.NotNull(instrument);
        Assert.Equal("COI0928", instrument.Symbol);
        Assert.Equal(InstrumentType.TreasuryBond, instrument.Type);
        Assert.Equal("PLN", instrument.Currency);
        Assert.Equal("PL", instrument.Country);

        // Ponowny zapis tej samej serii (nowy obiekt) aktualizuje parametry, bez duplikatu serii i instrumentu.
        await host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "COI0928", FirstPeriodRate = 6.25m, Margin = 1.50m });
        var updated = Assert.Single(await host.Bonds.GetSeriesAsync());
        Assert.Equal(series.Id, updated.Id);
        Assert.Equal(6.25m, updated.FirstPeriodRate);
        Assert.Equal(series.InstrumentId, updated.InstrumentId);
        Assert.Single(await host.Get<IInstrumentRepository>().GetAllAsync());

        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "XYZ1234", FirstPeriodRate = 5m }));
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO0435", FirstPeriodRate = 0m }));
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO0435", FirstPeriodRate = 6m, Margin = -1m }));
        // Indeksowane inflacją bez marży: od 2. okresu sama inflacja - wycena po latach zaniżona (wzorzec PHP też to odrzuca).
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO0435", FirstPeriodRate = 6m, Margin = 0m }));
        // Stopy spoza zakresu (literówka, 1e20) wysypałyby wycenę u wszystkich posiadaczy serii.
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO0435", FirstPeriodRate = 655m, Margin = 2m }));
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO0435", FirstPeriodRate = 6.55m, Margin = 1e20m }));

        var cpi = await host.Bonds.GetCpiTableAsync();
        Assert.Equal(103.1m, cpi.Get(2025, 7));
    }

    [Fact]
    public async Task Only_admin_changes_or_deletes_shared_bond_series()
    {
        var (host, adminId, _) = await CreateAsync(); // pierwszy użytkownik jest administratorem
        using var disposeHost = host;
        var user = await host.RegisterAsync("ola");
        var coi = Assert.Single(await host.Bonds.GetSeriesAsync());

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bonds.SaveSeriesAsync(user.Id, new TreasuryBondSeries
        {
            Id = coi.Id, Series = "COI0928", FirstPeriodRate = 0.01m, Margin = 0m, EarlyRedemptionFee = 2.00m,
        }));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bonds.SaveSeriesAsync(user.Id, new TreasuryBondSeries
        {
            Series = "EDO1035", FirstPeriodRate = 0.01m, Margin = 0m,
        }));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bonds.DeleteSeriesAsync(user.Id, coi.Id));
        var unchanged = Assert.Single(await host.Bonds.GetSeriesAsync());
        Assert.Equal(("COI0928", 6.20m, 1.50m), (unchanged.Series, unchanged.FirstPeriodRate, unchanged.Margin));

        await host.Bonds.SaveSeriesAsync(adminId, new TreasuryBondSeries { Id = coi.Id, Series = "COI0928", FirstPeriodRate = 6.25m, Margin = 1.50m });
        Assert.Equal(6.25m, Assert.Single(await host.Bonds.GetSeriesAsync()).FirstPeriodRate);
        await host.Bonds.DeleteSeriesAsync(adminId, coi.Id);
        Assert.Empty(await host.Bonds.GetSeriesAsync());

        // Brakującą serię dopisze każdy przy zakupie na własne konto - z obligacjeskarbowe.pl; parametry wpisane przez użytkownika nie trafiają
        // do wspólnego katalogu (oferta nie nadpisuje zapisanych serii, więc literówka zostałaby u wszystkich posiadaczy).
        host.Offer.SeriesPages["EDO0934"] = new TreasuryBondSeries { Series = "EDO0934", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.55m, Margin = 2.00m };
        var olaAccount = await host.CreateAccountAsync(user.Id, "Obligacje Oli", BrokerKind.TreasuryBonds);
        await host.DepositAsync(user.Id, olaAccount, 1000m, new DateTime(2024, 9, 2));
        var bought = await host.Bonds.PurchaseAsync(user.Id, new BondPurchaseInput
        {
            BrokerAccountId = olaAccount.Id, Series = "EDO0934", Quantity = 3, PurchaseDate = PurchaseDate, FirstPeriodRate = 0.01m, Margin = 0m,
        });
        var added = Assert.Single(await host.Bonds.GetSeriesAsync());
        Assert.Equal(("EDO0934", 6.55m, 2.00m), (added.Series, added.FirstPeriodRate, added.Margin));
        Assert.Empty(bought.Warnings);

        // Seria, której źródło nie zna - trafia do katalogu bez parametrów (do uzupełnienia przez administratora), zakup jest zapisany z ostrzeżeniem.
        var unknown = await host.Bonds.PurchaseAsync(user.Id, new BondPurchaseInput
        {
            BrokerAccountId = olaAccount.Id, Series = "EDO0834", Quantity = 2, PurchaseDate = PurchaseDate, FirstPeriodRate = 0.01m, Margin = 0m,
        });
        Assert.Equal(0m, (await host.Bonds.GetSeriesAsync()).Single(s => s.Series == "EDO0834").FirstPeriodRate);
        Assert.Contains(unknown.Warnings, w => w.Contains("administrator", StringComparison.Ordinal));
        Assert.Equal(2m, unknown.Value.Quantity);
    }

    [Fact]
    public async Task Purchase_on_foreign_account_does_not_add_series_to_catalog()
    {
        var (host, _, account) = await CreateAsync(saveSeries: false);
        using var disposeHost = host;
        var ola = await host.RegisterAsync("ola");

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bonds.PurchaseAsync(ola.Id, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 1, PurchaseDate = PurchaseDate, FirstPeriodRate = 0.01m, Margin = 0m,
        }));

        Assert.Empty(await host.Bonds.GetSeriesAsync());
    }

    [Fact]
    public async Task Purchase_creates_bond_instrument_and_buy_transaction()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;

        var result = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "coi0928", Quantity = 10, PurchaseDate = PurchaseDate });

        var tx = result.Value;
        Assert.Empty(result.Warnings);
        Assert.Equal(TransactionType.Buy, tx.Type);
        Assert.Equal(PurchaseDate.ToDateTime(TimeOnly.MinValue), tx.Date);
        Assert.Equal(10m, tx.Quantity);
        Assert.Equal(100m, tx.Price);
        Assert.Equal(1000m, tx.GrossAmount);
        Assert.Equal(1m, tx.FxRate);
        Assert.Equal(account.CashAccounts[0].Id, tx.CashAccountId);
        Assert.Equal(account.SecuritiesAccounts[0].Id, tx.SecuritiesAccountId);
        Assert.Equal((await host.Bonds.GetSeriesAsync())[0].InstrumentId, tx.InstrumentId);

        var rollover = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "COI0928", Quantity = 5, PurchaseDate = PurchaseDate.AddDays(1), IsRollover = true,
        });
        Assert.Equal(99.90m, rollover.Value.Price);
        Assert.Equal(499.50m, rollover.Value.GrossAmount);
        Assert.Equal("Zakup w drodze zamiany", rollover.Value.Note);

        // Opis.txt pkt 85: lepsza oferta zamiany - cena wpisana przy zakupie zamiast ceny z katalogu serii.
        var offer = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate.AddDays(2), IsRollover = true, RolloverPrice = 99.80m,
        });
        Assert.Equal((99.80m, 998m), (offer.Value.Price, offer.Value.GrossAmount));
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "COI0928", Quantity = 1, PurchaseDate = PurchaseDate.AddDays(2), IsRollover = true, RolloverPrice = 100.5m,
        }));
    }

    [Fact]
    public async Task Purchase_of_unknown_series_requires_parameters()
    {
        var (host, userId, account) = await CreateAsync(saveSeries: false);
        using var disposeHost = host;

        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 1, PurchaseDate = PurchaseDate,
        }));
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 0, PurchaseDate = PurchaseDate, FirstPeriodRate = 6.55m,
        }));

        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 3, PurchaseDate = PurchaseDate, FirstPeriodRate = 6.55m, // bez marży
        }));
        Assert.Empty(await host.Bonds.GetSeriesAsync());

        var result = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 3, PurchaseDate = PurchaseDate, FirstPeriodRate = 6.55m, Margin = 2.00m,
        });

        var series = Assert.Single(await host.Bonds.GetSeriesAsync());
        Assert.Equal("EDO0934", series.Series);
        Assert.Equal(TreasuryBondType.Edo, series.BondType);
        Assert.Equal(3.00m, series.EarlyRedemptionFee); // domyślna opłata EDO
        Assert.Equal(series.InstrumentId, result.Value.InstrumentId);
    }

    [Fact]
    public async Task Backdated_redemption_uses_only_lots_held_on_that_day()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.DepositAsync(userId, account, 2000m, new DateTime(2024, 9, 15));
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = new DateOnly(2024, 9, 20) });
        var holding = (await host.Bonds.GetHoldingsAsync(userId, userId))[0];
        // Najpierw wykup 5 szt. z 01.10 - dziś z pierwszej partii zostało 5 szt.
        await host.Bonds.RedeemAsync(userId, account.Id, holding.Lot.SecuritiesAccountId, holding.Instrument.Id, 5, new DateOnly(2024, 10, 1), null);

        // Potem dopisany po fakcie wykup 10 szt. z 15.09 - tego dnia było 10 szt. z pierwszej partii (druga kupiona 20.09).
        var redeemed = await host.Bonds.RedeemAsync(userId, account.Id, holding.Lot.SecuritiesAccountId, holding.Instrument.Id, 10, new DateOnly(2024, 9, 15), null);

        // Cena = wycena partii z 10.09 na 15.09 (5 dni odsetek), nie średnia z partią wycenioną „przed zakupem” po nominale.
        var expected = Domain.Bonds.TreasuryBondCalculator.Value(new Domain.Bonds.TreasuryBondParameters(TreasuryBondType.Coi, 6.20m, 1.50m, 100m),
            PurchaseDate, new DateOnly(2024, 9, 15), new Domain.Bonds.CpiTable(Array.Empty<InflationRate>())).Value;
        Assert.True(expected > 100m);
        Assert.Equal(expected, redeemed.Value.Price);
    }

    [Fact]
    public async Task Redemption_preview_for_the_chosen_quantity_and_date_matches_the_booked_redemption()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.DepositAsync(userId, account, 2000m, new DateTime(2024, 9, 15));
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = new DateOnly(2024, 9, 20) });
        var newer = (await host.Bonds.GetHoldingsAsync(userId, userId)).Single(h => h.Lot.OpenDate == new DateTime(2024, 9, 20));
        var date = new DateOnly(2024, 10, 1);

        // Okno wykupu otwarte z młodszej partii: 12 szt. na 01.10 to FIFO 10 szt. starszej i 2 szt. młodszej, a nie wartość klikniętej partii.
        var quote = await host.Bonds.QuoteRedeemAsync(userId, newer.Lot.SecuritiesAccountId, newer.Instrument.Id, 12, date);
        var booked = (await host.Bonds.RedeemAsync(userId, account.Id, newer.Lot.SecuritiesAccountId, newer.Instrument.Id, 12, date, null)).Value;

        Assert.Equal(12m, quote.Quantity);
        Assert.Equal((booked.GrossAmount, booked.Fee, booked.Tax), (quote.GrossValue, quote.Fee, quote.Tax));
        Assert.Equal(quote.GrossValue - quote.Fee - quote.Tax, quote.NetProceeds);
        Assert.NotEqual(newer.EarlyRedemption!.GrossValue, quote.GrossValue);
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.QuoteRedeemAsync(userId, newer.Lot.SecuritiesAccountId, newer.Instrument.Id, 9, date));
    }

    [Fact]
    public async Task Chart_from_already_loaded_holdings_equals_the_chart_loaded_by_the_service()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.DepositAsync(userId, account, 2000m, new DateTime(2024, 9, 1));
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        var holdings = await host.Bonds.GetHoldingsAsync(userId, userId);

        var loaded = await host.Bonds.GetChartAsync(userId, userId, 4m);
        var fromHoldings = await host.Bonds.GetChartAsync(holdings, 4m); // strona Obligacje - bez drugiego przebiegu FIFO

        Assert.NotEmpty(loaded.Total);
        Assert.Equal(loaded.Total, fromHoldings.Total);
        Assert.Equal(loaded.Series.Select(s => s.Name), fromHoldings.Series.Select(s => s.Name));
    }

    [Fact]
    public async Task Coupons_and_redemption_are_not_booked_with_a_rate_estimated_from_missing_cpi()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Obligacje", BrokerKind.TreasuryBonds);
        await host.DepositAsync(user.Id, account, 2000m, new DateTime(2023, 9, 1));
        await host.Get<IInflationRepository>().UpsertAsync([new InflationRate { Year = 2023, Month = 7, CpiIndex = 110.8m }]); // brak 2024-07
        await host.Bonds.PurchaseAsync(user.Id, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "COI0927", Quantity = 10, PurchaseDate = new DateOnly(2023, 9, 10), FirstPeriodRate = 7.25m, Margin = 1.25m,
        });

        // Kupon za 1. okres (stała stopa) - tak; za 2. okres (CPI z 07.2024 nieznany, stopa szacunkowa) - nie.
        Assert.Equal(1, await host.Bonds.BookCouponsAsync(user.Id));
        var holding = Assert.Single(await host.Bonds.GetHoldingsAsync(user.Id, user.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.RedeemAsync(user.Id, account.Id, holding.Lot.SecuritiesAccountId, holding.Instrument.Id,
            10, TestHost.Today, null));
    }

    [Fact]
    public async Task Parallel_coupon_booking_books_each_coupon_once()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });

        // Dwie karty z otwartymi Obligacjami - oba wywołania sprawdzałyby zapisane kupony przed zapisem drugiego.
        var counts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => host.Bonds.BookCouponsAsync(userId))));

        Assert.Equal(1, counts.Sum());
        Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]), t => t.Type == TransactionType.Interest);
    }

    [Fact]
    public async Task Changing_the_code_of_an_existing_series_is_rejected()
    {
        var (host, userId, _) = await CreateAsync();
        using var disposeHost = host;
        var coi = Assert.Single(await host.Bonds.GetSeriesAsync());

        // Literówka w kodzie przeniosłaby wiersz katalogu - partie COI0928 straciłyby parametry.
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries
        {
            Id = coi.Id, Series = "COI0929", FirstPeriodRate = 6.20m, Margin = 1.50m, EarlyRedemptionFee = 2.00m,
        }));

        Assert.Equal("COI0928", Assert.Single(await host.Bonds.GetSeriesAsync()).Series);
    }

    [Fact]
    public async Task Series_sold_before_september_2024_get_the_lower_early_redemption_fee()
    {
        var (host, userId, account) = await CreateAsync(saveSeries: false);
        using var disposeHost = host;

        foreach (var code in new[] { "EDO0432", "COI1027", "EDO0934" }) // sprzedaż 04.2022, 10.2023, 09.2024
        {
            await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
            {
                BrokerAccountId = account.Id, Series = code, Quantity = 1, PurchaseDate = PurchaseDate, FirstPeriodRate = 6m, Margin = 1.5m,
            });
        }

        var fees = (await host.Bonds.GetSeriesAsync()).ToDictionary(s => s.Series, s => s.EarlyRedemptionFee);
        Assert.Equal((2.00m, 0.70m, 3.00m), (fees["EDO0432"], fees["COI1027"], fees["EDO0934"]));
    }

    [Fact]
    public async Task Holdings_value_lots_coupons_are_booked_once_and_redemption_is_recorded()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });

        // Wycena na 2025-10-15: 2. okres od 2025-09-10, stopa = CPI(2025-07) 3,1% + marża 1,5% = 4,6%; 35 z 365 dni.
        var holding = Assert.Single(await host.Bonds.GetHoldingsAsync(userId, userId));
        Assert.Null(holding.Problem);
        Assert.Equal("Obligacje", holding.BrokerAccountName);
        Assert.Equal(10m, holding.Quantity);
        Assert.NotNull(holding.Valuation);
        Assert.Equal(2, holding.Valuation.CurrentPeriod);
        Assert.Equal(4.6m, holding.Valuation.CurrentRatePercent);
        Assert.Equal(100.44m, holding.Valuation.Value);
        Assert.Equal(new DateOnly(2028, 9, 10), holding.Valuation.MaturityDate);
        Assert.Equal(1004.40m, holding.Value);
        Assert.Equal(1000m, holding.Cost);
        Assert.Equal(4.40m, holding.Gain);
        var coupon = Assert.Single(holding.Valuation.PaidCoupons);
        Assert.Equal(new DateOnly(2025, 9, 10), coupon.PaymentDate);
        Assert.Equal(6.20m, coupon.Amount);
        Assert.NotNull(holding.EarlyRedemption);
        Assert.True(holding.EarlyRedemption.IsEarly);

        // Kupon za 1. rok (62 zł brutto, podatek Belki 11,78 zł) - księgowany tylko raz.
        Assert.Equal(1, await host.Bonds.BookCouponsAsync(userId));
        Assert.Equal(0, await host.Bonds.BookCouponsAsync(userId));
        var interest = Assert.Single(await host.Transactions.GetAsync(userId, userId, new TransactionFilter { Type = TransactionType.Interest }));
        Assert.Equal(new DateTime(2025, 9, 10), interest.Date);
        Assert.Equal(62.00m, interest.GrossAmount);
        Assert.Equal(11.78m, interest.Tax);
        Assert.Equal(holding.Instrument.Id, interest.Instrument?.Id);
        Assert.Contains("COI0928", interest.Note, StringComparison.Ordinal);

        // Przedterminowy wykup 4 szt. w drugim okresie odsetkowym: opłata COI w pełnej wysokości (2 zł/szt.), choć narosłe odsetki to 0,44 zł/szt.
        // (limit do narosłych odsetek tylko w pierwszym okresie - karta serii na obligacjeskarbowe.pl), podatek 0.
        var redemption = await host.Bonds.RedeemAsync(userId, account.Id, account.SecuritiesAccounts[0].Id, holding.Instrument.Id, 4, TestHost.Today, null);
        var tx = redemption.Value;
        Assert.Equal(TransactionType.Redemption, tx.Type);
        Assert.Equal(4m, tx.Quantity);
        Assert.Equal(401.76m, tx.GrossAmount);
        Assert.Equal(8.00m, tx.Fee);
        Assert.Equal(0m, tx.Tax);
        Assert.Equal(100.44m, tx.Price);
        Assert.Equal(account.CashAccounts[0].Id, tx.CashAccountId);

        var remaining = Assert.Single(await host.Bonds.GetHoldingsAsync(userId, userId));
        Assert.Equal(6m, remaining.Quantity);
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Bonds.RedeemAsync(userId, account.Id, account.SecuritiesAccounts[0].Id, holding.Instrument.Id, 7, TestHost.Today, null));

        // Wycena w portfelu: obligacje liczone kalkulatorem, nie ceną zakupu.
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        var bondHolding = Assert.Single(snapshot.Holdings);
        Assert.True(bondHolding.HasLivePrice);
        Assert.Equal(602.64m, bondHolding.ValuePln); // 6 × 100,44
        Assert.Equal(2000m - 1000m + 62m - 11.78m + 401.76m - 8.00m, snapshot.CashPln);
    }

    [Fact]
    public async Task Bonds_on_ike_are_valued_redeemed_and_paid_coupons_without_belka_tax()
    {
        var (host, userId, _) = await CreateAsync();
        using var disposeHost = host;
        var ike = await host.CreateAccountAsync(userId, "IKE-Obligacje", BrokerKind.TreasuryBonds, AccountWrapper.Ike);
        await host.DepositAsync(userId, ike, 2000m, new DateTime(2024, 9, 2));
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = ike.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });

        var holding = Assert.Single(await host.Bonds.GetHoldingsAsync(userId, userId));
        Assert.False(holding.Taxed);
        Assert.Equal(0m, holding.EarlyRedemption!.Tax);
        Assert.Equal(holding.EarlyRedemption.GrossValue - holding.EarlyRedemption.Fee, holding.RedemptionNet);

        // Wykup w pierwszym roku, gdy odsetki są już wyższe niż opłata: na zwykłym rachunku byłby podatek od różnicy, na IKE go nie ma.
        var quote = await host.Bonds.QuoteRedeemAsync(userId, holding.Lot.SecuritiesAccountId, holding.Instrument.Id, 10, new DateOnly(2025, 8, 1));
        Assert.True(quote.Interest > quote.Fee);
        Assert.Equal((0m, 0m), (quote.TaxableIncome, quote.Tax));
        Assert.Equal(quote.GrossValue - quote.Fee, quote.NetProceeds);

        // Kupon za 1. rok wpływa w całości (62 zł, bez 11,78 zł podatku).
        Assert.Equal(1, await host.Bonds.BookCouponsAsync(userId));
        var interest = Assert.Single(await host.Transactions.GetAsync(userId, userId, new TransactionFilter { Type = TransactionType.Interest }));
        Assert.Equal((62.00m, 0m), (interest.GrossAmount, interest.Tax));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(10)]
    public async Task Coupon_is_booked_for_the_bonds_held_on_its_payment_date_also_after_a_redemption(int redeemed)
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        var bought = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        // Wykup (część albo wszystko) 15.10.2025 - przed zaksięgowaniem kuponu z 10.09.2025.
        await host.Bonds.RedeemAsync(userId, account.Id, account.SecuritiesAccounts[0].Id, bought.Value.InstrumentId!.Value, redeemed, TestHost.Today, null);

        Assert.Equal(1, await host.Bonds.BookCouponsAsync(userId));

        var interest = Assert.Single(await host.Transactions.GetAsync(userId, userId, new TransactionFilter { Type = TransactionType.Interest }));
        Assert.Equal((new DateTime(2025, 9, 10), 62.00m), (interest.Date, interest.GrossAmount)); // za 10 szt. posiadanych w dniu kuponu
        Assert.Equal(0, await host.Bonds.BookCouponsAsync(userId));
    }

    [Fact]
    public async Task Coupon_imported_with_a_booking_date_other_than_the_anniversary_is_not_booked_again()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        var bought = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        await host.Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Interest, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id, InstrumentId = bought.Value.InstrumentId,
            Date = new DateTime(2025, 9, 12), GrossAmount = 62m, Tax = 11.78m, Note = "Kupon z historii PKO (data księgowania)",
        });

        Assert.Equal(0, await host.Bonds.BookCouponsAsync(userId));
    }

    [Fact]
    public async Task Coupon_of_a_second_lot_bought_a_few_days_later_is_booked_next_to_the_first_one()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        var first = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 5, PurchaseDate = PurchaseDate.AddDays(4) });
        // Kupon pierwszej partii zaksięgowany wcześniej (kliknięcie między rocznicami albo import z historii PKO).
        await host.Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Interest, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id, InstrumentId = first.Value.InstrumentId,
            Date = new DateTime(2025, 9, 10), GrossAmount = 62m, Tax = 11.78m,
        });

        Assert.Equal(1, await host.Bonds.BookCouponsAsync(userId)); // wcześniej 0: kupon z 10.09 „pokrywał” kupon z 14.09 (tolerancja 7 dni)

        var interest = await host.Transactions.GetAsync(userId, userId, new TransactionFilter { Type = TransactionType.Interest });
        Assert.Equal([(new DateTime(2025, 9, 10), 62.00m), (new DateTime(2025, 9, 14), 31.00m)], interest.Select(t => (t.Date, t.GrossAmount)).OrderBy(x => x.Date));
        Assert.Equal(0, await host.Bonds.BookCouponsAsync(userId));
    }

    [Fact]
    public async Task Offer_of_the_new_series_comes_from_the_catalog_or_the_source_and_a_later_month_takes_the_current_offer()
    {
        using var host = new TestHost(); // 15.10.2025
        var admin = await host.RegisterAsync("jan"); // pierwszy użytkownik jest administratorem
        await host.Bonds.SaveSeriesAsync(admin.Id, new TreasuryBondSeries { Series = "EDO1035", FirstPeriodRate = 5.60m, Margin = 2.00m, EarlyRedemptionFee = 3.00m });
        host.Offer.SeriesPages["COI1029"] = new TreasuryBondSeries { Series = "COI1029", BondType = TreasuryBondType.Coi, FirstPeriodRate = 5.00m, Margin = 1.50m };

        var edo = await host.Bonds.FindOfferAsync(TreasuryBondType.Edo, new DateOnly(2025, 10, 20));
        var edoInstrument = Assert.Single(await host.Bonds.GetSeriesAsync(), s => s.Series == "EDO1035").InstrumentId;
        Assert.NotNull(edoInstrument);
        Assert.Equal(new BondOffer("EDO1035", TreasuryBondType.Edo, 5.60m, 2.00m, 3.00m, false, edoInstrument), edo);
        // Seria spoza katalogu - z karty serii, bez zapisu; opłata nie podana przez źródło - typowa dla COI sprzedawanych od 09.2024.
        Assert.Equal(new BondOffer("COI1029", TreasuryBondType.Coi, 5.00m, 1.50m, 2.00m, false), await host.Bonds.FindOfferAsync(TreasuryBondType.Coi, new DateOnly(2025, 10, 1)));
        Assert.DoesNotContain(await host.Bonds.GetSeriesAsync(), s => s.Series == "COI1029");

        // Wykup w grudniu: oferty na grudzień jeszcze nie ma - parametry dzisiejszej serii pod kodem grudniowej (bez waloru - EDO1235 to inna seria).
        Assert.Equal(new BondOffer("EDO1235", TreasuryBondType.Edo, 5.60m, 2.00m, 3.00m, true), await host.Bonds.FindOfferAsync(TreasuryBondType.Edo, new DateOnly(2025, 12, 5)));
        Assert.Null(await host.Bonds.FindOfferAsync(TreasuryBondType.Ros, new DateOnly(2025, 10, 20)));
    }

    [Fact]
    public async Task Holdings_report_missing_series_parameters()
    {
        var (host, userId, account) = await CreateAsync(saveSeries: false);
        using var disposeHost = host;
        var instrument = new Instrument { Symbol = "ROS0931", Name = "ROS", Currency = "PLN", Type = InstrumentType.TreasuryBond };
        await host.Get<IInstrumentRepository>().AddAsync(instrument);
        await host.TradeAsync(userId, account, instrument, TransactionType.Buy, 2, 100m, new DateTime(2025, 9, 1));

        var holding = Assert.Single(await host.Bonds.GetHoldingsAsync(userId, userId));

        Assert.Null(holding.Valuation);
        Assert.Contains("ROS0931", holding.Problem, StringComparison.Ordinal);
        Assert.Equal(200m, holding.Value); // wycena po koszcie
    }

    [Fact]
    public async Task Ots_series_from_offer_is_redeemed_with_interest_for_three_months()
    {
        var (host, userId, account) = await CreateAsync(saveSeries: false);
        using var disposeHost = host;
        await host.DepositAsync(userId, account, 10000m, new DateTime(2025, 7, 1));
        // Oferta podaje oprocentowanie OTS w skali roku (3,00%), a okres odsetkowy trwa 3 miesiące.
        host.Offer.Offer.Add(new TreasuryBondSeries { Series = "OTS1025", BondType = TreasuryBondType.Ots, FirstPeriodRate = 3.00m });
        Assert.Equal(1, await host.Bonds.RefreshOfferAsync());
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "OTS1025", Quantity = 100, PurchaseDate = new DateOnly(2025, 7, 15) });

        // Dziś (2025-10-15) dzień wykupu: 100 + 100 · 3% · 3/12 = 100,75 zł za sztukę.
        var holding = Assert.Single(await host.Bonds.GetHoldingsAsync(userId, userId));
        Assert.NotNull(holding.Valuation);
        Assert.True(holding.Valuation.IsMatured);
        Assert.Equal(100.75m, holding.Valuation.Value);
        Assert.Equal(10075m, holding.Value);

        // Wykup w terminie: 10 075 zł brutto, podatek Belki 19% od 75 zł odsetek = 14,25 zł.
        var tx = (await host.Bonds.RedeemAsync(userId, account.Id, account.SecuritiesAccounts[0].Id, holding.Instrument.Id, 100, TestHost.Today, null)).Value;
        Assert.Equal(10075m, tx.GrossAmount);
        Assert.Equal(0m, tx.Fee);
        Assert.Equal(14.25m, tx.Tax);
        Assert.Equal(100.75m, tx.Price);

        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        Assert.Equal(2000m + 10000m - 10000m + 10075m - 14.25m, snapshot.CashPln);
    }

    [Fact]
    public async Task RefreshOffer_adds_only_missing_series()
    {
        var (host, _, _) = await CreateAsync();
        using var disposeHost = host;
        host.Offer.Offer.AddRange(
        [
            new TreasuryBondSeries { Series = "COI0928", BondType = TreasuryBondType.Coi, FirstPeriodRate = 9.99m, Margin = 1.5m },
            new TreasuryBondSeries { Series = "EDO1035", BondType = TreasuryBondType.Edo, FirstPeriodRate = 5.60m, Margin = 2.0m, EarlyRedemptionFee = 3m },
        ]);

        Assert.Equal(1, await host.Bonds.RefreshOfferAsync());

        var series = await host.Bonds.GetSeriesAsync();
        Assert.Equal(["COI0928", "EDO1035"], series.Select(s => s.Series));
        Assert.Equal(6.20m, series[0].FirstPeriodRate); // istniejąca seria bez zmian
        Assert.NotNull(series[1].InstrumentId);
    }

    [Fact]
    public async Task Series_bought_while_the_source_was_unavailable_is_completed_from_the_offer_or_its_card_once_the_source_is_back()
    {
        var (host, _, _) = await CreateAsync(saveSeries: false);
        using var disposeHost = host;
        var ola = await host.RegisterAsync("ola"); // nie administrator - parametry nowej serii tylko ze źródła
        var account = await host.CreateAccountAsync(ola.Id, "Obligacje Oli", BrokerKind.TreasuryBonds);
        await host.DepositAsync(ola.Id, account, 2000m, new DateTime(2024, 9, 2));
        host.Offer.Failure = new BondOfferUnavailableException("obligacjeskarbowe.pl nie odpowiada.");

        var coi = await host.Bonds.PurchaseAsync(ola.Id, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        var edo = await host.Bonds.PurchaseAsync(ola.Id, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 3, PurchaseDate = PurchaseDate });
        var more = await host.Bonds.PurchaseAsync(ola.Id, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "EDO0934", Quantity = 1, PurchaseDate = PurchaseDate });

        // Zakupy zapisane z seriami bez parametrów (wycena po koszcie), a komunikat mówi o niedostępnym źródle - także przy kolejnym zakupie
        // serii już zapisanej - zamiast o tym, że strona nie podaje parametrów.
        Assert.All(new[] { coi, edo, more }, r => Assert.Contains(r.Warnings, w => w.Contains("chwilowo niedostępne", StringComparison.Ordinal)
                                                                             && w.Contains("uzupełnią się same", StringComparison.Ordinal)));
        Assert.All(new[] { coi, edo, more }, r => Assert.DoesNotContain(r.Warnings, w => w.Contains("nie podaje", StringComparison.Ordinal)));
        var bare = (await host.Bonds.GetSeriesAsync()).ToDictionary(s => s.Series);
        Assert.Equal(2, bare.Count);
        Assert.All(bare.Values, s => Assert.Equal(0m, s.FirstPeriodRate));
        Assert.All(await host.Bonds.GetHoldingsAsync(ola.Id, ola.Id), h => Assert.Null(h.Valuation));

        // Odświeżenie przy wciąż niedostępnym źródle: jedna nieudana próba karty serii i koniec - bez czekania na każdą serię.
        host.Offer.SeriesRequests.Clear();
        Assert.Equal(0, await host.Bonds.RefreshOfferAsync());
        Assert.Single(host.Offer.SeriesRequests);

        // Źródło znów działa: COI0928 jest w bieżącej ofercie, EDO0934 - już tylko na swojej karcie.
        host.Offer.Failure = null;
        host.Offer.Offer.Add(new TreasuryBondSeries
        {
            Series = "COI0928", BondType = TreasuryBondType.Coi, FirstPeriodRate = 6.20m, Margin = 1.50m, EarlyRedemptionFee = 2.00m, Source = "obligacjeskarbowe.pl",
        });
        host.Offer.SeriesPages["EDO0934"] = new TreasuryBondSeries
        {
            Series = "EDO0934", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.55m, Margin = 2.00m, EarlyRedemptionFee = 3.00m, Source = "obligacjeskarbowe.pl",
        };

        Assert.Equal(2, await host.Bonds.RefreshOfferAsync());

        var completed = (await host.Bonds.GetSeriesAsync()).ToDictionary(s => s.Series);
        Assert.Equal((6.20m, 1.50m, 2.00m), (completed["COI0928"].FirstPeriodRate, completed["COI0928"].Margin, completed["COI0928"].EarlyRedemptionFee));
        Assert.Equal((6.55m, 2.00m, 3.00m), (completed["EDO0934"].FirstPeriodRate, completed["EDO0934"].Margin, completed["EDO0934"].EarlyRedemptionFee));
        Assert.All(completed.Values, s => Assert.Equal((bare[s.Series].Id, bare[s.Series].InstrumentId), (s.Id, s.InstrumentId)));
        Assert.All(await host.Bonds.GetHoldingsAsync(ola.Id, ola.Id), h => Assert.NotNull(h.Valuation));
        Assert.Equal(1, await host.Bonds.BookCouponsAsync(ola.Id)); // kupon COI za pierwszy rok - przy serii bez parametrów żaden
        Assert.Equal(0, await host.Bonds.RefreshOfferAsync()); // uzupełnionych serii oferta już nie zmienia
    }

    [Fact]
    public async Task Import_tells_an_unavailable_source_from_missing_parameters_and_completes_the_series_once_the_source_is_back()
    {
        using var host = new TestHost();
        host.Offer.Failure = new BondOfferUnavailableException("obligacjeskarbowe.pl nie odpowiada.");

        var (instrument, whileDown) = await host.Bonds.EnsureSeriesForImportAsync("EDO0335");

        Assert.Contains("chwilowo niedostępne", whileDown, StringComparison.Ordinal);
        Assert.Equal(0m, Assert.Single(await host.Bonds.GetSeriesAsync()).FirstPeriodRate);

        // Źródło działa, ale serii nie zna albo podaje samą marżę - wtedy brakuje parametrów, a nie dostępu do źródła.
        host.Offer.Failure = null;
        host.Offer.SeriesPages["ROS0625"] = new TreasuryBondSeries
        {
            Series = "ROS0625", BondType = TreasuryBondType.Ros, Margin = 1.75m, EarlyRedemptionFee = 2m, Source = "obligacjeskarbowe.pl (bez oprocentowania I okresu)",
        };
        Assert.Contains("brak parametrów", (await host.Bonds.EnsureSeriesForImportAsync("ROD0537")).Warning, StringComparison.Ordinal);
        Assert.Contains("nie podaje oprocentowania", (await host.Bonds.EnsureSeriesForImportAsync("ROS0625")).Warning, StringComparison.Ordinal);

        // Kolejny import serii zapisanej bez parametrów uzupełnia ją ze źródła - ta sama seria w katalogu i ten sam walor.
        host.Offer.SeriesPages["EDO0335"] = new TreasuryBondSeries
        {
            Series = "EDO0335", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.25m, Margin = 2.00m, EarlyRedemptionFee = 3m, Source = "obligacjeskarbowe.pl",
        };
        var (again, warning) = await host.Bonds.EnsureSeriesForImportAsync("edo0335");

        Assert.Null(warning);
        Assert.Equal(instrument.Id, again.Id);
        var series = (await host.Bonds.GetSeriesAsync()).Single(s => s.Series == "EDO0335");
        Assert.Equal((6.25m, 2.00m, "obligacjeskarbowe.pl", (Guid?)instrument.Id), (series.FirstPeriodRate, series.Margin, series.Source, series.InstrumentId));

        // Odświeżenie oferty pyta o karty serii bez oprocentowania I okresu - także z samą marżą; gdy karta je już podaje (np. stopa odczytana
        // z opisu starszej karty), seria się uzupełnia, a uzupełnionej karty już nie pobiera.
        host.Offer.SeriesPages["ROS0625"] = new TreasuryBondSeries
        {
            Series = "ROS0625", BondType = TreasuryBondType.Ros, FirstPeriodRate = 2.80m, Margin = 1.75m, EarlyRedemptionFee = 2m, Source = "obligacjeskarbowe.pl",
        };
        host.Offer.SeriesRequests.Clear();
        Assert.Equal(1, await host.Bonds.RefreshOfferAsync());
        Assert.Equal(["ROD0537", "ROS0625"], host.Offer.SeriesRequests.Order(StringComparer.Ordinal));
        var ros = (await host.Bonds.GetSeriesAsync()).Single(s => s.Series == "ROS0625");
        Assert.Equal((2.80m, 1.75m, "obligacjeskarbowe.pl"), (ros.FirstPeriodRate, ros.Margin, ros.Source));
        host.Offer.SeriesRequests.Clear();
        Assert.Equal(0, await host.Bonds.RefreshOfferAsync());
        Assert.Equal(["ROD0537"], host.Offer.SeriesRequests);
    }

    [Fact]
    public async Task Catalog_quotes_value_held_series_from_their_lots_and_unheld_ones_from_the_first_sale_day()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.DepositAsync(userId, account, 10_000m, new DateTime(2024, 9, 3));
        await host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO0934", FirstPeriodRate = 6.80m, Margin = 2.00m });
        await host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "ROS0930", FirstPeriodRate = 6.75m, Margin = 2.00m });
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 10, PurchaseDate = PurchaseDate });
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput { BrokerAccountId = account.Id, Series = "COI0928", Quantity = 30, PurchaseDate = PurchaseDate.AddDays(10) });
        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "ROS0930", Quantity = 5, PurchaseDate = PurchaseDate.AddDays(3), OutsidePortfolio = true, HolderLabel = "Zosia",
        });
        var instruments = host.Get<IInstrumentRepository>();
        await instruments.AddAsync(new Instrument { Symbol = "TOS0128", Name = "TOS0128", Type = InstrumentType.TreasuryBond, Currency = "PLN" }); // bez serii w katalogu
        var bonds = (await instruments.GetAllAsync()).Where(i => i.Type == InstrumentType.TreasuryBond).ToDictionary(i => i.Symbol);
        var cpi = await host.Bonds.GetCpiTableAsync();
        var series = (await host.Bonds.GetSeriesAsync()).ToDictionary(s => s.Series);
        decimal Unit(string code, DateOnly purchase, DateOnly asOf) => TreasuryBondCalculator.Value(series[code].ToParameters(), purchase, asOf, cpi).Value;

        var quotes = await host.Bonds.GetUnitQuotesAsync(userId, userId, bonds.Values);

        // Posiadana seria: średnia z partii ważona liczbą sztuk, każda partia od swojego dnia zakupu (10 szt. po 100,44 i 30 szt. po 100,32).
        var today = TestHost.Today;
        var coi = quotes[bonds["COI0928"].Id];
        Assert.Equal(100.44m, Unit("COI0928", PurchaseDate, today));
        Assert.Equal(Math.Round((10 * 100.44m + 30 * Unit("COI0928", PurchaseDate.AddDays(10), today)) / 40, 4), coi.Value);
        Assert.Equal(Math.Round((10 * Unit("COI0928", PurchaseDate, today.AddDays(-1)) + 30 * Unit("COI0928", PurchaseDate.AddDays(10), today.AddDays(-1))) / 40, 4),
            coi.PreviousValue);
        Assert.True(coi.Held && coi.Value > coi.PreviousValue);
        // Seria tylko w partiach poza portfelem (np. obligacje dziecka) też jest posiadana - wyceniana z nich.
        Assert.Equal(new BondUnitQuote(Unit("ROS0930", PurchaseDate.AddDays(3), today), Unit("ROS0930", PurchaseDate.AddDays(3), today.AddDays(-1)), true),
            quotes[bonds["ROS0930"].Id]);
        // Nieposiadana: obligacja kupiona w pierwszym dniu sprzedaży serii (EDO0934 - wrzesień 2024).
        var firstSaleDay = new DateOnly(2024, 9, 1);
        Assert.Equal(new BondUnitQuote(Unit("EDO0934", firstSaleDay, today), Unit("EDO0934", firstSaleDay, today.AddDays(-1)), false), quotes[bonds["EDO0934"].Id]);
        Assert.Equal(new BondUnitQuote(null, null, false), quotes[bonds["TOS0128"].Id]);

        // Kurs trafia do kopii waloru (zmiana dzienna z wartości wczorajszej) - wspólny wpis katalogu zostaje bez notowania.
        var view = coi.ApplyTo(bonds["COI0928"]);
        Assert.Equal((coi.Value, coi.PreviousValue), (view.LastPrice, view.PreviousClose));
        Assert.True(view.DayChangePercent is > 0m and < 0.05m);
        Assert.Null(bonds["COI0928"].LastPrice);
        Assert.Same(bonds["TOS0128"], quotes[bonds["TOS0128"].Id].ApplyTo(bonds["TOS0128"]));

        // Dzień wypłaty kuponu (4,60 zł za 2. rok): wartość wraca do 100 zł, ale kupon nie jest stratą - zmiana to odsetki jednego dnia.
        // Wykup zdejmuje najstarsze obligacje - zostaje 10 szt. z 20.09.2024, z kuponem 20.09.2026.
        await host.Bonds.RedeemAsync(userId, account.Id, account.SecuritiesAccounts[0].Id, bonds["COI0928"].Id, 30, today, null);
        host.Time.SetUtcNow(new DateTimeOffset(2026, 9, 20, 10, 0, 0, TimeSpan.Zero));
        var couponDay = (await host.Bonds.GetUnitQuotesAsync(userId, userId, bonds.Values))[bonds["COI0928"].Id];
        Assert.Equal(new BondUnitQuote(100m, 104.59m - 4.60m, true), couponDay);
        Assert.Equal(0.01m, Math.Round(couponDay.ApplyTo(bonds["COI0928"]).DayChangePercent!.Value, 2));
    }

    [Fact]
    public void Annual_return_compounds_for_capitalized_bonds_after_the_first_year_and_is_simple_for_coupons_and_in_the_first_year()
    {
        var purchase = new DateOnly(2024, 9, 23);
        var cpi = new CpiTable([(2025, 7, 103.1m)]); // II okres: inflacja 3,1% + marża
        static Lot TenBonds(DateOnly purchase) => new()
        {
            OpenDate = purchase.ToDateTime(TimeOnly.MinValue), OriginalQuantity = 10, Quantity = 10, UnitPrice = 100m, TotalCost = 1000m,
        };
        decimal? Rate(TreasuryBondParameters p, DateOnly asOf) =>
            new BondHoldingView(TenBonds(purchase), new Instrument { Symbol = "X" }, null, "Konto", TreasuryBondCalculator.Value(p, purchase, asOf, cpi), null, null)
                .AnnualReturn is { } r ? Math.Round(r, 4) : null;
        var edo = new TreasuryBondParameters(TreasuryBondType.Edo, 6.55m, 1.50m);
        var coi = new TreasuryBondParameters(TreasuryBondType.Coi, 5.00m, 1.25m);

        // EDO po dwóch latach: 100 × 1,0655 × 1,046 = 111,45 zł - średnio 5,57% rocznie z procentem składanym (√1,1145 - 1).
        Assert.Equal(0.0557m, Rate(edo, new DateOnly(2026, 9, 23)));
        // W pierwszym roku - prosta, równa oprocentowaniu: po 100 dniach 101,79 zł → 1,79% × 365/100 = 6,53%.
        Assert.Equal(0.0653m, Rate(edo, purchase.AddDays(100)));
        // COI po roku i 22 dniach: kupon 5 zł wypłacony, wartość 100,26 zł (4,35% za 22 dni) - kupony nie procentują: 5,26% / 1,0603 roku = 4,96%.
        Assert.Equal(0.0496m, Rate(coi, new DateOnly(2025, 10, 15)));
        Assert.Null(Rate(edo, purchase)); // dzień zakupu - bez stopy
    }

    [Fact]
    public async Task Final_coi_coupon_already_included_in_imported_maturity_redemption_is_not_booked_again()
    {
        using var host = new TestHost(); // 15.10.2025
        var user = await host.RegisterAsync("jan");
        var importedAcc = await host.CreateAccountAsync(user.Id, "Obligacje import", BrokerKind.TreasuryBonds);
        var manualAcc = await host.CreateAccountAsync(user.Id, "Obligacje ręczne", BrokerKind.TreasuryBonds);
        await host.DepositAsync(user.Id, importedAcc, 1000m, new DateTime(2021, 9, 1));
        await host.DepositAsync(user.Id, manualAcc, 1000m, new DateTime(2021, 9, 1));
        await host.Get<IInflationRepository>().UpsertAsync([
            new InflationRate { Year = 2022, Month = 7, CpiIndex = 115.6m },
            new InflationRate { Year = 2023, Month = 7, CpiIndex = 110.8m },
            new InflationRate { Year = 2024, Month = 7, CpiIndex = 104.2m },
        ]);
        await host.Bonds.SaveSeriesAsync(user.Id, new TreasuryBondSeries { Series = "COI0925", FirstPeriodRate = 1.30m, Margin = 0.75m, EarlyRedemptionFee = 0.70m });

        var buyDate = new DateOnly(2021, 9, 10);
        var boughtImported = await host.Bonds.PurchaseAsync(user.Id, new BondPurchaseInput { BrokerAccountId = importedAcc.Id, Series = "COI0925", Quantity = 10, PurchaseDate = buyDate });
        var boughtManual = await host.Bonds.PurchaseAsync(user.Id, new BondPurchaseInput { BrokerAccountId = manualAcc.Id, Series = "COI0925", Quantity = 10, PurchaseDate = buyDate });
        var instrumentId = boughtImported.Value.InstrumentId!.Value;

        // Na obu kontach zaksięgowano kupony z pierwszych 3 lat.
        foreach (var acc in new[] { importedAcc, manualAcc })
        {
            foreach (var year in new[] { 2022, 2023, 2024 })
            {
                await host.Transactions.CreateAsync(user.Id, new TransactionInput
                {
                    Type = TransactionType.Interest, BrokerAccountId = acc.Id, CashAccountId = acc.CashAccounts[0].Id,
                    InstrumentId = instrumentId, Date = new DateTime(year, 9, 10), GrossAmount = 50m, Tax = 9.5m,
                });
            }
        }

        // Konto z importu PKO: wykup w terminie obejmuje już odsetki za 4. rok (nominał 1000 + odsetki 49,50).
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Redemption, BrokerAccountId = importedAcc.Id, CashAccountId = importedAcc.CashAccounts[0].Id,
            SecuritiesAccountId = importedAcc.SecuritiesAccounts[0].Id, InstrumentId = instrumentId,
            Date = new DateTime(2025, 9, 10), Quantity = 10, Price = 104.95m, GrossAmount = 1049.50m, Tax = 9.41m,
        });

        // Konto ręczne: wykup przez RedeemAsync wypłaca sam nominał (1000 zł), więc kupon za 4. rok powinien się zaksięgować.
        await host.Bonds.RedeemAsync(user.Id, manualAcc.Id, manualAcc.SecuritiesAccounts[0].Id, boughtManual.Value.InstrumentId!.Value,
            10, new DateOnly(2025, 9, 10), null);

        Assert.Equal(1, await host.Bonds.BookCouponsAsync(user.Id));

        var importedInterests = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { BrokerAccountId = importedAcc.Id, Type = TransactionType.Interest });
        var manualInterests = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { BrokerAccountId = manualAcc.Id, Type = TransactionType.Interest });
        Assert.Equal(3, importedInterests.Count);
        Assert.Equal(4, manualInterests.Count);
        Assert.Contains(manualInterests, t => t.Date == new DateTime(2025, 9, 10) && t.Note!.Contains("okres 4", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Chart_joins_series_into_groups_when_there_are_more_series_than_layers()
    {
        var (host, userId, account) = await CreateAsync();
        using var disposeHost = host;
        await host.DepositAsync(userId, account, 20_000m, new DateTime(2015, 1, 2));

        async Task BuyAsync(string series, DateOnly date) => await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = series, Quantity = 1, PurchaseDate = date, FirstPeriodRate = 6.00m, Margin = 1.25m,
        });

        // Do 10 serii - każda jest osobną warstwą wykresu.
        string[] edo = ["EDO0934", "EDO1034", "EDO1134", "EDO1234", "EDO0135", "EDO0235", "EDO0335"];
        for (var i = 0; i < edo.Length; i++)
        {
            await BuyAsync(edo[i], new DateOnly(2024, 9, 10).AddMonths(i));
        }

        var few = await host.Bonds.GetChartAsync(await host.Bonds.GetHoldingsAsync(userId, userId), 4m);
        Assert.Equal((BondChartGrouping.Series, 7), (few.Grouping, few.SeriesCount));
        Assert.Equal(edo.Order(StringComparer.Ordinal), few.Series.Select(s => s.Name));

        // 12 serii - warstwy według rodzaju i roku wykupu; suma warstw w każdym dniu to nadal linia „Łącznie”.
        string[] coi = ["COI0928", "COI1028", "COI1128", "COI1228", "COI0129"];
        for (var i = 0; i < coi.Length; i++)
        {
            await BuyAsync(coi[i], new DateOnly(2024, 9, 12).AddMonths(i));
        }

        var grouped = await host.Bonds.GetChartAsync(await host.Bonds.GetHoldingsAsync(userId, userId), 4m);
        Assert.Equal((BondChartGrouping.TypeAndMaturityYear, 12), (grouped.Grouping, grouped.SeriesCount));
        Assert.Equal(["COI 2028", "COI 2029", "EDO 2034", "EDO 2035"], grouped.Series.Select(s => s.Name));
        Assert.True(grouped.Series.Count <= BondChartData.MaxSeries);
        Assert.All(grouped.Total, point => Assert.Equal(point.Value,
            grouped.Series.Sum(s => s.Points.Where(p => p.Date == point.Date).Sum(p => p.Value))));
        // Te same partie w grupach i osobno dają tę samą linię „Łącznie” co wcześniej same EDO plus COI.
        Assert.True(grouped.Total.Last(p => p.Date <= new DateOnly(2025, 10, 15)).Value > few.Total.Last(p => p.Date <= new DateOnly(2025, 10, 15)).Value);

        // Więcej niż 10 grup „rodzaj i rok wykupu” (EDO z wykupem w latach 2027-2035, COI 2026-2029) - warstwy według samego rodzaju.
        for (var year = 2017; year <= 2023; year++)
        {
            await BuyAsync($"EDO05{(year + 10) % 100:00}", new DateOnly(year, 5, 10));
        }

        await BuyAsync("COI0526", new DateOnly(2022, 5, 10));
        await BuyAsync("COI0527", new DateOnly(2023, 5, 10));
        var byType = await host.Bonds.GetChartAsync(await host.Bonds.GetHoldingsAsync(userId, userId), 4m);
        Assert.Equal((BondChartGrouping.Type, 21), (byType.Grouping, byType.SeriesCount));
        Assert.Equal(["COI", "EDO"], byType.Series.Select(s => s.Name));
    }

    [Fact]
    public async Task Purchase_can_add_missing_cash_deposit_before_buying_bonds()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var userId = user.Id;
        var account = await host.CreateAccountAsync(userId, "Obligacje", BrokerKind.TreasuryBonds);
        await host.Bonds.SaveSeriesAsync(userId, new TreasuryBondSeries { Series = "EDO1035", FirstPeriodRate = 6.25m, Margin = 1.50m, EarlyRedemptionFee = 2.00m });

        // 1) Puste konto (0 zł): dopisuje dokładnie kwotę zakupu (1000 zł), brak ostrzeżenia o ujemnym saldzie.
        Assert.Equal(0m, (await host.Bonds.GetPlnCashBalancesAsync(userId))[account.Id]);
        var first = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO1035", Quantity = 10, PurchaseDate = new DateOnly(2025, 10, 10),
            AddMissingCashDeposit = true,
        });
        Assert.Empty(first.Warnings);
        Assert.Equal(0m, (await host.Bonds.GetPlnCashBalancesAsync(userId))[account.Id]);
        var deposits = await host.Transactions.GetAsync(userId, userId, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.Deposit });
        Assert.Equal(1000m, Assert.Single(deposits).Transaction.GrossAmount);

        // 2) Częściowe saldo (300 zł) + zakup w drodze zamiany (10 × 99,90 = 999 zł): dopisuje wyłącznie brakujące 699 zł.
        await host.DepositAsync(userId, account, 300m, new DateTime(2025, 10, 11));
        var second = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO1035", Quantity = 10, PurchaseDate = new DateOnly(2025, 10, 12),
            IsRollover = true, RolloverPrice = 99.90m, AddMissingCashDeposit = true,
        });
        Assert.Empty(second.Warnings);
        Assert.Equal(0m, (await host.Bonds.GetPlnCashBalancesAsync(userId))[account.Id]);
        deposits = await host.Transactions.GetAsync(userId, userId, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.Deposit });
        Assert.Contains(deposits, d => d.Transaction.GrossAmount == 699m && d.Date == new DateTime(2025, 10, 12));

        // 3) Wystarczające saldo (1500 zł): nie dopisuje żadnej dodatkowej wpłaty.
        await host.DepositAsync(userId, account, 1500m, new DateTime(2025, 10, 13));
        var depositCountBefore = (await host.Transactions.GetAsync(userId, userId, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.Deposit })).Count;
        var third = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO1035", Quantity = 10, PurchaseDate = new DateOnly(2025, 10, 14),
            AddMissingCashDeposit = true,
        });
        Assert.Empty(third.Warnings);
        Assert.Equal(500m, (await host.Bonds.GetPlnCashBalancesAsync(userId))[account.Id]);
        Assert.Equal(depositCountBefore, (await host.Transactions.GetAsync(userId, userId, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.Deposit })).Count);

        // 4) Saldo już ujemne (-200 zł po zakupie bez wpłaty): kolejny zakup z AddMissingCashDeposit dopisuje tylko koszt bieżącego zakupu (500 zł).
        var withoutDeposit = await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO1035", Quantity = 7, PurchaseDate = new DateOnly(2025, 10, 14),
            AddMissingCashDeposit = false,
        });
        Assert.NotEmpty(withoutDeposit.Warnings);
        Assert.Equal(-200m, (await host.Bonds.GetPlnCashBalancesAsync(userId))[account.Id]);

        await host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, Series = "EDO1035", Quantity = 5, PurchaseDate = new DateOnly(2025, 10, 15),
            AddMissingCashDeposit = true,
        });
        Assert.Equal(-200m, (await host.Bonds.GetPlnCashBalancesAsync(userId))[account.Id]);
        deposits = await host.Transactions.GetAsync(userId, userId, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.Deposit });
        Assert.Contains(deposits, d => d.Transaction.GrossAmount == 500m && d.Date == new DateTime(2025, 10, 15));

        // 5) Odrzucony zakup (np. obcy rachunek papierów): nie zostawia osieroconej wpłaty w bazie.
        var depositsBeforeInvalid = deposits.Count;
        await Assert.ThrowsAsync<DomainException>(() => host.Bonds.PurchaseAsync(userId, new BondPurchaseInput
        {
            BrokerAccountId = account.Id, SecuritiesAccountId = Guid.NewGuid(), Series = "EDO1035", Quantity = 10, PurchaseDate = new DateOnly(2025, 10, 15),
            AddMissingCashDeposit = true,
        }));
        Assert.Equal(depositsBeforeInvalid, (await host.Transactions.GetAsync(userId, userId, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.Deposit })).Count);
    }
}
