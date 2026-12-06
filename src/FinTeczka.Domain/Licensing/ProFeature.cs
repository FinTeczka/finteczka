namespace FinTeczka.Domain.Licensing;

/// <summary>
/// Funkcje dostępne w planie FinTeczka Plus (Opis.txt B8). Do 31.12.2026 wszystkie funkcje są otwarte dla każdego użytkownika;
/// od 1.01.2027 wymagają aktywnego klucza Pro na koncie właściciela danych.
/// Import, limity, szyfrowanie, kopia zapasowa, 2FA/passkeys, eksport CSV, czerwona teczka, powiadomienia e-mail/Pushover, OKI, składy ETF i AI są zawsze darmowe.
/// </summary>
public enum ProFeature
{
    /// <summary>Szczegółowe rozbicie PIT-38 (pole po polu), PIT/ZG po krajach oraz eksport PDF bez znaku wodnego i XLSX.</summary>
    TaxPitDetails,

    /// <summary>Zestawienie dla księgowego (XLSX ze ścieżką FIFO i kursami NBP).</summary>
    TaxAccountantExport,

    /// <summary>Symulator podatkowy („co sprzedać przed 31.12” - lista pozycji) i plan odliczania strat.</summary>
    TaxSimulator,

    /// <summary>Samoczynne codzienne pobieranie raportów Interactive Brokers w tle (ręczne przyciskiem jest darmowe).</summary>
    IbkrAutoSync,

    /// <summary>Roczny raport portfela w formacie PDF.</summary>
    AnnualReportPdf,

    /// <summary>Skutek podatkowy sprzedaży w rebalansowaniu portfela.</summary>
    RebalanceTaxImpact,

    /// <summary>Źródło „Sprzedaże (wynik zrealizowany)” w tabeli przestawnej: przychód, koszt i wynik sprzedaży w przekrojach (pozostałe źródła są darmowe).</summary>
    PivotRealized,

    /// <summary>Kalkulator wykupu i nowej serii obligacji skarbowych: porównanie wcześniejszego wykupu i zakupu bieżącej serii (także analiza wszystkich partii naraz).</summary>
    BondSwitchCalculator,
}
