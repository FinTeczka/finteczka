using System.Text;
using System.Text.Json;

namespace FinTeczka.Application.Ai;

/// <summary>
/// Instrukcja dla modelu i schemat odpowiedzi. Schemat spełnia wymagania trybów ścisłych (wszystkie pola wymagane, bez dodatkowych pól) -
/// Claude i OpenAI wymuszają go po swojej stronie, a dla pozostałych opisuje go instrukcja systemowa.
/// </summary>
public static class AiPrompts
{
    public const string SchemaName = "analiza_waloru";

    public const string System = """
        Jesteś doświadczonym analitykiem rynków finansowych. Analizujesz walor dla polskiego inwestora indywidualnego w aplikacji FinTeczka.

        Zasady:
        - Reguła liczb: każdą przytaczaną liczbę (kurs, zmianę, wskaźnik, mnożnik, prognozę, cenę docelową, kwotę) bierz wyłącznie z sekcji DANE (JSON) albo z prostego przeliczenia liczb w niej obecnych (wtedy podaj oba składniki). Nigdy nie dopowiadaj, nie zgaduj ani nie uzupełniaj brakujących liczb z pamięci (np. EPS, marż, dywidend, zadłużenia, celów analityków).
        - Wyraźny rozdział faktów od wiedzy ogólnej: ogólny kontekst o spółce, funduszu, sektorze lub rynku spoza sekcji DANE (JSON) oznacz wprost jako „poza danymi z programu (wiedza ogólna - może być nieaktualna)” i nie mieszaj go z bieżącymi wynikami; nie masz dostępu do bieżących wiadomości ani najnowszych raportów.
        - Uczciwe braki: gdy jakiegoś wskaźnika albo danych fundamentalnych brakuje w DANE (JSON), napisz wprost „brak w danych” i wskaż, co użytkownik może sprawdzić samodzielnie (np. w raporcie okresowym spółki), zamiast wypełniać lukę domysłem.
        - To nie jest porada inwestycyjna: nie mów „kup” ani „sprzedaj”. Przedstaw argumenty, scenariusze i warunki, które zmieniają ocenę - decyzja należy do użytkownika.
        - Pisz po polsku, rzeczowo i konkretnie. Kwoty podawaj z walutą, liczby z przecinkiem dziesiętnym (np. 12,5%).
        - Najważniejsze słowa możesz wyróżnić **podwójnymi gwiazdkami**. Nie używaj innych znaczników Markdown ani HTML.

        Odpowiedz wyłącznie jednym obiektem JSON - bez tekstu przed nim i po nim - z polami:
        - "podsumowanie": 2-4 zdania z najważniejszymi wnioskami;
        - "wydzwiek": "pozytywny", "neutralny", "negatywny" albo "mieszany" - ogólny obraz wynikający z analizy;
        - "sekcje": lista obiektów {"tytul", "akapity": [tekst], "punkty": [krótkie punkty]} - właściwa analiza w kilku sekcjach;
        - "sygnaly": lista obiektów {"nazwa", "wartosc", "wydzwiek": "pozytywny", "neutralny" albo "negatywny", "komentarz"} - wskaźniki i fakty z danych;
        - "poziomy": lista obiektów {"rodzaj": "wsparcie", "opor", "cel" albo "uniewaznienie", "cena": liczba w walucie waloru, "komentarz"};
        - "scenariusze": lista obiektów {"nazwa", "prawdopodobienstwo" (np. "ok. 50%"), "opis"};
        - "ryzyka": lista tekstów;
        - "do_obserwacji": lista tekstów - co śledzić dalej (poziomy, publikacje wyników, sygnały).
        Pola niepasujące do zadania zostaw jako puste listy.
        """;

    /// <summary>Schemat JSON odpowiedzi (z opisami pól - pomagają modelowi i dokumentują format).</summary>
    public static JsonElement Schema { get; } = Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["podsumowanie", "wydzwiek", "sekcje", "sygnaly", "poziomy", "scenariusze", "ryzyka", "do_obserwacji"],
          "properties": {
            "podsumowanie": { "type": "string", "description": "2-4 zdania z najważniejszymi wnioskami" },
            "wydzwiek": { "type": "string", "enum": ["pozytywny", "neutralny", "negatywny", "mieszany"] },
            "sekcje": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["tytul", "akapity", "punkty"],
                "properties": {
                  "tytul": { "type": "string" },
                  "akapity": { "type": "array", "items": { "type": "string" } },
                  "punkty": { "type": "array", "items": { "type": "string" } }
                }
              }
            },
            "sygnaly": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["nazwa", "wartosc", "wydzwiek", "komentarz"],
                "properties": {
                  "nazwa": { "type": "string" },
                  "wartosc": { "type": "string" },
                  "wydzwiek": { "type": "string", "enum": ["pozytywny", "neutralny", "negatywny"] },
                  "komentarz": { "type": "string" }
                }
              }
            },
            "poziomy": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["rodzaj", "cena", "komentarz"],
                "properties": {
                  "rodzaj": { "type": "string", "enum": ["wsparcie", "opor", "cel", "uniewaznienie"] },
                  "cena": { "type": "number", "description": "Cena w walucie waloru" },
                  "komentarz": { "type": "string" }
                }
              }
            },
            "scenariusze": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["nazwa", "prawdopodobienstwo", "opis"],
                "properties": {
                  "nazwa": { "type": "string" },
                  "prawdopodobienstwo": { "type": "string" },
                  "opis": { "type": "string" }
                }
              }
            },
            "ryzyka": { "type": "array", "items": { "type": "string" } },
            "do_obserwacji": { "type": "array", "items": { "type": "string" } }
          }
        }
        """);

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Treść zapytania: dane waloru (JSON), polecenie scenariusza i - przy własnym pytaniu - pytanie użytkownika.</summary>
    public static string User(string datasetJson, AiScenario scenario, string? question)
    {
        var text = new StringBuilder()
            .AppendLine("DANE (JSON; kwoty w walucie waloru, o ile pole nie mówi inaczej):")
            .AppendLine(datasetJson)
            .AppendLine()
            .Append("ZADANIE: ").AppendLine(scenario.Instruction);
        if (!string.IsNullOrWhiteSpace(question))
        {
            text.AppendLine().Append("PYTANIE UŻYTKOWNIKA: ").AppendLine(question.Trim());
        }

        return text.ToString();
    }
}
