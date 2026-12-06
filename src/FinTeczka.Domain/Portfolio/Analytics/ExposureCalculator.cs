using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <param name="InstrumentId">Walor wycinka (największe pozycje) - do linku przy symbolu; null - kraj, sektor, waluta albo pozycja funduszu spoza katalogu.</param>
public sealed record ExposureSlice(string Label, decimal ValuePln, double Share, Guid? InstrumentId = null);

/// <summary>Stan na koniec miesiąca: wartość według waluty (papiery w walucie notowań + gotówka) i udział 10 największych pozycji.</summary>
public sealed record ExposurePoint(DateOnly Date, IReadOnlyDictionary<string, decimal> ByCurrency, double? TopTenShare);

/// <summary>Posiadany fundusz albo ETF ze składem „na wskroś” (null - składu nie ma: liczy się jak jedna pozycja).</summary>
public sealed record FundExposure(Guid InstrumentId, string Symbol, string Name, decimal ValuePln, double Share, FundProfile? Profile);

public sealed record ExposureReport
{
    public int Positions { get; init; }
    /// <summary>Udział 10 największych pozycji w wartości papierów.</summary>
    public double? TopTenShare { get; init; }
    /// <summary>Efektywna liczba pozycji: 1 / suma kwadratów udziałów (indeks Herfindahla) - ile równych pozycji dawałoby taką koncentrację.</summary>
    public double? EffectivePositions { get; init; }
    public IReadOnlyList<ExposureSlice> Top { get; init; } = [];
    /// <summary>
    /// Największe ekspozycje łącznie z pozycjami funduszy: spółka trzymana bezpośrednio i przez fundusze to jedna pozycja, a część funduszu
    /// poza jego wypisanymi pozycjami - osobna („pozostałe pozycje”). Puste, gdy żaden posiadany fundusz nie ma listy pozycji.
    /// </summary>
    public IReadOnlyList<ExposureSlice> TopLookThrough { get; init; } = [];
    /// <summary>Posiadane fundusze i ETF-y z ich składem (kraje, sektory, pozycje), od największego.</summary>
    public IReadOnlyList<FundExposure> Funds { get; init; } = [];
    public IReadOnlyList<ExposureSlice> Countries { get; init; } = [];
    /// <summary>Kraje emitentów według kodu ISO (pusty - nieustalony) - do mapy świata (Opis.txt pkt 67).</summary>
    public IReadOnlyList<ExposureSlice> CountryCodes { get; init; } = [];
    public IReadOnlyList<ExposureSlice> Sectors { get; init; } = [];
    /// <summary>Waluty: papiery w walucie notowań i gotówka.</summary>
    public IReadOnlyList<ExposureSlice> Currencies { get; init; } = [];
    public IReadOnlyList<ExposurePoint> History { get; init; } = [];
}

/// <summary>
/// Koncentracja i ekspozycja portfela: dziś (pozycje, kraje, sektory, waluty) i w czasie (waluty, udział 10 największych). Fundusz albo ETF
/// ze znanym składem (<see cref="FundProfile"/>) liczy się do krajów i sektorów swoich pozycji („na wskroś”), bez składu - jak jedna pozycja.
/// </summary>
public static class ExposureCalculator
{
    /// <summary>Etykieta akcji bez sektora na karcie instrumentu.</summary>
    public const string NoSector = "Brak danych o sektorze";
    /// <summary>Tyle największych ekspozycji „na wskroś” trafia do raportu.</summary>
    public const int TopLookThroughCount = 15;

