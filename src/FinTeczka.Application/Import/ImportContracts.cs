using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Import;

/// <summary>
/// Importer operacji z pliku brokera lub innego programu. Importer jedynie parsuje plik do
/// neutralnego modelu - mapowanie na konta i zapis wykonuje <see cref="ImportService"/>.
/// </summary>
public interface ITransactionImporter
{
    string Key { get; }
    string DisplayName { get; }
    string Description { get; }
    BrokerKind Broker { get; }
    IReadOnlyList<string> FileExtensions { get; }
    /// <summary>Importer demonstracyjny - generuje przykładowe dane, dopóki nie zostanie dostarczony format pliku.</summary>
    bool IsMock { get; }
    /// <summary>Czy importer przyjmuje kilka plików naraz (np. osobne raporty dla rachunków walutowych).</summary>
    bool SupportsMultipleFiles => false;
    /// <summary>
    /// Format z publicznych źródeł (otwarty kod, dokumentacja, próbki z forów), niesprawdzony na prawdziwym pliku użytkownika - może wymagać
    /// dopracowania; strona importu oznacza go ikoną, a podgląd warto przejrzeć dokładniej.
    /// </summary>
    bool IsUnverified => false;

    /// <summary>
    /// Domyślne reguły rozpoznawania operacji gotówkowych (co na co się importuje) - użytkownik może je zmieniać, usuwać
    /// i przestawiać. Każde wywołanie zwraca nowe obiekty.
    /// </summary>
    IReadOnlyList<ImportRule> DefaultRules => [];

    /// <summary>Stałe zasady importera, których reguły nie zmieniają (np. kupno i sprzedaż z historii transakcji).</summary>
    IReadOnlyList<ImportRuleInfo> FixedRules => [];

    /// <summary>Pole pliku, które sprawdzają reguły (np. „Opis”, „Typ operacji”).</summary>
    string RuleFieldName => "Opis operacji";

    /// <summary>
    /// Klucz zestawu reguł użytkownika. Drugi format tego samego brokera (IBKR: raport CSV i plik Flex Query) wskazuje tu klucz pierwszego -
    /// te same operacje dostają wtedy ten sam rodzaj bez względu na drogę importu.
    /// </summary>
    string RulesKey => Key;

    /// <summary>Uzupełnienia po ustaleniu rodzajów operacji regułami (np. ostrzeżenia zależne od dywidend).</summary>
    void AfterRules(ImportParseResult result)
    {
    }

    Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default);

    /// <summary>Parsowanie kilku plików - domyślnie każdy osobno, wyniki łączone.</summary>
    async Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default)
    {
        if (files.Count == 1)
        {
            using var single = new MemoryStream(files[0].Content);
            return await ParseAsync(single, files[0].FileName, ct);
        }

        var parts = new List<ImportParseResult>();
        foreach (var file in files)
        {
            using var stream = new MemoryStream(file.Content);
            parts.Add(await ParseAsync(stream, file.FileName, ct));
        }

        return ImportParseResult.Merge(parts);
    }
}

/// <summary>Plik do importu (zawartość w pamięci).</summary>
public sealed record ImportFile(string FileName, byte[] Content);

public sealed record ImportedCashAccount(string Key, string Name, string Currency);

public sealed record ImportedSecuritiesAccount(string Key, string Name, string? ReferenceCashKey);

/// <summary>Konto maklerskie z pliku - grupuje rachunki pieniężne i papierów.</summary>
public sealed record ImportedBrokerAccount(
    string Key,
    string Name,
    BrokerKind Broker,
    string BaseCurrency,
    IReadOnlyList<ImportedCashAccount> CashAccounts,
    IReadOnlyList<ImportedSecuritiesAccount> SecuritiesAccounts)
{
    public string? AccountNumber { get; init; }
    /// <summary>Podpowiedź rodzaju rachunku (np. IKE z nazwy pliku) - użytkownik może ją zmienić.</summary>
    public AccountWrapper Wrapper { get; init; } = AccountWrapper.Standard;
}

