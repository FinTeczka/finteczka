using System.Globalization;
using System.Text.RegularExpressions;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Brokers;

/// <summary>
/// Obligacje skarbowe (PKO BP, obligacjeskarbowe.pl) - „Historia dyspozycji” (XLS/XLSX lub CSV).
/// Zakup → wpłata z konta bankowego + kupno po cenie z kwoty (100 zł albo 99,90 zł przy zamianie);
/// wykup w terminie i przedterminowy → wartość nominalna + odsetki z podatkiem Belki i opłatą; reszta po zamianie → wypłata przelewem;
/// kupon (COI, ROR, DOR) → odsetki z dnia wypłaty z podatkiem.
/// Partie kupione przed okresem historii są odtwarzane z kodu serii i numeru serii dziennej (kolumna SERIA = dzień zakupu).
/// Wiersz bez daty to dalsza część operacji z wiersza nad nim (przedterminowy wykup: odsetki i opłata pod kwotą nominalną).
/// </summary>
public sealed partial class ObligacjeSkarboweImporter : ITransactionImporter
{
    private const string AccountKey = "osp";
    private const string CashKey = "osp-cash";
    private const string SecuritiesKey = "osp-sec";

    public string Key => "obligacje-skarbowe";
    public string DisplayName => "Obligacje skarbowe (PKO BP)";
    public string Description => "obligacjeskarbowe.pl → Historia dyspozycji → eksport do pliku (XLS). Wykupy (także przedterminowe), zamiany i kupony są księgowane razem z podatkiem i opłatą; serie spoza katalogu pobierane są z obligacjeskarbowe.pl.";
    public BrokerKind Broker => BrokerKind.TreasuryBonds;
    public IReadOnlyList<string> FileExtensions => [".xls", ".xlsx", ".csv"];
    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    [GeneratedRegex(@"(\d{4}-\d{2}-\d{2}|\d{2}\.\d{2}\.\d{4})")]
    private static partial Regex DateInTextRegex();

    private static bool IsRedemptionInterest(Row r) => r.T.Contains("wykup", StringComparison.Ordinal) && r.T.Contains("odset", StringComparison.Ordinal);
    private static bool IsInterest(Row r) => r.T.Contains("odset", StringComparison.Ordinal);
    private static bool IsTax(Row r) => r.T.Contains("podatek", StringComparison.Ordinal);
    private static bool IsFee(Row r) => r.T.Contains("opłat", StringComparison.Ordinal);

    /// <summary>Wykup w terminie: „naliczenie wykupu na {dzień wykupu}” kilka dni wcześniej, odsetki w wierszu „wykup - odsetki”.</summary>
    private static bool IsRedemptionAccrual(Row r) => r.T.StartsWith("naliczenie wykupu", StringComparison.Ordinal);

    /// <summary>
    /// Przedterminowy wykup: kwota nominalna z dnia wykupu, a pod nią wiersze bez daty - odsetki i opłata (podatek, gdy odsetki są wyższe od opłaty).
    /// Zlecenie („dyspozycja przedterminowego wykupu”, bez kwoty) jest pomijane.
    /// </summary>
    private static bool IsEarlyRedemption(Row r) => r.T.StartsWith("przedterminowy wykup", StringComparison.Ordinal);

    /// <summary>Dzień wypłaty z opisu wiersza z datą naliczenia („naliczenie wykupu na 2025-06-20”, „naliczenie odsetek na 2024-05-04”).</summary>
    private static DateTime? DateInText(Row r) => DateInTextRegex().Match(r.Type) is { Success: true } m && CsvTools.TryDate(m.Value, out var d) ? d : null;

    /// <summary>Wykup partii (w terminie - „naliczenie wykupu”, albo przedterminowy) z przypisanymi wierszami odsetek, podatku i opłaty.</summary>
    private sealed record Redemption(Row Row, DateTime Date, decimal Quantity, bool Early)
    {
        public List<Row> Interest { get; } = [];
        public List<Row> Tax { get; } = [];
        public List<Row> Fee { get; } = [];

