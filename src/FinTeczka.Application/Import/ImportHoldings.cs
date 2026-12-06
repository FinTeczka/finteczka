using System.Globalization;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Import;

/// <summary>
/// Stan rejestrów z pliku bez historii operacji (PPE: jednostki, cena i zysk na dzień wyceny) zamieniony na operacje względem stanu konta
/// w aplikacji na ten dzień:
/// <list type="bullet">
/// <item>rachunek bez operacji na tych funduszach (pierwszy import) - przyjęcie jednostek z kosztem z pliku (wartość - zysk): wyniki liczą je
/// jak wniesienie po wartości z dnia, a zysk sprzed importu zostaje w koszcie pozycji;</item>
/// <item>kolejne wyceny - przyrost jednostek to nabycie za przyrost wpłat w pliku (średnia cena składek z okresu), ubytek - umorzenie po cenie
/// z dnia wyceny (zamiana na inny fundusz albo wypłata); różnica to składki (wpłata) albo wypłata środków.</item>
/// </list>
/// Operacje mają datę wyceny, a między importami fundusz ma cenę z ostatniej wyceny - zmiana wartości z całego okresu przypada na dzień wyceny.
/// </summary>
public static class ImportHoldings
{
    /// <summary>Początek identyfikatorów operacji z wyceny rejestrów.</summary>
    public const string IdPrefix = "ppe:";
    private const decimal QuantityTolerance = 0.00005m;
    /// <summary>Największa różnica między umorzeniem a nabyciem (udział w umorzeniu) traktowana jako zmiana kursu przy zamianie funduszy.</summary>
    private const decimal SwitchDrift = 0.1m;
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    public static bool IsValuation(string? externalId) => externalId?.StartsWith(IdPrefix, StringComparison.Ordinal) == true;

    /// <summary>Pozycja w aplikacji na dzień wyceny: jednostki, koszt pozostały (PLN) i ostatnia znana cena (do umorzenia funduszu, którego nie ma w pliku).</summary>
    public sealed record Position(decimal Quantity, decimal Cost, decimal? LastPrice);

    /// <param name="SecuritiesKey">Rachunek papierów z pliku (np. „Składka podstawowa”).</param>
    /// <param name="CashKey">Rachunek pieniężny konta - składki i wypłaty.</param>
    /// <param name="HasHistory">Rachunek ma już operacje na funduszach z tego pliku - przy pierwszym imporcie stan wchodzi jako przyjęcie jednostek.</param>
    /// <param name="PreviousValuation">Dzień poprzedniej wyceny (ostatnia operacja na funduszach) - do opisów.</param>
    public sealed record Group(string SecuritiesKey, string CashKey, string Label, bool HasHistory, DateOnly? PreviousValuation);

