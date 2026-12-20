using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Infrastructure.MarketData.Eulerpool;

/// <summary>Bez zapasowego źródła (notowania syntetyczne, praca bez sieci) - wyłączone, niczego nie zwraca.</summary>
public sealed class NoBackupMarketData : IBackupMarketData
{
    public string Name => "brak";

    public long NetworkCalls => 0;

    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => Task.FromResult(false);

    public Task CheckAsync(CancellationToken ct = default) =>
        throw new InvalidOperationException("Zapasowe źródło jest wyłączone (praca bez sieci, notowania syntetyczne).");

    public Task<IReadOnlyDictionary<Guid, QuoteResult>> GetQuotesAsync(IReadOnlyList<Instrument> instruments,
        IReadOnlyDictionary<Guid, decimal>? references = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, QuoteResult>>(new Dictionary<Guid, QuoteResult>());

    public Task<IReadOnlyList<PriceBar>> GetHistoryAsync(Instrument instrument, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PriceBar>>([]);

    public Task<CorporateEvents?> GetEventsAsync(Instrument instrument, bool needDividends = true, CancellationToken ct = default) => Task.FromResult<CorporateEvents?>(null);

    public Task<InstrumentProfile?> GetProfileAsync(Instrument instrument, CancellationToken ct = default) => Task.FromResult<InstrumentProfile?>(null);

    public Task<IReadOnlyList<StockSplit>?> GetSplitsAsync(Instrument instrument, DateOnly from, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StockSplit>?>(null);

    public Task<AnalystTargetConsensus?> GetAnalystTargetAsync(Instrument instrument, CancellationToken ct = default) =>
        Task.FromResult<AnalystTargetConsensus?>(null);

    public Task<CompanyFundamentals?> GetFundamentalsAsync(Instrument instrument, CancellationToken ct = default) =>
        Task.FromResult<CompanyFundamentals?>(null);
}
