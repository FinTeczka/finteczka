using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Import raportu Activity Flex Query z Interactive Brokers (XML) - tego samego, który Flex Web Service wydaje na żądanie z tokenem, więc
/// nadaje się do pobierania bez udziału użytkownika (Opis.txt pkt 63). Dane raportu są układane w sekcje i kolumny Activity Statement,
/// a operacje liczy z nich <see cref="IbkrImporter.ParseSections"/>: jedna logika dla obu formatów, te same konta, identyfikatory
/// transakcji i reguły importu. Operacje gotówkowe mają w obu raportach inne opisy (a z nimi identyfikatory), dlatego oba formaty proszą
/// o rozpoznawanie zapisanych operacji także po treści (<see cref="ImportParseResult.MatchExistingByContent"/>).
/// </summary>
public sealed class IbkrFlexImporter : ITransactionImporter
{
    private readonly IbkrImporter activity = new();

    public string Key => IbkrFlexService.ImporterKey;
    public string DisplayName => "Interactive Brokers - Flex Query";
    public string Description => "Raport Activity Flex Query w formacie XML (Performance & Reports → Flex Queries) - z pliku albo pobrany tokenem "
                                 + "Flex Web Service, także samoczynnie raz dziennie. Uzupełnia historię z raportów CSV bez dublowania operacji.";
    public BrokerKind Broker => BrokerKind.InteractiveBrokers;
    public IReadOnlyList<string> FileExtensions => [".xml"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    // Reguły wspólne z raportem CSV: ta sama opłata albo wpłata dostaje ten sam rodzaj bez względu na drogę importu.
    public string RulesKey => activity.Key;
    public string RuleFieldName => activity.RuleFieldName;
    public IReadOnlyList<ImportRule> DefaultRules => activity.DefaultRules;
    public IReadOnlyList<ImportRuleInfo> FixedRules => activity.FixedRules;

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        ms.Position = 0;
        return Parse(ms, fileName);
    }