    /// <param name="current">Pozycje w aplikacji na dzień wyceny według rachunku z pliku i klucza instrumentu - fundusze spoza pliku pod kluczami
    /// nadanymi przez wywołującego (umorzenie całości).</param>
    /// <param name="summary">Podsumowanie importu do pokazania po zapisie.</param>
    public static List<ImportedTransaction> ToTransactions(ImportParseResult parsed, IReadOnlyList<Group> groups,
        IReadOnlyDictionary<(string SecuritiesKey, string InstrumentKey), Position> current, List<string> summary)
    {
        var date = parsed.HoldingsDate ?? throw new DomainException("Plik nie podaje dnia wyceny rejestrów.");
        var contract = parsed.HoldingsContract ?? "rejestry";
        var result = new List<ImportedTransaction>();
        string Name(string instrumentKey) => parsed.Instruments.FirstOrDefault(i => i.Key == instrumentKey)?.Name ?? instrumentKey;
        string Id(string securitiesKey, string instrumentKey, string kind) => $"{IdPrefix}{contract}:{date:yyyyMMdd}:{securitiesKey}:{instrumentKey}:{kind}";
        var outflowAt = date.ToDateTime(TimeOnly.MinValue);
        // Nabycia minutę później - umorzenia (zamiana) najpierw zdejmują dawne jednostki, a składka zasila rachunek przed nabyciem.
        var inflowAt = outflowAt.AddMinutes(1);

        foreach (var group in groups)
        {
            var holdings = parsed.Holdings.Where(h => h.SecuritiesKey == group.SecuritiesKey).ToList();
            if (!group.HasHistory)
            {
                foreach (var h in holdings.Where(h => h.Quantity > QuantityTolerance))
                {
                    var paid = Math.Max(0, h.Cost);
                    result.Add(new ImportedTransaction
                    {
                        ExternalId = Id(group.SecuritiesKey, h.InstrumentKey, "stan"),
                        Type = TransactionType.DeliveryIn,
                        Date = inflowAt,
                        SettlementDate = date,
                        CashKey = group.CashKey,
                        SecuritiesKey = group.SecuritiesKey,
                        InstrumentKey = h.InstrumentKey,
                        Quantity = h.Quantity,
                        Price = paid / h.Quantity,
                        PriceCurrency = "PLN",
                        GrossAmount = paid,
                        Note = $"Stan rejestru {h.Register ?? Name(h.InstrumentKey)} na {date:dd.MM.yyyy} (pierwszy import): wpłaty netto = wartość - zysk z pliku, " +
                               "bez dat wcześniejszych składek.",
                    });
                }

                // Wartość jak w portfelu - jednostki × cena (wartość z pliku bywa niespójna, ostrzega o tym parser).
                var value = holdings.Sum(h => MoneyMath.Round2(h.Quantity * h.Price));
                var cost = holdings.Sum(h => Math.Max(0, h.Cost));
                summary.Add($"{group.Label}: stan na {date:dd.MM.yyyy} - {Count(holdings.Count, "fundusz", "fundusze", "funduszy")}, wartość {Money(value)}, " +
                            $"wpłaty netto {Money(cost)}, zysk {Money(value - cost)}.");
                continue;
            }

            var since = group.PreviousValuation is { } previous ? $"od wyceny z {previous:dd.MM.yyyy}" : "od poprzedniej wyceny";
            var buys = new List<(ImportedTransaction Tx, decimal Amount)>();
            var sells = new List<ImportedTransaction>();
            var keys = holdings.Select(h => h.InstrumentKey)
                .Concat(current.Keys.Where(k => k.SecuritiesKey == group.SecuritiesKey).Select(k => k.InstrumentKey))
                .Distinct(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                var held = current.GetValueOrDefault((group.SecuritiesKey, key)) ?? new Position(0, 0, null);
                var file = holdings.FirstOrDefault(h => h.InstrumentKey == key);
                var change = (file?.Quantity ?? 0) - held.Quantity;
                if (change > QuantityTolerance)
                {
                    // Przyrost wpłat do rejestru (wartość - zysk) to koszt nowych jednostek - średnia cena składek z okresu; bez przyrostu - cena z wyceny.
                    var paid = MoneyMath.Round2(file!.Cost - held.Cost);
                    var fromPayments = paid > 0;
                    var amount = fromPayments ? paid : MoneyMath.Round2(change * file.Price);
                    buys.Add((new ImportedTransaction
                    {
                        ExternalId = Id(group.SecuritiesKey, key, "nabycie"),
                        Type = TransactionType.Buy,
                        Date = inflowAt,
                        SettlementDate = date,
                        CashKey = group.CashKey,
                        SecuritiesKey = group.SecuritiesKey,
                        InstrumentKey = key,
                        Quantity = change,
                        Price = amount / change,
                        PriceCurrency = "PLN",
                        GrossAmount = amount,
                        Note = fromPayments
                            ? $"Nabycie jednostek {since} (rejestr {file.Register ?? Name(key)}): przyrost wpłat w pliku - średnia cena składek z okresu."
                            : $"Nabycie jednostek {since} (rejestr {file.Register ?? Name(key)}) po cenie z wyceny - wpłaty w pliku nie wzrosły.",
                    }, amount));
                }
                else if (change < -QuantityTolerance)
                {
                    var price = file?.Price ?? held.LastPrice ?? (held.Quantity > 0 ? held.Cost / held.Quantity : 0);
                    sells.Add(new ImportedTransaction
                    {
                        ExternalId = Id(group.SecuritiesKey, key, "umorzenie"),
                        Type = TransactionType.Sell,
                        Date = outflowAt,
                        SettlementDate = date,
                        CashKey = group.CashKey,
                        SecuritiesKey = group.SecuritiesKey,
                        InstrumentKey = key,
                        Quantity = -change,
                        Price = price,
                        PriceCurrency = "PLN",
                        GrossAmount = MoneyMath.Round2(-change * price),
                        Note = file is null
                            ? $"Funduszu {Name(key)} nie ma w wycenie z {date:dd.MM.yyyy} - umorzenie wszystkich jednostek po cenie z poprzedniej wyceny."
                            : $"Umorzenie jednostek {since} (rejestr {file.Register ?? Name(key)}) - zamiana na inny fundusz albo wypłata, po cenie z wyceny.",
                    });
                }
            }

            var bought = buys.Sum(b => b.Amount);
            var sold = sells.Sum(s => s.GrossAmount);
            if (sold > bought && buys.Count > 0 && sold - bought <= sold * SwitchDrift)
            {
                // Zamiana funduszy: wpłaty nowego rejestru to wartość z dnia zamiany, umorzenie liczymy po cenie z wyceny - różnica kursu z okresu
                // przechodzi w koszt nabycia zamiast fikcyjnej wypłaty. Większa różnica to wypłata (np. przeniesienie części środków).
                var scaled = new List<(ImportedTransaction Tx, decimal Amount)>();
                decimal assigned = 0;
                for (var i = 0; i < buys.Count; i++)
                {
                    var amount = i == buys.Count - 1 ? sold - assigned : MoneyMath.Round2(buys[i].Amount * sold / bought);
                    assigned += amount;
                    scaled.Add((buys[i].Tx with { GrossAmount = amount, Price = amount / buys[i].Tx.Quantity }, amount));
                }

                buys = scaled;
                bought = sold;
            }

            result.AddRange(sells);
            var net = bought - sold;
            if (net != 0)
            {
                result.Add(new ImportedTransaction
                {
                    ExternalId = Id(group.SecuritiesKey, "", net > 0 ? "skladki" : "wyplata"),
                    Type = net > 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
                    Date = outflowAt,
                    SettlementDate = date,
                    CashKey = group.CashKey,
                    GrossAmount = Math.Abs(net),
                    Note = net > 0
                        ? $"Składki ({group.Label}) {since} do {date:dd.MM.yyyy} - przyrost wpłat w pliku."
                        : $"Wypłata lub przeniesienie środków ({group.Label}) {since} do {date:dd.MM.yyyy}.",
                });
            }

            result.AddRange(buys.Select(b => b.Tx));
            summary.Add(buys.Count + sells.Count == 0
                ? $"{group.Label}: bez zmian {since} - liczba jednostek się nie zmieniła."
                : $"{group.Label} {since} do {date:dd.MM.yyyy}: {(net >= 0 ? $"składki {Money(net)}" : $"wypłata {Money(-net)}")}" +
                  (buys.Count > 0 ? $", nabycie jednostek: {Count(buys.Count, "fundusz", "fundusze", "funduszy")}" : "") +
                  (sells.Count > 0 ? $", umorzenie jednostek: {Count(sells.Count, "fundusz", "fundusze", "funduszy")}" : "") + ".");
        }

        return result;
    }

    private static string Money(decimal value) => value.ToString("N2", Pl) + " zł";

    private static string Count(int n, string one, string few, string many) =>
        $"{n} {(n == 1 ? one : n % 10 is >= 2 and <= 4 && n % 100 is < 12 or > 14 ? few : many)}";
}
