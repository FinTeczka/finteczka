using System.Collections.Concurrent;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>Konto bankowe liczone do majątku: saldo z wpisanych stanów i operacji konta oraz trwające lokaty pod kontem.</summary>
/// <param name="States">Wpisane stany konta, od najstarszego (niepuste).</param>
/// <param name="Balance">Saldo konta dziś w walucie konta, bez lokat.</param>
/// <param name="Deposits">Lokaty pod kontem trwające dziś.</param>
/// <param name="TotalPln">Saldo z lokatami w złotych; null - brak kursu waluty.</param>
public sealed record BankBalanceView(BankAccount Account, IReadOnlyList<BalanceAnchor> States, decimal Balance, IReadOnlyList<BankDeposit> Deposits, decimal? TotalPln)
{
    /// <summary>Ostatni wpisany stan.</summary>
    public BalanceAnchor Anchor => States[^1];
    public decimal DepositsTotal => Deposits.Sum(d => d.Amount);
    public decimal Total => Balance + DepositsTotal;
}

/// <summary>Kredyt z harmonogramem: kapitał dziś, najbliższa rata i odsetki do końca.</summary>
public sealed record LoanView(Loan Loan, LoanSchedule Schedule, decimal Balance, LoanInstallment? Next, decimal InterestLeft, string? EstateName);

/// <summary>Ruchomość z dzisiejszą wartością.</summary>
/// <param name="OuncePln">Cena uncji trojańskiej kruszcu w złotych (notowanie × kurs dolara); null - nie kruszec albo brak notowania.</param>
public sealed record MovableView(Movable Movable, MovableValue Value, decimal? OuncePln)
{
    /// <summary>Zmiana wartości od zakupu; null - bez ceny zakupu albo wartość to sama cena zakupu.</summary>
    public decimal? Gain => Value is { Pln: { } value, Source: not MovableValueSource.Purchase } && Movable.PurchasePrice is { } paid ? value - paid : null;
}

/// <summary>Majątek netto użytkownika dziś i w czasie.</summary>
/// <param name="Investments">Wartość portfela: papiery i środki na kontach maklerskich.</param>
/// <param name="Bank">Konta z listy kont bankowych liczone do majątku - te z wpisanym stanem.</param>
/// <param name="BankOutside">Konta bez wpisanego stanu (np. techniczne) - poza majątkiem, do dodania w razie potrzeby.</param>
/// <param name="Movables">Ruchomości: kruszce, kamienie, biżuteria, pojazdy, kolekcje.</param>
public sealed record NetWorthView(
    decimal Investments,
    IReadOnlyList<BankBalanceView> Bank,
    IReadOnlyList<BankAccount> BankOutside,
    IReadOnlyList<Estate> Estates,
    IReadOnlyList<MovableView> Movables,
    IReadOnlyList<LoanView> Loans,
    IReadOnlyList<NetWorthPoint> History,
    DateOnly Today)
{
    public decimal BankPln => Bank.Sum(b => b.TotalPln ?? 0m);
    public decimal EstatesPln => Estates.Sum(e => e.ValueForYield ?? 0m);
    public decimal MovablesPln => Movables.Sum(m => m.Value.Pln ?? 0m);
    public decimal LoansPln => Loans.Sum(l => l.Balance);
    public decimal Assets => Investments + BankPln + EstatesPln + MovablesPln;
    public decimal Net => Assets - LoansPln;
    /// <summary>Zmiana majątku netto w ostatnich 12 miesiącach; null - historia jest krótsza.</summary>
    public decimal? YearChange => History.LastOrDefault(p => p.Date <= Today.AddYears(-1)) is { } before ? Net - before.Net : null;
}

/// <summary>Skrót dzisiejszego majątku netto (kafelek na Pulpicie) - bez liczenia wieloletniej historii.</summary>
public sealed record NetWorthSummary(decimal Investments, decimal BankPln, decimal EstatesPln, decimal MovablesPln, decimal LoansPln)
{
    public decimal Assets => Investments + BankPln + EstatesPln + MovablesPln;
    public decimal Net => Assets - LoansPln;
}

/// <param name="FirstInstallment">Dzień pierwszej raty; null - miesiąc po <paramref name="StartDate"/>.</param>
public sealed record LoanInput(string Name, LoanKind Kind, decimal Principal, DateOnly StartDate, int Installments, decimal RatePercent,
    InstallmentKind Installment = InstallmentKind.Equal, DateOnly? FirstInstallment = null, string? Lender = null, Guid? EstateId = null, string? Notes = null);

