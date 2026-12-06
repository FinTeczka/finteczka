using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Budget;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Banks;

/// <summary>
/// Wyciągi bankowe CSV i arkusze XLSX. Kolumny są rozpoznawane po nagłówkach w wariantach nazw różnych banków (mBank: „Lista operacji”
/// i historia rachunku, PKO BP, ING, Pekao, Millennium, Alior, UniCredit, Nest, BNP Paribas, Revolut, Wise, ZEN i inne), separator, kodowanie
/// (UTF-8 albo Windows-1250) i zapis liczb - z treści pliku; bank - z nazwy w pierwszych wierszach albo z układu nagłówka. Plik Erste Banku
/// (dawny Santander) nie ma nagłówka - układ stały (<see cref="HeaderlessErste"/>). Nieznany układ można przypisać ręcznie
/// (<see cref="BankCsvLayout"/>). Pliki w standardzie MT940 (np. ZEN, Nest, Wise) - <see cref="Mt940Parser"/>.
/// </summary>
public sealed partial class BankStatementParser : IBankStatementParser
{
    private static readonly char[] Separators = [';', ',', '\t'];

    /// <summary>Nazwy kolumn (bez polskich znaków, małymi literami) - wcześniejsze w liście mają pierwszeństwo.</summary>
    private static readonly string[] DateNames =
        ["data operacji", "data transakcji", "data", "date", "transaction date", "data zlecenia", "data ksiegowania", "booking date", "data waluty", "value date",
         "started date", "data rozpoczecia", "completed date", "data zrealizowania"];
    private static readonly string[] AmountNames =
        ["kwota w walucie rachunku", "kwota operacji w walucie rachunku", "kwota", "kwota operacji", "kwota transakcji", "amount", "wartosc", "kwota pln"];
    private static readonly string[] DebitNames = ["obciazenia", "obciazenie", "kwota obciazenia", "wydatki", "wyplaty", "debet", "debit", "winien"];
    private static readonly string[] CreditNames = ["uznania", "uznanie", "kwota uznania", "wplywy", "wplaty", "credit", "ma"];
    private static readonly string[] CurrencyNames = ["waluta", "waluta operacji", "waluta transakcji", "currency"];
    private static readonly string[] DescriptionNames =
    [
        "opis operacji", "opis", "tytul", "tytulem", "tytul operacji", "szczegoly transakcji", "szczegoly", "typ operacji", "rodzaj operacji",
        "typ transakcji", "rodzaj transakcji", "description", "title", "details", "opis transakcji", "payment reference", "type", "rodzaj",
    ];
    private static readonly string[] CounterpartyNames =
    [
        "nadawca/odbiorca", "nadawca / odbiorca", "nadawca odbiorca", "odbiorca/nadawca", "kontrahent", "nazwa kontrahenta", "odbiorca", "nadawca",
        "nazwa odbiorcy", "nazwa nadawcy", "counterparty", "merchant", "beneficiary", "payee", "partner", "odbiorca/zleceniodawca", "dane kontrahenta",
        "payee name", "payer name",
    ];
    private static bool IsSenderColumn(string key) =>
        key.Contains("nadaw", StringComparison.Ordinal) || key.Contains("zleceniodaw", StringComparison.Ordinal) || key.Contains("payer", StringComparison.Ordinal);

    private static bool IsReceiverColumn(string key) =>
        key.Contains("odbior", StringComparison.Ordinal) || key.Contains("payee", StringComparison.Ordinal) || key.Contains("beneficiar", StringComparison.Ordinal);

