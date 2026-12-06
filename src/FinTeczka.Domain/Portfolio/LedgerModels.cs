using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Portfolio;

/// <summary>
/// Partia (lot) papierów nabyta jedną transakcją - podstawa FIFO. Partia krótka (<see cref="IsShort"/>, wystawiona opcja) ma ujemną liczbę
/// i zwykle ujemny koszt (koszty otwarcia minus otrzymana premia), więc wycena liczba × kurs daje zobowiązanie, a wynik niezrealizowany
/// (wartość minus koszt) - premię pomniejszoną o koszt odkupu.
/// </summary>
public sealed class Lot
{
    public Guid OpenTransactionId { get; init; }
    public Guid InstrumentId { get; init; }
    public Guid BrokerAccountId { get; set; }
    public Guid SecuritiesAccountId { get; set; }
    public DateTime OpenDate { get; init; }
    /// <summary>Data przyjęta do przeliczenia kosztu (rozrachunek w trybie podatkowym).</summary>
    public DateOnly CostDate { get; init; }
    /// <summary>
    /// Oznaczenie partii u brokera z operacji nabycia (<see cref="Transaction.LotKey"/>), a przy wydzieleniu - partii macierzystej
    /// (<see cref="LotKeys.Of"/>); sprzedaż może wskazać tę partię.
    /// </summary>
    public string? LotKey { get; init; }

    public decimal OriginalQuantity { get; set; }
    public decimal Quantity { get; set; }

    /// <summary>Cena jednostkowa bez prowizji, w walucie instrumentu.</summary>
    public decimal UnitPrice { get; set; }
    public string PriceCurrency { get; init; } = "PLN";

    /// <summary>Łączny koszt partii (z prowizją) w walucie rozliczenia <see cref="CostCurrency"/>.</summary>
    public decimal TotalCost { get; set; }
    public string CostCurrency { get; init; } = "PLN";

    /// <summary>
    /// Kurs waluty instrumentu w walucie kosztu z samej transakcji (np. PLN za USD przy zakupie akcji USA z rachunku złotowego) -
    /// do średniej ceny w walucie instrumentu z prowizją, tak jak pokazuje ją broker. Null, gdy nieznany.
    /// </summary>
    public decimal? PriceRate { get; init; }

    /// <summary>Łączny koszt partii w PLN (null, gdy brak kursu).</summary>
    public decimal? TotalCostPln { get; set; }
    public decimal? CostRate { get; init; }
    public DateOnly? CostRateDate { get; init; }

    /// <summary>Część kosztu PLN już przypisana do sprzedaży (narastająco - zaokrąglenia bez dryfu).</summary>
    internal decimal AllocatedCostPln { get; set; }
    internal decimal AllocatedCost { get; set; }

    /// <summary>
    /// Pozycja krótka - opcja wystawiona (sprzedana bez posiadania): <see cref="Quantity"/> i <see cref="OriginalQuantity"/> ujemne,
    /// <see cref="TotalCost"/> = <see cref="OpenCosts"/> - <see cref="Premium"/>, <see cref="UnitPrice"/> - premia za akcję.
    /// </summary>
    public bool IsShort { get; init; }

    /// <summary>Partia krótka: premia otrzymana za całą partię, w walucie <see cref="CostCurrency"/> (dodatnia).</summary>
    public decimal Premium { get; init; }
    /// <summary>Partia krótka: premia w PLN po kursie z otwarcia (wycena; podatek przelicza ją przy zamknięciu - przychód powstaje wtedy).</summary>
    public decimal? PremiumPln { get; init; }
    /// <summary>Partia krótka: prowizja i podatek z otwarcia w walucie <see cref="CostCurrency"/> - koszt rozliczany przy zamknięciu.</summary>
    public decimal OpenCosts { get; init; }
    /// <summary>Partia krótka: koszty otwarcia w PLN po kursie sprzed dnia ich poniesienia (art. 11a ust. 2 ustawy o PIT).</summary>
    public decimal? OpenCostsPln { get; init; }
    /// <summary>Partia krótka: część premii przypisana już zamknięciom (pozostała premia = <see cref="Premium"/> minus ta część).</summary>
    public decimal AllocatedPremium { get; internal set; }
    internal decimal AllocatedPremiumPln { get; set; }
    internal decimal AllocatedOpenCosts { get; set; }
    internal decimal AllocatedOpenCostsPln { get; set; }