    public ImportParseResult Parse(Stream content, string fileName)
    {
        XElement root;
        try
        {
            // Plik z zewnątrz: bez DTD i zewnętrznych encji.
            using var reader = XmlReader.Create(content, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            root = XDocument.Load(reader).Root ?? throw new XmlException("pusty dokument");
        }
        catch (XmlException)
        {
            throw new DomainException($"{fileName}: to nie jest raport Flex Query w formacie XML (w ustawieniach zapytania wybierz Format: XML).");
        }

        // Odpowiedź usługi zamiast raportu (np. raport jeszcze niegotowy) - zapisana do pliku przez inne narzędzie.
        if (root.Name.LocalName == "FlexStatementResponse")
        {
            throw new DomainException($"{fileName}: plik zawiera odpowiedź usługi Flex zamiast raportu"
                                      + (root.Element("ErrorMessage")?.Value is { Length: > 0 } message ? $" („{message.Trim()}”)." : "."));
        }

        var statements = root.Name.LocalName == "FlexStatement" ? [root] : root.Descendants("FlexStatement").ToList();
        if (root.Name.LocalName is not ("FlexQueryResponse" or "FlexStatement") || statements.Count == 0)
        {
            throw new DomainException($"{fileName}: to nie jest raport Flex Query z Interactive Brokers (brak elementu FlexStatement).");
        }

        if (string.Equals(Attr(root, "type"), "TCF", StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException($"{fileName}: to raport Trade Confirmation Flex Query - do importu potrzebny jest Activity Flex Query.");
        }

        // Jeden FlexStatement na konto - każdy liczony osobno jak osobny wyciąg, potem scalenie.
        var parts = new List<ImportParseResult>();
        foreach (var statement in statements)
        {
            var reader = new StatementReader(statement);
            var part = activity.ParseSections(reader.Sections(), fileName);
            if (reader.DividendsWithoutTax)
            {
                part.Warnings.Add("Raport ma dywidendy, ale żadnego wiersza podatku u źródła - jeśli podatek był pobierany, w zapytaniu Flex "
                                  + "w sekcji Cash Transactions zaznacz „Withholding Tax” (dywidendy zapisałyby się bez podatku).");
            }

            if (reader.UnreadCashTransfers > 0)
            {
                part.Warnings.Add($"Przeniesień gotówki między kontami w sekcji Transfers bez kwoty, waluty albo dnia: {reader.UnreadCashTransfers} - pominięto; "
                                  + "sprawdź, czy te przelewy są wśród wpłat i wypłat raportu.");
            }

            if (reader.UnreadableDates > 0)
            {
                part.Warnings.Add($"{reader.UnreadableDates} wierszy raportu ma datę w nieobsługiwanym zapisie i zostało pominiętych - w ustawieniach "
                                  + "Flex Query wybierz Date Format: yyyyMMdd i Time Format: HHmmss.");
            }

            parts.Add(part);
        }

        return parts.Count == 1 ? parts[0] : ImportParseResult.Merge(parts);
    }

    private static string Attr(XElement element, string name) => element.Attribute(name)?.Value.Trim() ?? string.Empty;

    /// <summary>Jeden FlexStatement (jedno konto) przepisany na sekcje Activity Statement: nazwa sekcji → wiersze (kolumna → wartość).</summary>
    private sealed class StatementReader(XElement statement)
    {
        private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en-US");
        private static readonly char[] DateTimeSeparators = [';', ',', 'T', ' '];

        private readonly Dictionary<string, List<Dictionary<string, string>>> sections = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Wiersze, których daty nie dało się odczytać (inny format daty w ustawieniach zapytania).</summary>
        public int UnreadableDates { get; private set; }

        /// <summary>Przeniesienia gotówki z sekcji Transfers bez kwoty, waluty albo dnia - nie dało się z nich zrobić przelewu.</summary>
        public int UnreadCashTransfers { get; private set; }

        /// <summary>O tyle dni wpis wpłat i wypłat może różnić się od wiersza sekcji Transfers tego samego przelewu (dzień zlecenia a zaksięgowania).</summary>
        private const int CashTransferDays = 3;

        /// <summary>Są dywidendy, a nie ma ani jednego wiersza podatku u źródła - zapytanie pewnie go nie obejmuje.</summary>
        public bool DividendsWithoutTax => sections.ContainsKey("Dividends") && !sections.ContainsKey("Withholding Tax");

        public Dictionary<string, List<Dictionary<string, string>>> Sections()
        {
            var info = statement.Element("AccountInformation");
            Add("Account Information", ("Field Name", "Account"), ("Field Value", First(Attr(statement, "accountId"), info is null ? "" : Attr(info, "accountId"))));
            if (info is not null && Attr(info, "currency") is { Length: 3 } baseCurrency)
            {
                Add("Account Information", ("Field Name", "Base Currency"), ("Field Value", baseCurrency));
            }

            if (ParseDate(Attr(statement, "fromDate")) is { } from && ParseDate(Attr(statement, "toDate")) is { } to)
            {
                Add("Statement", ("Field Name", "Period"), ("Field Value", $"{from.ToString("MMMM d, yyyy", En)} - {to.ToString("MMMM d, yyyy", En)}"));
            }

            Trades();
            CashTransactions();
            CorporateActions();
            Transfers();
            OpenPositions();
            CashReport();
            Instruments();
            return sections;
        }

        private IEnumerable<XElement> Items(string container) => statement.Element(container)?.Elements() ?? [];

        // ---- Trades: zlecenia jak w Activity Statement (wiersze „Order”) ----

        private void Trades()
        {
            var rows = Items("Trades").ToList();
            var orders = rows.Where(e => Level(e) == "ORDER").ToList();
            var summarized = orders.Select(o => Attr(o, "ibOrderID")).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
            foreach (var order in orders)
            {
                AddTrade([order]);
            }

            // Bez wierszy zleceń w raporcie: wykonania jednego zlecenia z jednego dnia w jeden wiersz, jak robi to Activity Statement
            // (ten sam identyfikator operacji co z raportu CSV). Wykonanie bez numeru zlecenia zostaje osobno.
            var executions = rows.Where(e => Level(e) == "EXECUTION" && !summarized.Contains(Attr(e, "ibOrderID")));
            foreach (var group in executions.GroupBy(e => Attr(e, "ibOrderID") is { Length: > 0 } id
                         ? $"{id}|{Attr(e, "tradeDate")}|{SymbolOf(e)}|{Attr(e, "currency")}|{Number(Attr(e, "quantity")) > 0}|{Codes(e).Contains("Ca")}"
                         : Guid.NewGuid().ToString()))
            {
                AddTrade(group.OrderBy(e => Attr(e, "dateTime"), StringComparer.Ordinal).ToList());
            }
        }

        private void AddTrade(List<XElement> parts)
        {
            var first = parts[0];
            var quantity = parts.Sum(e => Number(Attr(e, "quantity")));
            var proceeds = parts.Sum(e => Number(Attr(e, "proceeds")));
            // Jedna cena wykonań - dosłownie z raportu; różne - średnia zlecenia.
            var prices = parts.Select(e => Attr(e, "tradePrice")).Distinct().ToList();
            var price = prices.Count == 1 ? prices[0] : quantity == 0 ? "0" : Text(Math.Round(Math.Abs(proceeds / quantity), 8));
            // Podatek od transakcji (np. opłata skarbowa, FTT) pobrany przy zleceniu - razem z prowizją, jak koszt transakcji.
            var commission = parts.Sum(e => Number(Attr(e, "ibCommission"))) - Math.Abs(parts.Sum(e => Number(Attr(e, "taxes"))));
            Add("Trades",
                ("DataDiscriminator", "Order"),
                ("Asset Category", Category(Attr(first, "assetCategory"))),
                ("Currency", Attr(first, "currency")),
                ("Symbol", SymbolOf(first)),
                ("Multiplier", IsOption(first) ? Attr(first, "multiplier") : string.Empty),
                ("Date/Time", Stamp(Attr(first, "dateTime"), fallback: Attr(first, "tradeDate"))),
                ("Quantity", parts.Count == 1 ? Attr(first, "quantity") : Text(quantity)),
                ("T. Price", price),
                ("Proceeds", parts.Count == 1 ? Attr(first, "proceeds") : Text(proceeds)),
                ("Comm/Fee", parts.Count == 1 && Number(Attr(first, "taxes")) == 0 ? Attr(first, "ibCommission") : Text(commission)),
                ("Basis", parts.Count == 1 ? Attr(first, "cost") : Text(parts.Sum(e => Number(Attr(e, "cost"))))),
                ("Code", string.Join(';', parts.SelectMany(Codes).Distinct(StringComparer.Ordinal))));
            Describe(first);
        }

        private static bool IsOption(XElement row) => Attr(row, "assetCategory").Equals("OPT", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Symbol jak w Activity Statement: opcja - opis IB („AAPL 17JAN25 200 C”, w pliku Flex symbol to OCC „AAPL  250117C00200000”), żeby
        /// identyfikatory operacji były wspólne dla obu raportów; inne walory - symbol.
        /// </summary>
        private static string SymbolOf(XElement row) => IsOption(row) && Attr(row, "description") is { Length: > 0 } description ? description : Attr(row, "symbol");

        /// <summary>Kody wiersza jak w kolumnie „Code” Activity Statement: otwarcie / zamknięcie i uwagi (P, L, Ca, AFx, LF…).</summary>
        private static IEnumerable<string> Codes(XElement trade) =>
            $"{Attr(trade, "openCloseIndicator")};{Attr(trade, "notes")}".Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        /// <summary>Poziom szczegółowości wiersza sekcji Trades; starsze raporty rozróżniają go tylko nazwą elementu.</summary>
        private static string Level(XElement element) => Attr(element, "levelOfDetail") is { Length: > 0 } level
            ? level.ToUpperInvariant()
            : element.Name.LocalName switch { "Trade" => "EXECUTION", "Order" => "ORDER", var other => other.ToUpperInvariant() };

        private static string Category(string assetCategory) => assetCategory.ToUpperInvariant() switch
        {
            "STK" => "Stocks",
            "CASH" => "Forex",
            "OPT" => "Equity and Index Options",
            "FUT" => "Futures",
            "BOND" or "BILL" => "Bonds",
            "FUND" => "Mutual Funds",
            "WAR" => "Warrants",
            "CFD" => "CFDs",
            _ => assetCategory,
        };

        // ---- CashTransactions: dywidendy, podatek u źródła, wpłaty i wypłaty, opłaty, odsetki ----

        private void CashTransactions()
        {
            foreach (var e in Items("CashTransactions").Where(e => Level(e) is "DETAIL" or "CASHTRANSACTION"))
            {
                var type = Attr(e, "type");
                var section = type.Contains("Withholding", StringComparison.OrdinalIgnoreCase) ? "Withholding Tax"
                    : type.Contains("Dividend", StringComparison.OrdinalIgnoreCase) ? "Dividends"
                    : type.Contains("Deposit", StringComparison.OrdinalIgnoreCase) ? "Deposits & Withdrawals"
                    : type.Contains("Interest", StringComparison.OrdinalIgnoreCase) ? "Interest"
                    : "Fees";
                // Dzień jak w Activity Statement: rozliczenia (wypłaty dywidendy, zaksięgowania wpłaty).
                var date = Stamp(First(Attr(e, "settleDate"), Attr(e, "dateTime"), Attr(e, "reportDate")), dateOnly: true);
                var description = Attr(e, "description");
                // Opis zaczyna się od symbolu, gdy po nim jest „(” albo odstęp - „BA” nie jest początkiem opisu „BABA(…)”.
                if (section is "Dividends" or "Withholding Tax" && Attr(e, "symbol") is { Length: > 0 } symbol
                    && !description.StartsWith(symbol + "(", StringComparison.OrdinalIgnoreCase) && !description.StartsWith(symbol + " ", StringComparison.OrdinalIgnoreCase))
                {
                    // Spółkę i ISIN importer bierze z początku opisu („MMM(US88579Y1010) Cash Dividend…”).
                    description = Attr(e, "isin") is { Length: 12 } isin ? $"{symbol}({isin}) {description}" : $"{symbol} {description}";
                }

                Add(section,
                    ("Currency", Attr(e, "currency")),
                    (section == "Deposits & Withdrawals" ? "Settle Date" : "Date", date),
                    ("Description", description),
                    ("Amount", Attr(e, "amount")));
                Describe(e, named: false);
            }
        }

        // ---- CorporateActions, Transfers ----

        private void CorporateActions()
        {
            foreach (var e in Items("CorporateActions").Where(e => Level(e) != "LOT"))
            {
                Add("Corporate Actions",
                    ("Asset Category", Category(Attr(e, "assetCategory"))),
                    ("Currency", Attr(e, "currency")),
                    ("Report Date", Stamp(Attr(e, "reportDate"), dateOnly: true)),
                    ("Date/Time", Stamp(Attr(e, "dateTime"))),
                    ("Description", First(Attr(e, "description"), Attr(e, "actionDescription"))),
                    ("Quantity", Attr(e, "quantity")));
            }
        }

        private void Transfers()
        {
            // Przeniesienia gotówki (między własnymi kontami IB) to przelewy, nie papiery - osobno.
            var cash = Items("Transfers").Where(IsCashTransfer).ToList();
            CashTransfers(cash);
            // Wiersze partii („Lot”) powtarzają przeniesienie z podziałem na partie - bez wiersza zbiorczego sumowane w jedno przeniesienie.
            var rows = Items("Transfers").Except(cash).Where(e => Attr(e, "symbol").Length > 0).ToList();
            var whole = rows.Where(e => Level(e) != "LOT").ToList();
            var groups = whole.Count > 0
                ? whole.Select(e => new List<XElement> { e })
                : rows.GroupBy(e => $"{Attr(e, "symbol")}|{TransferDate(e)}|{Attr(e, "direction")}|{Attr(e, "account")}|{Attr(e, "currency")}").Select(g => g.ToList());
            foreach (var parts in groups)
            {
                var first = parts[0];
                Add("Transfers",
                    ("Asset Category", Category(Attr(first, "assetCategory"))),
                    ("Currency", Attr(first, "currency")),
                    ("Symbol", Attr(first, "symbol")),
                    ("Date", TransferDate(first)),
                    ("Type", Attr(first, "type")),
                    ("Direction", Attr(first, "direction")),
                    ("Xfer Account", Attr(first, "account")),
                    ("Qty", Text(parts.Sum(e => Number(Attr(e, "quantity"))))),
                    ("Xfer Price", Attr(first, "transferPrice")),
                    // Wiersz partii nie ma wartości - liczy się z ceny przeniesienia.
                    ("Market Value", Text(parts.Sum(e => Attr(e, "positionAmount").Length > 0 ? Number(Attr(e, "positionAmount")) : Number(Attr(e, "quantity")) * Number(Attr(e, "transferPrice"))))));
                Describe(first);
            }
        }

        /// <summary>Wiersz sekcji Transfers z gotówką: kategoria „CASH” albo brak waloru („--”) z kwotą przelewu.</summary>
        private static bool IsCashTransfer(XElement transfer) =>
            Attr(transfer, "assetCategory").Equals("CASH", StringComparison.OrdinalIgnoreCase)
            || Attr(transfer, "symbol") is "" or "--" && Number(Attr(transfer, "cashTransfer")) != 0;

        /// <summary>
        /// Gotówka przeniesiona na inne konto IB albo z niego - w Activity Statement to wiersz wpłat i wypłat „Internal (Transfer to U…)”, z którego
        /// importer robi przelew między kontami (łączony z drugą stroną, gdy oba konta są w programie). Raport Flex ma ją tylko w sekcji
        /// Transfers; gdyby ten sam przelew był też wśród wpłat i wypłat sekcji Cash Transactions, tamten wiersz dostaje ten opis i przelew
        /// liczy się raz.
        /// </summary>
        private void CashTransfers(List<XElement> transfers)
        {
            var taken = new HashSet<Dictionary<string, string>>(ReferenceEqualityComparer.Instance);
            foreach (var e in transfers.Where(e => Level(e) != "LOT"))
            {
                var stated = Number(Attr(e, "cashTransfer"));
                var currency = Attr(e, "currency");
                // Dzień rozliczenia - ten sam, pod którym raport CSV pokazuje przelew wśród wpłat i wypłat (data wiersza bywa wcześniejsza).
                var date = Stamp(First(Attr(e, "settleDate"), Attr(e, "reportDate"), Attr(e, "date"), Attr(e, "dateTime")), dateOnly: true);
                if (stated == 0 || currency.Length != 3 || ParseDate(date) is not { } day)
                {
                    UnreadCashTransfers++;
                    continue;
                }

                // Kierunek gotówki raport podaje znakiem kwoty („direction” ma przy niej „-”): dodatnia przyszła z innego konta, ujemna wyszła.
                var incoming = Attr(e, "direction").ToUpperInvariant() switch { "IN" => true, "OUT" => false, _ => stated > 0 };
                var amount = incoming ? Math.Abs(stated) : -Math.Abs(stated);
                var other = Attr(e, "account") is { Length: > 2 } account && account != "--" ? $" {(incoming ? "from" : "to")} {account}" : string.Empty;
                var description = $"Internal (Transfer{other})";
                // Najbliższy datą z pasujących (dwa jednakowe przelewy w kilka dni - każdy ze swoim bliźniakiem).
                var twin = (sections.TryGetValue("Deposits & Withdrawals", out var deposits) ? deposits : [])
                    .Select(r => (Row: r, Settled: ParseDate(r.GetValueOrDefault("Settle Date") ?? string.Empty)))
                    .Where(c => !taken.Contains(c.Row) && c.Row.GetValueOrDefault("Currency") == currency
                                && Math.Abs(Number(c.Row.GetValueOrDefault("Amount") ?? string.Empty) - amount) <= 0.005m
                                && c.Settled is { } settled && Math.Abs(settled.DayNumber - day.DayNumber) <= CashTransferDays)
                    .OrderBy(c => Math.Abs(c.Settled!.Value.DayNumber - day.DayNumber)).Select(c => c.Row).FirstOrDefault();
                if (twin is not null)
                {
                    twin["Description"] = description;
                    taken.Add(twin);
                    continue;
                }

                Add("Deposits & Withdrawals", ("Currency", currency), ("Settle Date", date), ("Description", description), ("Amount", Text(amount)));
                taken.Add(sections["Deposits & Withdrawals"][^1]);
            }
        }

        private string TransferDate(XElement transfer) => Stamp(First(Attr(transfer, "date"), Attr(transfer, "dateTime"), Attr(transfer, "reportDate")), dateOnly: true);

        // ---- Stan na koniec okresu i gotówka z jego początku: pozycje początkowe importer wylicza z nich i z transakcji okresu ----

        private void OpenPositions()
        {
            // Wiersze zbiorcze, a bez nich - suma partii.
            var rows = Items("OpenPositions").Where(e => Attr(e, "symbol").Length > 0).ToList();
            var summaries = rows.Where(e => Level(e) == "SUMMARY").ToList();
            foreach (var group in (summaries.Count > 0 ? summaries : rows.Where(e => Level(e) == "LOT")).GroupBy(e => $"{Attr(e, "symbol")}|{Attr(e, "currency")}"))
            {
                var first = group.First();
                // Pozycja krótka ma ilość ujemną także wtedy, gdy raport podaje ją bez znaku z oznaczeniem strony.
                var sign = Attr(first, "side").Equals("Short", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
                Add("Open Positions",
                    ("DataDiscriminator", "Summary"),
                    ("Asset Category", Category(Attr(first, "assetCategory"))),
                    ("Currency", Attr(first, "currency")),
                    ("Symbol", SymbolOf(first)),
                    ("Quantity", Text(sign * Math.Abs(group.Sum(e => Number(Attr(e, "position")))))),
                    ("Mult", IsOption(first) ? Attr(first, "multiplier") : string.Empty),
                    ("Cost Basis", Text(group.Sum(e => Number(Attr(e, "costBasisMoney"))))),
                    ("Close Price", Attr(first, "markPrice")));
                Describe(first);
            }
        }

        private void CashReport()
        {
            foreach (var e in Items("CashReport").Where(e => Attr(e, "currency").Length == 3))
            {
                Add("Cash Report", ("Currency Summary", "Starting Cash"), ("Currency", Attr(e, "currency")), ("Total", Attr(e, "startingCash")));
                Add("Cash Report", ("Currency Summary", "Ending Cash"), ("Currency", Attr(e, "currency")), ("Total", Attr(e, "endingCash")));
            }
        }

        // ---- Financial Instrument Information: z sekcji SecuritiesInfo, a dla walorów spoza niej - z wierszy operacji ----

        private readonly Dictionary<string, XElement> described = new(StringComparer.OrdinalIgnoreCase);
        // Wiersze operacji gotówkowych: giełda i ISIN waloru, ale „description” to opis operacji, nie nazwa spółki.
        private readonly Dictionary<string, XElement> mentioned = new(StringComparer.OrdinalIgnoreCase);

        private void Describe(XElement row, bool named = true)
        {
            if (Attr(row, "symbol") is { Length: > 0 } symbol && (Attr(row, "assetCategory").Equals("STK", StringComparison.OrdinalIgnoreCase) || IsOption(row)))
            {
                (named ? described : mentioned).TryAdd(symbol, row);
            }
        }

        private void Instruments()
        {
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in Items("SecuritiesInfo").Concat(described.Values).Concat(mentioned.Values).Where(e => Attr(e, "symbol").Length > 0 && listed.Add(Attr(e, "symbol"))))
            {
                Add("Financial Instrument Information",
                    ("Asset Category", Category(Attr(e, "assetCategory"))),
                    ("Symbol", Attr(e, "symbol")),
                    ("Description", mentioned.ContainsValue(e) ? string.Empty : Attr(e, "description")),
                    ("Security ID", First(Attr(e, "isin"), Attr(e, "securityIDType").Equals("ISIN", StringComparison.OrdinalIgnoreCase) ? Attr(e, "securityID") : "")),
                    ("Listing Exch", Attr(e, "listingExchange")),
                    ("Multiplier", IsOption(e) ? Attr(e, "multiplier") : string.Empty),
                    ("Type", Attr(e, "subCategory")));
            }
        }

        // ---- Zapis wartości ----

        private void Add(string section, params (string Column, string Value)[] cells)
        {
            if (!sections.TryGetValue(section, out var rows))
            {
                sections[section] = rows = [];
            }

            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (column, value) in cells)
            {
                // Pusta wartość jak brak kolumny - importer bierze wtedy wartość domyślną (np. walutę konta).
                if (value.Length > 0)
                {
                    row[column] = value;
                }
            }

            rows.Add(row);
        }

        private static string First(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? string.Empty;

        private static decimal Number(string value) =>
            decimal.TryParse(value.Replace(",", string.Empty, StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : 0m;

        /// <summary>Liczba bez zer końcowych - suma kilku wierszy zapisana tak, jak raport zapisuje pojedynczą wartość.</summary>
        private static string Text(decimal value) => (value / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

        private static DateOnly? ParseDate(string value) =>
            DateOnly.TryParseExact(value, ["yyyyMMdd", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

        /// <summary>
        /// Data z raportu („yyyyMMdd;HHmmss”, „yyyyMMdd”, także z myślnikami i dwukropkami) w zapisie Activity Statement: „yyyy-MM-dd, HH:mm:ss”
        /// albo sam dzień. Nieodczytana wartość daje pusty tekst i zwiększa licznik <see cref="UnreadableDates"/>.
        /// </summary>
        private string Stamp(string value, bool dateOnly = false, string fallback = "")
        {
            value = First(value, fallback);
            if (value.Length == 0)
            {
                return string.Empty;
            }

            var cut = value.IndexOfAny(DateTimeSeparators);
            if (ParseDate(cut < 0 ? value : value[..cut]) is not { } date)
            {
                UnreadableDates++;
                return string.Empty;
            }

            var digits = cut < 0 ? string.Empty : new string(value[(cut + 1)..].Where(char.IsAsciiDigit).Take(6).ToArray());
            return dateOnly || digits.Length < 6
                ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : $"{date:yyyy-MM-dd}, {digits[..2]}:{digits[2..4]}:{digits[4..]}";
        }
    }
}
