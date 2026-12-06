using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>Wspólny odczyt arkuszy ze składem funduszu: wiersz nagłówków, kolumny po nazwach, pozycje z udziałem liczbowym.</summary>
internal static class HoldingsSheet
{
    public static bool IsXlsx(byte[] content) => content.Length > 4 && content[0] == (byte)'P' && content[1] == (byte)'K';

    public static string? Cell(string[] row, int column) => column >= 0 && column < row.Length && WebUtility.HtmlDecode(row[column]).Trim() is { Length: > 0 } text ? text : null;

    public static int Column(string[] header, string name) => Array.FindIndex(header, c => string.Equals(WebUtility.HtmlDecode(c).Trim(), name, StringComparison.OrdinalIgnoreCase));

    public static decimal? Number(string? text) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// <summary>
/// Xtrackers (DWS): arkusz ze składem funduszu pobierany wprost po ISIN. Pozycja ma ISIN, kraj, sektor i rodzaj papieru; nazwa arkusza
/// to dzień składu.
/// </summary>
public sealed class XtrackersFundSource(HttpClient http) : IFundIssuerSource
{
    public const string HttpClientName = "fund-xtrackers";

    public string Name => "Xtrackers";

    public bool Matches(string fundName) =>
        fundName.Contains("Xtrackers", StringComparison.OrdinalIgnoreCase) || fundName.Contains("db x-trackers", StringComparison.OrdinalIgnoreCase);

    public async Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default)
    {
        var content = await http.GetBytesAsync($"https://etf.dws.com/etfdata/export/GBR/ENG/excel/product/constituent/{Uri.EscapeDataString(isin)}/", ct);
        // Nieznany ISIN: zamiast arkusza przychodzi strona z komunikatem.
        return content is null || !HoldingsSheet.IsXlsx(content) ? null : ParseHoldings(content);
    }

    public static IssuerHoldings ParseHoldings(byte[] xlsx)
    {
        var workbook = new XlsxReader(xlsx);
        foreach (var sheet in workbook.SheetNames)
        {
            var rows = workbook.Sheet(sheet);
            var headerIndex = Enumerable.Range(0, rows.Count).FirstOrDefault(i => HoldingsSheet.Column(rows[i], "Name") >= 0 && HoldingsSheet.Column(rows[i], "Weighting") >= 0, -1);
            if (headerIndex < 0)
            {
                continue;
            }

            var header = rows[headerIndex];
            var (name, weight, isin, country, sector, type) = (HoldingsSheet.Column(header, "Name"), HoldingsSheet.Column(header, "Weighting"),
                HoldingsSheet.Column(header, "ISIN"), HoldingsSheet.Column(header, "Country"), HoldingsSheet.Column(header, "Industry Classification"),
                HoldingsSheet.Column(header, "Type of Security"));
            var items = new List<FundPosition>();
            foreach (var row in rows.Skip(headerIndex + 1))
            {
                var kindText = HoldingsSheet.Cell(row, type);
                if (HoldingsSheet.Cell(row, name) is not { } holdingName || HoldingsSheet.Number(HoldingsSheet.Cell(row, weight)) is not { } share
                    || FundProfile.IsDerivative(kindText))
                {
                    continue; // „N/A” w udziale: pozycja bez wartości
                }

                var kind = FundProfile.ParseClass(kindText, FundAssetClass.Stock);
                items.Add(new FundPosition(holdingName, share) // udział podany jako ułamek
                {
                    Isin = HoldingsSheet.Cell(row, isin) is { Length: 12 } code && !code.StartsWith('_') ? code : null,
                    Country = Countries.ToIso(HoldingsSheet.Cell(row, country)),
                    Sector = kind == FundAssetClass.Stock && HoldingsSheet.Cell(row, sector) is { } s && !s.Equals("unknown", StringComparison.OrdinalIgnoreCase)
                        ? InstrumentSectors.ToPolish(s) : null,
                    Class = kind,
                });
            }

            DateOnly? asOf = DateOnly.TryParse(sheet, CultureInfo.InvariantCulture, out var day) ? day : null;
            return new IssuerHoldings("Xtrackers", asOf, items);
        }

        throw new InvalidDataException("Xtrackers: arkusz bez kolumn „Name” i „Weighting”.");
    }
}

/// <summary>
/// SPDR (State Street): spis funduszy z wyszukiwarki (ISIN jest w adresach dokumentów funduszu) i dzienny arkusz ze składem.
/// Pozycja ma ISIN, kraj i sektor; dzień składu jest w nagłówku arkusza.
/// </summary>
public sealed partial class SpdrFundSource(HttpClient http, FundSourceCache cache) : IFundIssuerSource
{
    public const string HttpClientName = "fund-spdr";
    private const string FinderUrl = "https://www.ssga.com/bin/v1/ssmp/fund/fundfinder?country=de&language=de&role=individual&product=etfs&ui=fund-finder";
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromHours(24);

    public string Name => "SPDR";

    public bool Matches(string fundName) =>
        fundName.Contains("SPDR", StringComparison.OrdinalIgnoreCase) || fundName.Contains("State Street", StringComparison.OrdinalIgnoreCase);

    /// <summary>Spis funduszy: symbol funduszu po ISIN i po nazwie funduszu bez klasy udziałów.</summary>
    public sealed record FundIndex(IReadOnlyDictionary<string, string> ByIsin, IReadOnlyDictionary<string, string> ByName);

