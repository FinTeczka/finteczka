using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Services;

/// <summary>Wiersz podglądu pliku kursów: wiersz pliku z dopasowanym walorem (null - bez dopasowania) albo opisem problemu.</summary>
public sealed record PriceFileLine(int Line, DateOnly? Date, string Key, decimal? Price, string? Currency, Guid? InstrumentId, string? Symbol, string? Problem)
{
    public bool Ready => Problem is null && InstrumentId is not null && Date is not null && Price is > 0;
}

/// <summary>Podgląd pliku kursów: wiersze z dopasowaniem; do zapisu - <see cref="PriceFileLine.Ready"/>.</summary>
public sealed record PriceFilePreview(IReadOnlyList<PriceFileLine> Lines)
{
    public int ReadyCount => Lines.Count(l => l.Ready);
}

/// <summary>
/// Kursy z pliku: CSV albo arkusz z kolumnami dzień; symbol albo ISIN; kurs; waluta - podgląd z dopasowaniem
/// walorów widocznych dla użytkownika, potem zapis jak przy kursie wpisanym ręcznie (<see cref="OwnPriceService.SaveDaysAsync"/>). Dopasowanie:
/// ISIN, symbol notowań (np. CDR.WA), symbol; gdy pasuje kilka notowań - to w walucie z pliku, potem walor z operacji użytkownika. Waluta pliku
/// inna niż waluta waloru - bez przeliczania, wiersz do poprawienia.
/// </summary>
public sealed partial class PriceFileService(IPriceFileReader reader, IInstrumentRepository instruments, ITransactionRepository transactions,
    OwnPriceService ownPrices, IAppClock clock)
{
    public async Task<PriceFilePreview> PreviewAsync(Guid userId, byte[] content, CancellationToken ct = default)
    {
        var rows = reader.Read(content);
        var visible = (await instruments.GetAllAsync(ct)).Where(i => i.IsVisibleTo(userId) && i.Type != InstrumentType.TreasuryBond).ToList();
        var used = (await transactions.GetInstrumentIdsInUseAsync(userId, ct)).ToHashSet();
        var today = clock.Today;
        return new PriceFilePreview(rows.Select(row =>
        {
            if (row.Problem is not null)
            {
                return new PriceFileLine(row.Line, row.Date, row.Key, row.Price, row.Currency, null, null, row.Problem);
            }

            var (instrument, problem) = Match(visible, used, row.Key, row.Currency);
            problem ??= row.Date > today ? "Dzień w przyszłości - kurs można wpisać najwyżej na dzisiaj." : null;
            return new PriceFileLine(row.Line, row.Date, row.Key, row.Price, row.Currency, instrument?.Id, instrument?.Symbol, problem);
        }).ToList());
    }

    /// <summary>Zapis wierszy gotowych do zapisu (ten sam walor i dzień kilka razy - ostatni); wynik - liczba zapisanych kursów.</summary>
    public async Task<int> ApplyAsync(Guid userId, PriceFilePreview preview, CancellationToken ct = default)
    {
        var days = new Dictionary<DateOnly, IReadOnlyDictionary<Guid, decimal>>();
        foreach (var day in preview.Lines.Where(l => l.Ready).GroupBy(l => l.Date!.Value))
        {
            var closes = new Dictionary<Guid, decimal>();
            foreach (var line in day)
            {
                closes[line.InstrumentId!.Value] = line.Price!.Value;
            }

            days[day.Key] = closes;
        }

        return await ownPrices.SaveDaysAsync(userId, days, ct); // wszystkie dni jednym zapisem własnych kursów
    }

    private static (Instrument? Instrument, string? Problem) Match(IReadOnlyList<Instrument> visible, HashSet<Guid> used, string key, string? currency)
    {
        var text = key.Trim().ToUpperInvariant();
        var candidates = Isin().IsMatch(text)
            ? visible.Where(i => string.Equals(i.Isin, text, StringComparison.OrdinalIgnoreCase)).ToList()
            : visible.Where(i => string.Equals(i.QuoteSymbol, text, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } byQuote
                ? byQuote
                : visible.Where(i => string.Equals(i.Symbol, text, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0)
        {
            return (null, $"Nie ma waloru „{key}” - dodaj go w Instrumentach albo wpisz ISIN.");
        }

        if (currency is not null)
        {
            var inCurrency = candidates.Where(i => Currencies.Normalize(i.Currency) == Currencies.Normalize(currency)).ToList();
            if (inCurrency.Count == 0)
            {
                return (null, $"Waluta pliku {currency}, a walor „{key}” jest notowany w {string.Join(", ", candidates.Select(i => i.Currency).Distinct())}.");
            }

            candidates = inCurrency;
        }

        if (candidates.Count > 1 && candidates.Where(i => used.Contains(i.Id)).ToList() is { Count: 1 } mine)
        {
            candidates = mine;
        }

        return candidates.Count == 1
            ? (candidates[0], null)
            : (null, $"Kilka walorów pasuje do „{key}” - wpisz ISIN albo symbol notowań (np. CDR.WA) i walutę.");
    }

    [GeneratedRegex("^[A-Z]{2}[A-Z0-9]{9}[0-9]$")]
    private static partial Regex Isin();
}
