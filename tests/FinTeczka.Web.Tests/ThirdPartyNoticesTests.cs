using System.Text.Json;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Każda paczka NuGet rozpowszechniana z programem (biblioteki z <c>FinTeczka.Web.deps.json</c>) ma wpis z licencją w THIRD-PARTY-NOTICES.md -
/// licencje MIT, BSD i Apache wymagają dołączenia informacji o prawach autorskich do paczki wdrożeniowej.
/// </summary>
public class ThirdPartyNoticesTests
{
    [Fact]
    public void Every_runtime_package_is_in_third_party_notices()
    {
        using var deps = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "FinTeczka.Web.deps.json")));
        var packages = deps.RootElement.GetProperty("libraries").EnumerateObject()
            .Where(l => l.Value.GetProperty("type").GetString() == "package")
            .Select(l => l.Name[..l.Name.IndexOf('/', StringComparison.Ordinal)])
            .ToList();
        var notices = File.ReadAllText(Path.Combine(RepoPaths.Root(), "THIRD-PARTY-NOTICES.md"));

        Assert.Contains("Radzen.Blazor", packages);
        var missing = packages.Where(p => !notices.Contains(p, StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, $"Brak w THIRD-PARTY-NOTICES.md: {string.Join(", ", missing)}");
        Assert.DoesNotContain(packages, p => p.StartsWith("Syncfusion", StringComparison.Ordinal));
    }
}