    public async Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default) =>
        (await IndexAsync(ct)).ByIsin.TryGetValue(isin, out var ticker) ? await HoldingsAsync(ticker, ct) : null;

    public async Task<IssuerHoldings?> GetByNameAsync(string fundName, CancellationToken ct = default) =>
        (await IndexAsync(ct)).ByName.TryGetValue(FundNames.Base(fundName), out var ticker) ? await HoldingsAsync(ticker, ct) : null;

    private async Task<IssuerHoldings?> HoldingsAsync(string ticker, CancellationToken ct)
    {
        var content = await http.GetBytesAsync($"https://www.ssga.com/library-content/products/fund-data/etfs/emea/holdings-daily-emea-en-{Slug(ticker)}.xlsx", ct);
        return content is null || !HoldingsSheet.IsXlsx(content) ? null : ParseHoldings(content);
    }

    /// <summary>Symbol funduszu w adresie arkusza: „SPY5 GY” → „spy5-gy”.</summary>
    public static string Slug(string ticker) => WhitespaceRegex().Replace(ticker.Replace("^", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant(), "-");

    private Task<FundIndex> IndexAsync(CancellationToken ct) => cache.GetAsync("spdr:index", IndexLifetime, async () =>
    {
        var response = await http.GetBytesAsync(FinderUrl, ct) ?? throw new HttpRequestException("SPDR: brak spisu funduszy.");
        using var document = JsonDocument.Parse(response);
        return ParseIndex(document.RootElement);
    });

    /// <summary>Spis funduszy: ISIN z parametru „isin=” w adresach dokumentów i nazwa funduszu → symbol funduszu.</summary>
    public static FundIndex ParseIndex(JsonElement root)
    {
        var node = root;
        foreach (var key in new[] { "data", "funds", "etfs", "datas" })
        {
            if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(key, out node))
            {
                throw new InvalidDataException("SPDR: spis funduszy w nieznanym układzie.");
            }
        }

        var byIsin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var fund in node.EnumerateArray())
            {
                if (fund.ValueKind != JsonValueKind.Object || !fund.TryGetProperty("fundTicker", out var ticker) || ticker.ValueKind != JsonValueKind.String
                    || ticker.GetString() is not { Length: > 0 } symbol)
                {
                    continue;
                }

                foreach (Match match in IsinRegex().Matches(fund.TryGetProperty("documentPdf", out var documents) ? documents.GetRawText() : string.Empty))
                {
                    byIsin.TryAdd(match.Groups["isin"].Value, symbol);
                }

                if (fund.TryGetProperty("fundName", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } fundName)
                {
                    byName.TryAdd(FundNames.Base(WebUtility.HtmlDecode(fundName)), symbol);
                }
            }
        }

        return byIsin.Count > 0 || byName.Count > 0 ? new FundIndex(byIsin, byName) : throw new InvalidDataException("SPDR: pusty spis funduszy.");
    }

    public static IssuerHoldings ParseHoldings(byte[] xlsx)
    {
        var workbook = new XlsxReader(xlsx);
        foreach (var sheet in workbook.SheetNames)
        {
            var rows = workbook.Sheet(sheet);
            var headerIndex = Enumerable.Range(0, rows.Count).FirstOrDefault(i => HoldingsSheet.Column(rows[i], "Percent of Fund") >= 0, -1);
            if (headerIndex < 0)
            {
                continue;
            }

            var header = rows[headerIndex];
            var (name, weight, isin, country, sector) = (HoldingsSheet.Column(header, "Security Name"), HoldingsSheet.Column(header, "Percent of Fund"),
                HoldingsSheet.Column(header, "ISIN"), HoldingsSheet.Column(header, "Trade Country Name"), HoldingsSheet.Column(header, "Sector Classification"));
            if (name < 0)
            {
                continue;
            }

            // Nad tabelą: wiersze „etykieta: wartość”, m.in. dzień składu („Holdings As Of:” → „11-Nov-2026”).
            DateOnly? asOf = rows.Take(headerIndex).FirstOrDefault(r => HoldingsSheet.Cell(r, 0)?.StartsWith("Holdings As Of", StringComparison.OrdinalIgnoreCase) == true) is { } dateRow
                && DateOnly.TryParseExact(HoldingsSheet.Cell(dateRow, 1), "d-MMM-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
            var items = new List<FundPosition>();
            foreach (var row in rows.Skip(headerIndex + 1))
            {
                if (HoldingsSheet.Number(HoldingsSheet.Cell(row, weight)) is not { } percent)
                {
                    break; // pod tabelą są objaśnienia
                }

                if (HoldingsSheet.Cell(row, name) is not { } holdingName)
                {
                    continue;
                }

                // Arkusz nie ma kolumny z rodzajem papieru: pozycja z sektorem albo krajem to papier funduszu, bez nich - gotówka.
                var holdingSector = HoldingsSheet.Cell(row, sector) is { } s && s != "-" && !s.Equals("Unassigned", StringComparison.OrdinalIgnoreCase) ? s : null;
                var holdingCountry = Countries.ToIso(HoldingsSheet.Cell(row, country));
                items.Add(new FundPosition(holdingName, FundHttp.FromPercent(percent))
                {
                    Isin = HoldingsSheet.Cell(row, isin) is { Length: 12 } code ? code : null,
                    Country = holdingCountry,
                    Sector = holdingSector is null ? null : InstrumentSectors.ToPolish(holdingSector),
                    Class = holdingSector is null && holdingCountry is null ? FundAssetClass.Cash : FundAssetClass.Stock,
                });
            }

            return new IssuerHoldings("SPDR", asOf, items);
        }

        throw new InvalidDataException("SPDR: arkusz bez kolumn „Security Name” i „Percent of Fund”.");
    }

    [GeneratedRegex(@"isin=(?<isin>[A-Z]{2}[A-Z0-9]{9}[0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex IsinRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
