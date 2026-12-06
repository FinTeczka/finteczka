using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio;

namespace FinTeczka.Application.Services;

/// <summary>Konto, na którym jest pozycja (pozycja zsumowana z kilku kont ma ich kilka); Label - nazwa jednoznaczna w filtrach („… · IKE”).</summary>
public sealed record HoldingAccount(Guid Id, string Name, BrokerKind Broker, string Label);

public sealed record CashBalanceView(Guid CashAccountId, Guid BrokerAccountId, string Name, string Currency, decimal Balance, decimal BalancePln);

public sealed record HoldingView
{
    public Guid BrokerAccountId { get; init; }
    public string BrokerAccountName { get; init; } = string.Empty;
    /// <summary>Nazwa konta jednoznaczna w filtrach (z rodzajem konta, np. „mBank eMakler · IKE”).</summary>
    public string AccountLabel { get; init; } = string.Empty;
    public BrokerKind Broker { get; init; }
    /// <summary>Rodzaj konta (IKE, IKZE…); w widoku łącznym z kont różnych rodzajów - zwykły.</summary>
    public AccountWrapper Wrapper { get; init; }
    /// <summary>Konta pozycji - jedno, a w widoku łącznym wszystkie, z których ją zsumowano.</summary>
    public IReadOnlyList<HoldingAccount> Accounts { get; init; } = [];
    public Guid SecuritiesAccountId { get; init; }
    public string SecuritiesAccountName { get; init; } = string.Empty;
    public required Instrument Instrument { get; init; }
    public decimal Quantity { get; init; }
    /// <summary>Średni koszt nabycia jednostki z prowizją, w walucie instrumentu (zakup w innej walucie - po kursie z transakcji, jak u brokera).</summary>
    public decimal AveragePrice { get; init; }
    public decimal CostPln { get; init; }
    /// <summary>Bieżąca cena jednostki w walucie instrumentu (obligacje: średnia wartość jednej sztuki).</summary>
    public decimal? Price { get; init; }
    public decimal ValueInCurrency { get; init; }
    public decimal ValuePln { get; init; }
    public decimal DayChangePln { get; init; }
    public bool HasLivePrice { get; init; }
    public DateTime FirstPurchase { get; init; }
    public decimal WeightPercent { get; init; }
    public IReadOnlyList<Lot> Lots { get; init; } = [];

    public decimal UnrealizedPln => ValuePln - CostPln;
    public decimal? UnrealizedPercent => CostPln == 0 ? null : UnrealizedPln / Math.Abs(CostPln) * 100m;
    public decimal? DayChangePercent => ValuePln - DayChangePln == 0 ? null : DayChangePln / (ValuePln - DayChangePln) * 100m;

    /// <summary>Koszt nabycia w walucie instrumentu (z prowizją).</summary>
    public decimal CostInCurrency => AveragePrice * Quantity;

    /// <summary>Walor w walucie obcej z wyceną i kosztem w tej walucie - wynik da się rozłożyć na cenę waloru i kurs waluty (Opis.txt pkt 53).</summary>
    private bool HasCurrencySplit => !Currencies.IsPln(Instrument.Currency) && ValueInCurrency != 0 && CostInCurrency > 0;

    /// <summary>Średni kurs waluty z zakupów (koszt w PLN do kosztu w walucie waloru); null - walor w PLN.</summary>
    public decimal? PurchaseFxRate => HasCurrencySplit ? CostPln / CostInCurrency : null;

    /// <summary>Kurs waluty z bieżącej wyceny; null - walor w PLN.</summary>
    public decimal? CurrentFxRate => HasCurrencySplit ? ValuePln / ValueInCurrency : null;

    /// <summary>
    /// Część wyniku niezrealizowanego z kursu waluty: koszt nabycia w walucie waloru po dzisiejszym kursie minus koszt w PLN z dni zakupu -
    /// o tyle zmieniłaby się wartość pozycji, gdyby cena waloru stała w miejscu. null - walor w PLN.
    /// </summary>
    public decimal? CurrencyResultPln => CurrentFxRate is { } rate ? MoneyMath.Round2(CostInCurrency * rate - CostPln) : null;

