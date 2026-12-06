using System.Globalization;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

/// <summary>Źródło danych tabeli przestawnej.</summary>
public enum PivotDataset
{
    Holdings = 0,
    Transactions = 1,
    Income = 2,
    Expenses = 3,
    /// <summary>Sprzedaże, wykupy i zamknięcia pozycji z wynikiem zrealizowanym (księga portfela, kursy z dnia operacji - nie PIT-38).</summary>
    Realized = 4,
}

/// <summary>Funkcja agregacji miary w tabeli przestawnej.</summary>
public enum PivotAggregateKind
{
    Sum = 0,
    Average = 1,
    Count = 2,
    Min = 3,
    Max = 4,
}

/// <summary>Format wyświetlania wartości miary w komórce tabeli przestawnej.</summary>
public enum PivotValueFormat
{
    Money = 0,
    SignedMoney = 1,
    Percent = 2,
    SignedPercent = 3,
    Quantity = 4,
    Integer = 5,
    OrigMoney = 6,
    SignedOrigMoney = 7,
}

/// <summary>Definicja pola (wymiaru albo miary) w tabeli przestawnej.</summary>
public sealed record PivotFieldDef(
    string Property,
    string Title,
    bool IsMeasure,
    PivotValueFormat Format = PivotValueFormat.Money,
    bool IsWeightedRatio = false,
    PivotAggregateKind DefaultAggregate = PivotAggregateKind.Sum)
{
    /// <summary>Czy miara jest wyrażona w walucie oryginalnej rekordu (nie w PLN) - nie sumuje się sensownie między różnymi walutami.</summary>
    public bool IsOriginalCurrency => Format is PivotValueFormat.OrigMoney or PivotValueFormat.SignedOrigMoney
        || Property == nameof(PivotRow.ResultOrigPct);
}

/// <summary>Wybrana miara w profilu tabeli przestawnej.</summary>
public sealed record PivotMeasureSpec(string Field, PivotAggregateKind Aggregate = PivotAggregateKind.Sum);

/// <summary>Zapisany profil (widok) tabeli przestawnej.</summary>
public sealed record PivotProfile
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; init; } = string.Empty;
    public PivotDataset Dataset { get; init; } = PivotDataset.Holdings;
    public List<string> Rows { get; init; } = [];
    public List<string> Columns { get; init; } = [];
    public List<PivotMeasureSpec> Measures { get; init; } = [];
    public Dictionary<string, List<string>> Filters { get; init; } = new(StringComparer.Ordinal);
    public bool ShowRowTotals { get; init; } = true;
    public bool ShowColumnTotals { get; init; } = true;
    public bool AllowDrillDown { get; init; } = true;
    public int? MaxRowGroups { get; init; }
    public int? MaxColumnGroups { get; init; }
    /// <summary>
    /// Miara, po której są ułożone wiersze - według wartości z sumy wiersza; null - po nazwie. Zapisana jako pole z funkcją, a nie
    /// pozycja na liście, więc przestawienie albo usunięcie innej miary nie zmienia układu.
    /// </summary>
    public PivotMeasureSpec? SortBy { get; init; }
    public bool SortDescending { get; init; } = true;
    public bool IsBuiltIn { get; init; }

    public PivotProfile Duplicate(string? id = null, string? name = null, bool? isBuiltIn = null) => new()
    {
        Id = id ?? Id,
        Name = name ?? Name,
        Dataset = Dataset,
        Rows = [.. Rows],
        Columns = [.. Columns],
        Measures = Measures.Select(m => m with { }).ToList(),
        Filters = Filters.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal),
        ShowRowTotals = ShowRowTotals,
        ShowColumnTotals = ShowColumnTotals,
        AllowDrillDown = AllowDrillDown,
        MaxRowGroups = MaxRowGroups,
        MaxColumnGroups = MaxColumnGroups,
        SortBy = SortBy,
        SortDescending = SortDescending,
        IsBuiltIn = isBuiltIn ?? IsBuiltIn,
    };
}

/// <summary>
/// Płaski rekord tabeli przestawnej - wspólny dla wszystkich źródeł danych (Pozycje, Sprzedaże, Operacje, Dywidendy i odsetki, Wydatki):
/// wymiary to napisy, miary to liczby; które pola ma dane źródło, mówi <see cref="PivotCatalog.Fields"/>.
/// </summary>
public sealed class PivotRow
{
    // Wymiary (zawsze niepuste napisy, żeby grupowanie i filtry były jednoznaczne).
    public string Account { get; init; } = "—";
    public string Institution { get; init; } = "—";
    public string Wrapper { get; init; } = "—";
    public string AssetClass { get; init; } = "—";
    public string Sector { get; init; } = "—";
    public string Country { get; init; } = "—";
    public string Currency { get; init; } = "—";
    public string Symbol { get; init; } = "—";
    public string Name { get; init; } = "—";
    public string Year { get; init; } = "—";
    public string Quarter { get; init; } = "—";
    public string Month { get; init; } = "—";
    /// <summary>Miesiąc bez roku („03 marzec”) - do porównań rok do roku i sezonowości.</summary>
    public string MonthOfYear { get; init; } = "—";
    public string Type { get; init; } = "—";
    public string CategoryGroup { get; init; } = "—";
    public string Category { get; init; } = "—";
    public string Counterparty { get; init; } = "—";
    /// <summary>Znak wyniku rekordu: „Zysk”, „Strata” albo „Bez zmian” (pozycje - wynik niezrealizowany, sprzedaże - zrealizowany).</summary>
    public string ResultSide { get; init; } = "—";
    /// <summary>Czas od zakupu do sprzedaży w przedziałach (sprzedaże).</summary>
    public string HoldingPeriod { get; init; } = "—";

    /// <summary>Walor rekordu (pozycja, sprzedaż, operacja na walorze) - wiersz tabeli z jednym walorem prowadzi do jego strony.</summary>
    public Guid? InstrumentId { get; init; }

    // Miary liczbowe (PLN oraz waluta oryginalna rekordu).
    public decimal ValuePln { get; init; }
    public decimal ValueOrig { get; init; }
    public decimal CostPln { get; init; }
    public decimal CostOrig { get; init; }
    public decimal ResultPln { get; init; }
    public decimal ResultOrig { get; init; }
    public decimal ResultPct { get; init; }
    public decimal ResultOrigPct { get; init; }
    public decimal DayChangePln { get; init; }
    public decimal DayChangePct { get; init; }
    public decimal WeightPct { get; init; }
    public decimal Quantity { get; init; }
    public decimal AmountPln { get; init; }
    public decimal AmountOrig { get; init; }
    public decimal GrossPln { get; init; }
    public decimal GrossOrig { get; init; }
    public decimal FeePln { get; init; }
    public decimal FeeOrig { get; init; }
    public decimal TaxPln { get; init; }
    public decimal TaxOrig { get; init; }
    public decimal NetPln { get; init; }
    public decimal NetOrig { get; init; }
    public decimal ExpensePln { get; init; }
    public decimal IncomePln { get; init; }
    /// <summary>Podatek jako procent kwoty brutto (dywidendy i odsetki).</summary>
    public decimal TaxPct { get; init; }
    /// <summary>Prowizja kupna albo sprzedaży jako procent kwoty tej operacji; przy innych rodzajach operacji 0.</summary>
    public decimal FeePct { get; init; }
    /// <summary>Kwota operacji kupna albo sprzedaży (mianownik „Prowizja %”); inne operacje - 0, żeby wpłaty i dywidendy nie rozwadniały procentu.</summary>
    public decimal TradeAmountPln { get; init; }
    /// <summary>Prowizja operacji kupna albo sprzedaży (licznik „Prowizja %”).</summary>
    public decimal TradeFeePln { get; init; }
    /// <summary>Udział rekordu w sumie wydatków.</summary>
    public decimal ExpenseSharePct { get; init; }
    public decimal Count { get; init; } = 1m;
}

/// <summary>Sumy całego przefiltrowanego zbioru - mianowniki miar „udział %”.</summary>
public readonly record struct PivotTotals(decimal ValuePln, decimal ExpensePln)
{
    public static PivotTotals Of(IReadOnlyList<PivotRow> rows)
    {
        decimal value = 0m, expense = 0m;
        foreach (var row in rows)
        {
            value += row.ValuePln;
            expense += row.ExpensePln;
        }

        return new PivotTotals(value, expense);
    }
}

