using System.Reflection;

namespace FinTeczka.Web.Services;

/// <summary>Dodatkowa pozycja menu bocznego dostarczana przez moduł FinTeczka Plus.</summary>
public sealed record PlusNavItem(string Group, string Href, string Label, string Icon);

/// <summary>
/// Rejestr rozszerzeń interfejsu użytkownika modułu FinTeczka Plus.
/// W wydaniu Podstawowym (<see cref="CoreOnly"/>) jest pusty; moduł Plus rejestruje dodatkowe zestawy stron RCL,
/// pozycje menu i typy komponentów wpinane przez <c>DynamicComponent</c> w sloty stron Core.
/// </summary>
public sealed record PlusUiRegistry(
    bool IsPlusInstalled,
    IReadOnlyList<Assembly> AdditionalAssemblies,
    IReadOnlyList<PlusNavItem> NavItems,
    Type? ProLicenseCardComponent = null,
    Type? BondSwitchComparisonComponent = null,
    Type? ProGateComponent = null,
    Type? FullTaxesPageComponent = null)
{
    public static PlusUiRegistry CoreOnly { get; } = new(false, [], []);
}

/// <summary>
/// Punkt wpinania opcjonalnego modułu (np. FinTeczka Plus) do hosta aplikacji <see cref="FinTeczkaApp"/>.
/// Publiczny kod Core nie ma żadnej zależności kompilacyjnej od modułu Plus.
/// </summary>
public interface IFinTeczkaWebModule
{
    void ConfigureServices(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment);

    void MapEndpoints(IEndpointRouteBuilder app);
}