public sealed record ImportedInstrument(
    string Key,
    string Symbol,
    string Name,
    string Currency,
    InstrumentType Type,
    string? Isin = null,
    string? QuoteSymbol = null,
    string? Exchange = null,
    string? Country = null,
    IReadOnlyList<(DateOnly Date, decimal Close)>? Prices = null)
{
    /// <summary>
    /// Walor bez notowań u dostawców (fundusz PPE wyceniany z pliku): bez wyszukiwarki online, dopasowany po symbolu, giełdzie i nazwie,
    /// a ceny z pliku są jego wyceną - zapisywane zawsze, najnowsza jako bieżąca cena.
    /// </summary>
    public bool WithoutQuotes { get; init; }

    /// <summary>
    /// Opcja (<see cref="InstrumentType.Option"/>): warunki kontraktu - walor dopasowany po symbolu opcji, bez wyszukiwarki online (nazwa opcji
    /// pasowałaby do spółki bazowej), z ceną z pliku (<see cref="Prices"/>) jako uzupełnieniem notowań.
    /// </summary>
    public OptionContract? Option { get; init; }

    /// <summary>Obligacja: wartość nominalna jednej sztuki (<see cref="Instrument.NominalValue"/>), np. 1, gdy liczba sztuk to kwota nominału.</summary>
    public decimal? NominalValue { get; init; }
}

