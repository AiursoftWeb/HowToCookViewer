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
}
