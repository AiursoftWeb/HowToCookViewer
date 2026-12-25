using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Entities;
using Aiursoft.HowToCookViewer.Services;
using Aiursoft.HowToCookViewer.Services.Agents;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.HowToCookViewer.Tests;

[TestClass]
public class AgentStreamingTests
{
    private sealed class TestTemplateDbContext(DbContextOptions<TemplateDbContext> options)
        : TemplateDbContext(options);

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return await responder(request);
        }
    }

    private static GlobalSettingsService CreateSettings(string dbName)
    {
        var options = new DbContextOptionsBuilder<TemplateDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var db = new TestTemplateDbContext(options);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"GlobalSettings:{SettingsMap.OpenAiAgentInstance}"] = "https://ollama.example.com/v1/chat/completions",
                [$"GlobalSettings:{SettingsMap.OpenAiAgentModel}"] = "aiursoft-instruct:latest"
            })
            .Build();
        return new GlobalSettingsService(
            db,
            config,
            null!,
            new MemoryCache(new MemoryCacheOptions()),
            DataProtectionProvider.Create("HowToCookStreamingTests"),
            NullLogger<GlobalSettingsService>.Instance);
    }

    [TestMethod]
    public async Task OpenAiModelClient_StreamsSseTextDeltas_AndSetsStreamTrue()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_StreamsSseTextDeltas_AndSetsStreamTrue));
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Simmer \"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"for 45 minutes [R1].\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<(string Text, bool Reset)>();
        client.ConfigureTextDeltaObserver((delta, reset, _) =>
        {
            received.Add((delta, reset));
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("How long?")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Simmer for 45 minutes [R1].", string.Concat(response.Content.OfType<TextBlock>().Select(x => x.Text)));
        Assert.AreEqual(2, received.Count);
        Assert.AreEqual(("Simmer ", true), received[0]);
        Assert.AreEqual(("for 45 minutes [R1].", false), received[1]);

        var wireJson = JObject.Parse(handler.Bodies[0]);
        Assert.IsTrue(wireJson["stream"]!.Value<bool>());
    }

    [TestMethod]
    public async Task OpenAiModelClient_ResetsStreamedPreambleWhenToolCallsArrive()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_ResetsStreamedPreambleWhenToolCallsArrive));
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"content\":\"Checking recipes...\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"search_recipes\",\"arguments\":\"{\\\"query\\\":\\\"红烧肉\\\"}\"}}]},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
            "",
            "data: {\"choices\":[],\"usage\":{\"total_tokens\":42}}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<(string Text, bool Reset)>();
        client.ConfigureTextDeltaObserver((delta, reset, _) =>
        {
            received.Add((delta, reset));
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("红烧肉?")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.ToolCalls, response.FinishReason);
        Assert.AreEqual(2, received.Count);
        Assert.AreEqual(("Checking recipes...", true), received[0]);
        Assert.AreEqual((string.Empty, true), received[1]);
        var toolBlock = response.Content.OfType<ToolCallBlock>().Single();
        Assert.AreEqual("search_recipes", toolBlock.Call.Name);
    }

    private sealed class FaultySseStream(string initialChunk) : Stream
    {
        private readonly byte[] _chunk = Encoding.UTF8.GetBytes(initialChunk);
        private bool _sentChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentChunk)
            {
                _sentChunk = true;
                _chunk.CopyTo(buffer);
                return ValueTask.FromResult(_chunk.Length);
            }

            throw new IOException("Connection reset mid-stream.");
        }
    }

    [TestMethod]
    public async Task OpenAiModelClient_RetriesPreHeaderHttpRequestException_UpToTwoTimes_AndStreams()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_RetriesPreHeaderHttpRequestException_UpToTwoTimes_AndStreams));
        var attempts = 0;
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"content\":\"Recovered \"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"recipe!\"},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            if (attempts <= 2)
            {
                throw new HttpRequestException("The SSL connection could not be established.");
            }

            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<string>();
        client.ConfigureTextDeltaObserver((delta, _, _) =>
        {
            received.Add(delta);
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("Retry test")], []),
            CancellationToken.None);

        Assert.AreEqual(3, attempts);
        Assert.AreEqual(AgentFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Recovered recipe!", string.Concat(received));
    }

    [TestMethod]
    public async Task OpenAiModelClient_StopsAfterTwoRetries_WhenPreHeaderFailurePersists()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_StopsAfterTwoRetries_WhenPreHeaderFailurePersists));
        var attempts = 0;
        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            throw new HttpRequestException("Connection reset by peer.");
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        await Assert.ThrowsAsync<AgentModelClientException>(async () =>
            await client.CompleteAsync(new AgentModelRequest([TranscriptMessage.User("Fail test")], []), CancellationToken.None));
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task OpenAiModelClient_DoesNotRetry_WhenStreamFailsAfterHeadersReceived()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_DoesNotRetry_WhenStreamFailsAfterHeadersReceived));
        var attempts = 0;
        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FaultySseStream(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Partial\"},\"finish_reason\":null}]}\n\n"))
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<string>();
        client.ConfigureTextDeltaObserver((delta, _, _) =>
        {
            received.Add(delta);
            return ValueTask.CompletedTask;
        });

        await Assert.ThrowsAsync<AgentModelClientException>(async () =>
            await client.CompleteAsync(new AgentModelRequest([TranscriptMessage.User("Mid-stream fail")], []), CancellationToken.None));
        Assert.AreEqual(1, attempts);
        Assert.AreEqual("Partial", string.Concat(received));
    }

    [TestMethod]
    public async Task OpenAiModelClient_RespectsCancellationToken_DuringConnectRetryBackoff()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_RespectsCancellationToken_DuringConnectRetryBackoff));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        var attempts = 0;
        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            throw new HttpRequestException("Transient TLS reset.");
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        await Assert.ThrowsAsync<TaskCanceledException>(async () =>
            await client.CompleteAsync(new AgentModelRequest([TranscriptMessage.User("Cancel during backoff")], []), cts.Token));
        Assert.AreEqual(1, attempts);
    }
}
