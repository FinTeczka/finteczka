using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Wartość portfela na koniec dnia wraz z przepływami zewnętrznymi (PLN).</summary>
public sealed record DailyValue(DateOnly Date, decimal Value, decimal NetFlow, decimal CashValue)
{
    /// <summary>Wpłaty (przepływy do portfela) i wypłaty dnia osobno - <see cref="NetFlow"/> to ich różnica.</summary>
    public decimal Inflow { get; init; }
    public decimal Outflow { get; init; }
    /// <summary>Wartość w grupach z <see cref="PortfolioHistoryRequest.InstrumentGroup"/> i <see cref="PortfolioHistoryRequest.CashGroup"/> (np. grupy OKI); bez nich null.</summary>
    public IReadOnlyList<decimal>? Groups { get; init; }
}

public sealed class PortfolioHistoryRequest
{
    public required IReadOnlyList<Transaction> Transactions { get; init; }
    public required AccountCatalog Accounts { get; init; }
    public required IReadOnlyDictionary<Guid, Instrument> Instruments { get; init; }
    /// <summary>Konta maklerskie wchodzące w zakres (przelewy spoza zakresu są przepływami zewnętrznymi).</summary>
    public required ISet<Guid> Scope { get; init; }
    public required IReadOnlyDictionary<Guid, PriceSeries> Prices { get; init; }
    public required IFxRateLookup Fx { get; init; }
    /// <summary>Wycena jednostki "na partię" (obligacje skarbowe): instrument, data zakupu, dzień.</summary>
    public Func<Guid, DateOnly, DateOnly, decimal?>? LotUnitValue { get; init; }
    public DateOnly? From { get; init; }
    public required DateOnly To { get; init; }
    /// <summary>Podział wartości na grupy (np. grupy aktywów OKI): numer grupy waloru i rachunku pieniężnego (od 0), liczba grup.</summary>
    public Func<Guid, int>? InstrumentGroup { get; init; }
    public Func<Guid, int>? CashGroup { get; init; }
    public int GroupCount { get; init; }
}