    /// <summary>
    /// Część wyniku z ceny waloru: zmiana wartości w walucie waloru po dzisiejszym kursie. Z <see cref="CurrencyResultPln"/> daje
    /// <see cref="UnrealizedPln"/> co do grosza. null - walor w PLN.
    /// </summary>
    public decimal? PriceResultPln => CurrencyResultPln is { } currency ? UnrealizedPln - currency : null;

    /// <summary>
    /// O ile zmieniłaby się wartość pozycji po cenie pozasesyjnej (pre-market / after-hours) zamiast ceny z sesji regularnej, w PLN -
    /// informacyjnie, wycena i historia zostają przy sesji regularnej. null - brak aktualnego notowania pozasesyjnego.
    /// </summary>
    public decimal? ExtendedChangePln => Instrument.HasCurrentExtendedPrice && Price is > 0 and var price && ValueInCurrency != 0
        ? MoneyMath.Round2(ValuePln / ValueInCurrency * Quantity * (Instrument.ExtendedPrice!.Value - price))
        : null;

    public string Symbol => Instrument.Symbol;
    public string Name => Instrument.Name;
    public string Currency => Instrument.Currency;
    public string TypeName => Instrument.Type.DisplayName();
}

public sealed record AccountView
{
    public required BrokerAccount Account { get; init; }
    public bool CanEdit { get; init; }
    public IReadOnlyList<CashBalanceView> Cash { get; init; } = [];
    public IReadOnlyList<HoldingView> Holdings { get; init; } = [];
    public decimal NetDepositsPln { get; init; }
    public decimal RealizedPln { get; init; }
    public decimal IncomePln { get; init; }
    /// <summary>Bieżący kurs waluty bazowej konta w PLN (1 dla kont złotowych, 0 gdy brak kursu).</summary>
    public decimal BaseRate { get; init; } = 1m;

    /// <summary>Konto w walucie obcej z kursem - wartości także w walucie bazowej, do porównania z wyciągiem brokera.</summary>
    public bool ShowsBaseCurrency => !Currencies.IsPln(Account.BaseCurrency) && BaseRate > 0;
    public decimal InBaseCurrency(decimal pln) => BaseRate > 0 ? MoneyMath.Round2(pln / BaseRate) : 0m;

    public decimal CashPln => Cash.Sum(c => c.BalancePln);
    public decimal SecuritiesPln => Holdings.Sum(h => h.ValuePln);
    public decimal TotalPln => CashPln + SecuritiesPln;
    public decimal CostPln => Holdings.Sum(h => h.CostPln);
    public decimal UnrealizedPln => Holdings.Sum(h => h.UnrealizedPln);
    public decimal? UnrealizedPercent => CostPln == 0 ? null : UnrealizedPln / Math.Abs(CostPln) * 100m;
    public decimal DayChangePln => Holdings.Sum(h => h.DayChangePln);
    public decimal? DayChangePercent => SecuritiesPln - DayChangePln == 0 ? null : DayChangePln / (SecuritiesPln - DayChangePln) * 100m;
    /// <summary>Zysk całkowity konta: wartość - wpłaty netto.</summary>
    public decimal TotalGainPln => TotalPln - NetDepositsPln;
}

/// <param name="InstrumentId">Walor wycinka (podział według instrumentów) - do linku przy symbolu; null - grupa, np. „Pozostałe”, waluta, konto.</param>
public sealed record AllocationSlice(string Label, decimal ValuePln, decimal Percent, Guid? InstrumentId = null);

/// <summary>
/// Partia poza portfelem (Opis.txt pkt 37, <see cref="Domain.Transactions.Transaction.OutsidePortfolio"/>) - np. obligacje dziecka: do wglądu z etykietą, poza sumami,
/// alokacją, wynikami i wskaźnikami portfela. <see cref="Holding"/> - wycena samej tej partii (jak pozycja portfela).
/// </summary>
/// <param name="TransactionId">Operacja nabycia partii - do zmiany etykiety albo powrotu do portfela.</param>
public sealed record OutsideLotView(Guid TransactionId, string? Label, HoldingView Holding)
{
    public const string NoLabel = "Bez etykiety";

