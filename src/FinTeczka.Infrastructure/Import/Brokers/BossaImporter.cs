using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// BOSSA (DM BOŚ) - „Historia transakcji” rachunku papierów (hisPW) i „Historia finansowa” (CSV ze średnikiem).
/// Historia transakcji podaje tylko nazwę waloru; ISIN i ticker pochodzą z opisu rozliczenia w historii finansowej.
/// Bez historii transakcji zakupy i sprzedaże są odtwarzane z rozliczeń.
/// </summary>
public sealed partial class BossaImporter : ITransactionImporter
{
    public string Key => "bossa";
    public string DisplayName => "BOSSA (DM BOŚ)";
    public string Description => "bossa.pl → Historia: „Historia transakcji” rachunku papierów oraz „Historia finansowa” (CSV). Zaznacz oba pliki naraz.";
    public BrokerKind Broker => BrokerKind.Bossa;
    public IReadOnlyList<string> FileExtensions => [".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    public string RuleFieldName => "Tytuł operacji (historia finansowa)";

    public IReadOnlyList<ImportRule> DefaultRules =>
    [
        new() { Pattern = "podatek", Action = ImportRuleAction.TaxBySign },
        new() { Pattern = "dywidend", Action = ImportRuleAction.Dividend },
        new() { Pattern = "odsetki", Action = ImportRuleAction.InterestBySign },
        new() { Pattern = "opłat|prowizj", Action = ImportRuleAction.FeeBySign },
        new() { Pattern = "przelew|wpłata|wypłata|zwrot środków", Action = ImportRuleAction.DepositOrWithdrawal },
    ];

    public IReadOnlyList<ImportRuleInfo> FixedRules =>
    [
        new("historia transakcji: K / S", "Kupno / Sprzedaż"),
        new("historia finansowa: rozliczenie transakcji („Rozliczenie transakcji kupna/sprzedaży: … szt. x cena”)",
            "pomijane, gdy jest historia transakcji; inaczej Kupno / Sprzedaż (prowizja z różnicy kwot)"),
        new("historia finansowa: „Dywidenda … nazwa spółki”", "spółka dywidendy z nazwy w tytule"),
    ];

    private const string TradeIdPrefix = "bossa:t:";
    private const string FinanceIdPrefix = "bossa:f:";
    /// <summary>Rozliczenie transakcji w historii finansowej - do tylu dni po transakcji (jak przy łączeniu obu plików).</summary>
    private const int SettlementDays = 7;

    [GeneratedRegex(@"Rozliczenie transakcji (?<side>kupna|sprzeda\w*):\s*(?<name>.+?)\s*\((?<isin>[A-Z]{2}[A-Z0-9]{9}\d)\)\s*(?<ticker>\S+)\s+(?<qty>[\d.,]+)\s*x\s*(?<price>[\d.,]+)\s*(?<cur>[A-Z]{3})", RegexOptions.IgnoreCase)]
    private static partial Regex SettlementRegex();

    [GeneratedRegex(@"dywidend\w*:?\s+(?<name>\S.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex DividendRegex();

    [GeneratedRegex(@"^(?:(?<wrapper>IKZE|IKE|OKI)\s+)?(?<number>\S+)$", RegexOptions.IgnoreCase)]
    private static partial Regex AccountRegex();

    private sealed class State
    {
        public ImportParseResult Result { get; } = new() { Source = "BOSSA" };
        public Dictionary<string, (string Number, AccountWrapper Wrapper, HashSet<string> Currencies)> Accounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ImportedInstrument> Instruments { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Nazwa waloru → (ISIN, ticker) z opisów rozliczeń.</summary>
        public Dictionary<string, (string Isin, string Ticker)> Identifiers { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Transakcje z historii transakcji: identyfikator → rachunek i walor (do dopasowania rozliczeń).</summary>
        public Dictionary<string, (string Account, string Name)> TradeSources { get; } = new(StringComparer.Ordinal);
        /// <summary>Rozliczenia z historii finansowej przy historii transakcji - z transakcją, jaką dałyby bez niej.</summary>
        public List<Settlement> Settlements { get; } = [];
    }

    private sealed record Settlement(string Account, DateTime Date, string Name, bool Buy, decimal Quantity, decimal Price, string ExternalId,
        Func<ImportedTransaction> Trade)
    {
        public bool Used { get; set; }
    }

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var state = new State();
        var trades = new List<(string FileName, List<string[]> Rows)>();
        var finance = new List<(string FileName, List<string[]> Rows)>();
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var header = lines.Count > 0 ? CsvTools.Split(lines[0], ';').Select(h => h.Trim()).ToArray() : [];
            var rows = lines.Skip(1).Select(l => CsvTools.Split(l, ';')).ToList();
            if (header.Contains("Walor", StringComparer.OrdinalIgnoreCase) && header.Contains("Strona", StringComparer.OrdinalIgnoreCase))
            {
                trades.Add((file.FileName, rows));
            }
            else if (header.Contains("Tytuł operacji", StringComparer.OrdinalIgnoreCase) || header.Contains("Tytul operacji", StringComparer.OrdinalIgnoreCase))
            {
                finance.Add((file.FileName, rows));
            }
            else
            {
                throw new DomainException($"{file.FileName}: nie rozpoznano pliku BOSSA (oczekiwano historii transakcji lub historii finansowej).");
            }
        }

        // Najpierw identyfikatory walorów z rozliczeń - potrzebne do transakcji z hisPW.
        foreach (var row in finance.SelectMany(f => f.Rows).Where(r => r.Length >= 5))
        {
            if (SettlementRegex().Match(row[3]) is { Success: true } m)
            {
                state.Identifiers.TryAdd(m.Groups["name"].Value.Trim(), (m.Groups["isin"].Value, m.Groups["ticker"].Value));
            }
        }

        foreach (var (fileName, rows) in trades)
        {
            ParseTrades(rows, fileName, state);
        }

        foreach (var (fileName, rows) in finance)
        {
            ParseFinance(rows, fileName, state, settlementsAsTrades: trades.Count == 0);
        }

        LinkSettlements(state);
        // Rozliczenia bez transakcji w historii transakcji (inny rachunek albo okres, którego plik hisPW nie obejmuje) - z rozliczeń.
        var uncovered = state.Settlements.Where(s => !s.Used).ToList();
        if (uncovered.Count > 0)
        {
            state.Result.Transactions.AddRange(uncovered.Select(s => s.Trade()));
            state.Result.Warnings.Add($"{uncovered.Count} rozliczeń transakcji z historii finansowej nie ma w historii transakcji " +
                                      $"(rachunek {string.Join(", ", uncovered.Select(s => s.Account).Distinct())}, " +
                                      $"{uncovered.Min(s => s.Date):dd.MM.yyyy}-{uncovered.Max(s => s.Date):dd.MM.yyyy}) - odtworzono je z rozliczeń.");
        }

        if (state.Settlements.Any(s => s.Used))
        {
            state.Result.Warnings.Add("BOSSA: rozliczenia transakcji pominięto tam, gdzie zakup lub sprzedaż jest w historii transakcji.");
        }

        foreach (var (raw, account) in state.Accounts)
        {
            var key = AccountKey(raw);
            var currencies = account.Currencies.OrderBy(c => c == Currencies.Pln ? 0 : 1).ThenBy(c => c).ToList();
            state.Result.Accounts.Add(new ImportedBrokerAccount(key, account.Wrapper == AccountWrapper.Standard ? "BOSSA" : $"BOSSA {account.Wrapper.DisplayName()}",
                BrokerKind.Bossa, currencies[0], currencies.Select(c => new ImportedCashAccount($"{key}-cash-{c}", $"Środki {c}", c)).ToList(),
                [new ImportedSecuritiesAccount($"{key}-sec", "Papiery wartościowe", $"{key}-cash-{currencies[0]}")])
            {
                AccountNumber = account.Number,
                Wrapper = account.Wrapper,
            });
        }

        state.Result.Instruments.AddRange(state.Instruments.Values);
        return state.Result;
    }

    private static void ParseTrades(List<string[]> rows, string fileName, State state)
    {
        // Data;Walor;Rachunek;Waluta;Liczba;Strona;Cena;Wartość przed prowizją;Prowizja;Wartość po prowizji
        var ids = new RowIds();
        foreach (var f in rows.Where(r => r.Length >= 9))
        {
            if (!CsvTools.TryDate(f[0], out var date))
            {
                continue;
            }

            var name = f[1].Trim();
            var account = f[2].Trim();
            var currency = Currencies.Normalize(f[3]);
            var quantity = CsvTools.Num(f[4]);
            var side = f[5].Trim().ToUpperInvariant();
            var price = CsvTools.Num(f[6]);
            var gross = CsvTools.Number(f[7]) ?? Math.Round(quantity * price, 2);
            var fee = Math.Abs(CsvTools.Num(f[8]));
            if (quantity <= 0 || name.Length == 0 || !(side.StartsWith('K') || side.StartsWith('S')))
            {
                state.Result.Warnings.Add($"{fileName}: pominięto wiersz {f[0]} {name} ({side}).");
                continue;
            }

            var identifiers = state.Identifiers.TryGetValue(name, out var found) ? found : ((string Isin, string Ticker)?)null;
            var instrument = Instrument(state, name, identifiers?.Isin, identifiers?.Ticker, currency);
            var tradeId = ids.Next($"{TradeIdPrefix}{CsvTools.Hash(account, date, name, side, quantity, price)}");
            state.TradeSources[tradeId] = (account, name);
            state.Result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = tradeId,
                Type = side.StartsWith('K') ? TransactionType.Buy : TransactionType.Sell,
                Date = date,
                CashKey = CashKey(state, account, currency),
                SecuritiesKey = $"{AccountKey(account)}-sec",
                InstrumentKey = instrument.Key,
                Quantity = quantity,
                Price = price,
                PriceCurrency = currency,
                GrossAmount = gross,
                Fee = fee,
                Currency = currency,
                // Historia finansowa zaimportowana osobno - transakcja odtworzona z rozliczenia ustępuje tej (dzień zlecenia, prowizja).
                Counterpart = new ImportCounterpart(FinanceIdPrefix, 0, SettlementDays, Replaces: true),
            });
            UpdatePeriod(state.Result, date);
        }
    }

    /// <summary>
    /// Transakcja z historii transakcji dostaje identyfikator swojego rozliczenia z historii finansowej jako drugą składową - import samej
    /// historii finansowej (transakcja odtworzona z rozliczenia) i import obu plików rozpoznają wtedy tę samą operację.
    /// </summary>
    private static void LinkSettlements(State state)
    {
        for (var i = 0; i < state.Result.Transactions.Count; i++)
        {
            var tx = state.Result.Transactions[i];
            if (tx.ExternalId is not { } tradeId || !state.TradeSources.TryGetValue(tradeId, out var source))
            {
                continue;
            }

            // Nazwa waloru w historii transakcji bywa skrótem GPW („KGHM”), a w rozliczeniu pełną nazwą - zgodna nazwa ma tylko pierwszeństwo.
            var settlement = state.Settlements
                .Where(s => !s.Used && s.Account.Equals(source.Account, StringComparison.OrdinalIgnoreCase)
                            && s.Buy == (tx.Type == TransactionType.Buy) && s.Quantity == tx.Quantity && s.Price == tx.Price
                            && s.Date.Date >= tx.Date.Date && s.Date.Date <= tx.Date.Date.AddDays(7))
                .OrderBy(s => s.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(s => s.Date)
                .FirstOrDefault();
            if (settlement is null)
            {
                continue;
            }

            settlement.Used = true;
            state.Result.Transactions[i] = tx with
            {
                ExternalId = ImportedTransaction.CombineIds(tradeId, settlement.ExternalId),
                Parts = [new ImportedPart(tradeId, tx.GrossAmount, false), new ImportedPart(settlement.ExternalId, tx.GrossAmount, false)],
                Counterpart = null, // rozliczenie zapisane wcześniej zastępują składowe
            };
        }
    }

    private static void ParseFinance(List<string[]> rows, string fileName, State state, bool settlementsAsTrades)
    {
        // Data;Rachunek;Waluta;Tytuł operacji;Wartość
        var ids = new RowIds();
        foreach (var f in rows.Where(r => r.Length >= 5))
        {
            if (!CsvTools.TryDate(f[0], out var date) || CsvTools.Number(f[4]) is not { } amount || amount == 0)
            {
                continue;
            }

            var account = f[1].Trim();
            var currency = Currencies.Normalize(f[2]);
            var title = f[3].Trim();
            var t = title.ToLowerInvariant();
            var cashKey = CashKey(state, account, currency);
            var externalId = ids.Next($"{FinanceIdPrefix}{CsvTools.Hash(account, date, title, amount)}");
            UpdatePeriod(state.Result, date);

            ImportedTransaction Cash(TransactionType type, string? note = null) => new()
            {
                ExternalId = externalId,
                Type = type,
                Date = date,
                CashKey = cashKey,
                GrossAmount = Math.Abs(amount),
                Currency = currency,
                Note = note ?? title,
                SourceLabel = title,
            };

            if (SettlementRegex().Match(title) is { Success: true } m)
            {
                // Transakcja z rozliczenia: kwota obejmuje prowizję (różnica względem liczba × cena).
                var quantity = CsvTools.Num(m.Groups["qty"].Value);
                var price = CsvTools.Num(m.Groups["price"].Value);
                var buy = m.Groups["side"].Value.StartsWith("kup", StringComparison.OrdinalIgnoreCase);
                var gross = Math.Round(quantity * price, 2);
                // Instrument dopiero przy użyciu - rozliczenie dopasowane do historii transakcji nie dodaje go do katalogu.
                ImportedTransaction Trade() => Cash(buy ? TransactionType.Buy : TransactionType.Sell, null) with
                {
                    SecuritiesKey = $"{AccountKey(account)}-sec",
                    InstrumentKey = Instrument(state, m.Groups["name"].Value.Trim(), m.Groups["isin"].Value, m.Groups["ticker"].Value, currency).Key,
                    Quantity = quantity,
                    Price = price,
                    PriceCurrency = currency,
                    GrossAmount = gross,
                    Fee = Math.Max(0, buy ? Math.Abs(amount) - gross : gross - amount),
                    // Historia transakcji zaimportowana osobno - ta transakcja jest już zapisana (dokładniej), rozliczenie jej nie dubluje.
                    Counterpart = new ImportCounterpart(TradeIdPrefix, -SettlementDays, 0, Replaces: false),
                };
                if (settlementsAsTrades)
                {
                    state.Result.Transactions.Add(Trade());
                }
                else
                {
                    // Przy historii transakcji - tylko gdy tej transakcji w niej nie ma (patrz LinkSettlements).
                    state.Settlements.Add(new Settlement(account, date, m.Groups["name"].Value.Trim(), buy, quantity, price, externalId, Trade));
                }
            }
            else
            {
                // Rodzaj operacji ustalą reguły importu - spółka z tytułu, jeśli to dywidenda.
                var dividend = t.Contains("dywidend") && DividendRegex().Match(title) is { Success: true } d
                    ? Instrument(state, d.Groups["name"].Value.Trim(), null, null, currency, register: false)
                    : null;
                state.Result.Transactions.Add(Cash(amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal) with
                {
                    RuleDriven = true,
                    RuleInstrument = dividend,
                });
            }
        }
    }

    private static string AccountKey(string raw)
    {
        var m = AccountRegex().Match(raw.Trim());
        return $"bossa-{(m.Success ? m.Groups["number"].Value : raw.Trim().Replace(' ', '-'))}";
    }

    private static string CashKey(State state, string raw, string currency)
    {
        if (!state.Accounts.TryGetValue(raw, out var account))
        {
            var m = AccountRegex().Match(raw.Trim());
            var wrapper = m.Groups["wrapper"].Value.ToUpperInvariant() switch
            {
                "IKE" => AccountWrapper.Ike,
                "IKZE" => AccountWrapper.Ikze,
                "OKI" => AccountWrapper.Oki,
                _ => AccountWrapper.Standard,
            };
            account = (m.Success ? m.Groups["number"].Value : raw.Trim(), wrapper, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            state.Accounts[raw] = account;
        }

        account.Currencies.Add(currency);
        return $"{AccountKey(raw)}-cash-{currency}";
    }

    private static ImportedInstrument Instrument(State state, string name, string? isin, string? ticker, string currency, bool register = true)
    {
        var key = isin ?? name;
        if (state.Instruments.TryGetValue(key, out var existing))
        {
            return existing;
        }

        // Spółki z GPW: ticker ze skrótu nazwy (np. PKNORLEN → PKN) albo z rozliczenia, gdy ISIN polski.
        var gpwTicker = GpwShortNames.Ticker(name)
                        ?? (isin?.StartsWith("PL", StringComparison.Ordinal) == true && ticker is not null ? GpwShortNames.Ticker(ticker) ?? ticker : null);
        var symbol = gpwTicker ?? ticker ?? ShortSymbol(name);
        var type = name.Contains("ETF", StringComparison.OrdinalIgnoreCase) || name.Contains("UCITS", StringComparison.OrdinalIgnoreCase)
            ? InstrumentType.Etf
            : InstrumentType.Stock;
        var instrument = new ImportedInstrument(key, symbol, name, gpwTicker is not null ? Currencies.Pln : currency, type, isin,
            gpwTicker is not null ? gpwTicker + ".WA" : null, gpwTicker is not null ? "WSE" : null,
            isin is { Length: 12 } ? isin[..2] : gpwTicker is not null ? "PL" : null);
        if (register)
        {
            state.Instruments[key] = instrument;
        }

        return instrument;
    }

    private static string ShortSymbol(string name)
    {
        var first = name.Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
        return first.Length <= 12 ? first : first[..12];
    }

    private static void UpdatePeriod(ImportParseResult result, DateTime date)
    {
        var day = DateOnly.FromDateTime(date);
        result.PeriodFrom = result.PeriodFrom is { } from && from < day ? from : day;
        result.PeriodTo = result.PeriodTo is { } to && to > day ? to : day;
    }
}