/// <summary>Dane ruchomości z okna - waga kruszcu tylko przy kruszcach, dane pojazdu tylko przy pojeździe (pozostałe są pomijane).</summary>
public sealed record MovableInput(string Name, MovableKind Kind, int Pieces = 1, decimal? FineWeight = null, MetalWeightUnit WeightUnit = MetalWeightUnit.Gram,
    DateOnly? PurchaseDate = null, decimal? PurchasePrice = null, decimal? OwnValue = null, DateOnly? OwnValueDate = null, string? Location = null,
    string? Notes = null, string? Registration = null, string? Vin = null, string? Insurer = null, string? PolicyNumber = null,
    DateOnly? InsuranceEnd = null, DateOnly? InspectionDue = null, string? Workshop = null);

/// <summary>
/// Majątek netto (Opis.txt pkt 56): inwestycje, konta bankowe, nieruchomości i ruchomości minus kredyty z harmonogramem, nadpłatami i zmianami
/// oprocentowania. Do majątku liczą się tylko konta z listy kont bankowych, którym użytkownik wpisał stan na dzień: saldo liczy się
/// z wpisanych stanów i operacji konta, a do tego dochodzą trwające lokaty pod kontem (konta bez stanu, np. techniczne, i konta w archiwum
/// zostają poza majątkiem). Ruchomości (kruszce, kamienie, biżuteria, pojazdy, kolekcje) mają wartość z własnej wyceny, kruszce bez niej -
/// z notowań, a reszta - z ceny zakupu. Dane prywatne - każdy widzi tylko swoje; kredyty, ruchomości i stany kont są w ustawieniach
/// użytkownika, zaszyfrowane kluczem wydatków.
/// </summary>
public sealed class NetWorthService(
    SettingsService settings,
    PortfolioService portfolio,
    PerformanceService performance,
    BankService bank,
    EstateService estates,
    InstitutionService institutions,
    FxService fx,
    MarketDataService marketData,
    IInstrumentRepository instruments,
    InstrumentCatalog catalog,
    IUserRepository users,
    AppEvents events,
    NetWorthSummaryCache summaryCache,
    IAppClock clock)
{
    public const int MaxLoans = 30;
    public const int MaxLoanEvents = 300;
    public const int MaxBankStates = 600;
    public const int MaxMovables = 200;
    private static readonly TimeSpan SummaryCacheTtl = TimeSpan.FromMinutes(5);

    private sealed record TodayParts(
        IReadOnlyDictionary<Guid, IReadOnlyList<BalanceAnchor>> States,
        IReadOnlyDictionary<string, decimal> Rates,
        ILookup<Guid, (DateOnly Date, decimal Amount)> Operations,
        ILookup<Guid, BankDeposit> Deposits,
        HashSet<Guid> OkiBankIds,
        IReadOnlyList<BankAccount> Accounts,
        IReadOnlyList<(BankAccount Account, IReadOnlyList<BalanceAnchor> States)> Tracked,
        IReadOnlyList<BankBalanceView> BankViews,
        IReadOnlyList<Estate> Owned,
        IReadOnlyList<MovableView> Movables,
        IReadOnlyList<LoanView> Loans)
    {
        public decimal BankPln => BankViews.Sum(b => b.TotalPln ?? 0m);
        public decimal EstatesPln => Owned.Sum(e => e.ValueForYield ?? 0m);
        public decimal MovablesPln => Movables.Sum(m => m.Value.Pln ?? 0m);
        public decimal LoansPln => Loans.Sum(l => l.Balance);
    }

    /// <summary>
    /// Dzisiejsze sumy majątku netto (kafelek na Pulpicie): bez budowania historii majątku i bez przeliczania historii portfela.
    /// Wynik (składniki poza portfelem) jest zapamiętywany w pamięci podręcznej do zmiany danych, wydatków, notowań albo dnia.
    /// </summary>
    public async Task<NetWorthSummary> GetSummaryAsync(Guid userId, decimal? investmentsPln = null, CancellationToken ct = default)
    {
        var today = clock.Today;
        var investments = investmentsPln ?? (await portfolio.GetSnapshotAsync(userId, userId, ct)).TotalPln;
        var version = SummaryVersion(today);
        if (summaryCache.Entries.TryGetValue(userId, out var hit) && hit.Version == version && clock.UtcNow - hit.At < SummaryCacheTtl)
        {
            return new NetWorthSummary(investments, hit.BankPln, hit.EstatesPln, hit.MovablesPln, hit.LoansPln);
        }

        var parts = await LoadTodayPartsAsync(userId, today, ct);
        RememberSummary(userId, version, parts);
        return new NetWorthSummary(investments, parts.BankPln, parts.EstatesPln, parts.MovablesPln, parts.LoansPln);
    }

    public async Task<NetWorthView> GetAsync(Guid userId, CancellationToken ct = default) =>
        await GetAsync(userId, null, null, ct);

    /// <summary>Wersja dla Pulpitu, który ma już policzoną migawkę portfela i jego historię - bez powtarzania pełnego przeliczenia.</summary>
    public async Task<NetWorthView> GetAsync(Guid userId, decimal? investmentsPln, IReadOnlyList<Domain.Portfolio.DailyValue>? portfolioHistory,
        CancellationToken ct = default)
    {
        var today = clock.Today;
        var version = SummaryVersion(today);
        var investments = investmentsPln ?? (await portfolio.GetSnapshotAsync(userId, userId, ct)).TotalPln;
        var history = portfolioHistory ?? await performance.GetHistoryAsync(userId, userId, null, ct);
        var parts = await LoadTodayPartsAsync(userId, today, ct);
        RememberSummary(userId, version, parts);

        decimal? Pln(decimal amount, string currency) => parts.Rates.TryGetValue(currency, out var rate) ? MoneyMath.Round2(amount * rate) : null;
        // Konto bez operacji (same wpisane stany) dostaje przelewy na lokaty i ich zwroty z lokat - NetWorthCalculator.AccountOperations.
        IEnumerable<(DateOnly Date, decimal Amount)> OperationsOf(Guid accountId) =>
            NetWorthCalculator.AccountOperations(parts.Operations[accountId], parts.Deposits[accountId], taxFree: parts.OkiBankIds.Contains(accountId));
        // Konto na koniec dnia: saldo z wpisanych stanów i operacji plus lokaty trwające tego dnia.
        decimal ValueOn((BankAccount Account, IReadOnlyList<BalanceAnchor> States) t, DateOnly date) =>
            NetWorthCalculator.BalanceOn(t.States, OperationsOf(t.Account.Id), date) + parts.Deposits[t.Account.Id].Where(d => d.IsActiveOn(date)).Sum(d => d.Amount);
        // Wszystkie konta w złotych - waluty po dzisiejszym kursie, konto bez kursu pominięte.
        decimal BankOn(DateOnly date) => parts.Tracked.Sum(t => Pln(ValueOn(t, date), t.Account.Currency) ?? 0m);

        // Historia od najstarszej znanej daty: pierwszego dnia portfela, zakupu nieruchomości albo ruchomości, uruchomienia kredytu, pierwszej
        // operacji bankowej (pierwszego stanu konta bez operacji) albo założenia lokaty.
        var starts = new List<DateOnly>();
        starts.AddRange(history.Take(1).Select(h => h.Date));
        starts.AddRange(parts.Owned.Where(e => e.ValueForYield is not null).Select(e => e.PurchaseDate).OfType<DateOnly>());
        starts.AddRange(parts.Movables.Where(m => m.Value.Pln is not null).Select(m => m.Movable.PurchaseDate).OfType<DateOnly>());
        starts.AddRange(parts.Loans.Select(l => l.Loan.StartDate));
        // Konto z operacjami - od pierwszej operacji (saldo liczy się od stanu także wstecz), bez operacji - od pierwszego wpisanego stanu.
        starts.AddRange(parts.Tracked.Select(t => parts.Operations[t.Account.Id].Select(o => o.Date).DefaultIfEmpty(t.States[0].Date)
            .Concat(parts.Deposits[t.Account.Id].Select(d => d.StartDate)).Min()));
        var points = new List<NetWorthPoint>();
        if (starts.Count > 0)
        {
            var index = 0;
            foreach (var date in NetWorthCalculator.HistoryDates(starts.Min(), today))
            {
                while (index < history.Count && history[index].Date <= date)
                {
                    index++;
                }

                // Dzisiejszy punkt - z bieżących wartości (historia portfela bywa o dzień starsza od migawki).
                points.Add(date == today
                    ? new NetWorthPoint(date, investments, parts.BankPln, parts.EstatesPln, parts.MovablesPln, parts.LoansPln)
                    : new NetWorthPoint(date, index > 0 ? history[index - 1].Value : 0m, BankOn(date),
                        parts.Owned.Sum(e => NetWorthCalculator.EstateValueOn(e, date, today)),
                        parts.Movables.Sum(m => NetWorthCalculator.MovableValueOn(m.Movable, m.Value.Pln, date, today)), parts.Loans.Sum(l => l.Schedule.BalanceOn(date))));
            }
        }

        return new NetWorthView(investments, parts.BankViews, parts.Accounts.Where(a => !parts.States.ContainsKey(a.Id)).ToList(),
            parts.Owned, parts.Movables, parts.Loans, points, today);
    }

    private string SummaryVersion(DateOnly today) =>
        $"{events.DataVersion}:{events.ExpensesVersion}:{events.NetWorthVersion}:{events.MarketVersion}:{today}";

    private void RememberSummary(Guid userId, string version, TodayParts parts)
    {
        var now = clock.UtcNow;
        foreach (var entry in summaryCache.Entries)
        {
            if (now - entry.Value.At >= SummaryCacheTtl)
            {
                summaryCache.Entries.TryRemove(entry);
            }
        }

        summaryCache.Entries[userId] = (version, now, parts.BankPln, parts.EstatesPln, parts.MovablesPln, parts.LoansPln);
    }

    private async Task<TodayParts> LoadTodayPartsAsync(Guid userId, DateOnly today, CancellationToken ct)
    {
        await ConvertManualAccountsAsync(userId, ct);
        var states = await GetBankStatesAsync(userId, ct);
        var rates = await fx.GetCurrentRatesAsync(ct);
        var operations = (await bank.GetTransactionsAsync(userId, ct)).ToLookup(t => t.BankAccountId, t => (t.Date, t.Amount));
        var deposits = (await bank.GetDepositsAsync(userId, ct)).ToLookup(d => d.BankAccountId);
        var okiBankIds = await bank.GetOkiAccountIdsAsync(userId, ct);
        var all = await bank.GetAccountsAsync(userId, ct);
        var accounts = all.Where(a => !a.IsArchived).ToList();
        // Stany kont usuniętych przez starsze wersje (bez sprzątania stanów przy usuwaniu konta) znikają przy wizycie właściciela;
        // konto w archiwum zachowuje stany - po przywróceniu wraca do majątku.
        if (states.Keys.Where(id => all.All(a => a.Id != id)).ToList() is { Count: > 0 } orphans)
        {
            var kept = states.Where(s => !orphans.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value);
            await WriteBankStatesAsync(userId, kept, ct, notify: false);
            states = kept;
        }
        var tracked = accounts.Where(a => states.ContainsKey(a.Id)).Select(a => (Account: a, States: states[a.Id])).ToList();
        decimal? Pln(decimal amount, string currency) => rates.TryGetValue(currency, out var rate) ? MoneyMath.Round2(amount * rate) : null;
        IEnumerable<(DateOnly Date, decimal Amount)> OperationsOf(Guid accountId) =>
            NetWorthCalculator.AccountOperations(operations[accountId], deposits[accountId], taxFree: okiBankIds.Contains(accountId));
        var bankViews = tracked.Select(t =>
        {
            var balance = NetWorthCalculator.BalanceOn(t.States, OperationsOf(t.Account.Id), today);
            var active = deposits[t.Account.Id].Where(d => d.IsActiveOn(today)).ToList();
            return new BankBalanceView(t.Account, t.States, balance, active, Pln(balance + active.Sum(d => d.Amount), t.Account.Currency));
        }).ToList();

        var owned = await estates.GetEstatesAsync(userId, ct);
        var movables = await GetMovableViewsAsync(userId, rates, ct);
        var names = owned.ToDictionary(e => e.Id, e => e.Name);
        var loans = (await GetLoansAsync(userId, ct)).Select(l =>
        {
            var schedule = LoanCalculator.Schedule(l);
            return new LoanView(l, schedule, schedule.BalanceOn(today), schedule.NextInstallment(today), schedule.InterestFrom(today),
                l.EstateId is { } estateId ? names.GetValueOrDefault(estateId) : null);
        }).ToList();

        return new TodayParts(states, rates, operations, deposits, okiBankIds, accounts, tracked, bankViews, owned, movables, loans);
    }

    // ---------------------------------------------------------------- ruchomości

    /// <summary>Ruchomości użytkownika (kolejność: rodzaj, nazwa).</summary>
    public async Task<IReadOnlyList<Movable>> GetMovablesAsync(Guid userId, CancellationToken ct = default) =>
        await ReadAsync<List<Movable>>(userId, SettingKeys.NetWorthMovables, ct) ?? [];

    /// <summary>Ruchomości z dzisiejszą wartością - Majątek i czerwona teczka.</summary>
    public async Task<IReadOnlyList<MovableView>> GetMovableViewsAsync(Guid userId, CancellationToken ct = default) =>
        await GetMovableViewsAsync(userId, null, ct);

    private async Task<IReadOnlyList<MovableView>> GetMovableViewsAsync(Guid userId, IReadOnlyDictionary<string, decimal>? rates, CancellationToken ct)
    {
        var movables = await GetMovablesAsync(userId, ct);
        var ounces = new Dictionary<MovableKind, decimal?>();
        foreach (var kind in movables.Select(m => m.Kind).Where(k => k.IsMetal()).Distinct())
        {
            rates ??= await fx.GetCurrentRatesAsync(ct);
            ounces[kind] = await OuncePlnAsync(userId, kind, rates, ct);
        }

        return movables.Select(m =>
        {
            var ounce = ounces.GetValueOrDefault(m.Kind);
            return new MovableView(m, PreciousMetals.Value(m, ounce), ounce);
        }).ToList();
    }

    /// <summary>
    /// Cena uncji kruszcu w złotych: ostatni kurs waloru kruszcu w widoku użytkownika (jego wersja waloru i własne kursy - <see cref="InstrumentCatalog"/>)
    /// po bieżącym kursie waluty waloru; null - brak kursu waloru albo waluty.
    /// </summary>
    private async Task<decimal?> OuncePlnAsync(Guid userId, MovableKind kind, IReadOnlyDictionary<string, decimal> rates, CancellationToken ct) =>
        PreciousMetals.QuoteSymbol(kind) is { } symbol && await instruments.GetByQuoteSymbolAsync(symbol, ct) is { } metal
            && await catalog.GetAsync(userId, metal.Id, ct) is { LastPrice: > 0 } quote && rates.TryGetValue(quote.Currency, out var rate)
            ? quote.LastPrice!.Value * rate
            : null;

    public async Task<Movable> SaveMovableAsync(Guid userId, Guid? movableId, MovableInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length is < 2 or > 80)
        {
            throw new DomainException("Nazwa - od 2 do 80 znaków (np. „Krugerrand 1 oz” albo „Samochód Skoda”).");
        }

        if (!Enum.IsDefined(input.Kind))
        {
            throw new DomainException("Wybierz rodzaj ruchomości.");
        }

        if (input.Pieces is < 1 or > 100_000)
        {
            throw new DomainException("Liczba sztuk - od 1 do 100 000.");
        }

        var metal = input.Kind.IsMetal();
        if (metal && input.FineWeight is { } weight && (weight <= 0 || PreciousMetals.TroyOunces(weight, input.WeightUnit) > 100_000m))
        {
            throw new DomainException("Waga czystego kruszcu w jednej sztuce musi być większa od zera (najwyżej 100 000 uncji).");
        }

        if (input.PurchasePrice is < 0 or > 1_000_000_000m || input.OwnValue is < 0 or > 1_000_000_000m)
        {
            throw new DomainException("Kwoty - od zera do miliarda złotych.");
        }

        var today = clock.Today;
        if (input.PurchaseDate is { } bought && (bought > today || bought < today.AddYears(-100))
            || input.OwnValue is not null && input.OwnValueDate is { } valued && (valued > today || valued < today.AddYears(-100)))
        {
            throw new DomainException("Dzień zakupu i dzień wyceny - dzisiejszy albo wcześniejszy.");
        }

        var list = (await GetMovablesAsync(userId, ct)).ToList();
        var existing = movableId is { } id ? list.FirstOrDefault(m => m.Id == id) ?? throw new DomainException("Ta ruchomość nie istnieje.") : null;
        if (existing is null && list.Count >= MaxMovables)
        {
            throw new DomainException($"Można mieć najwyżej {MaxMovables} ruchomości.");
        }

        var vehicle = input.Kind == MovableKind.Vehicle;
        var movable = (existing ?? new Movable { Id = Guid.NewGuid() }) with
        {
            Name = name, Kind = input.Kind, Pieces = vehicle ? 1 : input.Pieces,
            FineWeight = metal ? input.FineWeight : null, WeightUnit = metal ? input.WeightUnit : MetalWeightUnit.Gram,
            PurchaseDate = input.PurchaseDate, PurchasePrice = Round(input.PurchasePrice),
            OwnValue = Round(input.OwnValue), OwnValueDate = input.OwnValue is null ? null : input.OwnValueDate ?? today,
            Location = Trim(input.Location, 300), Notes = Trim(input.Notes, 1000),
            Registration = vehicle ? Trim(input.Registration, 20) : null, Vin = vehicle ? Trim(input.Vin, 30) : null,
            Insurer = vehicle ? Trim(input.Insurer, 120) : null, PolicyNumber = vehicle ? Trim(input.PolicyNumber, 60) : null,
            InsuranceEnd = vehicle ? input.InsuranceEnd : null, InspectionDue = vehicle ? input.InspectionDue : null,
            Workshop = vehicle ? Trim(input.Workshop, 200) : null,
        };
        await WriteAsync(userId, SettingKeys.NetWorthMovables,
            list.Where(m => m.Id != movable.Id).Append(movable).OrderBy(m => m.Kind).ThenBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase).ToList(), ct);
        if (metal)
        {
            await marketData.EnsureMetalQuoteAsync(movable.Kind, ct);
        }

        return movable;

        static decimal? Round(decimal? amount) => amount is { } value ? MoneyMath.Round2(value) : null;
    }

    public async Task DeleteMovableAsync(Guid userId, Guid movableId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await WriteAsync(userId, SettingKeys.NetWorthMovables, (await GetMovablesAsync(userId, ct)).Where(m => m.Id != movableId).ToList(), ct);
    }

    // ---------------------------------------------------------------- kredyty

    /// <summary>Kredyty użytkownika; kredytodawca przypisany do instytucji (B6) ma jej bieżącą nazwę z listy instytucji.</summary>
    public async Task<IReadOnlyList<Loan>> GetLoansAsync(Guid userId, CancellationToken ct = default)
    {
        var loans = await ReadAsync<List<Loan>>(userId, SettingKeys.NetWorthLoans, ct) ?? [];
        var list = loans.Any(l => l.InstitutionId is not null) ? (await institutions.GetAsync(userId, ct)).ToDictionary(i => i.Id) : [];
        return loans.Select(l => l with
        {
            Events = l.Events ?? [],
            Lender = l.InstitutionId is { } id && list.TryGetValue(id, out var institution) ? institution.Name : l.Lender,
        }).ToList();
    }

    /// <summary>Kredytodawcy kredytów bez instytucji (z dawnych zapisów) przypisani do instytucji o tej nazwie - z listy albo dopisanych do niej.</summary>
    public async Task LinkLoanInstitutionsAsync(Guid userId, CancellationToken ct = default)
    {
        var loans = (await ReadAsync<List<Loan>>(userId, SettingKeys.NetWorthLoans, ct) ?? []).ToList();
        var known = (await institutions.GetAsync(userId, ct)).Select(i => i.Id).ToHashSet();
        var changed = false;
        for (var i = 0; i < loans.Count; i++)
        {
            if (loans[i].InstitutionId is { } id && known.Contains(id) || string.IsNullOrWhiteSpace(loans[i].Lender))
            {
                continue;
            }

            var institution = await institutions.ResolveAsync(userId, loans[i].Lender, InstitutionKind.Bank, ct);
            loans[i] = loans[i] with { InstitutionId = institution?.Id };
            changed = true;
        }

        if (changed)
        {
            await WriteAsync(userId, SettingKeys.NetWorthLoans, loans, ct);
        }
    }

    public async Task<Loan> SaveLoanAsync(Guid userId, Guid? loanId, LoanInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length is < 2 or > 80)
        {
            throw new DomainException("Nazwa kredytu - od 2 do 80 znaków (np. „Kredyt na dom”).");
        }

        if (input.Principal is <= 0 or > 1_000_000_000m)
        {
            throw new DomainException("Podaj kapitał do spłaty większy od zera.");
        }

        if (input.Installments is < 1 or > LoanCalculator.MaxInstallments)
        {
            throw new DomainException($"Liczba rat - od 1 do {LoanCalculator.MaxInstallments}.");
        }

        if (input.RatePercent is < 0 or > 50m)
        {
            throw new DomainException("Oprocentowanie roczne - od 0% do 50%.");
        }

        var first = input.FirstInstallment ?? input.StartDate.AddMonths(1);
        if (first <= input.StartDate || first > input.StartDate.AddMonths(13))
        {
            throw new DomainException("Pierwsza rata przypada po dniu początkowym, najpóźniej rok po nim.");
        }

        if (input.EstateId is { } estateId && (await estates.GetEstatesAsync(userId, ct)).All(e => e.Id != estateId))
        {
            throw new DomainException("Wybrana nieruchomość nie istnieje.");
        }

        var loans = (await GetLoansAsync(userId, ct)).ToList();
        if (loans.Any(l => l.Id != loanId && string.Equals(l.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new DomainException($"Kredyt „{name}” już jest.");
        }

        var existing = loanId is { } id ? loans.FirstOrDefault(l => l.Id == id) ?? throw new DomainException("Kredyt nie istnieje.") : null;
        if (existing is null && loans.Count >= MaxLoans)
        {
            throw new DomainException($"Można mieć najwyżej {MaxLoans} kredytów.");
        }

        // Kredytodawca to instytucja z listy (B6) - wpisana albo wybrana, spoza listy dopisana do niej.
        var lender = await institutions.ResolveAsync(userId, Trim(input.Lender, 120), InstitutionKind.Bank, ct);
        var loan = (existing ?? new Loan { Id = Guid.NewGuid() }) with
        {
            Name = name, Kind = input.Kind, Lender = lender?.Name, InstitutionId = lender?.Id, EstateId = input.EstateId, Principal = MoneyMath.Round2(input.Principal),
            StartDate = input.StartDate, FirstInstallment = first, Installments = input.Installments, RatePercent = input.RatePercent,
            Installment = input.Installment, Notes = Trim(input.Notes, 1000),
        };
        // Zdarzenia sprzed nowego dnia początkowego przestałyby działać - zostają tylko późniejsze.
        loan = loan with { Events = loan.Events.Where(e => e.Date >= loan.StartDate).ToList() };
        await WriteAsync(userId, SettingKeys.NetWorthLoans, loans.Where(l => l.Id != loan.Id).Append(loan).OrderBy(l => l.StartDate).ThenBy(l => l.Name).ToList(), ct);
        return loan;
    }

    public async Task DeleteLoanAsync(Guid userId, Guid loanId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await WriteAsync(userId, SettingKeys.NetWorthLoans, (await GetLoansAsync(userId, ct)).Where(l => l.Id != loanId).ToList(), ct);
    }

    /// <summary>Nadpłata albo zmiana oprocentowania kredytu.</summary>
    public async Task AddLoanEventAsync(Guid userId, Guid loanId, LoanEvent change, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var loans = (await GetLoansAsync(userId, ct)).ToList();
        var loan = loans.FirstOrDefault(l => l.Id == loanId) ?? throw new DomainException("Kredyt nie istnieje.");
        if (change.Date < loan.StartDate || change.Date > clock.Today.AddYears(50))
        {
            throw new DomainException("Data zdarzenia nie może być wcześniejsza niż dzień początkowy kredytu.");
        }

        if (change.Kind == LoanEventKind.RateChange ? change.Value is < 0 or > 50m : change.Value is <= 0 or > 1_000_000_000m)
        {
            throw new DomainException(change.Kind == LoanEventKind.RateChange ? "Oprocentowanie roczne - od 0% do 50%." : "Podaj kwotę nadpłaty większą od zera.");
        }

        if (loan.Events.Count >= MaxLoanEvents)
        {
            throw new DomainException($"Kredyt może mieć najwyżej {MaxLoanEvents} nadpłat i zmian oprocentowania.");
        }

        var updated = loan with { Events = loan.Events.Append(change with { Value = Math.Round(change.Value, 4) }).OrderBy(e => e.Date).ToList() };
        await WriteAsync(userId, SettingKeys.NetWorthLoans, loans.Select(l => l.Id == loanId ? updated : l).ToList(), ct);
    }

    public async Task RemoveLoanEventAsync(Guid userId, Guid loanId, LoanEvent change, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var loans = (await GetLoansAsync(userId, ct)).ToList();
        var loan = loans.FirstOrDefault(l => l.Id == loanId) ?? throw new DomainException("Kredyt nie istnieje.");
        var events = loan.Events.ToList();
        events.Remove(change);
        await WriteAsync(userId, SettingKeys.NetWorthLoans, loans.Select(l => l.Id == loanId ? loan with { Events = events } : l).ToList(), ct);
    }

    // ---------------------------------------------------------------- stany kont bankowych

    /// <summary>Wpisane stany kont bankowych (konto → stany od najstarszego) - konto ze stanem liczy się do majątku.</summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<BalanceAnchor>>> GetBankStatesAsync(Guid userId, CancellationToken ct = default) =>
        await BankStatesStore.ReadAsync(settings, userId, ct);

    /// <summary>
    /// Dzisiejsze salda kont liczonych do majątku (konto → saldo w walucie konta, bez trwających lokat) - okno konta („Saldo dziś”) i wpisy
    /// czerwonej teczki. Ten sam rachunek co w Majątku (<see cref="NetWorthCalculator.AccountOperations"/>): przy koncie bez operacji przelew
    /// na lokatę i jej zwrot z odsetkami zmieniają saldo, więc wszystkie trzy miejsca pokazują tę samą kwotę.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, decimal>> GetBankBalancesAsync(Guid userId, CancellationToken ct = default)
    {
        var states = await GetBankStatesAsync(userId, ct);
        if (states.Count == 0)
        {
            return new Dictionary<Guid, decimal>();
        }

        var operations = (await bank.GetTransactionsAsync(userId, ct)).ToLookup(t => t.BankAccountId, t => (t.Date, t.Amount));
        var deposits = (await bank.GetDepositsAsync(userId, ct)).ToLookup(d => d.BankAccountId);
        var okiBankIds = await bank.GetOkiAccountIdsAsync(userId, ct);
        return states.ToDictionary(s => s.Key,
            s => NetWorthCalculator.BalanceOn(s.Value, NetWorthCalculator.AccountOperations(operations[s.Key], deposits[s.Key], taxFree: okiBankIds.Contains(s.Key)), clock.Today));
    }

    /// <summary>
    /// Stan konta na koniec dnia - od pierwszego stanu konto liczy się do majątku. Stan z tego samego dnia zastępuje poprzedni, z innego
    /// dopisuje się do historii (saldo między stanami liczy się z operacji konta); null - konto wraca poza majątek (wszystkie stany usunięte).
    /// </summary>
    public async Task SetBankBalanceAsync(Guid userId, Guid accountId, BalanceAnchor? anchor, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if ((await bank.GetAccountsAsync(userId, ct)).All(a => a.Id != accountId))
        {
            throw new DomainException("Konto bankowe nie istnieje.");
        }

        var states = (await GetBankStatesAsync(userId, ct)).ToDictionary(s => s.Key, s => s.Value);
        if (anchor is null)
        {
            states.Remove(accountId);
        }
        else
        {
            CheckBankState(anchor);
            var updated = states.GetValueOrDefault(accountId, []).Where(s => s.Date != anchor.Date)
                .Append(anchor with { Balance = MoneyMath.Round2(anchor.Balance) }).OrderBy(s => s.Date).ToList();
            if (updated.Count > MaxBankStates)
            {
                throw new DomainException($"Konto może mieć najwyżej {MaxBankStates} wpisanych stanów.");
            }

            states[accountId] = updated;
        }

        await WriteBankStatesAsync(userId, states, ct);
    }

    /// <summary>Sprawdza stan konta przed zapisem - okno konta woła je przed zapisaniem nowego konta, żeby błędny stan nie zostawił konta bez stanu.</summary>
    public void CheckBankState(BalanceAnchor anchor)
    {
        if (anchor.Date > clock.Today || anchor.Date < clock.Today.AddYears(-50))
        {
            throw new DomainException("Stan konta podaj na dzień dzisiejszy albo wcześniejszy.");
        }

        if (Math.Abs(anchor.Balance) > 1_000_000_000m)
        {
            throw new DomainException("Saldo konta jest poza dopuszczalnym zakresem.");
        }
    }

    /// <summary>Usuwa jeden wpisany stan konta (np. pomyłkę); ostatniego nie da się usunąć - wtedy zdejmuje się konto z majątku.</summary>
    public async Task RemoveBankStateAsync(Guid userId, Guid accountId, DateOnly date, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var states = (await GetBankStatesAsync(userId, ct)).ToDictionary(s => s.Key, s => s.Value);
        if (!states.TryGetValue(accountId, out var own))
        {
            throw new DomainException("Konto nie ma wpisanych stanów.");
        }

        var left = own.Where(s => s.Date != date).ToList();
        if (left.Count == 0)
        {
            throw new DomainException("To jedyny wpisany stan - zamiast niego usuń konto z majątku.");
        }

        states[accountId] = left;
        await WriteBankStatesAsync(userId, states, ct);
    }

    private async Task WriteBankStatesAsync(Guid userId, Dictionary<Guid, IReadOnlyList<BalanceAnchor>> states, CancellationToken ct, bool notify = true)
    {
        await BankStatesStore.WriteAsync(settings, userId, states, ct);
        if (notify)
        {
            events.RaiseNetWorthChanged(userId);
        }
    }

    /// <summary>Konto wpisane ręcznie w majątku według starszego zapisu (przed wspólną listą kont bankowych).</summary>
    private sealed record LegacyManualAccount(string? Name, string? Currency, List<BalanceAnchor>? States);

    /// <summary>
    /// Konta wpisane ręcznie w majątku (starszy zapis) przechodzą na listę kont bankowych razem z wpisanymi stanami - jednorazowo, przy
    /// pierwszym otwarciu majątku przez właściciela.
    /// </summary>
    private async Task ConvertManualAccountsAsync(Guid userId, CancellationToken ct)
    {
        if (await ReadAsync<List<LegacyManualAccount>>(userId, SettingKeys.NetWorthManualAccounts, ct) is not { Count: > 0 } legacy)
        {
            return;
        }

        var states = (await GetBankStatesAsync(userId, ct)).ToDictionary(s => s.Key, s => s.Value);
        foreach (var manual in legacy.Where(m => m.States is { Count: > 0 } && !string.IsNullOrWhiteSpace(m.Name)))
        {
            var account = await bank.SaveAccountAsync(userId, null, new BankAccountInput(manual.Name!, BankKind.Other, manual.Currency ?? Currencies.Pln, null), ct);
            states[account.Id] = manual.States!.OrderBy(s => s.Date).ToList();
        }

        await WriteBankStatesAsync(userId, states, ct, notify: false);
        await settings.SetUserSettingAsync(userId, SettingKeys.NetWorthManualAccounts, string.Empty, ct);
    }

    // ---------------------------------------------------------------- pomocnicze

    private static string? Trim(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? throw new DomainException($"Tekst może mieć najwyżej {max} znaków.") : text;
    }

    private async Task<T?> ReadAsync<T>(Guid userId, string key, CancellationToken ct) where T : class
    {
        if (await settings.GetUserSettingAsync(userId, key, ct) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException)
        {
            return null; // uszkodzony zapis - jak brak
        }
    }

    private async Task WriteAsync<T>(Guid userId, string key, T value, CancellationToken ct)
    {
        await settings.SetUserSettingAsync(userId, key, JsonSerializer.Serialize(value), ct);
        events.RaiseNetWorthChanged(userId);
    }
}

/// <summary>
/// Pamięć podręczna skrótu majątku netto (<see cref="NetWorthService.GetSummaryAsync"/>) - jedna na proces (singleton),
/// unieważniana przy zmianie danych portfela, wydatków, składników majątku, notowań, dnia oraz przy zmianie kluczy użytkownika.
/// </summary>
public sealed class NetWorthSummaryCache
{
    internal ConcurrentDictionary<Guid, (string Version, DateTime At, decimal BankPln, decimal EstatesPln, decimal MovablesPln, decimal LoansPln)> Entries { get; } = new();

    /// <summary>Usuwa zapamiętany skrót użytkownika (wylogowanie, zmiana lub zamknięcie kluczy danych).</summary>
    public void Forget(Guid userId) => Entries.TryRemove(userId, out _);

    /// <summary>Czy w pamięci jest skrót użytkownika - do testów.</summary>
    internal int Count(Guid userId) => Entries.ContainsKey(userId) ? 1 : 0;
}
