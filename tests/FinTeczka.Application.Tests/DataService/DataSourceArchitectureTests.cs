using FinTeczka.Application.Abstractions;
using FinTeczka.Application.DataService;
using FinTeczka.Application.Services;

namespace FinTeczka.Application.Tests.DataService;

/// <summary>
/// Jedno miejsce wymiany źródeł danych rynkowych: dostawców danych pyta tylko źródło danych (<see cref="LocalMarketDataSource"/>) - serwisy
/// aplikacji i infrastruktury korzystają z <see cref="IMarketDataSource"/>, więc zmiana źródeł nie wymaga zmian w serwisach.
/// </summary>
public class DataSourceArchitectureTests
{
    /// <summary>Dostawcy danych rynkowych.</summary>
    internal static readonly Type[] Providers =
    [
        typeof(IQuoteProvider), typeof(IBackupMarketData), typeof(IBackupQuoteSource), typeof(ICorporateCalendarProvider), typeof(IFundProfileProvider),
        typeof(IFundamentalsProvider), typeof(ILogoSource), typeof(IIssuerRegistry), typeof(IEulerpoolInsightsProvider),
    ];

    /// <summary>Wyjątki - każdy z powodem.</summary>
    private static readonly Dictionary<Type, Type[]> Allowed = new()
    {
        [typeof(LocalMarketDataSource)] = Providers,
        // Dane do ceny docelowej - wybór Alpha Vantage albo Eulerpool według kluczy administratora i limity w interfejsie.
        [typeof(ValuationService)] = [typeof(IFundamentalsProvider), typeof(IBackupMarketData)],
        // Narzędzia arkusza zapasowego dla administratora (wzór arkusza, próbny odczyt).
        [typeof(MarketDataService)] = [typeof(IBackupQuoteSource)],
    };

    [Fact]
    public void Only_the_data_source_asks_market_data_providers_directly()
    {
        var assemblies = new[] { typeof(MarketDataService).Assembly, typeof(Infrastructure.DependencyInjection).Assembly };
        var offenders = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && !Providers.Any(p => p.IsAssignableFrom(t))) // sami dostawcy i ich złożenia - wolno
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => (Type: t, Dependency: Element(p.ParameterType))))
            .Where(x => Providers.Contains(x.Dependency) && !(Allowed.TryGetValue(x.Type, out var allowed) && allowed.Contains(x.Dependency)))
            .Select(x => $"{x.Type.FullName} ← {x.Dependency.Name}")
            .Distinct()
            .ToList();

        Assert.Empty(offenders);

        // Wyjątek, którego już nie trzeba (serwis przestał pytać dostawcę), wypada z listy - lista ma mówić prawdę o tym, co omija źródło danych.
        var stale = Allowed.Where(a => a.Key != typeof(LocalMarketDataSource))
            .SelectMany(a => a.Value.Where(d => !a.Key.GetConstructors().SelectMany(c => c.GetParameters()).Any(p => Element(p.ParameterType) == d))
                .Select(d => $"{a.Key.Name} ← {d.Name}"))
            .ToList();
        Assert.Empty(stale);
    }

    /// <summary>Typ elementu dla zależności-listy (<c>IEnumerable&lt;ILogoSource&gt;</c>), inaczej sam typ.</summary>
    private static Type Element(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>) ? type.GetGenericArguments()[0] : type;
}
