using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Ai;

namespace FinTeczka.Infrastructure.Ai;

/// <summary>
/// Klient modeli AI przez HTTP (bez pakietów dostawców): Claude - Messages API (odpowiedź strumieniem), OpenAI i serwery zgodne - Chat Completions, Gemini -
/// generateContent (dokładność analizy - wysiłek Claude z ustawień użytkownika). Odpowiedź w ustalonym formacie JSON wymuszana schematem, gdy dostawca i model to obsługują (Claude, OpenAI), w pozostałych
/// przypadkach trybem JSON albo samą instrukcją. Klucz trafia tylko do nagłówka zapytania - nie do adresu, logów ani komunikatów błędów.
/// </summary>
public sealed class AiClient(HttpClient http) : IAiClient
{
    public const string HttpClientName = "AiProviders";
    /// <summary>Wersja Messages API - bez parametrów próbkowania (temperature, top_p, top_k), których ta wersja nie przyjmuje.</summary>
    internal const string AnthropicVersion = "2026-10-21";
    /// <summary>Tryb zapasowego modelu po odmowie wybranego (server-side fallback, forma „default”).</summary>
    internal const string AnthropicFallbackBeta = "server-side-fallback-2026-07-01";
    /// <summary>Domyślny limit tokenów odpowiedzi Claude - myślenie wlicza się do limitu, więc z zapasem na długie myślenie przy wysiłku „high”.</summary>
    internal const int AnthropicMaxOutputTokens = 32_000;
    /// <summary>Domyślny limit tokenów odpowiedzi pozostałych dostawców (zapytania bez strumieniowania).</summary>
    internal const int DefaultMaxOutputTokens = 16_000;

    private static readonly Uri AnthropicApi = new("https://api.anthropic.com/v1/");
    private static readonly Uri OpenAiApi = new("https://api.openai.com/v1/");
    private static readonly Uri GeminiApi = new("https://generativelanguage.googleapis.com/v1beta/");

    /// <summary>Przerwa przed jedną ponowną próbą po przeciążeniu albo błędzie serwera (bez nagłówka Retry-After).</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>Najdłuższe czekanie z nagłówka Retry-After - dłuższe oznacza błąd od razu (użytkownik czeka przy ekranie).</summary>
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(10);

    /// <summary>Łączny limit czasu odpowiedzi Claude (z ponowieniem) - HttpClient.Timeout przy strumieniu obejmuje tylko czekanie na nagłówki.</summary>
    internal TimeSpan AnthropicStreamTimeout { get; init; } = TimeSpan.FromMinutes(10);

    public Task<AiCompletion> CompleteAsync(AiRequest request, CancellationToken ct = default) => request.Connection.Provider switch
    {
        AiProvider.Anthropic => AnthropicAsync(request, ct),
        AiProvider.OpenAi => OpenAiAsync(request, compatible: false, ct),
        AiProvider.OpenAiCompatible => OpenAiAsync(request, compatible: true, ct),
        AiProvider.Gemini => GeminiAsync(request, ct),
        _ => throw new AiClientException(AiFailure.BadRequest, "Nieznany dostawca AI."),
    };