    public decimal RemainingCost => OriginalQuantity == 0 ? 0 : TotalCost - AllocatedCost;
    public decimal? RemainingCostPln => TotalCostPln is null ? null : TotalCostPln.Value - AllocatedCostPln;

    internal Lot SplitOff(decimal quantity, Guid newSecuritiesAccountId, Guid newBrokerAccountId)
    {
        // Przeniesienie części partii: proporcjonalny podział pozostałego kosztu.
        var share = quantity / Quantity;
        var cost = Common.MoneyMath.Round2(RemainingCost * share);
        var costPln = RemainingCostPln is { } rp ? Common.MoneyMath.Round2(rp * share) : (decimal?)null;
        var moved = new Lot
        {
            OpenTransactionId = OpenTransactionId,
            InstrumentId = InstrumentId,
            BrokerAccountId = newBrokerAccountId,
            SecuritiesAccountId = newSecuritiesAccountId,
            OpenDate = OpenDate,
            CostDate = CostDate,
            LotKey = LotKey,
            OriginalQuantity = quantity,
            Quantity = quantity,
            UnitPrice = UnitPrice,
            PriceCurrency = PriceCurrency,
            TotalCost = cost,
            CostCurrency = CostCurrency,
            PriceRate = PriceRate,
            TotalCostPln = costPln,
            CostRate = CostRate,
            CostRateDate = CostRateDate,
        };
        Quantity -= quantity;
        AllocatedCost += cost;
        if (costPln is { } c)
        {
            AllocatedCostPln += c;
        }

        // Zachowujemy proporcje: pozostała część traktowana jak nowa partia o zmniejszonym "oryginale".
        var remainingCost = TotalCost - AllocatedCost;
        var remainingCostPln = TotalCostPln is null ? (decimal?)null : TotalCostPln.Value - AllocatedCostPln;
        OriginalQuantity = Quantity;
        TotalCost = remainingCost;
        TotalCostPln = remainingCostPln;
        AllocatedCost = 0;
        AllocatedCostPln = 0;
        return moved;
    }
}

/// <summary>Dopasowanie sprzedaży do partii zakupu (jeden wiersz rozliczenia FIFO).</summary>
public sealed record RealizedLot
{
    public Guid SaleTransactionId { get; init; }
    public Guid? BuyTransactionId { get; init; }
    public Guid InstrumentId { get; init; }
    public Guid BrokerAccountId { get; init; }
    public Guid SecuritiesAccountId { get; init; }
    public TransactionType SaleType { get; init; }
    public decimal Quantity { get; init; }

    public DateTime? BuyDate { get; init; }
    public DateOnly? BuyCostDate { get; init; }
    public decimal? BuyRate { get; init; }
    public DateOnly? BuyRateDate { get; init; }
    public decimal BuyUnitPrice { get; init; }
    public string BuyCurrency { get; init; } = "PLN";

    public DateTime SellDate { get; init; }
    public DateOnly SellTaxDate { get; init; }
    public string SellDateSource { get; init; } = string.Empty;
    public decimal? SellRate { get; init; }
    public DateOnly? SellRateDate { get; init; }
    public decimal SellUnitPrice { get; init; }
    public string SellCurrency { get; init; } = "PLN";

    /// <summary>Koszt nabycia (z prowizją zakupu) w walucie zakupu.</summary>
    public decimal Cost { get; init; }
    /// <summary>Przychód brutto w walucie sprzedaży.</summary>
    public decimal Revenue { get; init; }
    public decimal SaleCosts { get; init; }

    public decimal? CostPln { get; init; }
    public decimal? RevenuePln { get; init; }
    public decimal? SaleCostsPln { get; init; }

    /// <summary>Sprzedaż bez odpowiadającego zakupu w historii - koszt nieustalony.</summary>
    public bool CostMissing { get; init; }

    /// <summary>Partia wskazana przy sprzedaży (<see cref="Transaction.LotKey"/>: pozycja XTB albo zakup wybrany w formularzu), a nie najstarsza (FIFO).</summary>
    public bool LotSpecified { get; init; }

