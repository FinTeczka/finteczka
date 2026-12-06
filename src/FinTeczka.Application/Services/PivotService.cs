using System.Globalization;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Licensing;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

/// <summary>
/// Dane źródłowe i zapis profili dla strony „Tabela przestawna” (<c>/pivot</c>):
/// przygotowuje płaskie rekordy <see cref="PivotRow"/> źródeł danych (pozycje portfela, sprzedaże z wynikiem zrealizowanym, operacje
/// inwestycyjne, dywidendy i odsetki, wydatki) oraz zapisuje własne profile użytkownika w zaszyfrowanym ustawieniu
/// <see cref="SettingKeys.PivotProfiles"/>. Samą tabelę liczy <see cref="PivotCatalog.BuildGrid"/>. Źródło sprzedaży jest w planie
/// FinTeczka Plus (<see cref="ProFeature.PivotRealized"/>, licencja właściciela portfela) - pozostałe źródła są darmowe.
/// </summary>
public sealed class PivotService(
    PortfolioService portfolio,
    TransactionService transactions,
    AccessService access,
    BankService bank,
    FxService fx,
    SettingsService settings,
    IPivotRealizedProvider realizedProvider,
    IAppClock clock)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Wiersze wybranego źródła danych dla tabeli przestawnej (Wydatki zawsze prywatne - dla <paramref name="viewerId"/>). Sprzedaże bez
    /// planu Plus właściciela kończą się <see cref="ProRequiredException"/> - także w eksporcie.
    /// </summary>
    public async Task<IReadOnlyList<PivotRow>> GetRowsAsync(Guid viewerId, Guid ownerId, PivotDataset dataset, CancellationToken ct = default) => dataset switch
    {
        PivotDataset.Holdings => await LoadHoldingsAsync(viewerId, ownerId, ct),
        PivotDataset.Realized => await realizedProvider.LoadAsync(viewerId, ownerId, ct),
        PivotDataset.Transactions => await LoadTransactionsAsync(viewerId, ownerId, incomeOnly: false, ct),
        PivotDataset.Income => await LoadTransactionsAsync(viewerId, ownerId, incomeOnly: true, ct),
        PivotDataset.Expenses => await LoadExpensesAsync(viewerId, ct),
        _ => [],
    };

    /// <summary>Zapisane własne profile użytkownika (bez wbudowanych szablonów).</summary>
    public async Task<List<PivotProfile>> GetUserProfilesAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
        {
            return [];
        }

        return ParseProfiles(await settings.GetUserSettingAsync(userId, SettingKeys.PivotProfiles, ct));
    }

    /// <summary>Zapisuje albo aktualizuje profil użytkownika (po <see cref="PivotProfile.Id"/>).</summary>
    public async Task<List<PivotProfile>> SaveUserProfileAsync(Guid userId, PivotProfile profile, CancellationToken ct = default)
    {
        var list = await GetUserProfilesAsync(userId, ct);
        var clean = PivotCatalog.Sanitize(profile with { IsBuiltIn = false });
        var idx = list.FindIndex(p => string.Equals(p.Id, clean.Id, StringComparison.Ordinal));
        if (idx >= 0)
        {
            list[idx] = clean;
        }
        else
        {
            list.Add(clean);
        }

        await PersistAsync(userId, list, ct);
        return list;
    }

    /// <summary>Usuwa własny profil użytkownika o podanym identyfikatorze.</summary>
    public async Task<List<PivotProfile>> DeleteUserProfileAsync(Guid userId, string profileId, CancellationToken ct = default)
    {
        var list = await GetUserProfilesAsync(userId, ct);
        if (list.RemoveAll(p => string.Equals(p.Id, profileId, StringComparison.Ordinal)) > 0)
        {
            await PersistAsync(userId, list, ct);
        }

        return list;
    }

    private async Task PersistAsync(Guid userId, List<PivotProfile> profiles, CancellationToken ct)
    {
        if (userId != Guid.Empty)
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.PivotProfiles, JsonSerializer.Serialize(profiles, JsonOptions), ct);
        }
    }

    public static List<PivotProfile> ParseProfiles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            var items = JsonSerializer.Deserialize<List<PivotProfile>>(json, JsonOptions);
            return items?.Select(p => PivotCatalog.Sanitize(p with { IsBuiltIn = false })).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task<IReadOnlyList<PivotRow>> LoadHoldingsAsync(Guid viewerId, Guid ownerId, CancellationToken ct)
    {
        var snapshot = await portfolio.GetSnapshotAsync(viewerId, ownerId, ct);
        var totalSecurities = snapshot.SecuritiesPln;
        var rows = new List<PivotRow>();
        foreach (var account in snapshot.Accounts)
        {
            var institution = PivotCatalog.InstitutionOf(account.Account);
            var wrapper = account.Account.Wrapper.DisplayName();
            foreach (var h in account.Holdings)
            {
                var valueOrig = MoneyMath.Round2(h.ValueInCurrency);
                var costOrig = MoneyMath.Round2(h.CostInCurrency);
                var resultOrig = MoneyMath.Round2(valueOrig - costOrig);
                var resultOrigPct = costOrig == 0m ? 0m : Math.Round(resultOrig / Math.Abs(costOrig) * 100m, 2);
                rows.Add(new PivotRow
                {
                    Account = account.Account.Name,
                    Institution = institution,
                    Wrapper = wrapper,
                    AssetClass = h.TypeName,
                    Sector = string.IsNullOrWhiteSpace(h.Instrument.Sector) ? "Nieprzypisany" : h.Instrument.Sector,
                    Country = PivotCatalog.CountryOf(h.Instrument.Country),
                    Currency = h.Currency,
                    Symbol = h.Symbol,
                    Name = h.Name,
                    InstrumentId = h.Instrument.Id,
                    ResultSide = PivotCatalog.ResultSideOf(h.UnrealizedPln),
                    ValuePln = h.ValuePln,
                    ValueOrig = valueOrig,
                    CostPln = h.CostPln,
                    CostOrig = costOrig,
                    ResultPln = h.UnrealizedPln,
                    ResultOrig = resultOrig,
                    ResultPct = h.UnrealizedPercent is { } up ? Math.Round(up, 2) : 0m,
                    ResultOrigPct = resultOrigPct,
                    DayChangePln = h.DayChangePln,
                    DayChangePct = h.DayChangePercent is { } dp ? Math.Round(dp, 2) : 0m,
                    WeightPct = totalSecurities == 0m ? 0m : Math.Round(h.ValuePln / totalSecurities * 100m, 2),
                    Quantity = h.Quantity,
                    Count = 1m,
                });
            }
        }

        return rows;
    }

    private async Task<IReadOnlyList<PivotRow>> LoadTransactionsAsync(Guid viewerId, Guid ownerId, bool incomeOnly, CancellationToken ct)
    {
        var all = await transactions.GetAsync(viewerId, ownerId, null, ct);
        var selected = incomeOnly
            ? all.Where(v => v.Transaction.Type is TransactionType.Dividend or TransactionType.Interest && !v.Transaction.OutsidePortfolio).ToList()
            : all.Where(v => !v.Transaction.OutsidePortfolio).ToList();
        if (selected.Count == 0)
        {
            return [];
        }

        var institutions = (await access.GetVisibleAccountsAsync(viewerId, ownerId, ct)).ToDictionary(a => a.Id, PivotCatalog.InstitutionOf);
        var currencies = selected.Select(v => v.Transaction.Currency).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var from = selected.Min(v => v.Transaction.TradeDate);
        var to = clock.Today;
        var fxTable = await fx.GetTableAsync(currencies, from, to, ensure: true, ct);
        var current = await fx.GetCurrentRatesAsync(ct);

        // Kwoty operacji są w walucie rachunku pieniężnego (Transaction.Currency) - do złotych przelicza je kurs NBP tej waluty z dnia
        // operacji (ostatni znany), zapasowo bieżący. Kurs operacji (Transaction.FxRate) przelicza walutę waloru na walutę rachunku,
        // więc tu się nie nadaje. Waluta bez żadnego kursu daje 0 zł jak w wycenie portfela, a nie kwotę po kursie 1.
        decimal RateFor(Transaction t) => Currencies.IsPln(t.Currency)
            ? 1m
            : fxTable.GetRateOnOrBefore(t.Currency, t.TradeDate)?.Rate ?? (current.TryGetValue(t.Currency, out var cur) ? cur : 0m);

        var rows = new List<PivotRow>(selected.Count);
        foreach (var v in selected)
        {
            var t = v.Transaction;
            var rate = RateFor(t);
            var grossOrig = MoneyMath.Round2(t.GrossAmount);
            var feeOrig = MoneyMath.Round2(t.Fee);
            var taxOrig = MoneyMath.Round2(t.Tax);
            var netOrig = incomeOnly
                ? MoneyMath.Round2(t.GrossAmount - t.Tax - t.Fee)
                : MoneyMath.Round2(v.CashEffect);
            var grossPln = MoneyMath.Round2(t.GrossAmount * rate);
            var feePln = MoneyMath.Round2(t.Fee * rate);
            var taxPln = MoneyMath.Round2(t.Tax * rate);
            var netPln = incomeOnly
                ? MoneyMath.Round2((t.GrossAmount - t.Tax - t.Fee) * rate)
                : MoneyMath.Round2(v.CashEffect * rate);
            var date = t.TradeDate;
            // „Prowizja %” to koszt handlu: liczy się z kupna i sprzedaży, a wpłaty czy dywidendy nie wchodzą do mianownika.
            var isTrade = t.Type is TransactionType.Buy or TransactionType.Sell;

            rows.Add(new PivotRow
            {
                Year = date.Year.ToString(CultureInfo.InvariantCulture),
                Quarter = PivotCatalog.QuarterOf(date.Year, date.Month),
                Month = PivotCatalog.MonthOf(date.Year, date.Month),
                MonthOfYear = PivotCatalog.MonthOfYear(date.Month),
                Type = t.Type.DisplayName(),
                Account = v.BrokerAccountName,
                Institution = institutions.GetValueOrDefault(t.BrokerAccountId, "Inna"),
                Wrapper = v.Wrapper.DisplayName(),
                AssetClass = v.Instrument?.TypeName ?? "Gotówka",
                Sector = string.IsNullOrWhiteSpace(v.Instrument?.Sector) ? "Nieprzypisany" : v.Instrument!.Sector!,
                Country = PivotCatalog.CountryOf(v.Instrument?.Country),
                Currency = t.Currency,
                Symbol = v.Instrument?.Symbol ?? "Gotówka",
                Name = v.Instrument?.Name ?? "Gotówka",
                InstrumentId = v.Instrument?.Id,
                AmountPln = grossPln,
                AmountOrig = grossOrig,
                GrossPln = grossPln,
                GrossOrig = grossOrig,
                FeePln = feePln,
                FeeOrig = feeOrig,
                TaxPln = taxPln,
                TaxOrig = taxOrig,
                NetPln = netPln,
                NetOrig = netOrig,
                TaxPct = grossPln == 0m ? 0m : Math.Round(taxPln / grossPln * 100m, 2),
                FeePct = !isTrade || grossPln == 0m ? 0m : Math.Round(feePln / grossPln * 100m, 2),
                TradeAmountPln = isTrade ? grossPln : 0m,
                TradeFeePln = isTrade ? feePln : 0m,
                Quantity = t.Quantity,
                Count = 1m,
            });
        }

        return rows;
    }

    private async Task<IReadOnlyList<PivotRow>> LoadExpensesAsync(Guid userId, CancellationToken ct)
    {
        var accounts = (await bank.GetAccountsAsync(userId, ct)).ToDictionary(a => a.Id, a => a.Name);
        var categories = (await bank.GetCategoriesAsync(userId, ct)).ToDictionary(c => c.Key, StringComparer.Ordinal);
        var txs = await bank.GetTransactionsAsync(userId, ct);

        var totalSpent = txs.Sum(t => BudgetCalculator.Spent(t) ?? 0m);
        var rows = new List<PivotRow>(txs.Count);
        foreach (var t in txs)
        {
            var pln = t.AmountPln ?? (Currencies.IsPln(t.Currency) ? t.Amount : 0m);
            var spent = BudgetCalculator.Spent(t) ?? 0m;
            var income = t.Kind == BankTransactionKind.Income ? Math.Max(0m, pln) : 0m;
            var cat = t.CategoryKey is not null && categories.TryGetValue(t.CategoryKey, out var found) ? found : null;
            var counterparty = !string.IsNullOrWhiteSpace(t.Counterparty) ? t.Counterparty.Trim()
                : !string.IsNullOrWhiteSpace(t.Description) ? ShortText(t.Description.Trim(), 42)
                : "Nieznany";

            rows.Add(new PivotRow
            {
                Year = t.Date.Year.ToString(CultureInfo.InvariantCulture),
                Quarter = PivotCatalog.QuarterOf(t.Date.Year, t.Date.Month),
                Month = PivotCatalog.MonthOf(t.Date.Year, t.Date.Month),
                MonthOfYear = PivotCatalog.MonthOfYear(t.Date.Month),
                Type = t.Kind.DisplayName(),
                CategoryGroup = cat?.Group ?? "Bez kategorii",
                Category = cat?.Name ?? "Bez kategorii",
                Account = accounts.GetValueOrDefault(t.BankAccountId, "Konto"),
                Currency = t.Currency,
                Counterparty = counterparty,
                ExpensePln = spent,
                ExpenseSharePct = totalSpent == 0m ? 0m : Math.Round(spent / totalSpent * 100m, 2),
                IncomePln = income,
                AmountPln = pln,
                AmountOrig = MoneyMath.Round2(t.Amount),
                Count = 1m,
            });
        }

        return rows;
    }

    private static string ShortText(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