    public string LabelOrDefault => string.IsNullOrWhiteSpace(Label) ? NoLabel : Label;

    // Pola kolumn tabeli - do sortowania i filtrów w nagłówkach.
    public string Symbol => Holding.Instrument.Symbol;
    public string Account => Holding.AccountLabel;
    public DateTime PurchaseDate => Holding.FirstPurchase;
    public decimal Quantity => Holding.Quantity;
    public decimal AveragePrice => Holding.AveragePrice;
    public decimal? Price => Holding.Price;
    public decimal CostPln => Holding.CostPln;
    public decimal ValuePln => Holding.ValuePln;
    public decimal ResultPln => Holding.UnrealizedPln;
    public decimal? ResultPercent => Holding.UnrealizedPercent;
    public decimal DayChangePln => Holding.DayChangePln;
    public decimal? DayChangePercent => Holding.DayChangePercent;
    public decimal WeightPercent => Holding.WeightPercent;
}

/// <summary>Grupa partii poza portfelem dla jednej etykiety „Dla kogo” (np. jednego dziecka) z jej podsumowaniem i udziałem partii w grupie.</summary>
public sealed record OutsideGroupView(string Label, IReadOnlyList<OutsideLotView> Lots)
{
    public decimal CostPln => Lots.Sum(o => o.CostPln);
    public decimal ValuePln => Lots.Sum(o => o.ValuePln);
    public decimal ResultPln => ValuePln - CostPln;
    public decimal? ResultPercent => CostPln == 0 ? null : ResultPln / Math.Abs(CostPln) * 100m;
    public decimal DayChangePln => Lots.Sum(o => o.DayChangePln);
    public decimal? DayChangePercent => ValuePln - DayChangePln == 0 ? null : DayChangePln / (ValuePln - DayChangePln) * 100m;
}

/// <summary>Zrealizowana część partii (sprzedaż, wykup, zamknięcie pozycji wystawionej) razem z walorem - do przekrojów wyniku zrealizowanego.</summary>
public sealed record RealizedLotView(RealizedLot Lot, Instrument Instrument);

public sealed record PortfolioSnapshot
{
    public DateTime AsOfUtc { get; init; }
    public Guid OwnerUserId { get; init; }
    public bool IsReadOnly { get; init; }
    public IReadOnlyList<AccountView> Accounts { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];

    public decimal RealizedPln { get; init; }
    public decimal RealizedYtdPln { get; init; }
    /// <summary>Rozliczone partie z tej samej księgi co <see cref="RealizedPln"/> (wycena portfela: kursy z dnia operacji, nie PIT-38).</summary>
    public IReadOnlyList<RealizedLotView> Realized { get; init; } = [];
    public decimal DividendsPln { get; init; }
    public decimal DividendsYtdPln { get; init; }
    public decimal InterestPln { get; init; }
    public decimal InterestYtdPln { get; init; }
    public decimal FeesPln { get; init; }
    public decimal TaxesPaidPln { get; init; }
    public decimal NetDepositsPln { get; init; }

    public IReadOnlyList<AllocationSlice> ByAssetClass { get; init; } = [];
    public IReadOnlyList<AllocationSlice> ByCurrency { get; init; } = [];
    public IReadOnlyList<AllocationSlice> ByAccount { get; init; } = [];
    public IReadOnlyList<AllocationSlice> ByInstrument { get; init; } = [];

    /// <summary>Partie poza portfelem (np. obligacje dzieci) - poza <see cref="Accounts"/>, więc poza wszystkimi sumami portfela.</summary>
    public IReadOnlyList<OutsideLotView> OutsideLots { get; init; } = [];

