namespace FinTeczka.Application.Services;

/// <summary>Urząd albo instytucja, w której bliscy zgłaszają zgon, i sprawy do załatwienia tam.</summary>
public sealed record RedFolderNotice(string Where, string What);

/// <summary>
/// „Gdzie zgłosić zgon” w czerwonej teczce: stała lista urzędów i instytucji z terminami z przepisów, uzupełniona danymi programu
/// (ubezpieczyciele, pojazdy, subskrypcje). Terminy sprawdzone 5.12.2026 na stronach gov.pl, zus.pl, podatki.gov.pl i biznes.gov.pl -
/// przy zmianie przepisów poprawić tekst i podstawę w komentarzu.
/// </summary>
public static class RedFolderNotices
{
    /// <param name="insurers">Ubezpieczyciele znani z teczki i programu (polisy, nieruchomości, pojazdy).</param>
    /// <param name="vehicles">W teczce są pojazdy.</param>
    /// <param name="recurring">Teczka ma listę subskrypcji i stałych obciążeń z Wydatków.</param>
    public static IReadOnlyList<RedFolderNotice> Build(IEnumerable<string> insurers, bool vehicles, bool recurring)
    {
        var known = insurers.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.Trim()).Distinct(StringComparer.CurrentCultureIgnoreCase)
            .Order(StringComparer.CurrentCulture).ToList();
        var list = new List<RedFolderNotice>
        {
            new("Dom pogrzebowy", "Pomaga zorganizować pogrzeb; z upoważnienia rodziny może zgłosić zgon w urzędzie stanu cywilnego i złożyć wniosek "
                                  + "o zasiłek pogrzebowy. Życzenia co do pogrzebu są w sekcji „Instrukcje i życzenia”."),
            // Ustawa z 28.11.2014 r. Prawo o aktach stanu cywilnego: zgłoszenie zgonu w 3 dni od sporządzenia karty zgonu (24 godziny przy chorobie zakaźnej).
            new("Urząd stanu cywilnego", "Zgłoszenie zgonu - w ciągu 3 dni od wystawienia karty zgonu, w urzędzie właściwym dla miejsca zgonu. "
                                         + "Odpisy aktu zgonu przydadzą się w bankach, u ubezpieczycieli i w urzędach."),
            // Ustawa o emeryturach i rentach z FUS: prawo do zasiłku pogrzebowego wygasa po 12 miesiącach od dnia śmierci (wniosek Z-12).
            new("ZUS albo KRUS", "Zasiłek pogrzebowy - wniosek w ciągu 12 miesięcy od śmierci (w ZUS na formularzu Z-12); renta rodzinna dla uprawnionych bliskich."),
            // Kodeks pracy, art. 93: odprawa pośmiertna dla członków rodziny uprawnionych do renty rodzinnej.
            new("Pracodawca", "Wynagrodzenie za ostatni okres pracy, odprawa pośmiertna dla rodziny, ubezpieczenie grupowe w pracy, PPK i PPE - "
                              + "dane pracodawcy są w sekcji „Praca i działalność gospodarcza”."),
            new("Banki, domy maklerskie, IKE, IKZE, PPK i PPE", "Zgłoszenie zgonu, dyspozycje na wypadek śmierci i osoby uprawnione - instytucje, rachunki "
                                                                 + "i osoby uprawnione są w dalszej części teczki."),
            new("Ubezpieczyciele", "Polisy na życie i ubezpieczenia kredytów - świadczenie dostają uposażeni."
                                   + (known.Count > 0 ? $" Ubezpieczyciele z teczki: {string.Join(", ", known)}." : string.Empty)),
        };
        if (vehicles)
        {
            list.Add(new("Ubezpieczyciel pojazdu i wydział komunikacji", "Pojazd przechodzi na spadkobierców - zgłoszenie u ubezpieczyciela OC "
                                                                         + "i rejestracja na nowego właściciela; dane pojazdów są w sekcji „Pojazdy”."));
        }

        list.AddRange(
        [
            new("Wspólnota albo spółdzielnia mieszkaniowa", "Zgłoszenie zgonu właściciela albo najemcy i ustalenie, kto płaci opłaty do czasu podziału spadku."),
            new("Energia, gaz, woda i odpady", "Przepisanie albo rozwiązanie umów (stan liczników na dzień zgłoszenia); zmiana deklaracji o odpadach w gminie."),
            new("Internet, telewizja i telefon", "Rozwiązanie umów albo ich przejęcie przez członka rodziny."),
            new("Subskrypcje i stałe obciążenia", recurring
                ? "Wypowiedzenie usług opłacanych z kont - lista z Wydatków jest w sekcji „Subskrypcje i stałe obciążenia”."
                : "Wypowiedzenie usług opłacanych kartą albo z konta (serwisy z filmami i muzyką, aplikacje, karnety)."),
            // Ustawa o podatku od spadków i darowizn, art. 4a ust. 1 pkt 1: zwolnienie najbliższej rodziny, gdy nabycie zgłoszono (SD-Z2) w 6 miesięcy
            // od uprawomocnienia postanowienia sądu albo zarejestrowania aktu poświadczenia dziedziczenia.
            new("Urząd skarbowy", "Zgłoszenie spadku na formularzu SD-Z2 w ciągu 6 miesięcy od uprawomocnienia postanowienia sądu albo zarejestrowania "
                                  + "aktu poświadczenia dziedziczenia u notariusza - wtedy najbliższa rodzina nie płaci podatku od spadku. Każdy spadkobierca składa własne zgłoszenie."),
            // Ustawa z 5.07.2018 r. o zarządzie sukcesyjnym przedsiębiorstwem osoby fizycznej: powołanie zarządcy po śmierci przedsiębiorcy - w formie aktu
            // notarialnego, najpóźniej 2 miesiące od dnia śmierci (termin nie podlega przywróceniu).
            new("Notariusz - gdy zmarły prowadził firmę", "Zarządcę sukcesyjnego, który poprowadzi firmę po śmierci właściciela, można powołać u notariusza "
                                                         + "tylko w ciągu 2 miesięcy od śmierci."),
        ]);
        return list;
    }
}
