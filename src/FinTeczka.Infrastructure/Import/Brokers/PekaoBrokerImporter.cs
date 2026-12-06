using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Biuro Maklerskie Pekao - historia transakcji jako plik tekstowy z tabulatorami (UTF-8): numer zlecenia, data i czas („08-07-2021 09:37”),
/// nazwa waloru, K/S, rynek („GPW A”), liczba w zleceniu i zrealizowana, cena, prowizja, wartość (przy kupnie z prowizją, przy sprzedaży
/// pomniejszona o nią) i waluta. Układ z próbki z 2021 r. - nowszy serwis Pekao24 może eksportować inaczej. Bez ISIN i bez operacji finansowych.
/// </summary>
public sealed class PekaoBrokerImporter : ITransactionImporter
{
    private const string Format = "historia transakcji z BM Pekao";
    private static readonly string[] Required = ["Nr zlecenia", "Data i czas", "Nazwa", "K/S", "Cena", "Prowizja", "Wartość", "Waluta"];

    public string Key => "bm-pekao";
    public string DisplayName => "BM Pekao";
    public string Description =>
        "Historia transakcji z Biura Maklerskiego Pekao (plik tekstowy z kolumnami rozdzielonymi tabulatorem). Tylko kupna i sprzedaże: wpłaty i dywidendy dopisz ręcznie.";
    public BrokerKind Broker => BrokerKind.Pekao;
    public IReadOnlyList<string> FileExtensions => [".txt", ".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;
    public bool IsUnverified => true;

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public static ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        var trades = new List<TradeLine>();
        var warnings = new List<string>();
        var ids = new RowIds();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0], '\t') : [], Required, file.FileName, Format);
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line, '\t');
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                var name = Get("Nazwa");
                var side = Get("K/S").ToUpperInvariant();
                if (name.Length == 0)
                {
                    continue;
                }

                // Zlecenie zrealizowane w części - liczba z kolumny „Zrealizowano”.
                var quantity = CsvTools.Number(Get("Zrealizowano")) is > 0 and var filled ? filled : CsvTools.Number(Get("Liczba")) ?? 0m;
                var date = TradeListImport.Date(Get("Data i czas"));
                if (date is null || side is not ("K" or "S") || quantity <= 0)
                {
                    warnings.Add($"{file.FileName}: nie odczytano zlecenia {Get("Nr zlecenia")} ({name}) - pominięte.");
                    continue;
                }

                var price = CsvTools.Num(Get("Cena"));
                var fee = Math.Abs(CsvTools.Num(Get("Prowizja")));
                // Wartość: przy kupnie z prowizją, przy sprzedaży bez niej - wartość transakcji to zawsze cena × liczba.
                var value = Math.Abs(CsvTools.Num(Get("Wartość")));
                var gross = value > 0 ? (side == "K" ? value - fee : value + fee) : Math.Round(quantity * price, 2);
                var currency = Currencies.Normalize(Get("Waluta") is { Length: 3 } w ? w : Currencies.Pln);
                var id = ids.Next($"bm-pekao:{Get("Nr zlecenia")}:{date:yyyyMMddHHmm}:{side}:{quantity}:{price}");
                if (!seen.Add(id))
                {
                    continue;
                }

                trades.Add(new TradeLine(id, date.Value, name, Get("Rynek") is { Length: > 0 } market ? market : null, side == "K", quantity, price, currency, gross, fee,
                    currency));
            }

            ids = new RowIds(); // te same zlecenia w kolejnym pliku dostają te same identyfikatory
        }

        return TradeListImport.Build("BM Pekao", "bm-pekao", "BM Pekao - rachunek maklerski", BrokerKind.Pekao, trades, warnings);
    }
}