    private static readonly string[] CounterpartyAccountNames =
    [
        "numer konta", "rachunek nadawcy/odbiorcy", "rachunek kontrahenta", "numer rachunku kontrahenta", "numer rachunku odbiorcy", "numer rachunku nadawcy",
        "rachunek odbiorcy", "rachunek nadawcy", "rachunek docelowy", "konto kontrahenta", "iban", "na konto/z konta", "nr rachunku", "payee account number",
    ];
    private static readonly string[] CategoryNames = ["kategoria", "category"];
    private static readonly string[] AccountNames = ["rachunek", "konto", "account", "nazwa rachunku", "numer rachunku/karty"];
    /// <summary>Stan operacji (Revolut, Wise): operacje niezakończone nie są jeszcze wydatkiem ani wpływem.</summary>
    private static readonly string[] StatusNames = ["state", "status"];
    /// <summary>Opłata w osobnej kolumnie (Revolut) - kwota operacji jest bez niej.</summary>
    private static readonly string[] FeeNames = ["fee", "oplata"];
    /// <summary>Stany operacji niezakończonych (bez polskich znaków, małymi literami).</summary>
    private static readonly HashSet<string> NotDone =
    [
        "pending", "reverted", "declined", "failed", "cancelled", "canceled", "oczekujace", "oczekujaca", "odrzucone", "odrzucona", "anulowane",
        "anulowana", "cofnieto", "cofnieta", "cofniete", "w realizacji", "zablokowana",
    ];

