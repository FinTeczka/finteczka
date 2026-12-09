using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Import raportów XTB (xStation → Historia → eksport XLSX). Jeden plik na rachunek walutowy
/// (np. PLN_2_…xlsx, EUR_1_…xlsx, USD_3_…xlsx) - każdy rachunek walutowy pojawia się w kroku przypisania kont osobno
/// (z numerem konta), więc można go podpiąć pod osobne konta (XTB PLN / XTB EUR / XTB USD) albo wszystkie pod jedno wspólne konto XTB.
/// Arkusze: Cash Operations (operacje), Closed Positions i Open Positions (partie nabyte przed okresem raportu).
/// </summary>
public sealed partial class XtbImporter : ITransactionImporter
{
    public static string AccountKeyFor(string currency) => $"xtb-{currency}";

    public string Key => "xtb";
    public string DisplayName => "XTB";
    public string Description => "Raport z xStation (Historia konta → Eksport → XLSX). Zaznacz od razu pliki wszystkich rachunków walutowych (PLN, EUR, USD) albo wrzuć całą paczkę ZIP z podkatalogami kont - w podglądzie każdy rachunek przypiszesz osobno albo do jednego konta. Importuj raporty od najstarszego.";
    public BrokerKind Broker => BrokerKind.Xtb;
    public IReadOnlyList<string> FileExtensions => [".xlsx"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    public string RuleFieldName => "Typ operacji (arkusz Cash Operations)";

    public IReadOnlyList<ImportRule> DefaultRules =>
    [
        new() { Pattern = "deposit|wpłata|withdrawal|wypłata", Action = ImportRuleAction.DepositOrWithdrawal },
        new() { Pattern = "stamp duty", Action = ImportRuleAction.PurchaseCost },
        // Wydzielenie spółki rozliczone gotówką (XTB nie wydaje akcji nowej spółki, np. 3M → Solventum): XTB wykazuje wypłatę w PIT-8C
        // jako przychód ze zbycia papierów, nie jako dywidendę.
        new() { Pattern = "spinoff|spin-off|spin off", Action = ImportRuleAction.CashInLieu },
        new() { Pattern = "commission|prowizja|fee|opłata|iftt|stamp", Action = ImportRuleAction.FeeBySign },
        new() { Pattern = "adjustment|korekta|correction", Action = ImportRuleAction.DepositOrWithdrawal },
    ];

    public IReadOnlyList<ImportRuleInfo> FixedRules =>
    [
        new("typ „Stock purchase” / „zakup”, „Stock sale” / „sprzedaż”", "Kupno / Sprzedaż (ilość i cena z komentarza)"),
        new("typ „Dividend” / „dywidenda”", "Dywidenda (z podatkiem z „Withholding tax”)"),
        new("typ zawiera „interest” / „odsetki” (także „interest tax”)", "Odsetki z podatkiem od odsetek"),
        new("typ zawiera „transfer” / „przelew”", "Przelew między rachunkami XTB (para) albo Wpłata / Wypłata"),
        new("kategoria „OPTION” (np. „Option BTO raw premium”) - w próbach", "Opcje (otwarcie, zamknięcie i wygaśnięcie z arkuszy pozycji)"),
        new("typ „close trade”, „swap”, „rollover” albo kategoria CFD", "Wynik pozycji CFD (zysk / strata, koszty jako prowizja)"),
    ];

    [GeneratedRegex(@"(?<side>OPEN|CLOSE)\s+(?<dir>BUY|SELL)\s+(?:(?<ticker>[A-Za-z0-9._-]*[A-Za-z][A-Za-z0-9._-]*)\s+)?(?<qty>[\d.]+)(?:/(?<total>[\d.]+))?\s*@\s*(?<price>[\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex TradeCommentRegex();

    [GeneratedRegex(@"WHT\s+(?<rate>\d+(?:[.,]\d+)?)\s*%", RegexOptions.IgnoreCase)]
    private static partial Regex WithholdingRateRegex();

    /// <summary>Stawka podatku u źródła z komentarza XTB („PKN.PL PLN WHT 19%”) jako ułamek.</summary>
    private static decimal? WithholdingRate(string comment) =>
        WithholdingRateRegex().Match(comment) is { Success: true } m
        && decimal.TryParse(m.Groups["rate"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) ? rate / 100m : null;

    [GeneratedRegex(@"^(?<cur>[A-Z]{3})_")]
    private static partial Regex FileCurrencyRegex();

    [GeneratedRegex(@"(\d{4}-\d{2})")]
    private static partial Regex MonthRegex();

    /// <summary>Sufiks tickera XTB → (sufiks Yahoo, giełda, waluta, kraj).</summary>
    private static readonly Dictionary<string, (string Yahoo, string Exchange, string Currency, string Country)> Markets = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PL"] = (".WA", "WSE", "PLN", "PL"),
        ["US"] = ("", "US", "USD", "US"),
        ["UK"] = (".L", "LSE", "GBP", "GB"),
        ["DE"] = (".DE", "GER", "EUR", "DE"),
        ["FR"] = (".PA", "PAR", "EUR", "FR"),
        ["NL"] = (".AS", "AMS", "EUR", "NL"),
        ["ES"] = (".MC", "MCE", "EUR", "ES"),
        ["IT"] = (".MI", "MIL", "EUR", "IT"),
        ["BE"] = (".BR", "BRU", "EUR", "BE"),
        ["PT"] = (".LS", "LIS", "EUR", "PT"),
        ["AT"] = (".VI", "VIE", "EUR", "AT"),
        ["FI"] = (".HE", "HEL", "EUR", "FI"),
        ["CH"] = (".SW", "EBS", "CHF", "CH"),
        ["DK"] = (".CO", "CPH", "DKK", "DK"),
        ["SE"] = (".ST", "STO", "SEK", "SE"),
        ["NO"] = (".OL", "OSL", "NOK", "NO"),
        ["CZ"] = (".PR", "PRA", "CZK", "CZ"),
    };

    /// <summary>Tickery XTB, których nie da się przełożyć regułą sufiksu.</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GOOGC.US"] = "GOOG",
        ["BRKB.US"] = "BRK-B",
        ["BFB.US"] = "BF-B",
    };

    [GeneratedRegex(@"\badj\b.*?\b(?<day>20\d{6})\b", RegexOptions.IgnoreCase)]
    private static partial Regex AdjustmentDateRegex();

    [GeneratedRegex(@"(?<rate>\d+(?:\.\d+)?)\s*/\s*SHR", RegexOptions.IgnoreCase)]
    private static partial Regex PerShareRegex();

    [GeneratedRegex(@"(?:option_instrument:\s*)?(?<ticker>[A-Za-z0-9._-]+?)_(?<date>\d{6})_(?<right>[CP])_(?<strike>\d+(?:\.\d+)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OptionInstrumentRegex();

    private static bool IsOption(string category, string type = "") =>
        category.Equals("OPTION", StringComparison.OrdinalIgnoreCase)
        || category.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase)
        || type.StartsWith("Option ", StringComparison.OrdinalIgnoreCase);

    private static bool IsSpinOff(string type) => type.Contains("spin", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Wydzielenie rozliczone gotówką („Spinoff”, np. 3M → Solventum), gdy reguły zrobiły z niego wypłatę za akcje: XTB wykazuje w PIT-8C
    /// wypłatę jako przychód, a część kosztu nabycia akcji spółki macierzystej jako jego koszt, i koryguje cenę nabycia pozostałych akcji.
    /// Dla wydzieleń z <see cref="KnownCorporateActions.CashSpinOffs"/> operacja dostaje te wartości; o nieznanym import ostrzega - koszt
    /// wpisuje się wtedy w operacji. Liczba akcji i wypłata na akcję - z komentarza („MMM.US USD 16.7800/ SHR”).
    /// </summary>
    public void AfterRules(ImportParseResult result)
    {
        var unknown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < result.Transactions.Count; i++)
        {
            var t = result.Transactions[i];
            if (t.Type != TransactionType.CashInLieu || t.SourceLabel is null || !IsSpinOff(t.SourceLabel) || t.InstrumentKey is null)
            {
                continue;
            }

            var perShare = PerShareRegex().Match(t.Note ?? string.Empty) is { Success: true } m
                           && decimal.TryParse(m.Groups["rate"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate) && rate > 0 ? rate : 0m;
            var known = KnownCorporateActions.FindCashSpinOff(t.InstrumentKey, DateOnly.FromDateTime(t.Date));
            result.Transactions[i] = t with
            {
                Quantity = perShare > 0 ? Math.Round(t.GrossAmount / perShare, 6) : 0m,
                Price = perShare,
                CostShare = known?.CostShare,
                SplitRatio = known?.RemainingCostFactor,
            };
            if (known is null && unknown.Add($"{t.InstrumentKey} {t.Date:yyyy-MM-dd}"))
            {
                result.Warnings.Add($"{t.InstrumentKey}: wydzielenie rozliczone gotówką {t.Date:yyyy-MM-dd} zapisano jako wypłatę za akcje bez kosztu - XTB wykazuje " +
                                    "w PIT-8C także koszt (część ceny nabycia akcji tej spółki). Wpisz w operacji część kosztu nabycia przypisaną wypłacie, " +
                                    "inaczej cała wypłata będzie dochodem.");
            }
        }
    }

    public Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        return Task.FromResult(Parse([new ImportFile(fileName, ms.ToArray())]));
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) =>
        Task.FromResult(Parse(files));

    public ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var state = new State();
        foreach (var file in files)
        {
            state.FileIndex++;
            ParseFile(file, state);
        }

        BuildCashOperations(state);
        RegisterClosedInstruments(state);
        ReportIncompleteFiles(state);
        ReconstructPositions(state);
        AssignTaxInstruments(state);
        AddOptionTransactions(state);
        AttachLegacyIds(state);
        PairTransfers(state);
        FixQuoteCurrencies(state);
        CheckCash(state);
        CheckQuantities(state);
        if (state.Result.Transactions.Any(t => t.Type == TransactionType.DeliveryIn))
        {
            state.Result.Warnings.Add("Raport nie obejmuje całej historii konta: partie kupione wcześniej odtworzono z arkuszy pozycji (bez przepływu gotówki), "
                + "a saldo gotówki sprzed okresu nie jest w raporcie - uzupełnij je operacją Wpłata albo zaimportuj starsze raporty (od najstarszego).");
        }
        var currencies = state.Currencies.OrderBy(c => c == "PLN" ? 0 : 1).ThenBy(c => c).ToList();
        var result = state.Result;
        foreach (var c in currencies)
        {
            result.Accounts.Add(new ImportedBrokerAccount(AccountKeyFor(c), $"XTB {c}", BrokerKind.Xtb, c,
                [new ImportedCashAccount(CashKey(c), $"XTB {c}", c)],
                [new ImportedSecuritiesAccount(SecKey(c), $"Papiery ({c})", CashKey(c))])
            {
                AccountNumber = state.AccountByCurrency.GetValueOrDefault(c),
            });
        }
        result.Instruments.AddRange(state.Instruments.Values);
        return result;
    }

    private sealed class State
    {
        public ImportParseResult Result { get; } = new() { Source = "XTB" };
        public HashSet<string> Currencies { get; } = [];
        public List<string> AccountNumbers { get; } = [];
        /// <summary>Numer konta XTB dla waluty - rachunki rozróżnia tylko waluta, więc dwa konta w jednej walucie nie mogą być w jednym imporcie.</summary>
        public Dictionary<string, string> AccountByCurrency { get; } = [];
        /// <summary>Numer wczytywanego pliku - do rozróżnienia powtórzeń z nakładających się raportów od identycznych wierszy jednego pliku.</summary>
        public int FileIndex { get; set; }
        public Dictionary<string, ImportedInstrument> Instruments { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<TransferRow> Transfers { get; } = [];

        /// <summary>Okresy (UTC) objęte arkuszami Cash Operations - zakupy i sprzedaże z tych okresów są w operacjach gotówkowych.</summary>
        public Dictionary<string, List<(DateTime From, DateTime To)>> Coverage { get; } = [];
        public List<ClosedRow> Closed { get; } = [];
        /// <summary>Najnowszy arkusz Open Positions każdego rachunku walutowego (stan z chwili wygenerowania raportu).</summary>
        public Dictionary<string, OpenSnapshot> Open { get; } = [];
        /// <summary>Suma kwot z wiersza Total arkuszy Cash Operations (null - któryś arkusz bez sumy).</summary>
        public Dictionary<string, decimal?> CashTotals { get; } = [];
        /// <summary>Pozycje, których zakup ma już identyfikator pozycji (kolejne części tego samego zlecenia - bez niego).</summary>
        public HashSet<string> TaggedPositions { get; } = [];
        /// <summary>Zakupy i sprzedaże z operacji gotówkowych - do dopasowania arkuszy pozycji.</summary>
        public List<(string Currency, Trade Trade)> CashTrades { get; } = [];
        /// <summary>Operacje gotówkowe opcji (premie BTO/STC/STO/BTC, prowizje) - łączone z arkuszami pozycji.</summary>
        public List<OptionCashOp> OptionCash { get; } = [];
        public List<OptionClosedRow> OptionClosed { get; } = [];
        public Dictionary<string, (DateTime? GeneratedUtc, IReadOnlyList<OptionOpenRow> Rows)> OptionOpen { get; } = [];
        /// <summary>
        /// Numery pozycji zapisane w pliku inaczej niż po ujednoliceniu (komórka liczbowa „1800000001.0”): starsze wersje importera brały je
        /// dosłownie, więc operacje zapisane wtedy mają takie numery w identyfikatorach (<see cref="AttachLegacyIds"/>).
        /// </summary>
        public Dictionary<string, HashSet<string>> RawPositionIds { get; } = new(StringComparer.Ordinal);
        /// <summary>
        /// Wiersze arkuszy Cash Operations każdego rachunku walutowego ze wszystkich wczytanych plików, każdy raz
        /// (<see cref="CollectCashRows"/>) - z nich powstają operacje (<see cref="BuildCashOperations"/>).
        /// </summary>
        public Dictionary<string, List<CashRow>> CashRows { get; } = [];
        /// <summary>Miejsca wierszy o danym identyfikatorze na liście rachunku - do rozpoznania powtórzenia z innego pliku.</summary>
        public Dictionary<(string Currency, string Id), List<int>> CashRowIndex { get; } = [];
        /// <summary>
        /// Kwoty wierszy powtórzonych - w nakładających się raportach albo dwa razy w jednym arkuszu: są w wierszach Total, a w imporcie raz
        /// (<see cref="CheckCash"/>).
        /// </summary>
        public Dictionary<string, decimal> RepeatedCash { get; } = [];
        /// <summary>
        /// O ile wiersze Total różnią się od sumy wierszy swoich arkuszy (plik bez części operacji, które obejmuje jego suma) - tych operacji
        /// import nie pominął, więc kontrola gotówki ich nie szuka (<see cref="CheckCash"/>); mówi o nich <see cref="ReportIncompleteFiles"/>.
        /// </summary>
        public Dictionary<string, decimal> TotalGaps { get; } = [];
        public List<TotalGap> Gaps { get; } = [];
        /// <summary>
        /// Podatki u źródła bez dywidendy do pary, których spółki nie było wśród walorów w chwili budowania operacji (identyfikator operacji →
        /// ticker) - walor dostają po odczycie arkuszy pozycji (<see cref="AssignTaxInstruments"/>).
        /// </summary>
        public Dictionary<string, string> TaxTickers { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Z kiedy jest raport: chwila jego wygenerowania (arkusz pozycji) i koniec okresu. Który z dwóch raportów jest nowszy, mówi chwila
    /// wygenerowania - o ile mają ją oba; inaczej koniec okresu obu (chwili wygenerowania jednego nie porównuje się z końcem okresu drugiego).
    /// </summary>
    private readonly record struct ReportStamp(DateTime? GeneratedUtc, DateTime? ToUtc)
    {
        public bool NewerThan(ReportStamp other) => GeneratedUtc is { } generated && other.GeneratedUtc is { } otherGenerated
            ? generated > otherGenerated
            : (ToUtc ?? DateTime.MinValue) > (other.ToUtc ?? DateTime.MinValue);
    }

    /// <summary>Wiersz arkusza Cash Operations: plik (numer, nazwa, z kiedy jest raport) i pola operacji.</summary>
    private sealed record CashRow(int File, string FileName, ReportStamp Report, string Type, string Instrument, string Ticker, string Category,
        DateTime TimeUtc, decimal Amount, string Id, string Comment, string Product, string PositionId);

    private sealed record TransferRow(DateTime Time, string Currency, decimal Amount, string Id, string Comment, string Type, string Product);

    /// <summary>
    /// Plik, którego wiersz Total nie jest sumą wierszy arkusza: suma z pliku, suma wierszy (<paramref name="RowsSum"/> - wszystkich z kwotą,
    /// <paramref name="OperationsSum"/> - tych, które są operacjami w odczycie), okres raportu i ostatnia operacja w arkuszu.
    /// </summary>
    private sealed record TotalGap(string FileName, string Currency, decimal Reported, decimal RowsSum, decimal OperationsSum, DateTime? FromUtc, DateTime? ToUtc,
        DateTime? LastRowUtc);

    private sealed record ClosedRow(string Currency, string Ticker, string Name, string PositionId, decimal Volume, decimal OpenPrice, DateTime OpenTimeUtc,
        decimal ClosePrice, DateTime CloseTimeUtc, decimal? PurchaseValue, decimal? SaleValue, int File, string Category);

    private sealed record OpenRow(string Ticker, string PositionId, decimal Volume, decimal OpenPrice, DateTime OpenTimeUtc, decimal Cost);

    private sealed record OpenSnapshot(DateTime? GeneratedUtc, IReadOnlyList<OpenRow> Rows, Dictionary<string, (string Name, string Category)> Names);

    private sealed record Trade(DateTime TimeUtc, string Id, bool Buy, string Ticker, string Name, string Category, decimal Quantity, decimal Price,
        decimal Amount, string PositionId, string Comment);

    private sealed record OptionCashOp(string Currency, DateTime TimeUtc, string Id, string Type, string Ticker, decimal Amount,
        string PositionId, string Comment, OptionContract? Contract, string? OptionTicker);

    /// <summary>Zamknięta pozycja opcyjna; <paramref name="GrossProfit"/> - wynik przed prowizjami („Gross Profit”, w starszym układzie „Profit/Loss”).</summary>
    private sealed record OptionClosedRow(string Currency, string Ticker, string PositionId, bool IsBuy, decimal Volume, decimal OpenPrice,
        DateTime OpenTimeUtc, decimal ClosePrice, DateTime CloseTimeUtc, decimal GrossProfit, string CloseOrigin, string Comment, int File);

    private sealed record OptionOpenRow(string Ticker, string PositionId, bool IsBuy, decimal Volume, decimal OpenPrice, DateTime OpenTimeUtc, decimal Cost);

    private static string CashKey(string currency) => $"xtb-cash-{currency}";

    /// <summary>
    /// Ślad pary oryginał-korekta z jednego raportu (bez skutku dla salda): zastąpi oryginał zapisany z wcześniejszego raportu
    /// i nie pozwoli zaimportować go ponownie ze starszego pliku.
    /// </summary>
    private static ImportedTransaction Cancellation(string currency, DateTime date, decimal amount, IReadOnlyList<ImportedPart> parts, string note) => new()
    {
        ExternalId = ImportedTransaction.CombineIds(parts.Select(p => p.ExternalId)),
        Parts = parts,
        IsCancellation = true,
        Type = TransactionType.CashTransfer,
        Date = date,
        CashKey = CashKey(currency),
        CounterCashKey = CashKey(currency),
        GrossAmount = amount,
        CounterAmount = amount,
        CounterCurrency = currency,
        Currency = currency,
        Note = note,
    };
    private static string SecKey(string currency) => $"xtb-sec-{currency}";

    private void ParseFile(ImportFile file, State state)
    {
        XlsxReader reader;
        try
        {
            reader = new XlsxReader(file.Content);
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException)
        {
            throw new Domain.Common.DomainException($"{file.FileName}: to nie jest raport XLSX z XTB ({ex.Message}).");
        }

        var cashSheet = FindSheet(reader, "Cash Operations", "Operacje gotówkowe");
        var closedSheet = FindSheet(reader, "Closed Positions", "Pozycje zamknięte");
        var openSheet = FindSheet(reader, "Open Positions", "Pozycje otwarte");
        if (cashSheet.Count == 0 && closedSheet.Count == 0 && openSheet.Count == 0)
        {
            throw new Domain.Common.DomainException($"{file.FileName}: brak arkuszy Cash Operations / Closed Positions / Open Positions.");
        }

        var currency = DetectCurrency(file.FileName, openSheet);
        if (currency is null)
        {
            currency = "PLN";
            state.Result.Warnings.Add($"{file.FileName}: nie rozpoznano waluty rachunku - przyjęto PLN (nazwa pliku powinna zaczynać się od waluty, np. USD_…).");
        }

        state.Currencies.Add(currency);
        var accountNumber = Id(Value(cashSheet.Count > 0 ? cashSheet : openSheet, "Account number", "Numer konta"));
        if (accountNumber.Length > 0)
        {
            if (state.AccountByCurrency.TryGetValue(currency, out var other) && other != accountNumber)
            {
                throw new Domain.Common.DomainException($"Raporty dwóch kont XTB w {currency} ({other} i {accountNumber}, np. zwykłe i IKE) - zaimportuj każde konto " +
                                                        "osobno, żeby operacje i pozycje nie trafiły na jeden rachunek.");
            }

            state.AccountByCurrency[currency] = accountNumber;
            state.AccountNumbers.Add(accountNumber);
        }

        var from = XlsxReader.FromSerial(Value(cashSheet.Count > 0 ? cashSheet : closedSheet, "Date from (UTC)", "Data od (UTC)"));
        var to = XlsxReader.FromSerial(Value(cashSheet.Count > 0 ? cashSheet : closedSheet, "Date to (UTC)", "Data do (UTC)"));
        if (from is { } f)
        {
            var d = DateOnly.FromDateTime(Local(f));
            state.Result.PeriodFrom = state.Result.PeriodFrom is { } pf && pf < d ? pf : d;
        }

        if (to is { } t)
        {
            var d = DateOnly.FromDateTime(Local(t));
            state.Result.PeriodTo = state.Result.PeriodTo is { } pt && pt > d ? pt : d;
        }

        if (cashSheet.Count > 0 && from is { } covFrom && to is { } covTo)
        {
            (state.Coverage.TryGetValue(currency, out var c) ? c : state.Coverage[currency] = []).Add((covFrom, covTo));
        }

        var generated = XlsxReader.FromSerial(Value(openSheet, "Data as of report generated", "Dane na moment wygenerowania raportu"));
        CollectCashRows(cashSheet, currency, file.FileName, from, to, new ReportStamp(generated, to), state);
        CollectClosedPositions(closedSheet, currency, state);
        CollectOpenPositions(openSheet, currency, state);
    }

    /// <summary>
    /// Wiersze arkusza Cash Operations jednego pliku - do wspólnej listy rachunku walutowego. Operacje powstają z nich dopiero po odczycie
    /// wszystkich plików (<see cref="BuildCashOperations(State)"/>): wiersz z okresu wspólnego dwóch nakładających się raportów liczy się raz
    /// (zostaje wersja z raportu nowszego - pełniejsza albo poprawiona, <see cref="ReportStamp.NewerThan"/>), a łączenie wierszy - dywidendy
    /// z podatkiem, wyniku CFD ze swapami, operacji z jej korektą - działa także przez granicę raportów. Powtórzenie to ten sam identyfikator
    /// i ta sama chwila w innym pliku (nazwa typu operacji może się różnić - raport w innym języku); ten sam wiersz drugi raz w jednym
    /// arkuszu też liczy się raz, z ostrzeżeniem, a ten sam identyfikator przy innej operacji jest zgłaszany. Wiersz, którego nie da się
    /// odczytać (z identyfikatorem albo datą, ale bez daty, typu albo z kwotą, która nie jest liczbą), jest zgłaszany, a nie pomijany po
    /// cichu; wiersz bez identyfikatora i bez daty to podsumowanie pod tabelą - chyba że suma arkusza go obejmuje (wtedy też jest zgłaszany).
    /// </summary>
    private static void CollectCashRows(IReadOnlyList<string[]> rows, string currency, string fileName, DateTime? fromUtc, DateTime? toUtc, ReportStamp report,
        State state)
    {
        var header = FindHeader(rows, "Type", "Typ");
        if (header < 0)
        {
            return;
        }

        var h = rows[header];
        int cType = Col(h, "Type", "Typ"), cInstrument = Col(h, "Instrument"), cTicker = Col(h, "Ticker"), cCategory = Col(h, "Category", "Kategoria"),
            cTime = Col(h, "Time", "Czas"), cAmount = Col(h, "Amount", "Kwota"), cId = Col(h, "ID"), cComment = Col(h, "Comment", "Komentarz"),
            cProduct = Col(h, "Product", "Produkt"), cPosition = Col(h, "Position ID", "ID pozycji");

        var list = state.CashRows.TryGetValue(currency, out var known) ? known : state.CashRows[currency] = [];
        var totals = new List<(decimal? Amount, bool AfterTotal)>();
        var afterTotal = false;
        var rowsSum = 0m;
        var operationsSum = 0m;
        var unreadableAmounts = 0;
        var skipped = new List<string>();
        var loose = new List<(string Type, decimal Amount)>();
        // Wiersze tego arkusza z identyfikatorem (do rozpoznania wiersza wpisanego dwa razy) i miejsca listy, do których wiersz tego pliku
        // już trafił albo został dopasowany (drugi wiersz o tym samym identyfikatorze szuka swojej pary dalej).
        var seen = new Dictionary<string, List<(DateTime TimeUtc, decimal Amount)>>(StringComparer.Ordinal);
        var claimed = new HashSet<int>();
        DateTime? lastRowUtc = null;

        foreach (var row in rows.Skip(header + 1))
        {
            var type = At(row, cType).Trim();
            if (type.Equals("Total", StringComparison.OrdinalIgnoreCase) || type.Equals("Razem", StringComparison.OrdinalIgnoreCase))
            {
                // Suma kwot okresu - do kontroli salda gotówki po imporcie.
                totals.Add((row.Skip(1).Select(CsvTools.Number).LastOrDefault(v => v is not null), afterTotal));
                afterTotal = true;
                continue;
            }

            var amountText = At(row, cAmount).Trim();
            var amount = CsvTools.Number(amountText);
            var timeUtc = XlsxReader.FromSerial(At(row, cTime));
            var id = Id(At(row, cId));
            // Operacja ma identyfikator albo datę. Wiersz bez obu to zwykle podsumowanie pod tabelą (pod inną etykietą niż „Total”), choćby
            // miał liczbę w kolumnie kwoty; czy mimo to suma arkusza go obejmuje, okaże się przy wierszu Total - niżej.
            if (id.Length == 0 && timeUtc is null)
            {
                if (amount is { } looseAmount && looseAmount != 0)
                {
                    loose.Add((type, looseAmount));
                }

                continue;
            }

            afterTotal = false;
            if (amount is null)
            {
                // Bez kwoty wiersz nie jest operacją gotówkową; kwota wpisana, ale nieczytelna - operacja, której import nie przyjmie.
                if (type.Length > 0 && amountText.Length > 0)
                {
                    unreadableAmounts++;
                    skipped.Add(type);
                }

                continue;
            }

            rowsSum += amount.Value;
            if (type.Length == 0 || timeUtc is null)
            {
                if (amount.Value != 0)
                {
                    skipped.Add(type.Length > 0 ? type : "bez typu");
                }

                continue;
            }

            lastRowUtc = lastRowUtc is { } last && last > timeUtc.Value ? last : timeUtc.Value;
            var cashRow = new CashRow(state.FileIndex, fileName, report, type, At(row, cInstrument), At(row, cTicker).Trim(), At(row, cCategory).Trim(),
                timeUtc.Value, amount.Value, id, At(row, cComment).Trim(), At(row, cProduct).Trim(), PositionId(state, At(row, cPosition)));
            if (id.Length > 0)
            {
                var seenRows = seen.TryGetValue(id, out var existing) ? existing : seen[id] = [];
                if (seenRows.Any(s => s.Amount == cashRow.Amount && SameMoment(s.TimeUtc, cashRow.TimeUtc)))
                {
                    // Ten sam wiersz drugi raz w jednym arkuszu: w imporcie raz (także w operacji łączonej z kilku wierszy - wynik CFD nie liczy
                    // się podwójnie). Jego kwota jest w wierszu Total - kontrola gotówki ją odejmuje.
                    state.RepeatedCash[currency] = state.RepeatedCash.GetValueOrDefault(currency) + cashRow.Amount;
                    state.Result.Warnings.Add($"{fileName}: wiersz o identyfikatorze {id} ({type} z {Local(timeUtc.Value):yyyy-MM-dd}) jest w arkuszu Cash Operations " +
                                              "dwa razy - import liczy go raz. Jeśli to dwie operacje, dopisz drugą ręcznie.");
                    continue;
                }

                seenRows.Add((cashRow.TimeUtc, cashRow.Amount));
            }

            operationsSum += cashRow.Amount;
            if (id.Length > 0)
            {
                var places = state.CashRowIndex.TryGetValue((currency, id), out var found) ? found : state.CashRowIndex[(currency, id)] = [];
                if (FindRepeat(list, places, claimed, cashRow) is { } at)
                {
                    // Ten sam wiersz w drugim, nakładającym się raporcie: w imporcie raz. Zostaje wersja z raportu nowszego, a kwota
                    // odrzuconej wersji jest w wierszu Total swojego pliku - kontrola gotówki ją odejmuje.
                    claimed.Add(at);
                    var newer = report.NewerThan(list[at].Report);
                    state.RepeatedCash[currency] = state.RepeatedCash.GetValueOrDefault(currency) + (newer ? list[at].Amount : cashRow.Amount);
                    if (newer)
                    {
                        list[at] = cashRow;
                    }

                    continue;
                }

                if (places.Count > 0)
                {
                    // Ten sam identyfikator przy innej operacji: to nie powtórzenie. Oba wiersze zostają w odczycie i w sumie gotówki;
                    // zapis rozpoznaje operacje po identyfikatorze, więc z dwóch osobnych operacji przyjmie pierwszą - a wiersze jednej
                    // pozycji CFD (wynik, swap) i tak łączą się w jedną operację.
                    var first = list[places[0]];
                    state.Result.Warnings.Add($"{fileName}: identyfikator {id} mają dwie różne operacje ({first.Type} z {Local(first.TimeUtc):yyyy-MM-dd} i " +
                                              $"{type} z {Local(timeUtc.Value):yyyy-MM-dd}). Program rozpoznaje operacje po identyfikatorze, więc z dwóch " +
                                              "osobnych operacji zapisze tylko pierwszą (wynik i koszty jednej pozycji CFD łączy w jedną operację). " +
                                              "Sprawdź po imporcie, czy obie są w operacjach, i brakującą dopisz ręcznie.");
                }

                claimed.Add(list.Count);
                places.Add(list.Count);
            }

            list.Add(cashRow);
        }

        // Suma arkusza: jeden wiersz Total; przy kilku - sumy osobnych tabel dodają się, a suma końcowa (wiersz Total zaraz po innym wierszu
        // Total, bez operacji między nimi, równy sumie wcześniejszych) liczy się sama. Wiersz Total bez liczby - sumy nie da się sprawdzić.
        decimal? fileTotal = totals.Count == 0 || totals.Any(t => t.Amount is null) ? null
            : totals.Count > 1 && totals[^1].AfterTotal
              && Math.Abs(totals[^1].Amount!.Value - totals.Take(totals.Count - 1).Sum(t => t.Amount!.Value)) <= 0.02m ? totals[^1].Amount
            : totals.Sum(t => t.Amount!.Value);
        state.CashTotals[currency] = fileTotal is { } known0 && state.CashTotals.GetValueOrDefault(currency, 0m) is { } sum ? sum + known0 : null;

        // Wiersze bez identyfikatora i daty, bez których suma arkusza się nie zgadza, a z nimi tak: to operacje, których nie da się wczytać,
        // a nie podsumowanie - liczą się do sumy wierszy i są zgłaszane jak inne nieczytelne wiersze.
        var looseSum = loose.Sum(l => l.Amount);
        if (loose.Count > 0 && fileTotal is { } withLoose && Math.Abs(withLoose - rowsSum) > 0.02m && Math.Abs(withLoose - rowsSum - looseSum) <= 0.02m)
        {
            rowsSum += looseSum;
            skipped.AddRange(loose.Select(l => l.Type.Length > 0 ? l.Type : "bez typu"));
        }

        var mismatch = fileTotal is { } total && Math.Abs(total - rowsSum) > 0.02m;
        if (skipped.Count > 0)
        {
            // Przy nieczytelnej kwocie różnicy wobec wiersza Total nie da się przypisać ani plikowi, ani importowi - ostrzeżenie mówi obie rzeczy.
            var unverifiable = unreadableAmounts > 0 && mismatch
                ? $" Sumy arkusza nie da się przez to sprawdzić: wiersz Total to {fileTotal:0.00} {currency}, czytelne wiersze sumują się do {rowsSum:0.00} - " +
                  $"różnica może obejmować także operacje, których w pliku nie ma{Span(lastRowUtc, toUtc)}."
                : string.Empty;
            state.Result.Warnings.Add($"{fileName}: w arkuszu Cash Operations są wiersze bez czytelnej daty, kwoty albo typu operacji (liczba: {skipped.Count}; " +
                                      $"{string.Join(", ", skipped.Distinct(StringComparer.OrdinalIgnoreCase).Take(5))}) - nie trafiły do importu. " +
                                      $"Sprawdź je w pliku i dopisz ręcznie.{unverifiable}");
        }

        // Wiersz Total, który nie jest sumą wierszy tego arkusza: jego suma obejmuje operacje, których w arkuszu nie ma (np. eksport przycięty
        // do roku). To co innego niż operacja pominięta przez import, więc kontrola gotówki porównuje import z wierszami arkusza - o ile
        // wszystkie kwoty dały się odczytać (inaczej różnicy nie da się przypisać plikowi). O pliku mówi ReportIncompleteFiles.
        if (mismatch && unreadableAmounts == 0)
        {
            state.TotalGaps[currency] = state.TotalGaps.GetValueOrDefault(currency) + fileTotal!.Value - rowsSum;
            state.Gaps.Add(new TotalGap(fileName, currency, fileTotal.Value, rowsSum, operationsSum, fromUtc, toUtc, lastRowUtc));
        }
    }

    /// <summary>Ta sama chwila operacji z tolerancją pół sekundy - eliminuje różnice zaokrąglenia daty serialnej Excela także przy granicy 0,5 s.</summary>
    private static bool SameMoment(DateTime a, DateTime b) => Math.Abs((a - b).TotalMilliseconds) <= 500;

    /// <summary>
    /// Miejsce tego samego wiersza z wcześniej wczytanego pliku: ten sam identyfikator (<paramref name="places"/>) i ta sama chwila, jeszcze
    /// niedopasowany do wiersza tego pliku (<paramref name="claimed"/>). Gdy identyfikator mają dwa wiersze, pierwszeństwo ma ten o tej samej kwocie.
    /// </summary>
    private static int? FindRepeat(List<CashRow> list, List<int> places, HashSet<int> claimed, CashRow row)
    {
        int? repeat = null;
        foreach (var place in places)
        {
            var other = list[place];
            if (claimed.Contains(place) || other.File == row.File || !SameMoment(other.TimeUtc, row.TimeUtc))
            {
                continue;
            }

            if (other.Amount == row.Amount)
            {
                return place;
            }

            repeat ??= place;
        }

        return repeat;
    }

    /// <summary>Dopisek o tym, gdzie kończą się operacje arkusza wobec okresu raportu - wskazówka, której części okresu brakuje.</summary>
    private static string Span(DateTime? lastRowUtc, DateTime? toUtc) =>
        lastRowUtc is { } last && toUtc is { } end
            ? $" (ostatnia operacja w arkuszu: {Local(last):yyyy-MM-dd}, okres raportu do {Local(end):yyyy-MM-dd})"
            : string.Empty;

    /// <summary>
    /// Walory pozycji zamkniętych - po walorach z operacji gotówkowych: nazwę i rodzaj waloru daje jego pierwsza operacja, a arkusz pozycji
    /// tylko wtedy, gdy operacji tego waloru w raportach nie ma (z kategorią z wiersza, np. ETF - odtworzona partia inaczej byłaby akcją).
    /// </summary>
    private static void RegisterClosedInstruments(State state)
    {
        foreach (var closed in state.Closed)
        {
            Instrument(state, closed.Ticker, closed.Name, closed.Category);
        }
    }

    /// <summary>
    /// Ostrzeżenie o pliku, którego wiersz Total obejmuje operacje nieobecne w arkuszu - tylko wtedy, gdy nie ma ich też w pozostałych
    /// wczytanych raportach: suma wszystkich wierszy z okresu tego pliku (z każdego pliku, każdy raz) nie zgadza się z jego wierszem Total.
    /// Plik przycięty wczytany razem z raportem, który ma brakujące operacje, daje import pełny - bez ostrzeżenia; gdy ma tylko część,
    /// ostrzeżenie podaje, ile nadal brakuje.
    /// </summary>
    private static void ReportIncompleteFiles(State state)
    {
        foreach (var gap in state.Gaps)
        {
            decimal? inPeriod = gap is { FromUtc: { } from, ToUtc: { } to }
                ? state.CashRows[gap.Currency].Where(r => r.TimeUtc >= from && r.TimeUtc <= to).Sum(r => r.Amount)
                : null;
            if (inPeriod is { } complete && Math.Abs(complete - gap.Reported) <= 0.02m)
            {
                continue;
            }

            // Dopisek tylko wtedy, gdy pozostałe raporty coś do okresu dokładają (albo mają inną wersję wiersza): porównanie z operacjami
            // tego pliku, bez wierszy, których import nie przyjął - te nie są na liście.
            var others = inPeriod is { } all && Math.Abs(all - gap.OperationsSum) > 0.02m
                ? $"; razem z operacjami z tego okresu z pozostałych wczytanych raportów - do {all:0.00}, nadal brakuje {gap.Reported - all:0.00}"
                : string.Empty;
            state.Result.Warnings.Add($"{gap.FileName}: wiersz Total arkusza Cash Operations to {gap.Reported:0.00} {gap.Currency}, a operacje w arkuszu sumują się " +
                                      $"do {gap.RowsSum:0.00} (różnica {gap.Reported - gap.RowsSum:0.00}{others}) - suma obejmuje operacje, których w arkuszu " +
                                      $"nie ma{Span(gap.LastRowUtc, gap.ToUtc)}. Zaimportowano operacje z arkusza; brakujące wczytaj z pełnego raportu za ten okres.");
        }
    }

    /// <summary>
    /// Walor podatku u źródła (albo jego zwrotu) bez dywidendy w raportach, gdy spółka jest tylko w arkuszach pozycji albo w operacjach
    /// rachunku w innej walucie: w chwili budowania operacji jej waloru jeszcze nie było, więc dostaje go tutaj - po wszystkich walorach.
    /// </summary>
    private static void AssignTaxInstruments(State state)
    {
        if (state.TaxTickers.Count == 0)
        {
            return;
        }

        var transactions = state.Result.Transactions;
        for (var i = 0; i < transactions.Count; i++)
        {
            if (transactions[i] is { InstrumentKey: null, ExternalId: { } id, Type: TransactionType.Tax or TransactionType.TaxRefund } tax
                && state.TaxTickers.TryGetValue(id, out var ticker) && state.Instruments.ContainsKey(ticker))
            {
                transactions[i] = tax with { InstrumentKey = ticker };
            }
        }
    }

    /// <summary>Operacje z zebranych wierszy Cash Operations - dla każdego rachunku walutowego raz, po odczycie wszystkich plików.</summary>
    private static void BuildCashOperations(State state)
    {
        foreach (var (currency, rows) in state.CashRows)
        {
            BuildCashOperations(rows, currency, state);
        }
    }

    private static void BuildCashOperations(IReadOnlyList<CashRow> rows, string currency, State state)
    {
        var dividends = new List<(DateTime Time, string Ticker, decimal Amount, string Id, string Comment)>();
        var withholding = new List<(DateTime Time, string Ticker, decimal Amount, string Id, decimal? Rate)>();
        var interest = new List<(DateTime Time, decimal Amount, string Id, string Comment)>();
        var interestTax = new List<(DateTime Time, decimal Amount, string Id, string Comment)>();
        var cfd = new List<(DateTime Time, string Id, string PositionId, string InstrumentKey, string Symbol, bool IsResult, decimal Amount)>();
        var trades = new List<Trade>();

        foreach (var row in rows)
        {
            var (type, ticker, id, comment, positionId, category, amount) = (row.Type, row.Ticker, row.Id, row.Comment, row.PositionId, row.Category, row.Amount);
            var time = Local(row.TimeUtc);
            var t = type.ToLowerInvariant();

            ImportedTransaction Cash(TransactionType txType, decimal gross, string? note = null) => new()
            {
                ExternalId = $"xtb:op:{id}",
                Type = txType,
                Date = time,
                CashKey = CashKey(currency),
                GrossAmount = Math.Abs(gross),
                Currency = currency,
                Note = note,
                SourceLabel = type,
            };

            var buy = t.Contains("purchase") || t.Contains("zakup");
            if (buy || t.Contains("stock sell") || t.Contains("stock sale") || t.Contains("sprzedaż"))
            {
                var trade = ParseTrade(comment);
                if (trade is null || ticker.Length == 0)
                {
                    state.Result.Warnings.Add($"{row.FileName}: nie odczytano {(buy ? "zakupu" : "sprzedaży")} ({comment}) - pominięto; saldo gotówki będzie różne o {amount:0.00} {currency}.");
                    continue;
                }

                trades.Add(new Trade(row.TimeUtc, id, buy, ticker, row.Instrument, category, trade.Value.Quantity, trade.Value.Price, amount, positionId, comment));
            }
            else if (t is "dividend" or "dywidenda" || t.StartsWith("divident", StringComparison.Ordinal))
            {
                dividends.Add((time, ticker, amount, id, comment));
                Instrument(state, ticker, row.Instrument, category);
            }
            else if (t.Contains("withholding") || t.Contains("podatek od dywid"))
            {
                withholding.Add((time, ticker, amount, id, WithholdingRate(comment)));
            }
            else if (t.Contains("interest") && t.Contains("tax") || t.Contains("podatek od odsetek"))
            {
                interestTax.Add((time, amount, id, comment));
            }
            else if (t.Contains("interest") || t.Contains("odsetki"))
            {
                interest.Add((time, amount, id, comment));
            }
            else if (t.Contains("transfer") || t.Contains("przelew"))
            {
                state.Transfers.Add(new TransferRow(time, currency, amount, id, comment, type, row.Product));
            }
            else if (IsOption(category, type))
            {
                var parsed = ParseOptionContract(comment) ?? ParseOptionContract(ticker);
                state.OptionCash.Add(new OptionCashOp(currency, row.TimeUtc, id, type, ticker, amount, positionId, comment, parsed?.Contract, parsed?.Ticker));
            }
            else if (t.Contains("close trade") || t.Contains("swap") || t.Contains("rollover") || category.Equals("CFD", StringComparison.OrdinalIgnoreCase))
            {
                if (amount == 0)
                {
                    continue;
                }

                var instrument = Instrument(state, ticker.Length > 0 ? ticker : "CFD", row.Instrument, "CFD");
                cfd.Add((time, id, positionId, instrument.Key, instrument.Symbol, t.Contains("close trade") || t.Contains("profit"), amount));
            }
            else if (amount != 0)
            {
                // Rodzaj operacji ustalą reguły importu (po typie) - tu kwota ze znakiem i komentarz.
                state.Result.Transactions.Add(Cash(amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal, amount,
                    type.Equals("Deposit", StringComparison.OrdinalIgnoreCase) && comment.Length == 0 ? null : comment.Length > 0 ? $"{type}: {comment}" : type) with
                {
                    RuleDriven = true,
                    // Spółka operacji (np. stamp duty zakupu) - koszt doliczany do zakupu tej spółki.
                    RuleInstrument = ticker.Length > 0 ? Instrument(state, ticker, row.Instrument, category) : null,
                    // Wydzielenie rozliczone gotówką jest księgowane osobno dla każdej pozycji - numer pozycji wskazuje partię, której
                    // koszt nabycia wypłata przejmuje (patrz AfterRules).
                    LotKey = IsSpinOff(type) ? LotKey(positionId) : null,
                    // Koszt zakupu (stamp duty) XTB księguje dzień po transakcji - jej dzień jest w komentarzu („… adj TSCO.UK 20240305”).
                    CostDate = AdjustmentDateRegex().Match(comment) is { Success: true } adj
                               && DateOnly.TryParseExact(adj.Groups["day"].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var costDay) ? costDay : null,
                });
            }
        }

        AddCfdResults(cfd, currency, state);
        AddTrades(trades, currency, state);

        // Korekta dywidendy (kwota ujemna) znosi wcześniejszą wypłatę tej samej kwoty; bez pary - zmniejsza gotówkę.
        foreach (var reversal in dividends.Where(d => d.Amount < 0).ToList())
        {
            var original = dividends.Where(d => d.Amount > 0 && d.Ticker.Equals(reversal.Ticker, StringComparison.OrdinalIgnoreCase)
                    && Math.Abs(d.Amount + reversal.Amount) <= 0.01m)
                .OrderBy(d => Math.Abs((d.Time - reversal.Time).TotalSeconds)).Cast<(DateTime Time, string Ticker, decimal Amount, string Id, string Comment)?>().FirstOrDefault();
            dividends.Remove(reversal);
            if (original is { } o)
            {
                dividends.Remove(o);
                state.Result.Transactions.Add(Cancellation(currency, o.Time > reversal.Time ? o.Time : reversal.Time, o.Amount,
                    [new ImportedPart($"xtb:op:{o.Id}", o.Amount, false), new ImportedPart($"xtb:op:{reversal.Id}", reversal.Amount, false)],
                    $"Dywidenda {o.Ticker} z {o.Time:yyyy-MM-dd} anulowana korektą XTB: {reversal.Comment}"));
                continue;
            }

            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{reversal.Id}",
                Type = TransactionType.Withdrawal,
                Date = reversal.Time,
                CashKey = CashKey(currency),
                GrossAmount = -reversal.Amount,
                Currency = currency,
                Note = $"Korekta dywidendy {reversal.Ticker}: {reversal.Comment}",
            });
            state.Result.Warnings.Add($"Korekta dywidendy {reversal.Ticker} ({reversal.Time:yyyy-MM-dd}, {reversal.Amount:0.00} {currency}) bez wypłaty do pary - " +
                                      "zapisana jako wypłata środków, zweryfikuj ręcznie.");
        }

        // Dywidenda + podatek u źródła (pobrany - kwota ujemna): ten sam ticker, do 3 dni. XTB księguje dywidendę osobno dla każdej pozycji,
        // więc tego samego dnia jest kilka par - najpierw podatek zgodny ze stawką z komentarza („WHT 15%”) dla kwoty tej dywidendy,
        // potem najbliższy w czasie. Zwroty podatku zostają osobno.
        foreach (var d in dividends)
        {
            var match = withholding.Where(w => w.Amount < 0 && w.Ticker.Equals(d.Ticker, StringComparison.OrdinalIgnoreCase) && Math.Abs((w.Time - d.Time).TotalDays) <= 3)
                .OrderBy(w => w.Rate is { } rate && Math.Abs(d.Amount * rate + w.Amount) <= 0.011m ? 0 : 1)
                .ThenBy(w => Math.Abs((w.Time - d.Time).TotalSeconds)).Cast<(DateTime, string, decimal, string, decimal?)?>().FirstOrDefault();
            if (match is { } m)
            {
                withholding.Remove(m);
            }

            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{d.Id}",
                Type = TransactionType.Dividend,
                Date = d.Time,
                CashKey = CashKey(currency),
                InstrumentKey = state.Instruments.ContainsKey(d.Ticker) ? d.Ticker : null,
                GrossAmount = d.Amount,
                Tax = match is { } mm ? Math.Max(0, -mm.Item3) : 0,
                Currency = currency,
                Note = d.Comment,
            });
        }

        // Podatek bez dywidendy w oknie i zwroty - ze spółką: PIT-38 przypisze je do jej wypłaty albo ostrzeże. Spółka znana tylko
        // z arkuszy pozycji (dywidenda sprzed okresu raportu) dochodzi po ich odczycie - AssignTaxInstruments.
        foreach (var w in withholding)
        {
            if (w.Ticker.Length > 0 && !state.Instruments.ContainsKey(w.Ticker))
            {
                state.TaxTickers[$"xtb:op:{w.Id}"] = w.Ticker;
            }

            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{w.Id}",
                Type = w.Amount < 0 ? TransactionType.Tax : TransactionType.TaxRefund,
                Date = w.Time,
                CashKey = CashKey(currency),
                InstrumentKey = state.Instruments.ContainsKey(w.Ticker) ? w.Ticker : null,
                GrossAmount = Math.Abs(w.Amount),
                Currency = currency,
                Note = $"Podatek u źródła {w.Ticker}",
            });
        }