    public async Task<IReadOnlyList<AiModelInfo>> ListModelsAsync(AiConnection connection, CancellationToken ct = default)
    {
        switch (connection.Provider)
        {
            case AiProvider.Anthropic:
            {
                using var doc = await SendAsync(() => Get(new Uri(AnthropicApi, "models?limit=1000"), m => AnthropicHeaders(m, connection.ApiKey)), connection, ct);
                return Items(doc.RootElement, "data")
                    .OrderByDescending(m => Str(m, "created_at"), StringComparer.Ordinal)
                    .Select(m => new AiModelInfo(Str(m, "id") ?? string.Empty, Str(m, "display_name")))
                    .Where(m => m.Id.Length > 0).ToList();
            }

            case AiProvider.Gemini:
            {
                using var doc = await SendAsync(() => Get(new Uri(GeminiApi, "models?pageSize=1000"), m => m.Headers.Add("x-goog-api-key", connection.ApiKey ?? string.Empty)),
                    connection, ct);
                return Items(doc.RootElement, "models")
                    .Where(m => Items(m, "supportedGenerationMethods").Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "generateContent"))
                    .Select(m => new AiModelInfo((Str(m, "name") ?? string.Empty).Replace("models/", string.Empty, StringComparison.Ordinal), Str(m, "displayName")))
                    .Where(m => m.Id.Length > 0)
                    .OrderByDescending(m => m.Id, StringComparer.Ordinal).ToList();
            }

            default:
            {
                var compatible = connection.Provider == AiProvider.OpenAiCompatible;
                using var doc = await SendAsync(() => Get(new Uri(OpenAiBase(connection), "models"), m => Bearer(m, connection.ApiKey)), connection, ct);
                var all = Items(doc.RootElement, "data")
                    .Select(m => (Id: Str(m, "id") ?? string.Empty, Created: m.TryGetProperty("created", out var c) && c.TryGetInt64(out var t) ? t : 0))
                    .Where(m => m.Id.Length > 0).ToList();
                // OpenAI zwraca też modele do obrazów, mowy i wektorów - do wyboru tylko czatowe (gdyby filtr nic nie zostawił - wszystkie).
                var chat = compatible ? all : all.Where(m => IsOpenAiChatModel(m.Id)).ToList();
                return (chat.Count > 0 ? chat : all)
                    .OrderByDescending(m => m.Created).ThenBy(m => m.Id, StringComparer.Ordinal)
                    .Select(m => new AiModelInfo(m.Id, null)).ToList();
            }
        }
    }

    // ---------------------------------------------------------------- Claude (Messages API)

    /// <summary>
    /// Claude odpowiada strumieniem - długie myślenie (wysiłek „high”) nie zrywa zapytania na limicie HttpClienta, który przy strumieniu obejmuje tylko
    /// czekanie na nagłówki; całą odpowiedź (z ponowieniem) ogranicza własny łączny limit czasu.
    /// </summary>
    private async Task<AiCompletion> AnthropicAsync(AiRequest request, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(AnthropicStreamTimeout);
        try
        {
            return await AnthropicStreamAsync(request, limit.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new AiClientException(AiFailure.Timeout, $"Model nie skończył odpowiedzi w ciągu {AnthropicStreamTimeout.TotalMinutes:0} minut - spróbuj ponownie "
                + "albo w Ustawieniach → Asystent AI wybierz szybką analizę lub inny model.", ex);
        }
    }

    private async Task<AiCompletion> AnthropicStreamAsync(AiRequest request, CancellationToken ct)
    {
        var model = request.Connection.Model;
        var format = AnthropicModels.SupportsStructuredOutputs(model);
        var fallback = AnthropicModels.SupportsServerFallback(model);
        while (true)
        {
            var body = new JsonObject
            {
                ["model"] = model,
                ["max_tokens"] = request.MaxOutputTokens ?? AnthropicMaxOutputTokens,
                ["system"] = request.SystemPrompt,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = request.UserPrompt }),
                ["stream"] = true,
            };
            if (AnthropicModels.SupportsAdaptiveThinking(model))
            {
                body["thinking"] = new JsonObject { ["type"] = "adaptive" };
            }

            var output = new JsonObject();
            if (AnthropicModels.SupportsEffort(model))
            {
                output["effort"] = request.Connection.Effort.ApiValue();
            }

            if (format)
            {
                output["format"] = new JsonObject { ["type"] = "json_schema", ["schema"] = JsonNode.Parse(request.Schema.GetRawText()) };
            }

            if (output.Count > 0)
            {
                body["output_config"] = output;
            }

            if (fallback)
            {
                body["fallbacks"] = "default";
            }

            var withFallback = fallback;
            AnthropicReply reply;
            try
            {
                reply = await SendAsync(() => Post(new Uri(AnthropicApi, "messages"), body, m =>
                {
                    AnthropicHeaders(m, request.Connection.ApiKey);
                    if (withFallback)
                    {
                        m.Headers.Add("anthropic-beta", AnthropicFallbackBeta);
                    }
                }), request.Connection, HttpCompletionOption.ResponseHeadersRead, ReadAnthropicStreamAsync, ct);
            }
            catch (AiClientException ex) when (ex.Failure == AiFailure.BadRequest && (fallback || format))
            {
                // Model albo konto bez obsługi zapasowego modelu lub wymuszonego formatu - ponownie bez nich (format opisuje instrukcja).
                if (fallback && Mentions(ex, "fallback", "anthropic-beta"))
                {
                    fallback = false;
                    continue;
                }

                if (format && Mentions(ex, "output_config", "format", "schema"))
                {
                    format = false;
                    continue;
                }

                throw;
            }

            if (reply.StopReason == "refusal")
            {
                throw new AiClientException(AiFailure.Refused, "Model odmówił odpowiedzi (zasady bezpieczeństwa dostawcy"
                    + (reply.Category is null ? string.Empty : $", kategoria: {reply.Category}") + ") - spróbuj innego sformułowania albo innego modelu.");
            }

            if (reply.StopReason == "max_tokens")
            {
                throw Truncated();
            }

            return new AiCompletion(reply.Text, reply.Model ?? model, reply.InputTokens, reply.OutputTokens);
        }
    }

    /// <summary>Odpowiedź Claude złożona ze strumienia: tekst bloków „text”, model, powód zakończenia (z kategorią odmowy) i zużyte tokeny.</summary>
    private sealed record AnthropicReply(string Text, string? Model, string? StopReason, string? Category, int InputTokens, int OutputTokens);

    /// <summary>Zdarzenie „error” w strumieniu Claude: kod HTTP, któremu odpowiada typ błędu, i czy model zaczął już odpowiadać (message_start).</summary>
    private sealed class StreamError(int status, string? providerMessage, bool started) : Exception(providerMessage)
    {
        public int Status { get; } = status;
        public string? ProviderMessage { get; } = providerMessage;
        public bool Started { get; } = started;
    }

    /// <summary>
    /// Składa odpowiedź Claude ze zdarzeń strumienia (SSE): message_start - model i tokeny wejścia; content_block_start i content_block_delta - tekst
    /// tylko z bloków „text” (myślenie pomijane), blok „fallback” - zapasowy model, który przejął odpowiedź; message_delta - powód zakończenia
    /// i tokeny wyjścia; message_stop - koniec; error - błąd dostawcy w trakcie strumienia.
    /// </summary>
    private static async Task<AnthropicReply> ReadAnthropicStreamAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = new StringBuilder();
        var textBlocks = new HashSet<int>();
        var usage = new Dictionary<string, int>(StringComparer.Ordinal);
        string? model = null, stop = null, category = null;
        bool events = false, started = false;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await foreach (var data in SseDataAsync(reader, ct))
            {
                using var doc = Parse(data);
                var e = doc.RootElement;
                events = true;
                switch (Str(e, "type"))
                {
                    case "message_start":
                        started = true;
                        model = Str(Obj(e, "message"), "model");
                        ReadUsage(Obj(Obj(e, "message"), "usage"), usage);
                        break;
                    case "content_block_start":
                        var block = Obj(e, "content_block");
                        switch (Str(block, "type"))
                        {
                            case "text":
                                textBlocks.Add(Int(e, "index"));
                                text.Append(Str(block, "text"));
                                break;
                            case "fallback":
                                // Odmowa w trakcie odpowiedzi - zapasowy model dokańcza tekst, więc w historii model, który ją skończył.
                                model = Str(Obj(block, "to"), "model") ?? model;
                                break;
                        }

                        break;
                    case "content_block_delta":
                        var delta = Obj(e, "delta");
                        if (Str(delta, "type") == "text_delta" && textBlocks.Contains(Int(e, "index")))
                        {
                            text.Append(Str(delta, "text"));
                        }

                        break;
                    case "message_delta":
                        stop = Str(Obj(e, "delta"), "stop_reason") ?? stop;
                        category = Str(Obj(Obj(e, "delta"), "stop_details"), "category") ?? category;
                        ReadUsage(Obj(e, "usage"), usage);
                        break;
                    case "message_stop":
                        return Reply();
                    case "error":
                        var error = Obj(e, "error");
                        throw new StreamError(StreamErrorStatus(Str(error, "type")), Str(error, "message"), started);
                }
            }
        }
        catch (IOException ex)
        {
            ct.ThrowIfCancellationRequested(); // przerwanie przez użytkownika albo łączny limit czasu
            throw new AiClientException(AiFailure.Network, "Połączenie z dostawcą AI zostało przerwane w trakcie odpowiedzi - spróbuj ponownie.", ex);
        }

        // Strumień bez message_stop: odpowiedź jest pełna tylko wtedy, gdy przyszedł już powód zakończenia.
        if (stop is not null)
        {
            return Reply();
        }

        throw events
            ? new AiClientException(AiFailure.Network, "Połączenie z dostawcą AI zostało przerwane przed końcem odpowiedzi - spróbuj ponownie.")
            : new AiClientException(AiFailure.InvalidResponse, "Dostawca AI zwrócił odpowiedź w nieoczekiwanym formacie (to nie strumień zdarzeń).");

        AnthropicReply Reply() => new(text.ToString(), model, stop, category,
            Tokens("input_tokens") + Tokens("cache_creation_input_tokens") + Tokens("cache_read_input_tokens"), Tokens("output_tokens"));

        int Tokens(string name) => usage.GetValueOrDefault(name);
    }

    /// <summary>Dane kolejnych zdarzeń SSE: linie „data:” do pustej linii; „event:”, „id:” i komentarze pomijane (typ zdarzenia jest w danych).</summary>
    private static async IAsyncEnumerable<string> SseDataAsync(StreamReader reader, [EnumeratorCancellation] CancellationToken ct)
    {
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line.AsSpan(line.StartsWith("data: ", StringComparison.Ordinal) ? 6 : 5));
            }
            else if (line.Length == 0 && data.Length > 0)
            {
                yield return data.ToString();
                data.Clear();
            }
        }
    }

    /// <summary>Liczniki tokenów ze zdarzenia - message_delta podaje je narastająco, więc nadpisują wcześniejsze wartości.</summary>
    private static void ReadUsage(JsonElement usage, Dictionary<string, int> counts)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var property in usage.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var count))
            {
                counts[property.Name] = count;
            }
        }
    }

    /// <summary>Kod HTTP odpowiadający typowi błędu ze strumienia - te same komunikaty i ponowienia co przy błędzie przed strumieniem.</summary>
    private static int StreamErrorStatus(string? type) => type switch
    {
        "invalid_request_error" => 400,
        "authentication_error" => 401,
        "billing_error" => 402,
        "permission_error" => 403,
        "not_found_error" => 404,
        "request_too_large" => 413,
        "rate_limit_error" => 429,
        "overloaded_error" => 529,
        _ => 500, // api_error i nieznane typy
    };

    private static void AnthropicHeaders(HttpRequestMessage message, string? key)
    {
        message.Headers.Add("x-api-key", key ?? string.Empty);
        message.Headers.Add("anthropic-version", AnthropicVersion);
    }

    // ---------------------------------------------------------------- OpenAI i serwery zgodne (Chat Completions)

    private enum JsonMode
    {
        Schema,
        Object,
        None,
    }

    private async Task<AiCompletion> OpenAiAsync(AiRequest request, bool compatible, CancellationToken ct)
    {
        // OpenAI - schemat ścisły; serwery zgodne - tryb JSON (schematy obsługują różnie). Odrzucony parametr - słabszy tryb.
        var mode = compatible ? JsonMode.Object : JsonMode.Schema;
        var connection = request.Connection;
        while (true)
        {
            var body = new JsonObject
            {
                ["model"] = connection.Model,
                ["messages"] = new JsonArray(
                    new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt },
                    new JsonObject { ["role"] = "user", ["content"] = request.UserPrompt }),
                [compatible ? "max_tokens" : "max_completion_tokens"] = request.MaxOutputTokens ?? DefaultMaxOutputTokens,
            };
            if (mode == JsonMode.Schema)
            {
                body["response_format"] = new JsonObject
                {
                    ["type"] = "json_schema",
                    ["json_schema"] = new JsonObject { ["name"] = request.SchemaName, ["strict"] = true, ["schema"] = JsonNode.Parse(request.Schema.GetRawText()) },
                };
            }
            else if (mode == JsonMode.Object)
            {
                body["response_format"] = new JsonObject { ["type"] = "json_object" };
            }

            JsonDocument doc;
            try
            {
                doc = await SendAsync(() => Post(new Uri(OpenAiBase(connection), "chat/completions"), body, m => Bearer(m, connection.ApiKey)), connection, ct);
            }
            catch (AiClientException ex) when (ex.Failure == AiFailure.BadRequest && mode != JsonMode.None && Mentions(ex, "response_format", "json_schema", "json_object", "json"))
            {
                mode = mode == JsonMode.Schema ? JsonMode.Object : JsonMode.None;
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                var choice = Items(root, "choices").FirstOrDefault();
                if (choice.ValueKind != JsonValueKind.Object || !choice.TryGetProperty("message", out var message))
                {
                    throw new AiClientException(AiFailure.InvalidResponse, "Dostawca AI zwrócił odpowiedź bez treści.");
                }

                if (Str(message, "refusal") is { Length: > 0 } refusal)
                {
                    throw new AiClientException(AiFailure.Refused, $"Model odmówił odpowiedzi: {Clip(refusal)}");
                }

                switch (Str(choice, "finish_reason"))
                {
                    case "length":
                        throw Truncated();
                    case "content_filter":
                        throw new AiClientException(AiFailure.Refused, "Filtr treści dostawcy zablokował odpowiedź - spróbuj innego sformułowania albo innego modelu.");
                }

                var text = message.TryGetProperty("content", out var content) ? content.ValueKind switch
                {
                    JsonValueKind.String => content.GetString() ?? string.Empty,
                    JsonValueKind.Array => string.Concat(content.EnumerateArray().Select(p => Str(p, "text"))),
                    _ => string.Empty,
                } : string.Empty;
                var usage = root.TryGetProperty("usage", out var u) ? u : default;
                return new AiCompletion(text, Str(root, "model") ?? connection.Model, Int(usage, "prompt_tokens"), Int(usage, "completion_tokens"));
            }
        }
    }

    private static Uri OpenAiBase(AiConnection connection) =>
        connection.Provider == AiProvider.OpenAiCompatible && connection.BaseUrl is { Length: > 0 } baseUrl
            ? new Uri(baseUrl.TrimEnd('/') + "/")
            : OpenAiApi;

    private static void Bearer(HttpRequestMessage message, string? key)
    {
        if (!string.IsNullOrEmpty(key))
        {
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
    }

    /// <summary>Modele OpenAI do czatu - bez modeli do obrazów, mowy, wektorów, moderacji i starych modeli uzupełniania tekstu.</summary>
    internal static bool IsOpenAiChatModel(string id)
    {
        string[] chat = ["gpt-", "chatgpt-", "o1", "o3", "o4", "o5"];
        string[] other = ["audio", "realtime", "tts", "transcribe", "image", "embedding", "moderation", "search", "instruct", "dall-e", "whisper"];
        return chat.Any(p => id.StartsWith(p, StringComparison.Ordinal)) && !other.Any(o => id.Contains(o, StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- Gemini (generateContent)

    private async Task<AiCompletion> GeminiAsync(AiRequest request, CancellationToken ct)
    {
        var connection = request.Connection;
        var body = new JsonObject
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = request.SystemPrompt }) },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = request.UserPrompt }),
            }),
            // Tryb JSON bez schematu (schematy Gemini mają własny dialekt) - pola odpowiedzi opisuje instrukcja systemowa.
            ["generationConfig"] = new JsonObject { ["responseMimeType"] = "application/json", ["maxOutputTokens"] = request.MaxOutputTokens ?? DefaultMaxOutputTokens },
        };
        var uri = new Uri(GeminiApi, $"models/{Uri.EscapeDataString(connection.Model)}:generateContent");
        using var doc = await SendAsync(() => Post(uri, body, m => m.Headers.Add("x-goog-api-key", connection.ApiKey ?? string.Empty)), connection, ct);
        var root = doc.RootElement;
        if (root.TryGetProperty("promptFeedback", out var feedback) && Str(feedback, "blockReason") is { } blocked)
        {
            throw new AiClientException(AiFailure.Refused, $"Gemini zablokował zapytanie ({blocked}) - spróbuj innego sformułowania.");
        }

        var candidate = Items(root, "candidates").FirstOrDefault();
        if (candidate.ValueKind != JsonValueKind.Object)
        {
            throw new AiClientException(AiFailure.InvalidResponse, "Gemini zwrócił odpowiedź bez treści.");
        }

        switch (Str(candidate, "finishReason"))
        {
            case "MAX_TOKENS":
                throw Truncated();
            case "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII":
                throw new AiClientException(AiFailure.Refused, "Gemini wstrzymał odpowiedź (zasady bezpieczeństwa) - spróbuj innego sformułowania albo innego modelu.");
        }

        var parts = candidate.TryGetProperty("content", out var content) ? Items(content, "parts") : [];
        var text = string.Concat(parts.Where(p => !(p.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True)).Select(p => Str(p, "text")));
        var usage = root.TryGetProperty("usageMetadata", out var u) ? u : default;
        return new AiCompletion(text, Str(root, "modelVersion") ?? connection.Model, Int(usage, "promptTokenCount"),
            Int(usage, "candidatesTokenCount") + Int(usage, "thoughtsTokenCount"));
    }

    // ---------------------------------------------------------------- HTTP i błędy

    private static HttpRequestMessage Get(Uri uri, Action<HttpRequestMessage> headers)
    {
        var message = new HttpRequestMessage(HttpMethod.Get, uri);
        headers(message);
        return message;
    }

    private static HttpRequestMessage Post(Uri uri, JsonObject body, Action<HttpRequestMessage> headers)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        headers(message);
        return message;
    }

    /// <summary>Wysyła zapytanie (nowe przy każdej próbie) i zwraca JSON odpowiedzi; jedna ponowna próba po przeciążeniu albo błędzie serwera.</summary>
    private Task<JsonDocument> SendAsync(Func<HttpRequestMessage> build, AiConnection connection, CancellationToken ct) =>
        SendAsync(build, connection, HttpCompletionOption.ResponseContentRead, async (response, token) => Parse(await response.Content.ReadAsStringAsync(token)), ct);

    /// <summary>
    /// Wysyła zapytanie (nowe przy każdej próbie) i odczytuje udaną odpowiedź; jedna ponowna próba po przeciążeniu albo błędzie serwera - także
    /// zgłoszonym w strumieniu, ale tylko zanim model zaczął odpowiadać (później ponowienie zapłaciłoby drugi raz za rozliczone już tokeny).
    /// </summary>
    private async Task<T> SendAsync<T>(Func<HttpRequestMessage> build, AiConnection connection, HttpCompletionOption completion,
        Func<HttpResponseMessage, CancellationToken, Task<T>> read, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var message = build();
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(message, completion, ct);
            }
            catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
            {
                throw new AiClientException(AiFailure.Timeout, "Dostawca AI nie odpowiedział na czas - spróbuj ponownie albo wybierz szybszy model.", ex);
            }
            catch (HttpRequestException ex)
            {
                throw new AiClientException(AiFailure.Network, $"Brak połączenia z dostawcą AI ({message.RequestUri?.Host}): {ex.Message}", ex);
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        return await read(response, ct);
                    }
                    catch (StreamError error) when (attempt == 0 && !error.Started && error.Status is 500 or 529)
                    {
                        await Task.Delay(RetryDelay, ct);
                        continue;
                    }
                    catch (StreamError error)
                    {
                        throw Failure(error.Status, error.ProviderMessage, connection);
                    }
                }

                var text = await response.Content.ReadAsStringAsync(ct);
                var status = (int)response.StatusCode;
                if (attempt == 0 && status is 429 or 500 or 502 or 503 or 504 or 529 && RetryWait(response) is { } wait)
                {
                    await Task.Delay(wait, ct);
                    continue;
                }

                throw Failure(status, ErrorMessage(text), connection, text);
            }
        }
    }

    /// <summary>Czas do ponownej próby: z Retry-After (najwyżej 10 s), bez niego - <see cref="RetryDelay"/>; null - nie ponawiać.</summary>
    private TimeSpan? RetryWait(HttpResponseMessage response)
    {
        var after = response.Headers.RetryAfter is { } retry
            ? retry.Delta ?? (retry.Date is { } date ? date - DateTimeOffset.UtcNow : null)
            : null;
        if (after is { } delay)
        {
            return delay <= MaxRetryAfter ? (delay < TimeSpan.Zero ? TimeSpan.Zero : delay) : null;
        }

        return response.StatusCode == HttpStatusCode.TooManyRequests ? null : RetryDelay;
    }

    /// <summary>
    /// Błąd po polsku; tekst od dostawcy tylko tam, gdzie pomaga (bez klucza - zamieniany na gwiazdki, gdyby dostawca go powtórzył).
    /// <paramref name="body"/> - cała treść odpowiedzi z błędem (rodzaj przekroczonego limitu przy HTTP 429).
    /// </summary>
    private static AiClientException Failure(int status, string? providerMessage, AiConnection connection, string? body = null)
    {
        var detail = providerMessage is null ? null : Clip(Mask(providerMessage, connection.ApiKey));
        var suffix = detail is null ? string.Empty : $" Dostawca: {detail}";
        var name = connection.Provider.DisplayName();
        return status switch
        {
            401 => new AiClientException(AiFailure.InvalidKey, $"{name} odrzucił klucz API - sprawdź go w Ustawieniach → Asystent AI."),
            400 when detail is not null && (detail.Contains("API key", StringComparison.OrdinalIgnoreCase) || detail.Contains("API_KEY", StringComparison.Ordinal)) =>
                new AiClientException(AiFailure.InvalidKey, $"{name} odrzucił klucz API - sprawdź go w Ustawieniach → Asystent AI."),
            402 => new AiClientException(AiFailure.NoCredit, $"Brak środków na koncie {name} - doładuj konto albo sprawdź limit wydatków.{suffix}"),
            403 => new AiClientException(AiFailure.NoAccess, $"Klucz nie ma dostępu do tego modelu albo funkcji.{suffix}"),
            404 => new AiClientException(AiFailure.ModelNotFound,
                $"{name} nie zna modelu „{connection.Model}” albo nie jest on dostępny dla tego klucza - wybierz model z listy w Ustawieniach → Asystent AI.{suffix}"),
            408 => new AiClientException(AiFailure.Timeout, "Dostawca AI nie odpowiedział na czas - spróbuj ponownie."),
            413 => new AiClientException(AiFailure.BadRequest, "Zapytanie jest za duże dla tego modelu."),
            429 => LimitOf(providerMessage, body) switch
            {
                Limit.NoCredit => new AiClientException(AiFailure.NoCredit, $"Wyczerpany limit środków na koncie {name} - doładuj konto albo sprawdź plan.{suffix}"),
                Limit.Daily => new AiClientException(AiFailure.RateLimited,
                    $"Wyczerpany dzienny limit zapytań u {name} - spróbuj jutro albo wybierz inny model lub plan.{suffix}"),
                _ => new AiClientException(AiFailure.RateLimited, $"Przekroczony limit zapytań u {name} - spróbuj ponownie za chwilę.{suffix}"),
            },
            503 or 529 => new AiClientException(AiFailure.Overloaded, $"{name} jest chwilowo przeciążony - spróbuj ponownie za chwilę albo wybierz inny model."),
            >= 500 => new AiClientException(AiFailure.ServerError, $"Błąd po stronie {name} (HTTP {status}) - spróbuj ponownie za chwilę."),
            _ => new AiClientException(AiFailure.BadRequest, $"{name} odrzucił zapytanie (HTTP {status}).{suffix}"),
        };
    }

    /// <summary>Rodzaj limitu przekroczonego przy HTTP 429.</summary>
    private enum Limit
    {
        /// <summary>Limit na minutę - wystarczy spróbować za chwilę.</summary>
        Rate,
        /// <summary>Dzienny limit zapytań (np. darmowy plan Gemini) - dopiero jutro albo z innym modelem lub planem.</summary>
        Daily,
        /// <summary>Brak środków albo model poza planem konta (limit 0) - trzeba doładować konto albo zmienić plan.</summary>
        NoCredit,
    }

    /// <summary>
    /// Rodzaj limitu przy HTTP 429. Darmowy plan Gemini zgłasza limit na minutę tym samym komunikatem o „quota” co wyczerpany limit dzienny -
    /// rozstrzygają naruszone limity z treści błędu (quotaId „…PerMinute…” albo „…PerDay…”, limit 0 - model poza planem konta) i czas
    /// ponowienia (retryDelay - limit chwilowy). Bez nich rozstrzyga komunikat dostawcy: limit na minutę albo ponowienie po chwili („per min…”,
    /// „rate limit”, „retry…” - Claude, OpenAI, Azure) to limit chwilowy, a „quota” albo „billing” bez tego - brak środków (OpenAI: insufficient_quota).
    /// </summary>
    private static Limit LimitOf(string? message, string? body)
    {
        bool perMinute = false, perDay = false, outsidePlan = false, retryDelay = false;
        if (body is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                foreach (var detail in Items(Obj(ErrorRoot(doc), "error"), "details"))
                {
                    retryDelay |= Str(detail, "retryDelay") is not null;
                    foreach (var violation in Items(detail, "violations"))
                    {
                        var id = Str(violation, "quotaId") ?? string.Empty;
                        perMinute |= id.Contains("PerMinute", StringComparison.OrdinalIgnoreCase);
                        perDay |= id.Contains("PerDay", StringComparison.OrdinalIgnoreCase);
                        outsidePlan |= violation.TryGetProperty("quotaValue", out var value) && value.ToString() == "0";
                    }
                }
            }
            catch (JsonException)
            {
                // treść spoza JSON (np. strona błędu pośrednika) - rozstrzyga sam komunikat
            }
        }

        if (outsidePlan)
        {
            return Limit.NoCredit;
        }

        if (perDay)
        {
            return Limit.Daily; // także razem z limitem na minutę - ponowienie za chwilę i tak nie przejdzie
        }

        if (perMinute || retryDelay || message is null || Mentions(message, "per min", "per-minute", "rate limit", "retry"))
        {
            return Limit.Rate;
        }

        return Mentions(message, "quota", "billing") ? Limit.NoCredit : Limit.Rate;
    }

    private static AiClientException Truncated() =>
        new(AiFailure.Truncated, "Odpowiedź modelu została ucięta na limicie długości - zadaj węższe pytanie albo wybierz inny model.");

    private static JsonDocument Parse(string json)
    {
        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new AiClientException(AiFailure.InvalidResponse, "Dostawca AI zwrócił odpowiedź w nieoczekiwanym formacie (to nie JSON).", ex);
        }
    }

    /// <summary>Komunikat z treści błędu: {"error": {"message"}} (Claude, OpenAI, Gemini - także w liście) albo {"message"}.</summary>
    private static string? ErrorMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = ErrorRoot(doc);
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("error", out var error))
            {
                return error.ValueKind == JsonValueKind.String ? error.GetString() : Str(error, "message");
            }

            return Str(root, "message") ?? Str(root, "detail");
        }
        catch (JsonException)
        {
            return null; // np. strona błędu pośrednika - jej treść nie jest pokazywana
        }
    }

    /// <summary>Obiekt z treści błędu - Gemini podaje go też jako pierwszy element listy.</summary>
    private static JsonElement ErrorRoot(JsonDocument doc) =>
        doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().FirstOrDefault() : doc.RootElement;

    private static bool Mentions(AiClientException ex, params string[] words) => Mentions(ex.Message, words);

    private static bool Mentions(string text, params string[] words) =>
        words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static string Mask(string text, string? key) =>
        string.IsNullOrEmpty(key) ? text : text.Replace(key, "***", StringComparison.Ordinal);

    private static string Clip(string text)
    {
        text = text.ReplaceLineEndings(" ").Trim();
        return text.Length > 300 ? text[..300] + "…" : text;
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) ? n : 0;

    private static JsonElement Obj(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : default;

    private static List<JsonElement> Items(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToList() : [];
}

/// <summary>
/// Co obsługują modele Claude (według dokumentacji Anthropic, listopad 2026): myślenie adaptacyjne i parametr wysiłku od rodziny 4.6, wymuszony
/// schemat odpowiedzi w nowszych modelach, zapasowy model po odmowie w najnowszych. Nieznany model - bez tych parametrów (format opisuje instrukcja).
/// </summary>
internal static class AnthropicModels
{
    private static readonly string[] Adaptive =
        ["claude-opus-4-6", "claude-opus-4-7", "claude-opus-4-8", "claude-opus-5", "claude-sonnet-4-6", "claude-sonnet-5", "claude-fable-5", "claude-mythos-5", "claude-haiku-5"];

    private static readonly string[] Effort = [.. Adaptive, "claude-opus-4-5"];

    private static readonly string[] StructuredOutputs =
        ["claude-fable-5", "claude-mythos-5", "claude-opus-5", "claude-opus-4-8", "claude-sonnet-5", "claude-haiku-5", "claude-haiku-4-5", "claude-opus-4-5", "claude-opus-4-1"];

    private static readonly HashSet<string> ServerFallback = new(StringComparer.Ordinal) { "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5" };

    public static bool SupportsAdaptiveThinking(string model) => Adaptive.Any(p => Family(model, p));

    public static bool SupportsEffort(string model) => Effort.Any(p => Family(model, p));

    public static bool SupportsStructuredOutputs(string model) => StructuredOutputs.Any(p => Family(model, p));

    public static bool SupportsServerFallback(string model) => ServerFallback.Contains(model);

    /// <summary>Model z rodziny: ta sama nazwa albo nazwa z dalszym członem („claude-opus-5” → „claude-opus-5-5”), ale nie „claude-opus-50”.</summary>
    private static bool Family(string model, string prefix) =>
        model.StartsWith(prefix, StringComparison.Ordinal) && (model.Length == prefix.Length || model[prefix.Length] is '-' or '@');
}