    public BankStatementParseResult Parse(byte[] content, string fileName, BankCsvLayout? layout = null)
    {
        var sheet = SpreadsheetReader.IsSpreadsheet(content);
        var lines = sheet ? SheetLines(content) : CsvTools.Lines(CsvTools.Decode(content)).ToList();
        var bank = DetectBank(lines);
        if (layout is null && Mt940Parser.Looks(lines))
        {
            var (mtRows, mtWarnings) = Mt940Parser.Parse(lines);
            if (mtRows.Count == 0)
            {
                mtWarnings.Add("Plik MT940 nie zawiera operacji.");
            }

            return new BankStatementParseResult(bank, "MT940", [], null, mtRows, [], mtWarnings);
        }

        var manual = layout is not null;
        IReadOnlyList<string>? fixedHeaders = null;
        if (layout is null && HeaderlessErste(lines) is { } erste)
        {
            (layout, fixedHeaders) = (erste, ErsteHeaders);
        }

        layout ??= DetectLayout(lines);
        if (layout is null || layout.HeaderRow >= lines.Count)
        {
            // Szkielet bez kolumn (wiersz nagłówków i separator) - do ręcznego przypisania.
            var guess = GuessHeader(lines);
            return new BankStatementParseResult(bank, "Nieznany układ kolumn", guess.Headers, guess.Skeleton, [], guess.Samples,
                ["Nie rozpoznano kolumn daty i kwoty - przypisz je ręcznie."]);
        }

        var headers = fixedHeaders?.ToList() ?? Fields(lines[layout.HeaderRow], layout.Separator);
        var keys = headers.Select(HeaderKey).ToList();
        var known = fixedHeaders is not null ? (BankKind.Erste, "Erste Bank Polska (dawny Santander) - historia rachunku") : KnownFormat(keys);
        // Układ nagłówka jest pewniejszy niż nazwa banku w pierwszych wierszach (operacja z nazwą innego banku w opisie).
        bank = known?.Bank ?? bank;
        int? Column(params string[] names) => keys.Select((k, i) => (k, i)).Where(x => names.Contains(x.k)).Select(x => (int?)x.i).FirstOrDefault();
        var labeled = known?.Bank == BankKind.PkoBp;
        var options = new RowOptions(Column(StatusNames), known?.Bank == BankKind.Revolut && layout.Amount is not null ? Column(FeeNames) : null,
            Column("data odrzucenia"), labeled ? Column("typ transakcji") : null, labeled ? Column("opis transakcji") : null);
        var rows = new List<ParsedBankRow>();
        var samples = new List<IReadOnlyList<string>>();
        var skipped = 0;
        var unfinished = 0;
        for (var i = layout.HeaderRow + 1; i < lines.Count; i++)
        {
            var fields = Fields(lines[i], layout.Separator);
            if (fields.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            if (samples.Count < 5)
            {
                samples.Add(fields);
            }

            if (Unfinished(fields, options))
            {
                unfinished++;
                continue;
            }

            if (ReadRow(fields, layout, keys, i, options) is { } row)
            {
                rows.Add(row);
            }
            else if (fields.Count >= headers.Count - 1)
            {
                skipped++; // wiersz w układzie tabeli, ale bez daty albo kwoty (np. podsumowanie)
            }
        }

        var warnings = new List<string>();
        if (skipped > 0)
        {
            warnings.Add($"Pominięto {skipped} wierszy bez daty lub kwoty.");
        }

        if (unfinished > 0)
        {
            warnings.Add($"Pominięto {unfinished} operacji niezakończonych (oczekujące, odrzucone albo cofnięte) - wejdą z wyciągiem po ich zaksięgowaniu.");
        }

        if (rows.Count == 0)
        {
            warnings.Add("Plik nie zawiera operacji w rozpoznanym układzie kolumn.");
        }

        var kind = sheet ? "Arkusz" : "CSV";
        var format = manual ? $"{kind} - kolumny przypisane ręcznie" : known?.Name ?? $"{kind} - kolumny rozpoznane po nagłówkach";
        return new BankStatementParseResult(bank, format, headers, layout, rows, samples, warnings) { Unverified = !manual && known is { Bank: var b } && UnverifiedBanks.Contains(b) };
    }

    private static List<string> Fields(string line, char separator) =>
        CsvTools.Split(line, separator).Select(f => Collapse(f.Trim().Trim('\'', '"').Trim())).ToList();

    private static string Collapse(string value) => Spaces().Replace(value, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Nagłówek kolumny do porównań: bez „#”, polskich znaków, nawiasów i dwukropka.</summary>
    internal static string HeaderKey(string header)
    {
        var key = BankTransactionClassifier.Normalize(Parentheses().Replace(header.Trim().TrimStart('#'), string.Empty)).Trim(' ', ':', '.');
        return key;
    }

    [GeneratedRegex(@"\([^)]*\)")]
    private static partial Regex Parentheses();

    /// <summary>Pierwszy wiersz, w którym rozpoznane są kolumny daty i kwoty (albo obciążeń/uznań) - przy każdym możliwym separatorze.</summary>
    internal static BankCsvLayout? DetectLayout(IReadOnlyList<string> lines)
    {
        for (var i = 0; i < Math.Min(lines.Count, 200); i++)
        {
            foreach (var separator in Separators)
            {
                var keys = CsvTools.Split(lines[i], separator).Select(HeaderKey).ToList();
                if (keys.Count < 2)
                {
                    continue;
                }

                var layout = LayoutFor(keys, separator);
                if (layout.IsUsable)
                {
                    layout.HeaderRow = i;
                    return layout;
                }
            }
        }

        return null;
    }

    private static BankCsvLayout LayoutFor(IReadOnlyList<string> keys, char separator)
    {
        var used = new HashSet<int>();
        bool Named(int c, string name, bool prefix) => keys[c] == name || prefix && keys[c].StartsWith(name + " ", StringComparison.Ordinal);
        int? Best(string[] names, bool prefix = false, string[]? except = null)
        {
            foreach (var name in names)
            {
                for (var c = 0; c < keys.Count; c++)
                {
                    if (!used.Contains(c) && Named(c, name, prefix) && (except is null || !except.Any(e => Named(c, e, prefix: true))))
                    {
                        used.Add(c);
                        return c;
                    }
                }
            }

            return null;
        }

        List<int> All(string[] names) =>
            names.SelectMany(name => Enumerable.Range(0, keys.Count).Where(c => !used.Contains(c) && keys[c] == name)).Distinct().ToList()
                .Select(c => { used.Add(c); return c; }).Order().ToList();

        var layout = new BankCsvLayout { Separator = separator, Date = Best(DateNames) };
        // „Kwota obciążenia” i „Kwota uznania” zaczynają się od „kwota”, ale to kolumny obciążeń i uznań, a nie kwota ze znakiem.
        layout.Amount = Best(AmountNames, prefix: true, except: [.. DebitNames, .. CreditNames]);
        if (layout.Amount is null)
        {
            layout.Debit = Best(DebitNames, prefix: true);
            layout.Credit = Best(CreditNames, prefix: true);
        }

        // Waluta kwoty: przy kwocie w walucie rachunku - waluta rachunku.
        var accountCurrency = layout.Amount is { } a && keys[a].Contains("walucie rachunku", StringComparison.Ordinal);
        layout.Currency = accountCurrency ? Best(["waluta rachunku"]) ?? Best(CurrencyNames) : Best(CurrencyNames) ?? Best(["waluta rachunku"]);
        layout.Category = Best(CategoryNames);
        layout.Counterparty = All(CounterpartyNames);
        layout.CounterpartyAccount = All(CounterpartyAccountNames);
        layout.Account = Best(AccountNames);
        layout.Description = All(DescriptionNames);
        return layout;
    }

    /// <summary>
    /// Kolumny spoza układu, wzięte z nagłówka: stan operacji, opłata osobno od kwoty (Revolut), dzień odrzucenia (BNP Paribas), a w PKO BP -
    /// rodzaj operacji i pierwsza z kolumn „Etykieta: wartość” (<see cref="LabeledDetails"/>).
    /// </summary>
    private sealed record RowOptions(int? Status, int? Fee, int? Rejected, int? Type, int? LabeledFrom);

    /// <summary>Operacja niezakończona: oczekująca, odrzucona, cofnięta - jeszcze nie wydatek ani wpływ (pojawi się w kolejnym wyciągu zaksięgowana).</summary>
    private static bool Unfinished(IReadOnlyList<string> fields, RowOptions options) =>
        options.Status is { } status && status < fields.Count && NotDone.Contains(BankTransactionClassifier.Normalize(fields[status]))
        || options.Rejected is { } rejected && rejected < fields.Count && fields[rejected].Length > 0;

    private static ParsedBankRow? ReadRow(IReadOnlyList<string> fields, BankCsvLayout layout, IReadOnlyList<string> keys, int line, RowOptions options)
    {
        string? Field(int? index) => index is { } i && i < fields.Count && fields[i].Length > 0 ? fields[i] : null;
        if (!TryDate(Field(layout.Date), out var date))
        {
            return null;
        }

        string? currency = null;
        decimal? amount;
        if (layout.Amount is not null)
        {
            amount = Money(Field(layout.Amount), out currency);
        }
        else
        {
            var debit = Money(Field(layout.Debit), out var debitCurrency);
            var credit = Money(Field(layout.Credit), out var creditCurrency);
            amount = debit is null && credit is null ? null : (credit ?? 0) - Math.Abs(debit ?? 0);
            currency = debitCurrency ?? creditCurrency;
        }

        if (amount is null)
        {
            return null;
        }

        if (options.Fee is { } feeColumn && Money(Field(feeColumn), out _) is { } fee)
        {
            amount -= Math.Abs(fee);
        }

        currency = Field(layout.Currency) is { } c && CurrencyCode().IsMatch(c.ToUpperInvariant()) ? c.ToUpperInvariant() : currency ?? "PLN";
        string? Join(IEnumerable<int> columns) =>
            columns.Select(c => Field(c)).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } parts ? string.Join(" · ", parts) : null;
        // Osobne rachunki nadawcy i odbiorcy (Alior, Pekao): przy wydatku kontrahentem jest odbiorca, przy wpływie - nadawca.
        var counterpartyColumns = layout.CounterpartyAccount.OrderByDescending(c => c < keys.Count
            && (amount < 0 ? keys[c].Contains("odbior", StringComparison.Ordinal) || keys[c].Contains("docelow", StringComparison.Ordinal)
                           : keys[c].Contains("nadaw", StringComparison.Ordinal) || keys[c].Contains("zrodl", StringComparison.Ordinal)));
        // Osobne kolumny nadawcy i odbiorcy (BNP Paribas, Wise): przy wydatku kontrahentem jest odbiorca, przy wpływie - nadawca; druga kolumna
        // to właściciel konta (jego nazwisko w kontrahencie robiłoby z każdej operacji przelew własny).
        var senders = layout.Counterparty.Where(c => c < keys.Count && IsSenderColumn(keys[c]) && !IsReceiverColumn(keys[c])).ToList();
        var receivers = layout.Counterparty.Where(c => c < keys.Count && IsReceiverColumn(keys[c]) && !IsSenderColumn(keys[c])).ToList();
        var counterpartyNames = senders.Count > 0 && receivers.Count > 0 ? layout.Counterparty.Except(amount < 0 ? senders : receivers).ToList() : layout.Counterparty;
        // Kontrahent z adresem w jednym polu („nazwa|ulica|kod miasto” - Nest Bank): sama nazwa.
        var counterparty = Join(counterpartyNames)?.Split('|')[0].Trim() is { Length: > 0 } name ? name : null;
        var description = (Join(layout.Description) ?? Join(counterpartyNames) ?? "").Replace('|', ' ');
        string? labeledAccount = null;
        if (options.LabeledFrom is { } from)
        {
            var details = LabeledDetails(Field(options.Type), fields.Skip(from));
            (description, counterparty, labeledAccount) = (details.Description, details.Counterparty ?? counterparty, details.Account);
            date = details.Date ?? date;
        }

        // Bez kolumny rachunku kontrahenta (mBank „Lista operacji”) - numer bywa na końcu opisu.
        var counterpartyAccount = counterpartyColumns.Select(c => Field(c)).OfType<string>().FirstOrDefault() ?? labeledAccount
                                  ?? AccountNumberInText().Matches(description).LastOrDefault()?.Value;
        return new ParsedBankRow(line, date, amount.Value, currency, description, counterparty, counterpartyAccount, Field(layout.Category),
            Field(layout.Account));
    }

    /// <summary>
    /// PKO BP: szczegóły operacji w polach „Etykieta: wartość” w kolumnie opisu i kolumnach bez nazw za nią - tytuł, kontrahent i jego rachunek,
    /// miejsce płatności kartą i dzień jej wykonania (kolumna daty to dzień księgowania). Numery kart i referencje nie trafiają do opisu.
    /// </summary>
    internal static (string Description, string? Counterparty, string? Account, DateOnly? Date) LabeledDetails(string? type, IEnumerable<string> fields)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(type))
        {
            parts.Add(type);
        }

