namespace FinTeczka.Application.Import;

/// <summary>
/// Instrukcja dla zewnętrznego AI (do pobrania na stronie Import): jak z przykładowego pliku brokera przygotować schemat importu
/// (<see cref="ImportSchema"/>). Przykłady z instrukcji (CSV, XML i JSON - pliki i schematy, w tej kolejności) sprawdzają testy - instrukcja
/// nie rozjedzie się z importerem.
/// </summary>
public static class ImportSchemaInstruction
{
    public const string FileName = "finteczka-instrukcja-schematu-importu.md";

    public const string Markdown = """
        # FinTeczka - instrukcja przygotowania schematu importu

        Jesteś asystentem, który przygotowuje **schemat importu** do aplikacji FinTeczka (domowe finanse i inwestycje). Użytkownik dołącza
        do tej instrukcji plik z historią operacji swojego rachunku maklerskiego (CSV, arkusz Excela, XML albo JSON), którego FinTeczka
        nie obsługuje. Twoim zadaniem jest opisać w schemacie JSON, jak zamienić wiersze (albo elementy) tego pliku na operacje FinTeczki.
        Schemat nie zawiera kodu ani danych z pliku - tylko nazwy kolumn lub ścieżki pól, wzorce tekstu i formaty.

        ## Jak pracować

        1. CSV i arkusz: znajdź wiersz nagłówka z nazwami kolumn i przejrzyj wiersze z danymi.
           XML i JSON: znajdź powtarzające się elementy (obiekty), z których każdy opisuje jedną operację, i zapisz w „file.rows”, gdzie są.
        2. Dopasuj kolumny pliku do pól FinTeczki (sekcja „columns”). Nazwy kolumn przepisz **dokładnie** tak, jak są w nagłówku pliku;
           w XML i JSON podaj ścieżki pól (sekcja „Pliki XML i JSON”).
        3. Ustal, po czym poznać rodzaj operacji (zwykle kolumna typu albo opisu, w XML i JSON także nazwa elementu albo listy) i zapisz
           reguły w „types” - od najbardziej szczegółowych. Wiersze, których nie da się zaimportować (np. salda, blokady środków,
           podsumowania), oznacz rodzajem „Skip”.
        4. Ustal format dat, separator CSV i separator dziesiętny.
        5. Zwróć **wyłącznie** obiekt JSON schematu - bez komentarzy i bez tekstu przed nim i po nim.

        ## Rodzaje operacji FinTeczki („type” w regułach)

        | Rodzaj | Znaczenie | Wymagane kolumny |
        |---|---|---|
        | Buy | kupno papierów (akcje, ETF, obligacje) | date, symbol lub isin, quantity, price lub amount |
        | Sell | sprzedaż papierów | jak Buy |
        | BuyOrSell | kupno albo sprzedaż według znaku liczby sztuk (dodatnia - kupno, ujemna - sprzedaż) | jak Buy |
        | BuyOrSellByAmount | kupno albo sprzedaż według znaku kwoty (ujemna - kupno, dodatnia - sprzedaż) - gdy liczba sztuk jest zawsze dodatnia | jak Buy, amount ze znakiem |
        | Deposit | wpłata pieniędzy na rachunek | date, amount |
        | Withdrawal | wypłata pieniędzy z rachunku | date, amount |
        | DepositOrWithdrawal | wpłata albo wypłata według znaku kwoty (dodatnia - wpłata, ujemna - wypłata) | date, amount (ze znakiem) |
        | Dividend | dywidenda (kwota brutto; podatek pobrany u źródła w kolumnie tax) | date, symbol lub isin, amount |
        | Interest | odsetki od gotówki | date, amount |
        | Fee | opłata lub prowizja niezwiązana z transakcją (np. opłata za prowadzenie rachunku) | date, amount |
        | Tax | podatek pobrany osobno (np. podatek od zysków) | date, amount |
        | TaxRefund | zwrot podatku | date, amount |
        | Skip | wiersz do pominięcia | - |

        Zasady kwot:
        - FinTeczka zapisuje kwoty bez znaku - kierunek wynika z rodzaju operacji. Znak liczy się tylko przy „BuyOrSell” (znak liczby sztuk)
          oraz „BuyOrSellByAmount” i „DepositOrWithdrawal” (znak kwoty).
        - Przy kupnie i sprzedaży wartość transakcji to ilość × cena; prowizję podaj w kolumnie „fee”, jeśli plik ma ją osobno.
        - Jeśli kwota dywidendy lub odsetek w pliku jest już po potrąceniu podatku, a podatek jest w osobnej kolumnie, ustaw `"amountIsNet": true`.

        ## Format schematu

        ```text
        format            "finteczka-import-schema" (zawsze)
        version           1 (zawsze)
        name              nazwa schematu, np. "Mój Broker - historia operacji" (2-80 znaków)
        description       opcjonalny opis pliku
        broker            nazwa instytucji (dowolna)
        file.type         "csv", "spreadsheet" (arkusz .xlsx/.xls), "xml" albo "json"
        file.rows         XML i JSON: gdzie są elementy operacji - lista (najwyżej 20), opis w sekcji „Pliki XML i JSON”
        file.delimiter    separator CSV: ";", ",", "tab" albo "|"; pomiń - rozpozna się sam
        file.sheet        nazwa arkusza z operacjami; pomiń - pierwszy arkusz z nagłówkiem
        file.headerRow    numer niepustego wiersza z nagłówkami (1 - pierwszy); 0 - znajdź sam (zalecane, gdy nad nagłówkiem są inne wiersze)
        file.decimalSeparator  "," albo "."; pomiń - rozpozna się sam (w XML i JSON liczby są z kropką)
        file.dateFormats  formaty dat .NET, np. ["dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy"], albo "unix" / "unixms" - liczba sekund / milisekund
                          od 1970 r. (UTC); daty ISO (np. "2026-01-05T14:30:00Z") rozpoznają się same; daty ze strefą („Z”, „+01:00”)
                          i uniksowe FinTeczka zamienia na czas polski
        file.skipRowsMatching  wyrażenia regularne (.NET, bez rozróżniania wielkości liter) - pomijane wiersze; wiersz sprawdzany jako
                          komórki połączone " | ", np. ["^Suma", "Razem"]
        columns.date      kolumna z datą operacji (wymagana; może zawierać też godzinę)
        columns.time      kolumna z godziną, jeśli jest osobno
        columns.type      kolumna, po której rozpoznaje się rodzaj operacji
        columns.symbol    symbol (ticker) waloru
        columns.isin      kod ISIN
        columns.name      nazwa waloru
        columns.quantity  liczba sztuk
        columns.price     cena za sztukę
        columns.priceCurrency  waluta ceny, jeśli inna niż waluta kwoty
        columns.amount    kwota operacji (wartość transakcji, wpłaty, dywidendy…)
        columns.currency  waluta kwoty; pomiń - waluta konta
        columns.fee       prowizja
        columns.tax       podatek (np. pobrany od dywidendy)
        columns.id        unikalny numer operacji w pliku (zapobiega dublowaniu przy ponownym imporcie)
        columns.note      opis operacji
        types             lista reguł {"column": ..., "matches": ..., "is": ..., "type": ...}; pierwsza pasująca decyduje
                          - "column": kolumna sprawdzana przez regułę (pomiń - columns.type)
                          - "matches": wyrażenie regularne .NET, bez rozróżniania wielkości liter
                          - "is": wartość równa (bez rozróżniania wielkości liter)
                          - bez "matches" i "is" reguła pasuje do każdego wiersza (np. ostatnia: {"type": "Skip"})
        amountIsNet       true - kwota dywidendy/odsetek jest po podatku (brutto = kwota + podatek); domyślnie false
        account.name      nazwa konta w FinTeczce
        account.baseCurrency  waluta konta, np. "PLN"
        instruments.quoteSuffix  końcówka symbolu do notowań w notacji Yahoo, np. ".WA" dla GPW, ".DE" dla Xetry; pomiń dla USA
        instruments.exchange     giełda, np. "WSE", "NASDAQ"
        instruments.country      kod kraju emitenta, np. "PL"; pomiń - z kodu ISIN
        instruments.type         rodzaj walorów: "Stock", "Etf", "Bond", "Fund", "Crypto", "Commodity" albo "Other"
        ```

        ## Pliki XML i JSON

        Każdy element wskazany w „file.rows” to jedna operacja (jak wiersz CSV), a wartości w „columns” i „column” reguł to ścieżki jego pól.
        Pole, którego element nie ma, jest puste - dlatego operacje z różnych miejsc pliku (np. transakcje i operacje gotówkowe) mogą mieć
        jeden schemat: podaj kilka ścieżek w „file.rows”.

        - **XML**: „file.rows” to wyrażenia XPath 1.0 liczone od początku dokumentu, np. "//Trade" albo "/Statement/Trades/Trade".
          Pola to wyrażenia XPath względem elementu operacji: "@symbol" (atrybut), "Symbol" (element podrzędny), "Fees/@commission",
          "../../@currency" (atrybut elementu nadrzędnego), "name()" (nazwa elementu - gdy rodzaj operacji wynika z nazwy, np. `<Trade>`
          i `<Dividend>`). Można używać funkcji XPath, np. "concat(@date, ' ', @time)". Przestrzenie nazw są pomijane - pisz same nazwy,
          bez prefiksów. Wielkość liter ma znaczenie.
        - **JSON**: „file.rows” to ścieżki do list obiektów operacji: "transactions", "data.items" (zagnieżdżone), "$" (lista w korzeniu
          pliku), "..trades" (lista „trades” w dowolnym miejscu). Pola to ścieżki właściwości obiektu operacji: "symbol", "asset.isin"
          (zagnieżdżone), "fees[0].amount" (element listy), "../account/currency" (właściwość obiektu, w którym jest lista operacji),
          "#element" (nazwa listy - gdy rodzaj operacji wynika z niej, np. listy "buys" i "sells"). Wielkość liter nie ma znaczenia.

        ## Przykład 1 - CSV

        Plik użytkownika:

        ```csv
        Data;Rodzaj;Instrument;ISIN;Ilość;Kurs;Waluta;Wartość;Prowizja;Podatek;Nr;Opis
        2026-01-05 10:15;Wpłata;;;;;PLN;5000,00;;;W-1;Przelew przychodzący
        2026-01-06 09:31;Kupno;PKN;PLPKN0000018;10;62,50;PLN;-625,00;3,00;;T-1;Zakup PKN
        2026-03-10 16:00;Dywidenda;PKN;PLPKN0000018;;;PLN;32,40;;7,60;D-1;Dywidenda PKN po podatku
        2026-04-02 12:00;Sprzedaż;PKN;PLPKN0000018;5;70,00;PLN;350,00;3,00;;T-2;Sprzedaż PKN
        2026-04-30 23:59;Odsetki;;;;;PLN;1,23;;0,23;O-1;Odsetki od gotówki
        2026-05-02 08:00;Wypłata;;;;;PLN;-1000,00;;;W-2;Przelew wychodzący
        2026-05-31 23:59;Saldo;;;;;PLN;3760,00;;;;Saldo na koniec miesiąca
        ```

        Schemat:

        ```json
        {
          "format": "finteczka-import-schema",
          "version": 1,
          "name": "Przykładowy Dom Maklerski - historia operacji",
          "broker": "Przykładowy Dom Maklerski",
          "file": {
            "type": "csv",
            "delimiter": ";",
            "headerRow": 1,
            "decimalSeparator": ",",
            "dateFormats": ["yyyy-MM-dd HH:mm"]
          },
          "columns": {
            "date": "Data",
            "type": "Rodzaj",
            "symbol": "Instrument",
            "isin": "ISIN",
            "quantity": "Ilość",
            "price": "Kurs",
            "currency": "Waluta",
            "amount": "Wartość",
            "fee": "Prowizja",
            "tax": "Podatek",
            "id": "Nr",
            "note": "Opis"
          },
          "types": [
            { "is": "Kupno", "type": "Buy" },
            { "is": "Sprzedaż", "type": "Sell" },
            { "is": "Dywidenda", "type": "Dividend" },
            { "is": "Odsetki", "type": "Interest" },
            { "matches": "^(Wpłata|Wypłata)$", "type": "DepositOrWithdrawal" },
            { "type": "Skip" }
          ],
          "amountIsNet": true,
          "account": { "name": "Przykładowy Dom Maklerski", "baseCurrency": "PLN" },
          "instruments": { "quoteSuffix": ".WA", "exchange": "WSE", "country": "PL", "type": "Stock" }
        }
        ```

        ## Przykład 2 - XML

        Plik użytkownika (transakcje i operacje gotówkowe w osobnych sekcjach, waluta w elemencie głównym, daty transakcji w UTC):

        ```xml
        <?xml version="1.0" encoding="UTF-8"?>
        <Statement broker="Example Securities" currency="USD">
          <Trades>
            <Trade date="2026-01-05T15:31:02Z" symbol="AAPL" isin="US0378331005" name="Apple Inc." quantity="10" price="185.20" amount="-1852.00" commission="1.00" id="T-1001"/>
            <Trade date="2026-02-10T16:05:44Z" symbol="AAPL" isin="US0378331005" name="Apple Inc." quantity="-4" price="190.00" amount="760.00" commission="1.00" id="T-1002"/>
          </Trades>
          <Cash>
            <Entry date="2026-01-02" type="DEPOSIT" amount="5000.00" id="C-2001"><Note>Wire transfer</Note></Entry>
            <Entry date="2026-02-15" type="DIVIDEND" symbol="AAPL" isin="US0378331005" amount="2.04" tax="0.36" id="C-2002"><Note>AAPL cash dividend</Note></Entry>
            <Entry date="2026-02-28" type="INTEREST" amount="0.85" id="C-2003"/>
            <Entry date="2026-03-01" type="FEE" amount="-10.00" id="C-2004"><Note>Market data</Note></Entry>
            <Entry date="2026-03-02" type="FX" amount="0" id="C-2005"/>
          </Cash>
        </Statement>
        ```

        Schemat:

        ```json
        {
          "format": "finteczka-import-schema",
          "version": 1,
          "name": "Example Securities - wyciąg XML",
          "broker": "Example Securities",
          "file": {
            "type": "xml",
            "rows": ["/Statement/Trades/Trade", "/Statement/Cash/Entry"]
          },
          "columns": {
            "date": "@date",
            "type": "@type",
            "symbol": "@symbol",
            "isin": "@isin",
            "name": "@name",
            "quantity": "@quantity",
            "price": "@price",
            "amount": "@amount",
            "currency": "../../@currency",
            "fee": "@commission",
            "tax": "@tax",
            "id": "@id",
            "note": "Note"
          },
          "types": [
            { "column": "name()", "is": "Trade", "type": "BuyOrSell" },
            { "is": "DEPOSIT", "type": "DepositOrWithdrawal" },
            { "is": "DIVIDEND", "type": "Dividend" },
            { "is": "INTEREST", "type": "Interest" },
            { "is": "FEE", "type": "Fee" },
            { "is": "FX", "type": "Skip" }
          ],
          "amountIsNet": true,
          "account": { "name": "Example Securities", "baseCurrency": "USD" },
          "instruments": { "type": "Stock" }
        }
        ```

        ## Przykład 3 - JSON

        Plik użytkownika (daty w milisekundach od 1970 r., sprzedaż z ujemną liczbą sztuk, waluta w obiekcie konta):

        ```json
        {
          "account": { "id": "ACC-1", "currency": "EUR" },
          "transactions": [
            { "time": 1767348000000, "kind": "transfer", "total": 3000, "txid": "a1" },
            { "time": 1767605400000, "kind": "trade", "asset": { "symbol": "SAP", "isin": "DE0007164600", "name": "SAP SE" }, "qty": 5, "price": 230.10, "total": -1150.50, "fee": 1.00, "txid": "a2" },
            { "time": 1768901700000, "kind": "trade", "asset": { "symbol": "SAP", "isin": "DE0007164600", "name": "SAP SE" }, "qty": -2, "price": 241.30, "total": 482.60, "fee": 1.00, "txid": "a3" },
            { "time": 1770883200000, "kind": "dividend", "asset": { "symbol": "SAP", "isin": "DE0007164600", "name": "SAP SE" }, "total": 8.80, "withholding": 2.20, "txid": "a4" },
            { "time": 1771588800000, "kind": "transfer", "total": -500, "txid": "a5" },
            { "time": 1771675200000, "kind": "fx", "total": 0, "txid": "a6" }
          ]
        }
        ```

        Schemat:

        ```json
        {
          "format": "finteczka-import-schema",
          "version": 1,
          "name": "Example App - eksport JSON",
          "broker": "Example App",
          "file": {
            "type": "json",
            "rows": ["transactions"],
            "dateFormats": ["unixms"]
          },
          "columns": {
            "date": "time",
            "type": "kind",
            "symbol": "asset.symbol",
            "isin": "asset.isin",
            "name": "asset.name",
            "quantity": "qty",
            "price": "price",
            "amount": "total",
            "currency": "../account/currency",
            "fee": "fee",
            "tax": "withholding",
            "id": "txid"
          },
          "types": [
            { "is": "trade", "type": "BuyOrSell" },
            { "is": "transfer", "type": "DepositOrWithdrawal" },
            { "is": "dividend", "type": "Dividend" },
            { "is": "fx", "type": "Skip" }
          ],
          "amountIsNet": true,
          "account": { "name": "Example App", "baseCurrency": "EUR" },
          "instruments": { "quoteSuffix": ".DE", "exchange": "XETRA", "type": "Stock" }
        }
        ```

        ## Zanim odpowiesz, sprawdź

        - Każda nazwa kolumny w „columns” i w „column” reguł występuje dokładnie tak w nagłówku pliku; w XML i JSON ścieżka prowadzi
          do pola w przykładowych elementach.
        - Każdy wiersz (element) pliku pasuje do jakiejś reguły. Wiersze bez znaczenia dla FinTeczki (np. salda, blokady, wymiany walut)
          pomiń regułą „Skip” - z warunkiem albo jako ostatnią regułą bez warunku `{ "type": "Skip" }`.
        - Wyrażenia regularne są poprawne w .NET (znaki specjalne poprzedź „\”); w JSON ukośnik wsteczny zapisuj jako „\\”.
        - Formaty dat odpowiadają wartościom z pliku (np. „dd.MM.yyyy” dla „05.01.2026”, „M/d/yyyy” dla „1/5/2026”, „unixms”
          dla „1767605400000”).
        - CSV z kilkoma sekcjami (np. transakcje i operacje gotówkowe): opisz tę z operacjami; drugą sekcję użytkownik może zaimportować
          drugim schematem. W XML i JSON podaj w „file.rows” wszystkie miejsca z operacjami.
        - Odpowiedź to sam JSON.

        Uwaga dla użytkownika: zanim wyślesz plik do AI, możesz usunąć z niego numery rachunków i nazwisko - do przygotowania schematu wystarczy
        nagłówek (w XML i JSON - początek pliku) i kilkanaście operacji każdego rodzaju. Gotowy schemat wklej w FinTeczce: Import → Schematy importu.
        """;
}