        /// <summary>
        /// Wiersz tej samej serii z okna od 3 dni przed naliczeniem do 3 dni po dniu wykupu; przy przedterminowym tylko z dnia wykupu -
        /// szersze okno wzięłoby podatek od kuponu wypłaconego kilka dni wcześniej.
        /// </summary>
        public bool Covers(Row r) => r.Code.Equals(Row.Code, StringComparison.OrdinalIgnoreCase)
            && (Early ? r.Date.Date == Date.Date : r.Date >= Row.Date.AddDays(-3) && r.Date <= Date.AddDays(3));

        public decimal ExpectedFee => TreasuryBondSeries.TryParse(Row.Code, out var type, out var maturityMonth) && Date < maturityMonth.ToDateTime(TimeOnly.MinValue)
            ? Math.Min(Quantity * new TreasuryBondSeries { Series = Row.Code, BondType = type }.StandardEarlyRedemptionFee, Interest.Sum(r => r.Amount))
            : 0;

        public decimal ExpectedTax => Math.Max(0, Interest.Sum(r => r.Amount) - ExpectedFee) * 0.19m;
    }

    /// <summary>Ile dni mogą się różnić daty zakupu w drodze zamiany i rozliczenia środków z wykupu (wykup w dzień wolny, długi weekend).</summary>
    private const int RolloverDays = 7;

    /// <summary>Kupon (COI, ROR, DOR) z dniem wypłaty i przypisanym podatkiem.</summary>
    private sealed record Coupon(Row Row, DateTime PaidOn)
    {
        public List<Row> Tax { get; } = [];

        /// <summary>Wiersz tej samej serii z dnia wypłaty albo do 4 dni później - wypłata przypadająca w dzień wolny jest w najbliższy dzień roboczy.</summary>
        public bool Covers(Row r) => r.Code.Equals(Row.Code, StringComparison.OrdinalIgnoreCase) && r.Date.Date >= PaidOn.Date && r.Date.Date <= PaidOn.Date.AddDays(4);

        public decimal ExpectedTax => Math.Abs(Row.Amount) * 0.19m;
    }

    /// <param name="Record">Operacja, do której należy wiersz - (plik, wiersz z datą): wiersze bez daty pod wierszem z datą są jej dalszą częścią.</param>
    private sealed record Row(int Index, (int File, int Line) Record, DateTime Date, string Type, string Code, string Number, int? Day, decimal Quantity, decimal Amount)
    {
        public string T { get; } = Type.Trim().ToLowerInvariant();

        public RowContent Content => new(Date, T, Code, Number, Day, Quantity, Amount);
    }

