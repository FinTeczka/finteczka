using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Generali Investments TFI - wydruk „Moje inwestycje” (podsumowanie stanu rejestrów, strona zapisana z serwisu transakcyjnego jako HTML).
/// Plik ma tylko stan rejestrów na dzień wyceny - jednostki, cenę, zysk i wartość, bez historii operacji - więc import porównuje go ze stanem
/// konta w aplikacji (<see cref="ImportHoldings"/>). Rachunki emerytalne (PPE, PPK, IKE, IKZE) - rejestry zwykłe są pomijane, bo bez dat
/// i kosztów nabycia nie da się policzyć podatku od ich umorzeń. Rachunek papierów na każdy rodzaj składki (podstawowa, dodatkowa).
/// </summary>
public sealed partial class GeneraliPpeImporter : ITransactionImporter
{
    /// <summary>„Giełda” funduszy Generali - zawęża dopasowanie skrótów funduszy do walorów z tych plików.</summary>
    public const string Exchange = "GENERALI TFI";

    public string Key => "generali-ppe";
    public string DisplayName => "Generali PPE";
    public string Description => "Serwis transakcyjny Generali Investments TFI → Moje inwestycje → drukuj, zapisz stronę jako HTML. Plik ma tylko stan rejestrów " +
                                 "na dzień wyceny: pierwszy import doda jednostki funduszy, kolejne (co kilka miesięcy) - składki i zmiany jednostek od poprzedniej wyceny.";
    public BrokerKind Broker => BrokerKind.Generali;
    public IReadOnlyList<string> FileExtensions => [".html", ".htm"];
    public bool IsMock => false;

    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    [GeneratedRegex(@"<tr\b(?<attrs>[^>]*)>(?<body>.*?)(?=<tr\b|</tr>)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"<t[dh]\b(?<attrs>[^>]*)>(?<body>.*?)</t[dh]>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"class\s*=\s*""(?<class>[^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex ClassRegex();

    [GeneratedRegex(@"<span\b[^>]*class\s*=\s*""[^""]*\bprodukt\b[^""]*""[^>]*>(?<name>.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ProductRegex();

    [GeneratedRegex(@"<span\b[^>]*class\s*=\s*""[^""]*\bfundusz\b[^""]*""[^>]*>(?<name>.*?)</span>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FundRegex();

    [GeneratedRegex(@"umowaTypId=(?<id>[A-Za-z0-9_-]+)")]
    private static partial Regex ContractRegex();

    [GeneratedRegex(@"Data wyceny:\s*(?<date>\d{4}-\d{2}-\d{2})")]
    private static partial Regex ValuationDateRegex();

    [GeneratedRegex(@"[-−]?\d[\d\s]*(?:,\d+)?")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"\s*\bkat\.?\s*(?<category>[A-Z0-9]{1,3})\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex CategoryRegex();

    [GeneratedRegex(@"<script\b.*?</script>|<style\b.*?</style>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();

    [GeneratedRegex(@"\b[A-Z]{3}\b")]
    private static partial Regex CurrencyRegex();

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var reader = new StreamReader(content, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return Parse(await reader.ReadToEndAsync(ct));
    }

    /// <summary>Umowa (produkt) z wydruku - konto w aplikacji, rodzaje składek - jego rachunki papierów.</summary>
    private sealed record Product(string Key, string Name, string? Contract, AccountWrapper Wrapper)
    {
        public List<string> Groups { get; } = [];
        public string CashKey => $"{Key}:PLN";
        public string GroupKey(string group) => $"{Key}:{group}";
    }

    internal static ImportParseResult Parse(string html)
    {
        if (!html.Contains("Generali", StringComparison.OrdinalIgnoreCase) || !html.Contains("rejestr", StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException("To nie jest wydruk „Moje inwestycje” z serwisu Generali Investments TFI (podsumowanie stanu rejestrów).");
        }

        html = ScriptRegex().Replace(html, "");
        var result = new ImportParseResult { Source = "Generali TFI (stan rejestrów)" };
        var products = new List<Product>();
        var dates = new SortedSet<DateOnly>();
        var skipped = new SortedSet<string>(StringComparer.Ordinal);
        var mismatches = new List<string>();
        var overProfit = new List<string>();
        Product? product = null;
        string? group = null;
        DateOnly? valuation = null;
        decimal? fileTotal = null;

        foreach (Match row in RowRegex().Matches(html))
        {
            var body = row.Groups["body"].Value;
            var rowClass = ClassOf(row.Groups["attrs"].Value);
            if (rowClass.Contains("tytul_typ_rejestru", StringComparison.Ordinal))
            {
                valuation = ValuationDateRegex().Match(Text(body)) is { Success: true } m
                    ? DateOnly.ParseExact(m.Groups["date"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : null;
                continue;
            }

            var cells = CellRegex().Matches(body).Select(c => (Class: ClassOf(c.Groups["attrs"].Value), Body: c.Groups["body"].Value)).ToList();
            if (cells.Count == 1 && cells[0].Class.Contains("fundusz_produkt", StringComparison.Ordinal))
            {
                if (ProductRegex().Match(cells[0].Body) is { Success: true } p)
                {
                    // Nagłówek umowy (produktu): nazwa za menu operacji, numer umowy z odnośników dyspozycji.
                    var name = Text(p.Groups["name"].Value);
                    var contract = ContractRegex().Match(cells[0].Body) is { Success: true } c ? c.Groups["id"].Value : null;
                    product = new Product($"generali:{contract ?? name}", name.Length <= 80 ? name : name[..80], contract, WrapperOf(name));
                    group = null;
                }
                else
                {
                    group = Text(cells[0].Body); // rodzaj składki, np. „Składka podstawowa”
                }

                continue;
            }

            if (rowClass.Contains("wiersz_", StringComparison.Ordinal) && cells.Count >= 6 && FundRegex().Match(cells[1].Body) is { Success: true } fund)
            {
                var register = Text(cells[0].Body);
                if (product is null || product.Wrapper == AccountWrapper.Standard)
                {
                    skipped.Add(product?.Name ?? "bez nazwy umowy");
                    continue;
                }

                var date = valuation ?? throw new DomainException($"Rejestr {register}: plik nie podaje dnia wyceny („Data wyceny”).");
                var fundName = Text(fund.Groups["name"].Value);
                var price = Number(cells[2].Body);
                var quantity = Number(cells[3].Body);
                var profit = Number(cells[4].Body);
                if (cells[4].Class.Contains("minus", StringComparison.Ordinal) && profit > 0)
                {
                    profit = -profit;
                }

                var value = Number(cells[5].Body);
                if (price is null || quantity is null || value is null)
                {
                    throw new DomainException($"Rejestr {register}: nie udało się odczytać ceny, liczby jednostek albo wartości.");
                }

                group ??= "Rejestr";
                if (!products.Contains(product))
                {
                    products.Add(product);
                }

                if (!product.Groups.Contains(group))
                {
                    product.Groups.Add(group);
                }

                dates.Add(date);
                if (result.Instruments.All(i => i.Key != fundName))
                {
                    var subfund = fundName.Split('/')[0].Trim();
                    result.Instruments.Add(new ImportedInstrument(fundName, FundSymbol(subfund), subfund.Length <= 200 ? subfund : subfund[..200], CurrencyOf(cells[2].Body),
                        InstrumentType.Fund, Exchange: Exchange, Country: "PL", Prices: [(date, price.Value)]) { WithoutQuotes = true });
                }

                var computed = MoneyMath.Round2(quantity.Value * price.Value);
                if (Math.Abs(computed - value.Value) > Math.Max(0.05m, value.Value * 0.001m))
                {
                    mismatches.Add($"{register}: {Money(quantity.Value)} j.u. × {Money(price.Value)} = {Money(computed)} zł, w pliku {Money(value.Value)} zł");
                }

                // Wpłaty netto = wartość - zysk; zysk większy niż wartość (niespójny plik) - wpłaty 0 zł, jednostki i tak trafiają na konto.
                var cost = value.Value - (profit ?? 0);
                if (cost < 0)
                {
                    overProfit.Add(register);
                    cost = 0;
                }

                result.Holdings.Add(new ImportedHolding(product.GroupKey(group), fundName, quantity.Value, price.Value, value.Value, cost) { Register = register });
                continue;
            }

            // Podsumowanie wszystkich rejestrów („Wartość PLN”) - kontrola sumy.
            if (cells.Count >= 3 && cells[0].Class.Contains("summary_row", StringComparison.Ordinal) && Text(cells[0].Body).StartsWith("Wartość", StringComparison.OrdinalIgnoreCase))
            {
                fileTotal = Number(cells[^1].Body);
            }
        }

        if (result.Holdings.Count == 0)
        {
            throw new DomainException(skipped.Count > 0
                ? $"W pliku nie ma rejestrów PPE (ani PPK, IKE, IKZE) - pominięto umowy: {string.Join(", ", skipped)}."
                : "W pliku nie znaleziono rejestrów funduszy - zapisz stronę „Moje inwestycje” (wydruk) jako HTML.");
        }

        foreach (var p in products)
        {
            result.Accounts.Add(new ImportedBrokerAccount(p.Key, p.Name, BrokerKind.Generali, Currencies.Pln,
                [new ImportedCashAccount(p.CashKey, "Środki PLN", Currencies.Pln)],
                p.Groups.Select(g => new ImportedSecuritiesAccount(p.GroupKey(g), g, p.CashKey)).ToList())
            {
                AccountNumber = p.Contract,
                Wrapper = p.Wrapper,
            });
        }

        result.HoldingsDate = dates.Max;
        result.HoldingsContract = "generali";
        if (dates.Count > 1)
        {
            result.Warnings.Add($"Rejestry mają różne dni wyceny ({string.Join(", ", dates.Select(d => d.ToString("dd.MM.yyyy", Pl)))}) - import przyjmie najnowszy.");
        }

        if (mismatches.Count > 0)
        {
            result.Warnings.Add($"Wartość części rejestrów nie zgadza się z jednostkami × ceną - import przyjmie jednostki i cenę: {string.Join("; ", mismatches)}.");
        }

        if (overProfit.Count > 0)
        {
            result.Warnings.Add($"Zysk większy niż wartość rejestru ({string.Join(", ", overProfit)}) - wpłaty netto przyjęte jako 0 zł, cały stan jako zysk.");
        }

        if (skipped.Count == 0 && fileTotal is { } total && Math.Abs(total - result.Holdings.Sum(h => h.Value)) > 0.05m)
        {
            result.Warnings.Add($"Suma wartości rejestrów ({Money(result.Holdings.Sum(h => h.Value))} zł) różni się od podsumowania w pliku ({Money(total)} zł).");
        }

        if (skipped.Count > 0)
        {
            result.Warnings.Add($"Pominięto rejestry umów spoza rachunków emerytalnych: {string.Join(", ", skipped)} - bez historii operacji nie da się policzyć " +
                                "podatku od ich umorzeń.");
        }

        return result;
    }

    /// <summary>
    /// Skrót funduszu: „GEN-”, inicjały słów nazwy subfunduszu (bez „Generali”, polskie litery bez ogonków) i kategoria jednostek -
    /// np. „Generali Akcje Małych i Średnich Spółek kat. C” → „GEN-AMISS-C”. Nazwa zostaje pełna - skrót tylko do list.
    /// </summary>
    internal static string FundSymbol(string subfund)
    {
        var category = CategoryRegex().Match(subfund);
        var name = category.Success ? subfund[..category.Index] : subfund;
        var initials = string.Concat(name.Split([' ', ':', '-', '/', ',', '.'], StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !w.Equals("Generali", StringComparison.OrdinalIgnoreCase) && char.IsLetterOrDigit(w[0]))
            .Select(w => Ascii(char.ToUpperInvariant(w[0]))));
        var symbol = $"GEN-{(initials.Length > 0 ? initials : "FUND")}{(category.Success ? "-" + category.Groups["category"].Value.ToUpperInvariant() : "")}";
        return symbol.Length <= 32 ? symbol : symbol[..32];
    }

    private static char Ascii(char c) => c switch
    {
        'Ą' => 'A', 'Ć' => 'C', 'Ę' => 'E', 'Ł' => 'L', 'Ń' => 'N', 'Ó' => 'O', 'Ś' => 'S', 'Ź' or 'Ż' => 'Z',
        _ => c,
    };

    /// <summary>Rodzaj rachunku z nazwy umowy - import obsługuje rachunki emerytalne (zysk bez podatku na bieżąco).</summary>
    private static AccountWrapper WrapperOf(string product)
    {
        var first = product.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant();
        return first switch
        {
            "PPE" => AccountWrapper.Ppe,
            "PPK" => AccountWrapper.Ppk,
            "IKZE" => AccountWrapper.Ikze,
            "IKE" => AccountWrapper.Ike,
            _ => AccountWrapper.Standard,
        };
    }

    private static string ClassOf(string attributes) => ClassRegex().Match(attributes) is { Success: true } m ? m.Groups["class"].Value : "";

    private static string Text(string fragment) =>
        SpaceRegex().Replace(WebUtility.HtmlDecode(TagRegex().Replace(fragment, " ")), " ").Replace("⋮", "", StringComparison.Ordinal).Trim();

    /// <summary>Kwota albo liczba jednostek w zapisie polskim („1 264,18 PLN”, „15,0959 j.u.”).</summary>
    private static decimal? Number(string fragment) =>
        NumberRegex().Match(Text(fragment)) is { Success: true } m
        && decimal.TryParse(m.Value.Replace('−', '-').Replace(" ", "", StringComparison.Ordinal), NumberStyles.Number, Pl, out var value)
            ? value
            : null;

    private static string CurrencyOf(string fragment) =>
        CurrencyRegex().Match(Text(fragment)) is { Success: true } m ? Currencies.Normalize(m.Value) : Currencies.Pln;

    private static string Money(decimal value) => value.ToString("#,0.00##", Pl);
}
