using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Infrastructure.Inflation;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>Dane startowe: schemat bazy, lista obserwowanych indeksów, stawki z umów podatkowych, CPI z kopii lokalnej (praca offline).</summary>
public sealed class DataSeeder(
    IDataStoreInitializer initializer,
    IInflationRepository inflation,
    MarketDataService marketData,
    IEnumerable<IPlusStartupInitializer> plusInitializers,
    ILogger<DataSeeder> logger)
{
    public async Task SeedAsync(CancellationToken ct = default)
    {
        await initializer.InitializeAsync(ct);
        await marketData.EnsureDefaultWatchlistAsync(ct);
        foreach (var plusInit in plusInitializers)
        {
            await plusInit.InitializeAsync(ct);
        }

        // Pusta tablica CPI albo bez wskaźników m/m (dodanych później - poziom cen do stóp realnych): kopia lokalna.
        var cpi = await inflation.GetAllAsync(ct);
        if (cpi.Count == 0 || cpi.All(r => r.MonthIndex is null))
        {
            await using var stream = typeof(GusInflationProvider).Assembly.GetManifestResourceStream("FinTeczka.Infrastructure.Data.cpi-gus.csv");
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct);
                var rates = GusInflationProvider.Parse(ms.ToArray());
                await inflation.UpsertAsync(rates, ct);
                logger.LogInformation("Zainicjowano {Count} wskaźników CPI z kopii lokalnej", rates.Count);
            }
        }
    }
}
