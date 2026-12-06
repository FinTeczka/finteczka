using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Goals;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Portfolio.Analytics;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Demo;

/// <summary>
/// Fikcyjne dane konta demonstracyjnego: rachunki maklerskie (XTB, IBKR, mBank, IKE, IKZE), obligacje skarbowe, strata podatkowa
/// z lat ubiegłych, konta bankowe z lokatami i 14-miesięczną historią wydatków, nieruchomości z mediami i kredytem hipotecznym,
/// cele finansowe, docelowa alokacja portfela oraz czerwona teczka. Daty liczą się od dziś, więc <see cref="DemoAccountService"/> zakłada dane
/// przy tworzeniu konta demo i od nowa przy każdym odświeżeniu (<see cref="DemoAccountService.RefreshStaleDataAsync"/>).
/// </summary>
public sealed class DemoDataSeeder(
    ImportService import,
    AccountService accounts,
    BondService bonds,
    TransactionService transactions,
    RedFolderService redFolder,
    ITaxLossRepository taxLosses,
    BankService bank,
    IBankRepository bankRepository,
    RecurringChargeService recurringCharges,
    EstateService estates,
    NetWorthService netWorth,
    GoalsService goals,
    PortfolioAnalyticsService analytics,
    SettingsService settings,
    IInstrumentRepository instruments,
    IAppClock clock,
    ILogger<DemoDataSeeder> logger) : IDemoDataSeeder
{
    private const decimal DemoEurPlnRate = 4.28m;

    /// <summary>
    /// 1 - rachunki z importerów demonstracyjnych, obligacje i czerwona teczka; 2 - operacje bieżącego roku, IKE i IKZE, strata z lat ubiegłych,
    /// konta bankowe z wydatkami i lokatami, nieruchomości z kredytem, cele i docelowa struktura; 3 - ruchomości (kruszce, biżuteria, samochód),
    /// osoby uprawnione przy IKE i IKZE, praca w teczce i wpisy teczki z danych programu; 4 - wydatki bez jednakowych zakupów w odstępie roku
    /// (monitor raz, prezenty co roku w innej kwocie - inaczej byłyby w teczce subskrypcją „co rok”); 5 - wyjazd wakacyjny i prezenty w kwotach
    /// różnych rok do roku o ponad jedną piątą (zbliżone kwoty w odstępie roku to dla teczki opłata roczna po zmianie ceny); 6 - lista stałych
    /// obciążeń w Wydatkach (wykryte, rachunki powiązane z odbiorcą, usługa wpisana ręcznie, notatki dla bliskich).
    /// Po zmianie zestawu danych - kolejny numer.
    /// </summary>
    public int DataVersion => 6;

    private static readonly (TreasuryBondType Type, DateOnly Date, int Quantity, decimal FirstPeriodRate, decimal Margin, decimal Fee)[] FixedDemoBonds =
    [
        (TreasuryBondType.Edo, new DateOnly(2017, 3, 15), 30, 2.70m, 1.50m, 2.00m),
        (TreasuryBondType.Edo, new DateOnly(2020, 6, 10), 40, 1.70m, 1.00m, 2.00m),
        (TreasuryBondType.Edo, new DateOnly(2022, 10, 20), 20, 7.25m, 1.25m, 2.00m),
        (TreasuryBondType.Edo, new DateOnly(2024, 9, 13), 80, 6.55m, 2.00m, 3.00m),
        (TreasuryBondType.Coi, new DateOnly(2025, 8, 24), 50, 5.75m, 1.50m, 2.00m),
    ];

    public async Task SeedAsync(Guid userId, CancellationToken ct = default)
    {
        var today = clock.Today;

        // 1. Rachunki maklerskie (2 lata operacji, w tym bieżący rok do PIT-38, PIT/ZG i dywidend zagranicznych).
        ITransactionImporter[] demo = [new XtbMockImporter(today), new IbkrMockImporter(today), new MBankMockImporter(today)];
        foreach (var importer in demo)
        {
            var parsed = await importer.ParseAsync(Stream.Null, "demo", ct);
            await import.CommitAsync(new ImportCommitRequest
            {
                OwnerUserId = userId,
                FileName = $"dane demonstracyjne - {importer.DisplayName}",
                Parsed = parsed,
                ResolveInstrumentsOnline = false,
            }, ct);
        }

        // 2. Konta emerytalne IKE oraz IKZE (pokazują limity roczne i zwolnienie z PIT-38 w Podatkach).
        await SeedRetirementAccountsAsync(userId, today, ct);

        // 3. Obligacje skarbowe: EDO, COI, TOS (stałoprocentowe) oraz ROR (miesięczne kupony).
        var bondsAccount = await accounts.CreateAsync(userId, new AccountInput
        {
            Name = "Obligacje skarbowe",
            Broker = BrokerKind.TreasuryBonds,
            Wrapper = AccountWrapper.Standard,
            BaseCurrency = "PLN",
            Color = "#059669",
            InstitutionContact = "PKO BP, infolinia 800 302 302",
        }, ct);
        await AddDemoBondsAsync(userId, bondsAccount, today, ct);
        await bonds.BookCouponsAsync(userId, ct);

        // 4. Strata z kapitałów pieniężnych z lat ubiegłych (częściowo odliczona w zeszłym roku - reszta widoczna w PIT-38 i symulatorze).
        await SeedTaxLossAsync(userId, today, ct);

        // 5. Wydatki: 3 konta bankowe, lokaty terminowe, 14 miesięcy operacji (kategorie, wpływy, przelewy własne, zwrot, podział kosztu) i stany kont.
        await SeedBankingAndExpensesAsync(userId, today, ct);

        // 5a. Stałe obciążenia: wykryte w operacjach, rachunki o zmiennej kwocie powiązane z odbiorcą i usługa opłacana spoza kont w programie.
        await SeedRecurringChargesAsync(userId, today, ct);

        // 6. Nieruchomości + powiązany kredyt hipoteczny z nadpłatą i zmianą oprocentowania.
        await SeedEstatesAndLoanAsync(userId, today, ct);

        // 6a. Ruchomości: złote i srebrne monety (wartość z notowań), pierścionek z wyceną i samochód z terminami.
        await SeedMovablesAsync(userId, today, ct);

        // 7. Wskaźniki i cele: plan wydatków (zasada 3% / 4%), docelowa alokacja (rebalansowanie) i 3 cele finansowe.
        await SeedPlanningAndGoalsAsync(userId, today, ct);

        // 8. Czerwona teczka dla bliskich (pełniejszy zestaw kategorii).
        await SeedRedFolderAsync(userId, ct);

        logger.LogInformation("Utworzono rozszerzone dane konta demonstracyjnego");
    }

    private async Task SeedRetirementAccountsAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var prevDate = new DateTime(today.Year - 1, 10, 15, 10, 0, 0);
        var currentDay = today.DayOfYear > 40 ? new DateOnly(today.Year, 2, 10) : new DateOnly(today.Year, 1, 2);
        if (currentDay > today)
        {
            currentDay = today;
        }

        var currDate = currentDay.ToDateTime(new TimeOnly(10, 0));

        var ike = await accounts.CreateAsync(userId, new AccountInput
        {
            Name = "mBank IKE (demo)",
            Broker = BrokerKind.MBank,
            Wrapper = AccountWrapper.Ike,
            BaseCurrency = "PLN",
            Color = "#2563EB",
            Beneficiaries = "Żona 50%, syn 25%, córka 25% (wskazanie złożone w mBanku)",
        }, ct);
        var ikze = await accounts.CreateAsync(userId, new AccountInput
        {
            Name = "XTB IKZE (demo)",
            Broker = BrokerKind.Xtb,
            Wrapper = AccountWrapper.Ikze,
            BaseCurrency = "PLN",
            Color = "#7C3AED",
            Beneficiaries = "Żona 100%",
        }, ct);

        var etf = await instruments.GetByQuoteSymbolAsync("ETFBW20TR.WA", ct);
        var pzu = await instruments.GetByQuoteSymbolAsync("PZU.WA", ct);
        var pkn = await instruments.GetByQuoteSymbolAsync("PKN.WA", ct);

        await transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Deposit, BrokerAccountId = ike.Id, CashAccountId = ike.CashAccounts[0].Id,
            Date = prevDate, GrossAmount = 12_000m, Note = "Wpłata na IKE (dane demonstracyjne)",
        }, ct);
        if (etf is not null)
        {
            await transactions.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Buy, BrokerAccountId = ike.Id, CashAccountId = ike.CashAccounts[0].Id,
                SecuritiesAccountId = ike.SecuritiesAccounts[0].Id, InstrumentId = etf.Id,
                Date = prevDate.AddDays(1), Quantity = 95m, Price = 114.50m, Fee = 25m,
            }, ct);
        }

        await transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Deposit, BrokerAccountId = ike.Id, CashAccountId = ike.CashAccounts[0].Id,
            Date = currDate, GrossAmount = 14_500m, Note = "Tegoroczna wpłata na IKE (dane demonstracyjne)",
        }, ct);
        if (pzu is not null)
        {
            await transactions.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Buy, BrokerAccountId = ike.Id, CashAccountId = ike.CashAccounts[0].Id,
                SecuritiesAccountId = ike.SecuritiesAccounts[0].Id, InstrumentId = pzu.Id,
                Date = currDate.AddMinutes(30), Quantity = 250m, Price = 51.20m, Fee = 29m,
            }, ct);
        }

        await transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Deposit, BrokerAccountId = ikze.Id, CashAccountId = ikze.CashAccounts[0].Id,
            Date = prevDate.AddDays(5), GrossAmount = 7_500m, Note = "Wpłata na IKZE (dane demonstracyjne)",
        }, ct);
        if (pkn is not null)
        {
            await transactions.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Buy, BrokerAccountId = ikze.Id, CashAccountId = ikze.CashAccounts[0].Id,
                SecuritiesAccountId = ikze.SecuritiesAccounts[0].Id, InstrumentId = pkn.Id,
                Date = prevDate.AddDays(6), Quantity = 110m, Price = 64.20m, Fee = 0m,
            }, ct);
        }

        await transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Deposit, BrokerAccountId = ikze.Id, CashAccountId = ikze.CashAccounts[0].Id,
            Date = currDate.AddMinutes(5), GrossAmount = 6_200m, Note = "Tegoroczna wpłata na IKZE (dane demonstracyjne)",
        }, ct);
        if (etf is not null)
        {
            await transactions.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Buy, BrokerAccountId = ikze.Id, CashAccountId = ikze.CashAccounts[0].Id,
                SecuritiesAccountId = ikze.SecuritiesAccounts[0].Id, InstrumentId = etf.Id,
                Date = currDate.AddMinutes(40), Quantity = 45m, Price = 123.00m, Fee = 0m,
            }, ct);
        }
    }

    /// <summary>Partie obligacji skarbowych (EDO, COI, TOS i ROR) - każda z wpłatą dzień wcześniej.</summary>
    private async Task AddDemoBondsAsync(Guid userId, BrokerAccount bondsAccount, DateOnly today, CancellationToken ct)
    {
        var dynamicBonds = new (TreasuryBondType Type, DateOnly Date, int Quantity, decimal FirstPeriodRate, decimal Margin, decimal Fee)[]
        {
            (TreasuryBondType.Tos, today.AddMonths(-8), 60, 5.95m, 0m, 1.00m),
            (TreasuryBondType.Ror, today.AddMonths(-4), 40, 5.75m, 0m, 0.50m),
        };

        foreach (var (type, date, quantity, firstPeriodRate, margin, fee) in FixedDemoBonds.Concat(dynamicBonds))
        {
            if (date > today)
            {
                continue;
            }

            var series = TreasuryBondSeries.SeriesCodeFor(type, date);
            await transactions.CreateAsync(userId, new TransactionInput
            {
                Type = TransactionType.Deposit,
                BrokerAccountId = bondsAccount.Id,
                CashAccountId = bondsAccount.CashAccounts[0].Id,
                Date = date.AddDays(-1).ToDateTime(new TimeOnly(9, 0)),
                GrossAmount = quantity * 100m,
                Note = $"Wpłata na zakup {series} (dane demonstracyjne)",
            }, ct);
            await bonds.PurchaseAsync(userId, new BondPurchaseInput
            {
                BrokerAccountId = bondsAccount.Id,
                Series = series,
                Quantity = quantity,
                PurchaseDate = date,
                FirstPeriodRate = firstPeriodRate,
                Margin = margin,
                EarlyRedemptionFee = fee,
            }, ct);
        }
    }

    private async Task SeedTaxLossAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var loss = new TaxLoss
        {
            OwnerUserId = userId,
            Year = today.Year - 2,
            Amount = 4_200m,
            Note = "Strata z transakcji giełdowych z wcześniejszego okresu (dane demonstracyjne)",
        };
        loss.SetDeductions(new Dictionary<int, decimal> { [today.Year - 1] = 1_800m });
        await taxLosses.AddAsync(loss, ct);
    }

    private async Task SeedBankingAndExpensesAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var main = await bank.SaveAccountAsync(userId, null, new BankAccountInput(
            "mBank eKonto", BankKind.MBank, Currencies.Pln, "PL 00 1140 2004 0000 3002 0000 1111"), ct);
        var savings = await bank.SaveAccountAsync(userId, null, new BankAccountInput(
            "PKO Konto Oszczędnościowe", BankKind.PkoBp, Currencies.Pln, "PL 00 1020 1026 0000 1202 0000 2222"), ct);
        var eur = await bank.SaveAccountAsync(userId, null, new BankAccountInput(
            "Revolut EUR", BankKind.Revolut, "EUR", "LT00 3250 0000 0000 3333"), ct);

        // Dwie aktywne lokaty terminowe pod kontem oszczędnościowym (widoczne w Majątku, Wydatkach i Kalendarzu).
        await bank.SaveDepositAsync(userId, null, new BankDepositInput(
            savings.Id, "Lokata 3M", 25_000m, today.AddDays(-45), today.AddDays(45), 5.20m), ct);
        await bank.SaveDepositAsync(userId, null, new BankDepositInput(
            savings.Id, "Lokata 6M", 30_000m, today.AddDays(-60), today.AddDays(120), 5.50m), ct);

        var rows = new List<BankTransaction>(320);
        var nowUtc = clock.UtcNow;
        var seq = 0;

        BankTransaction AddRow(BankAccount account, DateOnly date, decimal amount, BankTransactionKind kind, string description,
            string? counterparty, string? categoryKey, decimal? coveredAmount = null, string? note = null)
        {
            var amountPln = Currencies.IsPln(account.Currency) ? amount : MoneyMath.Round2(amount * DemoEurPlnRate);
            var row = new BankTransaction
            {
                OwnerUserId = userId,
                BankAccountId = account.Id,
                Date = date,
                Amount = amount,
                Currency = account.Currency,
                AmountPln = amountPln,
                Description = description,
                Counterparty = counterparty,
                CategoryKey = kind == BankTransactionKind.Transfer ? null : categoryKey,
                CategorySetByUser = categoryKey is not null,
                Kind = kind,
                KindSetByUser = true,
                CoveredAmount = coveredAmount,
                Note = note,
                ExternalId = $"demo-bank-{++seq}",
                ImportedAtUtc = nowUtc,
            };
            rows.Add(row);
            return row;
        }

        // Ostatnie 13 pełnych miesięcy + bieżący miesiąc do dziś.
        var currentMonthStart = new DateOnly(today.Year, today.Month, 1);
        for (var m = 13; m >= 0; m--)
        {
            var month = currentMonthStart.AddMonths(-m);
            var daysInMonth = DateTime.DaysInMonth(month.Year, month.Month);
            var isWinter = month.Month is 11 or 12 or 1 or 2 or 3;
            var jitter = (m * 37) % 11; // delikatna, powtarzalna zmienność kwot z miesiąca na miesiąc
            var evenYear = month.Year % 2 == 0;

            void OnDay(int day, Action<DateOnly> add)
            {
                var date = new DateOnly(month.Year, month.Month, Math.Min(day, daysInMonth));
                if (date <= today)
                {
                    add(date);
                }
            }

            // Wpływy miesięczne
            OnDay(10, d => AddRow(main, d, 11_800m, BankTransactionKind.Income, $"Wynagrodzenie za pracę {month:MM/yyyy}", "Firma Przykładowa Sp. z o.o.", "income.salary"));
            OnDay(10, d => AddRow(main, d, 2_750m, BankTransactionKind.Income, $"Czynsz za wynajem mieszkania {month:MM.yyyy}", "Najemca (Kraków)", "income.other"));
            OnDay(28, d => AddRow(savings, d, 112.40m + jitter * 3.15m, BankTransactionKind.Income, "Kapitalizacja odsetek", "PKO BP", "income.interest"));
            if (month.Month is 6 or 12)
            {
                OnDay(18, d => AddRow(main, d, 2_400m, BankTransactionKind.Income, "Premia półroczna", "Firma Przykładowa Sp. z o.o.", "income.salary"));
            }

            // Przelew własny na oszczędności (wyłączany z wydatków)
            OnDay(11, d =>
            {
                AddRow(main, d, -2_500m, BankTransactionKind.Transfer, "Przelew własny na konto oszczędnościowe", "Jan Demo", null);
                AddRow(savings, d, 2_500m, BankTransactionKind.Transfer, "Przelew własny z mBank eKonto", "Jan Demo", null);
            });

            // Stałe rachunki, raty i podatki
            OnDay(5, d => AddRow(main, d, -2_180m, BankTransactionKind.Expense, "Rata kredytu hipotecznego", "PKO BP", "other.loans"));
            OnDay(7, d => AddRow(main, d, -89.00m, BankTransactionKind.Expense, "Internet światłowodowy", "Orange Polska", "communication.internet"));
            OnDay(8, d => AddRow(main, d, -55.00m, BankTransactionKind.Expense, "Abonament telefoniczny", "Play", "communication.phone"));
            OnDay(12, d => AddRow(main, d, -(275m + (isWinter ? 65m : 0m) + jitter * 4m), BankTransactionKind.Expense, "Faktura za energię elektryczną", "PGE Obrót", "housing.electricity"));
            OnDay(14, d => AddRow(main, d, -(isWinter ? 460m + jitter * 12m : 145m + jitter * 5m), BankTransactionKind.Expense, "Faktura za gaz", "PGNiG", "housing.gas"));
            OnDay(15, d => AddRow(main, d, -78.00m, BankTransactionKind.Expense, "Opłata za gospodarowanie odpadami", "Gmina Piaseczno", "housing.waste"));
            if (month.Month % 2 == 0)
            {
                OnDay(16, d => AddRow(main, d, -(128m + jitter * 3m), BankTransactionKind.Expense, "Woda i ścieki - rozliczenie dwumiesięczne", "Wodociągi", "housing.water"));
            }

            OnDay(17, d => AddRow(main, d, -149.00m, BankTransactionKind.Expense, "Karnet na siłownię i basen", "Klub Sportowy", "recreation.sport"));
            OnDay(20, d => AddRow(main, d, -233.75m, BankTransactionKind.Expense, $"Ryczałt 8,5% od najmu za {month:MM.yyyy}", "Urząd Skarbowy (mikrorachunek)", "other.taxes"));
            OnDay(21, d => AddRow(eur, d, -19.99m, BankTransactionKind.Expense, "Subskrypcje cyfrowe i chmura", "Streaming / Cloud", "recreation.subscriptions"));

            // Codzienne wydatki: żywność, paliwo, restauracje, apteka, zakupy
            OnDay(3, d => AddRow(main, d, -(415m + jitter * 9m), BankTransactionKind.Expense, "Zakupy spożywcze", "Lidl", "food.groceries"));
            OnDay(9, d => AddRow(main, d, -(385m + jitter * 11m), BankTransactionKind.Expense, "Zakupy spożywcze", "Biedronka", "food.groceries"));
            OnDay(15, d => AddRow(main, d, -(460m + jitter * 8m), BankTransactionKind.Expense, "Zakupy tygodniowe i pieczywo", "Auchan / Piekarnia", "food.groceries"));
            OnDay(22, d => AddRow(main, d, -(430m + jitter * 10m), BankTransactionKind.Expense, "Zakupy spożywcze", "Dino", "food.groceries"));
            OnDay(27, d => AddRow(main, d, -(245m + jitter * 7m), BankTransactionKind.Expense, "Warzywa, owoce i drobne zakupy", "Warzywniak / Żabka", "food.groceries"));

            OnDay(6, d => AddRow(main, d, -(265m + jitter * 6m), BankTransactionKind.Expense, "Tankowanie paliwa", "ORLEN", "transport.fuel"));
            OnDay(19, d => AddRow(main, d, -(255m + jitter * 8m), BankTransactionKind.Expense, "Tankowanie paliwa", "BP", "transport.fuel"));

            OnDay(13, d => AddRow(main, d, -(145m + jitter * 9m), BankTransactionKind.Expense, "Obiad na mieście", "Restauracja Włoska", "restaurants"));
            OnDay(24, d => AddRow(main, d, -(125m + jitter * 6m), BankTransactionKind.Expense, "Kawiarnia i kolacja z dowozem", "Pyszne.pl / Kawiarnia", "restaurants"));

            OnDay(18, d => AddRow(main, d, -(92m + jitter * 7m), BankTransactionKind.Expense, "Apteka i suplementy", "Apteka DOZ", "health.pharmacy"));
            OnDay(25, d => AddRow(main, d, -(135m + jitter * 12m), BankTransactionKind.Expense, "Chemia domowa i kosmetyki", "Rossmann", "other.personal"));
            OnDay(26, d => AddRow(main, d, -(185m + jitter * 18m), BankTransactionKind.Expense, "Zakupy domowe i drobiazgi", "Allegro", "other.shopping"));

            // Wydatki okresowe i sezonowe (żeby wykres roczny był realistyczny)
            if (month.Month is 3 or 9)
            {
                OnDay(11, d => AddRow(main, d, -320m, BankTransactionKind.Expense, "Wizyta u stomatologa / badania", "Centrum Medyczne", "health.medical"));
            }

            if (month.Month is 4 or 10)
            {
                OnDay(20, d => AddRow(main, d, -640m, BankTransactionKind.Expense, "Serwis okresowy i wymiana opon", "Warsztat samochodowy", "transport.car"));
            }

            if (month.Month == 5)
            {
                OnDay(12, d => AddRow(main, d, -1_480m, BankTransactionKind.Expense, "Ubezpieczenie OC/AC samochodu", "PZU", "other.insurance"));
            }

            if (month.Month == 7)
            {
                // Wyjazd co roku inny: zbliżone kwoty w odstępie roku byłyby w czerwonej teczce opłatą „co rok” (granica: RecurringChargeDetector.YearlyTolerance).
                OnDay(15, d => AddRow(eur, d, -(evenYear ? 480m : 640m), BankTransactionKind.Expense, "Nocleg wakacyjny", "Hotel (Włochy)", "hotels"));
                OnDay(18, d => AddRow(eur, d, -(evenYear ? 290m : 180m), BankTransactionKind.Expense, "Bilety i atrakcje urlopowe", "Urlop letni", "recreation.travel"));
            }

            // Zakup jednorazowy tylko raz (13 miesięcy wstecz to ten sam miesiąc rok wcześniej), a prezenty co roku w wyraźnie innej kwocie - jednakowa
            // albo zbliżona kwota w odstępie roku byłaby w czerwonej teczce stałym obciążeniem „co rok”.
            if (month.Month == 11 && m < 12)
            {
                OnDay(22, d => AddRow(main, d, -1_290m, BankTransactionKind.Expense, "Monitor biurowy 27 cali", "x-kom", "household.electronics"));
            }

            if (month.Month == 12)
            {
                OnDay(14, d => AddRow(main, d, -(evenYear ? 760m : 1_180m), BankTransactionKind.Expense, "Prezenty świąteczne", "Księgarnia / Empik", "other.gifts"));
            }
        }

        // Przykład zwrotu częściowego zakupu (powiązanie RefundOfId) oraz wydatku dzielonego ze znajomymi (CoveredAmount).
        var purchaseDate = today.AddDays(-24);
        var refundDate = today.AddDays(-17);
        var clothingBuy = AddRow(main, purchaseDate, -389.00m, BankTransactionKind.Expense, "Kurtka i buty sportowe (zamówienie online)", "Zalando", "clothing");
        var clothingRefund = AddRow(main, refundDate, 149.00m, BankTransactionKind.Refund, "Zwrot części zamówienia (buty)", "Zalando", "income.refunds");
        clothingBuy.RefundedAmount = 149.00m;
        clothingRefund.RefundOfId = clothingBuy.Id;

        AddRow(main, today.AddDays(-12), -360.00m, BankTransactionKind.Expense, "Kolacja ze znajomymi", "Restauracja Rynek", "restaurants",
            coveredAmount: 180.00m, note: "Połowa rachunku oddana przez znajomych (BLIK)");

        await bankRepository.AddTransactionsAsync(rows, ct);

        // Stany kont bankowych na dziś - włączają konta i lokaty do Majątku netto i Celów.
        await netWorth.SetBankBalanceAsync(userId, main.Id, new BalanceAnchor(today, 18_450m), ct);
        await netWorth.SetBankBalanceAsync(userId, savings.Id, new BalanceAnchor(today, 32_800m), ct);
        await netWorth.SetBankBalanceAsync(userId, eur.Id, new BalanceAnchor(today, 1_450m), ct);
    }

    /// <summary>
    /// Lista stałych obciążeń (Wydatki → Stałe obciążenia) tak, jak prowadziłby ją użytkownik: „Wykryj stałe obciążenia”, do tego rachunki
    /// o zmiennej kwocie powiązane z odbiorcą z operacji, usługa wpisana ręcznie i notatki dla bliskich - widać je w czerwonej teczce i Kalendarzu.
    /// </summary>
    private async Task SeedRecurringChargesAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        await recurringCharges.DetectAsync(userId, ct);

        (string Payee, string Name, ChargeCadence Cadence, string? Note)[] bills =
        [
            ("PGE", "Prąd", ChargeCadence.Monthly, "Umowa na Jana - po przepisaniu licznika potrzebna nowa umowa ze sprzedawcą."),
            ("PGNiG", "Gaz", ChargeCadence.Monthly, null),
            ("Wodociągi", "Woda i ścieki", ChargeCadence.EveryTwoMonths, null),
        ];
        var payees = await recurringCharges.GetPayeesAsync(userId, ct: ct);
        foreach (var bill in bills)
        {
            if (payees.FirstOrDefault(p => p.Payee.Name.StartsWith(bill.Payee, StringComparison.OrdinalIgnoreCase)) is { Payee: var payee })
            {
                await recurringCharges.SaveAsync(userId, null,
                    new RecurringChargeInput(bill.Name, bill.Cadence, bill.Note, payee.BankAccountId, payee.PayeeKey, Currency: payee.Currency), ct);
            }
        }

        await recurringCharges.SaveAsync(userId, null, new RecurringChargeInput("Prenumerata tygodnika", ChargeCadence.Yearly,
            "Płacona kartą innego banku. Odnawia się sama - wypowiedzenie w panelu klienta wydawcy.", Amount: 349m, Currency: Currencies.Pln,
            NextDate: today.AddMonths(4)), ct);

        if ((await recurringCharges.GetAsync(userId, ct: ct)).Items.FirstOrDefault(i => i is { Source: RecurringChargeSource.Detected, Currency: "EUR" }) is { } streaming)
        {
            await recurringCharges.SaveAsync(userId, streaming.Id, new RecurringChargeInput(streaming.Name, streaming.Cadence,
                "Wypowiedzenie w ustawieniach konta usługi - zdjęcia z chmury najpierw pobrać."), ct);
        }
    }

    private async Task SeedEstatesAndLoanAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        var demoEstates = await estates.EnsureDemoEstatesAsync(userId, ct);
        var house = demoEstates.FirstOrDefault(e => e.Kind == Domain.Estates.EstateKind.House);

        var startDate = today.AddYears(-4);
        var loan = await netWorth.SaveLoanAsync(userId, null, new LoanInput(
            Name: "Kredyt hipoteczny na dom",
            Kind: LoanKind.Mortgage,
            Principal: 340_000m,
            StartDate: startDate,
            Installments: 240,
            RatePercent: 7.15m,
            Installment: InstallmentKind.Equal,
            FirstInstallment: startDate.AddMonths(1),
            Lender: "PKO BP",
            EstateId: house?.Id,
            Notes: "Kredyt na zakup i wykończenie domu (dane demonstracyjne)."), ct);

        await netWorth.AddLoanEventAsync(userId, loan.Id, new LoanEvent(today.AddMonths(-14), LoanEventKind.RateChange, 6.45m), ct);
        await netWorth.AddLoanEventAsync(userId, loan.Id, new LoanEvent(today.AddMonths(-8), LoanEventKind.Overpayment, 20_000m, OverpaymentEffect.ShortenTerm), ct);
    }

    private async Task SeedMovablesAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        await netWorth.SaveMovableAsync(userId, null, new MovableInput("Krugerrand 1 oz", MovableKind.Gold, Pieces: 4, FineWeight: 1m, WeightUnit: MetalWeightUnit.TroyOunce,
            PurchaseDate: today.AddYears(-3).AddDays(-40), PurchasePrice: 31_200m, Location: "Skrytka sejfowa w PKO BP (umowa w czerwonym segregatorze)"), ct);
        await netWorth.SaveMovableAsync(userId, null, new MovableInput("Wiedeńskie Filharmoniki srebrne", MovableKind.Silver, Pieces: 25, FineWeight: 31.1035m,
            PurchaseDate: today.AddYears(-2).AddDays(-75), PurchasePrice: 3_150m, Location: "Sejf domowy"), ct);
        await netWorth.SaveMovableAsync(userId, null, new MovableInput("Pierścionek z brylantem", MovableKind.Jewelry, PurchaseDate: today.AddYears(-9),
            PurchasePrice: 9_500m, OwnValue: 12_000m, OwnValueDate: today.AddMonths(-7), Location: "Sejf domowy (certyfikat kamienia w kopercie obok)"), ct);
        await netWorth.SaveMovableAsync(userId, null, new MovableInput("Toyota Corolla", MovableKind.Vehicle, PurchaseDate: today.AddYears(-3).AddDays(-110),
            PurchasePrice: 98_000m, OwnValue: 72_000m, OwnValueDate: today.AddMonths(-2), Location: "Garaż; dowód rejestracyjny i zapasowy kluczyk w szufladzie biurka",
            Registration: "WPI 12345", Vin: "JTDDEMO0000000001", Insurer: "PZU", PolicyNumber: "OC/AC 2026/DEMO", InsuranceEnd: today.AddMonths(5),
            InspectionDue: today.AddDays(45), Workshop: "Auto-Serwis Kowalski, tel. 600 100 200"), ct);
    }

    private async Task SeedPlanningAndGoalsAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        await settings.SetExpensePlanAsync(userId, new ExpensePlan(today.Year, 7_500m), today.Year, ct);

        await analytics.SaveTargetAllocationAsync(userId, new Dictionary<string, decimal>
        {
            [AllocationClasses.Key(InstrumentType.Etf)] = 45m,
            [AllocationClasses.Key(InstrumentType.Stock)] = 30m,
            [AllocationClasses.Key(InstrumentType.TreasuryBond)] = 20m,
            [AllocationClasses.Cash] = 5m,
        }, ct);

        await goals.SaveAsync(userId, null, new GoalInput(
            Name: "Poduszka finansowa (6 miesięcy)",
            Kind: GoalKind.EmergencyFund,
            Amount: 0m,
            MonthlyExpenses: 7_500m,
            WithdrawalRatePercent: 0m,
            Months: 6,
            PropertyPrice: 0m,
            DownPaymentPercent: 0m,
            Capital: GoalCapital.BankAccounts,
            ManualCapital: 0m,
            MonthlyContribution: 1_500m,
            ReturnPercent: 2.0m,
            Deadline: null), ct);

        await goals.SaveAsync(userId, null, new GoalInput(
            Name: "Kapitał z zasady 4%",
            Kind: GoalKind.FinancialIndependence,
            Amount: 0m,
            MonthlyExpenses: 7_500m,
            WithdrawalRatePercent: 4.0m,
            Months: 0,
            PropertyPrice: 0m,
            DownPaymentPercent: 0m,
            Capital: GoalCapital.Portfolio,
            ManualCapital: 0m,
            MonthlyContribution: 3_000m,
            ReturnPercent: 5.0m,
            Deadline: null), ct);

        await goals.SaveAsync(userId, null, new GoalInput(
            Name: "Wkład własny na drugie mieszkanie",
            Kind: GoalKind.DownPayment,
            Amount: 0m,
            MonthlyExpenses: 0m,
            WithdrawalRatePercent: 0m,
            Months: 0,
            PropertyPrice: 550_000m,
            DownPaymentPercent: 20m,
            Capital: GoalCapital.Manual,
            ManualCapital: 48_000m,
            MonthlyContribution: 2_000m,
            ReturnPercent: 3.5m,
            Deadline: today.AddYears(3)), ct);
    }

    private async Task SeedRedFolderAsync(Guid userId, CancellationToken ct)
    {
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.BankAccount, Title = "Konto osobiste", Institution = "mBank", Identifier = "PL 00 1140 2004 0000 3002 0000 1111",
            Amount = 18_450, Currency = "PLN", Notes = "Dyspozycja na wypadek śmierci: żona.",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Insurance, Title = "Polisa na życie", Institution = "PZU", Identifier = "POL/123/456",
            Amount = 300_000, Currency = "PLN", Beneficiaries = "Żona 100%", Phone = "801 102 102", Location = "Segregator w gabinecie, górna półka",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Pension, Title = "ZUS i OFE", Institution = "ZUS / Nationale-Nederlanden OFE",
            Beneficiaries = "Żona 100% (wskazanie złożone w OFE)", Notes = "Konto w ZUS na PUE ZUS (eZUS) - numer ubezpieczenia to PESEL.",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Work, Title = "Pracodawca: Firma Przykładowa Sp. z o.o.", ContactPerson = "Ewa Nowak (kadry)", Phone = "22 000 00 00",
            Email = "kadry@example.com", Notes = "Przełożony: Piotr Wiśniewski. Ubezpieczenie grupowe na życie w pracy - polisa w kadrach. Bez pożyczek w firmie.",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Document, Title = "Akty notarialne i umowy kredytowe",
            Location = "Czerwony segregator w szafie w gabinecie (górna półka)", Notes = "Oryginały aktów domu i mieszkania na wynajem, umowa z najemcą.",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.DigitalAccess, Title = "Menedżer haseł i kody zapasowe",
            Location = "Koperta zapieczętowana w sejfie domowym", Notes = "Zawiera instrukcję dostępu awaryjnego do menedżera haseł (bez haseł w treści tej teczki).",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Instruction, Title = "Pierwsze kroki dla bliskich",
            Notes = "1) Zabezpiecz bieżące rachunki z konta mBank. 2) Zgłoś polisę na życie w PZU. 3) Skontaktuj się z Anną Kowalską w sprawie rozliczeń i najmu.",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Contact, Title = "Doradca finansowy / księgowa", ContactPerson = "Anna Kowalska", Phone = "600 000 000", Email = "anna@example.com",
        }, ct);
        await redFolder.SaveAsync(userId, new RedFolderEntry
        {
            Category = RedFolderCategory.Contact, Title = "Hydraulik i złota rączka", ContactPerson = "Marek Zieliński", Phone = "600 200 300",
            Notes = "Zna instalację w domu (piec, hydrofor).",
        }, ct);

        // Wpisy z danych programu (konto robocze nie jest jeszcze kontem demonstracyjnym): nieruchomości, kredyt i ruchomości od razu w teczce.
        await redFolder.RefreshLinkedEntriesAsync(userId, ct);
    }
}
