using FinTeczka.Application.Services;

namespace FinTeczka.Web.Services;

/// <summary>
/// Środowisko deweloperskie (sekcja "DevSeed" w appsettings.Development.json): konto demonstracyjne (demo / demo, tylko podgląd)
/// włączone od razu - nowa baza dostaje je z fikcyjnymi danymi, a dawny użytkownik „demo” z danymi demonstracyjnymi staje się nim.
/// Administratorem zostaje pierwsze zarejestrowane konto poza demo.
/// </summary>
public static class DevelopmentSeeder
{
    public static async Task SeedAsync(IServiceProvider services, IConfiguration configuration, CancellationToken ct = default)
    {
        if (configuration.GetValue("DevSeed:Enabled", false))
        {
            await services.GetRequiredService<DemoAccountService>().EnsureForDevelopmentAsync(ct);
        }
    }
}