/// <summary>Odtwarza dzienną wartość portfela z historii transakcji i notowań.</summary>
public static class PortfolioHistoryBuilder
{
    public static IReadOnlyList<DailyValue> Build(PortfolioHistoryRequest r)
    {
        var txs = FifoEngine.Order(r.Transactions.Where(t => r.Scope.Contains(t.BrokerAccountId)
            || (t.CounterBrokerAccountId is { } cb && r.Scope.Contains(cb)))).ToList();
        if (txs.Count == 0)
        {
            return [];
        }

        var start = r.From ?? txs[0].TradeDate;
        var cash = new Dictionary<Guid, decimal>();
        var quantities = new Dictionary<Guid, decimal>();
        // Split i zamiana akcji dotyczą jednego rachunku papierów (jak w FifoEngine) - stany także per rachunek.
        var held = new Dictionary<(Guid Securities, Guid Instrument), decimal>();
        var appliedSplits = new HashSet<(Guid Instrument, DateOnly Date, decimal Ratio)>();
        var lotHoldings = new Dictionary<Guid, List<(DateOnly Purchase, decimal Qty)>>();
        var lastTradePrice = new Dictionary<Guid, decimal>();
        var result = new List<DailyValue>();
        var index = 0;

        bool InScopeCash(Guid? cashId) => cashId is { } id && r.Accounts.CashAccounts.TryGetValue(id, out var c) && r.Scope.Contains(c.BrokerAccountId);
        bool InScopeSec(Guid? secId) => secId is { } id && r.Accounts.SecuritiesAccounts.TryGetValue(id, out var s) && r.Scope.Contains(s.BrokerAccountId);
        bool UsesLots(Guid instrumentId) => r.LotUnitValue is not null && r.Instruments.TryGetValue(instrumentId, out var i) && i.Type == InstrumentType.TreasuryBond;

        decimal Fx(string currency, DateOnly date) => Currencies.IsPln(currency) ? 1m : r.Fx.GetRateOnOrBefore(currency, date)?.Rate ?? 0m;

        decimal UnitPrice(Guid instrumentId, DateOnly date) =>
            r.Instruments.TryGetValue(instrumentId, out var option) && option.IsExpiredOption(date) ? 0m // niezamknięta opcja po terminie
            : r.Prices.TryGetValue(instrumentId, out var s) && s.OnOrBefore(date) is { } p ? p
            : lastTradePrice.TryGetValue(instrumentId, out var lp) ? lp : 0m;

        decimal MarketValuePln(Guid instrumentId, decimal qty, DateOnly date)
        {
            if (!r.Instruments.TryGetValue(instrumentId, out var instrument))
            {
                return 0;
            }

            return qty * UnitPrice(instrumentId, date) * Fx(instrument.Currency, date);
        }

        void AddQty(Guid securitiesId, Guid instrumentId, decimal delta, DateOnly date)
        {
            held[(securitiesId, instrumentId)] = held.GetValueOrDefault((securitiesId, instrumentId)) + delta;
            quantities[instrumentId] = (quantities.TryGetValue(instrumentId, out var q) ? q : 0) + delta;
            if (!UsesLots(instrumentId))
            {
                return;
            }

            if (!lotHoldings.TryGetValue(instrumentId, out var lots))
            {
                lots = [];
                lotHoldings[instrumentId] = lots;
            }

            if (delta > 0)
            {
                lots.Add((date, delta));
                return;
            }

            var toRemove = -delta;
            for (var i = 0; i < lots.Count && toRemove > 0; i++)
            {
                var take = Math.Min(lots[i].Qty, toRemove);
                lots[i] = (lots[i].Purchase, lots[i].Qty - take);
                toRemove -= take;
            }

            lots.RemoveAll(l => l.Qty <= 0);
        }

        // Przetwarzamy transakcje sprzed początku zakresu, żeby uzyskać stan otwarcia.
        decimal ApplyTransaction(Transaction t)
        {
            var date = t.TradeDate;
            decimal flow = 0;
            var srcIn = InScopeCash(t.CashAccountId);
            var dstIn = InScopeCash(t.CounterCashAccountId);

            if (t.CashAccountId is { } c && srcIn)
            {
                cash[c] = (cash.TryGetValue(c, out var v) ? v : 0) + t.CashEffect;
            }

            if (t.CounterCashAccountId is { } cc && dstIn)
            {
                cash[cc] = (cash.TryGetValue(cc, out var v) ? v : 0) + t.CounterCashEffect;
            }

            if (t.InstrumentId is { } iid && t.Price > 0 && t.Type is TransactionType.Buy or TransactionType.Sell)
            {
                lastTradePrice[iid] = t.Price;
            }

            switch (t.Type)
            {
                case TransactionType.Deposit or TransactionType.Withdrawal when srcIn:
                    flow += t.CashEffect * Fx(t.Currency, date);
                    break;
                case TransactionType.CashTransfer or TransactionType.CurrencyExchange when srcIn != dstIn:
                    flow += srcIn
                        ? t.CashEffect * Fx(t.Currency, date)
                        : t.CounterCashEffect * Fx(t.CounterCurrency ?? r.Accounts.CashAccounts[t.CounterCashAccountId!.Value].Currency, date);
                    break;
            }

            if (t.InstrumentId is { } instrumentId && t.SecuritiesAccountId is { } secId)
            {
                var secIn = InScopeSec(secId);
                switch (t.Type)
                {
                    // Akcje ze spin-offu - część wartości spółki macierzystej, nie wpłata kapitału.
                    case TransactionType.Buy or TransactionType.SpinOff when secIn:
                        AddQty(secId, instrumentId, t.Quantity, date);
                        break;
                    case TransactionType.Sell or TransactionType.Redemption when secIn:
                        AddQty(secId, instrumentId, -t.Quantity, date);
                        break;
                    case TransactionType.DeliveryIn when secIn:
                        AddQty(secId, instrumentId, t.Quantity, date);
                        if (t.Price > 0)
                        {
                            lastTradePrice.TryAdd(instrumentId, t.Price);
                        }

                        flow += MarketValuePln(instrumentId, t.Quantity, date);
                        break;
                    case TransactionType.DeliveryOut when secIn:
                        flow -= MarketValuePln(instrumentId, t.Quantity, date);
                        AddQty(secId, instrumentId, -t.Quantity, date);
                        break;
                    case TransactionType.SecurityTransfer:
                        var dstSecIn = InScopeSec(t.CounterSecuritiesAccountId);
                        if (secIn && !dstSecIn)
                        {
                            flow -= MarketValuePln(instrumentId, t.Quantity, date);
                            AddQty(secId, instrumentId, -t.Quantity, date);
                        }
                        else if (!secIn && dstSecIn)
                        {
                            AddQty(t.CounterSecuritiesAccountId!.Value, instrumentId, t.Quantity, date);
                            flow += MarketValuePln(instrumentId, t.Quantity, date);
                        }
                        else if (secIn && dstSecIn && !UsesLots(instrumentId))
                        {
                            // Między rachunkami w zakresie - suma bez zmian, ale późniejszy split rachunku docelowego obejmie te akcje.
                            held[(secId, instrumentId)] = held.GetValueOrDefault((secId, instrumentId)) - t.Quantity;
                            held[(t.CounterSecuritiesAccountId!.Value, instrumentId)] = held.GetValueOrDefault((t.CounterSecuritiesAccountId!.Value, instrumentId)) + t.Quantity;
                        }

                        break;
                    case TransactionType.Conversion when secIn && t.RelatedInstrumentId is { } oldId && t.SplitRatio is not null:
                        // Akcje spółki przejmowanej zamienione na akcje przejmującej (na tym rachunku) - bez przepływu kapitału. Liczba otrzymanych
                        // akcji tą samą regułą co w FIFO (ułamek rozliczony gotówką, zamiana automatyczna z parytetu).
                        var converted = held.GetValueOrDefault((secId, oldId));
                        AddQty(secId, oldId, -converted, date);
                        AddQty(secId, instrumentId, FifoEngine.ReceivedShares(t, converted), date);
                        break;
                    case TransactionType.Split when secIn && t.SplitRatio is { } ratio:
                        // Tylko akcje tego rachunku; cena z ostatniej transakcji (instrument bez notowań) raz na zdarzenie splitu.
                        var current = held.GetValueOrDefault((secId, instrumentId));
                        held[(secId, instrumentId)] = current * ratio;
                        quantities[instrumentId] = (quantities.TryGetValue(instrumentId, out var total) ? total : 0) + current * (ratio - 1);
                        if (ratio > 0 && appliedSplits.Add((instrumentId, date, ratio)) && lastTradePrice.TryGetValue(instrumentId, out var lastPrice))
                        {
                            lastTradePrice[instrumentId] = lastPrice / ratio;
                        }

                        break;
                }
            }

            return flow;
        }

        while (index < txs.Count && txs[index].TradeDate < start)
        {
            ApplyTransaction(txs[index++]);
        }

        var grouped = r.GroupCount > 0 && r.InstrumentGroup is not null && r.CashGroup is not null;
        for (var day = start; day <= r.To; day = day.AddDays(1))
        {
            decimal flow = 0, inflow = 0, outflow = 0;
            while (index < txs.Count && txs[index].TradeDate == day)
            {
                var one = ApplyTransaction(txs[index++]);
                flow += one;
                (inflow, outflow) = one >= 0 ? (inflow + one, outflow) : (inflow, outflow - one);
            }

            var groups = grouped ? new decimal[r.GroupCount] : null;
            decimal cashValue = 0;
            foreach (var (cashId, balance) in cash)
            {
                if (balance != 0 && r.Accounts.CashAccounts.TryGetValue(cashId, out var ca))
                {
                    var value = balance * Fx(ca.Currency, day);
                    cashValue += value;
                    if (groups is not null)
                    {
                        groups[r.CashGroup!(cashId)] += value;
                    }
                }
            }

            decimal securities = 0;
            foreach (var (instrumentId, qty) in quantities)
            {
                if (qty == 0)
                {
                    continue;
                }

                decimal value = 0;
                if (UsesLots(instrumentId) && lotHoldings.TryGetValue(instrumentId, out var lots))
                {
                    foreach (var (purchase, lotQty) in lots)
                    {
                        value += lotQty * (r.LotUnitValue!(instrumentId, purchase, day) ?? UnitPrice(instrumentId, day));
                    }
                }
                else
                {
                    value = MarketValuePln(instrumentId, qty, day);
                }

                securities += value;
                if (groups is not null)
                {
                    groups[r.InstrumentGroup!(instrumentId)] += value;
                }
            }

            result.Add(new DailyValue(day, MoneyMath.Round2(cashValue + securities), MoneyMath.Round2(flow), MoneyMath.Round2(cashValue))
            {
                Inflow = MoneyMath.Round2(inflow),
                Outflow = MoneyMath.Round2(outflow),
                Groups = groups?.Select(MoneyMath.Round2).ToList(),
            });
        }

        return result;
    }
}
