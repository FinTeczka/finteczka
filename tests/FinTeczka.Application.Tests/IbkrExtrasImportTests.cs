using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Infrastructure.Tests.Import;

namespace FinTeczka.Application.Tests;

/// <summary>Import zmyślonego raportu IB z dodatkami (tests/samples/ibkr/ibkr-dodatki-2025.csv) do bazy: pozycje po fuzji i prawach, saldo wobec „Ending Cash”.</summary>
public class IbkrExtrasImportTests
{
    private static async Task<ImportCommitResult> ImportAsync(TestHost host, Guid userId, string csv) =>
        await host.Import.CommitAsync(new ImportCommitRequest
        {
            OwnerUserId = userId,
            FileName = "ibkr-dodatki-2025.csv",
            Parsed = await host.Import.ParseAsync("ibkr", [new ImportFile("ibkr-dodatki-2025.csv", Encoding.UTF8.GetBytes(csv))], userId),
            IncludeOpeningBalances = true,
            ResolveInstrumentsOnline = false,
        });

    [Fact]
    public async Task Imported_statement_with_corporate_actions_and_bonds_matches_the_ending_cash_and_positions()
    {
        using var host = new TestHost(new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");

        var commit = await ImportAsync(host, user.Id, await File.ReadAllTextAsync(SampleFiles.Path("ibkr", "ibkr-dodatki-2025.csv")));

        Assert.DoesNotContain(commit.Warnings, w => w.StartsWith("Saldo", StringComparison.Ordinal));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(39_138m, Assert.Single(snapshot.Cash).Balance);
        var holdings = snapshot.Holdings.ToDictionary(h => h.Instrument.Symbol, h => (h.Quantity, h.CostPln));
        // Akcje spółki przejmującej z kosztem akcji spółki przejmowanej (10 001 USD po 4 zł), prawa poboru z kosztem 0, fundusz; bez obligacji po wykupie.
        Assert.Equal(new Dictionary<string, (decimal, decimal)> { ["TSTB"] = (1123m, 40_004m), ["TSTB.RT"] = (112m, 0m), ["TSTFX"] = (100m, 8_000m) }, holdings);
    }

    [Fact]
    public async Task Different_ending_cash_in_the_statement_gives_a_warning_after_import()
    {
        using var host = new TestHost(new DateTimeOffset(2026, 1, 5, 10, 0, 0, TimeSpan.Zero));
        var user = await host.RegisterAsync("jan");
        var csv = (await File.ReadAllTextAsync(SampleFiles.Path("ibkr", "ibkr-dodatki-2025.csv"))).Replace("Ending Cash,USD,39138.0,", "Ending Cash,USD,39238,", StringComparison.Ordinal);

        var commit = await ImportAsync(host, user.Id, csv);

        var warning = Assert.Single(commit.Warnings, w => w.StartsWith("Saldo", StringComparison.Ordinal));
        Assert.Contains("Saldo USD na 31.12.2025 w programie to 39 138,00, a w raporcie brokera - 39 238,00 (różnica -100,00)", warning.Replace(' ', ' '),
            StringComparison.Ordinal);
    }
}
