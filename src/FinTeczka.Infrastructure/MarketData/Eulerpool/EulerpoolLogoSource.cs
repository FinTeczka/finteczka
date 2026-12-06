using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Infrastructure.MarketData.Eulerpool;

/// <summary>
/// Logo spółki z Eulerpool po ISIN (<c>logo/isin/{ISIN}</c>) albo kryptowaluty po jej symbolu (<c>logo/crypto/{BTC}</c>) - po logotypach
/// giełdowych, przed faviconą strony; tylko z kluczem administratora.
/// Logo jest zapisywane w bazie, a wygenerowane awatary sprawdzane ponownie raz w tygodniu, więc zapytań jest niewiele.
/// </summary>
public sealed class EulerpoolLogoSource(EulerpoolClient client) : ILogoSource
{
    private const int MinimumBytes = 200;

    public int Order => 15;
    public string Name => "eulerpool";

    public async Task<LogoResult?> TryFetchAsync(Instrument instrument, CancellationToken ct = default)
    {
        var path = instrument.Type switch
        {
            InstrumentType.Stock when instrument.Isin is { Length: 12 } isin => $"logo/isin/{Uri.EscapeDataString(isin.ToUpperInvariant())}",
            InstrumentType.Crypto when EulerpoolMarketData.CryptoPair(instrument) is { } pair => $"logo/crypto/{Uri.EscapeDataString(pair.Coin)}",
            _ => null,
        };
        if (path is null || !await client.IsEnabledAsync(ct))
        {
            return null;
        }

        return await client.GetResponseAsync(path, ct) is { } response
               && response.MediaType?.StartsWith("image/", StringComparison.Ordinal) == true && response.Body.Length >= MinimumBytes
            ? new LogoResult(response.Body, response.MediaType, Name)
            : null;
    }
}