    /// <summary>Treść wiersza - ta sama dyspozycja w eksportach z nakładających się okresów.</summary>
    private readonly record struct RowContent(DateTime Date, string Type, string Code, string Number, int? Day, decimal Quantity, decimal Amount);

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        return Parse([new ImportFile(fileName, ms.ToArray())]);
    }

    public Task<ImportParseResult> ParseFilesAsync(IReadOnlyList<ImportFile> files, CancellationToken ct = default) => Task.FromResult(Parse(files));

    public ImportParseResult Parse(IReadOnlyList<ImportFile> files)
    {
        // Identyfikatory z serii i dnia nie wskazują rejestru - zwykły i IKE mogą mieć takie same operacje.
        var result = new ImportParseResult { Source = "Obligacje skarbowe", ExternalIdsScopedToAccount = true };
        var rows = new List<Row>();
        var skippedStatus = 0;
        // Te same wiersze z kilku eksportów (nakładające się okresy) - tyle razy, ile jest ich w pliku, który ma ich najwięcej: jednakowe wiersze
        // jednego pliku to osobne operacje (np. opłaty za przedterminowy wykup dwóch równych partii tego samego dnia).
        var kept = new Dictionary<RowContent, int>();
        foreach (var (file, fileIndex) in files.Select((f, i) => (f, i)))
        {
            var inFile = new Dictionary<RowContent, int>();
            foreach (var row in ReadRows(file, fileIndex, ref skippedStatus))
            {
                var count = inFile[row.Content] = inFile.GetValueOrDefault(row.Content) + 1;
                if (count > kept.GetValueOrDefault(row.Content))
                {
                    kept[row.Content] = count;
                    rows.Add(row);
                }
            }
        }

        rows = rows.OrderBy(r => r.Date).ThenBy(r => r.Index).ToList();
        if (skippedStatus > 0)
        {
            result.Warnings.Add($"Pominięto {skippedStatus} dyspozycji o statusie innym niż „zrealizowana”.");
        }

        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var consumed = new HashSet<Row>();
        var ids = new RowIds();
        var orders = rows.Where(r => r.T == "dyspozycja zakupu").GroupBy(r => (r.Code, r.Number)).ToDictionary(g => g.Key, g => g.First());
        var rolloverFunding = rows.Where(r => r.T.StartsWith("zakup papierów", StringComparison.Ordinal) && r.T.Contains("zamian", StringComparison.Ordinal)).ToList();
        var purchaseRows = rows.Where(r => r.T.StartsWith("zakup papierów", StringComparison.Ordinal) && !r.T.Contains("zamian", StringComparison.Ordinal)).ToList();
        var purchased = purchaseRows.Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var purchasedLots = purchaseRows.Select(r => LotKeyFor(r.Code, r.Day)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var purchasedWithoutDay = purchaseRows.Where(r => r.Day is null).Select(r => r.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Zakup wykupywanej partii jest w historii: zakup z tym samym dniem (SERIA), a gdy wykup albo zakup go nie podaje - jakikolwiek zakup serii.
        bool Purchased(Row w) => purchasedWithoutDay.Contains(w.Code) || (LotKeyFor(w.Code, w.Day) is { } lot ? purchasedLots.Contains(lot) : purchased.Contains(w.Code));

        // --- Wykupy (w terminie lub przedterminowe): nominał + odsetki, podatek i opłata z wierszy tej samej serii.
        //     Przed zakupami - środki z wykupu finansują zakup w drodze zamiany. ---
        var redemptions = rows.Where(r => IsRedemptionAccrual(r) || IsEarlyRedemption(r))
            .Select(w => new Redemption(w, IsEarlyRedemption(w) ? w.Date : DateInText(w) ?? w.Date,
                w.Quantity > 0 ? w.Quantity : Math.Round(w.Amount / 100m), IsEarlyRedemption(w)))
            .Where(x => x.Quantity > 0)
            .ToList();

        // Przedterminowe wykupy serii z jednego dnia - także kilku partii naraz (najpierw wiersze z kwotami nominalnymi, potem pary odsetek
        // i opłat): odsetki i opłaty z wierszy bez daty pod nimi po kolei, i-te dla i-tego wykupu; podatek - jak przy pozostałych, wg kwoty.
        foreach (var lots in redemptions.Where(x => x.Early).GroupBy(x => (x.Row.Code, x.Date.Date)).Select(g => g.ToList()))
        {
            var records = lots.Select(x => x.Row.Record).ToHashSet();
            var below = rows.Where(r => records.Contains(r.Record) && r.Code == lots[0].Row.Code && !consumed.Contains(r) && !IsEarlyRedemption(r) && !IsTax(r)).ToList();
            Distribute(below.Where(IsFee), x => x.Fee);
            Distribute(below.Where(r => !IsFee(r) && IsInterest(r)), x => x.Interest);

            void Distribute(IEnumerable<Row> parts, Func<Redemption, List<Row>> target)
            {
                foreach (var (part, i) in parts.Select((part, i) => (part, i)))
                {
                    target(lots[Math.Min(i, lots.Count - 1)]).Add(part);
                    consumed.Add(part);
                }
            }
        }

        // Odsetki: wiersz „wykup - odsetki” ma NR ZAPISU i SERIĘ swojego naliczenia - najpierw po nich, potem pozostałe z okna dat
        // (przy przedterminowym wykupie także wiersz „odsetki” z dnia wykupu, gdy nie stoi pod nim bez daty).
        foreach (var x in redemptions.Where(x => x.Interest.Count == 0))
        {
            x.Interest.AddRange(rows.Where(r => !consumed.Contains(r) && x.Covers(r) && IsRedemptionInterest(r) && r.Number == x.Row.Number && r.Day == x.Row.Day));
            consumed.UnionWith(x.Interest);
        }

        foreach (var x in redemptions.Where(x => x.Interest.Count == 0))
        {
            x.Interest.AddRange(rows.Where(r => !consumed.Contains(r) && x.Covers(r)
                && (IsRedemptionInterest(r) || x.Early && r.T.StartsWith("odsetki", StringComparison.Ordinal))));
            consumed.UnionWith(x.Interest);
        }

        // Kupony (COI, ROR, DOR): wiersze odsetek spoza wykupów, z dniem wypłaty z opisu („naliczenie odsetek na …”).
        var coupons = rows.Where(r => !consumed.Contains(r) && !Skipped(r) && IsInterest(r)).Select(r => new Coupon(r, PaidOn(r))).ToList();

        // Podatek i opłata nie mają numeru zapisu. Opłata - do wykupu serii z okna dat; podatek - do wykupu albo kuponu tej serii, którego okno
        // obejmuje dzień podatku (wiersz podatku może stać przed odsetkami z tego dnia). Przy kilku - najpierw spośród jeszcze bez takiego wiersza,
        // potem wg najbliższej oczekiwanej kwoty (opłata wg liczby obligacji, podatek 19% od odsetek, przy wykupie po opłacie).
        foreach (var r in rows.Where(r => !consumed.Contains(r) && (IsTax(r) || IsFee(r))))
        {
            var candidates = IsFee(r)
                ? redemptions.Where(x => x.Covers(r)).Select(x => (Rows: x.Fee, Expected: x.ExpectedFee))
                : redemptions.Where(x => x.Covers(r)).Select(x => (Rows: x.Tax, Expected: x.ExpectedTax))
                    .Concat(coupons.Where(c => c.Covers(r)).Select(c => (Rows: c.Tax, Expected: c.ExpectedTax)));
            if (candidates.OrderBy(c => c.Rows.Count > 0 ? 1 : 0).ThenBy(c => Math.Abs(Math.Abs(r.Amount) - c.Expected)).FirstOrDefault().Rows is { } target)
            {
                target.Add(r);
                consumed.Add(r);
            }
        }

        foreach (var x in redemptions)
        {
            var (w, redemption, quantity, early) = x;
            var interest = x.Interest.Sum(r => r.Amount);
            var fee = Math.Abs(x.Fee.Sum(r => r.Amount));
            codes.Add(w.Code);
            var gross = w.Amount + interest;

            if (!Purchased(w))
            {
                AddEarlierLot(result, ids, w, quantity);
            }

            result.Transactions.Add(new ImportedTransaction
            {
                ExternalId = ids.Next($"osp:wykup:{w.Code}:{redemption:yyyyMMdd}"),
                Type = TransactionType.Redemption,
                Date = redemption,
                CashKey = CashKey,
                SecuritiesKey = SecuritiesKey,
                InstrumentKey = w.Code,
                Quantity = quantity,
                Price = Math.Round(gross / quantity, 4),
                PriceCurrency = Currencies.Pln,
                GrossAmount = gross,
                Tax = Math.Abs(x.Tax.Sum(r => r.Amount)),
                Fee = fee,
                Currency = Currencies.Pln,
                // Przedterminowy wykup zdejmuje partię z dnia zakupu z kolumny SERIA, nie najstarszą; w terminie partie serii
                // wykupują się po kolei od najstarszej, więc wystarcza FIFO.
                LotKey = early ? LotKeyFor(w.Code, w.Day) : null,
                Note = $"{(early ? "Przedterminowy wykup" : "Wykup")} {w.Code}: nominał {Pl(w.Amount)} zł + odsetki {Pl(interest)} zł"
                       + (fee > 0 ? $", opłata {Pl(fee)} zł" : string.Empty),
            });
        }

        // --- Zakupy (wpłaty na nie - na końcu, gdy znane są wszystkie przepływy) ---
        // Zakup w drodze zamiany (bez zlecenia „dyspozycja zakupu”) - wiersz „zakup papierów - zamiana” o tej samej kwocie z dnia zakupu albo
        // z kilku dni obok (wykup w dzień wolny - zakup z dnia wykupu, rozliczenie z najbliższego dnia roboczego), najbliższy datą; zakup ze zleceniem
        // - zamiana tylko z tego samego dnia.
        var purchases = purchaseRows.Where(p => p.Quantity > 0 && p.Amount > 0).ToList();
        var funded = new Dictionary<Row, Row>();
        foreach (var p in purchases.OrderBy(p => orders.ContainsKey((p.Code, p.Number)) ? 1 : 0))
        {
            var days = orders.ContainsKey((p.Code, p.Number)) ? 0 : RolloverDays;
            if (rolloverFunding.Where(f => !consumed.Contains(f) && Math.Abs(f.Amount - p.Amount) < 0.01m && Math.Abs((f.Date.Date - p.Date.Date).TotalDays) <= days)
                    .OrderBy(f => Math.Abs((f.Date.Date - p.Date.Date).TotalDays)).FirstOrDefault() is { } funding)
            {
                consumed.Add(funding);
                funded[p] = funding;
            }
        }

        var payments = new List<Payment>();
        foreach (var p in purchases)
        {
            codes.Add(p.Code);
            var funding = funded.GetValueOrDefault(p);
            var order = orders.GetValueOrDefault((p.Code, p.Number));
            // Identyfikator wpłaty nadawany po kolei zakupów, jak dotąd - wpłata powstaje niżej, gdy zakupu nie pokrywają środki na rachunku.
            var depositId = ids.Next($"osp:wplata:{p.Code}:{p.Number}:{p.Date:yyyyMMdd}");
            var buy = new ImportedTransaction
            {
                // Druga strona - partia, którą odtworzyłby wykup tej serii z eksportu bez zakupu: import zakupu ją zastąpi,
                // a późniejszy import samego wykupu jej nie zdubluje.
                ExternalId = ImportedTransaction.CombineIds(ids.Next($"osp:zakup:{p.Code}:{p.Number}:{p.Date:yyyyMMdd}"), EarlierLot(p.Code, p.Day)?.Id),
                Type = TransactionType.Buy,
                Date = p.Date,
                CashKey = CashKey,
                SecuritiesKey = SecuritiesKey,
                InstrumentKey = p.Code,
                Quantity = p.Quantity,
                Price = Math.Round(p.Amount / p.Quantity, 2),
                PriceCurrency = Currencies.Pln,
                GrossAmount = p.Amount,
                Currency = Currencies.Pln,
                LotKey = LotKeyFor(p.Code, p.Day),
                Note = funding is not null ? $"Zakup w drodze zamiany obligacji {funding.Code}" : null,
            };
            result.Transactions.Add(buy);
            payments.Add(new Payment(buy, (order ?? p).Date, depositId,
                $"Wpłata na zakup {p.Code}" + (p.Number is { Length: > 0 } and not "0" ? $" (zapis nr {p.Number})" : string.Empty)));
        }

        // --- Pozostałe: kupony (COI, ROR, DOR), podatek, wypłaty ---
        static bool Skipped(Row r) => r.Amount == 0 || r.T is "dyspozycja zakupu" or "zamiana obligacji"
            || r.T.StartsWith("zakup papierów", StringComparison.Ordinal) || IsRedemptionAccrual(r) || IsEarlyRedemption(r)
            || r.T.StartsWith("dyspozycja", StringComparison.Ordinal);

        // Kupon: „naliczenie odsetek na {dzień wypłaty}” tydzień przed wypłatą, podatek i wypłata przelewem z dnia wypłaty - odsetki z dnia wypłaty
        // (do niego wycena obligacji zawiera naliczone odsetki, więc wcześniejsza data liczyłaby je dwa razy).
        static DateTime PaidOn(Row r) => DateInText(r) ?? r.Date;

        var couponOf = coupons.ToDictionary(c => c.Row);
        var unknown = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows.Where(r => !consumed.Contains(r) && !Skipped(r)))
        {
            if (couponOf.TryGetValue(r, out var coupon))
            {
                codes.Add(r.Code);
                result.Transactions.Add(new ImportedTransaction
                {
                    // Identyfikator z daty wiersza (naliczenia), jak przed księgowaniem kuponu w dniu wypłaty - ponowny import go nie zdubluje.
                    ExternalId = ids.Next($"osp:odsetki:{r.Code}:{r.Date:yyyyMMdd}"),
                    Type = TransactionType.Interest,
                    Date = coupon.PaidOn,
                    CashKey = CashKey,
                    InstrumentKey = r.Code,
                    GrossAmount = Math.Abs(r.Amount),
                    Tax = Math.Abs(coupon.Tax.Sum(x => x.Amount)),
                    Currency = Currencies.Pln,
                    Note = $"Odsetki {r.Code}",
                });
            }
            else if (IsTax(r))
            {
                result.Transactions.Add(Cash(ids, r, r.Amount < 0 ? TransactionType.Tax : TransactionType.TaxRefund, $"Podatek {r.Code}"));
            }
            else if (r.T.Contains("wypłata", StringComparison.Ordinal) || r.T.Contains("przelew", StringComparison.Ordinal))
            {
                result.Transactions.Add(Cash(ids, r, TransactionType.Withdrawal, $"Wypłata środków ({r.Code}) na rachunek bankowy"));
            }
            else
            {
                unknown[r.Type] = unknown.GetValueOrDefault(r.Type) + 1;
            }
        }

        foreach (var (type, count) in unknown)
        {
            result.Warnings.Add($"Nieobsługiwany rodzaj dyspozycji „{type}” ({count} szt.) - pominięto, dodaj ręcznie.");
        }

        AddDeposits(result, payments);

        foreach (var code in codes.Where(c => TreasuryBondSeries.TryParse(c, out _, out _)).Order(StringComparer.Ordinal))
        {
            TreasuryBondSeries.TryParse(code, out var type, out _);
            result.Instruments.Add(new ImportedInstrument(code, code, $"Obligacje {TreasuryBondDefinition.For(type).Name}", Currencies.Pln,
                InstrumentType.TreasuryBond, Exchange: "PKO BP", Country: "PL"));
        }

        if (rows.Count > 0)
        {
            result.PeriodFrom = DateOnly.FromDateTime(rows.Min(r => r.Date));
            result.PeriodTo = DateOnly.FromDateTime(rows.Max(r => r.Date));
        }

        result.Accounts.Add(new ImportedBrokerAccount(AccountKey, "Obligacje skarbowe", BrokerKind.TreasuryBonds, Currencies.Pln,
            [new ImportedCashAccount(CashKey, "Środki PLN", Currencies.Pln)], [new ImportedSecuritiesAccount(SecuritiesKey, "Rejestr obligacji", CashKey)]));
        CheckCash(result);
        return result;
    }

    /// <summary>Zakup i wpłata na niego z rachunku bankowego (z datą zlecenia), jeśli nie pokryją go środki na rachunku rejestrowym.</summary>
    private sealed record Payment(ImportedTransaction Buy, DateTime Due, string DepositId, string Note);

    /// <summary>
    /// Wpłaty z rachunku bankowego na zakupy - tylko brakująca część. Środki mogą zostać na rachunku rejestrowym (odsetki albo wykup bez wypłaty -
    /// PKO wypłaca je przelewem tylko przy takim ustawieniu, środki z zamiany), a zakup opłacają najpierw one; historia dyspozycji nie pokazuje
    /// wpłat. W tym samym dniu najpierw wpływy, potem wypłaty i podatki, na końcu zakupy - wypłacona reszta wykupu nie opłaca zakupu z tego dnia.
    /// </summary>
    private static void AddDeposits(ImportParseResult result, List<Payment> payments)
    {
        var due = payments.ToDictionary<Payment, ImportedTransaction>(p => p.Buy, ReferenceEqualityComparer.Instance);
        var timeline = result.Transactions
            .Select((t, i) => (Transaction: t, Index: i, Payment: due.GetValueOrDefault(t)))
            .OrderBy(e => e.Payment?.Due.Date ?? e.Transaction.Date.Date)
            .ThenBy(e => e.Payment is not null ? 2 : e.Transaction.CashEffect(CashKey) >= 0 ? 0 : 1)
            .ThenBy(e => e.Index)
            .ToList();
        decimal cash = 0;
        var deposits = new List<(ImportedTransaction Buy, ImportedTransaction Deposit)>();
        foreach (var (transaction, _, payment) in timeline)
        {
            var shortfall = payment is null ? 0 : Math.Max(0, transaction.GrossAmount - Math.Max(0, cash));
            if (payment is not null && shortfall > 0)
            {
                deposits.Add((transaction, new ImportedTransaction
                {
                    ExternalId = payment.DepositId,
                    Type = TransactionType.Deposit,
                    Date = payment.Due,
                    CashKey = CashKey,
                    GrossAmount = shortfall,
                    Currency = Currencies.Pln,
                    Note = shortfall < transaction.GrossAmount ? $"{payment.Note} - reszta ze środków na rachunku" : payment.Note,
                }));
                cash += shortfall;
            }

            cash += transaction.CashEffect(CashKey);
        }

        // Wpłata przed swoim zakupem, jak dotąd.
        foreach (var (buy, deposit) in deposits)
        {
            result.Transactions.Insert(result.Transactions.FindIndex(t => ReferenceEquals(t, buy)), deposit);
        }
    }

    /// <summary>
    /// Saldo rachunku rejestrowego na koniec dnia nie może być ujemne - wypłata albo podatek bez wcześniejszego wpływu znaczą, że w pliku brakuje
    /// operacji (np. wykupu albo kuponu sprzed okresu historii). Dodatnie saldo to środki pozostawione na rachunku - bez ostrzeżenia.
    /// </summary>
    private static void CheckCash(ImportParseResult result)
    {
        decimal balance = 0;
        foreach (var day in result.Transactions.GroupBy(t => t.Date.Date).OrderBy(g => g.Key))
        {
            balance += day.Sum(t => t.CashEffect(CashKey));
            if (balance < -0.005m)
            {
                result.Warnings.Add($"Na rachunku rejestrowym {day.Key:dd.MM.yyyy} brakuje {Pl(-balance)} zł - wypłaty i podatek przewyższają wpływy, więc w pliku " +
                                    "brakuje wcześniejszych operacji (np. wykupu albo kuponu). Sprawdź operacje z tego dnia albo dołącz starszy eksport.");
                return;
            }
        }
    }

    /// <summary>Partia sprzed okresu historii: data zakupu z miesiąca sprzedaży serii i numeru serii dziennej (kolumna SERIA).</summary>
    private static (string Id, DateTime Purchase)? EarlierLot(string code, int? seriesDay)
    {
        if (!TreasuryBondSeries.TryParse(code, out var type, out _))
        {
            return null;
        }

        var saleMonth = new TreasuryBondSeries { Series = code, BondType = type }.SaleMonth;
        var day = Math.Clamp(seriesDay ?? 1, 1, DateTime.DaysInMonth(saleMonth.Year, saleMonth.Month));
        var purchase = new DateTime(saleMonth.Year, saleMonth.Month, day);
        return ($"osp:partia:{code}:{purchase:yyyyMMdd}", purchase);
    }

    /// <summary>
    /// Oznaczenie partii (<see cref="ImportedTransaction.LotKey"/>): seria i dzień zakupu z kolumny SERIA - jak identyfikator partii odtwarzanej.
    /// Nadaje je zakup, a przedterminowy wykup wskazuje nim swoją partię; bez kolumny SERIA - brak (FIFO).
    /// </summary>
    private static string? LotKeyFor(string code, int? seriesDay) => seriesDay is null ? null : EarlierLot(code, seriesDay)?.Id;

    /// <summary>
    /// Wykup obligacji, których zakupu nie ma w historii: partia z datą sprzedaży serii (z kodu) i dniem z kolumny SERIA,
    /// po cenie nominalnej - potrzebna, by wykup nie zmniejszał nieistniejącego stanu.
    /// </summary>
    private static void AddEarlierLot(ImportParseResult result, RowIds ids, Row w, decimal quantity)
    {
        if (EarlierLot(w.Code, w.Day) is not var (lotId, purchase))
        {
            return;
        }

        result.Transactions.Add(new ImportedTransaction
        {
            ExternalId = ids.Next(lotId),
            Type = TransactionType.DeliveryIn,
            Date = purchase,
            CashKey = CashKey,
            SecuritiesKey = SecuritiesKey,
            InstrumentKey = w.Code,
            Quantity = quantity,
            Price = 100m,
            PriceCurrency = Currencies.Pln,
            GrossAmount = quantity * 100m,
            Currency = Currencies.Pln,
            LotKey = LotKeyFor(w.Code, w.Day),
            Note = "Partia sprzed okresu historii - data zakupu z kodu serii i numeru serii dziennej, koszt po cenie nominalnej",
        });
        result.Warnings.Add($"{w.Code}: zakupu nie ma w historii dyspozycji - odtworzono partię {quantity:0} szt. z {purchase:dd.MM.yyyy} (koszt nominalny). Popraw, jeśli kupowano po innej cenie.");
    }

    private static ImportedTransaction Cash(RowIds ids, Row r, TransactionType type, string note) => new()
    {
        ExternalId = ids.Next($"osp:{type.ToString().ToLowerInvariant()}:{r.Code}:{r.Date:yyyyMMdd}:{Math.Abs(r.Amount).ToString(CultureInfo.InvariantCulture)}"),
        Type = type,
        Date = r.Date,
        CashKey = CashKey,
        GrossAmount = Math.Abs(r.Amount),
        Currency = Currencies.Pln,
        Note = note,
    };

    private static List<Row> ReadRows(ImportFile file, int fileIndex, ref int skippedStatus)
    {
        List<string[]> table;
        if (SpreadsheetReader.IsSpreadsheet(file.Content))
        {
            try
            {
                table = SpreadsheetReader.FirstSheet(file.Content);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new DomainException($"{file.FileName}: nie udało się odczytać arkusza ({ex.Message}).");
            }
        }
        else
        {
            var lines = CsvTools.Lines(CsvTools.Decode(file.Content)).ToList();
            var separator = lines.FirstOrDefault()?.Count(c => c == ';') > 0 ? ';' : lines.FirstOrDefault()?.Contains('\t') == true ? '\t' : ',';
            table = lines.Select(l => CsvTools.Split(l, separator)).ToList();
        }

        var headerIndex = table.FindIndex(r => r.Any(c => c.Trim().Equals("RODZAJ DYSPOZYCJI", StringComparison.OrdinalIgnoreCase))
                                               && r.Any(c => c.Trim().Equals("KOD OBLIGACJI", StringComparison.OrdinalIgnoreCase)));
        if (headerIndex < 0)
        {
            throw new DomainException($"{file.FileName}: to nie jest historia dyspozycji z obligacjeskarbowe.pl (brak kolumn RODZAJ DYSPOZYCJI / KOD OBLIGACJI).");
        }

        var header = table[headerIndex].Select(h => h.Trim().ToUpperInvariant()).ToArray();
        int Col(string name) => Array.IndexOf(header, name);
        int cDate = Col("DATA DYSPOZYCJI"), cType = Col("RODZAJ DYSPOZYCJI"), cCode = Col("KOD OBLIGACJI"), cNumber = Col("NR ZAPISU"),
            cDay = Col("SERIA"), cQty = Col("LICZBA OBLIGACJI"), cAmount = Col("KWOTA OPERACJI"), cStatus = Col("STATUS");
        string At(string[] r, int i) => i >= 0 && i < r.Length ? r[i].Trim() : string.Empty;

        var rows = new List<Row>();
        DateTime? recordDate = null;
        var record = -1;
        foreach (var (r, index) in table.Skip(headerIndex + 1).Select((r, i) => (r, i)))
        {
            if (At(r, cType).Length == 0)
            {
                // Wiersz bez rodzaju dyspozycji (pusty, podsumowanie) kończy operację - wiersze bez daty pod nim do niej nie należą.
                recordDate = null;
                continue;
            }

            DateTime date;
            if (TryCellDate(At(r, cDate), out var own))
            {
                (date, recordDate, record) = (own, own, index);
            }
            else if (At(r, cDate).Length == 0 && At(r, cCode).Length > 0 && recordDate is { } previous)
            {
                // Bez daty - dalsza część operacji z wiersza nad nim (przedterminowy wykup: odsetki i opłata pod kwotą nominalną).
                date = previous;
            }
            else
            {
                recordDate = null;
                continue;
            }

            var status = At(r, cStatus).ToLowerInvariant();
            if (status.Length > 0 && !status.StartsWith("zrealiz", StringComparison.Ordinal))
            {
                skippedStatus++;
                continue;
            }

            rows.Add(new Row(index, (fileIndex, record), date, At(r, cType), At(r, cCode).ToUpperInvariant(), At(r, cNumber),
                int.TryParse(At(r, cDay), NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) ? day : null,
                CsvTools.Num(At(r, cQty)), CsvTools.Num(At(r, cAmount))));
        }

        return rows;
    }

    /// <summary>Data jako tekst albo liczba seryjna Excela (komórka daty bez formatu).</summary>
    private static bool TryCellDate(string value, out DateTime date)
    {
        if (CsvTools.TryDate(value, out date))
        {
            return true;
        }

        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is > 20000 and < 80000)
        {
            date = DateTime.FromOADate(Math.Floor(serial));
            return true;
        }

        return false;
    }

    private static string Pl(decimal value) => value.ToString("N2", CultureInfo.GetCultureInfo("pl-PL"));
}
