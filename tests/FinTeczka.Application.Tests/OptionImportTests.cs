using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Infrastructure.Tests.Import;

namespace FinTeczka.Application.Tests;

/// <summary>Import zmyślonego raportu IB z opcjami (tests/samples/ibkr) do bazy: portfel, saldo i PIT-38 według interpretacji KIS (USD po 4,00 zł).</summary>
public class OptionImportTests
{
    [Fact]
    public async Task Imported_option_statement_gives_the_written_position_cash_balance_and_option_result_in_pit38()
    {
        using var host = new TestHost(new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");
        var file = new ImportFile("ibkr-opcje-2025.csv", await File.ReadAllBytesAsync(SampleFiles.Path("ibkr", "ibkr-opcje-2025.csv")));

        var commit = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = file.FileName,
            Parsed = await host.Import.ParseAsync("ibkr", [file], user.Id),
            IncludeOpeningBalances = true,
            ResolveInstrumentsOnline = false,
        });
        Assert.DoesNotContain(commit.Warnings, w => w.Contains("bez", StringComparison.Ordinal) && w.Contains("histori", StringComparison.Ordinal));

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(13_337.15m, Assert.Single(snapshot.Cash, c => c.Currency == "USD").Balance); // „Ending Cash” z raportu
        var written = Assert.Single(snapshot.Holdings, h => h.Instrument.Type == InstrumentType.Option);
        Assert.Equal(("TSTX 16JAN26 45 C", -100m, -320m), (written.Instrument.Symbol, written.Quantity, written.ValuePln)); // kurs 0,80 z raportu
        Assert.Equal(200m, Assert.Single(snapshot.Holdings, h => h.Instrument.Symbol == "TSTX").Quantity);
        var stored = await host.Get<IInstrumentRepository>().GetByIdAsync(written.Instrument.Id);
        Assert.Equal(("TSTX260116C00045000", (decimal?)0.8m), (stored!.QuoteSymbol, stored.LastPrice));

        // Kolejny raport (I kwartał 2026) na to samo konto, bez stanu początkowego: wygaśnięcie zamyka opcję z 2025 r.
        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(user.Id));
        var next = new ImportFile("ibkr-opcje-2026q1.csv", await File.ReadAllBytesAsync(SampleFiles.Path("ibkr", "ibkr-opcje-2026q1.csv")));
        var second = await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = user.Id,
            FileName = next.FileName,
            Parsed = await host.Import.ParseAsync("ibkr", [next], user.Id),
            AccountMapping = new() { ["ibkr-U7654321"] = account.Id },
            IncludeOpeningBalances = false,
            ResolveInstrumentsOnline = false,
        });
        Assert.Equal(2, second.Imported);
        Assert.DoesNotContain(second.Warnings, w => w.StartsWith("Saldo", StringComparison.Ordinal)); // „Ending Cash” 13 546,10 USD
        var snapshot2026 = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal("TSTX 15JAN27 35 P", Assert.Single(snapshot2026.Holdings, h => h.Instrument.Type == InstrumentType.Option).Instrument.Symbol);
    }
}
