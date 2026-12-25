using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;
using Aiursoft.HowToCookViewer.Configuration;

namespace Aiursoft.HowToCookViewer.Services.Agents;

public sealed class OpenAiCompatibleAgentModelClient(
    IHttpClientFactory httpClientFactory,
    GlobalSettingsService settings,
    ILogger<OpenAiCompatibleAgentModelClient> logger) : IAgentModelClient
{
    private static readonly JsonSerializerSettings JsonSettings = new()
    {
        ContractResolver = new Newtonsoft.Json.Serialization.SnakeCaseNamingStrategy() is { } naming
            ? new Newtonsoft.Json.Serialization.DefaultContractResolver { NamingStrategy = naming }
            : new Newtonsoft.Json.Serialization.DefaultContractResolver(),
        NullValueHandling = NullValueHandling.Ignore
    };

    private static readonly TimeSpan[] ConnectRetryDelays =
    [
        TimeSpan.FromMilliseconds(300),
        TimeSpan.FromMilliseconds(800)
    ];

    private Func<string, bool, CancellationToken, ValueTask>? textDeltaObserver;

    public void ConfigureTextDeltaObserver(Func<string, bool, CancellationToken, ValueTask>? onTextDelta)
    {
        textDeltaObserver = onTextDelta;
    }

    public async ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
    {
        var model = (await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentModel)).Trim();
        var endpoint = (await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentInstance)).Trim();
        var token = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentApiToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(model))
        {
            logger.LogWarning("Agent model request rejected due to {FailureKind}. HasEndpoint: {HasEndpoint}; hasModel: {HasModel}.",
                "InvalidConfiguration", !string.IsNullOrWhiteSpace(endpoint), !string.IsNullOrWhiteSpace(model));
            throw new AgentModelClientException();
        }
        var endpointAuthority = uri.GetLeftPart(UriPartial.Authority);
        var streamRequested = textDeltaObserver is not null;
        try
        {
            var wireTools = request.Tools.Count == 0 ? null : request.Tools.Select(ToWireTool).ToArray();
            var payload = new ChatRequest(model, request.Transcript.SelectMany(ToWireMessages).ToArray(), wireTools, Stream: streamRequested);
            var payloadJson = JsonConvert.SerializeObject(payload, JsonSettings);
            using var response = await SendWithConnectRetryAsync(
                endpoint,
                endpointAuthority,
                model,
                token,
                payloadJson,
                streamRequested,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw Fail("HttpStatus", endpointAuthority, model, statusCode: (int)response.StatusCode);

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return await ReadSseResponseAsync(response, endpointAuthority, model, cancellationToken);
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            var parsedResponse = ParseJsonResponse(body, endpointAuthority, model);
            if (textDeltaObserver is not null && parsedResponse.FinishReason != AgentFinishReason.ToolCalls)
            {
                var fullText = string.Concat(parsedResponse.Content.OfType<TextBlock>().Select(x => x.Text));
                if (!string.IsNullOrEmpty(fullText))
                {
                    await textDeltaObserver(fullText, true, cancellationToken);
                }
            }
            return parsedResponse;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (AgentModelClientException) { throw; }
        catch (Exception ex)
        {
            throw Fail("TransportOrResponseProcessing", endpointAuthority, model, ex.GetType().Name);
        }
    }

    private async Task<HttpResponseMessage> SendWithConnectRetryAsync(
        string endpoint,
        string endpointAuthority,
        string model,
        string token,
        string payloadJson,
        bool streamRequested,
        CancellationToken cancellationToken)
    {
        var httpClient = httpClientFactory.CreateClient("HowToCookAgentModel");
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint);
            message.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
            if (streamRequested)
            {
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }

            try
            {
                return await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            }
            catch (HttpRequestException ex) when (!cancellationToken.IsCancellationRequested && attempt < ConnectRetryDelays.Length)
            {
                var delay = ConnectRetryDelays[attempt];
                logger.LogWarning(
                    ex,
                    "Agent model request failed before receiving response headers (attempt {Attempt}/{MaxAttempts}); retrying in {DelayMs}ms. Endpoint: {Endpoint}; model: {Model}.",
                    attempt + 1,
                    ConnectRetryDelays.Length + 1,
                    (int)delay.TotalMilliseconds,
                    endpointAuthority,
                    model);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async Task<AgentModelResponse> ReadSseResponseAsync(
        HttpResponseMessage response,
        string endpointAuthority,
        string model,
        CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var contentBuilder = new StringBuilder();
        var toolCalls = new SortedDictionary<int, StreamingToolCall>();
        string? finishReason = null;
        var emittedFirstDelta = false;
        var sawAnyChunk = false;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null) break;
            if (line.Length == 0 || line[0] == ':') continue;
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

            var data = line[5..].Trim();
            if (data.Length == 0) continue;
            if (string.Equals(data, "[DONE]", StringComparison.Ordinal)) break;

            ChatStreamChunk? chunk;
            try { chunk = JsonConvert.DeserializeObject<ChatStreamChunk>(data, JsonSettings); }
            catch (Exception ex) { throw Fail("InvalidJson", endpointAuthority, model, ex.GetType().Name); }

            var choice = chunk?.Choices?.FirstOrDefault();
            if (choice is null) continue;
            sawAnyChunk = true;

            if (!string.IsNullOrEmpty(choice.FinishReason))
            {
                finishReason = choice.FinishReason;
            }

            var delta = choice.Delta;
            if (delta is null) continue;

            if (!string.IsNullOrEmpty(delta.Content))
            {
                contentBuilder.Append(delta.Content);
                if (textDeltaObserver is not null && toolCalls.Count == 0)
                {
                    await textDeltaObserver(delta.Content, !emittedFirstDelta, cancellationToken);
                    emittedFirstDelta = true;
                }
            }

            foreach (var tc in delta.ToolCalls ?? [])
            {
                if (toolCalls.Count == 0 && emittedFirstDelta && textDeltaObserver is not null)
                {
                    await textDeltaObserver(string.Empty, true, cancellationToken);
                    emittedFirstDelta = false;
                }
                var idx = tc.Index ?? 0;
                if (!toolCalls.TryGetValue(idx, out var builder))
                {
                    builder = new StreamingToolCall();
                    toolCalls[idx] = builder;
                }
                if (!string.IsNullOrEmpty(tc.Id)) builder.Id = tc.Id;
                if (!string.IsNullOrEmpty(tc.Function?.Name)) builder.Name.Append(tc.Function.Name);
                if (!string.IsNullOrEmpty(tc.Function?.Arguments)) builder.Arguments.Append(tc.Function.Arguments);
            }
        }

        if (!sawAnyChunk)
            throw Fail("MissingChoice", endpointAuthority, model);

        var blocks = new List<AgentContentBlock>();
        if (contentBuilder.Length > 0)
            blocks.Add(new TextBlock(contentBuilder.ToString()));

        foreach (var tc in toolCalls.Values)
        {
            var name = tc.Name.ToString();
            if (string.IsNullOrWhiteSpace(tc.Id) || string.IsNullOrWhiteSpace(name))
                throw Fail("InvalidToolCall", endpointAuthority, model);
            var rawArgs = tc.Arguments.ToString();
            JToken args;
            try { args = JToken.Parse(string.IsNullOrWhiteSpace(rawArgs) ? "{}" : rawArgs); }
            catch (Exception ex) { throw Fail("InvalidToolArguments", endpointAuthority, model, ex.GetType().Name); }
            if (args is not JObject) throw Fail("InvalidToolArguments", endpointAuthority, model);
            blocks.Add(new ToolCallBlock(new ToolCall(tc.Id, name, args)));
        }

        finishReason ??= toolCalls.Count > 0 ? "tool_calls" : "stop";
        return new AgentModelResponse(blocks, MapFinishReason(finishReason, endpointAuthority, model));
    }

    private AgentModelResponse ParseJsonResponse(string body, string endpointAuthority, string model)
    {
        ChatResponse? parsed;
        try { parsed = JsonConvert.DeserializeObject<ChatResponse>(body, JsonSettings); }
        catch (Exception ex) { throw Fail("InvalidJson", endpointAuthority, model, ex.GetType().Name); }
        var choice = parsed?.Choices?.FirstOrDefault() ?? throw Fail("MissingChoice", endpointAuthority, model);
        if (choice.Message is null) throw Fail("MissingMessage", endpointAuthority, model);
        var blocks = new List<AgentContentBlock>();
        if (!string.IsNullOrEmpty(choice.Message.Content)) blocks.Add(new TextBlock(choice.Message.Content));
        foreach (var call in choice.Message.ToolCalls ?? [])
        {
            if (string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Function.Name))
                throw Fail("InvalidToolCall", endpointAuthority, model);
            JToken args;
            try { args = JToken.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments); }
            catch (Exception ex) { throw Fail("InvalidToolArguments", endpointAuthority, model, ex.GetType().Name); }
            if (args is not JObject) throw Fail("InvalidToolArguments", endpointAuthority, model);
            blocks.Add(new ToolCallBlock(new ToolCall(call.Id, call.Function.Name, args)));
        }
        return new AgentModelResponse(blocks, MapFinishReason(choice.FinishReason, endpointAuthority, model));
    }

    private AgentFinishReason MapFinishReason(string? finishReason, string endpointAuthority, string model) =>
        finishReason switch
        {
            "tool_calls" => AgentFinishReason.ToolCalls,
            "length" => AgentFinishReason.Length,
            "refusal" or "content_filter" => AgentFinishReason.Refusal,
            "stop" => AgentFinishReason.Stop,
            _ => throw Fail("UnsupportedFinishReason", endpointAuthority, model)
        };

    private AgentModelClientException Fail(string failureKind, string endpointAuthority, string model, string? errorType = null, int? statusCode = null)
    {
        logger.LogWarning(
            "Agent model request failed during {FailureKind}. StatusCode: {StatusCode}; error type: {ErrorType}; endpoint: {EndpointAuthority}; model: {Model}.",
            failureKind,
            statusCode,
            errorType,
            endpointAuthority,
            model);
        return new AgentModelClientException();
    }

    private static IEnumerable<ChatMessage> ToWireMessages(TranscriptMessage message)
    {
        if (message.Role == TranscriptRole.Tool)
        {
            foreach (var result in message.ToolResults)
            {
                yield return new ChatMessage("tool", result.Output?.ToString(Formatting.None) ?? result.Error ?? string.Empty,
                    ToolCallId: result.CallId);
            }
            yield break;
        }
        var text = string.Concat(message.Content.OfType<TextBlock>().Select(x => x.Text));
        yield return message.Role switch
        {
            TranscriptRole.System => new("system", text),
            TranscriptRole.User => new("user", text),
            TranscriptRole.Assistant => new("assistant", text,
                message.ToolCalls.Count == 0 ? null : message.ToolCalls.Select(ToWireCall).ToArray()),
            _ => throw new AgentModelClientException()
        };
    }

    private static WireToolCall ToWireCall(ToolCall call) => new(call.Id, new(call.Name, call.Arguments.ToString(Formatting.None)));
    private static WireTool ToWireTool(ToolDefinition tool) => new("function", new(tool.Name, tool.Description,
        tool.InputSchema.DeepClone()));

    private sealed class StreamingToolCall
    {
        public string? Id { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    // ReSharper disable NotAccessedPositionalProperty.Local
    private sealed record ChatRequest(string Model, IReadOnlyList<ChatMessage> Messages, IReadOnlyList<WireTool>? Tools, bool Stream = false, int MaxTokens = 2048);
    private sealed record ChatMessage(string Role, string? Content, IReadOnlyList<WireToolCall>? ToolCalls = null, string? ToolCallId = null);
    private sealed record WireTool(string Type, WireFunction Function);
    private sealed record WireFunction(string Name, string Description, JToken Parameters);
    private sealed record WireToolCall(string Id, WireFunctionCall Function, string Type = "function");
    // ReSharper restore NotAccessedPositionalProperty.Local
    private sealed record WireFunctionCall(string Name, string Arguments);
    private sealed record ChatResponse(List<Choice>? Choices);
    private sealed record Choice(WireAssistantMessage? Message, string? FinishReason);
    private sealed record WireAssistantMessage(string? Content, List<WireToolCall>? ToolCalls);
    private sealed record ChatStreamChunk(List<StreamChoice>? Choices);
    private sealed record StreamChoice(StreamDelta? Delta, string? FinishReason);
    private sealed record StreamDelta(string? Content, List<StreamToolCallDelta>? ToolCalls);
    private sealed record StreamToolCallDelta(int? Index, string? Id, StreamFunctionDelta? Function);
    private sealed record StreamFunctionDelta(string? Name, string? Arguments);
}

public sealed class AgentModelClientException() : Exception("The agent model request could not be completed.");
