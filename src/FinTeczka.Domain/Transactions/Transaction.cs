using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Transactions;

/// <summary>
/// Pojedyncza operacja na koncie maklerskim. Salda gotówki i stany papierów są zawsze wyliczane
/// z historii transakcji - dzięki temu jedna operacja to jeden zapis (łatwa wymiana magazynu danych).
/// </summary>
/// <remarks>
/// Konwencja kwot: <see cref="GrossAmount"/>, <see cref="Fee"/> i <see cref="Tax"/> są zawsze dodatnie
/// i wyrażone w walucie rachunku pieniężnego (<see cref="Currency"/>; bez rachunku, np. przy przyjęciu papierów - w walucie
/// operacji, która może być inna niż waluta instrumentu). Kierunek wynika z typu operacji.
/// <see cref="Price"/> jest w walucie instrumentu (<see cref="PriceCurrency"/>), a <see cref="FxRate"/>
/// przelicza walutę instrumentu na walutę rachunku pieniężnego.
/// </remarks>
public class Transaction : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid BrokerAccountId { get; set; }
    public TransactionType Type { get; set; }

    /// <summary>Data i godzina zawarcia transakcji.</summary>
    public DateTime Date { get; set; }

    /// <summary>Data rozrachunku, jeśli znana (np. z importu). Brak = wyznaczana z kalendarza rynku.</summary>
    public DateOnly? SettlementDate { get; set; }

    public Guid? CashAccountId { get; set; }
    public Guid? SecuritiesAccountId { get; set; }
    public Guid? InstrumentId { get; set; }

    public decimal Quantity { get; set; }
    public decimal Price { get; set; }
    public string? PriceCurrency { get; set; }
    public decimal FxRate { get; set; } = 1m;

    public decimal GrossAmount { get; set; }
    public decimal Fee { get; set; }
    public decimal Tax { get; set; }
    public string Currency { get; set; } = Currencies.Pln;

    public Guid? CounterBrokerAccountId { get; set; }
    public Guid? CounterCashAccountId { get; set; }
    public Guid? CounterSecuritiesAccountId { get; set; }
    /// <summary>Kwota zaksięgowana na rachunku docelowym (przelew, wymiana walut).</summary>
    public decimal? CounterAmount { get; set; }
    public string? CounterCurrency { get; set; }

    /// <summary>Nowa liczba akcji / stara liczba akcji (split 10:1 => 10, scalenie 1:5 => 0.2).</summary>
    public decimal? SplitRatio { get; set; }

    /// <summary>
    /// Wypłata za akcje (<see cref="TransactionType.CashInLieu"/>): część kosztu nabycia posiadanych akcji spółki (ułamek 0-1) przypisana
    /// wypłacie jako koszt uzyskania przychodu. Koszt pozostałych akcji mnoży się wtedy przez <see cref="SplitRatio"/>, a bez niego - przez
    /// (1 - ta część), czyli koszt przechodzi na wypłatę w całości. Null - wypłata bez kosztu, akcje bez zmian.
    /// </summary>
    public decimal? CostShare { get; set; }

    /// <summary>Spółka macierzysta przy wydzieleniu (<see cref="TransactionType.SpinOff"/>), spółka przejmowana przy zamianie akcji (<see cref="TransactionType.Conversion"/>).</summary>
    public Guid? RelatedInstrumentId { get; set; }

    public string? Note { get; set; }
    /// <summary>Identyfikator operacji u brokera - zapobiega podwójnemu importowi.</summary>
    public string? ExternalId { get; set; }
    /// <summary>
    /// Oznaczenie partii u brokera (XTB: numer pozycji, „xtb:123”). Przy nabyciu nazywa partię, a przy sprzedaży wskazuje, którą partię zbyto:
    /// XTB pozwala sprzedać dowolną pozycję zamiast najstarszej. Sprzedaż bez wskazania rozlicza się metodą FIFO.
    /// </summary>
    public string? LotKey { get; set; }

    /// <summary>
    /// Partia poza portfelem (Opis.txt pkt 37): obligacje kupione np. dla dziecka - do wglądu w portfelu z etykietą <see cref="HolderLabel"/>,
    /// ale bez udziału w wartości, wynikach, wskaźnikach i podatku, bo to nie pieniądze właściciela (<see cref="Portfolio.OutsidePortfolioLots"/>).
    /// Tylko przy nabyciu obligacji na rachunku bez ulgi podatkowej. Jawna kolumna - zaszyfrowany pakiet przyjmuje tylko tekst i kwoty.
    /// </summary>
    public bool OutsidePortfolio { get; set; }

    /// <summary>Dla kogo jest partia poza portfelem (np. „Dziecko X”) - kluczem portfela, jak notatka.</summary>
    public string? HolderLabel { get; set; }

    /// <summary>
    /// Opcje: otwarcie albo zamknięcie pozycji (także wygaśnięcie, wykonanie, przydzielenie) - z kodów raportu brokera albo wybrane w oknie
    /// operacji. Jawna kolumna, jak <see cref="OutsidePortfolio"/>.
    /// </summary>
    public PositionEffect PositionEffect { get; set; }

    public string Source { get; set; } = "Manual";
    public Guid? ImportBatchId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Ilość, cena, kurs, kwoty, prowizja, podatek, notatka, odcisk, numer pozycji i etykieta partii poza portfelem - kluczem portfela właściciela
    /// (<see cref="ISealedEntity"/>).
    /// Bez zapisu w JSON kopii operacji do wycofania importu - kopia sama trafia do zaszyfrowanego pakietu paczki.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Sealed { get; set; }

    public DateOnly TradeDate => DateOnly.FromDateTime(Date);

    /// <summary>Kopia operacji do obliczeń (np. część wykupu przypadająca na partie w portfelu) - nie do zapisu w bazie.</summary>
    public Transaction CopyForCalculation() => (Transaction)MemberwiseClone();

    /// <summary>Wpływ na saldo rachunku <see cref="CashAccountId"/> (ze znakiem).</summary>
    public decimal CashEffect => Type switch
    {
        TransactionType.Deposit => GrossAmount - Fee,
        TransactionType.Withdrawal => -(GrossAmount + Fee),
        TransactionType.Buy => -(GrossAmount + Fee + Tax),
        TransactionType.Sell => GrossAmount - Fee - Tax,
        TransactionType.Redemption => GrossAmount - Fee - Tax,
        TransactionType.Dividend => GrossAmount - Tax - Fee,
        TransactionType.Interest => GrossAmount - Tax - Fee,
        TransactionType.Fee => -GrossAmount,
        TransactionType.Tax => -GrossAmount,
        TransactionType.TaxRefund => GrossAmount,
        TransactionType.FeeRefund => GrossAmount,
        // Wynik pozycji CFD; Fee = swap, prowizja i inne koszty tej pozycji.
        TransactionType.DerivativeGain => GrossAmount - Fee - Tax,
        TransactionType.DerivativeLoss => -(GrossAmount + Fee + Tax),
        TransactionType.CashInLieu => GrossAmount - Fee - Tax,
        TransactionType.CashTransfer or TransactionType.CurrencyExchange => -(GrossAmount + Fee),
        _ => 0m,
    };

    /// <summary>Wpływ na saldo rachunku <see cref="CounterCashAccountId"/>.</summary>
    public decimal CounterCashEffect => Type is TransactionType.CashTransfer or TransactionType.CurrencyExchange
        ? CounterAmount ?? GrossAmount
        : 0m;

    /// <summary>Zmiana liczby papierów na rachunku <see cref="SecuritiesAccountId"/>.</summary>
    public decimal QuantityEffect => Type switch
    {
        TransactionType.Buy or TransactionType.DeliveryIn or TransactionType.SpinOff or TransactionType.Conversion => Quantity,
        TransactionType.Sell or TransactionType.DeliveryOut or TransactionType.Redemption => -Quantity,
        TransactionType.SecurityTransfer => -Quantity,
        _ => 0m,
    };

    /// <summary>Koszt nabycia partii w walucie <see cref="Currency"/> (z prowizją).</summary>
    public decimal AcquisitionCost => Type switch
    {
        TransactionType.Buy => GrossAmount + Fee + Tax,
        TransactionType.DeliveryIn => (GrossAmount > 0 ? GrossAmount : Quantity * Price * FxRate) + Fee,
        _ => 0m,
    };

    /// <summary>Przychód netto ze zbycia w walucie <see cref="Currency"/>.</summary>
    public decimal DisposalProceeds => Type is TransactionType.Sell or TransactionType.Redemption
        ? GrossAmount - Fee - Tax
        : 0m;

    public void Validate()
    {
        if (Quantity < 0 || GrossAmount < 0 || Fee < 0 || Tax < 0 || Price < 0)
        {
            throw new DomainException("Kwoty, ceny i ilości muszą być nieujemne - kierunek operacji wynika z jej typu.");
        }

        if (Type.RequiresInstrument() && InstrumentId is null)
        {
            throw new DomainException($"Operacja „{Type.DisplayName()}” wymaga wskazania instrumentu.");
        }

        if (Type.RequiresCashAccount() && CashAccountId is null)
        {
            throw new DomainException($"Operacja „{Type.DisplayName()}” wymaga wskazania rachunku pieniężnego.");
        }

        if (Type.RequiresSecuritiesAccount() && SecuritiesAccountId is null)
        {
            throw new DomainException($"Operacja „{Type.DisplayName()}” wymaga wskazania rachunku papierów wartościowych.");
        }

        switch (Type)
        {
            case TransactionType.Buy or TransactionType.Sell or TransactionType.DeliveryIn or TransactionType.DeliveryOut
                or TransactionType.Redemption or TransactionType.SecurityTransfer or TransactionType.SpinOff or TransactionType.Conversion when Quantity <= 0:
                throw new DomainException("Ilość musi być większa od zera.");
            case TransactionType.Deposit or TransactionType.Withdrawal or TransactionType.Dividend or TransactionType.Interest
                or TransactionType.Fee or TransactionType.Tax or TransactionType.TaxRefund or TransactionType.FeeRefund
                or TransactionType.DerivativeGain or TransactionType.DerivativeLoss or TransactionType.CashInLieu when GrossAmount <= 0:
                throw new DomainException("Kwota musi być większa od zera.");
            case TransactionType.CashTransfer or TransactionType.CurrencyExchange when CounterCashAccountId is null:
                throw new DomainException("Wskaż rachunek docelowy przelewu.");
            // Import może zapisać przeniesienie w obrębie jednego rachunku (np. zmiana numeru konta u brokera, a w FinTeczka
            // jedno konto) - bez skutku dla sald i partii, ale ślad w historii i rozpoznawanie duplikatów.
            case TransactionType.CashTransfer or TransactionType.CurrencyExchange when CounterCashAccountId == CashAccountId
                && (Type == TransactionType.CurrencyExchange || ImportBatchId is null):
                throw new DomainException("Rachunek źródłowy i docelowy muszą być różne.");
            case TransactionType.SecurityTransfer when CounterSecuritiesAccountId is null
                || CounterSecuritiesAccountId == SecuritiesAccountId && ImportBatchId is null:
                throw new DomainException("Wskaż inny rachunek papierów jako docelowy.");
            case TransactionType.SpinOff when RelatedInstrumentId is null || RelatedInstrumentId == InstrumentId:
                throw new DomainException("Wskaż spółkę macierzystą (inną niż wydzielona).");
            case TransactionType.Conversion when RelatedInstrumentId is null || RelatedInstrumentId == InstrumentId:
                throw new DomainException("Wskaż spółkę przejmowaną (inną niż przejmująca).");
            case TransactionType.CashInLieu when CostShare is < 0 or > 1 || SplitRatio is <= 0 or > 1:
                throw new DomainException("Część kosztu nabycia przypisana wypłacie i koszt pozostałych akcji - od 0% do 100%.");
            case TransactionType.Conversion when SplitRatio is null or <= 0:
                throw new DomainException("Podaj proporcję zamiany (liczba nowych akcji za jedną starą).");
            case TransactionType.Split when SplitRatio is null or <= 0:
                throw new DomainException("Podaj dodatni współczynnik splitu (nowa liczba / stara liczba).");
            case TransactionType.Buy or TransactionType.Sell when FxRate <= 0:
                throw new DomainException("Kurs przeliczenia waluty musi być dodatni.");
            // Wynik instrumentu pochodnego (CFD) bywa zamknięciem pozycji - do niego należą w podatkach koszty i swapy tej pozycji.
            case TransactionType.DerivativeGain or TransactionType.DerivativeLoss when PositionEffect is not (PositionEffect.None or PositionEffect.Close):
                throw new DomainException("Wynik instrumentu pochodnego może być oznaczony tylko jako zamknięcie pozycji.");
            case not (TransactionType.Buy or TransactionType.Sell or TransactionType.DeliveryIn or TransactionType.DeliveryOut
                    or TransactionType.DerivativeGain or TransactionType.DerivativeLoss)
                when PositionEffect != PositionEffect.None:
                throw new DomainException("Otwarcie albo zamknięcie pozycji dotyczy tylko kupna, sprzedaży, przyjęcia i wydania papierów.");
            case TransactionType.DeliveryIn or TransactionType.DeliveryOut when PositionEffect > PositionEffect.Close:
                throw new DomainException("Wygaśnięcie, wykonanie i przydzielenie opcji zapisuje się jako kupno albo sprzedaż po cenie zamknięcia.");
        }
    }
}
