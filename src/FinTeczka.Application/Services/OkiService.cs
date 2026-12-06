using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Application.Services;

/// <summary>Średnie wartości aktywów jednego OKI w grupach (oszczędnościowa, krajowa, bez zwolnienia) i liczba dni wyceny.</summary>
public sealed record OkiAccountAverage(Guid AccountId, string Name, int Days, IReadOnlyList<decimal> Averages, bool IsBankAccount = false)
{
    public decimal Total => Averages.Sum();
}

/// <summary>Walor obecny na rachunkach OKI w badanym roku wraz z automatyczną i ręczną klasyfikacją grupy zwolnienia OKI.</summary>
public sealed record OkiInstrumentRow(
    Guid InstrumentId,
    string Symbol,
    string Name,
    InstrumentType Type,
    string Currency,
    OkiAssetGroup AutoGroup,
    OkiAssetGroup? ManualGroup,
    OkiAssetGroup EffectiveGroup,
    bool Unsupported);

/// <summary>Szacunek podatku OKI za rok: wynik, średnie kont, walory na OKI, zakres dni (rok niepełny - do dziś) i uwagi.</summary>
public sealed record OkiTaxEstimate(
    OkiTaxResult Result,
    IReadOnlyList<OkiAccountAverage> Accounts,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<OkiInstrumentRow>? Instruments = null)
{
    public bool FullYear => From.DayOfYear == 1 && To == new DateOnly(From.Year, 12, 31);
    public IReadOnlyList<OkiInstrumentRow> InstrumentRows => Instruments ?? [];
}