    /// <summary>Partie poza portfelem pogrupowane według etykiety „Dla kogo” z udziałem każdej partii w swojej grupie.</summary>
    public IReadOnlyList<OutsideGroupView> OutsideGroups => OutsideLots
        .GroupBy(o => o.LabelOrDefault, StringComparer.CurrentCulture)
        .Select(g =>
        {
            var total = g.Sum(o => o.ValuePln);
            var lots = g.Select(o => o with
            {
                Holding = o.Holding with { WeightPercent = total == 0 ? 0m : Math.Round(o.ValuePln / total * 100m, 2) },
            }).ToList();
            return new OutsideGroupView(g.Key, lots);
        })
        .ToList();

    public IEnumerable<HoldingView> Holdings => Accounts.SelectMany(a => a.Holdings);

    /// <summary>Suma <see cref="HoldingView.ExtendedChangePln"/> pozycji z notowaniem pozasesyjnym; null - żadna go nie ma.</summary>
    public decimal? ExtendedChangePln
    {
        get
        {
            var changes = Holdings.Select(h => h.ExtendedChangePln).OfType<decimal>().ToList();
            return changes.Count == 0 ? null : changes.Sum();
        }
    }
    public IEnumerable<CashBalanceView> Cash => Accounts.SelectMany(a => a.Cash);

    public decimal CashPln => Accounts.Sum(a => a.CashPln);
    public decimal SecuritiesPln => Accounts.Sum(a => a.SecuritiesPln);
    public decimal TotalPln => CashPln + SecuritiesPln;
    public decimal CostPln => Accounts.Sum(a => a.CostPln);
    public decimal UnrealizedPln => Accounts.Sum(a => a.UnrealizedPln);
    public decimal? UnrealizedPercent => CostPln == 0 ? null : UnrealizedPln / Math.Abs(CostPln) * 100m;
    public decimal DayChangePln => Accounts.Sum(a => a.DayChangePln);
    public decimal? DayChangePercent => TotalPln - DayChangePln == 0 ? null : DayChangePln / (TotalPln - DayChangePln) * 100m;
    public decimal TotalGainPln => TotalPln - NetDepositsPln;

    /// <summary>Część wyniku niezrealizowanego z kursów walut - suma <see cref="HoldingView.CurrencyResultPln"/>; null - same walory w PLN.</summary>
    public decimal? CurrencyResultPln
    {
        get
        {
            var results = Holdings.Select(h => h.CurrencyResultPln).OfType<decimal>().ToList();
            return results.Count == 0 ? null : results.Sum();
        }
    }

    /// <summary>Pozycje zsumowane po instrumencie (wszystkie konta).</summary>
    public IReadOnlyList<HoldingView> AggregatedHoldings => Holdings
        .GroupBy(h => h.Instrument.Id)
        .Select(g =>
        {
            var first = g.First();
            var qty = g.Sum(h => h.Quantity);
            return first with
            {
                BrokerAccountName = string.Join(", ", g.Select(h => h.BrokerAccountName).Distinct()),
                AccountLabel = string.Join(", ", g.Select(h => h.AccountLabel).Distinct()),
                Wrapper = g.Select(h => h.Wrapper).Distinct().Count() == 1 ? first.Wrapper : AccountWrapper.Standard,
                Broker = g.Select(h => h.Broker).Distinct().Count() == 1 ? first.Broker : BrokerKind.Other,
                Accounts = g.SelectMany(h => h.Accounts).DistinctBy(a => a.Id).ToList(),
                Quantity = qty,
                AveragePrice = qty == 0 ? 0 : g.Sum(h => h.AveragePrice * h.Quantity) / qty,
                CostPln = g.Sum(h => h.CostPln),
                ValueInCurrency = g.Sum(h => h.ValueInCurrency),
                ValuePln = g.Sum(h => h.ValuePln),
                DayChangePln = g.Sum(h => h.DayChangePln),
                WeightPercent = g.Sum(h => h.WeightPercent),
                FirstPurchase = g.Min(h => h.FirstPurchase),
                Lots = g.SelectMany(h => h.Lots).ToList(),
            };
        })
        .OrderByDescending(h => h.ValuePln)
        .ToList();
}
