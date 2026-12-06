namespace FinTeczka.Application.Ai;

/// <summary>
/// Gotowy scenariusz analizy waloru przez AI: nazwa i opis do przycisku, ikona i polecenie dla modelu. <see cref="NeedsPosition"/> - wymaga
/// dołączenia pozycji użytkownika; <see cref="NeedsQuestion"/> - własne pytanie.
/// </summary>
public sealed record AiScenario(string Id, string Name, string Description, string Icon, string Instruction, bool NeedsPosition = false, bool NeedsQuestion = false);

public static class AiScenarios
{
    public const string Custom = "custom";
    public const string Position = "position";

    public static IReadOnlyList<AiScenario> All { get; } =
    [
        new("technical", "Analiza techniczna", "Trend, średnie, RSI, MACD, zmienność, wsparcia i opory", "activity",
            "Przeprowadź analizę techniczną: trend w horyzoncie krótkim (tygodnie), średnim (miesiące) i długim (lata), położenie kursu względem "
            + "średnich SMA 20/50/200, momentum (RSI, MACD), zmienność (ATR, wstęgi Bollingera), wolumen oraz formacje widoczne w notowaniach dziennych "
            + "i tygodniowych. Wyznacz z notowań najważniejsze poziomy wsparcia i oporu, a scenariusze opisz z warunkami ich potwierdzenia albo unieważnienia."),
        new("fundamental", "Wycena i fundamenty", "Mnożniki na tle historii, prognozy, cena docelowa, wyniki", "sparkles",
            "Oceń wycenę i fundamenty: obecne mnożniki P/E i P/S na tle historii (mediana, poziomy z dobrych i złych czasów, percentyl), prognozy zysku "
            + "i przychodów, ceny docelowe z danych i średni cel analityków (jeśli są), trend wyników kwartalnych. Napisz, co rynek wydaje się wyceniać "
            + "i co musiałoby się wydarzyć, żeby obecny kurs był uzasadniony. Gdy danych fundamentalnych brak (np. ETF, fundusz, spółka bez pobranych "
            + "danych finansowych), napisz wprost „brak w danych”, nie dopowiadaj liczb z pamięci, a ewentualny ogólny opis biznesu wyraźnie oddziel "
            + "jako wiedzę ogólną poza danymi z programu."),
        new("risks", "Scenariusze i ryzyka", "Byczy, bazowy i niedźwiedzi na 6-12 miesięcy, sygnały ostrzegawcze", "alert",
            "Przygotuj scenariusze byczy, bazowy i niedźwiedzi na najbliższe 6-12 miesięcy: dla każdego czynniki, które musiałyby zadziałać, orientacyjny "
            + "zakres kursu wyprowadzony z danych (zmienność, poziomy, wycena) i subiektywne prawdopodobieństwo. Wypisz najważniejsze ryzyka (spółki, "
            + "sektora, makroekonomiczne i walutowe dla inwestora liczącego w złotych) oraz sygnały wczesnego ostrzegania."),
        new("summary", "Ocena całościowa", "Technika, wycena i ryzyko w pigułce, dla kogo ten walor", "check",
            "Przygotuj zwięzłą ocenę całościową łączącą obraz techniczny, wycenę i ryzyko: mocne i słabe strony waloru, dla jakiego horyzontu i profilu "
            + "inwestora może pasować, a dla jakiego nie, oraz trzy najważniejsze rzeczy do sprawdzenia przed decyzją."),
        new(Position, "Moja pozycja", "Wynik, udział w portfelu, rodzaj konta, możliwe podejścia", "briefcase",
            "Oceń pozycję użytkownika w tym walorze (pole pozycja_uzytkownika): wynik względem średniej ceny zakupu, udział w portfelu i ryzyko koncentracji, "
            + "znaczenie rodzaju konta dla podatku (IKE, IKZE, PPK albo zwykły rachunek z 19% podatkiem od zysku przy sprzedaży) i wahania wartości w złotych. "
            + "Przedstaw możliwe podejścia (trzymanie, dokupowanie, częściowa realizacja zysku, ograniczenie ryzyka) z argumentami za i przeciw - "
            + "bez rekomendacji, decyzja należy do użytkownika.",
            NeedsPosition: true),
        new("explain", "Wyjaśnij prosto", "Czym jest walor i co pokazują notowania - bez żargonu", "info",
            "Wyjaśnij prostym językiem, bez żargonu, czym jest ten walor (czym zajmuje się spółka albo co zawiera fundusz), skąd biorą się jego zyski "
            + "i ryzyka oraz co pokazują ostatnie notowania. Każdy użyty wskaźnik objaśnij jednym zdaniem. Odbiorca to początkujący inwestor."),
        new(Custom, "Własne pytanie", "Zapytaj o cokolwiek na temat tego waloru", "edit",
            "Odpowiedz na pytanie użytkownika, korzystając z danych. Jeśli pytanie wykracza poza dane, odpowiedz na tyle, na ile to możliwe, "
            + "i wskaż ograniczenia.",
            NeedsQuestion: true),
    ];

    public static AiScenario? Find(string? id) => All.FirstOrDefault(s => s.Id == id);

    /// <summary>Nazwa scenariusza do historii (scenariusz usunięty w nowej wersji - jego identyfikator).</summary>
    public static string NameOf(string id) => Find(id)?.Name ?? id;
}
