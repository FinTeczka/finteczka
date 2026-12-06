using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Services;

/// <summary>
/// Podpowiedzi szybkiej zmiany waloru na jego stronie (bez powrotu do listy „Instrumenty”). Od pierwszej litery - walory, których symbol
/// (także symbol notowań, np. „PKN.WA”) albo nazwa zaczyna się od wpisanego tekstu; od dwóch znaków także słowo w nazwie (np. „WIG” → „Beta
/// ETF WIG20TR”), od trzech - dowolny fragment symbolu, nazwy albo ISIN-u. Wielkość liter i polskie znaki bez znaczenia („z” znajdzie
/// „Żabkę”, „lodz” - „Łódzką”). Kolejność: symbol, nazwa, słowo w nazwie, fragment - w każdej grupie alfabetycznie po symbolu.
/// </summary>
public static class InstrumentQuickSearch
{
    /// <summary>Najwięcej podpowiedzi naraz - przy jednej literze to zwykle kilkadziesiąt walorów, a lista się przewija.</summary>
    public const int MaxResults = 100;

    private const CompareOptions Loose = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;

    /// <summary>Porównanie bez kultury polskiej - w niej „ż” i „ó” to osobne litery, a podpowiedzi mają je łączyć z „z” i „o”.</summary>
    private static readonly CompareInfo Comparer = CultureInfo.InvariantCulture.CompareInfo;

    private static readonly char[] WordSeparators = [' ', '-', '.', ',', '(', ')', '/', '&', '_'];

    public static IReadOnlyList<Instrument> Find(IEnumerable<Instrument> instruments, string? text)
    {
        var query = Fold(text?.Trim() ?? string.Empty);
        if (query.Length == 0)
        {
            return [];
        }

        return instruments
            .Select(i => (Instrument: i, Rank: Rank(i, query)))
            .Where(x => x.Rank >= 0)
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Instrument.Symbol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Instrument.Name, StringComparer.OrdinalIgnoreCase)
            .Take(MaxResults)
            .Select(x => x.Instrument)
            .ToList();
    }

    /// <summary>Grupa dopasowania (mniejsza - wyżej na liście); -1 - walor nie pasuje.</summary>
    private static int Rank(Instrument instrument, string query)
    {
        var name = Fold(instrument.Name);
        if (StartsWith(Fold(instrument.Symbol), query) || StartsWith(Fold(instrument.QuoteSymbol), query))
        {
            return 0;
        }

        if (StartsWith(name, query))
        {
            return 1;
        }

        if (query.Length >= 2 && name.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries).Any(word => StartsWith(word, query)))
        {
            return 2;
        }

        return query.Length >= 3 && (Contains(Fold(instrument.Symbol), query) || Contains(name, query) || Contains(Fold(instrument.QuoteSymbol), query)
                                     || Contains(instrument.Isin, query))
            ? 3
            : -1;
    }

    private static bool StartsWith(string? source, string prefix) => source is not null && Comparer.IsPrefix(source, prefix, Loose);

    private static bool Contains(string? source, string part) => source is not null && Comparer.IndexOf(source, part, Loose) >= 0;

    /// <summary>„Ł” nie rozkłada się na literę ze znakiem diakrytycznym (jak „ż” czy „ó”), więc zamieniana jest wprost.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    private static string? Fold(string? text) => text?.Replace('ł', 'l').Replace('Ł', 'L');
}