        string? counterparty = null;
        string? account = null;
        DateOnly? date = null;
        foreach (var field in fields.Where(f => f.Length > 0))
        {
            var match = LabeledField().Match(field);
            if (!match.Success)
            {
                parts.Add(field);
                continue;
            }

            var value = match.Groups["value"].Value.Trim();
            switch (BankTransactionClassifier.Normalize(match.Groups["label"].Value))
            {
                case "tytul":
                    if (value.Any(char.IsLetter)) // przy kartach - sam numer referencyjny
                    {
                        parts.Add(value);
                    }

                    break;
                case "nazwa odbiorcy" or "nazwa nadawcy":
                    counterparty ??= value;
                    break;
                case "rachunek odbiorcy" or "rachunek nadawcy":
                    account ??= value;
                    break;
                case "lokalizacja":
                    var place = Location().Match(value);
                    var merchant = place.Success ? place.Groups["address"].Value.Trim() : value;
                    counterparty ??= merchant;
                    parts.Add(place.Success && place.Groups["city"].Value.Trim() is { Length: > 0 } city ? $"{merchant} {city}" : merchant);
                    break;
                case "data wykonania operacji" or "data i czas operacji":
                    if (value.Length >= 10 && TryDate(value[..10], out var executed))
                    {
                        date = executed;
                    }

                    break;
                case "adres odbiorcy" or "adres nadawcy" or "numer karty" or "numer referencyjny" or "oryginalna kwota operacji" or "numer telefonu"
                    or "referencje wlasne zleceniodawcy" or "nazwa i nr identyfikatora" or "symbol formularza" or "okres platnosci":
                    break;
                default:
                    parts.Add(field);
                    break;
            }
        }