/// <summary>Numery z plików brokerów (rachunku, pozycji, operacji) w jednej postaci - arkusze zapisują je raz jako tekst, raz jako liczbę.</summary>
public static class ImportNumbers
{
    /// <summary>
    /// Numer zapisany w arkuszu jako liczba zmiennoprzecinkowa („1800000001.0”, „1.800000001E9”) w postaci samych cyfr; każdy inny tekst
    /// (także numer z literami) wraca bez zmian, tylko bez spacji na końcach.
    /// </summary>
    public static string Canonical(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        if (text.Length == 0 || text.IndexOfAny(['.', 'e', 'E']) < 0)
        {
            return text;
        }

        return decimal.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number)
               && number >= 0 && decimal.Truncate(number) == number
            ? number.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
            : text;
    }

    /// <summary>
    /// Ten sam numer rachunku mimo innego zapisu liczby (konto założone importem, który czytał numer jako „51234567.0”); kilka numerów
    /// po przecinku (rachunki walutowe jednego konta) porównuje się po kolei.
    /// </summary>
    /// <summary>
    /// Te same numery kont w dwóch zapisach (także listy po przecinku jak wielowalutowe XTB, niezależnie od kolejności i zapisu
    /// liczbowego z „.0”): wspólny co najmniej jeden numer oznacza to samo konto brokera.
    /// </summary>
    public static bool SameAccountNumber(string? first, string? second)
    {
        static HashSet<string> Parts(string? value) =>
            (value ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(Canonical).Where(p => p.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var (a, b) = (Parts(first), Parts(second));
        return a.Count > 0 && b.Count > 0 && a.Overlaps(b);
    }
}

/// <summary>Saldo rachunku pieniężnego według brokera na koniec dnia (np. „Ending Cash” w raporcie IB) - do sprawdzenia salda po imporcie.</summary>
public sealed record ImportedCashBalance(string CashKey, DateOnly Date, decimal Amount);

/// <summary>
/// Stan rejestru funduszu na dzień wyceny <see cref="ImportParseResult.HoldingsDate"/> (np. PPE: plik ma tylko jednostki, cenę, wartość i zysk -
/// bez historii operacji). <see cref="Cost"/> = wartość - zysk z pliku, czyli wpłaty netto do rejestru.
/// </summary>
public sealed record ImportedHolding(string SecuritiesKey, string InstrumentKey, decimal Quantity, decimal Price, decimal Value, decimal Cost)
{
    /// <summary>Numer rejestru u funduszu - w identyfikatorach operacji i opisach.</summary>
    public string? Register { get; init; }
}

/// <summary>Składowa operacji scalonej z kilku wierszy raportu (wynik zamknięcia CFD: Amount ze znakiem; koszt pozycji: IsCost, Amount ujemny).</summary>
public sealed record ImportedPart(string ExternalId, decimal Amount, bool IsCost);

/// <summary>
/// Ta sama transakcja w innym pliku brokera pod innym identyfikatorem (BOSSA: historia transakcji i rozliczenie w historii finansowej, kilka
/// dni później): zapisana operacja tego rodzaju na tym samym rachunku papierów, tego samego waloru, z tą samą liczbą i kwotą w walucie rachunku
/// (cena zapisana jest w walucie waloru), identyfikatorem z prefiksem <paramref name="IdPrefix"/> i dniem od <paramref name="FromDays"/>
/// do <paramref name="ToDays"/> względem tej operacji.
/// <paramref name="Replaces"/> - ta wersja jest dokładniejsza i zastępuje zapisaną; inaczej jest pomijana jako duplikat.
/// </summary>
public sealed record ImportCounterpart(string IdPrefix, int FromDays, int ToDays, bool Replaces);

public sealed record ImportedTransaction
{
    public string? ExternalId { get; init; }
    public TransactionType Type { get; init; }
    public DateTime Date { get; init; }
    public DateOnly? SettlementDate { get; init; }
    public string? CashKey { get; init; }
    public string? SecuritiesKey { get; init; }
    public string? InstrumentKey { get; init; }
    public decimal Quantity { get; init; }
    public decimal Price { get; init; }
    public string? PriceCurrency { get; init; }
    public decimal FxRate { get; init; } = 1m;
    public decimal GrossAmount { get; init; }
    public decimal Fee { get; init; }
    public decimal Tax { get; init; }
    public string Currency { get; init; } = "PLN";
    public string? CounterCashKey { get; init; }
    public string? CounterSecuritiesKey { get; init; }
    public decimal? CounterAmount { get; init; }
    public string? CounterCurrency { get; init; }
    public decimal? SplitRatio { get; init; }
    /// <summary>Wypłata za akcje: część kosztu nabycia akcji spółki przypisana wypłacie (<see cref="Transaction.CostShare"/>).</summary>
    public decimal? CostShare { get; init; }
    /// <summary>Spółka macierzysta przy wydzieleniu (klucz instrumentu z pliku).</summary>
    public string? RelatedInstrumentKey { get; init; }
    public string? Note { get; init; }
    /// <summary>Oznaczenie partii u brokera (<see cref="Transaction.LotKey"/>): zakup nazywa partię, sprzedaż wskazuje zbytą partię.</summary>
    public string? LotKey { get; init; }
    /// <summary>Opcje: otwarcie albo zamknięcie pozycji z kodów raportu (<see cref="Transaction.PositionEffect"/>).</summary>
    public PositionEffect PositionEffect { get; init; }

    /// <summary>
    /// Waloru operacji nie ma w pliku (XTB: wygaśnięcie opcji w raporcie bez operacji z opisem kontraktu) - zapis bierze go z otwarcia tej pozycji
    /// zapisanego wcześniej na tym samym rachunku pod tym samym oznaczeniem partii (<see cref="LotKey"/>); bez takiego otwarcia operacja jest
    /// pomijana z ostrzeżeniem. Cena jest w walucie waloru, kurs do waluty rachunku wynika z kwoty.
    /// </summary>
    public bool InstrumentFromLot { get; init; }

    /// <summary>Oryginalny opis operacji z pliku (tytuł przelewu, typ operacji) - sprawdzany przez reguły importu.</summary>
    public string? SourceLabel { get; init; }

    /// <summary>
    /// Rodzaj operacji ustalają reguły importu (<see cref="ImportRules.Apply"/>): importer podaje opis i kwotę ze znakiem
    /// (typ Wpłata / Wypłata), a reguła - właściwy rodzaj.
    /// </summary>
    public bool RuleDriven { get; init; }

    /// <summary>Spółka rozpoznana w opisie - instrument operacji, gdy reguła uzna ją za dywidendę.</summary>
    public ImportedInstrument? RuleInstrument { get; init; }

    /// <summary>Kwota brutto z opisu (np. dywidenda zagraniczna wypłacona po potrąceniu podatku u źródła) - dla reguły „Dywidenda”.</summary>
    public decimal? RuleDividendGross { get; init; }

    /// <summary>Operacja nierozpoznana - bez pasującej reguły nie jest zapisywana.</summary>
    public bool IsUnclassified { get; init; }

    /// <summary>Reguła, która ustaliła rodzaj operacji - widoczna w podglądzie.</summary>
    public string? RuleApplied { get; init; }

    /// <summary>Koszt zakupu za granicą do doliczenia do prowizji zakupu z tego dnia.</summary>
    public bool AttachToForeignBuy { get; init; }

    /// <summary>
    /// Dzień zakupu, którego dotyczy koszt (<see cref="AttachToForeignBuy"/>), gdy broker księguje go później niż zakup
    /// (XTB: „UK Stamp Duty adj TSCO.UK 20240305” dzień po transakcji); null - dzień operacji.
    /// </summary>
    public DateOnly? CostDate { get; init; }

    /// <summary>
    /// Stan początkowy wyliczony z raportu (saldo, pozycje sprzed okresu bez dokładnych dat zakupu).
    /// Importowany tylko na życzenie - przy kolejnych raportach z tego samego konta dublowałby stany.
    /// </summary>
    public bool IsOpeningBalance { get; init; }

    /// <summary>
    /// Składowe operacji scalonej (wynik CFD z częściowymi zamknięciami i swapami pozycji) - import pomija składowe zapisane już
    /// z wcześniejszego, nakładającego się raportu i liczy wynik oraz koszty z pozostałych.
    /// </summary>
    public IReadOnlyList<ImportedPart>? Parts { get; init; }

    /// <summary>
    /// Ślad operacji anulowanej przez brokera w tym samym raporcie (oryginał i korekta jako <see cref="Parts"/>): przelew w obrębie rachunku
    /// bez skutku dla salda. Zastępuje oryginał zapisany z wcześniejszego raportu, a jego identyfikatory blokują ponowny import oryginału.
    /// </summary>
    public bool IsCancellation { get; init; }

    /// <summary>
    /// Partia sprzed okresu raportu odtworzona z arkuszy pozycji (wolumen = sprzedaże w okresie + stan otwarty): raport z wcześniejszym
    /// początkiem okresu zna więcej sprzedaży tej pozycji, więc partia o tym samym identyfikatorze i większym wolumenie zastępuje zapisaną.
    /// </summary>
    public bool IsReconstructedLot { get; init; }

    /// <summary>Identyfikatory, które tej operacji nadawały wcześniejsze wersje importera - zapisaną tak operację zastąpi ta pełniejsza.</summary>
    public IReadOnlyList<string>? LegacyIds { get; init; }

    /// <summary>Druga postać tej transakcji w innym pliku brokera - zapisana z osobnego importu tamtego pliku nie jest dublowana.</summary>
    public ImportCounterpart? Counterpart { get; init; }

    private const string IdSeparator = "||";

    /// <summary>Wpływ na saldo rachunku gotówkowego z pliku o kluczu <paramref name="cashKey"/> (ze znakiem) - do sprawdzenia salda po imporcie.</summary>
    public decimal CashEffect(string cashKey)
    {
        var own = CashKey == cashKey;
        return Type switch
        {
            TransactionType.Buy when own => -GrossAmount - Fee - Tax,
            TransactionType.Sell or TransactionType.Redemption when own => GrossAmount - Fee - Tax,
            TransactionType.Dividend or TransactionType.Interest or TransactionType.CashInLieu when own => GrossAmount - Tax - Fee,
            TransactionType.Deposit or TransactionType.FeeRefund or TransactionType.TaxRefund when own => GrossAmount,
            TransactionType.Withdrawal or TransactionType.Fee or TransactionType.Tax when own => -GrossAmount,
            TransactionType.DerivativeGain when own => GrossAmount - Fee,
            TransactionType.DerivativeLoss when own => -GrossAmount - Fee,
            TransactionType.CashTransfer or TransactionType.CurrencyExchange => (own ? -GrossAmount : 0) + (CounterCashKey == cashKey ? CounterAmount ?? 0 : 0),
            _ => 0,
        };
    }

    /// <summary>Identyfikator operacji złożonej z dwóch stron (np. przeniesienie między kontami z dwóch wyciągów).</summary>
    public static string? CombineIds(string? first, string? second) =>
        string.IsNullOrWhiteSpace(first) ? second : string.IsNullOrWhiteSpace(second) ? first : first + IdSeparator + second;

    /// <summary>Identyfikator operacji złożonej z wielu składowych.</summary>
    public static string? CombineIds(IEnumerable<string> ids) => ids.Aggregate((string?)null, CombineIds);

    /// <summary>Identyfikatory składowych (strony operacji złożonej albo sam identyfikator operacji prostej).</summary>
    public static IEnumerable<string> LeafIds(string id) =>
        id.Contains(IdSeparator, StringComparison.Ordinal) ? id.Split(IdSeparator, StringSplitOptions.RemoveEmptyEntries) : [id];

    /// <summary>Identyfikator i - dla operacji złożonej - identyfikatory jej stron.</summary>
    public static IEnumerable<string> IdParts(string id) =>
        id.Contains(IdSeparator, StringComparison.Ordinal) ? id.Split(IdSeparator, StringSplitOptions.RemoveEmptyEntries).Prepend(id) : [id];
}

public sealed class ImportParseResult
{
    public string Source { get; init; } = string.Empty;
    public List<ImportedBrokerAccount> Accounts { get; } = [];
    public List<ImportedInstrument> Instruments { get; } = [];
    public List<ImportedTransaction> Transactions { get; } = [];
    public List<string> Warnings { get; } = [];
    /// <summary>Operacje pominięte przez reguły importu (np. blokady środków) - tylko do podglądu.</summary>
    public List<ImportedTransaction> Skipped { get; } = [];
    public bool IsMockData { get; init; }

    /// <summary>
    /// Identyfikatory operacji są unikalne tylko w obrębie jednego konta (numeracja wierszy uniwersalnego CSV, seria i dzień
    /// w rejestrze obligacji) - duplikaty szukane są wtedy w koncie docelowym, nie we wszystkich kontach właściciela.
    /// </summary>
    public bool ExternalIdsScopedToAccount { get; init; }

    /// <summary>
    /// Operacji nieznanej z identyfikatora szukać jeszcze po treści: ten sam rodzaj, dzień, walor, waluta, liczba i kwota na tym samym koncie
    /// to operacja zapisana wcześniej z innego formatu tego brokera (IBKR: raport CSV i plik Flex Query opisują operacje gotówkowe innym
    /// tekstem, więc ich identyfikatory się różnią). Każda zapisana operacja pokrywa jedną z pliku, a zapisana pod identyfikatorem z tego
    /// pliku - tylko swoją.
    /// </summary>
    public bool MatchExistingByContent { get; init; }

    /// <summary>
    /// Stan rejestrów z pliku bez historii operacji (PPE). Import zamienia go na operacje względem stanu konta w aplikacji na dzień wyceny
    /// (<see cref="ImportHoldings"/>): pierwszy - przyjęcie jednostek z kosztem z pliku, kolejne - składki i zmiany jednostek od poprzedniej wyceny.
    /// </summary>
    public List<ImportedHolding> Holdings { get; } = [];
    public DateOnly? HoldingsDate { get; set; }
    /// <summary>Oznaczenie umowy (np. numer umowy PPE) - w identyfikatorach operacji ze stanu rejestrów.</summary>
    public string? HoldingsContract { get; set; }

    /// <summary>Okres, którego dotyczy raport (jeśli plik go podaje).</summary>
    public DateOnly? PeriodFrom { get; set; }
    public DateOnly? PeriodTo { get; set; }

    public int OpeningBalanceCount => Transactions.Count(t => t.IsOpeningBalance);

    /// <summary>Salda rachunków według brokera na koniec okresu - po imporcie porównywane z saldem z operacji w programie.</summary>
    public List<ImportedCashBalance> CashBalances { get; } = [];

    /// <summary>Łączy wyniki z kilku plików: konta o tym samym kluczu scala (rachunki unikalne po kluczu), instrumenty po kluczu, operacje po identyfikatorze.</summary>
    public static ImportParseResult Merge(IReadOnlyList<ImportParseResult> parts)
    {
        var merged = new ImportParseResult
        {
            Source = string.Join(", ", parts.Select(p => p.Source).Distinct()),
            IsMockData = parts.Any(p => p.IsMockData),
            ExternalIdsScopedToAccount = parts.Any(p => p.ExternalIdsScopedToAccount),
            MatchExistingByContent = parts.Any(p => p.MatchExistingByContent),
            PeriodFrom = parts.Select(p => p.PeriodFrom).Where(d => d is not null).DefaultIfEmpty(null).Min(),
            PeriodTo = parts.Select(p => p.PeriodTo).Where(d => d is not null).DefaultIfEmpty(null).Max(),
        };
        foreach (var group in parts.SelectMany(p => p.Accounts).GroupBy(a => a.Key))
        {
            var first = group.First();
            merged.Accounts.Add(first with
            {
                CashAccounts = group.SelectMany(a => a.CashAccounts).GroupBy(c => c.Key).Select(g => g.First()).ToList(),
                SecuritiesAccounts = group.SelectMany(a => a.SecuritiesAccounts).GroupBy(s => s.Key).Select(g => g.First()).ToList(),
            });
        }

        var renamed = MergeInstruments(parts, merged.Instruments);
        // Nakładające się raporty (np. kolejne wyciągi IBKR) - ta sama operacja tylko raz.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool FirstTime(ImportedTransaction t) => string.IsNullOrWhiteSpace(t.ExternalId) || seen.Add(t.ExternalId);
        var regular = renamed.SelectMany(p => p.Transactions.Where(t => !t.IsOpeningBalance)).Where(FirstTime).ToList();
        merged.Transactions.AddRange(regular);
        merged.Warnings.AddRange(parts.SelectMany(p => p.Warnings).Distinct());
        merged.CashBalances.AddRange(parts.SelectMany(p => p.CashBalances).GroupBy(b => b.CashKey).Select(g => g.MaxBy(b => b.Date)!));
        // Stan początkowy z najwcześniejszego wyciągu konta, po luce między wyciągami - uzgodnienie (z ostrzeżeniem).
        merged.Transactions.AddRange(OpeningBalances.Select(renamed, regular, merged.Warnings).Where(FirstTime));
        ImportTransfers.Pair(merged);
        return merged;
    }

    /// <summary>
    /// Walory wszystkich plików po kluczu. Ten sam klucz w innej walucie w innym pliku (np. Flex Query z dwóch kont: IWDA w EUR na jednym, w USD
    /// na drugim - klucze nadaje każdy plik osobno) to inny walor: dostaje klucz z walutą (jak drugi walor o tym symbolu w jednym pliku IBKR)
    /// albo klucz waloru o tym symbolu i walucie z wcześniejszego pliku, a operacje jego pliku - ten klucz.
    /// </summary>
    /// <returns>Pliki z operacjami po zmianie kluczy (te same obiekty, gdy nic nie zmieniono).</returns>
    private static IReadOnlyList<ImportParseResult> MergeInstruments(IReadOnlyList<ImportParseResult> parts, List<ImportedInstrument> merged)
    {
        var byKey = new Dictionary<string, ImportedInstrument>(StringComparer.Ordinal);
        var result = new List<ImportParseResult>(parts.Count);
        foreach (var part in parts)
        {
            var renames = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var instrument in part.Instruments)
            {
                var key = instrument.Key;
                if (byKey.TryGetValue(key, out var existing) && Currencies.Normalize(existing.Currency) != Currencies.Normalize(instrument.Currency))
                {
                    key = byKey.Values.FirstOrDefault(i => string.Equals(i.Symbol, instrument.Symbol, StringComparison.OrdinalIgnoreCase)
                              && Currencies.Normalize(i.Currency) == Currencies.Normalize(instrument.Currency))?.Key
                          ?? Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? $"{instrument.Key}:{instrument.Currency}" : $"{instrument.Key}:{instrument.Currency}:{n}")
                              .First(k => !byKey.ContainsKey(k));
                    renames[instrument.Key] = key;
                }

                if (byKey.TryAdd(key, instrument with { Key = key }))
                {
                    merged.Add(byKey[key]);
                }
            }

            if (renames.Count == 0)
            {
                result.Add(part);
                continue;
            }

            string? Renamed(string? key) => key is not null && renames.TryGetValue(key, out var to) ? to : key;
            var copy = new ImportParseResult { Source = part.Source, PeriodFrom = part.PeriodFrom, PeriodTo = part.PeriodTo };
            copy.Accounts.AddRange(part.Accounts);
            copy.Transactions.AddRange(part.Transactions.Select(t => t.InstrumentKey is null && t.RelatedInstrumentKey is null ? t
                : t with { InstrumentKey = Renamed(t.InstrumentKey), RelatedInstrumentKey = Renamed(t.RelatedInstrumentKey) }));
            result.Add(copy);
        }

        return result;
    }
}