    public static ExposureReport Calculate(IReadOnlyList<Transaction> transactions, AccountCatalog accounts, ValuationSource valuation,
        ISet<Guid> scope, DateOnly from, DateOnly to, IReadOnlyDictionary<Guid, FundProfile>? funds = null)
    {
        var engine = new FifoEngine(accounts, valuation.Instruments, valuation.Fx, ConversionMode.Valuation);
        // Opcje poza strukturą (kraje, sektory, waluty, klasy) - to zakład na cenę innego waloru, a nie jego część.
        bool InScope(Lot l) => scope.Contains(l.BrokerAccountId)
                               && !(valuation.Instruments.TryGetValue(l.InstrumentId, out var instrument) && instrument.Type.IsOutsideAllocation());

        // Stan na koniec każdego miesiąca okresu (ostatni - na dzień „do”) z jednego przebiegu księgi, a nie pełnego FIFO na każdy miesiąc.
        var dates = new List<DateOnly>();
        for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
        {
            dates.Add(month.AddMonths(1).AddDays(-1) is var end && end < to ? end : to);
        }

        if (dates.Count == 0 || dates[^1] != to)
        {
            dates.Add(to);
        }

        var states = new Dictionary<DateOnly, (IReadOnlyDictionary<Guid, HoldingValue> Holdings, Dictionary<string, decimal> Cash)>();
        engine.Process(transactions.Where(t => t.TradeDate <= to), dates, (date, ledger, lots) =>
        {
            var cash = new Dictionary<string, decimal>();
            foreach (var (id, balance) in ledger.CashBalances)
            {
                if (accounts.CashAccounts.TryGetValue(id, out var account) && scope.Contains(account.BrokerAccountId) && balance != 0)
                {
                    cash[account.Currency] = cash.GetValueOrDefault(account.Currency) + balance * valuation.Rate(account.Currency, date);
                }
            }

            states[date] = (valuation.Holdings(lots, date, InScope), cash);
        });
        (IReadOnlyDictionary<Guid, HoldingValue> Holdings, Dictionary<string, decimal> Cash) StateAt(DateOnly date) => states[date];

        Instrument? Ins(Guid id) => valuation.Instruments.GetValueOrDefault(id);
        static double? TopTen(IEnumerable<decimal> values)
        {
            var list = values.Where(v => v > 0).OrderByDescending(v => v).ToList();
            var total = list.Sum();
            return total > 0 ? (double)(list.Take(10).Sum() / total) : null;
        }

        static List<ExposureSlice> Slices(IEnumerable<(string Label, decimal Value)> items)
        {
            var grouped = items.GroupBy(i => i.Label).Select(g => (Label: g.Key, Value: g.Sum(i => i.Value))).Where(g => g.Value > 0).ToList();
            var total = grouped.Sum(g => g.Value);
            return grouped.OrderByDescending(g => g.Value).Select(g => new ExposureSlice(g.Label, Common.MoneyMath.Round2(g.Value), total > 0 ? (double)(g.Value / total) : 0)).ToList();
        }

        var (holdings, cash) = StateAt(to);
        var securities = holdings.Values.Where(h => h.ValuePln > 0).ToList();
        var total = securities.Sum(h => h.ValuePln);
        var shares = total > 0 ? securities.Select(h => (double)(h.ValuePln / total)).ToList() : [];

        string? CountryCode(HoldingValue h) => Ins(h.InstrumentId) is { } i
            ? Countries.Normalize(i.Country ?? (i.Isin is { Length: >= 2 } isin ? isin[..2] : null)) : null;
        static string CountryLabel(string code) => Countries.PolishName(code);
        string Sector(HoldingValue h) => Ins(h.InstrumentId) switch
        {
            { Sector: { Length: > 0 } sector } => sector,
            { Type: InstrumentType.Etf or InstrumentType.Fund } => "ETF i fundusze",
            { Type: InstrumentType.TreasuryBond or InstrumentType.Bond } => "Obligacje",
            _ => NoSector,
        };

        FundProfile? Fund(HoldingValue h) => funds is not null && Ins(h.InstrumentId) is { Type: InstrumentType.Etf or InstrumentType.Fund }
            ? funds.GetValueOrDefault(h.InstrumentId) : null;

        // Udziały ze składu funduszu; suma ponad 100% (dźwignia, zaokrąglenia źródła) jest sprowadzana do 100%, a brakująca reszta
        // (gotówka, pozycje bez kraju albo sektora) trafia pod etykietę „reszty”.
        static IEnumerable<(string Label, decimal Value)> Spread(decimal value, IReadOnlyDictionary<string, decimal> shares, string rest)
        {
            var sum = shares.Values.Sum();
            var scale = sum > 1m ? 1m / sum : 1m;
            foreach (var (label, share) in shares)
            {
                yield return (label, value * share * scale);
            }

            if (sum < 0.9995m)
            {
                yield return (rest, value * (1m - sum));
            }
        }

        IEnumerable<(string Code, decimal Value)> CountryParts(HoldingValue h) => Fund(h) is { HasCountries: true } fund
            ? Spread(h.ValuePln, fund.Countries, string.Empty)
            : [(CountryCode(h) ?? string.Empty, h.ValuePln)];
        IEnumerable<(string Sector, decimal Value)> SectorParts(HoldingValue h) => Fund(h) is { HasSectors: true } fund
            ? Spread(h.ValuePln, fund.Sectors, FundProfile.CashSector)
            : [(Sector(h), h.ValuePln)];
        var countryParts = securities.SelectMany(CountryParts).ToList();

        var history = new List<ExposurePoint>();
        for (var month = new DateOnly(from.Year, from.Month, 1); month <= to; month = month.AddMonths(1))
        {
            var date = month.AddMonths(1).AddDays(-1) is var end && end < to ? end : to;
            var (h, c) = StateAt(date);
            var byCurrency = new Dictionary<string, decimal>(c);
            foreach (var holding in h.Values)
            {
                var currency = Ins(holding.InstrumentId)?.Currency ?? "PLN";
                byCurrency[currency] = byCurrency.GetValueOrDefault(currency) + holding.ValuePln;
            }

            history.Add(new ExposurePoint(date, byCurrency.Where(kv => kv.Value > 0).ToDictionary(kv => kv.Key, kv => Common.MoneyMath.Round2(kv.Value)),
                TopTen(h.Values.Select(x => x.ValuePln))));
        }

        return new ExposureReport
        {
            Positions = securities.Count,
            TopTenShare = TopTen(securities.Select(h => h.ValuePln)),
            EffectivePositions = shares.Count > 0 ? 1 / shares.Sum(s => s * s) : null,
            Top = TopPositions(securities, Ins),
            TopLookThrough = LookThroughTop(securities, Ins, Fund, total),
            Funds = securities.Where(h => Ins(h.InstrumentId) is { Type: InstrumentType.Etf or InstrumentType.Fund })
                .OrderByDescending(h => h.ValuePln)
                .Select(h => new FundExposure(h.InstrumentId, Ins(h.InstrumentId)!.Symbol, Ins(h.InstrumentId)!.Name, Common.MoneyMath.Round2(h.ValuePln),
                    total > 0 ? (double)(h.ValuePln / total) : 0, Fund(h)))
                .ToList(),
            Countries = Slices(countryParts.Select(p => (CountryLabel(p.Code), p.Value))),
            CountryCodes = Slices(countryParts),
            Sectors = Slices(securities.SelectMany(SectorParts)),
            Currencies = Slices(securities.Select(h => (Ins(h.InstrumentId)?.Currency ?? "PLN", h.ValuePln)).Concat(cash.Select(kv => (kv.Key, kv.Value)))),
            History = history,
        };
    }