/// <summary>
/// Komórka tabeli: wartość (null - brak rekordów albo nie da się policzyć), waluta przy miarach w walucie oryginalnej i znacznik komórki,
/// która łączy różne waluty (wtedy bez wartości - walut się nie sumuje).
/// </summary>
public readonly record struct PivotCell(decimal? Value, string? Currency = null, bool MixedCurrencies = false);

/// <summary>
/// Kolumna tabeli: wartości kolejnych wymiarów kolumn. <see cref="IsRest"/> - grupy spoza limitu razem. Przy kilku wymiarach kolumn grupa
/// o więcej niż jednej kolumnie ma na końcu kolumnę sumy częściowej (<see cref="SubtotalLevel"/> - ostatni poziom, którego wartość niesie;
/// głębsze klucze są puste) - do niej zwija się grupa na ekranie; eksport jej nie zawiera.
/// </summary>
public sealed record PivotColumn(IReadOnlyList<string> Keys, bool IsRest = false, int SubtotalLevel = -1)
{
    public bool IsSubtotal => SubtotalLevel >= 0;

    public string Label => string.Join(" / ", Keys.Where(k => k.Length > 0));
}

/// <summary>
/// Wiersz tabeli w drzewie wymiarów wierszy: etykieta, poziom, ścieżka (klucz stanu rozwinięcia), komórki [kolumna × miara] - za kolumnami
/// zawsze suma wiersza - i wiersze podrzędne. Wiersz nadrzędny niesie sumy częściowe swoich dzieci.
/// </summary>
public sealed class PivotGridRow
{
    public required string Label { get; init; }
    public required int Level { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyList<PivotCell> Cells { get; init; }
    public IReadOnlyList<PivotGridRow> Children { get; init; } = [];
    public bool IsRest { get; init; }
    public int RecordCount { get; init; }
    /// <summary>Walor wiersza z wymiaru „Walor” albo „Nazwa”, gdy wszystkie jego rekordy dotyczą jednego waloru - do odnośnika.</summary>
    public Guid? InstrumentId { get; init; }
}

/// <summary>
/// Wyliczona tabela przestawna - jedno wyliczenie dla ekranu i eksportu. Komórki wiersza: najpierw kolumny (<see cref="Columns"/> × miary),
/// na końcu suma wiersza (× miary); <see cref="HasTotalColumn"/> mówi, czy sumę się pokazuje (bez wymiarów kolumn jest jedyną kolumną).
/// </summary>
public sealed record PivotGrid(
    PivotProfile Profile,
    IReadOnlyList<PivotFieldDef> RowFields,
    IReadOnlyList<PivotFieldDef> ColumnFields,
    IReadOnlyList<PivotFieldDef> MeasureDefs,
    IReadOnlyList<PivotColumn> Columns,
    bool HasTotalColumn,
    IReadOnlyList<PivotGridRow> Rows,
    IReadOnlyList<PivotCell>? Totals,
    int RecordCount,
    int HiddenColumns)
{
    /// <summary>Pozycja miary układu wierszy na liście miar; -1 - wiersze po nazwie.</summary>
    public int SortMeasure => Profile.SortBy is { } sort ? Profile.Measures.IndexOf(sort) : -1;

    /// <summary>Indeks pierwszej komórki sumy wiersza (kolumny „Razem”).</summary>
    public int TotalOffset => Columns.Count * MeasureDefs.Count;
}

/// <summary>Wyliczony przekrój tabeli przestawnej - gotowy do eksportu XLSX (wiersze, kolumny, sumy i dane źródłowe).</summary>
public sealed record PivotExportModel(
    string Title,
    string DatasetName,
    IReadOnlyList<string> RowHeaders,
    IReadOnlyList<string> ColumnLabels,
    IReadOnlyList<PivotMeasureSpec> Measures,
    IReadOnlyList<PivotFieldDef> MeasureDefs,
    IReadOnlyList<PivotExportRow> Rows,
    IReadOnlyList<PivotFieldDef> SourceFields,
    IReadOnlyList<PivotRow> SourceRows);

public sealed record PivotExportRow(IReadOnlyList<string> Keys, IReadOnlyList<decimal?> Values, bool IsTotal = false);

/// <summary>Katalog pól, gotowe szablony i obliczenia agregatów (w tym miar ważonych %) dla tabeli przestawnej.</summary>
public static class PivotCatalog
{
    public static string DatasetName(PivotDataset dataset) => dataset switch
    {
        PivotDataset.Holdings => "Pozycje portfela",
        PivotDataset.Transactions => "Operacje inwestycyjne",
        PivotDataset.Income => "Dywidendy i odsetki",
        PivotDataset.Expenses => "Wydatki i wpływy",
        PivotDataset.Realized => "Sprzedaże (wynik zrealizowany)",
        _ => "Pozycje portfela",
    };

    public static string AggregateName(PivotAggregateKind kind) => kind switch
    {
        PivotAggregateKind.Sum => "Suma",
        PivotAggregateKind.Average => "Średnia",
        PivotAggregateKind.Count => "Liczba",
        PivotAggregateKind.Min => "Min",
        PivotAggregateKind.Max => "Max",
        _ => "Suma",
    };

