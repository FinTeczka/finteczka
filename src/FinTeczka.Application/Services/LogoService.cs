using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Services;

/// <summary>
/// Automatyczne pobieranie ikon tickerów: kolejne źródła (logotypy giełdowe, favicona strony spółki),
/// a w ostateczności wygenerowany awatar z inicjałami.
/// </summary>
public sealed class LogoService(
    IMarketDataSource source,
    ILogoRepository logos,
    IInstrumentRepository instruments,
    IAppClock clock)
{
    private static readonly TimeSpan RetryGeneratedAfter = TimeSpan.FromDays(7);

    public Task<InstrumentLogo?> GetAsync(Guid instrumentId, CancellationToken ct = default) => logos.GetAsync(instrumentId, ct);

    /// <summary>Źródło logo waloru (np. „generated” - awatar z inicjałami); null - walor nie ma logo.</summary>
    public Task<string?> GetSourceAsync(Guid instrumentId, CancellationToken ct = default) => logos.GetSourceAsync(instrumentId, ct);

    /// <summary>Pobiera logo, jeśli go brak (lub jest tylko wygenerowane i minął czas ponowienia).</summary>
    public async Task<bool> EnsureLogoAsync(Instrument instrument, bool force = false, CancellationToken ct = default)
    {
        var current = force ? null : await logos.GetSourceAsync(instrument.Id, ct);
        if (current is not null && current != GeneratedLogoSource.SourceName)
        {
            return false;
        }

        // Opcja ma logo swojego waloru bazowego - źródła logo nie znają symboli opcji (bez zapytań).
        if (instrument.Type == InstrumentType.Option)
        {
            if (instrument.UnderlyingInstrumentId is not { } underlyingId || await logos.GetAsync(underlyingId, ct) is not { } underlying)
            {
                return false;
            }

            await logos.SaveAsync(new InstrumentLogo
            {
                InstrumentId = instrument.Id,
                ContentType = underlying.ContentType,
                Data = underlying.Data,
                Source = underlying.Source,
                FetchedAtUtc = clock.UtcNow,
                Origin = underlying.Origin,
            }, ct);
            return true;
        }

        if (current is not null && instrument.LogoCheckedAtUtc is { } checkedAt && clock.UtcNow - checkedAt < RetryGeneratedAfter)
        {
            return false;
        }

        // Kolejne źródła logo (ostatnie - awatar z inicjałami) przegląda źródło danych.
        if (await source.FindLogoAsync(instrument, ct) is { } result)
        {
            await logos.SaveAsync(new InstrumentLogo
            {
                InstrumentId = instrument.Id,
                ContentType = result.ContentType,
                Data = result.Data,
                Source = result.Source,
                FetchedAtUtc = clock.UtcNow,
                Origin = result.DataOrigin,
            }, ct);
            var foundAt = clock.UtcNow;
            instrument.LogoCheckedAtUtc = foundAt;
            await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [instrument.Id] = i => i.LogoCheckedAtUtc = foundAt }, ct);
            return true;
        }

        var checkedNow = clock.UtcNow;
        instrument.LogoCheckedAtUtc = checkedNow;
        await instruments.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [instrument.Id] = i => i.LogoCheckedAtUtc = checkedNow }, ct);
        return false;
    }

    /// <param name="onlyUnchecked">Tylko instrumenty, dla których jeszcze nigdy nie szukano ikony.</param>
    public async Task<int> EnsureMissingLogosAsync(int max = 50, bool onlyUnchecked = false, CancellationToken ct = default)
    {
        var all = await instruments.GetAllAsync(ct);
        var sources = await logos.GetSourcesAsync(ct);
        var count = 0;
        foreach (var instrument in all.Where(i => onlyUnchecked ? i.LogoCheckedAtUtc is null
                     : !sources.TryGetValue(i.Id, out var source) || source == GeneratedLogoSource.SourceName).Take(max))
        {
            if (await EnsureLogoAsync(instrument, ct: ct))
            {
                count++;
            }
        }

        return count;
    }
}

/// <summary>Ostatnie źródło: awatar SVG z inicjałami tickera w kolorze wyliczonym z symbolu.</summary>
public sealed class GeneratedLogoSource : ILogoSource
{
    public const string SourceName = "generated";

    private static readonly string[] Palette =
        ["#4f46e5", "#0891b2", "#059669", "#d97706", "#dc2626", "#7c3aed", "#db2777", "#2563eb", "#0d9488", "#ea580c"];

    public int Order => 1000;
    public string Name => SourceName;

    public Task<LogoResult?> TryFetchAsync(Instrument instrument, CancellationToken ct = default) =>
        Task.FromResult<LogoResult?>(new LogoResult(System.Text.Encoding.UTF8.GetBytes(Render(instrument)), "image/svg+xml", SourceName));

    public static string Render(Instrument instrument)
    {
        var text = Initials(instrument);
        var color = Palette[(int)(StableHash(instrument.Symbol) % (uint)Palette.Length)];
        var fontSize = text.Length > 3 ? 22 : text.Length == 3 ? 26 : 32;
        return $"""<svg xmlns="http://www.w3.org/2000/svg" width="64" height="64" viewBox="0 0 64 64"><rect width="64" height="64" rx="14" fill="{color}"/><text x="32" y="33" text-anchor="middle" dominant-baseline="central" font-family="Segoe UI, Roboto, Arial, sans-serif" font-size="{fontSize}" font-weight="700" fill="#ffffff">{System.Security.SecurityElement.Escape(text)}</text></svg>""";
    }

    private static string Initials(Instrument instrument)
    {
        var symbol = new string((instrument.Symbol ?? "?").Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        if (symbol.Length == 0)
        {
            return "?";
        }

        return symbol.Length <= 4 ? symbol : symbol[..3];
    }

    private static uint StableHash(string value)
    {
        unchecked
        {
            var hash = 2166136261;
            foreach (var c in value)
            {
                hash = (hash ^ c) * 16777619;
            }

            return hash;
        }
    }
}