/// <summary>
/// Podatek od wartości aktywów OKI (Opis.txt pkt 80, <see cref="OkiTax"/>, oki.gov.pl): dzienna wycena każdego rachunku OKI właściciela
/// (inwestycyjnego i bankowego/lokat) w grupach aktywów, średnie z korektą o wpłaty i podatek od sumy średnich ponad zwolnienia.
/// Za rok bieżący - szacunek ze średniej do dziś. Rozlicza się go zeznaniem OKI-ZR w e-Urzędzie Skarbowym do 31 maja (na podstawie OKI-IN).
/// </summary>
public sealed class OkiService(
    PerformanceService performance,
    FundProfileService funds,
    BankService bank,
    NetWorthService netWorth,
    FxService fx,
    IBrokerAccountRepository brokerAccounts,
    ITransactionRepository transactions,
    SettingsService settings,
    IUserRepository users,
    AppEvents events,
    IAppClock clock)
{
    /// <summary>Czy użytkownik posiada przynajmniej jeden rachunek OKI (inwestycyjny albo bankowy).</summary>
    public async Task<bool> HasAnyOkiAsync(Guid userId, CancellationToken ct = default)
    {
        var brokers = await brokerAccounts.GetByOwnerAsync(userId, ct);
        if (brokers.Any(a => a.Wrapper == AccountWrapper.Oki))
        {
            return true;
        }

        return (await bank.GetOkiAccountIdsAsync(userId, ct)).Count > 0;
    }

    /// <summary>Ręczne przypisania walorów do grup OKI (np. fundusze SRI 1 → Oszczędnościowe, spółki GPW z kapitałem w walucie obcej → Bez zwolnienia).</summary>
    public async Task<Dictionary<Guid, OkiAssetGroup>> GetInstrumentGroupsAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (await settings.GetUserSettingAsync(ownerId, SettingKeys.OkiInstrumentGroups, ct) is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<Guid, OkiAssetGroup>>(json) ?? [];
            // Grupa przypisana walorowi scalonemu potem z duplikatem przechodzi na walor docelowy (jego własny wpis ma pierwszeństwo).
            return saved.Count == 0
                ? saved
                : InstrumentKeyedData.Remap(saved, await transactions.GetInstrumentAliasesAsync(ct), (target, _) => target)
                    .ToDictionary(g => g.Key, g => g.Value);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Ustawia albo usuwa (null = automatycznie) ręczną grupę OKI dla waloru właściciela.</summary>
    public async Task SetInstrumentGroupAsync(Guid userId, Guid instrumentId, OkiAssetGroup? group, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var map = await GetInstrumentGroupsAsync(userId, ct);
        if (group is { } chosen)
        {
            map[instrumentId] = chosen;
        }
        else
        {
            map.Remove(instrumentId);
        }

        await settings.SetUserSettingAsync(userId, SettingKeys.OkiInstrumentGroups, JsonSerializer.Serialize(map), ct);
        events.RaisePortfolioChanged(userId);
    }

    public async Task<OkiTaxEstimate?> GetEstimateAsync(Guid viewerId, Guid ownerId, int? year = null, CancellationToken ct = default)
    {
        var (data, _) = await performance.GetSliceAsync(new PerformanceRequest { ViewerId = viewerId, OwnerId = ownerId }, ct);
        var okis = data.Catalog.BrokerAccounts.Values.Where(a => a.Wrapper == AccountWrapper.Oki && data.Scope.Contains(a.Id)).ToList();

        // Konta bankowe są prywatne - do OKI wliczamy je wyłącznie właścicielowi (przy oglądaniu cudzego portfela ich nie widać).
        var bankOkis = new List<BankAccount>();
        if (viewerId == ownerId)
        {
            var okiBankIds = await bank.GetOkiAccountIdsAsync(ownerId, ct);
            if (okiBankIds.Count > 0)
            {
                bankOkis = (await bank.GetAccountsAsync(ownerId, ct))
                    .Where(a => okiBankIds.Contains(a.Id) && a.Bank != BankKind.Cash)
                    .ToList();
            }
        }

        if (okis.Count == 0 && bankOkis.Count == 0)
        {
            return null;
        }

        var today = clock.Today;
        var shown = year ?? today.Year;
        var from = new DateOnly(shown, 1, 1);
        var to = new DateOnly(shown, 12, 31) < today ? new DateOnly(shown, 12, 31) : today;
        var warnings = new List<string>();
        if (shown < OkiTax.FirstYear)
        {
            warnings.Add($"OKI działa od 1.01.{OkiTax.FirstYear} - za {shown} r. podatku nie ma; wynik pokazuje, ile wyniósłby przy tych aktywach.");
        }

        var profiles = await funds.GetForOwnerAsync(ownerId, ct);
        var manualGroups = await GetInstrumentGroupsAsync(ownerId, ct);
        var unclassifiedFunds = new SortedSet<string>(StringComparer.CurrentCulture);
        var unsupportedSymbols = new SortedSet<string>(StringComparer.CurrentCulture);
        var seenInstruments = new Dictionary<Guid, OkiInstrumentRow>();

        int InstrumentGroup(Guid instrumentId)
        {
            if (!data.Instruments.TryGetValue(instrumentId, out var instrument))
            {
                return (int)OkiAssetGroup.Other;
            }

            var share = PolishShare(profiles.GetValueOrDefault(instrumentId));
            var manual = manualGroups.TryGetValue(instrumentId, out var chosen) ? chosen : (OkiAssetGroup?)null;
            var autoGroup = OkiTax.GroupOf(instrument, share);
            var effective = OkiTax.GroupOf(instrument, share, manual);
            var unsupported = OkiTax.IsUnsupportedOnOki(instrument.Type);

            if (instrument.Type is InstrumentType.Etf or InstrumentType.Fund && manual is null && share is null && Currencies.IsPln(instrument.Currency))
            {
                unclassifiedFunds.Add(instrument.Symbol);
            }

            if (unsupported)
            {
                unsupportedSymbols.Add(instrument.Symbol);
            }

            seenInstruments.TryAdd(instrumentId, new OkiInstrumentRow(
                instrumentId, instrument.Symbol, instrument.Name, instrument.Type, instrument.Currency, autoGroup, manual, effective, unsupported));

            return (int)effective;
        }

        var accounts = new List<OkiAccountAverage>();
        var groupCount = Enum.GetValues<OkiAssetGroup>().Length;
        if (to >= from)
        {
            foreach (var account in okis)
            {
                var history = PortfolioHistoryBuilder.Build(new PortfolioHistoryRequest
                {
                    Transactions = data.Transactions,
                    Accounts = data.Catalog,
                    Instruments = data.Instruments,
                    Scope = new HashSet<Guid> { account.Id },
                    Prices = data.Prices,
                    Fx = data.Fx,
                    LotUnitValue = data.LotValue,
                    From = from,
                    To = to,
                    InstrumentGroup = InstrumentGroup,
                    CashGroup = cashId => (int)OkiTax.CashGroupOf(data.Catalog.CashAccounts[cashId].Currency, account.Broker),
                    GroupCount = groupCount,
                });
                // Dni posiadania konta (art. 23 ust. 2 - dni, w których podatnik miał OKI): od otwarcia (data otwarcia albo pierwsza operacja),
                // nie od początku roku, a konta zlikwidowanego (w archiwum) - do ostatniej operacji albo ostatniego dnia z aktywami, nie do końca roku
                // (dni z zerową wartością zaniżałyby średnią).
                var accountDates = data.Transactions.Where(t => t.BrokerAccountId == account.Id).Select(t => t.TradeDate).ToList();
                var opened = account.OpenedOn ?? accountDates.DefaultIfEmpty(to).Min();
                var closed = account.IsArchived
                    ? history.Where(d => d.Groups is { } g && g.Any(v => v != 0)).Select(d => d.Date).Concat(accountDates).DefaultIfEmpty(opened).Max()
                    : to;
                var days = history.Where(d => d.Date >= opened && d.Date <= closed && d.Groups is not null)
                    .Select(d => new OkiDay(d.Date, d.Groups!, d.Inflow, d.Outflow)).ToList();
                if (days.Count > 0)
                {
                    accounts.Add(new OkiAccountAverage(account.Id, account.Name, days.Count, OkiTax.Averages(days)));
                }
            }

            if (bankOkis.Count > 0)
            {
                var bankStates = await netWorth.GetBankStatesAsync(ownerId, ct);
                var bankDeposits = (await bank.GetDepositsAsync(ownerId, ct)).ToLookup(d => d.BankAccountId);
                var bankTxs = (await bank.GetTransactionsAsync(ownerId, ct)).ToLookup(t => t.BankAccountId);
                var foreignCurrencies = bankOkis.Select(b => b.Currency).Where(c => !Currencies.IsPln(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                var bankFx = foreignCurrencies.Count > 0 ? await fx.GetTableAsync(foreignCurrencies, from, to, ensure: true, ct) : null;
                var currentRates = foreignCurrencies.Count > 0 ? await fx.GetCurrentRatesAsync(ct) : null;

                foreach (var ba in bankOkis)
                {
                    var states = bankStates.GetValueOrDefault(ba.Id) ?? [];
                    var deps = bankDeposits[ba.Id].ToList();
                    var txs = bankTxs[ba.Id].ToList();
                    if (states.Count == 0 && deps.Count == 0)
                    {
                        warnings.Add($"Bankowe konto OKI „{ba.Name}” nie ma wpisanego stanu ani lokaty — wpisz saldo w Konta i instytucje, żeby weszło do średniej OKI.");
                        continue;
                    }

                    var ops = NetWorthCalculator.AccountOperations(txs.Select(t => (t.Date, t.Amount)), deps, taxFree: true).ToList();
                    var allDates = states.Select(s => s.Date)
                        .Concat(deps.Select(d => d.StartDate))
                        .Concat(txs.Select(t => t.Date))
                        .ToList();
                    var opened = allDates.DefaultIfEmpty(to).Min();
                    var closed = ba.IsArchived
                        ? allDates.Concat(deps.Where(d => d.EndDate is not null).Select(d => d.EndDate!.Value)).DefaultIfEmpty(opened).Max()
                        : to;
                    var start = opened > from ? opened : from;
                    var end = closed < to ? closed : to;
                    if (start > end)
                    {
                        continue;
                    }

                    // Konto walutowe: kurs z dnia wyceny (ostatni znany), zapasowo bieżący. Bez żadnego kursu wartości w złotych nie da się
                    // ustalić - konto zostaje poza średnią z uwagą, zamiast wejść do niej po kursie 1.
                    var isPln = Currencies.IsPln(ba.Currency);
                    var currentRate = !isPln && currentRates is not null && currentRates.TryGetValue(ba.Currency, out var cr) ? cr : (decimal?)null;
                    decimal? RateOn(DateOnly day) => isPln ? 1m : bankFx?.GetRateOnOrBefore(ba.Currency, day)?.Rate ?? currentRate;
                    if (RateOn(end) is not { } lastRate)
                    {
                        warnings.Add($"Bankowe konto OKI „{ba.Name}”: brak kursu {ba.Currency} - konto nie weszło do średniej OKI. " +
                                     "Sprawdź walutę konta albo wróć tu, gdy kursy NBP się pobiorą.");
                        continue;
                    }

                    var txByDate = txs.Where(t => t.Kind != BankTransactionKind.Excluded).ToLookup(t => t.Date);
                    var groupIdx = isPln ? (int)OkiAssetGroup.Savings : (int)OkiAssetGroup.Other;
                    var days = new List<OkiDay>(end.DayNumber - start.DayNumber + 1);
                    for (var d = start; d <= end; d = d.AddDays(1))
                    {
                        var bal = states.Count > 0 ? NetWorthCalculator.BalanceOn(states, ops, d) : 0m;
                        var depSum = deps.Where(x => x.IsActiveOn(d)).Sum(x => x.Amount);
                        var rawVal = Math.Max(0m, bal + depSum);
                        var rate = RateOn(d) ?? lastRate;
                        var values = new decimal[groupCount];
                        values[groupIdx] = MoneyMath.Round2(rawVal * rate);
                        decimal inflow = 0m, outflow = 0m;
                        foreach (var tx in txByDate[d])
                        {
                            if (tx.Amount > 0) inflow += MoneyMath.Round2(tx.Amount * rate);
                            else if (tx.Amount < 0) outflow += MoneyMath.Round2(-tx.Amount * rate);
                        }

                        days.Add(new OkiDay(d, values, inflow, outflow));
                    }

                    if (days.Count > 0)
                    {
                        accounts.Add(new OkiAccountAverage(ba.Id, ba.Name, days.Count, OkiTax.Averages(days), IsBankAccount: true));
                    }
                }
            }
        }

        var sums = Enumerable.Range(0, groupCount).Select(g => accounts.Sum(a => a.Averages[g])).ToList();
        var result = OkiTax.Calculate(shown, sums);
        if (!result.RateKnown)
        {
            warnings.Add($"Stawki na {shown} r. jeszcze nie ogłoszono (minister finansów ogłasza ją do 30 listopada roku poprzedniego) - przyjęto ostatnią znaną, {result.Rate:P2}.");
        }

        if (!result.LimitsKnown)
        {
            warnings.Add($"Progi zwolnienia od 2030 r. podlegają corocznej waloryzacji o inflację — dla {shown} r. przyjęto ostatnie znane ({result.SavingsLimit:N0} / {result.TotalLimit:N0} zł).");
        }

        if (unclassifiedFunds.Count > 0)
        {
            warnings.Add($"Fundusze bez składu krajów i ręcznej grupy OKI: {string.Join(", ", unclassifiedFunds)} - liczone bez zwolnienia. "
                         + "Możesz przypisać ich oficjalną grupę OKI (do 25 000 zł dla SRI 1 / do 100 000 zł / bez zwolnienia) w tabeli walorów poniżej albo uzupełnić kraje w Wskaźniki → Struktura.");
        }

        if (unsupportedSymbols.Count > 0)
        {
            warnings.Add($"Walory spoza katalogu OKI (opcje, CFD, kontrakty terminowe, kryptowaluty): {string.Join(", ", unsupportedSymbols)} — "
                         + "ustawa o OKI nie obejmuje instrumentów pochodnych ani kryptowalut; sprawdź rodzaj rachunku.");
        }

        if (to < new DateOnly(shown, 12, 31))
        {
            warnings.Add($"Rok niezakończony: średnia z dni do {to:dd.MM.yyyy} - podatek za cały rok zależy od wartości aktywów do końca grudnia.");
        }

        var instrumentRows = seenInstruments.Values.OrderBy(r => r.EffectiveGroup).ThenBy(r => r.Symbol, StringComparer.CurrentCulture).ToList();
        return new OkiTaxEstimate(result, accounts, from, to, warnings, instrumentRows);
    }

    /// <summary>Udział Polski w składzie funduszu (ułamek) - przybliżenie udziału aktywów kwalifikowanych; null - brak krajów w składzie.</summary>
    private static decimal? PolishShare(FundProfile? profile) => profile is { HasCountries: true }
        ? profile.Countries.GetValueOrDefault("PL") is var share && share > 1 ? share / 100m : profile.Countries.GetValueOrDefault("PL")
        : null;
}
