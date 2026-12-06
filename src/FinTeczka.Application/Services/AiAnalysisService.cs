using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Ai;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Ai;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Ustawienia jednego dostawcy AI użytkownika - klucz tylko jako końcówka do rozpoznania (pełny nie wraca do przeglądarki).</summary>
public sealed record AiProviderSettings(AiProvider Provider, string Model, bool HasKey, string? KeyHint, string? BaseUrl)
{
    public bool IsConfigured => Model.Length > 0 && (HasKey || !Provider.RequiresKey())
                                && (Provider != AiProvider.OpenAiCompatible || !string.IsNullOrEmpty(BaseUrl));
}

/// <summary>Ustawienia AI użytkownika: wybrany dostawca i zapisane ustawienia każdego dostawcy.</summary>
public sealed record AiSettingsView(AiProvider Active, IReadOnlyList<AiProviderSettings> Providers, AiEffort Effort = AiEffort.Thorough)
{
    public AiProviderSettings Of(AiProvider provider) => Providers.First(p => p.Provider == provider);

    public AiProviderSettings Current => Of(Active);

    public bool IsConfigured => Current.IsConfigured;
}

/// <summary>Zmiana ustawień dostawcy: pusty klucz - zostaje zapisany; pusty model - domyślny dostawcy; dokładność null - bez zmiany.</summary>
public sealed record AiSettingsInput(AiProvider Provider, string? Model, string? ApiKey, string? BaseUrl = null, AiEffort? Effort = null);

public sealed record AiAnalysisInfo(
    Guid Id,
    DateTime CreatedAtUtc,
    string Scenario,
    string ScenarioName,
    string? Question,
    AiProvider Provider,
    string Model,
    bool IncludedPosition,
    int InputTokens,
    int OutputTokens,
    int DurationMs);

/// <summary>Analiza z historii albo świeża: odpowiedź w ustalonym formacie (null - model go nie dotrzymał) i tekst odpowiedzi.</summary>
public sealed record AiAnalysisResult(AiAnalysisInfo Info, AiAnswer? Answer, string Text);

