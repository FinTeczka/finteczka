using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

/// <summary>Wycena portfela użytkownika (lub udostępnionego portfela) na bieżący moment.</summary>
public sealed class PortfolioService(
    AccessService access,
    ITransactionRepository transactions,
    TransactionReadCache txCache,
    InstrumentCatalog catalog,
    FxService fx,
    BondService bonds,
    AppEvents events,
    IAppClock clock)
{
    private static readonly ConcurrentDictionary<string, (DateTime At, PortfolioSnapshot Snapshot)> Cache = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(2);

    /// <summary>Usuwa migawki, w których użytkownik jest widzem albo właścicielem (zmiana jego kluczy danych - wylogowanie, udostępnienie).</summary>
    public static void Forget(Guid userId)
    {
        var id = userId.ToString("N");
        foreach (var key in Cache.Keys.Where(k => k.Split(':') is [var viewer, var owner, ..] && (viewer == id || owner == id)))
        {
            Cache.TryRemove(key, out _);
        }
    }

    /// <summary>Zwraca bieżącą migawkę z pamięci podręcznej, jeśli jest świeża - pozwala Pulpitowi wyrenderować się od razu bez mignięcia szkieletu.</summary>
    public bool TryGetCachedSnapshot(Guid viewerId, Guid ownerId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PortfolioSnapshot? snapshot)
    {
        var key = $"{viewerId:N}:{ownerId:N}:{events.DataVersion}:{events.MarketVersion}";
        if (Cache.TryGetValue(key, out var hit) && clock.UtcNow - hit.At < CacheTtl)
        {
            snapshot = hit.Snapshot;
            return true;
        }

        snapshot = null;
        return false;
    }

    public async Task<PortfolioSnapshot> GetSnapshotAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default)
    {
        var key = $"{viewerId:N}:{ownerId:N}:{events.DataVersion}:{events.MarketVersion}";
        if (Cache.TryGetValue(key, out var hit) && clock.UtcNow - hit.At < CacheTtl)
        {
            return hit.Snapshot;
        }

        var snapshot = await BuildAsync(viewerId, ownerId, ct);
        foreach (var stale in Cache.Keys.Where(k => k.StartsWith($"{viewerId:N}:{ownerId:N}:", StringComparison.Ordinal) && k != key))
        {
            Cache.TryRemove(stale, out _);
        }

        Cache[key] = (clock.UtcNow, snapshot);
        return snapshot;
    }

    private async Task<PortfolioSnapshot> BuildAsync(Guid viewerId, Guid ownerId, CancellationToken ct)
    {
        var accounts = await access.GetVisibleAccountsAsync(viewerId, ownerId, ct);
        var canEdit = viewerId == ownerId;
        var today = clock.Today;
        if (accounts.Count == 0)
        {
            return new PortfolioSnapshot { AsOfUtc = clock.UtcNow, OwnerUserId = ownerId, IsReadOnly = !canEdit };
        }

        var catalog = new AccountCatalog(accounts);
        var allTxs = await txCache.GetByBrokerAccountsAsync(viewerId, ownerId, accounts.Select(a => a.Id).ToList(), transactions, ct);
        var instrumentMap = await LoadInstrumentsAsync(allTxs, ownerId, ct); // w widoku właściciela portfela (jego wersje walorów)
        var currencies = accounts.SelectMany(a => a.CashAccounts).Select(c => c.Currency)
            .Concat(instrumentMap.Values.Select(i => i.Currency)).Distinct().ToList();
        var firstDate = allTxs.Count == 0 ? today : allTxs.Min(t => t.TradeDate);
        var fxTable = await fx.GetTableAsync(currencies, firstDate, today, ensure: true, ct);
        var current = await fx.GetCurrentRatesAsync(ct);
        var engine = new FifoEngine(catalog, instrumentMap, fxTable, ConversionMode.Valuation);
        var full = engine.Process(allTxs);
        // Partie poza portfelem (np. obligacje dzieci): do wglądu z pełnej księgi, a wszystkie sumy, wyniki i alokacje - z operacji bez nich.
        var outside = OutsidePortfolioLots.Acquisitions(allTxs);
        var txs = OutsidePortfolioLots.Apply(allTxs, full);
        var ledger = outside.Count == 0 ? full : engine.Process(txs);
        var valuator = await bonds.CreateLotValuatorAsync(instrumentMap, ct);
        var marketPrice = await TransferPricesAsync(txs, instrumentMap, ownerId, ct);
        var warnings = ledger.Warnings.Select(w => w.Message).ToList();

        decimal Rate(string currency)
        {
            if (Currencies.IsPln(currency))
            {
                return 1m;
            }

            if (current.TryGetValue(currency, out var r))
            {
                return r;
            }

            var msg = $"Brak kursu {currency}/PLN - wartości w tej walucie pominięte w sumach.";
            if (!warnings.Contains(msg))
            {
                warnings.Add(msg);
            }

            return 0m;
        }

        var scope = accounts.Select(a => a.Id).ToHashSet();
        var accountViews = new List<AccountView>();
        foreach (var account in accounts.OrderBy(a => a.IsArchived).ThenBy(a => a.SortOrder).ThenBy(a => a.Name))
        {
            var cash = account.CashAccounts
                .Select(c =>
                {
                    // Do centów - ułamki z raportów brokera (np. 0,0029 USD) nie mogą dawać „≈ 0,01 zł” przy saldzie 0,00.
                    var balance = MoneyMath.Round2(ledger.CashBalance(c.Id));
                    return new CashBalanceView(c.Id, account.Id, c.Name, c.Currency, balance, MoneyMath.Round2(balance * Rate(c.Currency)));
                })
                .Where(c => !account.CashAccounts.First(x => x.Id == c.CashAccountId).IsArchived || c.Balance != 0)
                .ToList();

            var holdings = ledger.OpenLots
                .Where(l => l.BrokerAccountId == account.Id)
                .GroupBy(l => (l.SecuritiesAccountId, l.InstrumentId))
                .Select(g => BuildHolding(account, catalog, g.Key.SecuritiesAccountId, instrumentMap[g.Key.InstrumentId], g.ToList(), today, Rate, valuator, warnings))
                .OrderByDescending(h => h.ValuePln)
                .ToList();

            accountViews.Add(new AccountView
            {
                Account = account,
                CanEdit = canEdit,
                Cash = cash,
                Holdings = holdings,
                NetDepositsPln = NetFlowsPln(txs, new HashSet<Guid> { account.Id }, catalog, fxTable, marketPrice),
                RealizedPln = ledger.Realized.Where(r => r.BrokerAccountId == account.Id).Sum(r => r.ProfitPln ?? 0),
                IncomePln = ledger.Income.Where(i => i.BrokerAccountId == account.Id).Sum(i => i.NetPln ?? 0),
                BaseRate = Currencies.IsPln(account.BaseCurrency) ? 1m : Rate(account.BaseCurrency),
            });
        }

        var total = accountViews.Sum(a => a.TotalPln);
        accountViews = accountViews.Select(a => a with
        {
            Holdings = a.Holdings.Select(h => h with { WeightPercent = total == 0 ? 0 : h.ValuePln / total * 100m }).ToList(),
        }).ToList();

        var year = today.Year;
        var fees = txs.Where(t => scope.Contains(t.BrokerAccountId))
            .Sum(t => (t.Fee + t.Type switch { TransactionType.Fee => t.GrossAmount, TransactionType.FeeRefund => -t.GrossAmount, _ => 0m }) * (fxTable.GetRateOnOrBefore(t.Currency, t.TradeDate)?.Rate ?? Rate(t.Currency)));
        var taxes = txs.Where(t => scope.Contains(t.BrokerAccountId))
            .Sum(t => (t.Tax + t.Type switch
            {
                TransactionType.Tax => t.GrossAmount,
                TransactionType.TaxRefund => -t.GrossAmount,
                _ => 0m,
            }) * (fxTable.GetRateOnOrBefore(t.Currency, t.TradeDate)?.Rate ?? Rate(t.Currency)));

        var outsideLots = full.OpenLots
            .Where(l => outside.ContainsKey(l.OpenTransactionId) && catalog.BrokerAccounts.ContainsKey(l.BrokerAccountId))
            .Select(l => new OutsideLotView(l.OpenTransactionId, outside[l.OpenTransactionId].HolderLabel,
                BuildHolding(catalog.BrokerAccounts[l.BrokerAccountId], catalog, l.SecuritiesAccountId, instrumentMap[l.InstrumentId], [l], today, Rate,
                    valuator, warnings)))
            .OrderBy(o => o.LabelOrDefault, StringComparer.CurrentCulture).ThenBy(o => o.Holding.FirstPurchase)
            .ToList();

        var snapshot = new PortfolioSnapshot
        {
            AsOfUtc = clock.UtcNow,
            OwnerUserId = ownerId,
            IsReadOnly = !canEdit,
            Accounts = accountViews,
            OutsideLots = outsideLots,
            Warnings = warnings,
            RealizedPln = ledger.Realized.Sum(r => r.ProfitPln ?? 0),
            RealizedYtdPln = ledger.Realized.Where(r => r.SellDate.Year == year).Sum(r => r.ProfitPln ?? 0),
            Realized = ledger.Realized.Where(r => instrumentMap.ContainsKey(r.InstrumentId))
                .Select(r => new RealizedLotView(r, instrumentMap[r.InstrumentId])).ToList(),
            DividendsPln = ledger.Income.Where(i => i.Type == TransactionType.Dividend).Sum(i => i.NetPln ?? 0),
            DividendsYtdPln = ledger.Income.Where(i => i.Type == TransactionType.Dividend && i.Date.Year == year).Sum(i => i.NetPln ?? 0),
            InterestPln = ledger.Income.Where(i => i.Type == TransactionType.Interest).Sum(i => i.NetPln ?? 0),
            InterestYtdPln = ledger.Income.Where(i => i.Type == TransactionType.Interest && i.Date.Year == year).Sum(i => i.NetPln ?? 0),
            FeesPln = MoneyMath.Round2(fees),
            TaxesPaidPln = MoneyMath.Round2(taxes),
            NetDepositsPln = NetFlowsPln(txs, scope, catalog, fxTable, marketPrice),
        };

        return snapshot with
        {
            ByAssetClass = Slices(snapshot.Holdings.GroupBy(h => h.Instrument.Type.DisplayName()).Select(g => (g.Key, g.Sum(h => h.ValuePln)))
                .Append(("Gotówka", snapshot.CashPln)), total),
            ByCurrency = Slices(snapshot.Holdings.GroupBy(h => h.Currency).Select(g => (g.Key, g.Sum(h => h.ValuePln)))
                .Concat(snapshot.Cash.GroupBy(c => c.Currency).Select(g => (g.Key, g.Sum(c => c.BalancePln))))
                .GroupBy(x => x.Item1).Select(g => (g.Key, g.Sum(x => x.Item2))), total),
            ByAccount = Slices(accountViews.Select(a => (a.Account.Name, a.TotalPln)), total),
            ByInstrument = TopSlices(snapshot.AggregatedHoldings.Select(h => (h.Symbol, h.ValuePln, (Guid?)h.Instrument.Id)), total, 10),
        };
    }

    /// <summary>Pozostały koszt partii (z prowizją) w walucie instrumentu - przy rozliczeniu w innej walucie po kursie z transakcji, jak u brokera.</summary>
    private static decimal AverageCostInPriceCurrency(Lot lot) =>
        lot.CostCurrency == lot.PriceCurrency ? lot.RemainingCost
        : lot.PriceRate is > 0 ? lot.RemainingCost / lot.PriceRate.Value
        : lot.UnitPrice * lot.Quantity;

    private static HoldingView BuildHolding(BrokerAccount account, AccountCatalog catalog, Guid securitiesAccountId, Instrument instrument,
        List<Lot> lots, DateOnly today, Func<string, decimal> rate, Func<Guid, DateOnly, DateOnly, decimal?> valuator, List<string> warnings)
    {
        var qty = lots.Sum(l => l.Quantity);
        var fxRate = rate(instrument.Currency);
        decimal valueCcy, dayChangeCcy;
        decimal? unitPrice;
        var live = true;

        if (instrument.Type == InstrumentType.TreasuryBond)
        {
            decimal value = 0, yesterday = 0;
            foreach (var lot in lots)
            {
                var purchase = DateOnly.FromDateTime(lot.OpenDate);
                var v = valuator(instrument.Id, purchase, today);
                if (v is null)
                {
                    live = false;
                    v = lot.UnitPrice;
                }

                value += lot.Quantity * v.Value;
                yesterday += lot.Quantity * (valuator(instrument.Id, purchase, today.AddDays(-1)) ?? v.Value);
            }

            valueCcy = MoneyMath.Round2(value);
            dayChangeCcy = valueCcy - MoneyMath.Round2(yesterday);
            unitPrice = qty == 0 ? null : valueCcy / qty;
            if (!live)
            {
                warnings.Add($"{instrument.Symbol}: brak parametrów serii - obligacje wycenione po cenie zakupu.");
            }
        }
        else
        {
            unitPrice = instrument.CurrentPrice(today);
            if (unitPrice is null)
            {
                live = false;
                unitPrice = lots.OrderBy(l => l.OpenDate).Last().UnitPrice;
            }

            var expired = instrument.IsExpiredOption(today);
            var expiredMessage = $"{instrument.Symbol}: termin opcji minął {instrument.ExpiryDate:dd.MM.yyyy} - pozycja wyceniona na 0. Dodaj jej zamknięcie " +
                                 "(wygaśnięcie, wykonanie albo przydzielenie), żeby rozliczyć wynik.";
            if (expired && !warnings.Contains(expiredMessage)) // ta sama opcja na kilku kontach - jedno ostrzeżenie
            {
                warnings.Add(expiredMessage);
            }

            valueCcy = qty * unitPrice.Value;
            dayChangeCcy = !expired && instrument.LastPrice is { } p && instrument.PreviousClose is { } pc ? qty * (p - pc) : 0;
        }

        var costPln = lots.Sum(l => l.RemainingCostPln ?? l.RemainingCost * rate(l.CostCurrency));
        return new HoldingView
        {
            BrokerAccountId = account.Id,
            BrokerAccountName = account.Name,
            AccountLabel = catalog.Labels.GetValueOrDefault(account.Id, account.Name),
            Broker = account.Broker,
            Wrapper = account.Wrapper,
            Accounts = [new HoldingAccount(account.Id, account.Name, account.Broker, catalog.Labels.GetValueOrDefault(account.Id, account.Name))],
            SecuritiesAccountId = securitiesAccountId,
            SecuritiesAccountName = catalog.SecuritiesAccounts.TryGetValue(securitiesAccountId, out var s) ? s.Name : string.Empty,
            Instrument = instrument,
            Quantity = qty,
            // Średni koszt jednostki z prowizją (jak „avg price” u brokerów); koszt w innej walucie - po kursie z transakcji.
            AveragePrice = qty == 0 ? 0 : lots.Sum(AverageCostInPriceCurrency) / qty,
            CostPln = MoneyMath.Round2(costPln),
            Price = unitPrice,
            ValueInCurrency = MoneyMath.Round2(valueCcy),
            ValuePln = MoneyMath.Round2(valueCcy * fxRate),
            DayChangePln = MoneyMath.Round2(dayChangeCcy * fxRate),
            HasLivePrice = live,
            FirstPurchase = lots.Min(l => l.OpenDate),
            Lots = lots.OrderBy(l => l.OpenDate).ToList(),
        };
    }

    /// <summary>Wpłaty netto (PLN, kurs z dnia operacji) - przelewy wewnątrz zakresu nie są przepływem.</summary>
    /// <summary>
    /// Cena rynkowa waloru z dnia (w jego walucie) dla przeniesień papierów bez ceny (wpis ręczny): z historii notowań, inaczej z ostatniej
    /// transakcji do tego dnia, inaczej bieżące notowanie - jak wycena przeniesienia w historii portfela.
    /// </summary>
    private async Task<Func<Guid, DateOnly, (decimal Price, string Currency)?>> TransferPricesAsync(IReadOnlyList<Transaction> txs,
        IReadOnlyDictionary<Guid, Instrument> instrumentMap, Guid ownerId, CancellationToken ct)
    {
        var unpriced = txs.Where(t => t.Type == TransactionType.SecurityTransfer && t.Price <= 0 && t.InstrumentId is not null).ToList();
        var series = unpriced.Count == 0
            ? new Dictionary<Guid, PriceSeries>()
            : (await catalog.GetHistoriesAsync(ownerId, unpriced.Select(t => t.InstrumentId!.Value).Distinct().ToList(), unpriced.Min(t => t.TradeDate).AddDays(-10), ct))
                .ToDictionary(kv => kv.Key, kv => new PriceSeries(kv.Value));
        return (instrumentId, date) =>
        {
            if (!instrumentMap.TryGetValue(instrumentId, out var instrument))
            {
                return null;
            }

            var price = (series.TryGetValue(instrumentId, out var s) ? s.OnOrBefore(date) : null)
                        ?? txs.Where(t => t.InstrumentId == instrumentId && t.Price > 0 && t.TradeDate <= date && t.Type is TransactionType.Buy or TransactionType.Sell
                                                                                                                       or TransactionType.DeliveryIn)
                            .OrderBy(t => t.Date).LastOrDefault()?.Price
                        ?? instrument.LastPrice;
            return price is { } p ? (p, instrument.Currency) : null;
        };
    }

    public static decimal NetFlowsPln(IReadOnlyList<Transaction> txs, ISet<Guid> scope, AccountCatalog catalog, IFxRateLookup fxTable,
        Func<Guid, DateOnly, (decimal Price, string Currency)?>? marketPrice = null)
    {
        decimal Rate(string currency, DateOnly date) => Currencies.IsPln(currency) ? 1m : fxTable.GetRateOnOrBefore(currency, date)?.Rate ?? 0m;
        bool InScopeCash(Guid? id) => id is { } c && catalog.CashAccounts.TryGetValue(c, out var ca) && scope.Contains(ca.BrokerAccountId);
        bool InScopeSec(Guid? id) => id is { } s && catalog.SecuritiesAccounts.TryGetValue(s, out var sa) && scope.Contains(sa.BrokerAccountId);

        decimal total = 0;
        foreach (var t in txs)
        {
            var date = t.TradeDate;
            switch (t.Type)
            {
                case TransactionType.Deposit or TransactionType.Withdrawal when InScopeCash(t.CashAccountId):
                    total += t.CashEffect * Rate(t.Currency, date);
                    break;
                case TransactionType.CashTransfer or TransactionType.CurrencyExchange:
                    var src = InScopeCash(t.CashAccountId);
                    var dst = InScopeCash(t.CounterCashAccountId);
                    if (src && !dst)
                    {
                        total += t.CashEffect * Rate(t.Currency, date);
                    }
                    else if (!src && dst)
                    {
                        total += t.CounterCashEffect * Rate(t.CounterCurrency ?? t.Currency, date);
                    }

                    break;
                case TransactionType.DeliveryIn when InScopeSec(t.SecuritiesAccountId):
                    // Koszt nabycia jest w walucie operacji także bez rachunku pieniężnego (cena może być w innej walucie).
                    total += t.AcquisitionCost * Rate(t.Currency, date);
                    break;
                case TransactionType.DeliveryOut when InScopeSec(t.SecuritiesAccountId):
                    total -= t.Quantity * t.Price * Rate(t.PriceCurrency ?? t.Currency, date);
                    break;
                case TransactionType.SecurityTransfer:
                    var s1 = InScopeSec(t.SecuritiesAccountId);
                    var s2 = InScopeSec(t.CounterSecuritiesAccountId);
                    if (s1 != s2)
                    {
                        // Przeniesienie poza zakres (np. na konto nieudostępnione) - wartość wg ceny podanej w operacji, a bez niej
                        // (wpis ręczny) - wg ceny rynkowej z dnia, jak w historii portfela.
                        var (price, currency) = t.Price > 0 ? (t.Price, t.PriceCurrency ?? t.Currency)
                            : marketPrice?.Invoke(t.InstrumentId!.Value, date) ?? (0m, t.Currency);
                        var value = t.Quantity * price * Rate(currency, date);
                        total += s1 ? -value : value;
                    }

                    break;
            }
        }

        return MoneyMath.Round2(total);
    }

    private async Task<Dictionary<Guid, Instrument>> LoadInstrumentsAsync(IReadOnlyList<Transaction> txs, Guid ownerId, CancellationToken ct)
    {
        var ids = txs.Where(t => t.InstrumentId is not null).Select(t => t.InstrumentId!.Value).Distinct().ToList();
        return (await catalog.GetAsync(ownerId, ids, ct)).ToDictionary(i => i.Id);
    }

    private static List<AllocationSlice> Slices(IEnumerable<(string Label, decimal Value)> items, decimal total) =>
        Slices(items.Select(i => (i.Label, i.Value, (Guid?)null)), total);

    /// <summary>Wycinki według etykiety (i waloru, gdy podany - do linku przy symbolu), od największego.</summary>
    private static List<AllocationSlice> Slices(IEnumerable<(string Label, decimal Value, Guid? Id)> items, decimal total) => items
        .Where(i => i.Value > 0)
        .GroupBy(i => (i.Label, i.Id)).Select(g => (g.Key.Label, g.Key.Id, Value: g.Sum(x => x.Value)))
        .OrderByDescending(i => i.Value)
        .Select(i => new AllocationSlice(i.Label, MoneyMath.Round2(i.Value), total == 0 ? 0 : Math.Round(i.Value / total * 100m, 2), i.Id))
        .ToList();

    private static List<AllocationSlice> TopSlices(IEnumerable<(string Label, decimal Value, Guid? Id)> items, decimal total, int top)
    {
        var all = Slices(items, total);
        if (all.Count <= top)
        {
            return all;
        }

        var rest = all.Skip(top).ToList();
        return [.. all.Take(top), new AllocationSlice("Pozostałe", rest.Sum(r => r.ValuePln), rest.Sum(r => r.Percent))];
    }
}