        // Odsetki od wolnych środków + podatek: dopasowanie po miesiącu w komentarzu (lub najbliższy termin).
        foreach (var i in interest)
        {
            var month = MonthRegex().Match(i.Comment).Value;
            var match = interestTax.Where(x => x.Amount < 0 && (month.Length > 0 ? MonthRegex().Match(x.Comment).Value == month : Math.Abs((x.Time - i.Time).TotalDays) <= 3))
                .Cast<(DateTime, decimal, string, string)?>().FirstOrDefault();
            if (match is { } m)
            {
                interestTax.Remove(m);
            }

            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{i.Id}",
                Type = i.Amount >= 0 ? TransactionType.Interest : TransactionType.Fee,
                Date = i.Time,
                CashKey = CashKey(currency),
                GrossAmount = Math.Abs(i.Amount),
                Tax = match is { } mm ? Math.Max(0, -mm.Item2) : 0,
                Currency = currency,
                Note = i.Comment,
            });
        }

        foreach (var x in interestTax)
        {
            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{x.Id}",
                Type = x.Amount < 0 ? TransactionType.Tax : TransactionType.TaxRefund,
                Date = x.Time,
                CashKey = CashKey(currency),
                GrossAmount = Math.Abs(x.Amount),
                Currency = currency,
                Note = x.Comment,
            });
        }
    }

    /// <summary>
    /// CFD: wynik zamknięcia pozycji i jej koszty (swap, rollover, prowizja) jako jedna operacja - kwota = wynik, opłaty = koszty,
    /// czyli przychód i koszt w PIT-38 jak w PIT-8C. Koszty pozycji jeszcze otwartej (bez zamknięcia w raporcie) i dodatnie swapy
    /// pozostają osobnymi operacjami. Operacja scalona niesie identyfikatory wszystkich wierszy (Parts) - import pomija te już zapisane.
    /// Każda operacja niesie numer pozycji (<see cref="ImportedTransaction.LotKey"/>), a wynik - oznaczenie zamknięcia: w podatkach koszty
    /// i swapy pozycji liczą się w dniu jej zamknięcia, także gdy zamknięcie przychodzi w raporcie za następny rok (FifoEngine).
    /// </summary>
    private static void AddCfdResults(List<(DateTime Time, string Id, string PositionId, string InstrumentKey, string Symbol, bool IsResult, decimal Amount)> rows,
        string currency, State state)
    {
        ImportedTransaction Single((DateTime Time, string Id, string PositionId, string InstrumentKey, string Symbol, bool IsResult, decimal Amount) r, string what) => new()
        {
            ExternalId = $"xtb:op:{r.Id}",
            Type = r.Amount > 0 ? TransactionType.DerivativeGain : TransactionType.DerivativeLoss,
            Date = r.Time,
            CashKey = CashKey(currency),
            InstrumentKey = r.InstrumentKey,
            GrossAmount = Math.Abs(r.Amount),
            Currency = currency,
            Note = $"{what} CFD {r.Symbol}" + (r.PositionId.Length > 0 ? $" (pozycja {r.PositionId})" : string.Empty),
            LotKey = LotKey(r.PositionId),
        };

        foreach (var position in rows.GroupBy(r => r.PositionId.Length > 0 ? r.PositionId : r.Id))
        {
            var results = position.Where(r => r.IsResult).OrderBy(r => r.Time).ToList();
            var costs = position.Where(r => !r.IsResult).ToList();
            if (results.Count == 0)
            {
                state.Result.Transactions.AddRange(costs.Select(c => Single(c, c.Amount > 0 ? "Swap dodatni" : "Swap / koszt")));
                continue;
            }

            var result = results.Sum(r => r.Amount);
            var fee = -costs.Where(c => c.Amount < 0).Sum(c => c.Amount);
            if (result == 0 && fee == 0)
            {
                // Pozycja zamknięta bez wyniku i kosztów: nie powstaje operacja zamknięcia, więc dodatnie swapy zostają przy własnym dniu
                // (bez numeru pozycji - inaczej czekałyby w podatkach na zamknięcie, którego nie ma).
                state.Result.Transactions.AddRange(costs.Where(c => c.Amount > 0).Select(c => Single(c, "Swap dodatni") with { LotKey = null }));
                continue;
            }

            state.Result.Transactions.AddRange(costs.Where(c => c.Amount > 0).Select(c => Single(c, "Swap dodatni")));
            // Identyfikatory wszystkich scalonych wierszy - nakładający się raport nie zdubluje swapów ani częściowych zamknięć,
            // które wcześniejszy import zapisał osobno (pozycja była jeszcze otwarta).
            var parts = results.Select(r => new ImportedPart($"xtb:op:{r.Id}", r.Amount, false))
                .Concat(costs.Where(c => c.Amount < 0).OrderBy(c => c.Time).Select(c => new ImportedPart($"xtb:op:{c.Id}", c.Amount, true)))
                .ToList();
            var partIds = ImportedTransaction.CombineIds(parts.Select(p => p.ExternalId));
            var last = results[^1];
            var pl = CultureInfo.GetCultureInfo("pl-PL");
            var note = $"Wynik CFD {last.Symbol}" + (last.PositionId.Length > 0 ? $" (pozycja {last.PositionId})" : string.Empty)
                       + $": {result.ToString("+0.00;-0.00", pl)} {currency}" + (fee > 0 ? $", swap/koszty -{fee.ToString("0.00", pl)} {currency}" : string.Empty);
            state.Result.Transactions.Add(result == 0
                ? Single(last with { Amount = -fee }, "Swap / koszt") with
                {
                    Note = note, ExternalId = partIds, Parts = parts, PositionEffect = PositionEffect.Close, // bez wyniku - same koszty
                }
                : new ImportedTransaction
                {
                    ExternalId = partIds,
                    Parts = parts,
                    Type = result > 0 ? TransactionType.DerivativeGain : TransactionType.DerivativeLoss,
                    Date = last.Time,
                    CashKey = CashKey(currency),
                    InstrumentKey = last.InstrumentKey,
                    GrossAmount = Math.Abs(result),
                    Fee = fee,
                    Currency = currency,
                    Note = note,
                    LotKey = LotKey(last.PositionId),
                    PositionEffect = PositionEffect.Close,
                });
        }
    }

    /// <summary>
    /// Zakupy i sprzedaże z operacji gotówkowych - każda operacja (także część zlecenia, np. „OPEN BUY 16/20”) osobno.
    /// Korekta (zakup z kwotą dodatnią, sprzedaż z ujemną) znosi operację, którą odwraca; bez pary - zmienia tylko gotówkę.
    /// </summary>
    private static void AddTrades(List<Trade> trades, string currency, State state)
    {
        foreach (var reversal in trades.Where(t => t.Buy ? t.Amount > 0 : t.Amount < 0).ToList())
        {
            var original = trades.Where(t => t != reversal && t.Buy == reversal.Buy && t.Ticker.Equals(reversal.Ticker, StringComparison.OrdinalIgnoreCase)
                    && t.Quantity == reversal.Quantity && t.Price == reversal.Price && Math.Sign(t.Amount) == -Math.Sign(reversal.Amount)
                    && Math.Abs(t.Amount + reversal.Amount) <= 0.01m)
                .OrderBy(t => Math.Abs((t.TimeUtc - reversal.TimeUtc).TotalSeconds)).FirstOrDefault();
            trades.Remove(reversal);
            if (original is not null)
            {
                trades.Remove(original);
                // Zakup z numerem pozycji mógł być zapisany z identyfikatorem pozycji (pierwsza część zlecenia).
                List<ImportedPart> parts = [new($"xtb:op:{original.Id}", original.Amount, false), new($"xtb:op:{reversal.Id}", reversal.Amount, false)];
                if (original.Buy && original.PositionId.Length > 0)
                {
                    parts.Add(new ImportedPart($"xtb:pos:{original.PositionId}", 0, false));
                }

                state.Result.Transactions.Add(Cancellation(currency, Local(original.TimeUtc > reversal.TimeUtc ? original.TimeUtc : reversal.TimeUtc),
                    Math.Abs(original.Amount), parts, $"{(original.Buy ? "Zakup" : "Sprzedaż")} {original.Ticker} „{original.Comment}” anulowany korektą XTB"));
                state.Result.Warnings.Add($"{reversal.Ticker}: {(reversal.Buy ? "zakup" : "sprzedaż")} „{reversal.Comment}” z {Local(original.TimeUtc):yyyy-MM-dd} anulowany korektą XTB - pominięto obie operacje.");
                continue;
            }

            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{reversal.Id}",
                Type = reversal.Amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                Date = Local(reversal.TimeUtc),
                CashKey = CashKey(currency),
                GrossAmount = Math.Abs(reversal.Amount),
                Currency = currency,
                Note = $"Korekta transakcji XTB {reversal.Ticker}: {reversal.Comment}",
            });
            state.Result.Warnings.Add($"{reversal.Ticker}: korekta „{reversal.Comment}” ({Local(reversal.TimeUtc):yyyy-MM-dd}, {reversal.Amount:0.00} {currency}) " +
                                      "bez operacji do pary - zapisana jako zmiana gotówki, bez zmiany liczby akcji.");
        }

        foreach (var t in trades)
        {
            state.CashTrades.Add((currency, t));
            var instrument = Instrument(state, t.Ticker, t.Name, t.Category);
            var gross = Math.Abs(t.Amount);
            // Pierwsza część zakupu niesie też identyfikator pozycji - partia z arkusza pozycji późniejszego raportu nie zdubluje zakupu.
            var tag = t.Buy && t.PositionId.Length > 0 && state.TaggedPositions.Add($"{currency}:{t.PositionId}");
            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = tag ? ImportedTransaction.CombineIds($"xtb:op:{t.Id}", $"xtb:pos:{t.PositionId}") : $"xtb:op:{t.Id}",
                // Numer pozycji przy każdej części zakupu i przy sprzedaży - sprzedaż zdejmuje pozycję zamkniętą w XTB, także wybraną zamiast najstarszej.
                LotKey = LotKey(t.PositionId),
                Type = t.Buy ? TransactionType.Buy : TransactionType.Sell,
                Date = Local(t.TimeUtc),
                CashKey = CashKey(currency),
                SecuritiesKey = SecKey(currency),
                InstrumentKey = instrument.Key,
                Quantity = t.Quantity,
                Price = t.Price,
                PriceCurrency = instrument.Currency,
                FxRate = Fx(gross, t.Quantity, t.Price),
                GrossAmount = gross,
                Currency = currency,
            });
        }
    }

    /// <summary>Pozycje zamknięte w okresie raportu (do odtworzenia partii kupionych przed okresem).</summary>
    private static void CollectClosedPositions(IReadOnlyList<string[]> rows, string currency, State state)
    {
        var header = FindHeader(rows, "Instrument");
        if (header < 0)
        {
            return;
        }

        var h = rows[header];
        int cInstrument = Col(h, "Instrument"), cTicker = Col(h, "Ticker"), cCategory = Col(h, "Category", "Kategoria"), cType = Col(h, "Type", "Typ"),
            cVolume = Col(h, "Volume", "Wolumen"), cOpenPrice = Col(h, "Open Price", "Cena otwarcia"), cOpenTime = Col(h, "Open Time (UTC)", "Czas otwarcia (UTC)"),
            cClosePrice = Col(h, "Close Price", "Cena zamknięcia"), cCloseTime = Col(h, "Close Time (UTC)", "Czas zamknięcia (UTC)"),
            cPurchase = Col(h, "Purchase Value", "Wartość zakupu"), cSale = Col(h, "Sale Value", "Wartość sprzedaży"), cPosition = Col(h, "Position ID", "ID pozycji"),
            cProfit = Col(h, "Profit/Loss", "Zysk/Strata"), cGrossProfit = Col(h, "Gross Profit", "Zysk brutto"),
            cCloseOrigin = Col(h, "Close Origin", "Źródło zamknięcia"), cComment = Col(h, "Comment", "Komentarz");

        foreach (var row in rows.Skip(header + 1))
        {
            var category = At(row, cCategory).Trim();
            var positionId = PositionId(state, At(row, cPosition));
            var ticker = At(row, cTicker).Trim();
            var type = At(row, cType).Trim();
            if (ticker.Length == 0 || positionId.Length == 0 || category.Equals("CFD", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var volume = CsvTools.Num(At(row, cVolume));
            if (volume <= 0 || XlsxReader.FromSerial(At(row, cOpenTime)) is not { } openTime || XlsxReader.FromSerial(At(row, cCloseTime)) is not { } closeTime)
            {
                continue;
            }

            if (IsOption(category))
            {
                var isBuy = type.Equals("BUY", StringComparison.OrdinalIgnoreCase);
                if (isBuy || type.Equals("SELL", StringComparison.OrdinalIgnoreCase))
                {
                    // „Profit/Loss” jest wynikiem po kosztach pozycji (prowizja, swap) - koszt nabycia liczy się z wyniku przed nimi.
                    state.OptionClosed.Add(new OptionClosedRow(currency, ticker, positionId, isBuy, volume,
                        CsvTools.Num(At(row, cOpenPrice)), openTime, CsvTools.Num(At(row, cClosePrice)), closeTime,
                        CsvTools.Number(At(row, cGrossProfit)) ?? CsvTools.Num(At(row, cProfit)), At(row, cCloseOrigin).Trim(), At(row, cComment).Trim(),
                        state.FileIndex));
                }

                continue;
            }

            if (!type.Equals("BUY", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            state.Closed.Add(new ClosedRow(currency, ticker, At(row, cInstrument), positionId, volume, CsvTools.Num(At(row, cOpenPrice)), openTime,
                CsvTools.Num(At(row, cClosePrice)), closeTime, CsvTools.Number(At(row, cPurchase)), CsvTools.Number(At(row, cSale)), state.FileIndex, category));
        }
    }

    /// <summary>Otwarte pozycje z chwili wygenerowania raportu - zostaje arkusz najnowszego raportu rachunku.</summary>
    private static void CollectOpenPositions(IReadOnlyList<string[]> rows, string currency, State state)
    {
        var header = rows.Select((r, i) => (r, i)).Where(x => Col(x.r, "Instrument/Position", "Instrument/Pozycja") >= 0).Select(x => x.i).DefaultIfEmpty(-1).Last();
        if (header < 0)
        {
            return;
        }

        var h = rows[header];
        int cPosition = Col(h, "Instrument/Position", "Instrument/Pozycja"), cTicker = Col(h, "Ticker"), cType = Col(h, "Type", "Typ"),
            cVolume = Col(h, "Volume", "Wolumen"), cValue = Col(h, "Value", "Wartość"), cOpenPrice = Col(h, "Open price", "Cena otwarcia"),
            cOpenTime = Col(h, "Open time (UTC)", "Czas otwarcia (UTC)"), cGross = Col(h, "Gross Profit", "Zysk brutto"), cCategory = Col(h, "Category", "Kategoria");

        var names = new Dictionary<string, (string Name, string Category)>(StringComparer.OrdinalIgnoreCase);
        var open = new List<OpenRow>();
        var optionOpen = new List<OptionOpenRow>();
        // Kategoria z wiersza podsumowania waloru obowiązuje pozycje tego waloru (opcje mają ten sam ticker co akcje waloru bazowego,
        // więc sam ticker nie wystarcza); pozycja innego waloru bez własnego podsumowania jej nie dziedziczy.
        var (currentTicker, currentCategory) = (string.Empty, string.Empty);
        foreach (var row in rows.Skip(header + 1))
        {
            var ticker = At(row, cTicker).Trim();
            var type = At(row, cType).Trim();
            var position = At(row, cPosition).Trim();
            if (ticker.Length == 0)
            {
                continue;
            }

            if (type.Length == 0)
            {
                (currentTicker, currentCategory) = (ticker, At(row, cCategory).Trim());
                if (!IsOption(currentCategory) && !currentCategory.Equals("CFD", StringComparison.OrdinalIgnoreCase))
                {
                    names[ticker] = (position, currentCategory); // wiersz podsumowania instrumentu (nazwa)
                }

                continue;
            }

            var volume = CsvTools.Num(At(row, cVolume));
            if (volume <= 0 || XlsxReader.FromSerial(At(row, cOpenTime)) is not { } openTime)
            {
                continue;
            }

            var rowCategory = At(row, cCategory).Trim() is { Length: > 0 } rc ? rc
                : ticker.Equals(currentTicker, StringComparison.OrdinalIgnoreCase) ? currentCategory
                : names.TryGetValue(ticker, out var known) ? known.Category
                : string.Empty;
            if (IsOption(rowCategory))
            {
                var isBuy = type.Equals("BUY", StringComparison.OrdinalIgnoreCase);
                if (isBuy || type.Equals("SELL", StringComparison.OrdinalIgnoreCase))
                {
                    var optOpenPrice = CsvTools.Num(At(row, cOpenPrice));
                    var optCost = CsvTools.Number(At(row, cValue)) is { } ov && CsvTools.Number(At(row, cGross)) is { } og
                        ? ov - og
                        : volume * OptionContract.DefaultMultiplier * optOpenPrice;
                    optionOpen.Add(new OptionOpenRow(ticker, PositionId(state, position), isBuy, volume, optOpenPrice, openTime, optCost));
                }

                continue;
            }

            if (!type.Equals("BUY", StringComparison.OrdinalIgnoreCase)
                || rowCategory.Equals("CFD", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var openPrice = CsvTools.Num(At(row, cOpenPrice));
            var cost = CsvTools.Number(At(row, cValue)) is { } v && CsvTools.Number(At(row, cGross)) is { } g ? v - g : volume * openPrice;
            open.Add(new OpenRow(ticker, PositionId(state, position), volume, openPrice, openTime, cost));
        }

        var generated = XlsxReader.FromSerial(Value(rows, "Data as of report generated", "Dane na moment wygenerowania raportu"));
        if (!state.Open.TryGetValue(currency, out var current) || (generated ?? DateTime.MinValue) >= (current.GeneratedUtc ?? DateTime.MinValue))
        {
            state.Open[currency] = new OpenSnapshot(generated, open, names);
            state.OptionOpen[currency] = (generated, optionOpen);
        }
    }

    /// <summary>
    /// Partie kupione przed okresem objętym operacjami gotówkowymi (wszystkich wczytanych raportów): z arkuszy Closed Positions
    /// i Open Positions, jedna partia na pozycję (wolumen sprzed okresu = zamknięte w okresie + otwarte) - bez przepływu gotówki.
    /// Zakupów i sprzedaży z okresu raportów nie odtwarzamy: są w operacjach gotówkowych.
    /// </summary>
    private static void ReconstructPositions(State state)
    {
        foreach (var currency in state.Currencies)
        {
            var coverage = state.Coverage.GetValueOrDefault(currency) ?? [];
            bool Covered(DateTime utc) => coverage.Any(c => utc >= c.From && utc <= c.To);
            var cashTrades = state.CashTrades.Where(c => c.Currency == currency).Select(c => c.Trade).ToList();
            // Operacja gotówkowa tej pozycji: ten sam numer pozycji albo ten sam papier z czasem w granicach 5 minut.
            bool Same(Trade t, string ticker, string positionId, DateTime utc) => t.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase)
                && (positionId.Length > 0 && t.PositionId == positionId || Math.Abs((t.TimeUtc - utc).TotalMinutes) <= 5);
            // Powtórzenia z nakładających się raportów - raz; równe części jednego zlecenia zamknięte w tej samej sekundzie są w pliku osobnymi
            // wierszami, więc liczy się ich krotność z pliku, w którym jest ich najwięcej.
            var closed = state.Closed.Where(c => c.Currency == currency)
                .GroupBy(c => (c.PositionId, c.Volume, c.CloseTimeUtc))
                .SelectMany(g => g.GroupBy(c => c.File).MaxBy(f => f.Count())!)
                .ToList();
            var snapshot = state.Open.GetValueOrDefault(currency);
            var open = snapshot?.Rows ?? [];
            var lots = 0;
            foreach (var positionId in closed.Select(c => c.PositionId).Concat(open.Select(o => o.PositionId)).Distinct())
            {
                var parts = closed.Where(c => c.PositionId == positionId).ToList();
                var still = open.Where(o => o.PositionId == positionId).ToList();
                var openTime = parts.Select(c => c.OpenTimeUtc).Concat(still.Select(o => o.OpenTimeUtc)).Min();
                var ticker = parts.Select(c => c.Ticker).Concat(still.Select(o => o.Ticker)).First();
                if (Covered(openTime) && cashTrades.Any(t => t.Buy && Same(t, ticker, positionId, openTime)))
                {
                    continue; // zakup jest w operacjach gotówkowych
                }

                var name = parts.Select(c => c.Name).FirstOrDefault() ?? (snapshot!.Names.TryGetValue(ticker, out var n) ? n.Name : ticker);
                var category = snapshot is not null && snapshot.Names.TryGetValue(ticker, out var info) ? info.Category : "STOCK";
                var instrument = Instrument(state, ticker, name, category);
                var volume = parts.Sum(c => c.Volume) + still.Sum(o => o.Volume);
                var cost = parts.Sum(c => c.PurchaseValue ?? c.Volume * c.OpenPrice) + still.Sum(o => o.Cost);
                var price = parts.Select(c => c.OpenPrice).Concat(still.Select(o => o.OpenPrice)).First();
                state.Result.Transactions.Add(Delivery(positionId, instrument, currency, Local(openTime), volume, price, cost));
                lots++;
            }

            // Arkusz Open Positions pokazuje stan z chwili wygenerowania raportu: sprzedaży po końcu okresu operacji w nim nie ma.
            if (lots > 0 && snapshot?.GeneratedUtc is { } generated && coverage.Count > 0 && (generated - coverage.Max(c => c.To)).TotalDays > 3)
            {
                state.Result.Warnings.Add($"XTB {currency}: arkusz Open Positions jest z {generated:yyyy-MM-dd}, a operacje kończą się {coverage.Max(c => c.To):yyyy-MM-dd} - " +
                                          "wolumen partii kupionych przed okresem może być zaniżony o sprzedaże po końcu okresu. Wczytaj razem raporty za kolejne okresy.");
            }

            // Sprzedaż bez operacji gotówkowej (np. poza okresem arkusza Cash Operations) - z arkusza Closed Positions.
            var sells = cashTrades.Where(t => !t.Buy).ToList();
            var closeIds = new RowIds();
            foreach (var c in closed)
            {
                var sale = sells.FirstOrDefault(t => t.Quantity == c.Volume && Same(t, c.Ticker, c.PositionId, c.CloseTimeUtc));
                if (sale is not null)
                {
                    sells.Remove(sale);
                    continue;
                }

                var instrument = Instrument(state, c.Ticker, c.Name, "STOCK");
                var proceeds = c.SaleValue ?? c.Volume * c.ClosePrice;
                state.Result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = closeIds.Next($"xtb:close:{c.PositionId}:{c.CloseTimeUtc:yyyyMMddHHmmss}"),
                    LotKey = LotKey(c.PositionId),
                    Type = TransactionType.Sell,
                    Date = Local(c.CloseTimeUtc),
                    CashKey = CashKey(currency),
                    SecuritiesKey = SecKey(currency),
                    InstrumentKey = instrument.Key,
                    Quantity = c.Volume,
                    Price = c.ClosePrice,
                    PriceCurrency = instrument.Currency,
                    FxRate = Fx(proceeds, c.Volume, c.ClosePrice),
                    GrossAmount = proceeds,
                    Currency = currency,
                    Note = "Sprzedaż z arkusza Closed Positions",
                });
            }
        }
    }

    /// <summary>
    /// Opcje z XTB: w arkuszu Cash Operations są przepływy gotówki („Option BTO raw premium”, „Option STC …”, ewentualne prowizje) z opisem
    /// kontraktu w komentarzu („option_instrument: AAPL.US_270115_C_200”), ale bez wolumenu i numeru pozycji; w Closed Positions i Open Positions
    /// jest wolumen (w kontraktach - także ułamkowych, np. 0,02 × 100 = 2 akcje), cena, numer pozycji i zamknięcie (także wygaśnięcie bez wartości
    /// o cenie 0 bez wiersza w Cash Operations), ale tylko ticker waloru bazowego. Obie strony łączymy po numerze pozycji albo czasie i kwocie.
    /// Zamknięcie pozycji, której opisu kontraktu nie ma w wczytanych raportach (otwarta w okresie wcześniejszego raportu, wygasła bez operacji
    /// gotówkowej), dostaje walor przy zapisie - z otwarcia tej pozycji zapisanego wcześniej (<see cref="ImportedTransaction.InstrumentFromLot"/>).
    /// Sprawdzone na prawdziwym raporcie: zakup opcji i jej wygaśnięcie; reszta (sprzedaż przed terminem, wystawienie, rozliczenie wykonania)
    /// według nazw operacji - stąd ostrzeżenie „w próbach”.
    /// </summary>
    private static void AddOptionTransactions(State state)
    {
        var before = state.Result.Transactions.Count;
        foreach (var currency in state.Currencies)
        {
            var cashOps = state.OptionCash.Where(o => o.Currency == currency).OrderBy(o => o.TimeUtc).ToList();
            var closed = state.OptionClosed.Where(c => c.Currency == currency)
                .GroupBy(c => (c.PositionId, c.Volume, c.CloseTimeUtc))
                .SelectMany(g => g.GroupBy(c => c.File).MaxBy(f => f.Count())!)
                .ToList();
            var open = state.OptionOpen.GetValueOrDefault(currency).Rows ?? [];
            if (cashOps.Count == 0 && closed.Count == 0 && open.Count == 0)
            {
                continue;
            }

            var feeOps = cashOps.Where(o => IsOptionFee(o.Type)).ToList();
            var openOps = cashOps.Where(o => !IsOptionFee(o.Type) && OptionOpenSide(o.Type) is not null).ToList();
            var closeOps = cashOps.Where(o => !IsOptionFee(o.Type) && OptionOpenSide(o.Type) is null && IsOptionClose(o.Type)).ToList();
            var otherOps = cashOps.Where(o => !feeOps.Contains(o) && !openOps.Contains(o) && !closeOps.Contains(o)).ToList();
            var closeIds = new RowIds();

            // Prowizja operacji: zaksięgowana w ciągu kilku sekund od niej; gdy oba wiersze mają numer pozycji - tej pozycji, inaczej tego
            // kontraktu (albo waloru bazowego). Sam numer pozycji nie wystarcza - prowizja zamknięcia trafiłaby do otwarcia.
            List<OptionCashOp> TakeFees(OptionContract? contract, string ticker, string positionId, DateTime timeUtc)
            {
                var matched = feeOps.Where(f => f.Amount < 0 && Math.Abs((f.TimeUtc - timeUtc).TotalSeconds) <= 10
                    && (f.PositionId.Length > 0 && positionId.Length > 0 ? f.PositionId == positionId
                        : f.Contract is not null && contract is not null ? f.Contract == contract
                        : f.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase))).ToList();
                foreach (var f in matched)
                {
                    feeOps.Remove(f);
                }

                return matched;
            }

            foreach (var positionId in closed.Select(c => c.PositionId).Concat(open.Select(o => o.PositionId)).Distinct())
            {
                var parts = closed.Where(c => c.PositionId == positionId).OrderBy(c => c.CloseTimeUtc).ToList();
                var still = open.Where(o => o.PositionId == positionId).ToList();
                var isBuy = parts.Count > 0 ? parts[0].IsBuy : still[0].IsBuy;
                var ticker = parts.Count > 0 ? parts[0].Ticker : still[0].Ticker;
                var openTime = parts.Select(c => c.OpenTimeUtc).Concat(still.Select(o => o.OpenTimeUtc)).Min();
                var openPrice = parts.Select(c => c.OpenPrice).Concat(still.Select(o => o.OpenPrice)).First();
                var totalVolume = parts.Sum(c => c.Volume) + still.Sum(o => o.Volume);
                var totalShares = totalVolume * OptionContract.DefaultMultiplier;

                // Operacja otwarcia zostaje na liście, dopóki pozycja nie zostanie z nią zapisana - pominięta pozycja nie zabiera jej po cichu.
                var openCash = openOps
                    .Where(o => OptionOpenSide(o.Type) == isBuy
                        && (o.PositionId == positionId
                            || o.Ticker.Equals(ticker, StringComparison.OrdinalIgnoreCase) && Math.Abs((o.TimeUtc - openTime).TotalMinutes) <= 2))
                    .OrderBy(o => o.PositionId == positionId ? 0 : 1)
                    .ThenBy(o => Math.Abs(Math.Abs(o.Amount) - totalShares * openPrice))
                    .ThenBy(o => Math.Abs((o.TimeUtc - openTime).TotalSeconds))
                    .FirstOrDefault();

                // Operacje zamknięcia części po kolei - po indeksie części: dwie równe części zamknięte w tej samej sekundzie to identyczne
                // wiersze arkusza (rekordy równe co do wartości), a każda ma własną operację gotówkową.
                var closeCash = new OptionCashOp?[parts.Count];
                for (var i = 0; i < parts.Count; i++)
                {
                    var c = parts[i];
                    var expectedCash = c.Volume * OptionContract.DefaultMultiplier * c.ClosePrice;
                    closeCash[i] = closeOps
                        .Where(o => (o.PositionId == positionId
                                || o.Ticker.Equals(c.Ticker, StringComparison.OrdinalIgnoreCase) && Math.Abs((o.TimeUtc - c.CloseTimeUtc).TotalMinutes) <= 2)
                            && (openCash?.Contract is null || o.Contract is null || o.Contract == openCash.Contract))
                        .OrderBy(o => o.PositionId == positionId ? 0 : 1)
                        .ThenBy(o => Math.Abs(Math.Abs(o.Amount) - expectedCash))
                        .ThenBy(o => Math.Abs((o.TimeUtc - c.CloseTimeUtc).TotalSeconds))
                        .FirstOrDefault();
                    if (closeCash[i] is { } taken)
                    {
                        closeOps.Remove(taken);
                    }
                }

                var parsedFromPos = parts.Select(c => ParseOptionContract(c.Comment) ?? ParseOptionContract(c.Ticker))
                    .Concat(still.Select(o => ParseOptionContract(o.Ticker)))
                    .FirstOrDefault(p => p is not null);
                var contract = openCash?.Contract ?? closeCash.Select(o => o?.Contract).FirstOrDefault(c => c is not null) ?? parsedFromPos?.Contract;
                var optionTicker = openCash?.OptionTicker ?? closeCash.Select(o => o?.OptionTicker).FirstOrDefault(t => t is not null) ?? parsedFromPos?.Ticker ?? ticker;

                // Zamknięcie / wygaśnięcie części pozycji; bez waloru z pliku - z walorem z zapisanego otwarcia tej pozycji.
                void AddCloses(ImportedInstrument? instrument)
                {
                    var sameCurrency = instrument is not null && instrument.Currency.Equals(currency, StringComparison.OrdinalIgnoreCase);
                    for (var i = 0; i < parts.Count; i++)
                    {
                        var c = parts[i];
                        var cash = closeCash[i];
                        var qty = c.Volume * (contract?.Multiplier ?? OptionContract.DefaultMultiplier);
                        var closeFees = cash is not null ? TakeFees(contract, c.Ticker, positionId, cash.TimeUtc) : [];
                        var gross = cash is not null ? Math.Abs(cash.Amount) : c.ClosePrice == 0 ? 0m : Math.Round(qty * c.ClosePrice, 2);
                        var effect = c.ClosePrice == 0 && gross == 0 ? PositionEffect.Expiry
                            : c.Comment.Contains("Exercise", StringComparison.OrdinalIgnoreCase) && c.CloseOrigin.Equals("Manager", StringComparison.OrdinalIgnoreCase)
                                ? (isBuy ? PositionEffect.Exercise : PositionEffect.Assignment)
                                : PositionEffect.Close;
                        var what = effect switch
                        {
                            PositionEffect.Expiry => $"Wygaśnięcie opcji ({OptionContracts(c.Volume)})",
                            PositionEffect.Exercise => $"Wykonanie / rozliczenie opcji ({OptionContracts(c.Volume)})",
                            PositionEffect.Assignment => $"Przydzielenie / rozliczenie opcji ({OptionContracts(c.Volume)})",
                            _ => OptionContracts(c.Volume),
                        };
                        state.Result.Transactions.Add(new ImportedTransaction
                        {
                            ExternalId = cash is not null
                                ? ImportedTransaction.CombineIds(closeFees.Select(f => $"xtb:op:{f.Id}").Prepend($"xtb:op:{cash.Id}"))
                                : closeIds.Next($"xtb:close:{c.PositionId}:{c.CloseTimeUtc:yyyyMMddHHmmss}"),
                            LotKey = LotKey(c.PositionId),
                            Type = isBuy ? TransactionType.Sell : TransactionType.Buy,
                            Date = Local(cash?.TimeUtc ?? c.CloseTimeUtc),
                            CashKey = CashKey(currency),
                            SecuritiesKey = SecKey(currency),
                            InstrumentKey = instrument?.Key,
                            InstrumentFromLot = instrument is null,
                            Quantity = qty,
                            Price = c.ClosePrice,
                            PriceCurrency = instrument?.Currency,
                            FxRate = instrument is null || sameCurrency || c.ClosePrice == 0 ? 1m : Fx(gross, qty, c.ClosePrice),
                            GrossAmount = gross,
                            Fee = closeFees.Sum(f => -f.Amount),
                            Currency = currency,
                            PositionEffect = effect,
                            Note = instrument is null ? $"{what} - {c.Ticker}, pozycja {positionId}" : what,
                        });
                    }
                }

                // Bez opisu kontraktu w raporcie (opcja otwarta w okresie wcześniejszego raportu i wygasła bez operacji gotówkowej) i przy pozycji
                // wystawionej bez operacji wystawienia w raporcie nie odtwarzamy otwarcia: zamknięcia dostają walor z otwarcia zapisanego wcześniej.
                // Stan pozycji wystawionej z arkusza (wartość, zysk) nie był sprawdzony na prawdziwym raporcie.
                if (contract is null || !isBuy && openCash is null)
                {
                    AddCloses(null);
                    if (still.Count > 0)
                    {
                        state.Result.Warnings.Add($"XTB {currency} {ticker}: otwarta pozycja opcyjna {positionId} (otwarcie {Local(openTime):yyyy-MM-dd}) nie ma w tym raporcie " +
                                                  "operacji otwarcia z opisem kontraktu - jeśli raport z okresu jej otwarcia jest już zaimportowany, nic nie trzeba robić; " +
                                                  "inaczej wczytaj go, żeby pozycja była w programie.");
                    }

                    continue;
                }

                var instrument = OptionInstrument(state, contract, optionTicker, currency);
                var sameCurrency = instrument.Currency.Equals(currency, StringComparison.OrdinalIgnoreCase);

                // Otwarcie pozycji opcyjnej (BTO / STO) albo odtworzenie kupionej opcji sprzed okresu raportu.
                if (openCash is not null)
                {
                    openOps.Remove(openCash);
                    var openFees = TakeFees(contract, ticker, positionId, openCash.TimeUtc);
                    var gross = Math.Abs(openCash.Amount);
                    // Liczba pochodzi z arkuszy pozycji (operacja gotówkowa jej nie podaje) - premia mówi, czy arkusze są pełne.
                    var expectedPremium = totalShares * openPrice;
                    if (sameCurrency && expectedPremium > 0 && Math.Abs(gross - expectedPremium) > Math.Max(0.05m, expectedPremium * 0.02m))
                    {
                        state.Result.Warnings.Add($"XTB {currency} {contract.IbSymbol}: premia {gross:0.00} {currency} nie zgadza się z liczbą z arkuszy pozycji " +
                                                  $"({OptionContracts(totalVolume)} po {openPrice:0.####} to {expectedPremium:0.00}) - część pozycji mogła zostać zamknięta " +
                                                  "po okresie raportu. Sprawdź liczbę w operacji otwarcia albo wczytaj razem raport za następny okres.");
                    }

                    var ids = openFees.Select(f => $"xtb:op:{f.Id}").Prepend($"xtb:pos:{positionId}").Prepend($"xtb:op:{openCash.Id}");
                    state.Result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = ImportedTransaction.CombineIds(ids),
                        LotKey = LotKey(positionId),
                        Type = isBuy ? TransactionType.Buy : TransactionType.Sell,
                        Date = Local(openCash.TimeUtc),
                        CashKey = CashKey(currency),
                        SecuritiesKey = SecKey(currency),
                        InstrumentKey = instrument.Key,
                        Quantity = totalShares,
                        Price = openPrice,
                        PriceCurrency = instrument.Currency,
                        FxRate = sameCurrency ? 1m : Fx(gross, totalShares, openPrice),
                        GrossAmount = gross,
                        Fee = openFees.Sum(f => -f.Amount),
                        Currency = currency,
                        PositionEffect = PositionEffect.Open,
                        Note = OptionContracts(totalVolume),
                    });
                }
                else
                {
                    // Koszt z wyniku przed prowizjami: wpływ z zamknięcia minus zysk brutto; wygasła - cała strata; reszta - z ceny otwarcia.
                    var reconstructedCost = still.Sum(o => o.Cost) + parts.Select((c, i) =>
                        closeCash[i] is { } cc ? Math.Max(0m, Math.Abs(cc.Amount) - c.GrossProfit)
                        : c.ClosePrice == 0 && c.GrossProfit < 0 ? Math.Abs(c.GrossProfit)
                        : c.Volume * contract.Multiplier * c.OpenPrice).Sum();
                    var roundedCost = Math.Round(reconstructedCost, 2);
                    state.Result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = $"xtb:pos:{positionId}",
                        LotKey = LotKey(positionId),
                        IsReconstructedLot = true,
                        Type = TransactionType.DeliveryIn,
                        Date = Local(openTime),
                        CashKey = CashKey(currency),
                        SecuritiesKey = SecKey(currency),
                        InstrumentKey = instrument.Key,
                        Quantity = totalShares,
                        Price = openPrice,
                        PriceCurrency = instrument.Currency,
                        FxRate = sameCurrency ? 1m : Fx(roundedCost, totalShares, openPrice),
                        GrossAmount = roundedCost,
                        Currency = currency,
                        PositionEffect = PositionEffect.Open,
                        Note = $"Opcja z raportu XTB (pozycja {positionId}, {OptionContracts(totalVolume)}, otwarcie przed okresem raportu)",
                    });
                }

                AddCloses(instrument);
            }

            foreach (var feeOp in feeOps.Where(f => f.Amount != 0))
            {
                var inst = feeOp.Contract is not null ? OptionInstrument(state, feeOp.Contract, feeOp.OptionTicker, currency) : null;
                state.Result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = $"xtb:op:{feeOp.Id}",
                    Type = feeOp.Amount < 0 ? TransactionType.Fee : TransactionType.FeeRefund,
                    Date = Local(feeOp.TimeUtc),
                    CashKey = CashKey(currency),
                    InstrumentKey = inst?.Key,
                    GrossAmount = Math.Abs(feeOp.Amount),
                    Currency = currency,
                    Note = feeOp.Comment.Length > 0 ? $"{feeOp.Type}: {feeOp.Comment}" : feeOp.Type,
                });
            }

            foreach (var orphan in openOps.Concat(closeOps).Concat(otherOps))
            {
                var label = orphan.Contract?.IbSymbol ?? orphan.Ticker;
                state.Result.Warnings.Add($"XTB {currency} {label}: operacja opcyjna „{orphan.Type}” ({Local(orphan.TimeUtc):yyyy-MM-dd}, {orphan.Amount:0.00} {currency}) " +
                                          "nie została zaimportowana - nie ma do niej pozycji w arkuszach pozycji zamkniętych i otwartych (liczby kontraktów) " +
                                          "albo opisu kontraktu w komentarzu. Wczytaj razem raport z okresem zamknięcia pozycji.");
            }
        }

        if (state.Result.Transactions.Count > before)
        {
            state.Result.Warnings.Add("Opcje z XTB: odczyt jest w próbach - sprawdzony na prawdziwym raporcie z zakupem opcji i jej wygaśnięciem; sprzedaż przed terminem, " +
                                      "wystawienie opcji i rozliczenie wykonania odczytano według nazw operacji. Porównaj te operacje z raportem brokera.");
        }
    }

    private static bool IsOptionFee(string type)
    {
        var t = type.ToLowerInvariant();
        return t.Contains("commission") || t.Contains("fee") || t.Contains("markup") || t.Contains("prowizj") || t.Contains("opłat");
    }

    private static bool? OptionOpenSide(string type)
    {
        var t = type.ToLowerInvariant();
        if (HasWord(t, "bto") || t.Contains("buy to open"))
        {
            return true;
        }

        if (HasWord(t, "sto") || t.Contains("sell to open"))
        {
            return false;
        }

        return null;
    }

    private static bool IsOptionClose(string type)
    {
        var t = type.ToLowerInvariant();
        return HasWord(t, "stc") || HasWord(t, "btc") || t.Contains("sell to close") || t.Contains("buy to close")
               || t.Contains("settlement") || t.Contains("exercise") || t.Contains("payout") || t.Contains("close") || t.Contains("profit");
    }

    private static bool HasWord(string text, string word)
    {
        var index = 0;
        while ((index = text.IndexOf(word, index, StringComparison.Ordinal)) >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            var after = index + word.Length == text.Length || !char.IsLetterOrDigit(text[index + word.Length]);
            if (before && after)
            {
                return true;
            }

            index += word.Length;
        }

        return false;
    }

    private static (OptionContract Contract, string Ticker)? ParseOptionContract(string text)
    {
        var m = OptionInstrumentRegex().Match(text);
        if (!m.Success
            || !DateOnly.TryParseExact(m.Groups["date"].Value, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry)
            || !decimal.TryParse(m.Groups["strike"].Value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var strike) || strike <= 0)
        {
            return null;
        }

        var ticker = m.Groups["ticker"].Value.Trim();
        var dot = ticker.LastIndexOf('.');
        var baseSymbol = dot > 0 ? ticker[..dot] : ticker;
        var underlying = Aliases.TryGetValue(ticker, out var alias) ? alias : baseSymbol.ToUpperInvariant();
        var right = m.Groups["right"].Value.Equals("C", StringComparison.OrdinalIgnoreCase) ? OptionRight.Call : OptionRight.Put;
        return (new OptionContract(underlying, right, strike, expiry, OptionContract.DefaultMultiplier), ticker);
    }

    private static ImportedInstrument OptionInstrument(State state, OptionContract contract, string? sourceTicker, string accountCurrency)
    {
        var key = contract.IbSymbol;
        if (state.Instruments.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var dot = sourceTicker?.LastIndexOf('.') ?? -1;
        var suffix = dot > 0 ? sourceTicker![(dot + 1)..] : string.Empty;
        var hasMarket = Markets.TryGetValue(suffix, out var market);
        var quoteCurrency = hasMarket ? market.Currency : accountCurrency;
        var exchange = hasMarket ? market.Exchange : null;
        var instrument = new ImportedInstrument(key, contract.IbSymbol, contract.DisplayName, quoteCurrency, InstrumentType.Option,
            QuoteSymbol: quoteCurrency.Equals(Currencies.Usd, StringComparison.OrdinalIgnoreCase) ? contract.OccSymbol : null,
            Exchange: exchange)
        {
            Option = contract,
        };
        state.Instruments[key] = instrument;
        return instrument;
    }

    private static string OptionContracts(decimal quantity)
    {
        var n = Math.Abs(quantity);
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        if (n != Math.Round(n))
        {
            return $"{n.ToString("0.####", pl)} kontraktu";
        }

        var few = n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14;
        return $"{n.ToString("0", pl)} {(n == 1 ? "kontrakt" : few ? "kontrakty" : "kontraktów")}";
    }

    /// <summary>
    /// Zmiana gotówki z zaimportowanych operacji = suma wierszy arkuszy Cash Operations każdego rachunku walutowego, każdego raz: wiersze
    /// Total plików pomniejszone o wiersze powtórzone w nakładających się raportach (<see cref="State.RepeatedCash"/>) i o to, czego w arkuszu
    /// nie ma, choć suma pliku to obejmuje (<see cref="State.TotalGaps"/>). Różnica oznacza wiersz, którego import nie przyjął.
    /// </summary>
    private static void CheckCash(State state)
    {
        foreach (var (currency, total) in state.CashTotals)
        {
            var key = CashKey(currency);
            // Bez sprzedaży odtworzonych z arkusza pozycji - nie ma ich w operacjach gotówkowych.
            var imported = state.Result.Transactions.Where(t => t.ExternalId?.StartsWith("xtb:close:", StringComparison.Ordinal) != true).Sum(t => t.CashEffect(key));
            if (total - state.RepeatedCash.GetValueOrDefault(currency) - state.TotalGaps.GetValueOrDefault(currency) is { } expected
                && Math.Abs(imported - expected) > 0.02m)
            {
                state.Result.Warnings.Add($"XTB {currency}: suma operacji gotówkowych w raporcie {expected:0.00}, po imporcie {imported:0.00} " +
                                          $"(różnica {imported - expected:0.00}) - sprawdź ostrzeżenia o pominiętych operacjach.");
            }
        }
    }

    /// <summary>Liczba akcji po imporcie = wolumen w arkuszu Open Positions (gdy raport sięga chwili jego wygenerowania).</summary>
    private static void CheckQuantities(State state)
    {
        foreach (var (currency, snapshot) in state.Open)
        {
            var coveredTo = state.Coverage.GetValueOrDefault(currency)?.Max(c => c.To);
            if (snapshot.GeneratedUtc is not { } generated || coveredTo is not { } to || (generated - to).TotalDays > 3)
            {
                continue;
            }

            var sec = SecKey(currency);
            // Bez opcji: w Open Positions XTB podaje dla nich ticker waloru bazowego (np. NVDA.US), bez warunków kontraktu, więc nie da się
            // ich przypisać do walorów. Liczbę opcji sprawdza się przy ich otwarciu - premia wobec liczby z arkuszy (AddOptionTransactions).
            var held = state.Result.Transactions
                .Where(t => t.SecuritiesKey == sec && t.InstrumentKey is not null
                    && (!state.Instruments.TryGetValue(t.InstrumentKey, out var ins) || ins.Type != InstrumentType.Option))
                .GroupBy(t => t.InstrumentKey!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Sum(t => t.Type is TransactionType.Buy or TransactionType.DeliveryIn ? t.Quantity
                    : t.Type is TransactionType.Sell or TransactionType.DeliveryOut ? -t.Quantity : 0), StringComparer.OrdinalIgnoreCase);
            var expected = snapshot.Rows.GroupBy(r => r.Ticker, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(r => r.Volume), StringComparer.OrdinalIgnoreCase);
            foreach (var ticker in held.Keys.Concat(expected.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var have = held.GetValueOrDefault(ticker);
                var want = expected.GetValueOrDefault(ticker);
                if (have != want && (have != 0 || want != 0))
                {
                    state.Result.Warnings.Add($"XTB {currency} {ticker}: po imporcie {have:0.####} szt., w arkuszu Open Positions {want:0.####} szt. - " +
                                              "brakuje części historii albo raporty nakładają się niepełnie.");
                }
            }
        }
    }

    /// <summary>
    /// Oznaczenie partii z numeru pozycji XTB (<see cref="ImportedTransaction.LotKey"/>): od 29.05.2026 XTB pozwala sprzedać wybraną pozycję
    /// akcji i ETF zamiast najstarszej - koszt w PIT-8C jest wtedy z tej pozycji.
    /// </summary>
    private static string? LotKey(string positionId) => positionId.Length > 0 ? $"xtb:{positionId}" : null;

    private static ImportedTransaction Delivery(string positionId, ImportedInstrument instrument, string currency, DateTime date, decimal volume,
        decimal openPrice, decimal cost) => new()
    {
        ExternalId = $"xtb:pos:{positionId}",
        LotKey = LotKey(positionId),
        IsReconstructedLot = true,
        Type = TransactionType.DeliveryIn,
        Date = date,
        CashKey = CashKey(currency),
        SecuritiesKey = SecKey(currency),
        InstrumentKey = instrument.Key,
        Quantity = volume,
        Price = openPrice,
        PriceCurrency = instrument.Currency,
        FxRate = Fx(cost, volume, openPrice),
        GrossAmount = Math.Round(cost, 2),
        Currency = currency,
        Note = $"Partia z raportu XTB (pozycja {positionId}, zakup przed okresem raportu)",
    };

    private static bool IsSubaccountTransfer(TransferRow row) =>
        row.Type.Contains("subaccount", StringComparison.OrdinalIgnoreCase)
        || row.Type.Contains("subkont", StringComparison.OrdinalIgnoreCase)
        || row.Product.Contains("plan", StringComparison.OrdinalIgnoreCase);

    private static bool IsInvestmentPlan(TransferRow a, TransferRow b) =>
        a.Product.Contains("plan", StringComparison.OrdinalIgnoreCase) || b.Product.Contains("plan", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Przelewy między rachunkami XTB: najpierw bliźniacze przelewy wewnętrzne na subkonto (np. Plany Inwestycyjne: ta sama waluta i kwota)
    /// jako zero-saldowy ślad z oboma identyfikatorami, potem pary między rachunkami walutowymi w ciągu 2 minut → wymiana walut.
    /// </summary>
    private static void PairTransfers(State state)
    {
        // Powtórzenia z nakładających się raportów odsiało już CollectCashRows - tu zostają wszystkie różne przelewy (także bez ID albo ze wspólnym ID).
        var pending = state.Transfers.OrderBy(t => t.Time).ToList();

        // 1) Przelewy między głównym rachunkiem a subkontem (np. My Trades ↔ Investment Plans): ta sama waluta i dokładnie przeciwna kwota.
        //    Parowane przed wymianami walut, żeby przelew na plan inwestycyjny nie zabrał strony pobliskiego przewalutowania ani drugiego planu.
        for (var i = 0; i < pending.Count;)
        {
            var current = pending[i];
            if (!IsSubaccountTransfer(current))
            {
                i++;
                continue;
            }

            var matchIndex = pending
                .Select((p, idx) => (Row: p, Index: idx))
                .Where(x => x.Index != i && x.Row.Currency == current.Currency && x.Row.Amount == -current.Amount
                            && Math.Abs((x.Row.Time - current.Time).TotalSeconds) <= 120)
                .OrderBy(x => IsSubaccountTransfer(x.Row) ? 0 : 1)
                .ThenBy(x => !string.IsNullOrEmpty(current.Comment) && string.Equals(x.Row.Comment, current.Comment, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(x => Math.Abs((x.Row.Time - current.Time).TotalMilliseconds))
                .Select(x => (int?)x.Index)
                .FirstOrDefault();
            if (matchIndex is not { } matched)
            {
                i++;
                continue;
            }

            var match = pending[matched];
            pending.RemoveAt(Math.Max(i, matched));
            pending.RemoveAt(Math.Min(i, matched));
            if (matched < i)
            {
                i--;
            }

            var (outgoing, incoming) = current.Amount < 0 ? (current, match) : (match, current);
            var label = IsInvestmentPlan(outgoing, incoming) ? "Przelew na subkonto planu inwestycyjnego XTB" : "Przelew na subkonto XTB";
            var note = outgoing.Comment.Length > 0 ? $"{label}: {outgoing.Comment}" : label;
            state.Result.Transactions.Add(Cancellation(outgoing.Currency, outgoing.Time, Math.Abs(outgoing.Amount),
                [new ImportedPart($"xtb:op:{outgoing.Id}", outgoing.Amount, false), new ImportedPart($"xtb:op:{incoming.Id}", incoming.Amount, false)],
                note));
        }

        // 2) Pozostałe przelewy (wymiana walut między rachunkami XTB albo para w jednej walucie o tej samej kwocie).
        while (pending.Count > 0)
        {
            var current = pending[0];
            pending.RemoveAt(0);
            var match = pending
                .Where(p => Math.Sign(p.Amount) == -Math.Sign(current.Amount) && Math.Abs((p.Time - current.Time).TotalSeconds) <= 120
                            && (p.Currency != current.Currency || p.Amount == -current.Amount))
                .OrderBy(p => p.Currency != current.Currency ? 0 : 1)
                .ThenBy(p => Math.Abs((p.Time - current.Time).TotalMilliseconds))
                .FirstOrDefault();
            if (match is not null)
            {
                pending.Remove(match);
                var (outgoing, incoming) = current.Amount < 0 ? (current, match) : (match, current);
                state.Result.Transactions.Add(new ImportedTransaction
                {
                    // Obie strony: zapisana wcześniej sama strona przychodząca (wpłata) zostanie zastąpiona, a późniejsza - pominięta.
                    ExternalId = ImportedTransaction.CombineIds($"xtb:op:{outgoing.Id}", $"xtb:op:{incoming.Id}"),
                    Type = outgoing.Currency == incoming.Currency ? TransactionType.CashTransfer : TransactionType.CurrencyExchange,
                    Date = outgoing.Time,
                    CashKey = CashKey(outgoing.Currency),
                    CounterCashKey = CashKey(incoming.Currency),
                    GrossAmount = Math.Abs(outgoing.Amount),
                    CounterAmount = Math.Abs(incoming.Amount),
                    Currency = outgoing.Currency,
                    CounterCurrency = incoming.Currency,
                    Note = "Przelew między rachunkami XTB",
                });
                continue;
            }

            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"xtb:op:{current.Id}",
                Type = current.Amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                Date = current.Time,
                CashKey = CashKey(current.Currency),
                GrossAmount = Math.Abs(current.Amount),
                Currency = current.Currency,
                Note = $"Przelew XTB: {current.Comment}",
            });
        }
    }

    /// <summary>
    /// Papiery notowane w innej walucie niż wynika z rynku (np. ETF-y i GDR-y w USD na LSE): gdy wszystkie transakcje z rachunku
    /// w walucie X mają kurs 1, cena jest w walucie X.
    /// </summary>
    private static void FixQuoteCurrencies(State state)
    {
        var transactions = state.Result.Transactions;
        foreach (var (key, instrument) in state.Instruments.ToList())
        {
            if (instrument.Type == InstrumentType.Option)
            {
                continue;
            }

            var priced = transactions.Where(t => t.InstrumentKey == key && t.Quantity > 0 && t.Price > 0).ToList();
            var other = priced.Select(t => t.Currency).Distinct().ToList();
            if (other.Count != 1 || other[0] == instrument.Currency || priced.Any(t => Math.Abs(t.FxRate - 1m) > 0.002m))
            {
                continue;
            }

            // Akcje z LSE w walucie innej niż GBP to GDR-y z segmentu IOB - Yahoo notuje je z sufiksem .IL
            // (SMSN.L ma tam kurs zatrzymany w 2022 r., SMSN.IL jest bieżący). ETF-y w USD zostają na .L.
            var quote = instrument.Type == InstrumentType.Stock && other[0] != Currencies.Gbp && instrument.QuoteSymbol is { } q
                        && q.EndsWith(".L", StringComparison.OrdinalIgnoreCase)
                ? q[..^2] + ".IL"
                : instrument.QuoteSymbol;
            state.Instruments[key] = instrument with { Currency = other[0], QuoteSymbol = quote };
            for (var i = 0; i < transactions.Count; i++)
            {
                if (transactions[i].InstrumentKey == key)
                {
                    transactions[i] = transactions[i] with { PriceCurrency = other[0] };
                }
            }
        }
    }

    private static ImportedInstrument Instrument(State state, string ticker, string name, string category)
    {
        if (state.Instruments.TryGetValue(ticker, out var existing))
        {
            return existing;
        }

        var dot = ticker.LastIndexOf('.');
        var baseSymbol = dot > 0 ? ticker[..dot] : ticker;
        var suffix = dot > 0 ? ticker[(dot + 1)..] : string.Empty;
        var type = category.ToUpperInvariant() switch
        {
            "ETF" => InstrumentType.Etf,
            "CFD" => InstrumentType.Cfd,
            _ => InstrumentType.Stock,
        };
        string? quote = null, exchange = null, country = null;
        var currency = "USD";
        if (type != InstrumentType.Cfd && Markets.TryGetValue(suffix, out var market))
        {
            quote = Aliases.TryGetValue(ticker, out var alias) ? alias : baseSymbol + market.Yahoo;
            exchange = market.Exchange;
            currency = market.Currency;
            country = type == InstrumentType.Stock ? market.Country : null;
        }

        var instrument = new ImportedInstrument(ticker, Aliases.TryGetValue(ticker, out var a) ? a : baseSymbol,
            string.IsNullOrWhiteSpace(name) ? baseSymbol : name.Trim(), currency, type, null, quote, exchange, country);
        state.Instruments[ticker] = instrument;
        return instrument;
    }

    private static (decimal Quantity, decimal Price)? ParseTrade(string comment)
    {
        var m = TradeCommentRegex().Match(comment);
        if (!m.Success)
        {
            return null;
        }

        var qty = decimal.Parse(m.Groups["qty"].Value, CultureInfo.InvariantCulture);
        var price = decimal.Parse(m.Groups["price"].Value, CultureInfo.InvariantCulture);
        return qty > 0 ? (qty, price) : null;
    }

    private static decimal Fx(decimal gross, decimal quantity, decimal price) =>
        quantity <= 0 || price <= 0 ? 1m : Math.Round(Math.Abs(gross) / (quantity * price), 6);

    private static readonly TimeZoneInfo Warsaw = AppClock.ResolveZone();

    private static DateTime Local(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Warsaw);

    private static string? DetectCurrency(string fileName, IReadOnlyList<string[]> openSheet)
    {
        var m = FileCurrencyRegex().Match(Path.GetFileName(fileName).ToUpperInvariant());
        if (m.Success && Domain.Common.Currencies.Common.Contains(m.Groups["cur"].Value))
        {
            return m.Groups["cur"].Value;
        }

        // Podsumowanie arkusza Open Positions: "Open position value | kwota | WALUTA" (albo po polsku „Wartość otwartych pozycji”).
        return openSheet.Where(r => r.Length >= 4
                && (r[1].Contains("position value", StringComparison.OrdinalIgnoreCase)
                    || r[1].Contains("otwartych pozycji", StringComparison.OrdinalIgnoreCase)))
            .Select(r => r[3].Trim().ToUpperInvariant()).FirstOrDefault(c => c.Length == 3);
    }

    private static IReadOnlyList<string[]> FindSheet(XlsxReader reader, params string[] names) =>
        reader.SheetNames.FirstOrDefault(n => names.Any(x => n.Contains(x, StringComparison.OrdinalIgnoreCase))) is { } name ? reader.Sheet(name) : [];

    private static string? Value(IReadOnlyList<string[]> rows, params string[] labels) =>
        rows.FirstOrDefault(r => r.Length > 1 && labels.Any(l => r[0].Trim().Equals(l, StringComparison.OrdinalIgnoreCase)))?[1].Trim();

    private static int FindHeader(IReadOnlyList<string[]> rows, params string[] firstColumn)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Length > 3 && firstColumn.Any(f => rows[i][0].Trim().Equals(f, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    private static int Col(string[] header, params string[] names)
    {
        for (var i = 0; i < header.Length; i++)
        {
            if (names.Any(n => header[i].Trim().Equals(n, StringComparison.OrdinalIgnoreCase)))
            {
                return i;
            }
        }

        return -1;
    }

    private static string At(string[] row, int index) => index >= 0 && index < row.Length ? row[index] : string.Empty;

    /// <summary>
    /// Identyfikator (numer pozycji, operacji, konta) w jednej postaci: XTB zapisuje numer pozycji w „Cash Operations” i „Open Positions”
    /// jako tekst („1800000001”), a w „Closed Positions” jako liczbę zmiennoprzecinkową („1800000001.0” albo „1.800000001E9”).
    /// Bez ujednolicenia zamknięta pozycja nie łączy się z otwartą resztą ani z zakupem z wcześniejszego raportu i wraca jako „Przyjęcie papierów”.
    /// </summary>
    private static string Id(string? value) => ImportNumbers.Canonical(value);

    /// <summary>Numer pozycji w jednej postaci, z zapamiętaniem innej postaci z pliku - do dawnych identyfikatorów (<see cref="AttachLegacyIds"/>).</summary>
    private static string PositionId(State state, string? value)
    {
        var raw = value?.Trim() ?? string.Empty;
        var id = Id(raw);
        if (id != raw)
        {
            (state.RawPositionIds.TryGetValue(id, out var forms) ? forms : state.RawPositionIds[id] = new HashSet<string>(StringComparer.Ordinal)).Add(raw);
        }

        return id;
    }

    /// <summary>
    /// Operacje z numerem pozycji w identyfikatorze („xtb:pos:…” - odtworzona partia albo zakup z numerem pozycji, „xtb:close:…” - sprzedaż
    /// z arkusza pozycji) dostają identyfikatory, pod którymi zapisała je starsza wersja importera - z numerem w postaci z pliku
    /// („xtb:pos:1800000001.0”). Import zastępuje nimi dawny zapis, zamiast dodać operację drugi raz, a partię odtworzoną pod dawnym numerem
    /// usuwa, gdy jej zakup jest już zapisany.
    /// </summary>
    private static void AttachLegacyIds(State state)
    {
        if (state.RawPositionIds.Count == 0)
        {
            return;
        }

        const string lot = "xtb:pos:", close = "xtb:close:";
        var transactions = state.Result.Transactions;
        for (var i = 0; i < transactions.Count; i++)
        {
            if (transactions[i] is not { ExternalId: { } externalId, Parts: null or { Count: 0 } })
            {
                continue;
            }

            var legacy = new List<string>();
            foreach (var leaf in ImportedTransaction.LeafIds(externalId))
            {
                if (leaf.StartsWith(lot, StringComparison.Ordinal) && state.RawPositionIds.TryGetValue(leaf[lot.Length..], out var lotForms))
                {
                    legacy.AddRange(lotForms.Select(form => lot + form));
                }
                else if (leaf.StartsWith(close, StringComparison.Ordinal) && leaf.IndexOf(':', close.Length) is > 0 and var colon
                         && state.RawPositionIds.TryGetValue(leaf[close.Length..colon], out var closeForms))
                {
                    legacy.AddRange(closeForms.Select(form => close + form + leaf[colon..]));
                }
            }

            if (legacy.Count > 0)
            {
                transactions[i] = transactions[i] with { LegacyIds = legacy };
            }
        }
    }
}
