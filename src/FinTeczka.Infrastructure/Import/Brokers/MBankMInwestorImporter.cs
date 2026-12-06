using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// mBank mInwestor (Biuro Maklerskie mBanku, serwis inny niż eMakler) - historia transakcji w CSV (średnik, UTF-8 z BOM): walor jako nazwa
/// (np. pełna nazwa spółki z USA), giełda, K/S („Kupno”/„Sprzedaż”, dawniej wielkimi literami), liczba, kurs i jego waluta, wartość przed
/// prowizją, prowizja, czas transakcji („28.05.2026 21:43:15”), waluta rozliczenia i kurs przewalutowania. Bez numerów transakcji, ISIN
/// i operacji finansowych; plik obejmuje najwyżej 365 dni.
/// </summary>
public sealed class MBankMInwestorImporter : ITransactionImporter
{
    private const string Format = "historia transakcji z mBank mInwestor";
    private static readonly string[] Required = ["Walor", "Giełda", "K/S", "Liczba", "Kurs", "Waluta", "Wartość", "Prowizja", "Czas transakcji"];

    public string Key => "mbank-minwestor";
    public string DisplayName => "mBank mInwestor";
    public string Description =>
        "Historia transakcji z mInwestora (Historia → Transakcje → pobierz CSV, najwyżej 365 dni w pliku - można wczytać kilka). "
        + "Tylko kupna i sprzedaże: wpłaty i dywidendy dopisz ręcznie. Rachunek eMakler - osobny format „mBank eMakler”.";
    public BrokerKind Broker => BrokerKind.MBank;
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
        var seenInFiles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var c = TradeListImport.Columns(lines.Count > 0 ? CsvTools.Split(lines[0], ';') : [], Required, file.FileName, Format);
            // Bez numerów transakcji: identyfikator z treści wiersza, kolejne takie same wiersze w pliku (np. kilka realizacji po tej samej cenie) - z numerem.
            var ids = new RowIds();
            var fileIds = new List<string>();
            foreach (var line in lines.Skip(1))
            {
                var f = CsvTools.Split(line, ';');
                string Get(string name) => c.TryGetValue(name, out var i) && i < f.Length ? f[i].Trim() : string.Empty;
                var name = Get("Walor");
                if (name.Length == 0)
                {
                    continue;
                }

                var side = Get("K/S").ToUpperInvariant();
                var buy = side.StartsWith('K');
                var quantity = CsvTools.Number(Get("Liczba")) ?? 0m;
                var date = TradeListImport.Date(Get("Czas transakcji"));
                if (date is null || !(buy || side.StartsWith('S')) || quantity <= 0)
                {
                    warnings.Add($"{file.FileName}: nie odczytano transakcji {Get("Czas transakcji")} {name} - pominięta.");
                    continue;
                }

                var price = CsvTools.Num(Get("Kurs"));
                var priceCurrency = Currencies.Normalize(Get("Waluta") is { Length: 3 } pc ? pc : Currencies.Pln);
                var currency = Currencies.Normalize(Get("Waluta rozliczenia") is { Length: 3 } sc ? sc : priceCurrency);
                var value = Math.Abs(CsvTools.Number(Get("Wartość")) ?? quantity * price);
                // Rozliczenie w innej walucie niż kurs (np. akcje z USA na rachunku w złotych) - wartość przeliczona kursem z pliku.
                var fx = currency != priceCurrency && CsvTools.Number(Get("Kurs Przewalutowania")) is > 0 and var rate ? rate : 1m;
                var id = ids.Next($"mbank-mi:{CsvTools.Hash(date, name, Get("Giełda"), side, quantity, price, value)}");
                fileIds.Add(id);
                if (seenInFiles.Contains(id))
                {
                    continue; // ten sam okres w dwóch plikach
                }

                trades.Add(new TradeLine(id, date.Value, name, Get("Giełda") is { Length: > 0 } exchange ? exchange : null, buy, quantity, price, priceCurrency,
                    value * fx, CsvTools.Num(Get("Prowizja")), currency, fx));
            }

            seenInFiles.UnionWith(fileIds);
        }

        return TradeListImport.Build("mBank mInwestor", "mbank-mi", "mBank mInwestor", BrokerKind.MBank, trades, warnings);
    }
}