    /// <summary>Dziesięć największych pozycji (walor z linkiem do jego strony) - udział w wartości papierów.</summary>
    private static List<ExposureSlice> TopPositions(IReadOnlyList<HoldingValue> securities, Func<Guid, Instrument?> instrument)
    {
        var positions = securities.GroupBy(h => h.InstrumentId).Select(g => (Id: g.Key, Value: g.Sum(h => h.ValuePln))).Where(p => p.Value > 0).ToList();
        var total = positions.Sum(p => p.Value);
        return positions.OrderByDescending(p => p.Value).Take(10)
            .Select(p => new ExposureSlice(instrument(p.Id)?.Symbol ?? "?", Common.MoneyMath.Round2(p.Value), total > 0 ? (double)(p.Value / total) : 0, p.Id))
            .ToList();
    }

    /// <summary>
    /// Największe ekspozycje z pozycjami funduszy. Pozycję funduszu łączy z bezpośrednią ten sam ISIN, a bez niego (źródło nie zawsze go
    /// podaje) - ten sam symbol i kraj; to przybliżenie, więc lista jest poglądowa.
    /// </summary>
    private static List<ExposureSlice> LookThroughTop(IReadOnlyList<HoldingValue> securities, Func<Guid, Instrument?> instrument,
        Func<HoldingValue, FundProfile?> fund, decimal total)
    {
        if (total <= 0 || !securities.Any(h => fund(h) is { Top.Count: > 0 }))
        {
            return [];
        }

        // Walor z katalogu (posiadany wprost albo fundusz przy „pozostałych pozycjach”) - do linku; pozycja funduszu spoza katalogu - bez.
        var values = new Dictionary<string, (string Label, decimal Value, Guid? Id)>(StringComparer.OrdinalIgnoreCase);
        var bySymbol = new Dictionary<string, (string Key, string? Country)>(StringComparer.OrdinalIgnoreCase);
        void Add(string key, string label, decimal value, Guid? id = null) =>
            values[key] = values.TryGetValue(key, out var known) ? (known.Label, known.Value + value, known.Id ?? id) : (label, value, id);

        foreach (var holding in securities.Where(h => fund(h) is not { Top.Count: > 0 }))
        {
            var i = instrument(holding.InstrumentId);
            var key = i?.Isin is { Length: > 0 } isin ? isin : "S:" + (i?.Symbol ?? holding.InstrumentId.ToString());
            Add(key, i?.Symbol ?? "?", holding.ValuePln, holding.InstrumentId);
            if (i is { Type: InstrumentType.Stock, Symbol.Length: > 0 })
            {
                bySymbol[i.Symbol] = (key, Countries.Normalize(i.Country ?? (i.Isin is { Length: >= 2 } own ? own[..2] : null)));
            }
        }

        foreach (var holding in securities)
        {
            if (fund(holding) is not { Top.Count: > 0 } profile)
            {
                continue;
            }

            var listed = 0m;
            foreach (var position in profile.Top)
            {
                var value = holding.ValuePln * position.Weight;
                listed += position.Weight;
                if (position.Isin is { Length: > 0 } isin && values.ContainsKey(isin))
                {
                    Add(isin, position.Name, value);
                }
                else if (position.Ticker is { Length: > 0 } ticker && bySymbol.TryGetValue(ticker, out var direct)
                         && (direct.Country is null || position.Country is null || direct.Country == position.Country))
                {
                    Add(direct.Key, ticker, value);
                }
                else
                {
                    Add(position.Isin ?? "N:" + position.Name, position.Name, value);
                }
            }

            if (listed < 0.9995m)
            {
                var symbol = instrument(holding.InstrumentId)?.Symbol ?? "?";
                Add("R:" + holding.InstrumentId, $"{symbol} - pozostałe pozycje", holding.ValuePln * (1m - listed), holding.InstrumentId);
            }
        }

        return values.Values.Where(v => v.Value > 0).OrderByDescending(v => v.Value).Take(TopLookThroughCount)
            .Select(v => new ExposureSlice(v.Label, Common.MoneyMath.Round2(v.Value), (double)(v.Value / total), v.Id)).ToList();
    }
}