    /// <summary>
    /// Zamknięcie pozycji krótkiej (wystawionej opcji) odkupem, wygaśnięciem albo przydzieleniem - według interpretacji Dyrektora KIS z 7.11.2025
    /// (0113-KDIPT2-3.4011.645.2025.3.KKA): <see cref="Revenue"/> to premia otrzymana przy wystawieniu (przychód w dniu zamknięcia,
    /// <see cref="SellDate"/>), <see cref="Cost"/> - koszt odkupu z prowizją od wystawienia, <see cref="SaleCosts"/> - prowizja od odkupu.
    /// <see cref="BuyDate"/> to dzień wystawienia, <see cref="SellUnitPrice"/> - premia za akcję, <see cref="BuyUnitPrice"/> - cena odkupu.
    /// Odkup bez wystawienia w historii: <see cref="CostMissing"/> (premia nieznana).
    /// </summary>
    public bool IsShort { get; init; }

    public bool IsComplete => !CostMissing && CostPln is not null && RevenuePln is not null && SaleCostsPln is not null;

    public decimal TotalCostPln => (CostPln ?? 0m) + (SaleCostsPln ?? 0m);

    public decimal? ProfitPln => IsComplete ? RevenuePln!.Value - CostPln!.Value - SaleCostsPln!.Value : null;
}

/// <summary>
/// Zdjęcie części partii przez zbycie, wykup, wydanie albo przeniesienie papierów: która operacja zdjęła ile sztuk której partii - także bez
/// rozliczenia (darowizna, przeniesienie), np. do pominięcia partii poza portfelem (<see cref="OutsidePortfolioLots"/>).
/// </summary>
public sealed record LotConsumption(Guid TransactionId, Guid OpenTransactionId, decimal Quantity);

/// <summary>Przychód pasywny: dywidenda lub odsetki.</summary>
public sealed record IncomeEntry(
    Guid TransactionId,
    TransactionType Type,
    Guid BrokerAccountId,
    Guid? InstrumentId,
    DateTime Date,
    string Currency,
    decimal Gross,
    decimal Tax,
    decimal Fee,
    decimal? Rate,
    DateOnly? RateDate,
    decimal? GrossPln,
    decimal? TaxPln,
    decimal? FeePln)
{
    public decimal Net => Gross - Tax - Fee;
    public decimal? NetPln => GrossPln is null ? null : GrossPln - (TaxPln ?? 0) - (FeePln ?? 0);

    /// <summary>Wypłata za akcje: część kosztu nabycia akcji spółki przypisana wypłacie (<see cref="Transaction.CostShare"/>), w złotych.</summary>
    public decimal CostPln { get; init; }
    /// <summary>Wypłata za akcje: czy znany jest koszt w złotych każdej partii, z której wzięto część kosztu (bez niego <see cref="CostPln"/> jest zaniżony).</summary>
    public bool CostComplete { get; init; } = true;
    /// <summary>
    /// Wypłata za akcje: część kosztu nabycia, której nie przejęła wypłata i która nie została przy akcjach - gdy część kosztu wypłaty
    /// i współczynnik kosztu pozostałych akcji dają razem mniej niż 100% (tak liczy XTB wydzielenie rozliczone gotówką), w złotych.
    /// </summary>
    public decimal CostDroppedPln { get; init; }
    /// <summary>Wypłata za akcje: dzień rozrachunku, do którego roku podatkowego należy przychód (jak przy sprzedaży); null - dzień operacji.</summary>
    public DateOnly? TaxDate { get; init; }
    /// <summary>Rok podatkowy przychodu.</summary>
    public int TaxYear => TaxDate?.Year ?? Date.Year;
}

/// <summary>Koszt lub podatek niezwiązany z transakcją (opłaty rachunku, dopłaty podatku, zwroty).</summary>
public sealed record ExpenseEntry(
    Guid TransactionId,
    TransactionType Type,
    Guid BrokerAccountId,
    DateTime Date,
    string Currency,
    decimal Amount,
    decimal? AmountPln);

/// <param name="Shortage">Liczba sztuk zbytych lub przeniesionych ponad stan (0 dla ostrzeżeń innego rodzaju).</param>
/// <param name="Advisory">Operacja rozliczona, tylko inaczej, niż wskazano (np. od najstarszej partii zamiast wskazanej) - nie blokuje zapisu innych operacji.</param>
public sealed record LedgerWarning(Guid? TransactionId, string Message, decimal Shortage = 0, bool Advisory = false);
