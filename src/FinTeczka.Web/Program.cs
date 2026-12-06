using System.Globalization;
using FinTeczka.Application;
using FinTeczka.Application.Abstractions;
using FinTeczka.Infrastructure;
using FinTeczka.Infrastructure.Background;
using FinTeczka.Infrastructure.Security;
using FinTeczka.Web.Components;
using FinTeczka.Web.Endpoints;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace FinTeczka.Web;

/// <summary>Punkt wejścia czystej wersji Podstawowej (open-source Core).</summary>
public partial class Program
{
    public static Task Main(string[] args) => FinTeczkaApp.RunAsync(args);
}

/// <summary>
/// Budowanie i uruchamianie aplikacji FinTeczka z opcjonalnymi modułami (<see cref="IFinTeczkaWebModule"/>).
/// Wydanie Podstawowe uruchamia się bez modułów; wydanie z FinTeczka Plus przekazuje swój moduł w osobnym hoście.
/// </summary>
public static class FinTeczkaApp
{
    public static async Task RunAsync(string[] args, params IFinTeczkaWebModule[] modules)
    {
        var app = await BuildAsync(args, modules);
        await app.RunAsync();
    }

    public static async Task<WebApplication> BuildAsync(string[] args, params IFinTeczkaWebModule[] modules)
    {
        // Data Protection odświeża pęk kluczy w tle i do końca odświeżania oddaje stary pęk. Sejf kluczy (KeyVaultDataProtection) zaraz po nowym
        // kluczu albo po otwarciu zamkniętych kluczy szyfruje i odczytuje sekrety - ze starym pękiem sekret trafiałby pod klucz kasowany chwilę
        // później, a klucz serwera nie wczytywał się po „Otwórz sejf” aż do restartu. Odświeżanie synchroniczne (przełącznik czytany raz, przy
        // tworzeniu dostawcy pęku - więc przed pierwszym użyciem Data Protection).
        AppContext.SetSwitch("Microsoft.AspNetCore.DataProtection.KeyManagement.DisableAsyncKeyRingUpdate", true);

        var builder = WebApplication.CreateBuilder(args);
        builder.Configuration.AddEnvironmentVariables("FINTECZKA_");

        // --- Katalog danych (SQLite, klucze ochrony danych) - w kontenerze wolumen /data ---
        var dataDirectory = builder.Configuration["DataDirectory"] ?? Path.Combine(builder.Environment.ContentRootPath, "data");
        Directory.CreateDirectory(dataDirectory);
        builder.Configuration["ConnectionStrings:FinTeczka"] ??= $"Data Source={Path.Combine(dataDirectory, "finteczka.db")}";
        builder.Configuration["Backup:Directory"] ??= Path.Combine(dataDirectory, "kopie");

        // Limit wiadomości huba obejmuje też połączenia anonimowe i SignalR buforuje całą wiadomość - pliki (InputFile) idą strumieniowo
        // w małych porcjach, a wywołania JS zwracają drobne wartości, więc wystarczy niewielki zapas ponad domyślne 32 KB.
        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents()
            .AddHubOptions(o => o.MaximumReceiveMessageSize = 256 * 1024);
        // Komponenty Radzen: okna, powiadomienia i podpowiedzi, polskie teksty (stronicowanie, filtry, kalendarze).
        builder.Services.AddSingleton<Radzen.ILocalizer, RadzenLocalizer>();
        Radzen.ServiceCollectionExtensions.AddRadzenComponents(builder.Services);

        // --- Uwierzytelnianie: login + hasło, cookie ---
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "finteczka.auth";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.LoginPath = "/login";
                o.LogoutPath = "/account/logout";
                o.AccessDeniedPath = "/login";
                o.ExpireTimeSpan = TimeSpan.FromDays(14);
                o.SlidingExpiration = true;
                o.Events.OnValidatePrincipal = CookieValidation.ValidateAsync;
            });
        builder.Services.AddAuthorization();
        // --- Passkeys (WebAuthn) na wbudowanej obsłudze z .NET 10, bez ASP.NET Core Identity: UserManager tylko nad magazynem czytającym repozytoria
        //     aplikacji. Weryfikacja użytkownika (biometria albo PIN urządzenia) wymagana - passkey z PRF zastępuje hasło i otwiera dane. ---
        builder.Services.Configure<Microsoft.AspNetCore.Identity.IdentityPasskeyOptions>(PasskeyCeremonies.Configure);
        builder.Services.AddScoped(sp => new Microsoft.AspNetCore.Identity.UserManager<FinTeczka.Domain.Users.User>(
            new PasskeyUserStore(sp.GetRequiredService<IUserRepository>(), sp.GetRequiredService<IPasskeyRepository>()),
            Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.Identity.IdentityOptions()),
            new Microsoft.AspNetCore.Identity.PasswordHasher<FinTeczka.Domain.Users.User>(), [], [], new Microsoft.AspNetCore.Identity.UpperInvariantLookupNormalizer(),
            new Microsoft.AspNetCore.Identity.IdentityErrorDescriber(), sp, sp.GetRequiredService<ILogger<Microsoft.AspNetCore.Identity.UserManager<FinTeczka.Domain.Users.User>>>()));
        builder.Services.AddScoped<Microsoft.AspNetCore.Identity.IPasskeyHandler<FinTeczka.Domain.Users.User>, Microsoft.AspNetCore.Identity.PasskeyHandler<FinTeczka.Domain.Users.User>>();
        builder.Services.AddScoped<PasskeyCeremonies>();
        builder.Services.AddSingleton<PendingSignIns>();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, RevalidatingAuthStateProvider>();
        // --- Klucze Data Protection (ciasteczko logowania, hasło SMTP, klucze Alpha Vantage i Eulerpool, odpowiedzi bliskich) w katalogu danych. Z plikiem klucza
        //     z hosta (Secrets:HostKeyFile, np. podpięty z Proxmoxa tylko do odczytu) szyfruje je sejf kluczy - kopia kontenera ani bazy nie wystarczy
        //     wtedy do odczytu sekretów. Nieczytelny plik z hosta zatrzymuje start z komunikatem (instrukcja w README). ---
        var keysDirectory = Path.Combine(dataDirectory, "keys");
        var hostKeyFile = builder.Configuration["Secrets:HostKeyFile"];
        var keyVault = string.IsNullOrWhiteSpace(hostKeyFile) ? ServerKeyVault.Disabled : ServerKeyVault.Open(keysDirectory, hostKeyFile, TimeProvider.System);
        builder.Services.AddSingleton(keyVault);
        builder.Services.AddSingleton<IServerKeyVault>(keyVault);
        builder.Services.AddSingleton<IKeyRingRefresher>(sp => new DataProtectionKeyRingRefresher(
            sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.KeyManagement.IKeyManager>(), sp.GetRequiredService<TimeProvider>(), keyVault));
        var dataProtection = builder.Services.AddDataProtection().SetApplicationName("FinTeczka");
        if (keyVault.Enabled)
        {
            // Jak PersistKeysToFileSystem, ale bez kluczy zamkniętych w sejfie; nowe klucze szyfrowane kluczem sejfu.
            builder.Services.AddSingleton<IConfigureOptions<KeyManagementOptions>>(services => new ConfigureOptions<KeyManagementOptions>(o =>
            {
                o.XmlRepository = new VaultKeyRepository(new FileSystemXmlRepository(new DirectoryInfo(keysDirectory), services.GetRequiredService<ILoggerFactory>()), keyVault);
                o.XmlEncryptor = new VaultXmlEncryptor(keyVault);
            }));
        }
        else
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
        }

        builder.Services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        builder.Services.AddSingleton<BackupTransfers>();
        builder.Services.AddSingleton<PivotExportTickets>();

        // --- Logika aplikacji i infrastruktura (Core + opcjonalne moduły) ---
        builder.Services.AddFinTeczkaApplication();
        builder.Services.AddFinTeczkaInfrastructure(builder.Configuration);

        var disableModules = builder.Configuration.GetValue("DisablePlus", false);
        var activeModules = disableModules ? [] : modules;
        foreach (var module in activeModules)
        {
            module.ConfigureServices(builder.Services, builder.Configuration, builder.Environment);
        }

        builder.Services.TryAddSingleton(PlusUiRegistry.CoreOnly);

        // Siatka bezpieczeństwa: nieobsłużony wyjątek usługi w tle (notowania, zadania dzienne) nie wyłącza całej aplikacji
        // (domyślnie StopHost). Workery same logują błędy i działają dalej - ten wyjątek oznaczałby błąd w ich kodzie.
        builder.Services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
        builder.Services.AddScoped<UserContext>();
        builder.Services.AddScoped<GridSettingsStore>();
        builder.Services.AddScoped<DashboardLayoutStore>();
        builder.Services.AddScoped<Microsoft.AspNetCore.Components.Server.Circuits.CircuitHandler, KeyCircuitHandler>();
        builder.Services.AddScoped<ToastService>();
        builder.Services.AddSingleton<LocalManualService>();
        builder.Services.AddScoped<ManualHelpState>();
        builder.Services.AddHealthChecks();

        // Za reverse proxy (np. Caddy/nginx na Proxmox) - poprawny schemat i adres klienta, ale tylko z nagłówków od zaufanego proxy
        // (domyślnie z sieci prywatnej). Błędny wpis w ustawieniu zatrzymuje start od razu, a nie dopiero przy pierwszym żądaniu.
        var trustedProxies = TrustedProxies.Parse(builder.Configuration["Hosting:TrustedProxies"]);
        builder.Services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            trustedProxies.ApplyTo(o);
        });

        var app = builder.Build();

        var polish = new CultureInfo("pl-PL");
        CultureInfo.DefaultThreadCurrentCulture = polish;
        CultureInfo.DefaultThreadCurrentUICulture = polish;
        app.UseRequestLocalization(new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(polish),
            SupportedCultures = [polish],
            SupportedUICultures = [polish],
        });

        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<DataSeeder>().SeedAsync();
            if (app.Environment.IsDevelopment())
            {
                await DevelopmentSeeder.SeedAsync(scope.ServiceProvider, app.Configuration);
            }
        }

        // Sejf kluczy: jawne klucze sprzed jego włączenia zastępuje zaszyfrowany klucz; nieczytelne sekrety - ostrzeżenie w dzienniku i w Ustawieniach.
        await KeyVaultStartup.RunAsync(app.Services, keysDirectory, app.Logger);

        // Szyfrowanie danych użytkowników: klucz serwera do adresów e-mail i nazw (jawne szyfruje od razu) i lista użytkowników z szyfrowaniem.
        using (var scope = app.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<FinTeczka.Application.Security.UserKeyMaintenance>().LoadAsync();
        }

        app.UseForwardedHeaders();

        // Nagłówki bezpieczeństwa także bez reverse proxy (wejście wprost na port aplikacji): Caddy z `defer` je nadpisuje, a własne wartości stron
        // (np. Referrer-Policy: no-referrer pod linkami czerwonej teczki) zostają. Obrazek SVG (logotyp waloru) otwarty wprost nie wykona skryptu.
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
                headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
                if (context.Response.ContentType?.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase) == true)
                {
                    headers.TryAdd("Content-Security-Policy", "default-src 'none'; style-src 'unsafe-inline'; sandbox");
                }

                // Czcionki mają stałe nazwy (krój, grubość, zakres znaków) i się nie zmieniają - przeglądarka trzyma je rok bez pytania serwera.
                // Domyślnie pytałaby co godzinę, a przy pełnym wejściu na stronę tekst czekałby wtedy na odpowiedź w kroju zastępczym.
                if (context.Response.StatusCode == StatusCodes.Status200OK && context.Request.Path.StartsWithSegments("/fonts")
                    && context.Request.Path.Value!.EndsWith(".woff2", StringComparison.OrdinalIgnoreCase))
                {
                    headers.CacheControl = "public, max-age=31536000, immutable";
                }

                return Task.CompletedTask;
            });
            await next();
        });

        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Error", createScopeForErrors: true);
            if (builder.Configuration.GetValue("Hosting:UseHttpsRedirection", false))
            {
                app.UseHsts();
                app.UseHttpsRedirection();
            }
        }

        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        // Lokalna instrukcja użytkownika (katalog manual/ skopiowany z website/ obok binarek) - działa tak samo w Development, LXC i Dockerze, także bez sieci.
        var manualRoot = Path.Combine(AppContext.BaseDirectory, "manual");
        var hasLocalManual = Directory.Exists(manualRoot);
        if (hasLocalManual)
        {
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(manualRoot),
            });
        }

        app.MapStaticAssets();
        // Wejście bez nazwy pliku i powrót „Strona programu” (../index.html) z wbudowanej instrukcji do aplikacji.
        // Jeden szablon obsługuje oba adresy - z ukośnikiem na końcu i bez (drugi MapGet z „/instrukcja/” dawał ten sam szablon i błąd 500 przez dwuznaczną trasę).
        app.MapGet("/instrukcja", () => Results.Redirect(hasLocalManual ? "/instrukcja/index.html" : "https://finteczka.pl/instrukcja/"));
        app.MapGet("/index.html", () => Results.Redirect("/"));
        app.MapHealthChecks("/health");
        app.MapFinTeczkaEndpoints();
        app.MapPasskeyEndpoints();
        app.MapBondFeed();
        foreach (var module in activeModules)
        {
            module.MapEndpoints(app);
        }

        var razor = app.MapRazorComponents<App>()
            .AddInteractiveServerRenderMode();
        var plusUi = app.Services.GetRequiredService<PlusUiRegistry>();
        if (plusUi.AdditionalAssemblies.Count > 0)
        {
            razor.AddAdditionalAssemblies(plusUi.AdditionalAssemblies.ToArray());
        }

        return app;
    }
}
