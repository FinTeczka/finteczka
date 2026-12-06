using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Ai;
using FinTeczka.Infrastructure.Ai;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>Klient modeli AI przez HTTP (Opis.txt pkt 36): kształt zapytań do każdego dostawcy, odczyt odpowiedzi i błędy po polsku.</summary>
public class AiClientTests
{
    private const string Key = "sk-test-0123456789abcdef";
    private static readonly JsonElement Schema = ParseSchema();

    private static JsonElement ParseSchema()
    {
        using var document = JsonDocument.Parse("""{"type":"object","additionalProperties":false,"required":["podsumowanie"],"properties":{"podsumowanie":{"type":"string"}}}""");
        return document.RootElement.Clone();
    }

    private sealed record Recorded(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, JsonNode? Body);

    /// <summary>Atrapa sieci zapamiętująca zapytania razem z treścią (odczytaną asynchronicznie).</summary>
    private sealed class Recorder(Func<Recorded, int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Recorded> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); // jak prawdziwe połączenie
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var recorded = new Recorded(request.Method, request.RequestUri!,
                request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
                string.IsNullOrEmpty(body) ? null : JsonNode.Parse(body));
            Requests.Add(recorded);
            return respond(recorded, Requests.Count);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>Odpowiedź strumieniem zdarzeń (SSE) - jak Messages API przy "stream": true.</summary>
    private static HttpResponseMessage Sse(string events) =>
        new(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, "text/event-stream") };

    /// <summary>Tekst SSE ze zdarzeń Messages API (JSON): linia „event:” z typem zdarzenia, linia „data:” i pusta linia kończąca zdarzenie.</summary>
    private static string Events(params string[] events) =>
        string.Concat(events.Select(e => $"event: {(string?)JsonNode.Parse(e)!["type"]}\ndata: {e}\n\n"));

    /// <summary>Treść, która nie nadchodzi - odczyt czeka do przerwania (jak zawieszone połączenie po nagłówkach odpowiedzi).</summary>
    private sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private static (AiClient Client, Recorder Handler) Create(Func<Recorded, int, HttpResponseMessage> respond)
    {
        var handler = new Recorder(respond);
        return (new AiClient(new HttpClient(handler)) { RetryDelay = TimeSpan.Zero }, handler);
    }

    private static AiRequest Request(AiProvider provider, string model, string? key = Key, string? baseUrl = null) =>
        new(new AiConnection(provider, key, model, baseUrl), "Instrukcja", "Dane i zadanie", "analiza_waloru", Schema);

    private const string ClaudeStart =
        """{"type":"message_start","message":{"id":"msg_1","type":"message","role":"assistant","model":"claude-opus-5-5","content":[],"stop_reason":null,"usage":{"input_tokens":100,"cache_read_input_tokens":20,"output_tokens":1}}}""";

    private const string ClaudeStop = """{"type":"message_stop"}""";

    /// <summary>Zwykła odpowiedź strumieniem: blok myślenia (nie trafia do odpowiedzi), ping i blok tekstu w dwóch kawałkach.</summary>
    private static readonly string ClaudeOk = Events(
        ClaudeStart,
        """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"thinking_delta","thinking":"Kurs nad SMA 200, RSI blisko 70."}}""",
        """{"type":"content_block_delta","index":0,"delta":{"type":"signature_delta","signature":"abc"}}""",
        """{"type":"content_block_stop","index":0}""",
        """{"type":"ping"}""",
        """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}""",
        """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"{\"podsumowanie\":"}}""",
        """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"\"Dobrze\"}"}}""",
        """{"type":"content_block_stop","index":1}""",
        """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":50}}""",
        ClaudeStop);

    [Fact]
    public async Task Claude_gets_the_messages_api_with_adaptive_thinking_schema_and_fallback_and_without_sampling_parameters()
    {
        var (client, handler) = Create((_, _) => Sse(ClaudeOk));

        var completion = await client.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5"));

        // Odpowiedź złożona ze strumienia: tylko tekst (bez myślenia), model i tokeny z message_start i message_delta.
        Assert.Equal(("{\"podsumowanie\":\"Dobrze\"}", "claude-opus-5-5", 120, 50), (completion.Text, completion.Model, completion.InputTokens, completion.OutputTokens));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, "https://api.anthropic.com/v1/messages"), (sent.Method, sent.Uri.ToString()));
        Assert.Equal((Key, AiClient.AnthropicVersion, AiClient.AnthropicFallbackBeta), (sent.Headers["x-api-key"], sent.Headers["anthropic-version"], sent.Headers["anthropic-beta"]));
        Assert.Equal("2026-10-21", AiClient.AnthropicVersion);
        var body = sent.Body!.AsObject();
        // Strumieniem i z limitem na myślenie i odpowiedź razem (myślenie przy wysiłku „high” wlicza się do max_tokens).
        Assert.Equal(("claude-opus-5-5", 32_000, true, "Instrukcja"), ((string?)body["model"], (int?)body["max_tokens"], (bool?)body["stream"], (string?)body["system"]));
        Assert.Equal(("user", "Dane i zadanie"), ((string?)body["messages"]![0]!["role"], (string?)body["messages"]![0]!["content"]));
        Assert.Equal(("adaptive", "high", "json_schema", "default"),
            ((string?)body["thinking"]!["type"], (string?)body["output_config"]!["effort"], (string?)body["output_config"]!["format"]!["type"], (string?)body["fallbacks"]));
        Assert.Equal("podsumowanie", (string?)body["output_config"]!["format"]!["schema"]!["required"]![0]);
        Assert.False(body.ContainsKey("temperature") || body.ContainsKey("top_p") || body.ContainsKey("top_k"));
        Assert.DoesNotContain(Key, sent.Uri.ToString(), StringComparison.Ordinal);

        // Szybka analiza z ustawień użytkownika - wysiłek „medium”.
        await client.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5") with { Connection = new AiConnection(AiProvider.Anthropic, Key, "claude-opus-5-5", Effort: AiEffort.Fast) });
        Assert.Equal("medium", (string?)handler.Requests[^1].Body!["output_config"]!["effort"]);
    }

    [Fact]
    public async Task Older_and_unknown_claude_models_get_only_what_they_support()
    {
        var (client, handler) = Create((_, _) => Sse(ClaudeOk));
        await client.CompleteAsync(Request(AiProvider.Anthropic, "claude-haiku-4-5"));
        await client.CompleteAsync(Request(AiProvider.Anthropic, "claude-3-7-sonnet-latest"));

        var haiku = handler.Requests[0].Body!.AsObject();
        Assert.False(haiku.ContainsKey("thinking") || haiku.ContainsKey("fallbacks") || haiku["output_config"]!.AsObject().ContainsKey("effort"));
        Assert.Equal("json_schema", (string?)haiku["output_config"]!["format"]!["type"]);
        Assert.False(handler.Requests[0].Headers.ContainsKey("anthropic-beta"));
        var unknown = handler.Requests[1].Body!.AsObject();
        Assert.False(unknown.ContainsKey("thinking") || unknown.ContainsKey("output_config") || unknown.ContainsKey("fallbacks"));
    }

    [Fact]
    public async Task Claude_errors_become_polish_messages_without_the_key_and_transient_ones_are_retried_once()
    {
        var (unauthorized, _) = Create((_, _) => Json($$$"""{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key {{{Key}}}"}}""", HttpStatusCode.Unauthorized));
        var invalid = await Assert.ThrowsAsync<AiClientException>(() => unauthorized.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")));
        Assert.Equal(AiFailure.InvalidKey, invalid.Failure);
        Assert.DoesNotContain(Key, invalid.Message, StringComparison.Ordinal);

        // Przeciążenie (529): jedna ponowna próba; za dużo zapytań bez Retry-After - błąd od razu.
        var (overloaded, overloadedHandler) = Create((_, n) => n == 1 ? Json("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", (HttpStatusCode)529) : Sse(ClaudeOk));
        Assert.Equal("claude-opus-5-5", (await overloaded.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5"))).Model);
        Assert.Equal(2, overloadedHandler.Requests.Count);
        var (limited, limitedHandler) = Create((_, _) => Json("""{"type":"error","error":{"type":"rate_limit_error","message":"Too many requests"}}""", HttpStatusCode.TooManyRequests));
        Assert.Equal(AiFailure.RateLimited, (await Assert.ThrowsAsync<AiClientException>(() => limited.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);
        Assert.Single(limitedHandler.Requests);
        var (always, _) = Create((_, _) => Json("""{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", (HttpStatusCode)529));
        Assert.Equal(AiFailure.Overloaded, (await Assert.ThrowsAsync<AiClientException>(() => always.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);

        var (missing, _) = Create((_, _) => Json("""{"type":"error","error":{"type":"not_found_error","message":"model: claude-opus-9"}}""", HttpStatusCode.NotFound));
        var notFound = await Assert.ThrowsAsync<AiClientException>(() => missing.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-9")));
        Assert.Equal(AiFailure.ModelNotFound, notFound.Failure);
        Assert.Contains("claude-opus-9", notFound.Message, StringComparison.Ordinal);

        // Odmowa i ucięta odpowiedź (HTTP 200, powód zakończenia w message_delta strumienia).
        var (refused, _) = Create((_, _) => Sse(Events(ClaudeStart,
            """{"type":"message_delta","delta":{"stop_reason":"refusal","stop_sequence":null,"stop_details":{"type":"refusal","category":"cyber"}},"usage":{"output_tokens":0}}""",
            ClaudeStop)));
        var refusal = await Assert.ThrowsAsync<AiClientException>(() => refused.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")));
        Assert.Equal(AiFailure.Refused, refusal.Failure);
        Assert.Contains("cyber", refusal.Message, StringComparison.Ordinal);
        // Myślenie zużyło limit, zanim model skończył odpowiedź.
        var (cut, _) = Create((_, _) => Sse(Events(ClaudeStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"thinking","thinking":"","signature":""}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":1,"delta":{"type":"text_delta","text":"{\"pods"}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"message_delta","delta":{"stop_reason":"max_tokens","stop_sequence":null},"usage":{"output_tokens":32000}}""",
            ClaudeStop)));
        Assert.Equal(AiFailure.Truncated, (await Assert.ThrowsAsync<AiClientException>(() => cut.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);

        // Konto bez zapasowego modelu: zapytanie ponownie bez parametru i nagłówka.
        var (noFallback, noFallbackHandler) = Create((r, _) => r.Body!.AsObject().ContainsKey("fallbacks")
            ? Json("""{"type":"error","error":{"type":"invalid_request_error","message":"Unexpected value(s) `server-side-fallback-2026-07-01` for the `anthropic-beta` header."}}""", HttpStatusCode.BadRequest)
            : Sse(ClaudeOk));
        await noFallback.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5"));
        Assert.Equal(2, noFallbackHandler.Requests.Count);
        Assert.False(noFallbackHandler.Requests[1].Headers.ContainsKey("anthropic-beta"));
    }

    [Fact]
    public async Task Claude_stream_errors_cut_streams_and_a_fallback_in_the_middle_of_the_answer_are_handled()
    {
        // Przeciążenie zgłoszone w strumieniu (HTTP 200, potem zdarzenie error), zanim model zaczął odpowiadać: jedna ponowna próba jak po HTTP 529.
        const string overloadedEvent = """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""";
        var (retried, retriedHandler) = Create((_, n) => Sse(n == 1 ? Events(overloadedEvent) : ClaudeOk));
        Assert.Equal("{\"podsumowanie\":\"Dobrze\"}", (await retried.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5"))).Text);
        Assert.Equal(2, retriedHandler.Requests.Count);

        // To samo w trakcie odpowiedzi (po message_start - tokeny już się liczą): bez ponawiania, komunikat o przeciążeniu.
        var (broken, brokenHandler) = Create((_, _) => Sse(Events(ClaudeStart, overloadedEvent)));
        Assert.Equal(AiFailure.Overloaded, (await Assert.ThrowsAsync<AiClientException>(() => broken.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);
        Assert.Single(brokenHandler.Requests);

        // Limit zapytań zgłoszony w strumieniu - ten sam polski komunikat co przy HTTP 429, bez ponawiania.
        var (limited, limitedHandler) = Create((_, _) => Sse(Events("""{"type":"error","error":{"type":"rate_limit_error","message":"Number of request tokens has exceeded your per-minute rate limit"}}""")));
        Assert.Equal(AiFailure.RateLimited, (await Assert.ThrowsAsync<AiClientException>(() => limited.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);
        Assert.Single(limitedHandler.Requests);

        // Strumień urwany przed powodem zakończenia - przerwane połączenie, a nie niepełna odpowiedź zapisana jak cała.
        var (cut, _) = Create((_, _) => Sse(ClaudeOk[..ClaudeOk.IndexOf("event: message_delta", StringComparison.Ordinal)]));
        Assert.Equal(AiFailure.Network, (await Assert.ThrowsAsync<AiClientException>(() => cut.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);
        var (page, _) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>Logowanie do sieci</html>", Encoding.UTF8, "text/html") });
        Assert.Equal(AiFailure.InvalidResponse, (await Assert.ThrowsAsync<AiClientException>(() => page.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);

        // Odmowa w trakcie odpowiedzi i zapasowy model, który ją dokańcza (blok „fallback”): cały tekst i model, który skończył odpowiedź.
        var (rescued, _) = Create((_, _) => Sse(Events(ClaudeStart,
            """{"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{\"podsumowanie\":"}}""",
            """{"type":"content_block_stop","index":0}""",
            """{"type":"content_block_start","index":1,"content_block":{"type":"fallback","from":{"model":"claude-opus-5-5"},"to":{"model":"claude-opus-4-8"}}}""",
            """{"type":"content_block_stop","index":1}""",
            """{"type":"content_block_start","index":2,"content_block":{"type":"text","text":""}}""",
            """{"type":"content_block_delta","index":2,"delta":{"type":"text_delta","text":"\"Ostrożnie\"}"}}""",
            """{"type":"content_block_stop","index":2}""",
            """{"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":70}}""",
            ClaudeStop)));
        var completion = await rescued.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5"));
        Assert.Equal(("{\"podsumowanie\":\"Ostrożnie\"}", "claude-opus-4-8", 120, 70), (completion.Text, completion.Model, completion.InputTokens, completion.OutputTokens));
    }

    [Fact]
    public async Task OpenAi_gets_chat_completions_with_a_strict_schema_and_falls_back_to_json_mode()
    {
        const string ok = """{"id":"chatcmpl-1","model":"gpt-6-astra-2026-09-01","choices":[{"index":0,"message":{"role":"assistant","content":"{\"podsumowanie\":\"Ok\"}","refusal":null},"finish_reason":"stop"}],"usage":{"prompt_tokens":900,"completion_tokens":300}}""";
        var (client, handler) = Create((_, _) => Json(ok));
        var completion = await client.CompleteAsync(Request(AiProvider.OpenAi, "gpt-6-astra"));

        Assert.Equal(("{\"podsumowanie\":\"Ok\"}", "gpt-6-astra-2026-09-01", 900, 300), (completion.Text, completion.Model, completion.InputTokens, completion.OutputTokens));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal(("https://api.openai.com/v1/chat/completions", $"Bearer {Key}"), (sent.Uri.ToString(), sent.Headers["Authorization"]));
        var body = sent.Body!.AsObject();
        Assert.Equal(("system", "user", 16_000), ((string?)body["messages"]![0]!["role"], (string?)body["messages"]![1]!["role"], (int?)body["max_completion_tokens"]));
        Assert.False(body.ContainsKey("stream")); // strumieniem tylko Claude
        Assert.Equal(("json_schema", "analiza_waloru", true), ((string?)body["response_format"]!["type"], (string?)body["response_format"]!["json_schema"]!["name"], (bool?)body["response_format"]!["json_schema"]!["strict"]));

        // Model bez schematów - tryb JSON; odmowa, ucięcie i wyczerpane środki.
        var (older, olderHandler) = Create((r, _) => (string?)r.Body!["response_format"]!["type"] == "json_schema"
            ? Json("""{"error":{"message":"Invalid parameter: 'response_format' of type 'json_schema' is not supported with this model.","type":"invalid_request_error"}}""", HttpStatusCode.BadRequest)
            : Json(ok));
        await older.CompleteAsync(Request(AiProvider.OpenAi, "gpt-4-turbo"));
        Assert.Equal("json_object", (string?)olderHandler.Requests[1].Body!["response_format"]!["type"]);
        var (refusing, _) = Create((_, _) => Json("""{"model":"gpt-6-astra","choices":[{"message":{"content":null,"refusal":"Nie mogę pomóc."},"finish_reason":"stop"}]}"""));
        Assert.Equal(AiFailure.Refused, (await Assert.ThrowsAsync<AiClientException>(() => refusing.CompleteAsync(Request(AiProvider.OpenAi, "gpt-6-astra")))).Failure);
        var (cut, _) = Create((_, _) => Json("""{"model":"gpt-6-astra","choices":[{"message":{"content":"{"},"finish_reason":"length"}]}"""));
        Assert.Equal(AiFailure.Truncated, (await Assert.ThrowsAsync<AiClientException>(() => cut.CompleteAsync(Request(AiProvider.OpenAi, "gpt-6-astra")))).Failure);
        var (broke, _) = Create((_, _) => Json("""{"error":{"message":"You exceeded your current quota, please check your plan and billing details.","type":"insufficient_quota"}}""", HttpStatusCode.TooManyRequests));
        Assert.Equal(AiFailure.NoCredit, (await Assert.ThrowsAsync<AiClientException>(() => broke.CompleteAsync(Request(AiProvider.OpenAi, "gpt-6-astra")))).Failure);
    }

    [Fact]
    public async Task Compatible_server_gets_its_own_address_json_mode_and_no_key_when_none_is_set()
    {
        var (client, handler) = Create((r, _) => r.Body!.AsObject().ContainsKey("response_format")
            ? Json("""{"error":{"message":"'response_format.type' must be 'json_schema' or 'text'"}}""", HttpStatusCode.BadRequest)
            : Json("""{"model":"llama3.1:8b","choices":[{"message":{"content":[{"type":"text","text":"Odpowiedź"}]},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5}}"""));

        var completion = await client.CompleteAsync(Request(AiProvider.OpenAiCompatible, "llama3.1:8b", key: null, baseUrl: "http://192.168.1.10:11434/v1"));

        Assert.Equal(("Odpowiedź", 10, 5), (completion.Text, completion.InputTokens, completion.OutputTokens));
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("http://192.168.1.10:11434/v1/chat/completions", handler.Requests[0].Uri.ToString());
        Assert.Equal(("json_object", 16_000), ((string?)handler.Requests[0].Body!["response_format"]!["type"], (int?)handler.Requests[0].Body!["max_tokens"]));
        Assert.False(handler.Requests[0].Body!.AsObject().ContainsKey("stream"));
        Assert.False(handler.Requests[0].Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Gemini_gets_generate_content_with_the_key_in_a_header_and_json_mode()
    {
        const string ok = """
            {"candidates":[{"content":{"role":"model","parts":[{"text":"rozważania","thought":true},{"text":"{\"podsumowanie\":\"G\"}"}]},"finishReason":"STOP"}],
             "usageMetadata":{"promptTokenCount":700,"candidatesTokenCount":200,"thoughtsTokenCount":100},"modelVersion":"gemini-4-argon"}
            """;
        var (client, handler) = Create((_, _) => Json(ok));
        var completion = await client.CompleteAsync(Request(AiProvider.Gemini, "gemini-4-argon"));

        Assert.Equal(("{\"podsumowanie\":\"G\"}", "gemini-4-argon", 700, 300), (completion.Text, completion.Model, completion.InputTokens, completion.OutputTokens));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/models/gemini-4-argon:generateContent", sent.Uri.ToString());
        Assert.Equal(Key, sent.Headers["x-goog-api-key"]);
        Assert.Empty(sent.Uri.Query); // klucz nie w adresie (logi pośredników)
        var body = sent.Body!;
        Assert.Equal(("Instrukcja", "Dane i zadanie", "application/json", 16_000),
            ((string?)body["systemInstruction"]!["parts"]![0]!["text"], (string?)body["contents"]![0]!["parts"]![0]!["text"],
             (string?)body["generationConfig"]!["responseMimeType"], (int?)body["generationConfig"]!["maxOutputTokens"]));

        var (blocked, _) = Create((_, _) => Json("""{"promptFeedback":{"blockReason":"SAFETY"}}"""));
        Assert.Equal(AiFailure.Refused, (await Assert.ThrowsAsync<AiClientException>(() => blocked.CompleteAsync(Request(AiProvider.Gemini, "gemini-4-argon")))).Failure);
        var (cut, _) = Create((_, _) => Json("""{"candidates":[{"content":{"parts":[{"text":"{"}]},"finishReason":"MAX_TOKENS"}]}"""));
        Assert.Equal(AiFailure.Truncated, (await Assert.ThrowsAsync<AiClientException>(() => cut.CompleteAsync(Request(AiProvider.Gemini, "gemini-4-argon")))).Failure);
        var (badKey, _) = Create((_, _) => Json("""[{"error":{"code":400,"message":"API key not valid. Please pass a valid API key.","status":"INVALID_ARGUMENT"}}]""", HttpStatusCode.BadRequest));
        Assert.Equal(AiFailure.InvalidKey, (await Assert.ThrowsAsync<AiClientException>(() => badKey.CompleteAsync(Request(AiProvider.Gemini, "gemini-4-argon")))).Failure);
    }

    /// <summary>Błąd 429 Gemini (RESOURCE_EXHAUSTED): ten sam komunikat o „quota” przy każdym limicie, naruszony limit i czas ponowienia w szczegółach.</summary>
    private static string GeminiQuota(string quotaId, string quotaValue, string? retryDelay = "41s")
    {
        var retry = retryDelay is null ? string.Empty : $$""",{"@type":"type.googleapis.com/google.rpc.RetryInfo","retryDelay":"{{retryDelay}}"}""";
        return $$$"""
            {"error":{"code":429,"message":"You exceeded your current quota, please check your plan and billing details. For more information on this error, head to: https://ai.google.dev/gemini-api/docs/rate-limits.",
             "status":"RESOURCE_EXHAUSTED","details":[
              {"@type":"type.googleapis.com/google.rpc.QuotaFailure","violations":[{"quotaMetric":"generativelanguage.googleapis.com/generate_content_free_tier_requests",
               "quotaId":"{{{quotaId}}}","quotaDimensions":{"location":"global","model":"gemini-4-argon"},"quotaValue":"{{{quotaValue}}}"}]},
              {"@type":"type.googleapis.com/google.rpc.Help","links":[{"description":"Learn more about Gemini API quotas","url":"https://ai.google.dev/gemini-api/docs/rate-limits"}]}{{{retry}}}]}}
            """;
    }

    private static async Task<AiClientException> LimitFailureAsync(AiProvider provider, string model, string body)
    {
        var (client, handler) = Create((_, _) => Json(body, HttpStatusCode.TooManyRequests));
        var error = await Assert.ThrowsAsync<AiClientException>(() => client.CompleteAsync(Request(provider, model)));
        Assert.Single(handler.Requests); // bez Retry-After - bez ponawiania
        return error;
    }

    [Fact]
    public async Task Per_minute_limits_are_told_apart_from_daily_limits_and_missing_credit()
    {
        // Darmowy plan Gemini: limit na minutę - za chwilę, mimo komunikatu o „quota” i „billing” (wcześniej zawsze „brak środków”).
        var minute = await LimitFailureAsync(AiProvider.Gemini, "gemini-4-argon", GeminiQuota("GenerateRequestsPerMinutePerProjectPerModel-FreeTier", "10"));
        Assert.Equal(AiFailure.RateLimited, minute.Failure);
        Assert.Contains("spróbuj ponownie za chwilę", minute.Message, StringComparison.Ordinal);
        var tokens = await LimitFailureAsync(AiProvider.Gemini, "gemini-4-argon", GeminiQuota("GenerateContentInputTokensPerModelPerMinute-FreeTier", "250000", null));
        Assert.Equal(AiFailure.RateLimited, tokens.Failure);

        // Limit dzienny - dopiero jutro albo inny model (także gdy naruszony razem z minutowym; błąd bywa podany w liście).
        var daily = await LimitFailureAsync(AiProvider.Gemini, "gemini-4-argon", GeminiQuota("GenerateRequestsPerDayPerProjectPerModel-FreeTier", "250"));
        Assert.Equal(AiFailure.RateLimited, daily.Failure);
        Assert.Contains("dzienny limit zapytań", daily.Message, StringComparison.Ordinal);
        var both = GeminiQuota("GenerateRequestsPerMinutePerProjectPerModel-FreeTier", "10")
            .Replace("\"quotaValue\":\"10\"}", "\"quotaValue\":\"10\"},{\"quotaId\":\"GenerateRequestsPerDayPerProjectPerModel-FreeTier\",\"quotaValue\":\"250\"}", StringComparison.Ordinal);
        Assert.Contains("dzienny limit zapytań", (await LimitFailureAsync(AiProvider.Gemini, "gemini-4-argon", $"[{both}]")).Message, StringComparison.Ordinal);

        // Model poza darmowym planem (limit 0) - ponowienie nie pomoże, trzeba zmienić plan.
        Assert.Equal(AiFailure.NoCredit,
            (await LimitFailureAsync(AiProvider.Gemini, "gemini-4-argon", GeminiQuota("GenerateRequestsPerMinutePerProjectPerModel-FreeTier", "0"))).Failure);

        // OpenAI: limit tokenów na minutę - za chwilę; wyczerpane środki - brak środków. Azure: „quota” tylko w adresie strony, limit chwilowy.
        Assert.Equal(AiFailure.RateLimited, (await LimitFailureAsync(AiProvider.OpenAi, "gpt-6-astra",
            """{"error":{"message":"Rate limit reached for gpt-6-astra in organization org-test on tokens per min (TPM): Limit 30000, Used 29000, Requested 2400. Please try again in 2.8s.","type":"tokens","param":null,"code":"rate_limit_exceeded"}}""")).Failure);
        Assert.Equal(AiFailure.NoCredit, (await LimitFailureAsync(AiProvider.OpenAi, "gpt-6-astra",
            """{"error":{"message":"You exceeded your current quota, please check your plan and billing details.","type":"insufficient_quota","param":null,"code":"insufficient_quota"}}""")).Failure);
        Assert.Equal(AiFailure.RateLimited, (await LimitFailureAsync(AiProvider.OpenAiCompatible, "gpt-6-astra",
            """{"error":{"code":"429","message":"Requests to the ChatCompletions_Create Operation have exceeded token rate limit of your current pricing tier. Please retry after 6 seconds. Please go here: https://aka.ms/oai/quotaincrease if you would like to further increase the default rate limit."}}""")).Failure);

        // Claude: limit na minutę.
        Assert.Equal(AiFailure.RateLimited, (await LimitFailureAsync(AiProvider.Anthropic, "claude-opus-5-5",
            """{"type":"error","error":{"type":"rate_limit_error","message":"This request would exceed your organization's rate limit of 40,000 input tokens per minute."}}""")).Failure);
    }

    [Fact]
    public async Task Model_lists_are_read_from_each_provider()
    {
        var (claude, claudeHandler) = Create((_, _) => Json("""
            {"data":[{"id":"claude-sonnet-5-5","display_name":"Claude Sonnet 5.5","created_at":"2026-08-01T00:00:00Z"},
                     {"id":"claude-opus-5-5","display_name":"Claude Opus 5.5","created_at":"2026-09-01T00:00:00Z"}],"has_more":false}
            """));
        var claudeModels = await claude.ListModelsAsync(new AiConnection(AiProvider.Anthropic, Key, "claude-opus-5-5"));
        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5"], claudeModels.Select(m => m.Id));
        Assert.Equal(("https://api.anthropic.com/v1/models?limit=1000", Key), (claudeHandler.Requests[0].Uri.ToString(), claudeHandler.Requests[0].Headers["x-api-key"]));

        var (openAi, _) = Create((_, _) => Json("""
            {"data":[{"id":"gpt-6-astra","created":300},{"id":"text-embedding-3-large","created":400},{"id":"tts-1","created":500},
                     {"id":"o3","created":200},{"id":"dall-e-3","created":600},{"id":"gpt-5-mini","created":100}]}
            """));
        Assert.Equal(["gpt-6-astra", "o3", "gpt-5-mini"], (await openAi.ListModelsAsync(new AiConnection(AiProvider.OpenAi, Key, "gpt-6-astra"))).Select(m => m.Id));

        var (gemini, geminiHandler) = Create((_, _) => Json("""
            {"models":[{"name":"models/gemini-3.8-flash","displayName":"Gemini 3.8 Flash","supportedGenerationMethods":["generateContent","countTokens"]},
                       {"name":"models/text-embedding-005","supportedGenerationMethods":["embedContent"]},
                       {"name":"models/gemini-4-argon","displayName":"Gemini 4 Argon","supportedGenerationMethods":["generateContent"]}]}
            """));
        Assert.Equal(["gemini-4-argon", "gemini-3.8-flash"], (await gemini.ListModelsAsync(new AiConnection(AiProvider.Gemini, Key, "gemini-4-argon"))).Select(m => m.Id));
        Assert.Equal(Key, geminiHandler.Requests[0].Headers["x-goog-api-key"]);

        var (local, localHandler) = Create((_, _) => Json("""{"object":"list","data":[{"id":"qwen3:14b"},{"id":"llama3.1:8b"}]}"""));
        Assert.Equal(["llama3.1:8b", "qwen3:14b"], (await local.ListModelsAsync(new AiConnection(AiProvider.OpenAiCompatible, null, "", "https://ai.example.com/api/v1/"))).Select(m => m.Id));
        Assert.Equal("https://ai.example.com/api/v1/models", localHandler.Requests[0].Uri.ToString());
    }

    [Fact]
    public async Task Network_failures_and_timeouts_are_reported_as_such()
    {
        var (offline, _) = Create((_, _) => throw new HttpRequestException("Connection refused (192.168.1.10:11434)"));
        Assert.Equal(AiFailure.Network, (await Assert.ThrowsAsync<AiClientException>(() =>
            offline.CompleteAsync(Request(AiProvider.OpenAiCompatible, "llama3.1:8b", null, "http://192.168.1.10:11434/v1")))).Failure);

        var (slow, _) = Create((_, _) => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing."));
        Assert.Equal(AiFailure.Timeout, (await Assert.ThrowsAsync<AiClientException>(() => slow.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);

        // Strumień Claude stoi po nagłówkach (HttpClient.Timeout już go nie obejmuje) - własny łączny limit czasu klienta.
        var stalled = new AiClient(new HttpClient(new Recorder((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StalledStream()) })))
        {
            AnthropicStreamTimeout = TimeSpan.FromMilliseconds(200),
        };
        Assert.Equal(AiFailure.Timeout, (await Assert.ThrowsAsync<AiClientException>(() => stalled.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5")))).Failure);

        // Przerwanie przez użytkownika to nie błąd dostawcy.
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var (any, _) = Create((_, _) => Sse(ClaudeOk));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => any.CompleteAsync(Request(AiProvider.Anthropic, "claude-opus-5-5"), cancel.Token));
    }
}