/// <summary>
/// Analiza waloru przez AI (Opis.txt pkt 36): użytkownik podaje własny klucz API wybranego dostawcy (Claude, OpenAI, Gemini albo serwer zgodny
/// z OpenAI), aplikacja wysyła zestaw danych o walorze - notowania, wskaźniki techniczne, wycenę, a pozycję użytkownika tylko po zaznaczeniu -
/// z poleceniem gotowego scenariusza albo własnym pytaniem i zapisuje odpowiedź w ustalonym formacie (do ponownego obejrzenia bez kosztów).
/// </summary>
public sealed partial class AiAnalysisService(
    SettingsService settings,
    IUserRepository users,
    IAiClient client,
    IAiAnalysisRepository repository,
    InstrumentCatalog catalog,
    ValuationService valuation,
    PortfolioService portfolio,
    EulerpoolInsightsService eulerpoolInsights,
    IAppClock clock,
    ILogger<AiAnalysisService> logger)
{
    /// <summary>Tyle ostatnich analiz jednego waloru zostaje w historii użytkownika.</summary>
    public const int KeepPerInstrument = 30;
    public const int MaxQuestionLength = 2000;
    /// <summary>Lata historii notowań w danych dla modelu (notowania miesięczne i stopy zwrotu do 10 lat).</summary>
    public const int HistoryYears = 10;

    public static IReadOnlyList<AiScenario> Scenarios => AiScenarios.All;

    // ---------------------------------------------------------------- ustawienia

    public async Task<AiSettingsView> GetSettingsAsync(Guid userId, CancellationToken ct = default)
    {
        var active = Enum.TryParse<AiProvider>(await settings.GetUserSettingAsync(userId, SettingKeys.AiActiveProvider, ct), out var p) && Enum.IsDefined(p)
            ? p
            : AiProvider.Anthropic;
        var baseUrl = await settings.GetUserSettingAsync(userId, SettingKeys.AiBaseUrl, ct);
        var providers = new List<AiProviderSettings>();
        foreach (var provider in AiProviders.All)
        {
            var key = await settings.GetUserSettingAsync(userId, SettingKeys.AiApiKey(provider), ct);
            var model = await settings.GetUserSettingAsync(userId, SettingKeys.AiModel(provider), ct) ?? provider.DefaultModel();
            providers.Add(new AiProviderSettings(provider, model, key is not null, Hint(key), provider == AiProvider.OpenAiCompatible ? baseUrl : null));
        }

        var effort = Enum.TryParse<AiEffort>(await settings.GetUserSettingAsync(userId, SettingKeys.AiEffort, ct), out var e) && Enum.IsDefined(e)
            ? e
            : AiEffort.Thorough;
        return new AiSettingsView(active, providers, effort);
    }

    /// <summary>Zapisuje dostawcę (staje się wybranym), model, adres serwera i - jeśli podany - nowy klucz.</summary>
    public async Task SaveSettingsAsync(Guid userId, AiSettingsInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (!Enum.IsDefined(input.Provider))
        {
            throw new DomainException("Nieznany dostawca AI.");
        }

        var model = NormalizeModel(input.Provider, input.Model);
        var key = string.IsNullOrWhiteSpace(input.ApiKey) ? null : NormalizeKey(input.ApiKey);
        var baseUrl = input.Provider == AiProvider.OpenAiCompatible ? NormalizeBaseUrl(input.BaseUrl) : null;
        if (key is null && input.Provider.RequiresKey() && await settings.GetUserSettingAsync(userId, SettingKeys.AiApiKey(input.Provider), ct) is null)
        {
            throw new DomainException($"Wklej klucz API {input.Provider.DisplayName()}.");
        }

        await settings.SetUserSettingAsync(userId, SettingKeys.AiModel(input.Provider), model, ct);
        if (baseUrl is not null)
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.AiBaseUrl, baseUrl, ct);
        }

        if (key is not null)
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.AiApiKey(input.Provider), key, ct);
        }

        if (input.Effort is { } effort && Enum.IsDefined(effort))
        {
            await settings.SetUserSettingAsync(userId, SettingKeys.AiEffort, effort.ToString(), ct);
        }

        await settings.SetUserSettingAsync(userId, SettingKeys.AiActiveProvider, input.Provider.ToString(), ct);
    }

    public async Task RemoveKeyAsync(Guid userId, AiProvider provider, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await settings.SetUserSettingAsync(userId, SettingKeys.AiApiKey(provider), string.Empty, ct);
    }

    /// <summary>
    /// Modele dostępne dla klucza - wpisanego (jeszcze niezapisanego) albo zapisanego. Bezpłatne, więc służy też do sprawdzenia klucza.
    /// </summary>
    public async Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(Guid userId, AiSettingsInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var key = string.IsNullOrWhiteSpace(input.ApiKey)
            ? await settings.GetUserSettingAsync(userId, SettingKeys.AiApiKey(input.Provider), ct)
            : NormalizeKey(input.ApiKey);
        if (key is null && input.Provider.RequiresKey())
        {
            throw new DomainException($"Wklej klucz API {input.Provider.DisplayName()}, żeby pobrać listę modeli.");
        }

        var baseUrl = input.Provider == AiProvider.OpenAiCompatible ? NormalizeBaseUrl(input.BaseUrl) : null;
        try
        {
            return await client.ListModelsAsync(new AiConnection(input.Provider, key, input.Provider.DefaultModel(), baseUrl), ct);
        }
        catch (AiClientException ex)
        {
            throw new DomainException(ex.Message);
        }
    }

    // ---------------------------------------------------------------- analiza

    /// <summary>Dane, które pójdą do modelu (sformatowany JSON) - użytkownik może je obejrzeć przed wysłaniem.</summary>
    public async Task<string> PreviewDataAsync(Guid userId, Guid instrumentId, bool includePosition, CancellationToken ct = default) =>
        AiDataset.ToJson(await BuildDatasetAsync(userId, instrumentId, includePosition, ct), indented: true);

    /// <summary>
    /// Wysyła dane waloru z poleceniem scenariusza (albo pytaniem) do wybranego modelu i zapisuje odpowiedź w historii. Błędy dostawcy -
    /// <see cref="AiClientException"/> z komunikatem do pokazania.
    /// </summary>
    public async Task<AiAnalysisResult> AnalyzeAsync(Guid userId, Guid instrumentId, string scenarioId, string? question, bool includePosition,
        CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var scenario = AiScenarios.Find(scenarioId) ?? throw new DomainException("Nieznany scenariusz analizy.");
        question = scenario.NeedsQuestion ? question?.Trim() : null;
        if (scenario.NeedsQuestion && string.IsNullOrEmpty(question))
        {
            throw new DomainException("Wpisz pytanie do AI.");
        }

        if (question is { Length: > MaxQuestionLength })
        {
            throw new DomainException($"Pytanie może mieć najwyżej {MaxQuestionLength} znaków.");
        }

        if (scenario.NeedsPosition && !includePosition)
        {
            throw new DomainException("Ocena pozycji wymaga dołączenia Twojej pozycji - zaznacz „Dołącz moją pozycję”.");
        }

        var connection = await ConnectionAsync(userId, ct)
                         ?? throw new DomainException("Najpierw wybierz dostawcę AI, model i klucz API w Ustawieniach → Asystent AI.");
        var dataset = await BuildDatasetAsync(userId, instrumentId, includePosition, ct);
        var request = new AiRequest(connection, AiPrompts.System, AiPrompts.User(AiDataset.ToJson(dataset), scenario, question),
            AiPrompts.SchemaName, AiPrompts.Schema);

        var stopwatch = Stopwatch.StartNew();
        AiCompletion completion;
        try
        {
            completion = await client.CompleteAsync(request, ct);
        }
        catch (AiClientException ex)
        {
            logger.LogWarning("Analiza AI waloru {InstrumentId} nie powiodła się: {Failure} ({Provider}, {Model})",
                instrumentId, ex.Failure, connection.Provider, connection.Model);
            throw;
        }

        var text = completion.Text.Trim();
        if (text.Length == 0)
        {
            throw new AiClientException(AiFailure.InvalidResponse, "Model zwrócił pustą odpowiedź - spróbuj ponownie.");
        }

        var analysis = new AiAnalysis
        {
            OwnerUserId = userId,
            InstrumentId = instrumentId,
            CreatedAtUtc = clock.UtcNow,
            Provider = connection.Provider,
            Model = completion.Model.Length > 0 ? completion.Model : connection.Model,
            Scenario = scenario.Id,
            Question = question,
            IncludedPosition = includePosition,
            Answer = text,
            InputTokens = completion.InputTokens,
            OutputTokens = completion.OutputTokens,
            DurationMs = (int)Math.Min(stopwatch.ElapsedMilliseconds, int.MaxValue),
        };
        await repository.AddAsync(analysis, KeepPerInstrument, ct);
        logger.LogInformation("Analiza AI ({Scenario}) waloru {InstrumentId}: {Provider} {Model}, {InputTokens} + {OutputTokens} tokenów, {Duration} ms",
            scenario.Id, instrumentId, analysis.Provider, analysis.Model, analysis.InputTokens, analysis.OutputTokens, analysis.DurationMs);
        return Result(analysis);
    }

    public async Task<IReadOnlyList<AiAnalysisInfo>> GetHistoryAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        (await repository.GetForInstrumentAsync(userId, instrumentId, ct)).Select(Info).ToList();

    public async Task<AiAnalysisResult?> GetAnalysisAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        await repository.GetAsync(userId, id, ct) is { } analysis ? Result(analysis) : null;

    public async Task DeleteAnalysisAsync(Guid userId, Guid id, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await repository.DeleteAsync(userId, id, ct);
    }

    // ---------------------------------------------------------------- pomocnicze

    private async Task<AiConnection?> ConnectionAsync(Guid userId, CancellationToken ct)
    {
        var view = await GetSettingsAsync(userId, ct);
        if (!view.IsConfigured)
        {
            return null;
        }

        var current = view.Current;
        var key = await settings.GetUserSettingAsync(userId, SettingKeys.AiApiKey(current.Provider), ct);
        return new AiConnection(current.Provider, key, current.Model, current.BaseUrl, view.Effort);
    }

    private async Task<JsonObject> BuildDatasetAsync(Guid userId, Guid instrumentId, bool includePosition, CancellationToken ct)
    {
        var instrument = await catalog.GetAsync(userId, instrumentId, ct) ?? throw new DomainException("Nie znaleziono waloru.");
        var today = clock.Today;
        var from = today.AddYears(-HistoryYears).AddDays(-7);
        var history = await catalog.GetHistoryAsync(userId, instrumentId, from, null, ct);

        // Wycena spółki razem z jej danymi (wyniki kwartalne) z jednego odczytu, z historią notowań przeczytaną wyżej - bez drugiego odczytu.
        var view = instrument.Type == InstrumentType.Stock ? await valuation.GetAsync(userId, instrumentId, (from, history), ct) : null;
        var company = view is { DataStatus: ValuationDataStatus.Ready } ? view.Company : null;
        var insights = instrument.Type == InstrumentType.Stock ? await eulerpoolInsights.GetCachedCompanyAsync(instrument, ct) : null;

        AiPosition? position = null;
        if (includePosition)
        {
            // Zawsze własny portfel - przy oglądaniu cudzego udostępnienia jego dane nie trafiają do dostawcy AI z kluczem oglądającego.
            var snapshot = await portfolio.GetSnapshotAsync(userId, userId, ct);
            if (snapshot.AggregatedHoldings.FirstOrDefault(h => h.Instrument.Id == instrumentId) is { } holding)
            {
                var kinds = snapshot.Holdings.Where(h => h.Instrument.Id == instrumentId).Select(h => h.Wrapper.DisplayName()).Distinct().ToList();
                position = new AiPosition(holding.Quantity, holding.AveragePrice, holding.ValuePln, holding.CostPln, holding.WeightPercent,
                    holding.FirstPurchase, kinds);
            }
        }

        var quoteTime = instrument.LastPriceTimeUtc is { } at ? clock.ToLocal(at) : (DateTime?)null;
        return AiDataset.Build(new AiDatasetInput(instrument, history, today, quoteTime, view, company, includePosition, position, insights));
    }

    private static AiAnalysisInfo Info(AiAnalysis a) =>
        new(a.Id, a.CreatedAtUtc, a.Scenario, AiScenarios.NameOf(a.Scenario), a.Question, a.Provider, a.Model, a.IncludedPosition,
            a.InputTokens, a.OutputTokens, a.DurationMs);

    private static AiAnalysisResult Result(AiAnalysis a) => new(Info(a), AiAnswer.TryParse(a.Answer), a.Answer);

    /// <summary>Końcówka klucza do rozpoznania, który jest zapisany (np. „…a1b2”).</summary>
    private static string? Hint(string? key) => key is { Length: >= 12 } ? "…" + key[^4..] : key is null ? null : "…";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:/@+\-]{0,199}$")]
    private static partial Regex ModelName();

    /// <summary>Nazwa modelu: litery, cyfry i znaki spotykane w nazwach (np. „anthropic/claude-opus-5-5”, „llama3.1:8b”); pusta - domyślny model.</summary>
    public static string NormalizeModel(AiProvider provider, string? model)
    {
        model = model?.Trim() ?? string.Empty;
        if (provider == AiProvider.Gemini && model.StartsWith("models/", StringComparison.Ordinal))
        {
            model = model["models/".Length..];
        }

        if (model.Length == 0)
        {
            model = provider.DefaultModel();
        }

        if (model.Length == 0)
        {
            throw new DomainException("Podaj nazwę modelu (np. z listy pobranej z serwera).");
        }

        if (!ModelName().IsMatch(model) || (provider == AiProvider.Gemini && model.Contains('/', StringComparison.Ordinal)))
        {
            throw new DomainException("Nazwa modelu może zawierać tylko litery, cyfry i znaki . _ - : / @ + (np. claude-opus-5-5).");
        }

        return model;
    }

    /// <summary>Klucz API: bez spacji i znaków sterujących (trafia do nagłówka zapytania), rozsądnej długości.</summary>
    public static string NormalizeKey(string key)
    {
        key = key.Trim();
        if (key.Length is < 8 or > 500 || key.Any(c => c is <= ' ' or > '~'))
        {
            throw new DomainException("Klucz API wygląda na niepełny albo zawiera spacje - wklej go w całości.");
        }

        return key;
    }

    /// <summary>
    /// Adres serwera zgodnego z OpenAI (np. https://openrouter.ai/api/v1, http://192.168.1.10:11434/v1): http albo https, bez danych logowania
    /// w adresie i bez adresów usług metadanych chmury (169.254.x.x) - zapytania wysyła serwer aplikacji.
    /// </summary>
    public static string NormalizeBaseUrl(string? url)
    {
        url = url?.Trim().TrimEnd('/') ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new DomainException("Podaj adres serwera zgodnego z OpenAI, np. https://openrouter.ai/api/v1 albo http://192.168.1.10:11434/v1.");
        }

        if (uri.Host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && IsLinkLocal(ip)))
        {
            throw new DomainException("Ten adres nie może być serwerem AI.");
        }

        return url;
    }

    /// <summary>Adres lokalny łącza (169.254.x.x, fe80::) - tam są usługi metadanych chmury; serwer AI nie może tam prowadzić.</summary>
    public static bool IsLinkLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        return ip.AddressFamily == AddressFamily.InterNetwork ? ip.GetAddressBytes() is [169, 254, ..] : ip.IsIPv6LinkLocal;
    }
}
