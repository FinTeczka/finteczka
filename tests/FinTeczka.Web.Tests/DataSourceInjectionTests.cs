using System.Reflection;
using FinTeczka.Application.Abstractions;
using Microsoft.AspNetCore.Components;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Komponenty nie pytają dostawców danych rynkowych wprost - dane idą przez serwisy i źródło danych. Wyjątki to karty kluczy źródeł
/// dla administratora.
/// </summary>
public class DataSourceInjectionTests
{
    private static readonly Type[] Providers =
    [
        typeof(IQuoteProvider), typeof(IBackupMarketData), typeof(IBackupQuoteSource), typeof(ICorporateCalendarProvider), typeof(IFundProfileProvider),
        typeof(IFundamentalsProvider), typeof(ILogoSource), typeof(IIssuerRegistry), typeof(IEulerpoolInsightsProvider),
    ];

    /// <summary>Komponent → dostawcy, których wolno mu użyć (karty kluczy w Ustawieniach: sprawdzenie klucza Alpha Vantage i Eulerpool).</summary>
    private static readonly Dictionary<string, Type[]> Allowed = new()
    {
        ["Settings"] = [typeof(IFundamentalsProvider)],
        ["EulerpoolCard"] = [typeof(IBackupMarketData)],
    };

    [Fact]
    public void Components_do_not_inject_market_data_providers()
    {
        var offenders = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(p => p.GetCustomAttribute<InjectAttribute>() is not null && Providers.Contains(p.PropertyType))
                .Select(p => (Component: t.Name, Dependency: p.PropertyType)))
            .Where(x => !(Allowed.TryGetValue(x.Component, out var allowed) && allowed.Contains(x.Dependency)))
            .Select(x => $"{x.Component} ← {x.Dependency.Name}")
            .ToList();

        Assert.Empty(offenders);

        // Wyjątek bez wstrzykniętego dostawcy wypada z listy.
        var injected = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                .Where(p => p.GetCustomAttribute<InjectAttribute>() is not null).Select(p => (t.Name, p.PropertyType)))
            .ToHashSet();
        Assert.Empty(Allowed.SelectMany(a => a.Value.Where(d => !injected.Contains((a.Key, d))).Select(d => $"{a.Key} ← {d.Name}")));
    }
}
