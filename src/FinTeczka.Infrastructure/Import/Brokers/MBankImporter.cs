using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Import z mBank eMakler: „Historia transakcji” (kupno/sprzedaż) i „Historia finansowa” (dywidendy, wpłaty,
/// wypłaty, opłaty). Pliki CSV (Windows-1250, separator średnik). Rodzaj operacji z historii finansowej ustalają reguły
/// importu (<see cref="DefaultRules"/>, do zmiany przez użytkownika) - wpłaty mają w opisie tytuł przelewu, więc
/// domyślnie każdy inny opis z kwotą dodatnią to wpłata.
/// </summary>
public sealed partial class MBankImporter : ITransactionImporter
{
    public string Key => "mbank";
    public string DisplayName => "mBank eMakler";
    public string Description => "eMakler → Historia → „Historia transakcji” oraz „Historia finansowa” (CSV). Zaznacz oba pliki naraz.";
    public BrokerKind Broker => BrokerKind.MBank;
    public IReadOnlyList<string> FileExtensions => [".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    [GeneratedRegex(@"Dywidend[ay]:?\s*(?:DP:\s*(?<dp>\d{4}-\d{2}-\d{2}))?\s*(?<isin>[A-Z]{2}[A-Z0-9]{9}\d)?\s*(?:\((?<name>[^)]*)\))?", RegexOptions.IgnoreCase)]
    private static partial Regex DividendRegex();

    [GeneratedRegex(@"\b(?<isin>[A-Z]{2}[A-Z0-9]{9}\d)\b")]
    private static partial Regex IsinRegex();

    /// <summary>Dywidenda zagraniczna (netto): „K100 Dywid. 10 szt CP EXXON MOBI US30231G1022; brutto 1.00 USD/szt; USD/PLN 4.0000”.</summary>
    [GeneratedRegex(@"Dywid\.\s*(?<qty>[\d.,]+)\s*szt\s+(?:CP\s+)?(?<name>.*?)\s*(?<isin>[A-Z]{2}[A-Z0-9]{9}\d)\s*;\s*brutto\s*(?<ps>[\d.,]+)\s*(?<cur>[A-Z]{3})/szt\s*;\s*[A-Z]{3}/PLN\s*(?<rate>[\d.,]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ForeignDividendRegex();

    /// <summary>Kontrakt terminowy GPW, np. FW20Z1920 (F + instrument bazowy + miesiąc + rok, w eMaklerze z dopiskiem mnożnika).</summary>
    [GeneratedRegex(@"^F[A-Z0-9]{2,8}(?<month>[FGHJKMNQUVXZ])(?<year>\d{2})\d{0,2}$")]
    private static partial Regex FutureRegex();

    /// <summary>Transakcja na kontrakcie terminowym - kurs w punktach, wartość nominalna w PLN (bez przepływu gotówki).</summary>
    private sealed record FutureTrade(DateTime Date, string Contract, int Side, decimal Quantity, decimal Points, decimal Value, decimal Commission, string ExternalId);

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var result = new ImportParseResult { Source = "mBank eMakler" };
        var instruments = new Dictionary<string, ImportedInstrument>(StringComparer.OrdinalIgnoreCase);
        var futures = new List<FutureTrade>();
        var futureResults = new List<(DateTime Date, string Contract, string? Isin, decimal Amount)>();
        var wrapper = AccountWrapper.Standard;
        var decoded = files.Select(f => (File: f, Lines: CsvTools.Lines(CsvTools.Decode(f.Content)).ToList())).ToList();
        // Klucze rachunków z numeru z nagłówka - ustalonego przed odczytem operacji (plik bez nagłówka może być pierwszy).
        var numbers = decoded.Select(d => ValueAfter(d.Lines, "#Nr rachunku mBM")).OfType<string>().Distinct().ToList();
        if (numbers.Count > 1)
        {
            throw new DomainException($"Pliki dotyczą różnych rachunków eMakler ({string.Join(", ", numbers)}) - zaimportuj każdy rachunek osobno " +
                                      "(np. zwykły i IKE), żeby operacje nie trafiły na jedno konto.");
        }

        var accountNumber = numbers.SingleOrDefault();
        foreach (var (file, lines) in decoded)
        {
            // IKE/IKZE z całego słowa w nazwie pliku (np. eMAKLER_IKE_historia.csv), nie z fragmentu innego słowa.
            var tokens = Path.GetFileNameWithoutExtension(file.FileName).Split(['_', '-', ' ', '.'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Contains("ikze", StringComparer.OrdinalIgnoreCase))
            {
                wrapper = AccountWrapper.Ikze;
            }
            else if (tokens.Contains("ike", StringComparer.OrdinalIgnoreCase))
            {
                wrapper = AccountWrapper.Ike;
            }

            UpdatePeriod(result, ValueAfter(lines, "#Data od"), ValueAfter(lines, "#Data do"));
            var header = lines.FindIndex(l => l.StartsWith("Czas transakcji;", StringComparison.OrdinalIgnoreCase));
            if (header >= 0)
            {
                ParseTrades(lines.Skip(header + 1), result, instruments, accountNumber, new RowIds(), futures);
                continue;
            }

            header = lines.FindIndex(l => l.StartsWith("Data;Portfel;ISIN;Papier;", StringComparison.OrdinalIgnoreCase));
            if (header >= 0)
            {
                ParseFutureResults(lines.Skip(header + 1), futureResults);
                continue;
            }

            header = lines.FindIndex(l => l.StartsWith("Data;Opis;", StringComparison.OrdinalIgnoreCase));
            if (header >= 0)
            {
                ParseFinance(lines.Skip(header + 1), result, instruments, accountNumber, file.FileName, new RowIds());
                continue;
            }

            throw new DomainException($"{file.FileName}: nie rozpoznano pliku eMakler (oczekiwano historii transakcji, historii finansowej lub wyników na kontraktach).");
        }

        AddFutureResults(result, instruments, futures, futureResults, accountNumber);
        UseNamedDividendCompanies(result);

        var key = $"mbank-{accountNumber ?? "konto"}";
        result.Accounts.Add(new ImportedBrokerAccount(key, wrapper == AccountWrapper.Standard ? "mBank eMakler" : $"mBank eMakler {wrapper.DisplayName()}",
            BrokerKind.MBank, Currencies.Pln, [new ImportedCashAccount(CashKey(accountNumber), "Środki PLN", Currencies.Pln)],
            [new ImportedSecuritiesAccount(SecKey(accountNumber), "Papiery wartościowe", CashKey(accountNumber))])
        {
            AccountNumber = accountNumber,
            Wrapper = wrapper,
        });
        result.Instruments.AddRange(instruments.Values);
        return result;
    }

    private static string CashKey(string? account) => $"mbank-{account ?? "konto"}-cash";
    private static string SecKey(string? account) => $"mbank-{account ?? "konto"}-sec";

    private static void ParseTrades(IEnumerable<string> lines, ImportParseResult result, Dictionary<string, ImportedInstrument> instruments, string? account,
        RowIds ids, List<FutureTrade> futures)
    {
        foreach (var line in lines)
        {
            // Czas transakcji;Papier;Giełda;K/S;Liczba;Kurs;Waluta;Prowizja;Waluta;Wartość;Waluta
            var f = line.Split(';');
            if (f.Length < 10 || !CsvTools.TryDate(f[0], out var date))
            {
                continue;
            }

            var name = f[1].Trim();
            var market = Market(f[2]);
            var side = f[3].Trim().ToUpperInvariant();
            var quantity = CsvTools.Num(f[4]);
            var price = CsvTools.Num(f[5]);
            var priceCurrency = Currencies.Normalize(f[6]);
            var commission = CsvTools.Num(f[7]);
            var value = CsvTools.Num(f[9]);
            var valueCurrency = f.Length > 10 ? Currencies.Normalize(f[10]) : Currencies.Pln;
            if (quantity <= 0 || side is not ("K" or "S"))
            {
                continue;
            }

            if (valueCurrency != Currencies.Pln)
            {
                result.Warnings.Add($"{date:yyyy-MM-dd} {name}: wartość w {valueCurrency} - przyjęto bez przeliczenia na PLN.");
            }

            var externalId = ids.Next($"mbank:t:{CsvTools.Hash(account, date, name, side, quantity, price)}");
            if (priceCurrency == "PKT" || FutureRegex().IsMatch(name))
            {
                // Kontrakt terminowy: bez pozycji na rachunku papierów - wynik liczony po zamknięciu (AddFutureResults).
                futures.Add(new FutureTrade(date, name, side == "K" ? 1 : -1, quantity, price, value, Math.Abs(commission), externalId));
                continue;
            }

            // Akcje z zapisów w ofercie (np. „ENERGA4”, „ALLEGRO-IPO”) to te same akcje, które później się sprzedaje.
            var company = market.Exchange == "WSE" ? GpwShortNames.BaseName(name) : name;
            var key = market.Exchange == "WSE" ? $"{GpwShortNames.Ticker(company) ?? company}|WSE" : $"{name}|{market.Exchange}";
            var instrument = Instrument(instruments, key, ShortSymbol(company), company, priceCurrency, null, market);
            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = externalId,
                Type = side == "K" ? TransactionType.Buy : TransactionType.Sell,
                Date = date,
                CashKey = CashKey(account),
                SecuritiesKey = SecKey(account),
                InstrumentKey = instrument.Key,
                Quantity = quantity,
                Price = price,
                PriceCurrency = priceCurrency,
                FxRate = priceCurrency == valueCurrency || quantity * price == 0 ? 1m : Math.Round(value / (quantity * price), 6),
                GrossAmount = value,
                Fee = Math.Abs(commission),
                Currency = Currencies.Pln,
            });
        }
    }

    public IReadOnlyList<ImportRule> DefaultRules =>
    [
        // Blokady i zwolnienia środków pod zlecenia (także niewykorzystana część zapisu w ofercie) - rozliczenie jest w transakcji.
        new() { Pattern = "blokada|odblok|operacja zamykania zlecenia|zamknięcie zlecenia", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.Skip },
        new() { Pattern = "wyc:", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.Skip },
        // Depozyt zabezpieczający kontraktów: dopłaty i zwolnienia - wynik na kontraktach jest liczony z transakcji.
        new() { Pattern = "uzupełnienie niedoboru", Action = ImportRuleAction.Skip },
        new() { Pattern = "dywidenda", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.Dividend },
        new() { Pattern = "wyp. dywidendy|dywid.|podatek od dywidendy|podatku od dywidendy", Action = ImportRuleAction.Dividend },
        new() { Pattern = "podatek transakcyjny", Action = ImportRuleAction.PurchaseCost },
        new() { Pattern = "podatek", Action = ImportRuleAction.TaxBySign },
        new() { Pattern = "odsetki", Action = ImportRuleAction.InterestBySign },
        new() { Pattern = "opłata|prowizja", Action = ImportRuleAction.FeeBySign },
        new() { Pattern = "wpłata|przelew|zasilenie|uznanie|uzn. konta|wpływ|wypłata|obciążenie", Action = ImportRuleAction.DepositOrWithdrawal },
        new() { Pattern = "rozliczenie|transakcj|zakup|sprzedaż", Action = ImportRuleAction.Skip },
        // Cofnięty przelew do banku - środki wracają na rachunek.
        new() { Pattern = "stornowanie", Match = ImportRuleMatch.StartsWith, Action = ImportRuleAction.DepositOrWithdrawal },
        // Tytuł przelewu wpisuje klient - każdy inny opis wpływu to wpłata.
        new() { Match = ImportRuleMatch.Any, Sign = ImportRuleSign.Positive, Action = ImportRuleAction.Deposit },
    ];

    public IReadOnlyList<ImportRuleInfo> FixedRules =>
    [
        new("historia transakcji: K / S", "Kupno / Sprzedaż (kurs w walucie papieru, wartość i prowizja w PLN)"),
        new("historia finansowa: „Dywidenda: DP: … ISIN (nazwa)”, „… PW: ISIN”", "spółka dywidendy (i podatku od niej) z ISIN-u w opisie"),
        new("historia transakcji: kontrakty terminowe (kurs w punktach, np. FW20Z1920)",
            "bez pozycji - Zysk / Strata na kontraktach przy zamknięciu (FIFO, prowizje otwarcia i zamknięcia jako koszt)"),
        new("wyniki na kontraktach", "kontrola wyniku z transakcji; rozliczenie kontraktów wygasłych bez transakcji zamknięcia"),
        new("zapisy w ofertach („ENERGA4”, „ALLEGRO-IPO”, „…PDA”)", "te same akcje co po debiucie (ENERGA, ALLEGRO)"),
    ];

    public string RuleFieldName => "Opis (historia finansowa)";

    public void AfterRules(ImportParseResult result)
    {
        var account = result.Accounts.FirstOrDefault();
        if (account?.Wrapper == AccountWrapper.Standard
            && result.Transactions.Any(t => t.Type == TransactionType.Dividend && t.Tax == 0 && t.InstrumentKey?.StartsWith("PL", StringComparison.Ordinal) == true)
            && !result.Transactions.Any(t => t.Type == TransactionType.Tax))
        {
            result.Warnings.Add("Dywidendy z polskich spółek bez pobranego podatku - jeśli to rachunek IKE lub IKZE, wybierz właściwy typ konta przed importem.");
        }
    }

    private static void ParseFinance(IEnumerable<string> lines, ImportParseResult result, Dictionary<string, ImportedInstrument> instruments, string? account,
        string fileName, RowIds ids)
    {
        foreach (var line in lines)
        {
            // Data;Opis;Kwota - przy dywidendach bywa dodatkowe puste pole przed kwotą.
            var f = line.Split(';');
            if (f.Length < 3 || !CsvTools.TryDate(f[0], out var date))
            {
                continue;
            }

            var description = f[1].Trim();
            var amount = f.Skip(2).Select(CsvTools.Number).LastOrDefault(v => v is not null);
            if (amount is null or 0)
            {
                continue;
            }

            // Rodzaj operacji ustalą reguły importu - tu opis, kwota ze znakiem i spółka (przy dywidendzie).
            var m = DividendRegex().Match(description);
            // Szczegóły dywidendy zagranicznej (brutto, kurs) są w kolejnych polach - po średnikach.
            var foreign = ForeignDividendRegex().Match(string.Join(";", f.Skip(1).Take(f.Length - 2)));
            var isin = foreign.Success ? foreign.Groups["isin"].Value
                : m.Success && m.Groups["isin"].Success ? m.Groups["isin"].Value
                : IsinRegex().Match(description) is { Success: true } im ? im.Groups["isin"].Value : null;
            var name = foreign.Success && foreign.Groups["name"].Value.Trim() is { Length: > 0 } fn ? fn
                : m.Success && m.Groups["name"].Success ? m.Groups["name"].Value.Trim() : null;
            decimal? gross = foreign.Success
                ? Math.Round(Dot(foreign.Groups["qty"].Value) * Dot(foreign.Groups["ps"].Value) * Dot(foreign.Groups["rate"].Value), 2)
                : null;
            ImportedInstrument? instrument = null;
            if (isin is not null || name is not null)
            {
                var market = isin is not null && isin.StartsWith("PL", StringComparison.Ordinal) ? Market("GPW") : (Exchange: (string?)null, Currency: "PLN", Yahoo: (string?)null);
                instrument = Instrument(instruments, isin ?? name!, ShortSymbol(name ?? isin!), name ?? isin!, CurrencyFromIsin(isin), isin, market, register: false);
            }

            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ids.Next($"mbank:f:{CsvTools.Hash(account, date, description, amount)}"),
                Type = amount > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                Date = date,
                CashKey = CashKey(account),
                GrossAmount = Math.Abs(amount.Value),
                Currency = Currencies.Pln,
                Note = m.Success && m.Groups["dp"].Success ? $"Dywidenda (dzień prawa {m.Groups["dp"].Value})" : description,
                SourceLabel = description,
                RuleDriven = true,
                RuleInstrument = instrument,
                RuleDividendGross = gross,
            });
        }
    }

    /// <summary>Liczba z kropką dziesiętną (opisy dywidend zagranicznych).</summary>
    private static decimal Dot(string value) =>
        decimal.TryParse(value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>Wyniki na kontraktach (dzienne rozliczenie): Data;Portfel;ISIN;Papier;Zysk/Strata.</summary>
    private static void ParseFutureResults(IEnumerable<string> lines, List<(DateTime Date, string Contract, string? Isin, decimal Amount)> results)
    {
        foreach (var f in lines.Select(l => l.Split(';')).Where(f => f.Length >= 5))
        {
            if (CsvTools.TryDate(f[0], out var date) && CsvTools.Number(f[4]) is { } amount && f[3].Trim().Length > 0)
            {
                results.Add((date, f[3].Trim(), f[2].Trim() is { Length: 12 } isin ? isin : null, amount));
            }
        }
    }

    /// <summary>
    /// Kontrakty terminowe: wynik każdego zamknięcia (FIFO w punktach × mnożnik z wartości nominalnej) jako Zysk / Strata
    /// na kontraktach, z prowizją otwarcia i zamknięcia jako kosztem. Plik „Wyniki na kontraktach” służy do kontroli
    /// i rozliczenia kontraktów, które wygasły bez transakcji zamknięcia.
    /// </summary>
    private static void AddFutureResults(ImportParseResult result, Dictionary<string, ImportedInstrument> instruments, List<FutureTrade> trades,
        List<(DateTime Date, string Contract, string? Isin, decimal Amount)> daily, string? account)
    {
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        foreach (var contract in trades.Select(t => t.Contract).Concat(daily.Select(d => d.Contract)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var isin = daily.FirstOrDefault(d => d.Contract.Equals(contract, StringComparison.OrdinalIgnoreCase)).Isin;
            if (!instruments.TryGetValue(contract, out var instrument))
            {
                instrument = new ImportedInstrument(contract, contract, $"Kontrakt terminowy {contract}", Currencies.Pln, InstrumentType.Future, isin,
                    Exchange: "WSE", Country: "PL");
                instruments[contract] = instrument;
            }

            ImportedTransaction Result(DateTime date, string externalId, decimal amount, decimal fee, string note) => new()
            {
                ExternalId = externalId,
                Type = amount > 0 ? TransactionType.DerivativeGain : TransactionType.DerivativeLoss,
                Date = date,
                CashKey = CashKey(account),
                InstrumentKey = instrument.Key,
                // Bez wyniku - same koszty jako strata.
                GrossAmount = amount == 0 ? fee : Math.Abs(amount),
                Fee = amount == 0 ? 0 : fee,
                Currency = Currencies.Pln,
                Note = note,
            };

            // Otwarte partie: kierunek (+1 długa, -1 krótka), cena w punktach, liczba, mnożnik, prowizja na kontrakt.
            var open = new List<(int Side, decimal Points, decimal Quantity, decimal Multiplier, decimal CommissionPerUnit)>();
            decimal realized = 0;
            DateTime? last = null;
            foreach (var t in trades.Where(t => t.Contract.Equals(contract, StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Date))
            {
                var multiplier = t.Points * t.Quantity == 0 ? 1 : t.Value / (t.Points * t.Quantity);
                var commission = t.Commission / t.Quantity;
                decimal remaining = t.Quantity, closed = 0, result0 = 0, fee = 0;
                while (remaining > 0 && open.Count > 0 && open[0].Side != t.Side)
                {
                    var lot = open[0];
                    var q = Math.Min(remaining, lot.Quantity);
                    result0 += (t.Points - lot.Points) * lot.Side * q * lot.Multiplier;
                    fee += q * (lot.CommissionPerUnit + commission);
                    closed += q;
                    remaining -= q;
                    open[0] = lot with { Quantity = lot.Quantity - q };
                    if (open[0].Quantity == 0)
                    {
                        open.RemoveAt(0);
                    }
                }

                if (remaining > 0)
                {
                    open.Add((t.Side, t.Points, remaining, multiplier, commission));
                }

                last = t.Date;
                if (closed > 0)
                {
                    realized += result0;
                    result.Transactions.Add(Result(t.Date, t.ExternalId, Math.Round(result0, 2), Math.Round(fee, 2),
                        $"Wynik na kontrakcie {contract}: {result0.ToString("+0.00;-0.00", pl)} zł (zamknięto {closed:0.##} szt.)"));
                }
            }

            var dailySum = daily.Where(d => d.Contract.Equals(contract, StringComparison.OrdinalIgnoreCase)).Sum(d => d.Amount);
            var hasDaily = daily.Any(d => d.Contract.Equals(contract, StringComparison.OrdinalIgnoreCase));
            // Wiersz dzienny jest za każdą sesję otwartej pozycji, więc pozycja otwarta na koniec eksportu też ma wiersze
            // do końca okresu - wygaśnięcie tylko, gdy wyniki sięgają terminu serii z kodu kontraktu.
            if (open.Count > 0 && hasDaily && FutureExpiry(contract) is { } seriesExpiry
                && daily.Where(d => d.Contract.Equals(contract, StringComparison.OrdinalIgnoreCase)).Max(d => d.Date) is var expiry
                && DateOnly.FromDateTime(expiry) >= seriesExpiry && (last is null || DateOnly.FromDateTime(last.Value) <= seriesExpiry))
            {
                // Pozycja do wygaśnięcia kontraktu: reszta wyniku z dziennych rozliczeń.
                var rest = dailySum - realized;
                var fee = open.Sum(o => o.Quantity * o.CommissionPerUnit);
                result.Transactions.Add(Result(expiry, $"mbank:fut:{account}:{contract}:expiry", Math.Round(rest, 2), Math.Round(fee, 2),
                    $"Wynik na kontrakcie {contract} - rozliczenie w dniu wygaśnięcia: {rest.ToString("+0.00;-0.00", pl)} zł ({open.Sum(o => o.Quantity):0.##} szt.)"));
                open.Clear();
                realized = dailySum;
            }

            if (open.Count > 0)
            {
                result.Warnings.Add($"{contract}: {open.Sum(o => o.Quantity):0.##} kontraktów otwartych na koniec historii - wynik zaimportuje się razem z plikami " +
                                    "z okresu zamknięcia (importuj je razem z plikami otwarcia).");
            }
            else if (hasDaily && trades.Any(t => t.Contract.Equals(contract, StringComparison.OrdinalIgnoreCase)) && Math.Abs(dailySum - realized) > 0.01m)
            {
                result.Warnings.Add($"{contract}: wynik z transakcji {realized.ToString("0.00", pl)} zł różni się od wyników na kontraktach {dailySum.ToString("0.00", pl)} zł - " +
                                    "sprawdź, czy zaimportowano wszystkie lata.");
            }
        }
    }

    /// <summary>
    /// Ostatni dzień obrotu serii z kodu kontraktu: trzeci piątek miesiąca wykonania, a gdy nie ma wtedy sesji GPW -
    /// poprzednia sesja. Null, gdy kodu nie da się odczytać.
    /// </summary>
    private static DateOnly? FutureExpiry(string contract)
    {
        var m = FutureRegex().Match(contract.ToUpperInvariant());
        if (!m.Success)
        {
            return null;
        }

        var first = new DateOnly(2000 + int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture), "FGHJKMNQUVXZ".IndexOf(m.Groups["month"].Value[0]) + 1, 1);
        var day = first.AddDays(((int)DayOfWeek.Friday - (int)first.DayOfWeek + 7) % 7 + 14);
        while (!HolidayCalendars.IsWseSessionDay(day))
        {
            day = day.AddDays(-1);
        }

        return day;
    }

    /// <summary>Podatek od dywidendy („… PW: ISIN”) ma w opisie sam ISIN - nazwa spółki z dywidendy o tym samym ISIN-ie.</summary>
    private static void UseNamedDividendCompanies(ImportParseResult result)
    {
        var named = result.Transactions.Select(t => t.RuleInstrument).OfType<ImportedInstrument>().Where(i => i.Isin is not null && i.Name != i.Isin)
            .GroupBy(i => i.Isin!).ToDictionary(g => g.Key, g => g.First());
        for (var i = 0; i < result.Transactions.Count; i++)
        {
            if (result.Transactions[i].RuleInstrument is { Isin: { } isin } candidate && candidate.Name == isin && named.TryGetValue(isin, out var better))
            {
                result.Transactions[i] = result.Transactions[i] with { RuleInstrument = better };
            }
        }
    }

    private static ImportedInstrument Instrument(Dictionary<string, ImportedInstrument> instruments, string key, string symbol, string name, string currency,
        string? isin, (string? Exchange, string Currency, string? Yahoo) market, bool register = true)
    {
        if (instruments.TryGetValue(key, out var existing))
        {
            return existing;
        }

        // Na GPW eMakler podaje skróconą nazwę spółki (np. KETY, PKNORLEN) - ticker z mapy skrótów albo sama nazwa,
        // jeśli wygląda jak ticker; kandydat na symbol notowań jest weryfikowany przy imporcie.
        if (market.Exchange == "WSE" && GpwShortNames.Ticker(name) is { } ticker)
        {
            symbol = ticker;
        }

        var quote = market.Yahoo is not null && symbol.All(char.IsLetterOrDigit) && symbol.Length <= 8 ? symbol + market.Yahoo : null;
        var instrument = new ImportedInstrument(key, symbol, name, market.Exchange == "WSE" ? "PLN" : currency, InstrumentType.Stock, isin, quote, market.Exchange,
            isin is { Length: >= 2 } ? isin[..2] : market.Exchange == "WSE" ? "PL" : null);
        if (register)
        {
            instruments[key] = instrument;
        }

        return instrument;
    }

    /// <summary>Giełda z kolumny eMaklera (np. "USA-NASDAQ", "GPW") → kod giełdy i waluta.</summary>
    private static (string? Exchange, string Currency, string? Yahoo) Market(string value)
    {
        var v = value.Trim().ToUpperInvariant();
        return v switch
        {
            _ when v.Contains("GPW") || v.Contains("WWA") || v.Contains("NEWCONNECT") => ("WSE", "PLN", ".WA"),
            _ when v.Contains("NASDAQ") || v.Contains("NYSE") || v.StartsWith("USA", StringComparison.Ordinal) => ("US", "USD", null),
            _ when v.Contains("XETRA") || v.StartsWith("DEU", StringComparison.Ordinal) => ("GER", "EUR", null),
            _ when v.Contains("LSE") || v.StartsWith("GBR", StringComparison.Ordinal) => ("LSE", "GBP", null),
            _ when v.StartsWith("FRA", StringComparison.Ordinal) => ("PAR", "EUR", null),
            _ when v.StartsWith("NLD", StringComparison.Ordinal) => ("AMS", "EUR", null),
            _ when v.StartsWith("CZE", StringComparison.Ordinal) => ("PRA", "CZK", null),
            _ => (null, "PLN", null),
        };
    }

    /// <summary>Domyślna waluta notowań wg kraju z ISIN (doprecyzowana przy rozpoznaniu instrumentu online).</summary>
    private static string CurrencyFromIsin(string? isin) => (isin is { Length: >= 2 } ? isin[..2] : "PL") switch
    {
        "PL" => "PLN",
        "US" => "USD",
        "GB" => "GBP",
        "CH" => "CHF",
        "CA" => "CAD",
        "DE" or "FR" or "NL" or "IE" or "LU" or "BE" or "AT" or "ES" or "IT" or "FI" or "PT" => "EUR",
        _ => "USD",
    };

    /// <summary>Symbol zastępczy z nazwy (pierwsze słowo) - właściwy ustala rozpoznanie instrumentu online.</summary>
    private static string ShortSymbol(string name)
    {
        var first = name.Trim().ToUpperInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
        return first.Length <= 12 ? first : first[..12];
    }

    private static string? ValueAfter(List<string> lines, string label)
    {
        var index = lines.FindIndex(l => l.Trim().Equals(label, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index + 1 < lines.Count && !lines[index + 1].StartsWith('#') ? lines[index + 1].Trim() : null;
    }

    private static void UpdatePeriod(ImportParseResult result, string? from, string? to)
    {
        if (from is not null && CsvTools.TryDate(from, out var f))
        {
            var d = DateOnly.FromDateTime(f);
            result.PeriodFrom = result.PeriodFrom is { } pf && pf < d ? pf : d;
        }

        if (to is not null && CsvTools.TryDate(to, out var t))
        {
            var d = DateOnly.FromDateTime(t);
            result.PeriodTo = result.PeriodTo is { } pt && pt > d ? pt : d;
        }
    }
}