/// <summary>Format, który odczytał plik: importer i wynik parsowania z regułami użytkownika (podgląd bez ponownego czytania pliku).</summary>
public sealed record ImportCandidate(ITransactionImporter Importer, ImportParseResult Parsed);

/// <summary>
/// Wynik rozpoznawania plików (<see cref="ImportService.RecognizeAsync"/>): pasujące formaty od najlepszego (najmniej ostrzeżeń i nierozpoznanych
/// operacji, potem najwięcej operacji) i powody, dla których formaty o rozszerzeniu plików ich nie przyjęły - do pokazania, gdy nic nie pasuje.
/// </summary>
public sealed record ImportRecognition(IReadOnlyList<ImportCandidate> Candidates, IReadOnlyList<string> Rejections);

/// <summary>Decyzja użytkownika: do którego konta w FinTeczka trafia konto z pliku (null = utwórz nowe).</summary>
public sealed class ImportCommitRequest
{
    public required Guid OwnerUserId { get; init; }
    public required string FileName { get; init; }
    public required ImportParseResult Parsed { get; init; }
    public Dictionary<string, Guid?> AccountMapping { get; init; } = [];
    public bool SkipDuplicates { get; init; } = true;
    public bool ImportPriceHistory { get; init; } = true;
    /// <summary>Importuj transakcje oznaczone jako stan początkowy (<see cref="ImportedTransaction.IsOpeningBalance"/>).</summary>
    public bool IncludeOpeningBalances { get; init; }
    /// <summary>Rozpoznawanie instrumentów bez symbolu notowań (po ISIN lub nazwie) w wyszukiwarce notowań.</summary>
    public bool ResolveInstrumentsOnline { get; init; } = true;
    /// <summary>Rodzaj rachunku dla nowo tworzonych kont (klucz: konto z pliku).</summary>
    public Dictionary<string, AccountWrapper> NewAccountWrappers { get; init; } = [];
}

public sealed record ImportCommitResult(
    Guid? BatchId,
    int Imported,
    int SkippedDuplicates,
    int CreatedAccounts,
    int CreatedInstruments,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Podsumowanie importu stanu rejestrów (np. składki od poprzedniej wyceny) - informacja, nie ostrzeżenie.</summary>
    public IReadOnlyList<string> Summary { get; init; } = [];
}