    private static readonly Dictionary<PivotDataset, IReadOnlyList<PivotFieldDef>> FieldsByDataset = new()
    {
        [PivotDataset.Holdings] =
        [
            new(nameof(PivotRow.Account), "Konto", false),
            new(nameof(PivotRow.Institution), "Instytucja", false),
            new(nameof(PivotRow.Wrapper), "Rodzaj konta", false),
            new(nameof(PivotRow.AssetClass), "Klasa aktywów", false),
            new(nameof(PivotRow.Sector), "Sektor", false),
            new(nameof(PivotRow.Country), "Kraj", false),
            new(nameof(PivotRow.Currency), "Waluta", false),
            new(nameof(PivotRow.Symbol), "Walor", false),
            new(nameof(PivotRow.Name), "Nazwa", false),
            new(nameof(PivotRow.ResultSide), "Wynik pozycji", false),
            new(nameof(PivotRow.ValuePln), "Wartość PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.ValueOrig), "Wartość (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.CostPln), "Koszt PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.CostOrig), "Koszt (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.ResultPln), "Wynik PLN", true, PivotValueFormat.SignedMoney),
            new(nameof(PivotRow.ResultOrig), "Wynik (waluta)", true, PivotValueFormat.SignedOrigMoney),
            new(nameof(PivotRow.ResultPct), "Wynik %", true, PivotValueFormat.SignedPercent, IsWeightedRatio: true),
            new(nameof(PivotRow.ResultOrigPct), "Wynik % (waluta)", true, PivotValueFormat.SignedPercent, IsWeightedRatio: true),
            new(nameof(PivotRow.DayChangePln), "Dziś PLN", true, PivotValueFormat.SignedMoney),
            new(nameof(PivotRow.DayChangePct), "Dziś %", true, PivotValueFormat.SignedPercent, IsWeightedRatio: true),
            new(nameof(PivotRow.WeightPct), "Udział %", true, PivotValueFormat.Percent, IsWeightedRatio: true),
            new(nameof(PivotRow.Quantity), "Ilość", true, PivotValueFormat.Quantity),
            new(nameof(PivotRow.Count), "Liczba pozycji", true, PivotValueFormat.Integer),
        ],
        [PivotDataset.Realized] =
        [
            new(nameof(PivotRow.Year), "Rok", false),
            new(nameof(PivotRow.Quarter), "Kwartał", false),
            new(nameof(PivotRow.Month), "Miesiąc", false),
            new(nameof(PivotRow.Type), "Rodzaj", false),
            new(nameof(PivotRow.Account), "Konto", false),
            new(nameof(PivotRow.Institution), "Instytucja", false),
            new(nameof(PivotRow.Wrapper), "Rodzaj konta", false),
            new(nameof(PivotRow.AssetClass), "Klasa aktywów", false),
            new(nameof(PivotRow.Sector), "Sektor", false),
            new(nameof(PivotRow.Country), "Kraj", false),
            new(nameof(PivotRow.Currency), "Waluta", false),
            new(nameof(PivotRow.Symbol), "Walor", false),
            new(nameof(PivotRow.Name), "Nazwa", false),
            new(nameof(PivotRow.ResultSide), "Wynik sprzedaży", false),
            new(nameof(PivotRow.HoldingPeriod), "Okres posiadania", false),
            new(nameof(PivotRow.GrossPln), "Przychód PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.CostPln), "Koszt PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.ResultPln), "Wynik PLN", true, PivotValueFormat.SignedMoney),
            new(nameof(PivotRow.ResultPct), "Wynik %", true, PivotValueFormat.SignedPercent, IsWeightedRatio: true),
            new(nameof(PivotRow.Quantity), "Ilość", true, PivotValueFormat.Quantity),
            new(nameof(PivotRow.Count), "Liczba rozliczeń", true, PivotValueFormat.Integer),
        ],
        [PivotDataset.Transactions] =
        [
            new(nameof(PivotRow.Year), "Rok", false),
            new(nameof(PivotRow.Quarter), "Kwartał", false),
            new(nameof(PivotRow.Month), "Miesiąc", false),
            new(nameof(PivotRow.MonthOfYear), "Miesiąc roku", false),
            new(nameof(PivotRow.Type), "Rodzaj operacji", false),
            new(nameof(PivotRow.Account), "Konto", false),
            new(nameof(PivotRow.Institution), "Instytucja", false),
            new(nameof(PivotRow.Wrapper), "Rodzaj konta", false),
            new(nameof(PivotRow.AssetClass), "Klasa aktywów", false),
            new(nameof(PivotRow.Sector), "Sektor", false),
            new(nameof(PivotRow.Country), "Kraj", false),
            new(nameof(PivotRow.Currency), "Waluta", false),
            new(nameof(PivotRow.Symbol), "Walor", false),
            new(nameof(PivotRow.Name), "Nazwa", false),
            new(nameof(PivotRow.AmountPln), "Kwota PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.AmountOrig), "Kwota (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.NetPln), "Przepływ PLN", true, PivotValueFormat.SignedMoney),
            new(nameof(PivotRow.NetOrig), "Przepływ (waluta)", true, PivotValueFormat.SignedOrigMoney),
            new(nameof(PivotRow.FeePln), "Prowizja PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.FeeOrig), "Prowizja (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.FeePct), "Prowizja %", true, PivotValueFormat.Percent, IsWeightedRatio: true),
            new(nameof(PivotRow.TaxPln), "Podatek PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.TaxOrig), "Podatek (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.Quantity), "Ilość", true, PivotValueFormat.Quantity),
            new(nameof(PivotRow.Count), "Liczba operacji", true, PivotValueFormat.Integer),
        ],
        [PivotDataset.Income] =
        [
            new(nameof(PivotRow.Year), "Rok", false),
            new(nameof(PivotRow.Quarter), "Kwartał", false),
            new(nameof(PivotRow.Month), "Miesiąc", false),
            new(nameof(PivotRow.MonthOfYear), "Miesiąc roku", false),
            new(nameof(PivotRow.Type), "Rodzaj", false),
            new(nameof(PivotRow.Account), "Konto", false),
            new(nameof(PivotRow.Institution), "Instytucja", false),
            new(nameof(PivotRow.Wrapper), "Rodzaj konta", false),
            new(nameof(PivotRow.AssetClass), "Klasa aktywów", false),
            new(nameof(PivotRow.Country), "Kraj", false),
            new(nameof(PivotRow.Sector), "Sektor", false),
            new(nameof(PivotRow.Currency), "Waluta", false),
            new(nameof(PivotRow.Symbol), "Walor", false),
            new(nameof(PivotRow.Name), "Nazwa", false),
            new(nameof(PivotRow.GrossPln), "Brutto PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.GrossOrig), "Brutto (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.TaxPln), "Podatek PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.TaxOrig), "Podatek (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.TaxPct), "Podatek %", true, PivotValueFormat.Percent, IsWeightedRatio: true),
            new(nameof(PivotRow.NetPln), "Netto PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.NetOrig), "Netto (waluta)", true, PivotValueFormat.OrigMoney),
            new(nameof(PivotRow.Count), "Liczba wypłat", true, PivotValueFormat.Integer),
        ],
        [PivotDataset.Expenses] =
        [
            new(nameof(PivotRow.Year), "Rok", false),
            new(nameof(PivotRow.Quarter), "Kwartał", false),
            new(nameof(PivotRow.Month), "Miesiąc", false),
            new(nameof(PivotRow.MonthOfYear), "Miesiąc roku", false),
            new(nameof(PivotRow.Type), "Rodzaj", false),
            new(nameof(PivotRow.CategoryGroup), "Grupa kategorii", false),
            new(nameof(PivotRow.Category), "Kategoria", false),
            new(nameof(PivotRow.Account), "Konto bankowe", false),
            new(nameof(PivotRow.Currency), "Waluta", false),
            new(nameof(PivotRow.Counterparty), "Kontrahent", false),
            new(nameof(PivotRow.ExpensePln), "Wydatki PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.ExpenseSharePct), "Udział w wydatkach %", true, PivotValueFormat.Percent, IsWeightedRatio: true),
            new(nameof(PivotRow.IncomePln), "Wpływy PLN", true, PivotValueFormat.Money),
            new(nameof(PivotRow.AmountPln), "Bilans PLN", true, PivotValueFormat.SignedMoney),
            new(nameof(PivotRow.AmountOrig), "Kwota (waluta)", true, PivotValueFormat.SignedOrigMoney),
            new(nameof(PivotRow.Count), "Liczba operacji", true, PivotValueFormat.Integer),
        ],
    };

    // Podziały katalogu policzone raz - strona i wyliczenie pytają o nie przy każdym renderze i każdej zmianie układu.
    private static readonly Dictionary<PivotDataset, IReadOnlyList<PivotFieldDef>> DimensionsByDataset =
        FieldsByDataset.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<PivotFieldDef>)kv.Value.Where(f => !f.IsMeasure).ToList());

