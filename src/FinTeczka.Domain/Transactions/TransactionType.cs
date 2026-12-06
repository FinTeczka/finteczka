namespace FinTeczka.Domain.Transactions;

public enum TransactionType
{
    /// <summary>Wpłata środków na rachunek pieniężny.</summary>
    Deposit = 0,
    /// <summary>Wypłata środków z rachunku pieniężnego.</summary>
    Withdrawal = 1,
    Buy = 2,
    Sell = 3,
    Dividend = 4,
    /// <summary>Odsetki (od gotówki, kupon obligacji).</summary>
    Interest = 5,
    /// <summary>Opłata (np. za prowadzenie rachunku, custody).</summary>
    Fee = 6,
    /// <summary>Zapłacony podatek (np. dopłata, pobrany przez brokera).</summary>
    Tax = 7,
    TaxRefund = 8,
    /// <summary>Przelew między własnymi rachunkami pieniężnymi w tej samej walucie.</summary>
    CashTransfer = 9,
    /// <summary>Wymiana walut między rachunkami pieniężnymi.</summary>
    CurrencyExchange = 10,
    /// <summary>Przeniesienie papierów między własnymi rachunkami (zachowuje koszt i daty nabycia).</summary>
    SecurityTransfer = 11,
    /// <summary>Przyjęcie papierów z zewnątrz (np. stan początkowy) z podanym kosztem nabycia.</summary>
    DeliveryIn = 12,
    /// <summary>Wydanie papierów na zewnątrz bez zapłaty (np. darowizna).</summary>
    DeliveryOut = 13,
    /// <summary>Split / scalenie akcji.</summary>
    Split = 14,
    /// <summary>Wykup obligacji (w terminie lub przedterminowy).</summary>
    Redemption = 15,
    /// <summary>Zwrot pobranej wcześniej opłaty.</summary>
    FeeRefund = 16,
    /// <summary>Zysk z instrumentów pochodnych (CFD, swap dodatni) - przychód w PIT-38.</summary>
    DerivativeGain = 17,
    /// <summary>Strata z instrumentów pochodnych (CFD, swap ujemny) - koszt w PIT-38.</summary>
    DerivativeLoss = 18,
    /// <summary>
    /// Wydzielenie (spin-off): akcje nowej spółki (<see cref="Transaction.InstrumentId"/>) przyznane posiadaczom spółki
    /// macierzystej (<see cref="Transaction.RelatedInstrumentId"/>). Część kosztu partii spółki macierzystej
    /// (<see cref="Transaction.GrossAmount"/> w walucie operacji) przechodzi na nowe akcje z zachowaniem dat nabycia.
    /// </summary>
    SpinOff = 19,
    /// <summary>
    /// Zamiana akcji przy połączeniu spółek (np. Lotos → Orlen): wszystkie partie spółki przejmowanej
    /// (<see cref="Transaction.RelatedInstrumentId"/>) stają się akcjami spółki przejmującej (<see cref="Transaction.InstrumentId"/>)
    /// w proporcji <see cref="Transaction.SplitRatio"/> (nowe akcje za jedną starą), z zachowaniem kosztu i dat nabycia.
    /// </summary>
    Conversion = 20,
    /// <summary>
    /// Wypłata gotówki za akcje, których broker nie wydał: akcje spółki wydzielonej rozliczone pieniędzmi (np. XTB: 3M → Solventum) albo
    /// ułamek akcji po wydzieleniu, splicie lub połączeniu. Przychód z odpłatnego zbycia papierów (PIT-38 część C, tak jak wykazuje go
    /// PIT-8C), a nie dywidenda; instrument (<see cref="Transaction.InstrumentId"/>) to spółka, z której akcji wynika wypłata.
    /// <see cref="Transaction.Fee"/> - koszt potrącony z wypłaty. Z <see cref="Transaction.CostShare"/> wypłata przejmuje część kosztu nabycia
    /// posiadanych akcji tej spółki (partii wskazanej przez <see cref="Transaction.LotKey"/> albo wszystkich na koncie), a ich koszt maleje
    /// (<see cref="Transaction.SplitRatio"/> - mnożnik kosztu pozostałych akcji). Kurs do przeliczenia - jak dla sprzedaży, z dnia przed rozrachunkiem.
    /// </summary>
    CashInLieu = 21,
}

