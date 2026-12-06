using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Ai;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Ai;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Analiza waloru przez AI (Opis.txt pkt 36): klucz API każdego użytkownika osobno (i osobno dla każdego dostawcy, zaszyfrowany jego kluczem),
/// dane waloru ze wskaźnikami technicznymi, pozycja tylko po zaznaczeniu, odpowiedź w ustalonym formacie zapisana w historii.
/// </summary>
public sealed class AiAnalysisServiceTests
{
    private const string ClaudeKey = "sk-ant-api03-test-key-0000abcd";
    private const string OpenAiKey = "sk-proj-test-key-1111wxyz";

    private static async Task<(Domain.Users.User Jan, Instrument Abc)> SetupAsync(TestHost host)
    {
        var jan = await host.RegisterAsync("jan");
        await host.OpenKeysAsync(jan); // szyfrowanie włączone także w zwykłym przebiegu - klucz API i odpowiedzi w pakiecie
        var abc = await host.AddInstrumentAsync("ABC.WA", 120m, "PLN", exchange: "WSE", previousClose: 118m, name: "Abc SA");
        var start = TestHost.Today.AddDays(-300);
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Enumerable.Range(0, 300).Select(i =>
        {
            var close = Math.Round(80m + i * 0.12m + (decimal)(3 * Math.Sin(i / 5d)), 2);
            return new PricePoint { InstrumentId = abc.Id, Date = start.AddDays(i), Close = close, Open = close - 0.5m, High = close + 1, Low = close - 1, Volume = 10_000 + i };
        }).ToList());
        return (jan, abc);
    }

    [Fact]
    public async Task Each_user_has_own_key_per_provider_kept_sealed_and_inputs_are_validated()
    {
        using var host = new TestHost();
        var (jan, _) = await SetupAsync(host);
        var anna = await host.RegisterAsync("anna");
        var ai = host.AiAnalysis;

        var empty = await ai.GetSettingsAsync(jan.Id);
        Assert.Equal((AiProvider.Anthropic, false, "claude-opus-5-5"), (empty.Active, empty.IsConfigured, empty.Current.Model));
        await Assert.ThrowsAsync<DomainException>(() => ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, null, null))); // bez klucza

        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, "", $"  {ClaudeKey} "));
        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.OpenAi, "gpt-6-astra", OpenAiKey));
        var saved = await ai.GetSettingsAsync(jan.Id);
        Assert.Equal((AiProvider.OpenAi, true), (saved.Active, saved.IsConfigured));
        Assert.Equal((true, "…abcd", "claude-opus-5-5"), (saved.Of(AiProvider.Anthropic).HasKey, saved.Of(AiProvider.Anthropic).KeyHint, saved.Of(AiProvider.Anthropic).Model));
        Assert.False((await ai.GetSettingsAsync(anna.Id)).IsConfigured); // klucz Jana nie jest kluczem Anny

        // Powrót do Claude bez wpisywania klucza - zostaje zapisany; klucz tylko w pakiecie zaszyfrowanym kluczem profilu Jana.
        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, "claude-sonnet-5-5", null));
        Assert.Equal((AiProvider.Anthropic, "claude-sonnet-5-5"), ((await ai.GetSettingsAsync(jan.Id)).Active, (await ai.GetSettingsAsync(jan.Id)).Current.Model));
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            var row = await db.UserSettings.AsNoTracking().SingleAsync(s => s.OwnerUserId == jan.Id && s.Key == SettingKeys.AiApiKey(AiProvider.Anthropic));
            Assert.Equal((string.Empty, true), (row.Value, SealedValue.IsSealed(row.Sealed)));
        }

        // Sprawdzenie klucza listą modeli (bez kosztów) - wpisanym albo zapisanym.
        Assert.Equal(2, (await ai.ListModelsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, null, null))).Count);
        Assert.Equal(ClaudeKey, host.Ai.ModelRequests[^1].ApiKey);
        host.Ai.Failure = new AiClientException(AiFailure.InvalidKey, "Claude (Anthropic) odrzucił klucz API.");
        await Assert.ThrowsAsync<DomainException>(() => ai.ListModelsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, null, "sk-ant-zly-klucz-123")));
        host.Ai.Failure = null;

        await Assert.ThrowsAsync<DomainException>(() => ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, null, "sk ant z spacja")));
        await Assert.ThrowsAsync<DomainException>(() => ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, "zły model!", null)));
        await Assert.ThrowsAsync<DomainException>(() => ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.OpenAiCompatible, "llama3.1:8b", null, "ftp://serwer/v1")));
        await Assert.ThrowsAsync<DomainException>(() => ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.OpenAiCompatible, "llama3.1:8b", null, "http://169.254.169.254/v1")));
        await Assert.ThrowsAsync<DomainException>(() => ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.OpenAiCompatible, "", null, "http://192.168.1.10:11434/v1")));

        // Serwer zgodny z OpenAI (np. Ollama) - bez klucza, z adresem i nazwą modelu.
        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.OpenAiCompatible, "llama3.1:8b", null, "http://192.168.1.10:11434/v1/"));
        var local = await ai.GetSettingsAsync(jan.Id);
        Assert.Equal((true, "http://192.168.1.10:11434/v1", "llama3.1:8b"), (local.IsConfigured, local.Current.BaseUrl, local.Current.Model));

        await ai.RemoveKeyAsync(jan.Id, AiProvider.Anthropic);
        Assert.False((await ai.GetSettingsAsync(jan.Id)).Of(AiProvider.Anthropic).HasKey);

        // Konto demonstracyjne jest wspólne - bez własnych kluczy i analiz.
        var demo = await host.RegisterAsync("demo");
        demo.IsDemo = true;
        await host.Get<IUserRepository>().UpdateAsync(demo);
        await Assert.ThrowsAsync<Common.AccessDeniedException>(() => ai.SaveSettingsAsync(demo.Id, new AiSettingsInput(AiProvider.Anthropic, null, ClaudeKey)));
    }

    [Fact]
    public async Task Analysis_sends_quotes_and_indicators_adds_the_position_only_when_asked_and_keeps_answers_in_history()
    {
        using var host = new TestHost();
        var (jan, abc) = await SetupAsync(host);
        var account = await host.CreateAccountAsync(jan.Id, "Konto emerytalne", wrapper: AccountWrapper.Ike);
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 6, 1));
        await host.TradeAsync(jan.Id, account, abc, TransactionType.Buy, 10, 100m, new DateTime(2025, 6, 2));
        var ai = host.AiAnalysis;

        await Assert.ThrowsAsync<DomainException>(() => ai.AnalyzeAsync(jan.Id, abc.Id, "technical", null, false)); // nic nie ustawione
        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, null, ClaudeKey));

        var technical = await ai.AnalyzeAsync(jan.Id, abc.Id, "technical", "to pytanie nie trafi do modelu", false);
        var request = Assert.Single(host.Ai.Requests);
        Assert.Equal((AiProvider.Anthropic, "claude-opus-5-5", ClaudeKey, AiEffort.Thorough),
            (request.Connection.Provider, request.Connection.Model, request.Connection.ApiKey, request.Connection.Effort));
        Assert.Equal((AiPrompts.System, AiPrompts.SchemaName), (request.SystemPrompt, request.SchemaName));
        var prompt = request.UserPrompt;
        Assert.Contains("ZADANIE: Przeprowadź analizę techniczną", prompt, StringComparison.Ordinal);
        foreach (var expected in new[] { "\"symbol_notowan\":\"ABC.WA\"", "\"kurs\":120", "\"rsi14\":", "\"sma200\":", "\"macd_histogram\":", "\"atr14\":",
                     "\"stopy_zwrotu_proc\":{", "\"notowania_dzienne\":{\"kolumny\":[\"data\",\"otwarcie\",\"maksimum\",\"minimum\",\"zamkniecie\",\"wolumen\"]",
                     "\"notowania_tygodniowe\":", "\"notowania_miesieczne\":", "Ostatnia sesja (2025-10-15) pochodzi z kursu bieżącego" })
        {
            Assert.Contains(expected, prompt, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("pozycja_uzytkownika", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("PYTANIE", prompt, StringComparison.Ordinal);
        Assert.Equal(("Analiza techniczna", "claude-opus-5-5-20261101", 5_000, 1_200), (technical.Info.ScenarioName, technical.Info.Model, technical.Info.InputTokens, technical.Info.OutputTokens));
        var answer = technical.Answer!;
        Assert.Equal((AiTone.Positive, 1, 2), (answer.Tone, answer.Sections.Count, answer.Levels.Count));
        Assert.Equal(new AiLevel(AiLevelKind.Support, 95.5m, "dołek z października"), answer.Levels[0]);

        // Ocena pozycji - tylko z zaznaczonym dołączeniem; w danych ilość, średnia cena i rodzaj konta, bez nazwy konta. Szybsza analiza z ustawień.
        await Assert.ThrowsAsync<DomainException>(() => ai.AnalyzeAsync(jan.Id, abc.Id, AiScenarios.Position, null, false));
        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Anthropic, null, null, Effort: AiEffort.Fast));
        Assert.Equal(AiEffort.Fast, (await ai.GetSettingsAsync(jan.Id)).Effort);
        host.Time.Advance(TimeSpan.FromMinutes(1));
        await ai.AnalyzeAsync(jan.Id, abc.Id, AiScenarios.Position, null, true);
        Assert.Equal(AiEffort.Fast, host.Ai.Requests[^1].Connection.Effort);
        var withPosition = host.Ai.Requests[^1].UserPrompt;
        Assert.Contains("\"pozycja_uzytkownika\":{\"ilosc\":10,\"srednia_cena_zakupu\":100,", withPosition, StringComparison.Ordinal);
        Assert.Contains("\"rodzaje_kont\":[\"IKE\"]", withPosition, StringComparison.Ordinal);
        Assert.DoesNotContain("Konto emerytalne", withPosition, StringComparison.Ordinal);

        // Własne pytanie - wymagane; odpowiedź spoza formatu zostaje jako tekst.
        await Assert.ThrowsAsync<DomainException>(() => ai.AnalyzeAsync(jan.Id, abc.Id, AiScenarios.Custom, "  ", false));
        host.Ai.Response = "Nie znam przyszłości, ale **trend** jest wzrostowy.";
        host.Time.Advance(TimeSpan.FromMinutes(1));
        var custom = await ai.AnalyzeAsync(jan.Id, abc.Id, AiScenarios.Custom, "Czy spółka płaci dywidendę?", false);
        Assert.Contains("PYTANIE UŻYTKOWNIKA: Czy spółka płaci dywidendę?", host.Ai.Requests[^1].UserPrompt, StringComparison.Ordinal);
        Assert.Null(custom.Answer);
        Assert.Equal("Nie znam przyszłości, ale **trend** jest wzrostowy.", custom.Text);

        // Błąd dostawcy - komunikat dla użytkownika, nic nie trafia do historii.
        host.Ai.Failure = new AiClientException(AiFailure.RateLimited, "Przekroczony limit zapytań.");
        await Assert.ThrowsAsync<AiClientException>(() => ai.AnalyzeAsync(jan.Id, abc.Id, "summary", null, false));
        host.Ai.Failure = null;

        var history = await ai.GetHistoryAsync(jan.Id, abc.Id);
        Assert.Equal(["Własne pytanie", "Moja pozycja", "Analiza techniczna"], history.Select(h => h.ScenarioName));
        Assert.Equal(("Czy spółka płaci dywidendę?", true), (history[0].Question, history[1].IncludedPosition));
        Assert.Equal((answer.Summary, 2), ((await ai.GetAnalysisAsync(jan.Id, history[2].Id))!.Answer!.Summary, answer.Levels.Count));
        Assert.Empty(await ai.GetHistoryAsync((await host.RegisterAsync("anna")).Id, abc.Id));

        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.All(await db.AiAnalyses.AsNoTracking().ToListAsync(), a => Assert.Equal((string.Empty, (string?)null, true), (a.Answer, a.Question, SealedValue.IsSealed(a.Sealed))));
        }

        await ai.DeleteAnalysisAsync(jan.Id, history[0].Id);
        Assert.Equal(2, (await ai.GetHistoryAsync(jan.Id, abc.Id)).Count);

        // Podgląd danych przed wysłaniem - ten sam zestaw, sformatowany.
        var preview = await ai.PreviewDataAsync(jan.Id, abc.Id, includePosition: false);
        Assert.Contains("\"wskazniki_techniczne\": {", preview, StringComparison.Ordinal);
    }

    [Fact]
    public async Task History_keeps_the_latest_analyses_and_disappears_with_the_instrument()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var (jan, abc) = await SetupAsync(host);
        var xyz = await host.AddInstrumentAsync("XYZ", 50m, "USD");
        var ai = host.AiAnalysis;
        await ai.SaveSettingsAsync(jan.Id, new AiSettingsInput(AiProvider.Gemini, null, "AIzaSy-test-key-123456"));

        for (var i = 0; i < AiAnalysisService.KeepPerInstrument + 2; i++)
        {
            host.Time.Advance(TimeSpan.FromMinutes(1));
            await ai.AnalyzeAsync(jan.Id, abc.Id, "explain", null, false);
        }

        var history = await ai.GetHistoryAsync(jan.Id, abc.Id);
        Assert.Equal(AiAnalysisService.KeepPerInstrument, history.Count);
        Assert.Equal((AiProvider.Gemini, "gemini-4-argon-20261101"), (history[0].Provider, history[0].Model));
        Assert.True(history[0].CreatedAtUtc > history[^1].CreatedAtUtc);

        await ai.AnalyzeAsync(jan.Id, xyz.Id, "explain", null, false);
        Assert.Contains("Brak prognoz i wyników spółki", host.Ai.Requests[^1].UserPrompt, StringComparison.Ordinal);
        await host.Instruments.DeleteAsync(admin.Id, xyz.Id);
        Assert.Empty(await ai.GetHistoryAsync(jan.Id, xyz.Id));
        Assert.Equal(AiAnalysisService.KeepPerInstrument, (await ai.GetHistoryAsync(jan.Id, abc.Id)).Count);
    }

    [Fact]
    public async Task Stock_dataset_has_the_valuation_with_the_latest_quarterly_results()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var (jan, _) = await SetupAsync(host);
        var xyz = await host.AddInstrumentAsync("XYZ", 100m, "USD");
        var from = TestHost.Today.AddYears(-AiAnalysisService.HistoryYears).AddDays(-7);
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Enumerable.Range(0, TestHost.Today.DayNumber - from.DayNumber + 1).Select(from.AddDays)
            .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Select(d => new PricePoint { InstrumentId = xyz.Id, Date = d, Close = 100m }).ToList());
        host.Fundamentals.Data["XYZ"] = ValuationServiceTests.Company();
        await host.Settings.SetAlphaVantageKeyAsync(admin.Id, "TESTKEY12345");
        await host.Valuation.RefreshAsync(admin.Id, xyz.Id);

        var preview = await host.AiAnalysis.PreviewDataAsync(jan.Id, xyz.Id, includePosition: false);

        // Wycena z mnożnikami z historii notowań (P/E 25 przy kursie 100 i zysku 4 rocznie) i ostatnie kwartały z danych spółki.
        using var dataset = System.Text.Json.JsonDocument.Parse(preview);
        var valuation = dataset.RootElement.GetProperty("wycena");
        Assert.InRange(valuation.GetProperty("pe_historia_mediana").GetDecimal(), 24.7m, 25.3m);
        var quarters = valuation.GetProperty("wyniki_kwartalne");
        Assert.Equal((AiDataset.Quarters, "2025-09-30"), (quarters.GetArrayLength(), quarters[0].GetProperty("koniec_kwartalu").GetString()));
        Assert.DoesNotContain("Brak prognoz i wyników spółki", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void Answers_are_read_leniently_and_formatted_without_markup()
    {
        var wrapped = AiAnswer.TryParse("Oto analiza:\n```json\n{\"summary\":\"Krótko.\",\"tone\":\"bearish\",\"levels\":[{\"kind\":\"resistance\",\"price\":\"1 234,50 zł\",\"comment\":\"\"}],"
                                         + "\"sygnaly\":[{\"nazwa\":\"RSI\",\"wartosc\":71.5,\"wydzwiek\":\"negatywny\",\"komentarz\":\"wykupienie\"}],}\n```\nPowodzenia!");
        Assert.NotNull(wrapped);
        Assert.Equal(("Krótko.", AiTone.Negative), (wrapped.Summary, wrapped.Tone));
        Assert.Equal(new AiLevel(AiLevelKind.Resistance, 1234.50m, string.Empty), Assert.Single(wrapped.Levels));
        Assert.Equal(("71.5", AiTone.Negative), (wrapped.Signals[0].Value, wrapped.Signals[0].Tone));
        Assert.Null(AiAnswer.TryParse("Zwykły tekst bez JSON."));
        Assert.Null(AiAnswer.TryParse("{\"inne\": 1}"));
        Assert.Null(AiAnswer.TryParse("{ niedokończony"));

        Assert.Equal([new AiTextRun("Kurs ", false), new AiTextRun("rośnie", true), new AiTextRun(", a **reszta", false)], AiText.Runs("Kurs **rośnie**, a **reszta"));
        Assert.Equal([new AiTextRun("<b>bez HTML</b>", false)], AiText.Runs("<b>bez HTML</b>")); // tekst, nie znaczniki - kodowanie robi Blazor

        var blocks = AiText.Blocks("# Ocena\n\nPierwsze zdanie\ndrugie zdanie.\n- punkt jeden\n* punkt dwa\n1. raz\n2. dwa\n```json\nKoniec.");
        Assert.Equal([AiBlockKind.Heading, AiBlockKind.Paragraph, AiBlockKind.Bullets, AiBlockKind.Numbered, AiBlockKind.Paragraph], blocks.Select(b => b.Kind));
        Assert.Equal("Pierwsze zdanie drugie zdanie.", blocks[1].Items[0]);
        Assert.Equal(["punkt jeden", "punkt dwa"], blocks[2].Items);
        Assert.Equal(["raz", "dwa"], blocks[3].Items);
    }

    [Fact]
    public void System_prompt_enforces_numeric_grounding_and_explicit_missing_data()
    {
        Assert.Contains("Reguła liczb", AiPrompts.System, StringComparison.Ordinal);
        Assert.Contains("poza danymi z programu", AiPrompts.System, StringComparison.Ordinal);
        Assert.Contains("brak w danych", AiPrompts.System, StringComparison.Ordinal);
    }
}
