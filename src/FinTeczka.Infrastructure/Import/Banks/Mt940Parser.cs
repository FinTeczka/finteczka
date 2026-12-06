using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;

namespace FinTeczka.Infrastructure.Import.Banks;

/// <summary>
/// Wyciągi w standardzie SWIFT MT940 (ZEN, a także polskie banki dla firm i część kont osobistych). Plik może zawierać kilka wyciągów
/// (rachunków): rachunek z pola :25:, waluta z salda otwarcia :60F:/:60M:, operacje z :61: (data waluty, obciążenie/uznanie, kwota)
/// i opisy z :86: - także w układzie z podpolami (~20…~29 tytuł, ~32/~33 kontrahent, ~31/~38 rachunek; warianty z „&lt;”, „^” i „?”).
/// </summary>
internal static partial class Mt940Parser
{
    /// <summary>Plik MT940: znaczniki wyciągu i operacji na początku wierszy.</summary>
    public static bool Looks(IReadOnlyList<string> lines) =>
        lines.Any(l => l.StartsWith(":20:", StringComparison.Ordinal)) && lines.Any(l => l.StartsWith(":61:", StringComparison.Ordinal));

    public static (List<ParsedBankRow> Rows, List<string> Warnings) Parse(IReadOnlyList<string> lines)
    {
        var rows = new List<ParsedBankRow>();
        var warnings = new List<string>();
        string? account = null, currency = null;
        var skipped = 0;
        (int Line, string Field61, StringBuilder Details)? pending = null;
        string? tag = null;

        void Flush()
        {
            if (pending is not { } p)
            {
                return;
            }

            if (Operation(p.Field61, p.Details.ToString(), currency ?? "PLN", account, p.Line) is { } row)
            {
                rows.Add(row);
            }
            else
            {
                skipped++;
            }

            pending = null;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].TrimEnd();
            if (Tag().Match(line) is { Success: true } m)
            {
                tag = m.Groups[1].Value;
                var value = line[m.Length..];
                switch (tag)
                {
                    case "20":
                        Flush();
                        (account, currency) = (null, null);
                        break;
                    case "25":
                        account = value.Trim().TrimStart('/');
                        break;
                    case "60F" or "60M":
                        currency = Balance().Match(value) is { Success: true } b ? b.Groups[1].Value : currency;
                        break;
                    case "61":
                        Flush();
                        pending = (i, value, new StringBuilder());
                        break;
                    case "86":
                        pending?.Details.Append(value);
                        break;
                    default:
                        if (tag.StartsWith("62", StringComparison.Ordinal) || tag.StartsWith("64", StringComparison.Ordinal) || tag.StartsWith("65", StringComparison.Ordinal))
                        {
                            Flush();
                        }

                        break;
                }
            }
            else if (line.StartsWith('-') || line.StartsWith('{'))
            {
                continue; // koniec bloku albo nagłówek SWIFT
            }
            else if (tag == "86" && pending is { } p)
            {
                // Ciąg dalszy opisu w kolejnych wierszach; nowe podpole (~32…) - bez dodatkowej spacji.
                p.Details.Append(line.StartsWith(' ') || SubfieldStart().IsMatch(line) ? line : " " + line);
            }
        }

        Flush();
        if (skipped > 0)
        {
            warnings.Add($"Pominięto {skipped} operacji :61: w nieznanym zapisie.");
        }

        return (rows, warnings);
    }

    /// <summary>:61:RRMMDD[MMDD](R)D|C[kod]kwota typ referencja - np. „2610021002D45,00NMSCNONREF//123”.</summary>
    private static ParsedBankRow? Operation(string field61, string details, string currency, string? account, int line)
    {
        if (Statement().Match(field61) is not { Success: true } m
            || !DateOnly.TryParseExact(m.Groups["date"].Value, "yyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || !decimal.TryParse(m.Groups["amount"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var amount))
        {
            return null;
        }

        // D - obciążenie, C - uznanie; RD/RC - storno (odwrotny znak).
        var sign = m.Groups["mark"].Value switch { "D" or "RC" => -1, _ => 1 };
        var (description, counterparty, counterpartyAccount) = Details(details);
        if (description.Length == 0)
        {
            description = m.Groups["rest"].Value.Split("//")[0].Trim() is { Length: > 0 } reference && reference != "NONREF" ? reference : "";
        }

        return new ParsedBankRow(line, date, sign * amount, currency, description, counterparty, counterpartyAccount, null, account);
    }

    private static readonly char[] SubfieldMarkers = ['~', '<', '^', '?'];

    /// <summary>
    /// Opis :86: - z podpolami (polski standard ~NN, warianty &lt;NN, ^NN, niemiecki ?NN): tytuł z 20-29 i 60-63, kontrahent z 32-33,
    /// rachunek z 38 albo 31; bez podpól - cały tekst jako opis.
    /// </summary>
    internal static (string Description, string? Counterparty, string? Account) Details(string text)
    {
        var marker = SubfieldMarkers.FirstOrDefault(c => Regex.IsMatch(text, $@"{Regex.Escape(c.ToString())}\d\d"));
        if (marker == default)
        {
            return (Collapse(text), null, null);
        }

        var fields = new Dictionary<int, string>();
        foreach (Match f in Regex.Matches(text, $@"{Regex.Escape(marker.ToString())}(\d\d)([^{Regex.Escape(marker.ToString())}]*)"))
        {
            var key = int.Parse(f.Groups[1].Value, CultureInfo.InvariantCulture);
            fields[key] = fields.GetValueOrDefault(key) + f.Groups[2].Value;
        }

        // Tytuł bywa pocięty co 27 znaków (wtedy kolejne podpole to ciąg dalszy słowa); krótsze podpole to osobny fragment - ze spacją.
        string Join(IEnumerable<int> keys)
        {
            var sb = new StringBuilder();
            foreach (var part in keys.Select(k => fields.GetValueOrDefault(k)).OfType<string>())
            {
                sb.Append(part.TrimEnd());
                if (part.TrimEnd().Length < 27)
                {
                    sb.Append(' ');
                }
            }

            return Collapse(sb.ToString());
        }
        var description = Join(Enumerable.Range(20, 10).Concat(Enumerable.Range(60, 4)));
        var counterparty = Join([32, 33]);
        var account = Join([38]) is { Length: > 0 } iban ? iban : Join([31]);
        return (description.Length > 0 ? description : Join([0]), counterparty.Length > 0 ? counterparty : null, account.Length > 0 ? account : null);
    }

    private static string Collapse(string value) => Regex.Replace(value, @"\s+", " ").Trim();

    [GeneratedRegex(@"^[~<^?]\d\d")]
    private static partial Regex SubfieldStart();

    [GeneratedRegex(@"^:(\d\d[A-Z]?):")]
    private static partial Regex Tag();

    [GeneratedRegex(@"^[CD]\d{6}([A-Z]{3})")]
    private static partial Regex Balance();

    [GeneratedRegex(@"^(?<date>\d{6})(?<entry>\d{4})?(?<mark>R?[DC])(?<fund>[A-Z])?(?<amount>\d+,\d*)(?<rest>.*)$")]
    private static partial Regex Statement();
}