    private static readonly Dictionary<PivotDataset, IReadOnlyList<PivotFieldDef>> MeasuresByDataset =
        FieldsByDataset.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<PivotFieldDef>)kv.Value.Where(f => f.IsMeasure).ToList());

    private static readonly Dictionary<PivotDataset, Dictionary<string, PivotFieldDef>> FieldIndex =
        FieldsByDataset.ToDictionary(kv => kv.Key, kv => kv.Value.ToDictionary(f => f.Property, StringComparer.Ordinal));

    /// <summary>Źródła danych w kolejności zakładek i listy szablonów.</summary>
    public static IReadOnlyList<PivotDataset> Datasets { get; } =
        [PivotDataset.Holdings, PivotDataset.Realized, PivotDataset.Transactions, PivotDataset.Income, PivotDataset.Expenses];

    public static IReadOnlyList<PivotFieldDef> Fields(PivotDataset dataset) => FieldsByDataset[dataset];
    public static IReadOnlyList<PivotFieldDef> Dimensions(PivotDataset dataset) => DimensionsByDataset[dataset];
    public static IReadOnlyList<PivotFieldDef> Measures(PivotDataset dataset) => MeasuresByDataset[dataset];
    public static PivotFieldDef? FindField(PivotDataset dataset, string property) => FieldIndex[dataset].GetValueOrDefault(property);

    private static readonly List<string> Purchases = [TransactionType.Buy.DisplayName(), TransactionType.Sell.DisplayName()];
    private static readonly List<string> Spending = [BankTransactionKind.Expense.DisplayName()];

    /// <summary>
    /// Wbudowane szablony startowe - dostępne od razu, bez możliwości usunięcia (można zapisać własną kopię). Wartości filtrów biorą się
    /// z nazw rodzajów operacji w programie, więc zmiana nazwy rodzaju nie rozjeżdża szablonu.
    /// </summary>
    public static IReadOnlyList<PivotProfile> BuiltInProfiles { get; } =
    [
        new()
        {
            Id = "builtin-holdings-account-class",
            Name = "Pozycje: Konto × Klasa aktywów",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.Account), nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.AssetClass)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.ResultPln)), new(nameof(PivotRow.ResultPct))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-holdings-country-currency",
            Name = "Pozycje: Kraj i sektor × Waluta",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.Country), nameof(PivotRow.Sector)],
            Columns = [nameof(PivotRow.Currency)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.WeightPct)), new(nameof(PivotRow.ResultPct))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-holdings-wrapper",
            Name = "Pozycje: Rodzaj konta (IKE / IKZE / Zwykłe)",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.Wrapper), nameof(PivotRow.Account)],
            Columns = [nameof(PivotRow.AssetClass)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.CostPln)), new(nameof(PivotRow.ResultPln)), new(nameof(PivotRow.ResultPct))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-holdings-currency-class",
            Name = "Pozycje: Waluta × Klasa aktywów (ekspozycja walutowa)",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.Currency), nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.AssetClass)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.WeightPct))],
            SortBy = new(nameof(PivotRow.ValuePln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-holdings-institution",
            Name = "Pozycje: Instytucja × Rodzaj konta",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.Institution), nameof(PivotRow.Account)],
            Columns = [nameof(PivotRow.Wrapper)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.WeightPct))],
            SortBy = new(nameof(PivotRow.ValuePln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-holdings-gain-loss",
            Name = "Pozycje: Zyski i straty na otwartych pozycjach",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.ResultSide), nameof(PivotRow.Symbol)],
            Measures = [new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.CostPln)), new(nameof(PivotRow.ResultPln)), new(nameof(PivotRow.ResultPct))],
            SortBy = new(nameof(PivotRow.ResultPln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-holdings-top",
            Name = "Pozycje: Największe walory",
            Dataset = PivotDataset.Holdings,
            Rows = [nameof(PivotRow.Symbol)],
            Measures =
            [
                new(nameof(PivotRow.ValuePln)), new(nameof(PivotRow.WeightPct)), new(nameof(PivotRow.ResultPln)), new(nameof(PivotRow.ResultPct)),
                new(nameof(PivotRow.DayChangePct)),
            ],
            MaxRowGroups = 15,
            SortBy = new(nameof(PivotRow.ValuePln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-realized-year-account",
            Name = "Sprzedaże: Rok i konto (przychód, koszt, wynik)",
            Dataset = PivotDataset.Realized,
            Rows = [nameof(PivotRow.Year), nameof(PivotRow.Account)],
            Measures = [new(nameof(PivotRow.GrossPln)), new(nameof(PivotRow.CostPln)), new(nameof(PivotRow.ResultPln)), new(nameof(PivotRow.ResultPct))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-realized-symbol-year",
            Name = "Sprzedaże: Walor × Rok",
            Dataset = PivotDataset.Realized,
            Rows = [nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.ResultPln))],
            SortBy = new(nameof(PivotRow.ResultPln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-realized-gain-loss",
            Name = "Sprzedaże: Zyski i straty wg klasy aktywów",
            Dataset = PivotDataset.Realized,
            Rows = [nameof(PivotRow.ResultSide), nameof(PivotRow.AssetClass)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.ResultPln)), new(nameof(PivotRow.Count))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-tx-account-year",
            Name = "Operacje: Konto i rodzaj × Rok",
            Dataset = PivotDataset.Transactions,
            Rows = [nameof(PivotRow.Account), nameof(PivotRow.Type)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.AmountPln)), new(nameof(PivotRow.FeePln)), new(nameof(PivotRow.Count))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-tx-deposits",
            Name = "Operacje: Wpłaty i wypłaty wg roku",
            Dataset = PivotDataset.Transactions,
            Rows = [nameof(PivotRow.Account)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.NetPln))],
            Filters = new(StringComparer.Ordinal)
            {
                [nameof(PivotRow.Type)] = [TransactionType.Deposit.DisplayName(), TransactionType.Withdrawal.DisplayName()],
            },
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-tx-fees",
            Name = "Operacje: Prowizje od kupna i sprzedaży",
            Dataset = PivotDataset.Transactions,
            Rows = [nameof(PivotRow.Account)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.AmountPln)), new(nameof(PivotRow.FeePln)), new(nameof(PivotRow.FeePct))],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = [.. Purchases] },
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-tx-trades-symbol",
            Name = "Operacje: Kupno i sprzedaż wg waloru",
            Dataset = PivotDataset.Transactions,
            Rows = [nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.Type)],
            Measures = [new(nameof(PivotRow.AmountPln)), new(nameof(PivotRow.Quantity))],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = [.. Purchases] },
            MaxRowGroups = 25,
            SortBy = new(nameof(PivotRow.AmountPln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-income-year-symbol",
            Name = "Dywidendy i odsetki: Walor × Rok",
            Dataset = PivotDataset.Income,
            Rows = [nameof(PivotRow.Type), nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.NetPln)), new(nameof(PivotRow.TaxPln))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-income-country-tax",
            Name = "Dywidendy i odsetki: Kraj × Rok z podatkiem",
            Dataset = PivotDataset.Income,
            Rows = [nameof(PivotRow.Country), nameof(PivotRow.Symbol)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.GrossPln)), new(nameof(PivotRow.TaxPln)), new(nameof(PivotRow.TaxPct))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-income-seasonality",
            Name = "Dywidendy i odsetki: Miesiąc roku × Rok (sezonowość)",
            Dataset = PivotDataset.Income,
            Rows = [nameof(PivotRow.MonthOfYear)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.NetPln))],
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-expenses-category-month",
            Name = "Wydatki: Kategoria × Miesiąc",
            Dataset = PivotDataset.Expenses,
            Rows = [nameof(PivotRow.CategoryGroup), nameof(PivotRow.Category)],
            Columns = [nameof(PivotRow.Month)],
            Measures = [new(nameof(PivotRow.ExpensePln))],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = [.. Spending] },
            MaxColumnGroups = 12,
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-expenses-group-year",
            Name = "Wydatki: Grupa i kategoria × Rok",
            Dataset = PivotDataset.Expenses,
            Rows = [nameof(PivotRow.CategoryGroup), nameof(PivotRow.Category)],
            Columns = [nameof(PivotRow.Year)],
            Measures = [new(nameof(PivotRow.ExpensePln))],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = [.. Spending] },
            SortBy = new(nameof(PivotRow.ExpensePln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-expenses-share",
            Name = "Wydatki: Struktura (udział kategorii)",
            Dataset = PivotDataset.Expenses,
            Rows = [nameof(PivotRow.CategoryGroup), nameof(PivotRow.Category)],
            Measures = [new(nameof(PivotRow.ExpensePln)), new(nameof(PivotRow.ExpenseSharePct)), new(nameof(PivotRow.Count))],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = [.. Spending] },
            SortBy = new(nameof(PivotRow.ExpensePln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-expenses-counterparty",
            Name = "Wydatki: Najwięksi kontrahenci",
            Dataset = PivotDataset.Expenses,
            Rows = [nameof(PivotRow.Counterparty)],
            Measures =
            [
                new(nameof(PivotRow.ExpensePln)), new(nameof(PivotRow.Count)), new(nameof(PivotRow.ExpensePln), PivotAggregateKind.Average),
            ],
            Filters = new(StringComparer.Ordinal) { [nameof(PivotRow.Type)] = [.. Spending] },
            MaxRowGroups = 25,
            SortBy = new(nameof(PivotRow.ExpensePln)),
            IsBuiltIn = true,
        },
        new()
        {
            Id = "builtin-expenses-balance",
            Name = "Wydatki i wpływy: Bilans miesięczny",
            Dataset = PivotDataset.Expenses,
            Rows = [nameof(PivotRow.Year), nameof(PivotRow.Month)],
            Measures = [new(nameof(PivotRow.IncomePln)), new(nameof(PivotRow.ExpensePln)), new(nameof(PivotRow.AmountPln))],
            Filters = new(StringComparer.Ordinal)
            {
                [nameof(PivotRow.Type)] = [BankTransactionKind.Expense.DisplayName(), BankTransactionKind.Income.DisplayName()],
            },
            IsBuiltIn = true,
        },
    ];

    public static PivotProfile DefaultFor(PivotDataset dataset) =>
        (BuiltInProfiles.FirstOrDefault(p => p.Dataset == dataset) ?? BuiltInProfiles[0]).Duplicate();

    /// <summary>Czyści profil po odczycie lub zmianie źródła: zostawia tylko poprawne pola i gwarantuje co najmniej jedną miarę.</summary>
    public static PivotProfile Sanitize(PivotProfile profile)
    {
        var dataset = FieldsByDataset.ContainsKey(profile.Dataset) ? profile.Dataset : PivotDataset.Holdings;
        var fields = FieldIndex[dataset];
        bool IsDimension(string property) => fields.TryGetValue(property, out var field) && !field.IsMeasure;
        var rows = profile.Rows.Where(IsDimension).Distinct(StringComparer.Ordinal).ToList();
        var cols = profile.Columns.Where(c => IsDimension(c) && !rows.Contains(c, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
        var measures = profile.Measures.Where(m => fields.TryGetValue(m.Field, out var field) && field.IsMeasure).ToList();
        if (measures.Count == 0)
        {
            var first = Measures(dataset)[0];
            measures.Add(new(first.Property, first.DefaultAggregate));
        }

        if (rows.Count == 0 && cols.Count == 0)
        {
            rows.Add(Dimensions(dataset)[0].Property);
        }

        var filters = profile.Filters
            .Where(kv => IsDimension(kv.Key) && kv.Value.Count > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value.Distinct(StringComparer.CurrentCulture).ToList(), StringComparer.Ordinal);

        return profile with
        {
            Dataset = dataset,
            Name = string.IsNullOrWhiteSpace(profile.Name) ? "Własny widok" : profile.Name.Trim(),
            Rows = rows,
            Columns = cols,
            Measures = measures,
            Filters = filters,
            SortBy = profile.SortBy is { } sort && measures.Contains(sort) ? sort : null,
        };
    }

    /// <summary>Odczyt wymiaru po nazwie pola - wybrany raz na wyliczenie, nie przy każdym rekordzie.</summary>
    public static Func<PivotRow, string> DimensionAccessor(string property) => property switch
    {
        nameof(PivotRow.Account) => static r => r.Account,
        nameof(PivotRow.Institution) => static r => r.Institution,
        nameof(PivotRow.Wrapper) => static r => r.Wrapper,
        nameof(PivotRow.AssetClass) => static r => r.AssetClass,
        nameof(PivotRow.Sector) => static r => r.Sector,
        nameof(PivotRow.Country) => static r => r.Country,
        nameof(PivotRow.Currency) => static r => r.Currency,
        nameof(PivotRow.Symbol) => static r => r.Symbol,
        nameof(PivotRow.Name) => static r => r.Name,
        nameof(PivotRow.Year) => static r => r.Year,
        nameof(PivotRow.Quarter) => static r => r.Quarter,
        nameof(PivotRow.Month) => static r => r.Month,
        nameof(PivotRow.MonthOfYear) => static r => r.MonthOfYear,
        nameof(PivotRow.Type) => static r => r.Type,
        nameof(PivotRow.CategoryGroup) => static r => r.CategoryGroup,
        nameof(PivotRow.Category) => static r => r.Category,
        nameof(PivotRow.Counterparty) => static r => r.Counterparty,
        nameof(PivotRow.ResultSide) => static r => r.ResultSide,
        nameof(PivotRow.HoldingPeriod) => static r => r.HoldingPeriod,
        _ => static _ => "—",
    };

    /// <summary>Odczyt miary po nazwie pola - jak <see cref="DimensionAccessor"/>.</summary>
    public static Func<PivotRow, decimal> MeasureAccessor(string property) => property switch
    {
        nameof(PivotRow.ValuePln) => static r => r.ValuePln,
        nameof(PivotRow.ValueOrig) => static r => r.ValueOrig,
        nameof(PivotRow.CostPln) => static r => r.CostPln,
        nameof(PivotRow.CostOrig) => static r => r.CostOrig,
        nameof(PivotRow.ResultPln) => static r => r.ResultPln,
        nameof(PivotRow.ResultOrig) => static r => r.ResultOrig,
        nameof(PivotRow.ResultPct) => static r => r.ResultPct,
        nameof(PivotRow.ResultOrigPct) => static r => r.ResultOrigPct,
        nameof(PivotRow.DayChangePln) => static r => r.DayChangePln,
        nameof(PivotRow.DayChangePct) => static r => r.DayChangePct,
        nameof(PivotRow.WeightPct) => static r => r.WeightPct,
        nameof(PivotRow.Quantity) => static r => r.Quantity,
        nameof(PivotRow.AmountPln) => static r => r.AmountPln,
        nameof(PivotRow.AmountOrig) => static r => r.AmountOrig,
        nameof(PivotRow.GrossPln) => static r => r.GrossPln,
        nameof(PivotRow.GrossOrig) => static r => r.GrossOrig,
        nameof(PivotRow.FeePln) => static r => r.FeePln,
        nameof(PivotRow.FeeOrig) => static r => r.FeeOrig,
        nameof(PivotRow.TaxPln) => static r => r.TaxPln,
        nameof(PivotRow.TaxOrig) => static r => r.TaxOrig,
        nameof(PivotRow.NetPln) => static r => r.NetPln,
        nameof(PivotRow.NetOrig) => static r => r.NetOrig,
        nameof(PivotRow.ExpensePln) => static r => r.ExpensePln,
        nameof(PivotRow.IncomePln) => static r => r.IncomePln,
        nameof(PivotRow.TaxPct) => static r => r.TaxPct,
        nameof(PivotRow.FeePct) => static r => r.FeePct,
        nameof(PivotRow.ExpenseSharePct) => static r => r.ExpenseSharePct,
        nameof(PivotRow.Count) => static r => r.Count,
        _ => static _ => 0m,
    };

    public static string GetDimension(PivotRow row, string property) => DimensionAccessor(property)(row);

    public static decimal GetMeasure(PivotRow row, string property) => MeasureAccessor(property)(row);

    /// <summary>Czy pole jest wyrażone w walucie oryginalnej rekordu (nie w PLN).</summary>
    public static bool IsOriginalCurrencyField(string property) => property is
        nameof(PivotRow.ValueOrig) or nameof(PivotRow.CostOrig) or nameof(PivotRow.ResultOrig) or nameof(PivotRow.ResultOrigPct) or
        nameof(PivotRow.AmountOrig) or nameof(PivotRow.GrossOrig) or nameof(PivotRow.FeeOrig) or nameof(PivotRow.TaxOrig) or nameof(PivotRow.NetOrig);

    /// <summary>Wymiar czasu - limit grup zostawia wtedy najnowsze okresy, a nie największe grupy.</summary>
    public static bool IsChronological(string property) =>
        property is nameof(PivotRow.Year) or nameof(PivotRow.Quarter) or nameof(PivotRow.Month);

    /// <summary>Zwraca kod waluty, jeśli wszystkie wiersze w grupie są w tej samej walucie; w przeciwnym razie null (różne waluty).</summary>
    public static string? SingleCurrency(IReadOnlyList<PivotRow> rows)
    {
        string? first = null;
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.Currency) || r.Currency == "—")
            {
                continue;
            }

            if (first is null)
            {
                first = r.Currency;
            }
            else if (!string.Equals(first, r.Currency, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return first;
    }

    /// <summary>Filtruje wiersze źródłowe według filtrów wstępnych z profilu.</summary>
    public static List<PivotRow> ApplyFilters(IReadOnlyList<PivotRow> rows, PivotProfile profile)
    {
        var active = profile.Filters.Where(kv => kv.Value.Count > 0)
            .Select(kv => (Value: DimensionAccessor(kv.Key), Allowed: kv.Value.ToHashSet(StringComparer.CurrentCulture)))
            .ToList();
        if (active.Count == 0)
        {
            return rows.ToList();
        }

        var result = new List<PivotRow>(rows.Count);
        foreach (var row in rows)
        {
            var passes = true;
            foreach (var (value, allowed) in active)
            {
                if (!allowed.Contains(value(row)))
                {
                    passes = false;
                    break;
                }
            }

            if (passes)
            {
                result.Add(row);
            }
        }

        return result;
    }

    /// <summary>Jak <see cref="ComputeCell(IReadOnlyList{PivotRow}, PivotMeasureSpec, PivotTotals)"/>, z samą sumą wartości zbioru.</summary>
    public static decimal? ComputeCell(IReadOnlyList<PivotRow> cellRows, PivotMeasureSpec spec, decimal totalValuePln) =>
        ComputeCell(cellRows, spec, new PivotTotals(totalValuePln, 0m));

    /// <summary>
    /// Oblicza wartość komórki tabeli przestawnej dla zbioru wierszy: miary procentowe (Wynik %, Dziś %, Udział %, Podatek %, Prowizja %)
    /// to iloraz sum cząstkowych, a nie suma albo średnia procentów (Prowizja % - prowizje kupna i sprzedaży do kwot tych operacji).
    /// Dla miar w walucie oryginalnej zwraca null, gdy komórka łączy wiersze w różnych walutach (żeby nie sumować np. USD z PLN).
    /// </summary>
    public static decimal? ComputeCell(IReadOnlyList<PivotRow> cellRows, PivotMeasureSpec spec, PivotTotals totals)
    {
        if (cellRows.Count == 0)
        {
            return null;
        }

        if (spec.Aggregate != PivotAggregateKind.Count && IsOriginalCurrencyField(spec.Field) && SingleCurrency(cellRows) is null)
        {
            return null;
        }

        static decimal? Ratio(decimal part, decimal whole) => whole == 0m ? null : Math.Round(part / Math.Abs(whole) * 100m, 2);
        switch (spec.Field)
        {
            case nameof(PivotRow.ResultPct):
                return Ratio(cellRows.Sum(r => r.ResultPln), cellRows.Sum(r => r.CostPln));
            case nameof(PivotRow.ResultOrigPct):
                return Ratio(cellRows.Sum(r => r.ResultOrig), cellRows.Sum(r => r.CostOrig));
            case nameof(PivotRow.DayChangePct):
                var day = cellRows.Sum(r => r.DayChangePln);
                var previous = cellRows.Sum(r => r.ValuePln) - day;
                return previous == 0m ? null : Math.Round(day / previous * 100m, 2);
            case nameof(PivotRow.WeightPct):
                return totals.ValuePln == 0m ? null : Math.Round(cellRows.Sum(r => r.ValuePln) / totals.ValuePln * 100m, 2);
            case nameof(PivotRow.TaxPct):
                return Ratio(cellRows.Sum(r => r.TaxPln), cellRows.Sum(r => r.GrossPln));
            case nameof(PivotRow.FeePct):
                return Ratio(cellRows.Sum(r => r.TradeFeePln), cellRows.Sum(r => r.TradeAmountPln));
            case nameof(PivotRow.ExpenseSharePct):
                return totals.ExpensePln == 0m ? null : Math.Round(cellRows.Sum(r => r.ExpensePln) / totals.ExpensePln * 100m, 2);
        }

        var value = MeasureAccessor(spec.Field);
        return spec.Aggregate switch
        {
            PivotAggregateKind.Count => cellRows.Count,
            PivotAggregateKind.Average => Math.Round(cellRows.Average(value), 2),
            PivotAggregateKind.Min => cellRows.Min(value),
            PivotAggregateKind.Max => cellRows.Max(value),
            _ => MoneyMath.Round2(cellRows.Sum(value)),
        };
    }

    /// <summary>Etykieta grupy zbiorczej („reszta” ponad limit wierszy albo kolumn) - ta sama na ekranie i w eksporcie.</summary>
    public const string OthersLabel = "Pozostałe";

    /// <summary>Etykieta reszty przy wymiarze czasu: okresy starsze niż pokazane.</summary>
    public const string EarlierLabel = "Wcześniejsze";

    /// <summary>
    /// Najwyżej tyle kolumn (liści) ma tabela, także bez limitu z profilu - wymiar o setkach wartości w kolumnach (kontrahent, walor) dałby
    /// tabelę nie do przejrzenia i nie do narysowania; nadmiar trafia do kolumny reszty.
    /// </summary>
    public const int HardMaxColumns = 60;

    private const char KeySeparator = '\u001f';

    /// <summary>
    /// Wylicza tabelę przestawną: kolumny (przy kilku wymiarach kolumn - z sumami częściowymi grup), drzewo wierszy z sumami częściowymi
    /// na każdym poziomie i wiersz sum. Każda komórka - także procentowa i w walucie oryginalnej - powstaje z rekordów tej komórki
    /// (<see cref="ComputeCell(IReadOnlyList{PivotRow}, PivotMeasureSpec, PivotTotals)"/>), więc ekran i eksport pokazują to samo.
    /// Limit grup zostawia grupy o największej wartości pierwszej miary - tej, którą dla grupy pokaże tabela (moduł wartości komórki),
    /// a przy wymiarze czasu najnowsze okresy w całości; reszta idzie razem („Wcześniejsze” - na początku osi czasu). W wierszach limit
    /// działa na każdym poziomie osobno. Rodzeństwo jest ułożone po nazwie albo po wybranej mierze z sumy wiersza.
    /// </summary>
    public static PivotGrid BuildGrid(PivotProfile profile, IReadOnlyList<PivotRow> filteredRows)
    {
        var clean = Sanitize(profile);
        var totals = PivotTotals.Of(filteredRows);
        var measures = clean.Measures;
        var measureDefs = measures.Select(m => FindField(clean.Dataset, m.Field)!).ToList();
        var labels = StringComparer.CurrentCulture;

        List<PivotRow> RowsOf(List<int> records)
        {
            var rows = new List<PivotRow>(records.Count);
            foreach (var record in records)
            {
                rows.Add(filteredRows[record]);
            }

            return rows;
        }

        // Ranking do limitu grup: moduł pierwszej miary policzonej dla grupy tak jak komórka tabeli (iloraz przy procentach, średnia przy
        // średniej) - suma pól pojedynczych rekordów wybierałaby przy takich miarach grupy o największej liczbie rekordów.
        decimal Rank(List<int> records) => Math.Abs(ComputeCell(RowsOf(records), measures[0], totals) ?? 0m);

        // --- Kolumny: liście z wartości wymiarów kolumn, sumy częściowe grup i reszta; każdy rekord dostaje indeks kolumny swojego liścia.
        var columns = new List<PivotColumn>();
        var columnOf = new int[filteredRows.Count];
        int[][] subtotalsOf = [];
        var hiddenColumns = 0;
        if (clean.Columns.Count > 0)
        {
            var accessors = clean.Columns.Select(DimensionAccessor).ToArray();
            var depth = accessors.Length;
            var groups = new Dictionary<string, (string[] Keys, List<int> Records)>(StringComparer.Ordinal);
            for (var i = 0; i < filteredRows.Count; i++)
            {
                var keys = new string[depth];
                for (var d = 0; d < depth; d++)
                {
                    keys[d] = accessors[d](filteredRows[i]);
                }

                var key = string.Join(KeySeparator, keys);
                if (!groups.TryGetValue(key, out var group))
                {
                    groups[key] = group = (keys, []);
                }

                group.Records.Add(i);
            }

            var kept = groups.Values.ToList();
            var all = kept.Count;
            var userLimit = clean.MaxColumnGroups is > 0 and var chosen ? chosen : (int?)null;
            var restIsEarlier = false;
            if (IsChronological(clean.Columns[0]))
            {
                // Najnowsze okresy w całości: kolumny jednego okresu zostają razem. Limit z profilu liczy okresy, twardy limit - kolumny.
                var periods = kept.GroupBy(g => g.Keys[0], StringComparer.Ordinal)
                    .OrderByDescending(p => p.Key, StringComparer.Ordinal).Select(p => p.ToList()).ToList();
                var allowed = periods.Take(userLimit ?? periods.Count).ToList();
                var taken = new List<(string[] Keys, List<int> Records)>();
                foreach (var period in allowed)
                {
                    if (taken.Count > 0 && taken.Count + period.Count > HardMaxColumns)
                    {
                        break;
                    }

                    taken.AddRange(period);
                }

                restIsEarlier = true;
                if (taken.Count > HardMaxColumns)
                {
                    // Sam najnowszy okres ma za dużo kolumn - zostają największe, a reszta nie jest już tylko „wcześniejsza”.
                    taken = taken.OrderByDescending(g => Rank(g.Records)).Take(HardMaxColumns).ToList();
                    restIsEarlier = false;
                }

                hiddenColumns = allowed.Sum(p => p.Count) - taken.Count;
                kept = taken;
            }
            else
            {
                var limit = Math.Min(userLimit ?? HardMaxColumns, HardMaxColumns);
                if (kept.Count > limit)
                {
                    hiddenColumns = userLimit is <= HardMaxColumns ? 0 : kept.Count - limit;
                    kept = kept.OrderByDescending(g => Rank(g.Records)).Take(limit).ToList();
                }
            }

            PivotColumn? rest = null;
            if (kept.Count < all)
            {
                var keys = new string[depth];
                Array.Fill(keys, string.Empty);
                keys[0] = RestLabel(restIsEarlier, kept.Select(g => g.Keys[0]));
                rest = new PivotColumn(keys, IsRest: true);
            }

            if (rest is not null && restIsEarlier)
            {
                columns.Add(rest); // starsze okresy stoją przed pokazanymi, nie po najnowszym
            }

            // Liście po kolei; gdy kończy się grupa wyższego poziomu o więcej niż jednej kolumnie, za nią staje jej suma częściowa.
            kept.Sort((a, b) => CompareKeys(a.Keys, b.Keys, labels));
            var leafColumn = new int[kept.Count];
            var leafSubtotals = new List<int>[kept.Count];
            var groupStart = new int[depth - 1];
            void CloseGroups(int fromLevel, int end)
            {
                for (var level = depth - 2; level >= fromLevel; level--)
                {
                    var first = groupStart[level];
                    if (end - first < 2)
                    {
                        continue;
                    }

                    var keys = new string[depth];
                    Array.Fill(keys, string.Empty);
                    Array.Copy(kept[first].Keys, keys, level + 1);
                    for (var leaf = first; leaf < end; leaf++)
                    {
                        leafSubtotals[leaf].Add(columns.Count);
                    }

                    columns.Add(new PivotColumn(keys, SubtotalLevel: level));
                }
            }

            for (var c = 0; c < kept.Count; c++)
            {
                if (c > 0)
                {
                    var changed = 0;
                    while (changed < depth - 1 && string.Equals(kept[c].Keys[changed], kept[c - 1].Keys[changed], StringComparison.Ordinal))
                    {
                        changed++;
                    }

                    if (changed < depth - 1)
                    {
                        CloseGroups(changed, c);
                        Array.Fill(groupStart, c, changed, depth - 1 - changed);
                    }
                }

                leafSubtotals[c] = [];
                leafColumn[c] = columns.Count;
                columns.Add(new PivotColumn(kept[c].Keys));
            }

            CloseGroups(0, kept.Count);
            if (rest is not null && !restIsEarlier)
            {
                columns.Add(rest);
            }

            // Rekordy grup spoza limitu należą do kolumny reszty; liść zna sumy częściowe, do których się wlicza.
            Array.Fill(columnOf, rest is null ? 0 : columns.IndexOf(rest));
            subtotalsOf = new int[columns.Count][];
            Array.Fill(subtotalsOf, []);
            for (var c = 0; c < kept.Count; c++)
            {
                subtotalsOf[leafColumn[c]] = [.. leafSubtotals[c]];
                foreach (var record in kept[c].Records)
                {
                    columnOf[record] = leafColumn[c];
                }
            }
        }

        var measureCount = measures.Count;
        var totalOffset = columns.Count * measureCount;

        PivotCell Cell(List<PivotRow> rows, int measure)
        {
            if (rows.Count == 0)
            {
                return default;
            }

            var spec = measures[measure];
            if (measureDefs[measure].IsOriginalCurrency && spec.Aggregate != PivotAggregateKind.Count)
            {
                return SingleCurrency(rows) is { } currency
                    ? new PivotCell(ComputeCell(rows, spec, totals), currency)
                    : new PivotCell(null, null, MixedCurrencies: true);
            }

            return new PivotCell(ComputeCell(rows, spec, totals));
        }

        PivotCell[] Cells(List<int> records)
        {
            var cells = new PivotCell[totalOffset + measureCount];
            var all = new List<PivotRow>(records.Count);
            var buckets = columns.Count > 0 ? new List<PivotRow>?[columns.Count] : null;
            foreach (var record in records)
            {
                var row = filteredRows[record];
                all.Add(row);
                if (buckets is not null)
                {
                    var column = columnOf[record];
                    (buckets[column] ??= []).Add(row);
                    foreach (var subtotal in subtotalsOf[column])
                    {
                        (buckets[subtotal] ??= []).Add(row);
                    }
                }
            }

            for (var m = 0; m < measureCount; m++)
            {
                cells[totalOffset + m] = Cell(all, m);
                for (var c = 0; buckets is not null && c < buckets.Length; c++)
                {
                    if (buckets[c] is { } bucket)
                    {
                        cells[c * measureCount + m] = Cell(bucket, m);
                    }
                }
            }

            return cells;
        }

        // --- Wiersze: drzewo po kolejnych wymiarach wierszy, z sumami częściowymi w węzłach.
        var rowAccessors = clean.Rows.Select(DimensionAccessor).ToArray();
        var sortIndex = clean.SortBy is { } sortBy ? measures.IndexOf(sortBy) : -1;
        var sortCell = sortIndex >= 0 ? totalOffset + sortIndex : (int?)null;

        List<PivotGridRow> Level(int level, List<int> records, string parentPath)
        {
            var accessor = rowAccessors[level];
            var groups = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            foreach (var record in records)
            {
                var label = accessor(filteredRows[record]);
                if (!groups.TryGetValue(label, out var group))
                {
                    groups[label] = group = [];
                }

                group.Add(record);
            }

            var kept = groups.Select(g => (Label: g.Key, Records: g.Value)).ToList();
            List<int>? rest = null;
            var chronological = IsChronological(clean.Rows[level]);
            if (clean.MaxRowGroups is > 0 and var limit && kept.Count > limit)
            {
                var ordered = (chronological
                        ? kept.OrderByDescending(g => g.Label, StringComparer.Ordinal)
                        : kept.OrderByDescending(g => Rank(g.Records)))
                    .ToList();
                kept = ordered.Take(limit).ToList();
                rest = ordered.Skip(limit).SelectMany(g => g.Records).ToList();
            }

            // Wiersz jednego waloru (wymiar „Walor” albo „Nazwa”) niesie jego identyfikator - tabela robi z nazwy odnośnik.
            var linkable = clean.Rows[level] is nameof(PivotRow.Symbol) or nameof(PivotRow.Name);
            Guid? InstrumentOf(List<int> groupRecords)
            {
                var first = filteredRows[groupRecords[0]].InstrumentId;
                return linkable && first is not null && groupRecords.TrueForAll(r => filteredRows[r].InstrumentId == first) ? first : null;
            }

            var rows = new List<PivotGridRow>(kept.Count + 1);
            foreach (var (label, groupRecords) in kept)
            {
                var path = parentPath.Length == 0 ? label : $"{parentPath}{KeySeparator}{label}";
                rows.Add(new PivotGridRow
                {
                    Label = label,
                    Level = level,
                    Path = path,
                    Cells = Cells(groupRecords),
                    Children = level + 1 < rowAccessors.Length ? Level(level + 1, groupRecords, path) : [],
                    RecordCount = groupRecords.Count,
                    InstrumentId = InstrumentOf(groupRecords),
                });
            }

            rows.Sort((a, b) => sortCell is { } cell ? CompareValues(a, b, cell, clean.SortDescending, labels) : labels.Compare(a.Label, b.Label));
            if (rest is not null)
            {
                // Reszta nie rozwija się - to suma grup, których tabela nie pokazuje. Stoi na końcu, a starsze okresy przy układzie
                // po nazwie (czyli po czasie) - na początku.
                var restRow = new PivotGridRow
                {
                    Label = RestLabel(chronological, kept.Select(g => g.Label)),
                    Level = level,
                    Path = $"{parentPath}{KeySeparator}\u0001",
                    Cells = Cells(rest),
                    IsRest = true,
                    RecordCount = rest.Count,
                };
                rows.Insert(chronological && sortCell is null ? 0 : rows.Count, restRow);
            }

            return rows;
        }

        var everything = Enumerable.Range(0, filteredRows.Count).ToList();
        var gridRows = filteredRows.Count == 0 ? []
            : rowAccessors.Length == 0 ? [new PivotGridRow { Label = "Wszystkie", Level = 0, Path = "Wszystkie", Cells = Cells(everything), RecordCount = everything.Count }]
            : Level(0, everything, string.Empty);

        return new PivotGrid(
            clean,
            clean.Rows.Select(r => FindField(clean.Dataset, r)!).ToList(),
            clean.Columns.Select(c => FindField(clean.Dataset, c)!).ToList(),
            measureDefs,
            columns,
            HasTotalColumn: columns.Count == 0 || clean.ShowRowTotals,
            gridRows,
            Totals: clean.ShowColumnTotals && filteredRows.Count > 0 ? Cells(everything) : null,
            filteredRows.Count,
            hiddenColumns);
    }

    /// <summary>Etykieta reszty: przy czasie „Wcześniejsze”, inaczej „Pozostałe” - z dopiskiem, gdy tak nazywa się pokazana grupa.</summary>
    private static string RestLabel(bool chronological, IEnumerable<string> shownLabels) =>
        chronological ? EarlierLabel
        : shownLabels.Contains(OthersLabel, StringComparer.CurrentCulture) ? $"{OthersLabel} (reszta)"
        : OthersLabel;

    private static int CompareKeys(string[] a, string[] b, StringComparer comparer)
    {
        for (var i = 0; i < a.Length; i++)
        {
            var result = comparer.Compare(a[i], b[i]);
            if (result != 0)
            {
                return result;
            }
        }

        return 0;
    }

    /// <summary>Kolejność po wartości komórki: wiersze bez wartości na końcu, równe - po nazwie.</summary>
    private static int CompareValues(PivotGridRow a, PivotGridRow b, int cell, bool descending, StringComparer labels)
    {
        var (x, y) = (a.Cells[cell].Value, b.Cells[cell].Value);
        if (x is null || y is null)
        {
            return x is null && y is null ? labels.Compare(a.Label, b.Label) : x is null ? 1 : -1;
        }

        var result = descending ? y.Value.CompareTo(x.Value) : x.Value.CompareTo(y.Value);
        return result != 0 ? result : labels.Compare(a.Label, b.Label);
    }

    /// <summary>
    /// Spłaszcza wyliczoną tabelę do eksportu Excela: wiersze najniższego poziomu (klucze kolejnych wymiarów), wartości kolumn i sum
    /// oraz dane źródłowe. To samo wyliczenie co na ekranie (<see cref="BuildGrid"/>); kolumn sum częściowych grup arkusz nie zawiera.
    /// </summary>
    public static PivotExportModel BuildExport(PivotProfile profile, IReadOnlyList<PivotRow> filteredRows)
    {
        var grid = BuildGrid(profile, filteredRows);
        var clean = grid.Profile;
        var measureCount = grid.MeasureDefs.Count;
        // Kolumny arkusza: liście i reszta, na końcu suma wiersza (bez wymiarów kolumn - jedyna kolumna).
        var exported = Enumerable.Range(0, grid.Columns.Count).Where(c => !grid.Columns[c].IsSubtotal).ToList();
        List<decimal?> Values(IReadOnlyList<PivotCell> cells)
        {
            var values = new List<decimal?>((exported.Count + 1) * measureCount);
            foreach (var column in exported)
            {
                for (var m = 0; m < measureCount; m++)
                {
                    values.Add(cells[column * measureCount + m].Value);
                }
            }

            for (var m = 0; grid.HasTotalColumn && m < measureCount; m++)
            {
                values.Add(cells[grid.TotalOffset + m].Value);
            }

            return values;
        }

        var columnLabels = exported.Select(c => grid.Columns[c].Label).ToList();
        if (grid.HasTotalColumn)
        {
            columnLabels.Add("Razem");
        }

        var depth = Math.Max(1, grid.RowFields.Count);
        var exportRows = new List<PivotExportRow>();
        void Flatten(IReadOnlyList<PivotGridRow> rows, List<string> path)
        {
            foreach (var row in rows)
            {
                path.Add(row.Label);
                if (row.Children.Count > 0)
                {
                    Flatten(row.Children, path);
                }
                else
                {
                    var keys = path.Concat(Enumerable.Repeat(string.Empty, depth - path.Count)).ToList();
                    exportRows.Add(new PivotExportRow(keys, Values(row.Cells)));
                }

                path.RemoveAt(path.Count - 1);
            }
        }

        Flatten(grid.Rows, []);
        if (grid.Totals is { } totals)
        {
            var keys = Enumerable.Repeat(string.Empty, depth).ToList();
            keys[0] = "Razem";
            exportRows.Add(new PivotExportRow(keys, Values(totals), IsTotal: true));
        }

        var rowHeaders = grid.RowFields.Count == 0 ? ["Zakres"] : grid.RowFields.Select(f => f.Title).ToList();
        return new PivotExportModel(clean.Name, DatasetName(clean.Dataset), rowHeaders, columnLabels, clean.Measures, grid.MeasureDefs,
            exportRows, Fields(clean.Dataset), filteredRows);
    }

    /// <summary>Nagłówek miary: nazwa pola, a przy funkcji innej niż suma (i poza miarami ważonymi) także nazwa funkcji.</summary>
    public static string MeasureTitle(PivotMeasureSpec spec, PivotFieldDef def) =>
        def.IsWeightedRatio || spec.Aggregate == PivotAggregateKind.Sum ? def.Title : $"{def.Title} ({AggregateName(spec.Aggregate)})";

    public static string QuarterOf(int year, int month) => $"{year}-Q{((month - 1) / 3) + 1}";
    public static string MonthOf(int year, int month) => string.Create(CultureInfo.InvariantCulture, $"{year:0000}-{month:00}");

    private static readonly CultureInfo Polish = CultureInfo.GetCultureInfo("pl-PL");

    /// <summary>Miesiąc bez roku z numerem na początku („03 marzec”) - numer układa miesiące po kolei.</summary>
    public static string MonthOfYear(int month) => string.Create(CultureInfo.InvariantCulture, $"{month:00} {Polish.DateTimeFormat.GetMonthName(month)}");

    /// <summary>Wartość wymiaru „Wynik sprzedaży” dla sprzedaży bez znanego kosztu albo kursu - przychód jest, wyniku nie da się policzyć.</summary>
    public const string IncompleteLabel = "Niepełne dane";

    /// <summary>Znak wyniku do wymiaru „Wynik pozycji” / „Wynik sprzedaży”.</summary>
    public static string ResultSideOf(decimal result) => result > 0m ? "Zysk" : result < 0m ? "Strata" : "Bez zmian";

    /// <summary>Wartość wymiaru „Instytucja” rachunku - ta sama we wszystkich źródłach (także w źródle sprzedaży modułu Plus).</summary>
    public static string InstitutionOf(BrokerAccount account) =>
        string.IsNullOrWhiteSpace(account.InstitutionDisplayName) ? "Inna" : account.InstitutionDisplayName;

    /// <summary>Wartość wymiaru „Kraj”: polska nazwa z kodu albo nazwy kraju, nierozpoznany tekst bez zmian, pusty - „Nieustalony”.</summary>
    public static string CountryOf(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Nieustalony";
        }

        var iso = Countries.ToIso(raw);
        return iso is not null ? Countries.PolishName(iso) : raw.Trim();
    }

    /// <summary>Okres posiadania w przedziałach; numer na początku układa je od najkrótszego.</summary>
    public static string HoldingPeriodOf(DateTime? bought, DateTime sold)
    {
        if (bought is not { } from)
        {
            return "5. nieznany";
        }

        var days = (sold.Date - from.Date).TotalDays;
        return days < 365 ? "1. do roku" : days < 3 * 365.25 ? "2. od roku do 3 lat" : days < 5 * 365.25 ? "3. od 3 do 5 lat" : "4. ponad 5 lat";
    }
}