        return (string.Join(" · ", parts.Distinct(StringComparer.OrdinalIgnoreCase)), counterparty, account, date);
    }

    [GeneratedRegex(@"^(?<label>[\p{L} ]{3,40}):\s*(?<value>.*)$")]
    private static partial Regex LabeledField();

    [GeneratedRegex(@"^Adres:\s*(?<address>.*?)(?:\s+Miasto:\s*(?<city>.*?))?(?:\s+Kraj:.*)?$")]
    private static partial Regex Location();

    /// <summary>Arkusz (XLSX, XLS) jako wiersze tekstu z tabulatorem - dalej jak CSV (komórki w cudzysłowach, nowe linie w komórce jako odstęp).</summary>
    private static List<string> SheetLines(byte[] content) =>
        SpreadsheetReader.FirstSheet(content)
            .Where(row => row.Any(c => !string.IsNullOrWhiteSpace(c)))
            .Select(row => string.Join('\t', row.Select(c => "\"" + (c ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")))
            .ToList();

    private static readonly string[] ErsteHeaders = ["Data księgowania", "Data operacji", "Opis", "Kontrahent", "Rachunek kontrahenta", "Kwota", "Saldo po operacji", "Nr"];

    /// <summary>
    /// Erste Bank Polska (dawny Santander): plik bez wiersza nazw kolumn - pierwszy wiersz to podsumowanie rachunku (daty okresu, numer rachunku
    /// z apostrofem, nazwa, waluta, salda, liczba operacji), dalej operacje: data księgowania, data operacji, opis, kontrahent, jego rachunek,
    /// kwota, saldo po operacji, numer. Separator przecinek albo średnik (do wyboru przy eksporcie).
    /// </summary>
    internal static BankCsvLayout? HeaderlessErste(IReadOnlyList<string> lines)
    {
        if (lines.Count < 2)
        {
            return null;
        }

        foreach (var separator in new[] { ',', ';' })
        {
            var summary = CsvTools.Split(lines[0], separator).Select(f => f.Trim()).ToArray();
            var first = CsvTools.Split(lines[1], separator).Select(f => f.Trim()).ToArray();
            if (summary.Length >= 8 && TryDate(summary[0], out _) && TryDate(summary[1], out _) && summary[2].StartsWith('\'')
                && summary[2].Count(char.IsDigit) >= 20 && first.Length >= 7 && TryDate(first[0], out _) && TryDate(first[1], out _))
            {
                return new BankCsvLayout
                {
                    Separator = separator, HeaderRow = 0, Date = 1, Description = [2], Counterparty = [3], CounterpartyAccount = [4], Amount = 5,
                };
            }
        }

        return null;
    }

    [GeneratedRegex(@"\b(?:PL)?\d{16,28}\b")]
    private static partial Regex AccountNumberInText();

    [GeneratedRegex("^[A-Z]{3}$")]
    private static partial Regex CurrencyCode();

    [GeneratedRegex(@"\b([A-Z]{3})\b")]
    private static partial Regex CurrencySuffix();

    /// <summary>Kwota „1 000,00 PLN”, „-18,00”, „−12,5”, „(12,00)”, „1.234,56 EUR”; waluta z dopisku w polu, jeśli jest.</summary>
    internal static decimal? Money(string? value, out string? currency)
    {
        currency = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim().Replace('−', '-').Replace('–', '-');
        if (CurrencySuffix().Match(text.ToUpperInvariant()) is { Success: true } m)
        {
            currency = m.Groups[1].Value;
        }

        var negative = text.StartsWith('(') && text.EndsWith(')');
        var digits = new string(text.Where(ch => char.IsDigit(ch) || ch is ',' or '.' or '-' or '+' or ' ' or ' ' or ' ').ToArray());
        return CsvTools.Number(digits) is { } number ? negative ? -Math.Abs(number) : number : null;
    }

    private static readonly string[] DateFormats =
        ["yyyy-MM-dd", "dd.MM.yyyy", "dd-MM-yyyy", "dd/MM/yyyy", "yyyy.MM.dd", "yyyy/MM/dd", "d.M.yyyy", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm",
         "dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy HH:mm", "yyyy-MM-ddTHH:mm:ss"];

    internal static bool TryDate(string? value, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (DateTime.TryParseExact(value.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            date = DateOnly.FromDateTime(parsed);
            return true;
        }

        // Arkusz bez formatu daty w komórce: liczba seryjna Excela (dni od 30.12.1899) - 20 000 to rok 1954, 80 000 to 2119.
        if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is >= 20_000 and < 80_000)
        {
            date = DateOnly.FromDateTime(DateTime.FromOADate(serial));
            return true;
        }

        return false;
    }

    /// <summary>Bank z nagłówka pliku (nazwa w pierwszych wierszach).</summary>
    private static BankKind DetectBank(IReadOnlyList<string> lines)
    {
        var head = BankTransactionClassifier.Normalize(string.Join(' ', lines.Take(40)));
        return head switch
        {
            _ when head.Contains("mbank", StringComparison.Ordinal) => BankKind.MBank,
            _ when head.Contains("pekao", StringComparison.Ordinal) => BankKind.Pekao,
            _ when head.Contains("alior", StringComparison.Ordinal) => BankKind.Alior,
            _ when head.Contains("unicredit", StringComparison.Ordinal) => BankKind.UniCredit,
            _ when Regex.IsMatch(head, @"\bzen\b|zen\.com|zenolt") => BankKind.Zen,
            _ => BankKind.Other,
        };
    }

    /// <summary>Banki z układem z publicznego kodu open source, jeszcze niesprawdzonym na prawdziwym pliku.</summary>
    private static readonly HashSet<BankKind> UnverifiedBanks =
        [BankKind.PkoBp, BankKind.Ing, BankKind.Millennium, BankKind.Erste, BankKind.Revolut, BankKind.Wise, BankKind.Nest, BankKind.BnpParibas];

    /// <summary>Znane układy nagłówka: bank i opis formatu w podglądzie importu.</summary>
    private static (BankKind Bank, string Name)? KnownFormat(IReadOnlyList<string> keys)
    {
        var joined = string.Join(';', keys);
        bool Starts(string prefix) => joined.StartsWith(prefix, StringComparison.Ordinal);
        return joined switch
        {
            _ when Starts("data operacji;opis operacji;rachunek;kategoria;kwota") => (BankKind.MBank, "mBank - lista operacji"),
            _ when Starts("data ksiegowania;data operacji;opis operacji;tytul;nadawca/odbiorca;numer konta;kwota") => (BankKind.MBank, "mBank - historia rachunku"),
            _ when Starts("data operacji;data waluty;typ transakcji;kwota;waluta;saldo po transakcji;opis transakcji") => (BankKind.PkoBp, "PKO BP - historia rachunku"),
            _ when Starts("data transakcji;data ksiegowania;dane kontrahenta;tytul;nr rachunku;nazwa banku;szczegoly;nr transakcji;kwota transakcji") =>
                (BankKind.Ing, "ING Bank Śląski - lista transakcji"),
            _ when Starts("numer rachunku/karty;data transakcji;data rozliczenia;rodzaj transakcji;na konto/z konta;odbiorca/zleceniodawca;opis;obciazenia;uznania") =>
                (BankKind.Millennium, "Bank Millennium - historia transakcji"),
            _ when Starts("type;product;started date;completed date;description;amount;fee;currency;state")
                   || Starts("rodzaj;produkt;data rozpoczecia;data zrealizowania;opis;kwota;oplata;waluta;state") => (BankKind.Revolut, "Revolut - wyciąg konta"),
            _ when Starts("transferwise id;date") => (BankKind.Wise, "Wise - wyciąg salda"),
            _ when Starts("data ksiegowania;data operacji;rodzaj operacji;kwota;waluta;dane kontrahenta;numer rachunku kontrahenta;tytul operacji") =>
                (BankKind.Nest, "Nest Bank - historia operacji"),
            _ when Starts("data transakcji;data zaksiegowania;data odrzucenia;kwota;waluta;nadawca;odbiorca;opis") => (BankKind.BnpParibas, "BNP Paribas - zestawienie operacji"),
            _ => null,
        };
    }

    /// <summary>Gdy nic nie rozpoznano: najdłuższy wiersz jako nagłówki i kilka kolejnych jako przykład - do ręcznego przypisania.</summary>
    private static (IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Samples, BankCsvLayout? Skeleton) GuessHeader(IReadOnlyList<string> lines)
    {
        var separator = Separators.OrderByDescending(s => lines.Take(80).Sum(l => l.Count(ch => ch == s))).First();
        var index = lines.Take(80).Select((l, i) => (Count: CsvTools.Split(l, separator).Length, i)).OrderByDescending(x => x.Count).ThenBy(x => x.i).FirstOrDefault().i;
        return lines.Count == 0
            ? ([], [], null)
            : (Fields(lines[index], separator), lines.Skip(index + 1).Take(5).Select(l => (IReadOnlyList<string>)Fields(l, separator)).ToList(),
                new BankCsvLayout { HeaderRow = index, Separator = separator });
    }
}
