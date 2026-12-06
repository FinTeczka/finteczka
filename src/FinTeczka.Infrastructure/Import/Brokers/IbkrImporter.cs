using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Import Activity Statement z Interactive Brokers (CSV). Obsługiwane sekcje: Trades (akcje/ETF, opcje i AutoFX, bez par
/// anulowanych), Dividends + Withholding Tax, Deposits &amp; Withdrawals, Fees, Interest, Corporate Actions (splity
/// i spin-offy), Transfers (przeniesienia papierów), Financial Instrument Information (ISIN, giełda). Stan początkowy
/// (Cash Report „Starting Cash”, pozycje z Open Positions lub Mark-to-Market Performance Summary) jest oznaczany do importu na życzenie.
/// </summary>
public sealed partial class IbkrImporter : ITransactionImporter
{
    public string Key => "ibkr";
    public string DisplayName => "Interactive Brokers";
    public string Description => "Activity Statement w formacie CSV (Performance & Reports → Statements → Activity → CSV). Można wczytać kilka kolejnych raportów naraz.";
    public BrokerKind Broker => BrokerKind.InteractiveBrokers;
    public IReadOnlyList<string> FileExtensions => [".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    public string RuleFieldName => "Sekcja i opis (np. „Fees: Other Fees: …”)";

    public IReadOnlyList<ImportRule> DefaultRules =>
    [
        new() { Pattern = "Deposits & Withdrawals", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.DepositOrWithdrawal },
        new() { Pattern = "Fees", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.FeeBySign },
        // Odsetki narosłe zapłacone przy zakupie obligacji - część ceny nabycia (koszt zakupu z tego dnia), a nie opłata.
        new() { Pattern = "Interest: Purchased Accrued Interest", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.PurchaseCost },
        new() { Pattern = "Interest", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.InterestBySign },
    ];

    public IReadOnlyList<ImportRuleInfo> FixedRules =>
    [
        new("sekcja Trades: akcje i ETF", "Kupno / Sprzedaż (pary anulowane z kodem „Ca” pomijane)"),
        new("sekcja Trades: opcje (w próbach)", "Kupno / Sprzedaż w akcjach (kontrakty × mnożnik) z otwarciem albo zamknięciem z kodów O, C, Ep, Ex, A"),
        new("sekcja Trades: Forex", "Wymiana walut (AutoFX tuż przed zakupem); prowizja - Opłata"),
        new("sekcja Trades: fundusze (Mutual Funds)", "Kupno / Sprzedaż funduszu"),
        new("sekcja Trades: obligacje (Bonds)", "Kupno / Sprzedaż - liczba to kwota nominału, cena w % nominału / 100"),
        new("sekcja Corporate Actions: Merged … WITH (akcje za akcje)", "Zamiana akcji (połączenie spółek)"),
        new("sekcja Corporate Actions: Merged … FOR … PER SHARE (gotówka)", "Sprzedaż akcji po cenie z przejęcia"),
        new("sekcja Corporate Actions: Rights Issue", "Przyjęcie praw poboru z kosztem 0"),
        new("sekcja Corporate Actions: Bond Maturity", "Wykup obligacji"),
        new("sekcja Dividends: ujemna „Payment in Lieu”", "Opłata (płatność zastępcza dywidendy zapłacona)"),
        new("sekcje Dividends + Withholding Tax", "Dywidenda z podatkiem u źródła"),
        new("sekcja Deposits & Withdrawals: „Internal …” (na inne konto IB)", "przelew własny, gdy oba wyciągi są w imporcie; inaczej Wpłata / Wypłata"),
        new("sekcja Corporate Actions: Split / Spinoff", "Split / Wydzielenie (spin-off) z kosztem jak w IB"),
        new("sekcja Transfers", "Przeniesienie papierów (z drugą stroną w imporcie) albo Przyjęcie / Wydanie papierów"),
        new("sekcja Grant Activity", "Przyjęcie akcji przyznanych przez IB (koszt z dnia nabycia praw)"),
    ];

    private static readonly HashSet<string> UsExchanges = new(StringComparer.OrdinalIgnoreCase)
        { "NASDAQ", "NYSE", "ARCA", "AMEX", "BATS", "NYSEARCA", "NMS", "ISLAND", "IEX", "PINK" };

    [GeneratedRegex(@"^(?<symbol>[^(]+)\((?<isin>[A-Z]{2}[A-Z0-9]{9}\d)\)")]
    private static partial Regex SymbolIsinRegex();

    [GeneratedRegex(@"Split (?<new>[\d.]+) for (?<old>[\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex SplitRegex();

    /// <summary>„PRNT(US0000000003) Spinoff  1 for 4 (CHLD, CHILD CORP-W/I, US0000000004)”.</summary>
    [GeneratedRegex(@"Spin-?off\s+(?<new>[\d.]+)\s+for\s+(?<old>[\d.]+)\s*\((?<symbol>[^,()]+),[^()]*?(?<isin>[A-Z]{2}[A-Z0-9]{9}\d)\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex SpinoffRegex();

    /// <summary>„VMW(US9285634021) Merged(Acquisition) WITH US11135F1012 252 FOR 1000 (AVGO, BROADCOM INC, US11135F1012)” - akcje za akcje.</summary>
    [GeneratedRegex(@"Merged\([^)]*\)\s+WITH\s+(?<isin>[A-Z]{2}[A-Z0-9]{9}\d)\s+(?<new>[\d.]+)\s+FOR\s+(?<old>[\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MergerRegex();

    /// <summary>„ABC(US0000000001) Merged(Acquisition) FOR USD 25.50 PER SHARE (…)” - przejęcie za gotówkę.</summary>
    [GeneratedRegex(@"Merged\([^)]*\)\s+FOR\s+(?<currency>[A-Z]{3})\s+(?<price>[\d.]+)\s+PER\s+SHARE", RegexOptions.IgnoreCase)]
    private static partial Regex CashMergerRegex();

    /// <summary>„ABC(US0000000001) Subscribable Rights Issue  1 for 1 (ABC.RT, ABC CORP - RIGHTS, US0000000019)”.</summary>
    [GeneratedRegex(@"Rights\s+Issue\s+(?<new>[\d.]+)\s+for\s+(?<old>[\d.]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RightsRegex();

    /// <summary>Walor w nawiasie na końcu opisu operacji korporacyjnej: „(AVGO, BROADCOM INC, US11135F1012)”.</summary>
    [GeneratedRegex(@"\((?<symbol>[^,()]+),[^()]*?(?<isin>[A-Z]{2}[A-Z0-9]{9}\d)?\s*\)\s*$")]
    private static partial Regex TrailingSecurityRegex();

    /// <summary>Nabycie praw do akcji przyznanych przez IB: identyfikator operacji przyznania i wartość z dnia nabycia praw.</summary>
    private sealed record GrantVesting(string GrantId, DateOnly VestedOn, decimal Price, decimal Value);

    /// <summary>„Vesting” akcji przyznanych w innym wyciągu - do zastosowania przy imporcie kilku wyciągów razem.</summary>
    private static readonly ConditionalWeakTable<ImportParseResult, List<GrantVesting>> PendingVestings = [];

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse(CsvTools.Decode(ms.ToArray()), fileName);
    }

    /// <summary>Kilka wyciągów naraz: koszt akcji przyznanych przez IB wg nabycia praw z późniejszego wyciągu, potem scalenie.</summary>
    public async Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default)
    {
        var parts = new List<ImportParseResult>();
        foreach (var file in files)
        {
            using var stream = new MemoryStream(file.Content);
            parts.Add(await ParseAsync(stream, file.FileName, ct));
        }

        var pending = parts.SelectMany(p => PendingVestings.TryGetValue(p, out var v) ? v : []).ToList();
        foreach (var part in parts)
        {
            pending = ApplyVestings(part, pending);
        }

        return parts.Count == 1 ? parts[0] : ImportParseResult.Merge(parts);
    }

    /// <summary>Ustawia koszt akcji przyznanych przez IB na wartość z dnia nabycia praw; zwraca nabycia praw bez operacji przyznania.</summary>
    private static List<GrantVesting> ApplyVestings(ImportParseResult result, List<GrantVesting> vestings)
    {
        var unmatched = new List<GrantVesting>();
        foreach (var vesting in vestings)
        {
            var index = result.Transactions.FindIndex(t => t.Type == TransactionType.DeliveryIn && t.ExternalId is { } id
                && (id == vesting.GrantId || id.StartsWith(vesting.GrantId + "#", StringComparison.Ordinal)));
            if (index < 0)
            {
                unmatched.Add(vesting);
                continue;
            }

            var grant = result.Transactions[index];
            result.Transactions[index] = grant with
            {
                Price = vesting.Price,
                GrossAmount = vesting.Value,
                Note = $"Akcje przyznane przez IB - koszt wg wartości z dnia nabycia praw {vesting.VestedOn:dd.MM.yyyy} (jak w IB)",
            };
        }

        return unmatched;
    }

    public ImportParseResult Parse(string text, string fileName) => ParseSections(ReadSections(text), fileName);

    /// <summary>
    /// Operacje z sekcji raportu (nazwa sekcji → wiersze: nazwa kolumny → wartość, jak w Activity Statement). Wspólne dla raportu CSV
    /// i pliku Flex Query (<see cref="IbkrFlexImporter"/> układa swoje dane w te same sekcje i kolumny).
    /// </summary>
    internal ImportParseResult ParseSections(Dictionary<string, List<Dictionary<string, string>>> sections, string fileName)
    {
        if (!sections.ContainsKey("Statement") && !sections.ContainsKey("Trades") && !sections.ContainsKey("Account Information"))
        {
            throw new DomainException($"{fileName}: to nie jest Activity Statement z Interactive Brokers (brak sekcji Statement/Trades).");
        }

        // Raport kilku kont (np. łączony dla kont rodziny) miesza operacje - import przypisałby wszystko jednemu kontu.
        var accountsInFile = (sections.TryGetValue("Account Information", out var infoRows) ? infoRows : [])
            .Where(r => r.GetValueOrDefault("Field Name") == "Account").Select(r => r.GetValueOrDefault("Field Value")?.Trim())
            .Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (accountsInFile.Count > 1)
        {
            throw new DomainException($"{fileName}: raport obejmuje kilka kont ({string.Join(", ", accountsInFile)}) - pobierz w IB osobny raport dla każdego " +
                                      "konta (bez łączenia kont).");
        }

        // Raport CSV i plik Flex Query uzupełniają się na jednym koncie - operacje gotówkowe mają w nich inne opisy, a z nimi identyfikatory.
        var result = new ImportParseResult { Source = "Interactive Brokers", MatchExistingByContent = true };
        var ids = new RowIds();
        var info = Fields(sections, "Account Information");
        var accountId = info.GetValueOrDefault("Account") ?? "IBKR";
        var baseCurrency = info.GetValueOrDefault("Base Currency") ?? Currencies.Usd;
        var accountKey = $"ibkr-{accountId}";
        var statement = Fields(sections, "Statement");
        ParsePeriod(statement.GetValueOrDefault("Period"), result);
        var periodStart = (result.PeriodFrom ?? DateOnly.FromDateTime(DateTime.Today)).ToDateTime(new TimeOnly(0, 0));

        var currencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { baseCurrency };
        var instruments = new Dictionary<string, ImportedInstrument>(StringComparer.OrdinalIgnoreCase);
        var details = Rows(sections, "Financial Instrument Information")
            .Where(r => r.GetValueOrDefault("Symbol") is { Length: > 0 })
            .GroupBy(r => r["Symbol"]).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // Opcje w Financial Instrument Information: Symbol to symbol OCC („AFSI  170915P00010000”), Description - symbol z Trades
        // („AFSI 15SEP17 10.0 P”), do tego mnożnik.
        var optionDetails = Rows(sections, "Financial Instrument Information")
            .Where(r => IsOption(r.GetValueOrDefault("Asset Category")))
            .SelectMany(r => new[] { r.GetValueOrDefault("Description"), r.GetValueOrDefault("Symbol") }.OfType<string>().Where(k => k.Length > 0).Select(k => (Key: k, Row: r)))
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Row, StringComparer.OrdinalIgnoreCase);

        string Cash(string currency)
        {
            currencies.Add(currency);
            return $"{accountKey}-cash-{currency}";
        }

        var secKey = $"{accountKey}-sec";

        // Ten sam symbol IB w dwóch walutach (np. IWDA na AEB w EUR i na LSE w USD) to dwa walory - drugi dostaje klucz z walutą.
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // symbol|waluta -> klucz instrumentu
        var symbolOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // klucz instrumentu -> symbol
        string KeyOf(string symbol, string currency) => keys.TryGetValue($"{symbol}|{currency}", out var key) ? key
            : instruments.ContainsKey(symbol) ? $"{symbol}:{currency}" : symbol;

        // anyCurrency: waluta nieznana (np. akcje przyznane przez IB) - istniejący walor o tym symbolu; kind - rodzaj z kategorii wiersza.
        ImportedInstrument Instrument(string symbol, string currency, string? isin = null, bool anyCurrency = false, InstrumentType? kind = null)
        {
            if (anyCurrency && instruments.TryGetValue(symbol, out var any))
            {
                return any;
            }

            var key = KeyOf(symbol, currency);
            if (instruments.TryGetValue(key, out var existing))
            {
                return existing;
            }

            details.TryGetValue(symbol, out var d);
            isin ??= d?.GetValueOrDefault("Security ID");
            var exchange = d?.GetValueOrDefault("Listing Exch");
            var usListed = exchange is not null ? UsExchanges.Contains(exchange) : currency == Currencies.Usd;
            var type = kind
                       ?? (IsBond(d?.GetValueOrDefault("Asset Category")) ? InstrumentType.Bond
                           : IsFund(d?.GetValueOrDefault("Asset Category")) ? InstrumentType.Fund
                           : (d?.GetValueOrDefault("Type") ?? string.Empty).Contains("ETF", StringComparison.OrdinalIgnoreCase) ? InstrumentType.Etf
                           : InstrumentType.Stock);
            // Obligacja: symbol jak w raporcie („T 2 1/4 11/15/27”), bez notowań Yahoo; liczba sztuk to kwota nominału (nominał jednej sztuki 1),
            // kurs w procentach nominału.
            // Fundusz z USA (giełda FUNDSERV to obrót przez agenta, nie notowanie) - notowania Yahoo po symbolu, jak VFIAX.
            var bond = type == InstrumentType.Bond;
            var usFund = type == InstrumentType.Fund && currency.Equals(Currencies.Usd, StringComparison.OrdinalIgnoreCase);
            usListed = !bond && (usListed || usFund);
            var instrument = new ImportedInstrument(key, bond ? symbol.Trim() : symbol.Replace(' ', '.'), d?.GetValueOrDefault("Description") ?? symbol, currency, type,
                string.IsNullOrWhiteSpace(isin) ? null : isin, usListed ? symbol.Trim().Replace(' ', '-') : null,
                usListed && !usFund ? exchange ?? "US" : exchange, isin is { Length: >= 2 } ? isin[..2] : null) { NominalValue = bond ? 1m : null };
            instruments[key] = instrument;
            keys[$"{symbol}|{currency}"] = key;
            symbolOf[key] = symbol;
            return instrument;
        }

        // Warunki opcji z symbolu raportu (opis IB albo OCC) i mnożnik z wiersza albo z Financial Instrument Information (domyślnie 100).
        OptionContract? Contract(string symbol, Dictionary<string, string>? row = null)
        {
            optionDetails.TryGetValue(symbol, out var d);
            var multiplier = Num(row?.GetValueOrDefault("Multiplier") ?? row?.GetValueOrDefault("Mult") ?? d?.GetValueOrDefault("Multiplier"));
            multiplier = multiplier > 0 ? multiplier : OptionContract.DefaultMultiplier;
            return OptionContract.TryParseIb(symbol, multiplier, out var contract) || OptionContract.TryParseOcc(symbol, multiplier, out contract)
                   || OptionContract.TryParseIb(d?.GetValueOrDefault("Description"), multiplier, out contract)
                   || OptionContract.TryParseOcc(d?.GetValueOrDefault("Symbol"), multiplier, out contract)
                ? contract
                : null;
        }

        // Opcja: klucz i symbol z warunków („AMAT 18AUG17 37.0 P” i „AMAT 18AUG17 37 P” to ten sam walor); opcje z USA - notowania Yahoo po OCC.
        var optionKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        ImportedInstrument OptionInstrument(string symbol, OptionContract contract, string currency)
        {
            var key = contract.IbSymbol;
            if (!instruments.TryGetValue(key, out var instrument))
            {
                var exchange = optionDetails.GetValueOrDefault(symbol)?.GetValueOrDefault("Listing Exch");
                instrument = new ImportedInstrument(key, contract.IbSymbol, contract.DisplayName, currency, InstrumentType.Option,
                    QuoteSymbol: currency.Equals(Currencies.Usd, StringComparison.OrdinalIgnoreCase) ? contract.OccSymbol : null,
                    Exchange: string.IsNullOrWhiteSpace(exchange) ? null : exchange) { Option = contract };
                instruments[key] = instrument;
                optionKeys.Add(key);
            }

            symbolOf.TryAdd(key, symbol);
            keys.TryAdd($"{symbol}|{currency}", key);
            return instrument;
        }

        // --- Transakcje ---
        var periodTrades = new List<(string Symbol, decimal Quantity, decimal Basis)>();
        var optionRows = 0;
        var closedOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // opcje z zamknięciem w okresie
        // Zmiany liczby papierów poza transakcjami (przeniesienia, spin-offy) - potrzebne do stanu początkowego.
        var periodMoves = new List<(string Symbol, decimal Quantity)>();
        // Akcje dodane splitem (kolumna Quantity w Corporate Actions) - cofane przy stanie początkowym, koszt bez zmian.
        var periodSplitAdds = new List<(string Symbol, decimal Quantity)>();
        // Koszt spółki macierzystej przeniesiony przy spin-offie na nowe akcje - Open Positions podaje koszt już pomniejszony.
        var spinoffMovedCost = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        // Raport z wierszami zleceń i wykonań (np. dzienny) - tylko zlecenia, bo wykonania je powtarzają; bez zleceń - wykonania.
        var allTradeRows = Rows(sections, "Trades").Where(r => r.ContainsKey("Symbol")).ToList();
        var hasOrders = allTradeRows.Any(r => r.GetValueOrDefault("DataDiscriminator") == "Order");
        var tradeRows = allTradeRows.Where(r => r.GetValueOrDefault("DataDiscriminator") is var kind
                                                && (kind == "Order" || !hasOrders && kind is "Trade" or "Execution" or null)).ToList();
        var cancelled = CancelledTrades(tradeRows);
        foreach (var r in tradeRows.Where(r => !cancelled.Contains(r)))
        {
            var category = r.GetValueOrDefault("Asset Category") ?? string.Empty;
            var currency = r.GetValueOrDefault("Currency") ?? baseCurrency;
            var symbol = r.GetValueOrDefault("Symbol") ?? string.Empty;
            var date = ParseDateTime(r.GetValueOrDefault("Date/Time"));
            var quantity = Num(r.GetValueOrDefault("Quantity"));
            var proceeds = Num(r.GetValueOrDefault("Proceeds"));
            if (date is null || quantity == 0 || symbol.Length == 0)
            {
                continue;
            }

            if (category.Equals("Forex", StringComparison.OrdinalIgnoreCase))
            {
                var pair = symbol.Split('.');
                if (pair.Length != 2)
                {
                    continue;
                }

                var (baseCur, quoteCur) = (pair[0], pair[1]);
                var buyBase = quantity > 0;
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:fx:{CsvTools.Hash(symbol, date, quantity, proceeds)}"),
                    Type = TransactionType.CurrencyExchange,
                    Date = date.Value,
                    CashKey = Cash(buyBase ? quoteCur : baseCur),
                    CounterCashKey = Cash(buyBase ? baseCur : quoteCur),
                    // Kwoty jak w raporcie, bez zaokrąglania do groszy: IB księguje wymiany z ułamkami grosza i z nich liczy saldo
                    // (także to, które przenosi na inne konto) - zaokrąglone wymiany po latach rozjeżdżały saldo o kilka groszy.
                    GrossAmount = buyBase ? Math.Abs(proceeds) : Math.Abs(quantity),
                    CounterAmount = buyBase ? Math.Abs(quantity) : Math.Abs(proceeds),
                    Currency = buyBase ? quoteCur : baseCur,
                    CounterCurrency = buyBase ? baseCur : quoteCur,
                    Note = r.GetValueOrDefault("Code") is { Length: > 0 } code && code.Contains("AFx", StringComparison.Ordinal) ? "AutoFX" : $"Wymiana {symbol}",
                });
                // Prowizja za wymianę - IB pobiera ją w walucie bazowej konta („Comm in USD”).
                var fxCommission = Num(r.GetValueOrDefault($"Comm in {baseCurrency}") ?? r.GetValueOrDefault("Comm/Fee"));
                if (fxCommission < 0)
                {
                    result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = ids.Next($"ibkr:{accountId}:fxfee:{CsvTools.Hash(symbol, date, quantity, fxCommission)}"),
                        Type = TransactionType.Fee,
                        Date = date.Value,
                        CashKey = Cash(baseCurrency),
                        GrossAmount = Math.Abs(fxCommission),
                        Currency = baseCurrency,
                        Note = $"Prowizja za wymianę {symbol}",
                    });
                }

                continue;
            }

            if (IsOption(category))
            {
                if (Contract(symbol, r) is not { } contract)
                {
                    result.Warnings.Add($"Transakcja {symbol} ({category}) - nie rozpoznano warunków opcji (instrument bazowy, termin, cena wykonania), pominięto.");
                    continue;
                }

                optionRows++;
                var option = OptionInstrument(symbol, contract, currency);
                var optionPrice = Num(r.GetValueOrDefault("T. Price"));
                var optionCommission = Num(r.GetValueOrDefault("Comm/Fee") ?? r.GetValueOrDefault($"Comm in {baseCurrency}"));
                periodTrades.Add((option.Key, quantity, Num(r.GetValueOrDefault("Basis"))));
                // Symbol z warunków - ten sam w raporcie CSV i pliku Flex (tam symbol to OCC, a opis - „AAPL 17JAN25 200 C”).
                var optionId = ids.Next($"ibkr:{accountId}:t:{CsvTools.Hash(option.Key, date, quantity, optionPrice)}");
                if (optionCommission > 0)
                {
                    result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = optionId + ":zwrot-prowizji",
                        Type = TransactionType.FeeRefund,
                        Date = date.Value,
                        CashKey = Cash(currency),
                        InstrumentKey = option.Key,
                        GrossAmount = optionCommission,
                        Currency = currency,
                        Note = $"Zwrot prowizji ({symbol})",
                    });
                }

                var codes = Codes(r);
                // „C;O” - jedna transakcja zamyka posiadaną stronę i otwiera przeciwną (np. sprzedaż 3 kontraktów przy 1 kupionym): bez oznaczenia
                // silnik zamyka partie, a nadwyżkę otwiera.
                var effect = codes.Contains("Ep") ? PositionEffect.Expiry
                    : codes.Contains("A") ? PositionEffect.Assignment
                    : codes.Contains("Ex") || codes.Contains("AEx") || codes.Contains("MEx") ? PositionEffect.Exercise
                    : codes.Contains("C") && codes.Contains("O") ? PositionEffect.None
                    : codes.Contains("C") ? PositionEffect.Close
                    : codes.Contains("O") ? PositionEffect.Open
                    : PositionEffect.None;
                if (effect.IsClosing())
                {
                    closedOptions.Add(option.Key);
                }

                // Liczba w akcjach (kontrakty × mnożnik), kurs za akcję - kwota jak w raporcie (kontrakty × kurs × mnożnik).
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = optionId,
                    Type = quantity > 0 ? TransactionType.Buy : TransactionType.Sell,
                    Date = date.Value,
                    CashKey = Cash(currency),
                    SecuritiesKey = secKey,
                    InstrumentKey = option.Key,
                    Quantity = Math.Abs(quantity) * contract.Multiplier,
                    Price = optionPrice,
                    PriceCurrency = currency,
                    GrossAmount = Math.Abs(proceeds),
                    Fee = Math.Max(0, -optionCommission),
                    Currency = currency,
                    PositionEffect = effect,
                    Note = effect switch
                    {
                        PositionEffect.Expiry => $"Wygaśnięcie opcji ({Contracts(quantity)})",
                        PositionEffect.Assignment => $"Przydzielenie opcji ({Contracts(quantity)}) - akcje po cenie wykonania osobną operacją",
                        PositionEffect.Exercise => $"Wykonanie opcji ({Contracts(quantity)}) - akcje po cenie wykonania osobną operacją",
                        _ => codes.Contains("Ca") ? "Anulowanie transakcji z wcześniejszego raportu" : Contracts(quantity),
                    },
                });
                continue;
            }

            if (IsBond(category))
            {
                var bond = Instrument(symbol, currency, kind: InstrumentType.Bond);
                var percent = Num(r.GetValueOrDefault("T. Price"));
                var bondCommission = Num(r.GetValueOrDefault("Comm/Fee") ?? r.GetValueOrDefault($"Comm in {baseCurrency}"));
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:t:{CsvTools.Hash(symbol, date, quantity, percent)}"),
                    Type = quantity > 0 ? TransactionType.Buy : TransactionType.Sell,
                    Date = date.Value,
                    CashKey = Cash(currency),
                    SecuritiesKey = secKey,
                    InstrumentKey = bond.Key,
                    Quantity = Math.Abs(quantity),
                    Price = percent / 100m,
                    PriceCurrency = currency,
                    GrossAmount = Math.Abs(proceeds),
                    Fee = Math.Max(0, -bondCommission),
                    Currency = currency,
                    Note = $"Obligacja: {Math.Abs(quantity).ToString("#,0.##", CultureInfo.InvariantCulture)} nominału po {percent.ToString("0.####", CultureInfo.InvariantCulture)}% - odsetki narosłe osobno (sekcja Interest)",
                });
                continue;
            }

            if (!IsStock(category))
            {
                result.Warnings.Add($"Transakcja {symbol} ({category}) - kategoria nieobsługiwana, pominięto.");
                continue;
            }

            var instrument = Instrument(symbol, currency, kind: IsFund(category) ? InstrumentType.Fund : null);
            var price = Num(r.GetValueOrDefault("T. Price"));
            var commission = Num(r.GetValueOrDefault("Comm/Fee") ?? r.GetValueOrDefault($"Comm in {baseCurrency}"));
            var basis = Num(r.GetValueOrDefault("Basis"));
            periodTrades.Add((instrument.Key, quantity, basis));
            var tradeId = ids.Next($"ibkr:{accountId}:t:{CsvTools.Hash(symbol, date, quantity, price)}");
            if (commission > 0)
            {
                // Dodatnie Comm/Fee to zwrot prowizji (np. anulowanie „Ca” transakcji z wcześniejszego wyciągu) - osobno, nie obcinany do zera.
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = tradeId + ":zwrot-prowizji",
                    Type = TransactionType.FeeRefund,
                    Date = date.Value,
                    CashKey = Cash(currency),
                    InstrumentKey = instrument.Key,
                    GrossAmount = commission,
                    Currency = currency,
                    Note = $"Zwrot prowizji ({symbol})",
                });
            }

            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = tradeId,
                Type = quantity > 0 ? TransactionType.Buy : TransactionType.Sell,
                Date = date.Value,
                CashKey = Cash(currency),
                SecuritiesKey = secKey,
                InstrumentKey = instrument.Key,
                Quantity = Math.Abs(quantity),
                Price = price,
                PriceCurrency = currency,
                GrossAmount = Math.Abs(proceeds),
                Fee = Math.Max(0, -commission),
                Currency = currency,
                Note = Codes(r).Contains("Ca") ? "Anulowanie transakcji z wcześniejszego raportu"
                    : Codes(r).Contains("LF") ? "Sprzedaż ułamka akcji przez IB"
                    : Codes(r).Contains("P") ? "Częściowe wykonanie zlecenia" : null,
            });
        }

        // AutoFX finansuje transakcję z tej samej chwili (IB podaje ten sam albo sekundę późniejszy czas) - wymiana tuż przed
        // zakupem, żeby saldo waluty nie schodziło chwilowo poniżej zera.
        for (var i = 0; i < result.Transactions.Count; i++)
        {
            var fx = result.Transactions[i];
            if (fx is not { Type: TransactionType.CurrencyExchange, Note: "AutoFX" })
            {
                continue;
            }

            var funded = result.Transactions.Where(t => t.Type == TransactionType.Buy && t.Currency == fx.CounterCurrency && t.Date <= fx.Date && fx.Date - t.Date <= TimeSpan.FromSeconds(5))
                .Select(t => (DateTime?)t.Date).Min();
            if (funded is { } at)
            {
                result.Transactions[i] = fx with { Date = at.AddSeconds(-1) };
            }
        }

        // --- Dywidendy + podatek u źródła (sumowane ze znakiem w ramach symbolu, dnia i waluty) ---
        var taxes = Rows(sections, "Withholding Tax").Where(r => r.GetValueOrDefault("Date") is { Length: > 0 })
            .Select(r => (Key: IncomeKey(r), Amount: Num(r.GetValueOrDefault("Amount")), Row: r)).ToList();
        foreach (var group in Rows(sections, "Dividends").Where(r => r.GetValueOrDefault("Date") is { Length: > 0 }).GroupBy(IncomeKey))
        {
            var first = group.First();
            var gross = group.Sum(r => Num(r.GetValueOrDefault("Amount")));
            var (symbol, isin) = SymbolAndIsin(first.GetValueOrDefault("Description"));
            var matched = taxes.Where(t => t.Key == group.Key).ToList();
            var matchedSum = matched.Sum(t => t.Amount);
            // Pominięta dywidenda albo zwrot większy niż pobrany podatek (pole Tax nie może być ujemne): wiersze podatku zostają na liście
            // i niżej zapisują się jako osobne operacje Tax/TaxRefund, zamiast przepaść.
            if (gross <= 0 || matchedSum > 0)
            {
                matched = [];
            }
            else
            {
                taxes.RemoveAll(t => t.Key == group.Key);
            }

            // Ujemna płatność zastępcza: posiadacz pozycji krótkiej (albo pożyczonych akcji) płaci równowartość dywidendy - koszt, nie korekta.
            if (gross < 0 && matchedSum == 0 && group.All(r => (r.GetValueOrDefault("Description") ?? string.Empty).Contains("Lieu", StringComparison.OrdinalIgnoreCase)))
            {
                var paidCurrency = first.GetValueOrDefault("Currency") ?? baseCurrency;
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:pil:{CsvTools.Hash(group.Key, gross)}"),
                    Type = TransactionType.Fee,
                    Date = ParseDate(first.GetValueOrDefault("Date"))!.Value.ToDateTime(new TimeOnly(12, 0)),
                    CashKey = Cash(paidCurrency),
                    InstrumentKey = symbol.Length > 0 ? Instrument(symbol, paidCurrency, isin).Key : null,
                    GrossAmount = -gross,
                    Currency = paidCurrency,
                    Note = $"Płatność zastępcza dywidendy zapłacona (Payment in Lieu) - {first.GetValueOrDefault("Description")}",
                });
                continue;
            }

            if (gross <= 0)
            {
                result.Warnings.Add($"Dywidenda {symbol} ({group.Key}): suma korekt {gross:0.##} - pominięto, zweryfikuj ręcznie."
                                    + (matchedSum != 0 ? $" Podatek u źródła z tego dnia ({matchedSum:0.##}) zapisano jako osobne operacje." : string.Empty));
                continue;
            }

            var currency = first.GetValueOrDefault("Currency") ?? baseCurrency;
            var instrument = symbol.Length > 0 ? Instrument(symbol, currency, isin) : null;
            var description = first.GetValueOrDefault("Description") ?? string.Empty;
            // Składowe: każdy wiersz dywidendy i podatku u źródła. IB księguje korekty z datą wypłaty w wyciągu z okresu ich wprowadzenia -
            // nowszy, nakładający się wyciąg zastąpi zapisaną dywidendę wersją z korektami zamiast jej dublowania albo pominięcia.
            var parts = group.Select(r => (Amount: Num(r.GetValueOrDefault("Amount")), Text: r.GetValueOrDefault("Description")))
                .Select(r => new ImportedPart(ids.Next($"ibkr:{accountId}:dr:{CsvTools.Hash(group.Key, r.Amount, r.Text)}"), r.Amount, false))
                .Concat(matched.Select(t => new ImportedPart(ids.Next($"ibkr:{accountId}:wr:{CsvTools.Hash(t.Key, t.Amount, t.Row.GetValueOrDefault("Description"))}"), t.Amount, true)))
                .ToList();
            // Identyfikator z wcześniejszych wersji importera: hash sumy brutto z wyciągu (sumy częściowe wierszy - wyciąg sprzed korekty).
            var legacy = new List<string>();
            decimal running = 0;
            foreach (var r in group)
            {
                running += Num(r.GetValueOrDefault("Amount"));
                if (running > 0)
                {
                    legacy.Add($"ibkr:{accountId}:d:{CsvTools.Hash(group.Key, running)}");
                }
            }

            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ImportedTransaction.CombineIds(parts.Select(p => p.ExternalId)),
                Parts = parts,
                LegacyIds = legacy,
                Type = TransactionType.Dividend,
                Date = ParseDate(first.GetValueOrDefault("Date"))!.Value.ToDateTime(new TimeOnly(12, 0)),
                CashKey = Cash(currency),
                InstrumentKey = instrument?.Key,
                GrossAmount = gross,
                Tax = Math.Max(0, -matched.Sum(t => t.Amount)),
                Currency = currency,
                Note = description.Contains("Lieu", StringComparison.OrdinalIgnoreCase) ? "Płatność zastępcza (Payment in Lieu)" : null,
            });
        }

        // Korekty, dopłaty i zwroty bez dywidendy z tego dnia - ze spółką z opisu: PIT-38 przypisze je do jej wypłaty albo ostrzeże.
        foreach (var t in taxes)
        {
            var currency = t.Row.GetValueOrDefault("Currency") ?? baseCurrency;
            var (symbol, isin) = SymbolAndIsin(t.Row.GetValueOrDefault("Description"));
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ids.Next($"ibkr:{accountId}:wht:{CsvTools.Hash(t.Key, t.Amount)}"),
                Type = t.Amount < 0 ? TransactionType.Tax : TransactionType.TaxRefund,
                Date = ParseDate(t.Row.GetValueOrDefault("Date"))!.Value.ToDateTime(new TimeOnly(12, 0)),
                CashKey = Cash(currency),
                InstrumentKey = symbol.Length > 0 ? Instrument(symbol, currency, isin).Key : null,
                GrossAmount = Math.Abs(t.Amount),
                Currency = currency,
                Note = t.Row.GetValueOrDefault("Description"),
            });
        }

        // --- Wpłaty i wypłaty, opłaty, odsetki ---
        foreach (var r in Rows(sections, "Deposits & Withdrawals"))
        {
            var date = ParseDate(r.GetValueOrDefault("Settle Date") ?? r.GetValueOrDefault("Date"));
            var amount = Num(r.GetValueOrDefault("Amount"));
            var currency = r.GetValueOrDefault("Currency") ?? string.Empty;
            if (date is null || amount == 0 || currency.Length != 3)
            {
                continue;
            }

            var description = r.GetValueOrDefault("Description") ?? string.Empty;
            // „Internal (Transfer to U…)” - przelew na inne konto IB: identyfikator wspólny z drugą stroną (waluta, dzień, kwota).
            var internalTransfer = description.StartsWith("Internal", StringComparison.OrdinalIgnoreCase);
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ids.Next(internalTransfer
                    ? ImportTransfers.LegId($"ibkr:{accountId}", $"cash:{currency}:{date:yyyyMMdd}:{Math.Abs(amount).ToString("0.########", CultureInfo.InvariantCulture)}")
                    : $"ibkr:{accountId}:dw:{CsvTools.Hash(date, currency, amount, description)}"),
                Type = amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                Date = date.Value.ToDateTime(new TimeOnly(12, 0)),
                CashKey = Cash(currency),
                GrossAmount = Math.Abs(amount),
                Currency = currency,
                Note = description,
                // Przelew na inne konto IB łączy import - pozostałe wpłaty i wypłaty rozpoznają reguły.
                SourceLabel = internalTransfer ? null : $"Deposits & Withdrawals: {description}",
                RuleDriven = !internalTransfer,
            });
        }

        foreach (var section in new[] { "Fees", "Interest" })
        {
            foreach (var r in Rows(sections, section))
            {
                var date = ParseDate(r.GetValueOrDefault("Date"));
                var amount = Num(r.GetValueOrDefault("Amount"));
                var currency = r.GetValueOrDefault("Currency") ?? string.Empty;
                if (date is null || amount == 0 || currency.Length != 3)
                {
                    continue;
                }

                // Odsetki narosłe zapłacone przy zakupie obligacji: obligacja z opisu - reguła „koszt zakupu” doliczy je do jej zakupu z tego dnia.
                const string accruedPrefix = "Purchased Accrued Interest";
                var text = r.GetValueOrDefault("Description") ?? string.Empty;
                var accruedFor = text.StartsWith(accruedPrefix, StringComparison.OrdinalIgnoreCase) ? text[accruedPrefix.Length..].Split('(')[0].Trim() : null;
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:{section.ToLowerInvariant()}:{CsvTools.Hash(date, currency, amount, r.GetValueOrDefault("Description"))}"),
                    Type = amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                    Date = date.Value.ToDateTime(new TimeOnly(12, 0)),
                    CashKey = Cash(currency),
                    GrossAmount = Math.Abs(amount),
                    Currency = currency,
                    Note = r.GetValueOrDefault("Description"),
                    SourceLabel = $"{section}: {r.GetValueOrDefault("Description")}",
                    RuleDriven = true,
                    RuleInstrument = accruedFor is { Length: > 0 }
                        ? instruments.Values.FirstOrDefault(i => i.Type == InstrumentType.Bond && i.Symbol.Equals(accruedFor, StringComparison.OrdinalIgnoreCase))
                        : null,
                });
            }
        }

        var endPositionRows = Rows(sections, "Open Positions")
            .Where(r => r.GetValueOrDefault("DataDiscriminator") == "Summary" && IsStock(r.GetValueOrDefault("Asset Category"))).ToList();
        var endOptionRows = Rows(sections, "Open Positions")
            .Where(r => r.GetValueOrDefault("DataDiscriminator") is "Summary" or null && IsOption(r.GetValueOrDefault("Asset Category"))
                        && r.GetValueOrDefault("Symbol") is { Length: > 0 }).ToList();

        // --- Splity i spin-offy ---
        foreach (var r in Rows(sections, "Corporate Actions").Where(r => r.GetValueOrDefault("Description") is { Length: > 0 }))
        {
            var description = r["Description"];
            var split = SplitRegex().Match(description);
            var (symbol, isin) = SymbolAndIsin(description);
            var date = ParseDateTime(r.GetValueOrDefault("Date/Time")) ?? ParseDate(r.GetValueOrDefault("Report Date"))?.ToDateTime(TimeOnly.MinValue);
            var spinoff = SpinoffRegex().Match(description);
            var received = Num(r.GetValueOrDefault("Quantity"));
            if (spinoff.Success && date is not null && received > 0)
            {
                // Akcje nowej spółki bez zapłaty - część kosztu spółki macierzystej przechodzi na nie (jak u IB). Koszt na akcję
                // z raportu: z pierwszego zbycia nowych akcji („Basis”) albo z ich Open Positions; bez niego koszt zostaje w spółce macierzystej.
                var currency = r.GetValueOrDefault("Currency") ?? baseCurrency;
                var parent = Instrument(symbol, currency, isin);
                var child = Instrument(spinoff.Groups["symbol"].Value.Trim(), currency, spinoff.Groups["isin"].Value);
                // Z pierwszego zbycia: koszt akcji z pierwszej partii (FIFO) - udział kosztu wyliczy silnik z tej partii;
                // z Open Positions: średni koszt wszystkich nowych akcji - wtedy znany jest cały przeniesiony koszt.
                var (perShare, fromFirstLot) = ChildCostPerShare(spinoff.Groups["symbol"].Value.Trim(), tradeRows.Where(t => !cancelled.Contains(t)), endPositionRows);
                var movedCost = fromFirstLot ? 0 : Math.Round(received * perShare, 2);
                var childPerParent = decimal.Parse(spinoff.Groups["new"].Value, CultureInfo.InvariantCulture) / decimal.Parse(spinoff.Groups["old"].Value, CultureInfo.InvariantCulture);
                periodMoves.Add((child.Key, received));
                if (perShare > 0)
                {
                    spinoffMovedCost[parent.Key] = spinoffMovedCost.GetValueOrDefault(parent.Key) + Math.Round(received * perShare, 2);
                }

                var ratioText = $"{spinoff.Groups["new"].Value} za {spinoff.Groups["old"].Value}";
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:spinoff:{CsvTools.Hash(child.Key, date, received)}"),
                    Type = TransactionType.SpinOff,
                    Date = date.Value,
                    SecuritiesKey = secKey,
                    InstrumentKey = child.Key,
                    RelatedInstrumentKey = parent.Key,
                    Quantity = received,
                    Price = perShare,
                    PriceCurrency = child.Currency,
                    GrossAmount = movedCost,
                    Currency = child.Currency,
                    SplitRatio = childPerParent,
                    Note = perShare > 0
                        ? $"Spin-off z {symbol} ({ratioText}) - część kosztu {symbol} przechodzi na {child.Key} jak w IB, partie zachowują daty nabycia"
                        : $"Spin-off z {symbol} ({ratioText}) - koszt nabycia pozostaje w {symbol}",
                });
                var receivedText = received.ToString("0.####", CultureInfo.InvariantCulture);
                result.Warnings.Add(perShare > 0
                    ? $"Spin-off {symbol} → {child.Key}: {receivedText} szt.; część kosztu {symbol} przechodzi na nowe akcje jak w IB " +
                      $"({perShare.ToString("0.####", CultureInfo.InvariantCulture)} {child.Currency}/szt. {(fromFirstLot ? "z pierwszej partii" : "średnio")}), partie zachowują daty nabycia."
                    : $"Spin-off {symbol} → {child.Key}: {receivedText} szt. z kosztem 0 (raport nie podaje kosztu nowych akcji - cały koszt zostaje w {symbol}). Popraw kwotę w operacji, jeśli znasz podział kosztu.");
                continue;
            }

            var actionCurrency = r.GetValueOrDefault("Currency") ?? baseCurrency;
            var trailing = TrailingSecurityRegex().Match(description);
            var merger = MergerRegex().Match(description);
            if (merger.Success && date is not null && symbol.Length > 0)
            {
                // Wiersz z nowymi akcjami - zamiana wszystkich akcji spółki przejmowanej (koszt i daty nabycia przechodzą); wiersz zdjęcia starych
                // akcji powtarza tę samą zamianę.
                if (received > 0 && trailing.Success)
                {
                    var target = Instrument(trailing.Groups["symbol"].Value.Trim(), actionCurrency, merger.Groups["isin"].Value);
                    var source = Instrument(symbol, actionCurrency, isin);
                    var parity = decimal.Parse(merger.Groups["new"].Value, CultureInfo.InvariantCulture) / decimal.Parse(merger.Groups["old"].Value, CultureInfo.InvariantCulture);
                    periodMoves.Add((target.Key, received));
                    periodMoves.Add((source.Key, -Math.Round(received / parity, 6)));
                    result.Transactions.Add(new ImportedTransaction
                    {
                        ExternalId = ids.Next($"ibkr:{accountId}:merger:{CsvTools.Hash(target.Key, source.Key, date, received)}"),
                        Type = TransactionType.Conversion,
                        Date = date.Value,
                        SecuritiesKey = secKey,
                        InstrumentKey = target.Key,
                        RelatedInstrumentKey = source.Key,
                        Quantity = received,
                        SplitRatio = parity,
                        Currency = actionCurrency,
                        Note = $"Połączenie spółek: {symbol} → {target.Key} ({merger.Groups["new"].Value} za {merger.Groups["old"].Value}) - koszt i daty nabycia przechodzą na nowe akcje",
                    });
                    if (description.Contains(" AND ", StringComparison.OrdinalIgnoreCase))
                    {
                        result.Warnings.Add($"Połączenie spółek {symbol} z dopłatą w gotówce - sprawdź, czy dopłata jest w raporcie i czy część kosztu nie powinna przejść na nią: {description}");
                    }
                }

                continue;
            }

            var cashMerger = CashMergerRegex().Match(description);
            if (cashMerger.Success && date is not null && symbol.Length > 0 && received < 0)
            {
                // Przejęcie za gotówkę - zbycie akcji po cenie z oferty (przychód w części C).
                var taken = Instrument(symbol, actionCurrency, isin);
                var price = decimal.Parse(cashMerger.Groups["price"].Value, CultureInfo.InvariantCulture);
                var paid = Num(r.GetValueOrDefault("Proceeds")) is > 0 and var p ? p : Math.Round(-received * price, 2);
                periodMoves.Add((taken.Key, received));
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:cashmerger:{CsvTools.Hash(taken.Key, date, received)}"),
                    Type = TransactionType.Sell,
                    Date = date.Value,
                    CashKey = Cash(actionCurrency),
                    SecuritiesKey = secKey,
                    InstrumentKey = taken.Key,
                    Quantity = -received,
                    Price = price,
                    PriceCurrency = actionCurrency,
                    GrossAmount = paid,
                    Currency = actionCurrency,
                    Note = $"Przejęcie spółki za gotówkę ({cashMerger.Groups["currency"].Value} {cashMerger.Groups["price"].Value} za akcję)",
                });
                continue;
            }

            var rights = RightsRegex().Match(description);
            if (rights.Success && date is not null && received > 0 && trailing.Success)
            {
                // Prawa poboru przyznane nieodpłatnie - koszt 0 (przy sprzedaży cały przychód jest dochodem).
                var right = Instrument(trailing.Groups["symbol"].Value.Trim(), actionCurrency, trailing.Groups["isin"].Value, kind: InstrumentType.Other);
                periodMoves.Add((right.Key, received));
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:rights:{CsvTools.Hash(right.Key, date, received)}"),
                    Type = TransactionType.DeliveryIn,
                    Date = date.Value,
                    SecuritiesKey = secKey,
                    InstrumentKey = right.Key,
                    Quantity = received,
                    PriceCurrency = actionCurrency,
                    Currency = actionCurrency,
                    Note = $"Prawa poboru z {symbol} ({rights.Groups["new"].Value} za {rights.Groups["old"].Value}) przyznane nieodpłatnie - koszt 0",
                });
                continue;
            }

            if (description.Contains("Maturity", StringComparison.OrdinalIgnoreCase) && date is not null && symbol.Length > 0 && received < 0)
            {
                // Wykup obligacji w terminie - liczba to kwota nominału.
                var bond = Instrument(symbol, actionCurrency, isin, kind: InstrumentType.Bond);
                var paid = Num(r.GetValueOrDefault("Proceeds")) is > 0 and var p ? p : -received;
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = ids.Next($"ibkr:{accountId}:maturity:{CsvTools.Hash(bond.Key, date, received)}"),
                    Type = TransactionType.Redemption,
                    Date = date.Value,
                    CashKey = Cash(actionCurrency),
                    SecuritiesKey = secKey,
                    InstrumentKey = bond.Key,
                    Quantity = -received,
                    Price = Math.Round(paid / -received, 6),
                    PriceCurrency = actionCurrency,
                    GrossAmount = paid,
                    Currency = actionCurrency,
                    Note = "Wykup obligacji w terminie (Bond Maturity)",
                });
                continue;
            }

            if (!split.Success || symbol.Length == 0 || date is null)
            {
                result.Warnings.Add($"Operacja korporacyjna wymaga ręcznej weryfikacji: {description}");
                continue;
            }

            var ratio = decimal.Parse(split.Groups["new"].Value, CultureInfo.InvariantCulture) / decimal.Parse(split.Groups["old"].Value, CultureInfo.InvariantCulture);
            var instrument = Instrument(symbol, r.GetValueOrDefault("Currency") ?? baseCurrency, isin);
            periodSplitAdds.Add((instrument.Key, received));
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ids.Next($"ibkr:{accountId}:split:{CsvTools.Hash(symbol, date, ratio)}"),
                Type = TransactionType.Split,
                Date = date.Value,
                SecuritiesKey = secKey,
                InstrumentKey = instrument.Key,
                SplitRatio = ratio,
                Note = description,
            });
        }

        // --- Akcje przyznane przez IB (Stock Award Grant, np. za wpłatę gotówki) - partia od dnia przyznania, z kosztem równym
        // jego wartości do czasu nabycia praw. Wiersz „Vesting” (te same akcje po roku) ustala koszt na wartość z dnia nabycia
        // praw - jak w Open Positions IB; gdy przyznanie jest we wcześniejszym wyciągu, koszt poprawi import obu wyciągów razem.
        var vestings = new List<GrantVesting>();
        foreach (var r in Rows(sections, "Grant Activity").Where(r => r.GetValueOrDefault("Symbol") is { Length: > 0 } symbol && symbol != "Total"))
        {
            var description = r.GetValueOrDefault("Description") ?? string.Empty;
            var quantity = Num(r.GetValueOrDefault("Quantity"));
            var date = ParseDate(r.GetValueOrDefault("Award Date") ?? r.GetValueOrDefault("Report Date"));
            if (quantity <= 0 || date is null)
            {
                continue;
            }

            if (description.Contains("Vesting", StringComparison.OrdinalIgnoreCase))
            {
                if (ParseDate(r.GetValueOrDefault("Vesting Date") ?? r.GetValueOrDefault("Report Date")) is { } vested)
                {
                    vestings.Add(new GrantVesting($"ibkr:{accountId}:grant:{CsvTools.Hash(r["Symbol"], date, quantity)}", vested,
                        Num(r.GetValueOrDefault("Price")), Num(r.GetValueOrDefault("Value"))));
                }

                continue;
            }

            var symbol = r["Symbol"];
            var instrument = Instrument(symbol, baseCurrency, anyCurrency: true);
            var value = Num(r.GetValueOrDefault("Value"));
            periodMoves.Add((instrument.Key, quantity));
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ids.Next($"ibkr:{accountId}:grant:{CsvTools.Hash(symbol, date, quantity)}"),
                Type = TransactionType.DeliveryIn,
                Date = date.Value.ToDateTime(new TimeOnly(12, 0)),
                SecuritiesKey = secKey,
                InstrumentKey = instrument.Key,
                Quantity = quantity,
                Price = Num(r.GetValueOrDefault("Price")),
                PriceCurrency = instrument.Currency,
                GrossAmount = value,
                Currency = instrument.Currency,
                Note = $"Akcje przyznane przez IB ({description}) - koszt równy wartości z dnia przyznania",
            });
        }

        if (vestings.Count > 0)
        {
            var pending = ApplyVestings(result, vestings);
            if (pending.Count > 0)
            {
                PendingVestings.AddOrUpdate(result, pending);
            }
        }

        // --- Przeniesienia papierów do / z innych kont (np. Inter-Company przy przenosinach konta IB, ACATS) ---
        // Bez skutku podatkowego (bez zysku), wartość wg wyceny z dnia przeniesienia - jak wypłata lub wpłata kapitału.
        foreach (var r in Rows(sections, "Transfers").Where(r => r.GetValueOrDefault("Symbol") is { Length: > 0 }))
        {
            var category = r.GetValueOrDefault("Asset Category") ?? string.Empty;
            var symbol = r["Symbol"];
            var quantity = Num(r.GetValueOrDefault("Qty"));
            var date = ParseDate(r.GetValueOrDefault("Date"));
            if (!IsStock(category))
            {
                result.Warnings.Add($"Przeniesienie {symbol} ({category}) - kategoria nieobsługiwana, pominięto.");
                continue;
            }

            if (quantity == 0 || date is null)
            {
                continue;
            }

            var incoming = r.GetValueOrDefault("Direction") is { Length: > 0 } direction ? direction.Equals("In", StringComparison.OrdinalIgnoreCase) : quantity > 0;
            var currency = r.GetValueOrDefault("Currency") ?? baseCurrency;
            var instrument = Instrument(symbol, currency, kind: IsFund(category) ? InstrumentType.Fund : null);
            var value = Math.Abs(Num(r.GetValueOrDefault("Market Value")));
            var price = value > 0 ? Math.Round(value / Math.Abs(quantity), 6) : Num(r.GetValueOrDefault("Xfer Price"));
            var xferAccount = r.GetValueOrDefault("Xfer Account") is { Length: > 2 } xfer && xfer != "--" ? xfer : null;
            var counterpart = xferAccount is not null ? $" {(incoming ? "z konta" : "na konto")} {xferAccount}" : string.Empty;
            periodMoves.Add((instrument.Key, incoming ? Math.Abs(quantity) : -Math.Abs(quantity)));
            var moved = new ImportedTransaction
            {
                // Identyfikator wspólny z drugą stroną przeniesienia (papier, dzień, ilość) - łączenie w jedno przeniesienie z FIFO.
                ExternalId = ids.Next(ImportTransfers.LegId($"ibkr:{accountId}", $"sec:{symbol}:{date:yyyyMMdd}:{Math.Abs(quantity).ToString("0.########", CultureInfo.InvariantCulture)}")),
                Type = incoming ? TransactionType.DeliveryIn : TransactionType.DeliveryOut,
                // Przyjęcie przed transakcjami dnia, wydanie po nich.
                Date = date.Value.ToDateTime(incoming ? TimeOnly.MinValue : new TimeOnly(23, 59)),
                SecuritiesKey = secKey,
                InstrumentKey = instrument.Key,
                Quantity = Math.Abs(quantity),
                Price = price,
                PriceCurrency = currency,
                GrossAmount = Math.Round(Math.Abs(quantity) * price, 2),
                Currency = currency,
                Note = $"Przeniesienie papierów{counterpart} ({r.GetValueOrDefault("Type") ?? "transfer"}) - wartość z dnia przeniesienia",
            };
            result.Transactions.Add(moved);
        }

        // --- Stan początkowy (na życzenie): saldo gotówki i pozycje sprzed okresu raportu ---
        if (result.PeriodFrom is null)
        {
            // Bez rozpoznanego okresu: początek dnia najwcześniejszej operacji z pliku (nie dzień importu - stan początkowy byłby po
            // transakcjach, a identyfikatory zmieniałyby się z każdym dniem importu).
            var earliest = result.Transactions.Select(t => (DateTime?)t.Date).Min();
            periodStart = (earliest ?? DateTime.Today).Date;
            result.Warnings.Add($"Nie rozpoznano okresu raportu - stan początkowy datowany na {periodStart:yyyy-MM-dd} (najwcześniejsza operacja w pliku).");
        }

        // Saldo końcowe według IB - po imporcie porównywane z saldem z operacji (brakujące operacje, stan początkowy).
        foreach (var r in Rows(sections, "Cash Report").Where(r => r.GetValueOrDefault("Currency Summary") == "Ending Cash"))
        {
            var currency = r.GetValueOrDefault("Currency") ?? string.Empty;
            var amount = Num(r.GetValueOrDefault("Total"));
            if (currency.Length == 3 && result.PeriodTo is { } end && (amount != 0 || currencies.Contains(currency)))
            {
                result.CashBalances.Add(new ImportedCashBalance(Cash(currency), end, amount));
            }
        }

        foreach (var r in Rows(sections, "Cash Report").Where(r => r.GetValueOrDefault("Currency Summary") == "Starting Cash"))
        {
            var currency = r.GetValueOrDefault("Currency") ?? string.Empty;
            var amount = Num(r.GetValueOrDefault("Total"));
            if (currency.Length != 3 || amount == 0)
            {
                continue;
            }

            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"ibkr:{accountId}:open-cash:{currency}:{periodStart:yyyyMMdd}",
                Type = amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                Date = periodStart,
                CashKey = Cash(currency),
                GrossAmount = Math.Abs(amount), // z ułamkami grosza, jak saldo w IB
                Currency = currency,
                Note = "Saldo początkowe z raportu IBKR",
                IsOpeningBalance = true,
            });
        }

        // Pozycje kluczowane walorem (symbol i waluta) - ten sam symbol w dwóch walutach to dwie pozycje.
        var endPositions = endPositionRows
            .GroupBy(r => KeyOf(r["Symbol"], r.GetValueOrDefault("Currency") ?? baseCurrency), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, row) in endPositions)
        {
            symbolOf.TryAdd(key, row["Symbol"]);
        }

        // Stany z początku okresu (Prior Quantity / Prior Price) - także dla pozycji, których na koniec okresu już nie ma. Sekcja nie podaje waluty,
        // więc przy symbolu notowanym w dwóch walutach stan początkowy wynika z Open Positions i transakcji.
        var priorPositions = Rows(sections, "Mark-to-Market Performance Summary")
            .Where(r => IsStock(r.GetValueOrDefault("Asset Category")) && r.GetValueOrDefault("Symbol") is { Length: > 0 })
            .GroupBy(r => r["Symbol"]).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var positionKeys = endPositions.Keys.Concat(periodTrades.Select(t => t.Symbol)).Concat(periodMoves.Select(m => m.Symbol))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        positionKeys.AddRange(priorPositions.Keys.Where(p => positionKeys.All(k => !symbolOf.GetValueOrDefault(k, k).Equals(p, StringComparison.OrdinalIgnoreCase))));
        foreach (var positionKey in positionKeys.Where(k => !optionKeys.Contains(k)))
        {
            var symbol = symbolOf.GetValueOrDefault(positionKey, positionKey);
            endPositions.TryGetValue(positionKey, out var end);
            var prior = positionKeys.Count(k => symbolOf.GetValueOrDefault(k, k).Equals(symbol, StringComparison.OrdinalIgnoreCase)) == 1
                ? priorPositions.GetValueOrDefault(symbol)
                : null;
            var trades = periodTrades.Where(t => t.Symbol.Equals(positionKey, StringComparison.OrdinalIgnoreCase)).ToList();
            var moved = periodMoves.Where(m => m.Symbol.Equals(positionKey, StringComparison.OrdinalIgnoreCase)).Sum(m => m.Quantity);
            var splitAdded = periodSplitAdds.Where(m => m.Symbol.Equals(positionKey, StringComparison.OrdinalIgnoreCase)).Sum(m => m.Quantity);
            // Ilość z początku okresu: każda zmiana w jednostkach ze swojej chwili (przed splitem / po nim), split cofany liczbą dodanych akcji.
            var fromEnd = Num(end?.GetValueOrDefault("Quantity")) - trades.Sum(t => t.Quantity) - moved - splitAdded;
            var startQuantity = prior is not null ? Num(prior.GetValueOrDefault("Prior Quantity")) : fromEnd;
            if (startQuantity <= 0.000001m)
            {
                continue;
            }

            // Koszt z Open Positions i kosztu („Basis”) transakcji okresu, gdy zgadza się z nimi stan początkowy;
            // inaczej (np. pozycja przeniesiona na inne konto) - kurs z początku okresu, bo raport nie podaje kosztu.
            var startCost = Num(end?.GetValueOrDefault("Cost Basis")) - trades.Sum(t => t.Basis) + spinoffMovedCost.GetValueOrDefault(positionKey);
            var note = "Pozycja na początek okresu raportu IBKR (koszt średni, data orientacyjna)";
            if (moved != 0 || Math.Abs(fromEnd - startQuantity) >= 0.0001m || startCost <= 0)
            {
                startCost = startQuantity * Num(prior?.GetValueOrDefault("Prior Price"));
                note = "Pozycja na początek okresu raportu IBKR - koszt wg kursu z początku okresu (raport nie podaje kosztu), data orientacyjna";
            }

            if (startCost <= 0)
            {
                continue;
            }

            var currency = end?.GetValueOrDefault("Currency") ?? (instruments.TryGetValue(positionKey, out var known) ? known.Currency : baseCurrency);
            // Fundusz bez transakcji w okresie i bez wiersza w „Financial Instrument Information” ma rodzaj tylko w kategorii pozycji.
            var positionCategory = end?.GetValueOrDefault("Asset Category") ?? priorPositions.GetValueOrDefault(symbol)?.GetValueOrDefault("Asset Category");
            var instrument = Instrument(symbol, currency, kind: IsFund(positionCategory) ? InstrumentType.Fund : null);
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = $"ibkr:{accountId}:open-pos:{positionKey}:{periodStart:yyyyMMdd}",
                Type = TransactionType.DeliveryIn,
                Date = periodStart,
                CashKey = Cash(currency),
                SecuritiesKey = secKey,
                InstrumentKey = instrument.Key,
                Quantity = startQuantity,
                Price = Math.Round(startCost / startQuantity, 6),
                PriceCurrency = currency,
                GrossAmount = Math.Round(startCost, 2),
                Currency = currency,
                Note = note,
                IsOpeningBalance = true,
            });
        }

        OptionPositions(endOptionRows);

        if (optionRows > 0 || endOptionRows.Count > 0)
        {
            result.Warnings.Add("Opcje: odczyt raportów IB z opcjami jest w próbach - zrobiony z przykładów IB, bez prawdziwego pliku z opcjami. Sprawdź "
                                + "w podglądzie liczby akcji (kontrakty × mnożnik), kwoty i zamknięcia pozycji (wygaśnięcia, wykonania, przydzielenia).");
        }

        // Opcje na początek okresu (także wystawione - wydanie z oznaczeniem otwarcia) i kurs opcji z końca okresu jako uzupełnienie notowań.
        void OptionPositions(List<Dictionary<string, string>> endRows)
        {
            var priorRows = Rows(sections, "Mark-to-Market Performance Summary")
                .Where(r => IsOption(r.GetValueOrDefault("Asset Category")) && r.GetValueOrDefault("Symbol") is { Length: > 0 })
                .GroupBy(r => r["Symbol"], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var ends = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var row in endRows)
            {
                if (Contract(row["Symbol"], row) is { } contract)
                {
                    var option = OptionInstrument(row["Symbol"], contract, row.GetValueOrDefault("Currency") ?? baseCurrency);
                    ends.TryAdd(option.Key, row);
                    if (result.PeriodTo is { } end && Num(row.GetValueOrDefault("Close Price")) is > 0 and var close)
                    {
                        instruments[option.Key] = instruments[option.Key] with { Prices = [(end, close)] };
                    }
                }
            }

            foreach (var (symbol, row) in priorRows)
            {
                if (Contract(symbol, row) is { } contract)
                {
                    OptionInstrument(symbol, contract, row.GetValueOrDefault("Currency") ?? baseCurrency);
                }
            }

            foreach (var key in optionKeys.ToList())
            {
                var instrument = instruments[key];
                var contract = instrument.Option!;
                var symbol = symbolOf.GetValueOrDefault(key, key);
                ends.TryGetValue(key, out var end);
                var prior = priorRows.GetValueOrDefault(symbol) ?? priorRows.GetValueOrDefault(key);
                var trades = periodTrades.Where(t => t.Symbol.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList();
                // Kontrakty ze znakiem: dodatnie - kupione, ujemne - wystawione.
                var fromEnd = Num(end?.GetValueOrDefault("Quantity")) - trades.Sum(t => t.Quantity);
                var start = prior is not null ? Num(prior.GetValueOrDefault("Prior Quantity")) : fromEnd;
                // Bez stanu z początku okresu, pozycji na koniec i zamknięcia w okresie nie ma z czego wnioskować (np. raport bez sekcji pozycji
                // albo opcja wygasła bez wiersza wygaśnięcia) - bez zgadywanej pozycji.
                if (Math.Abs(start) < 0.000001m || prior is null && end is null && !closedOptions.Contains(key))
                {
                    continue;
                }

                // Koszt ze znakiem (wystawiona - premia, ujemny) z Open Positions i kosztu transakcji okresu, gdy zgadza się ze stanem; inaczej - kurs z początku okresu.
                var cost = Num(end?.GetValueOrDefault("Cost Basis")) - trades.Sum(t => t.Basis);
                var note = "Opcja na początek okresu raportu IBKR (koszt średni, data orientacyjna)";
                if (Math.Abs(fromEnd - start) >= 0.0001m || cost == 0 || Math.Sign(cost) != Math.Sign(start))
                {
                    cost = start * Num(prior?.GetValueOrDefault("Prior Price")) * contract.Multiplier;
                    note = "Opcja na początek okresu raportu IBKR - koszt wg kursu z początku okresu (raport nie podaje kosztu), data orientacyjna";
                }

                if (cost == 0)
                {
                    continue;
                }

                var shares = Math.Abs(start) * contract.Multiplier;
                result.Transactions.Add(new ImportedTransaction
                {
                    ExternalId = $"ibkr:{accountId}:open-pos:{key}:{periodStart:yyyyMMdd}",
                    Type = start > 0 ? TransactionType.DeliveryIn : TransactionType.DeliveryOut,
                    Date = periodStart,
                    CashKey = start > 0 ? Cash(instrument.Currency) : null,
                    SecuritiesKey = secKey,
                    InstrumentKey = key,
                    Quantity = shares,
                    Price = Math.Round(Math.Abs(cost) / shares, 6),
                    PriceCurrency = instrument.Currency,
                    GrossAmount = Math.Round(Math.Abs(cost), 2),
                    Currency = instrument.Currency,
                    PositionEffect = PositionEffect.Open,
                    Note = start > 0 ? note : $"Wystawiona {char.ToLowerInvariant(note[0])}{note[1..]}",
                    IsOpeningBalance = true,
                });
            }
        }

        if (result.OpeningBalanceCount > 0)
        {
            result.Warnings.Add("Raport zawiera stan początkowy (saldo i pozycje sprzed okresu). Dodaj go tylko przy pierwszym imporcie, jeśli raport nie obejmuje całej historii konta - daty zakupu tych pozycji są orientacyjne.");
        }

        var ordered = currencies.OrderBy(c => c == baseCurrency ? 0 : 1).ThenBy(c => c).ToList();
        result.Accounts.Add(new ImportedBrokerAccount(accountKey, $"Interactive Brokers {accountId}", BrokerKind.InteractiveBrokers, baseCurrency,
            ordered.Select(c => new ImportedCashAccount($"{accountKey}-cash-{c}", $"IBKR {c}", c)).ToList(),
            [new ImportedSecuritiesAccount(secKey, "Papiery wartościowe", $"{accountKey}-cash-{baseCurrency}")])
        {
            AccountNumber = accountId,
        });
        result.Instruments.AddRange(instruments.Values);
        return result;
    }

    /// <summary>Liczby w raportach IB w zapisie amerykańskim: przecinek to separator tysięcy („1,026” = 1026), nigdy dziesiętny.</summary>
    private static decimal Num(string? value) => CsvTools.Num(value?.Replace(",", string.Empty, StringComparison.Ordinal));

    /// <summary>
    /// Koszt akcji wydzielonej spółki na akcję wg IB: z pierwszego zbycia w raporcie (koszt akcji z pierwszej partii - FIFO),
    /// inaczej średni z Open Positions (gdy nowych akcji nie kupowano w okresie); 0, gdy raport go nie podaje.
    /// </summary>
    private static (decimal PerShare, bool FromFirstLot) ChildCostPerShare(string symbol, IEnumerable<Dictionary<string, string>> trades,
        IEnumerable<Dictionary<string, string>> endPositions)
    {
        var own = trades.Where(t => string.Equals(t.GetValueOrDefault("Symbol"), symbol, StringComparison.OrdinalIgnoreCase)).ToList();
        if (own.FirstOrDefault(t => Num(t.GetValueOrDefault("Quantity")) < 0 && Num(t.GetValueOrDefault("Basis")) != 0) is { } sale)
        {
            return (Math.Round(Math.Abs(Num(sale.GetValueOrDefault("Basis")) / Num(sale.GetValueOrDefault("Quantity"))), 6), true);
        }

        return own.Count == 0
               && endPositions.FirstOrDefault(p => string.Equals(p.GetValueOrDefault("Symbol"), symbol, StringComparison.OrdinalIgnoreCase)) is { } end
               && Num(end.GetValueOrDefault("Quantity")) is > 0 and var quantity
            ? (Math.Round(Num(end.GetValueOrDefault("Cost Basis")) / quantity, 6), false)
            : (0, false);
    }

    private static bool IsBond(string? category) => category is { Length: > 0 } c && (c.Contains("Bond", StringComparison.OrdinalIgnoreCase) || c is "BOND" or "BILL");

    private static bool IsFund(string? category) => category is { Length: > 0 } c && c.Contains("Fund", StringComparison.OrdinalIgnoreCase);

    /// <summary>Opcje: „Equity and Index Options” w raporcie CSV, „OPT” w pliku Flex.</summary>
    private static bool IsOption(string? category) =>
        category is { Length: > 0 } c && (c.Contains("Option", StringComparison.OrdinalIgnoreCase) || c.Equals("OPT", StringComparison.OrdinalIgnoreCase));

    private static string Contracts(decimal quantity)
    {
        var n = Math.Abs(quantity);
        var few = n == Math.Round(n) && n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14;
        return $"{n.ToString("0.####", CultureInfo.InvariantCulture)} {(n == 1 ? "kontrakt" : few ? "kontrakty" : "kontraktów")}";
    }

    /// <summary>Akcje, ETF-y i fundusze - papiery z partiami, pozycjami i przeniesieniami.</summary>
    private static bool IsStock(string? category) =>
        category is { Length: > 0 } c && (c.Contains("Stock", StringComparison.OrdinalIgnoreCase) || c.Contains("ETF", StringComparison.OrdinalIgnoreCase) || IsFund(c));

    private static string[] Codes(Dictionary<string, string> row) =>
        (row.GetValueOrDefault("Code") ?? string.Empty).Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Transakcja anulowana przez IB: wiersz z kodem „Ca” i pierwotny wiersz (ten sam papier, czas i cena, przeciwna ilość).
    /// Gdy pierwotnego wiersza nie ma w pliku (był w poprzednim raporcie), wiersz „Ca” zostaje jako korekta.
    /// </summary>
    private static HashSet<Dictionary<string, string>> CancelledTrades(List<Dictionary<string, string>> rows)
    {
        var skipped = new HashSet<Dictionary<string, string>>(ReferenceEqualityComparer.Instance);
        foreach (var cancel in rows.Where(r => Codes(r).Contains("Ca")))
        {
            var original = rows.FirstOrDefault(r => !skipped.Contains(r) && !ReferenceEquals(r, cancel) && !Codes(r).Contains("Ca")
                && string.Equals(r.GetValueOrDefault("Symbol"), cancel.GetValueOrDefault("Symbol"), StringComparison.OrdinalIgnoreCase)
                && r.GetValueOrDefault("Date/Time") == cancel.GetValueOrDefault("Date/Time")
                && Num(r.GetValueOrDefault("Quantity")) == -Num(cancel.GetValueOrDefault("Quantity"))
                && Num(r.GetValueOrDefault("T. Price")) == Num(cancel.GetValueOrDefault("T. Price")));
            if (original is not null)
            {
                skipped.Add(original);
                skipped.Add(cancel);
            }
        }

        return skipped;
    }

    // ---- CSV IBKR: wiele sekcji, każda z własnym (czasem kilkoma) nagłówkiem ----

    private static Dictionary<string, List<Dictionary<string, string>>> ReadSections(string text)
    {
        var sections = new Dictionary<string, List<Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
        var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in CsvTools.Lines(text))
        {
            var f = CsvTools.Split(line);
            if (f.Length < 3)
            {
                continue;
            }

            var section = f[0].Trim();
            var kind = f[1].Trim();
            if (kind == "Header")
            {
                headers[section] = f.Skip(2).Select(h => h.Trim()).ToArray();
                continue;
            }

            if (kind != "Data" || !headers.TryGetValue(section, out var header))
            {
                continue;
            }

            var row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < header.Length && i + 2 < f.Length; i++)
            {
                if (header[i].Length > 0 && !row.ContainsKey(header[i]))
                {
                    row[header[i]] = f[i + 2].Trim();
                }
            }

            if (!sections.TryGetValue(section, out var list))
            {
                list = [];
                sections[section] = list;
            }

            list.Add(row);
        }

        return sections;
    }

    private static IEnumerable<Dictionary<string, string>> Rows(Dictionary<string, List<Dictionary<string, string>>> sections, string name) =>
        (sections.TryGetValue(name, out var rows) ? rows : [])
        .Where(r => !(r.GetValueOrDefault("Currency") ?? string.Empty).StartsWith("Total", StringComparison.OrdinalIgnoreCase)
                    && !(r.GetValueOrDefault("Asset Category") ?? string.Empty).StartsWith("Total", StringComparison.OrdinalIgnoreCase));

    /// <summary>Sekcje "Field Name / Field Value" jako słownik.</summary>
    private static Dictionary<string, string> Fields(Dictionary<string, List<Dictionary<string, string>>> sections, string name) =>
        (sections.TryGetValue(name, out var rows) ? rows : [])
        .Where(r => r.ContainsKey("Field Name"))
        .GroupBy(r => r["Field Name"]).ToDictionary(g => g.Key, g => g.First().GetValueOrDefault("Field Value") ?? string.Empty, StringComparer.OrdinalIgnoreCase);

    private static string IncomeKey(Dictionary<string, string> r)
    {
        var (symbol, _) = SymbolAndIsin(r.GetValueOrDefault("Description"));
        return $"{symbol}|{r.GetValueOrDefault("Date")}|{r.GetValueOrDefault("Currency")}";
    }

    private static (string Symbol, string? Isin) SymbolAndIsin(string? description)
    {
        var m = SymbolIsinRegex().Match(description ?? string.Empty);
        return m.Success ? (m.Groups["symbol"].Value.Trim(), m.Groups["isin"].Value) : ((description ?? string.Empty).Split(' ', 2)[0].Trim(), null);
    }

    private static void ParsePeriod(string? period, ImportParseResult result)
    {
        var parts = (period ?? string.Empty).Split(" - ");
        var en = CultureInfo.GetCultureInfo("en-US");
        if (parts.Length == 2 && DateTime.TryParse(parts[0], en, DateTimeStyles.None, out var from) && DateTime.TryParse(parts[1], en, DateTimeStyles.None, out var to))
        {
            result.PeriodFrom = DateOnly.FromDateTime(from);
            result.PeriodTo = DateOnly.FromDateTime(to);
        }
        else if (parts.Length == 1 && DateTime.TryParse(parts[0], en, DateTimeStyles.None, out var day))
        {
            result.PeriodFrom = result.PeriodTo = DateOnly.FromDateTime(day); // wyciąg jednodniowy („October 24, 2026”)
        }
    }

    private static DateTime? ParseDateTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string[] formats = ["yyyy-MM-dd, HH:mm:ss", "yyyy-MM-dd,HH:mm:ss", "yyyy-MM-dd HH:mm:ss", "yyyyMMdd;HHmmss", "yyyy-MM-dd"];
        return DateTime.TryParseExact(value.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }

    private static DateOnly? ParseDate(string? value) => ParseDateTime(value) is { } d ? DateOnly.FromDateTime(d) : null;
}
