using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// PKO supermakler (Biuro Maklerskie PKO BP) - „Historia transakcji” w CSV (średnik, UTF-8 z BOM, każdy wiersz zakończony średnikiem):
/// czas zawarcia, walor jako skrót GPW (NewConnect z „-NC”), oferta K/S, ilość, kurs, wartość i prowizja z walutami, numer transakcji, status.
/// Bez ISIN i bez operacji finansowych (osobny plik, którego układu jeszcze nie znamy). Plik obejmuje najwyżej ok. roku - kilka plików naraz.
/// Szczegóły jednego zlecenia („Id transakcji;Ilość;Limit ceny…”) nie mają nazwy waloru - nie nadają się do importu.
/// </summary>
public sealed class PkoSupermaklerImporter : ITransactionImporter
{
    private const string Format = "historia transakcji z PKO supermakler";
    private static readonly string[] Required = ["Czas zawarcia", "Walor(Portfel)", "Oferta", "Ilość", "Kurs", "Wartość", "Prowizja", "Nr.transakcji"];

    public string Key => "pko-supermakler";
    public string DisplayName => "PKO BP - supermakler";
    public string Description =>
        "Historia transakcji z PKO supermakler (Historia → Historia transakcji → Historyczne → eksport CSV, najwyżej rok w pliku - można wczytać kilka). "
        + "Tylko kupna i sprzedaże: wpłaty i dywidendy dopisz ręcznie.";
    public BrokerKind Broker => BrokerKind.PkoBp;
    public IReadOnlyList<string> FileExtensions => [".csv"];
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
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0], ';') : [], Required, file.FileName, Format);
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line, ';');
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                var id = Get("Nr.transakcji");
                var name = Get("Walor(Portfel)");
                var side = Get("Oferta").ToUpperInvariant();
                if (id.Length == 0 || name.Length == 0)
                {
                    continue; // podsumowanie albo pusty wiersz
                }

                if (Get("Status zlecenia") is { Length: > 0 } status && !status.StartsWith("Wykonan", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"{file.FileName}: transakcja {id} ({name}) ze statusem „{status}” - pominięta.");
                    continue;
                }

                if (!seen.Add(id))
                {
                    continue; // ta sama transakcja w dwóch plikach - raz
                }

                var date = TradeListImport.Date(Get("Czas zawarcia"));
                var quantity = CsvTools.Number(Get("Ilość")) ?? 0m;
                if (date is null || side is not ("K" or "S") || quantity <= 0)
                {
                    warnings.Add($"{file.FileName}: nie odczytano transakcji {id} ({name}) - pominięta.");
                    continue;
                }

                var priceCurrency = Currencies.Normalize(Get("Kurs - waluta") is { Length: 3 } pc ? pc : Currencies.Pln);
                var currency = Currencies.Normalize(Get("Wartość - waluta") is { Length: 3 } vc ? vc : priceCurrency);
                var fx = CsvTools.Number(Get("Kurs przewalutowania"));
                trades.Add(new TradeLine($"pko-sm:{id}", date.Value, name, Get("Giełda"), side == "K", quantity, CsvTools.Num(Get("Kurs")), priceCurrency,
                    Math.Abs(CsvTools.Num(Get("Wartość"))), CsvTools.Num(Get("Prowizja")), currency, fx is > 0 && currency != priceCurrency ? fx.Value : 1m,
                    fx is > 0 ? $"kurs przewalutowania {Get("Kurs przewalutowania")}" : null));
            }
        }

        return TradeListImport.Build("PKO supermakler", "pko-sm", "PKO BP - rachunek maklerski", BrokerKind.PkoBp, trades, warnings);
    }
}