public static class TransactionTypeExtensions
{
    public static string DisplayName(this TransactionType type) => type switch
    {
        TransactionType.Deposit => "Wpłata",
        TransactionType.Withdrawal => "Wypłata",
        TransactionType.Buy => "Kupno",
        TransactionType.Sell => "Sprzedaż",
        TransactionType.Dividend => "Dywidenda",
        TransactionType.Interest => "Odsetki",
        TransactionType.Fee => "Opłata",
        TransactionType.Tax => "Podatek",
        TransactionType.TaxRefund => "Zwrot podatku",
        TransactionType.CashTransfer => "Przelew własny",
        TransactionType.CurrencyExchange => "Wymiana walut",
        TransactionType.SecurityTransfer => "Przeniesienie papierów",
        TransactionType.DeliveryIn => "Przyjęcie papierów",
        TransactionType.DeliveryOut => "Wydanie papierów",
        TransactionType.Split => "Split / scalenie",
        TransactionType.Redemption => "Wykup obligacji",
        TransactionType.FeeRefund => "Zwrot opłaty",
        TransactionType.DerivativeGain => "Zysk z CFD / pochodnych",
        TransactionType.DerivativeLoss => "Strata z CFD / pochodnych",
        TransactionType.SpinOff => "Wydzielenie (spin-off)",
        TransactionType.Conversion => "Zamiana akcji (połączenie)",
        TransactionType.CashInLieu => "Wypłata za akcje (wydzielenie, ułamki)",
        _ => type.ToString(),
    };

    public static bool RequiresInstrument(this TransactionType type) => type is TransactionType.Buy or TransactionType.Sell
        or TransactionType.Dividend or TransactionType.SecurityTransfer or TransactionType.DeliveryIn
        or TransactionType.DeliveryOut or TransactionType.Split or TransactionType.Redemption or TransactionType.SpinOff or TransactionType.Conversion
        or TransactionType.CashInLieu;

    public static bool RequiresCashAccount(this TransactionType type) => type is not (TransactionType.SecurityTransfer
        or TransactionType.DeliveryIn or TransactionType.DeliveryOut or TransactionType.Split or TransactionType.SpinOff or TransactionType.Conversion);

    public static bool RequiresSecuritiesAccount(this TransactionType type) => type is TransactionType.Buy or TransactionType.Sell
        or TransactionType.SecurityTransfer or TransactionType.DeliveryIn or TransactionType.DeliveryOut
        or TransactionType.Split or TransactionType.Redemption or TransactionType.SpinOff or TransactionType.Conversion;

    /// <summary>Operacje zwiększające liczbę papierów (nabycie partii).</summary>
    public static bool IsAcquisition(this TransactionType type) => type is TransactionType.Buy or TransactionType.DeliveryIn;

    /// <summary>Operacje zmniejszające liczbę papierów.</summary>
    public static bool IsDisposal(this TransactionType type) => type is TransactionType.Sell or TransactionType.DeliveryOut
        or TransactionType.Redemption;

    /// <summary>Przepływy zewnętrzne (wpłaty/wypłaty kapitału) - istotne dla TWR i XIRR.</summary>
    public static bool IsDerivativeResult(this TransactionType type) => type is TransactionType.DerivativeGain or TransactionType.DerivativeLoss;

    public static bool IsExternalFlow(this TransactionType type) => type is TransactionType.Deposit or TransactionType.Withdrawal
        or TransactionType.DeliveryIn or TransactionType.DeliveryOut;
}
