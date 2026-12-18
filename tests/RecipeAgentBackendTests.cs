using System.Net;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Controllers;
using Aiursoft.HowToCookViewer.Entities;
using Aiursoft.HowToCookViewer.Services;
using Aiursoft.HowToCookViewer.Services.Agents;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.HowToCookViewer.Tests;

[TestClass]
public class RecipeAgentBackendTests
{
    private static TemplateDbContext CreateDb(string name)
    {
        var options = new DbContextOptionsBuilder<TemplateDbContext>()
            .UseInMemoryDatabase(name)
            .Options;
        return new TestTemplateDbContext(options);
    }

    private sealed class TestTemplateDbContext(DbContextOptions<TemplateDbContext> options)
        : TemplateDbContext(options);

    private static GlobalSettingsService CreateSettingsService(
        TemplateDbContext db,
        Dictionary<string, string?>? configOverrides = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configOverrides ?? new Dictionary<string, string?>())
            .Build();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var dataProtection = DataProtectionProvider.Create("HowToCookViewerTests");
        return new GlobalSettingsService(
            db,
            config,
            null!,
            cache,
            dataProtection,
            NullLogger<GlobalSettingsService>.Instance);
    }

    private sealed class StubLinkGenerator : LinkGenerator
    {
        public override string? GetPathByAddress<TAddress>(HttpContext httpContext, TAddress address, RouteValueDictionary values, RouteValueDictionary? ambientValues = null, PathString? pathBase = null, FragmentString fragment = default, LinkOptions? options = null) => null;
        public override string? GetPathByAddress<TAddress>(TAddress address, RouteValueDictionary values, PathString pathBase = default, FragmentString fragment = default, LinkOptions? options = null) => null;
        public override string? GetUriByAddress<TAddress>(HttpContext httpContext, TAddress address, RouteValueDictionary values, RouteValueDictionary? ambientValues = null, string? scheme = null, HostString? host = null, PathString? pathBase = null, FragmentString fragment = default, LinkOptions? options = null) => null;
        public override string? GetUriByAddress<TAddress>(TAddress address, RouteValueDictionary values, string? scheme, HostString host, PathString pathBase = default, FragmentString fragment = default, LinkOptions? options = null) => null;
    }

    private sealed class FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            if (request.Content is not null)
            {
                LastBody = await request.Content.ReadAsStringAsync(cancellationToken);
            }
            return responder(request);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ScriptedModelClient(params Func<AgentModelRequest, AgentModelResponse>[] steps) : IAgentModelClient
    {
        private int index;
        public List<AgentModelRequest> Requests { get; } = [];

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (index >= steps.Length)
                throw new InvalidOperationException("No scripted step remaining.");
            return ValueTask.FromResult(steps[index++](request));
        }
    }

    private sealed class ImmediateQueue : IRecipeConversationQueue
    {
        public List<Task> Pending { get; } = [];
        public void Enqueue(int lane, string name, Func<Task> work)
        {
            Pending.Add(Task.Run(work));
        }
    }

    private sealed class FakeHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [TestMethod]
    public void NormalizePageKey_ValidatesStrictly()
    {
        Assert.AreEqual("recipe:42", CurrentRecipeContextProvider.NormalizePageKey("recipe:42"));
        Assert.AreEqual("tip:7", CurrentRecipeContextProvider.NormalizePageKey("  TIP:7  "));
        Assert.IsNull(CurrentRecipeContextProvider.NormalizePageKey(null));
        Assert.IsNull(CurrentRecipeContextProvider.NormalizePageKey("recipe:0"));
        Assert.IsNull(CurrentRecipeContextProvider.NormalizePageKey("recipe:-5"));
        Assert.IsNull(CurrentRecipeContextProvider.NormalizePageKey("recipe:1; DROP TABLE Recipes"));
        Assert.IsNull(CurrentRecipeContextProvider.NormalizePageKey("../etc/passwd"));
    }

    [TestMethod]
    public async Task CurrentRecipeContextProvider_BuildsRecipeAndTipContexts()
    {
        await using var db = CreateDb(nameof(CurrentRecipeContextProvider_BuildsRecipeAndTipContexts));
        var recipe = new Recipe
        {
            Id = 10,
            Name = "西红柿炒鸡蛋",
            Category = "vegetable_dish",
            FilePath = "dishes/vegetable_dish/西红柿炒鸡蛋.md",
            Difficulty = 2,
            Calories = 320,
            Description = "一道经典家常菜。",
            Ingredients = "- 西红柿 2个\n- 鸡蛋 3个",
            Steps = "1. 先炒鸡蛋\n2. 再炒西红柿"
        };
        recipe.LocalizedRecipes.Add(new LocalizedRecipe
        {
            RecipeId = 10,
            Culture = "en-US",
            LocalizedName = "Scrambled Eggs with Tomatoes",
            LocalizedDescription = "A classic Chinese home-style dish.",
            LocalizedIngredients = "- 2 tomatoes\n- 3 eggs",
            LocalizedSteps = "1. Scramble eggs\n2. Stir-fry tomatoes"
        });
        db.Recipes.Add(recipe);
        db.Tips.Add(new Tip
        {
            Id = 3,
            Title = "油温判断技巧",
            Category = "learn",
            FilePath = "tips/learn/油温判断技巧.md",
            Content = "## 三成热\n微微冒烟。\n### 筷子测试\n放入筷子起小泡。"
        });
        await db.SaveChangesAsync();

        var settings = CreateSettingsService(db);
        var provider = new CurrentRecipeContextProvider(db, settings);

        var enCtx = await provider.BuildContextAsync("recipe:10", "en-US", switchedFromPreviousPage: true, previousPageKey: "tip:3");
        Assert.IsNotNull(enCtx);
        Assert.AreEqual("Scrambled Eggs with Tomatoes", enCtx.Title);
        Assert.AreEqual(2, enCtx.Difficulty);
        Assert.AreEqual(320, enCtx.Calories);
        Assert.Contains("https://github.com/Anduin2017/HowToCook/blob/master/dishes/vegetable_dish/", enCtx.EditUrl!);

        var formatted = CurrentRecipeContextProvider.FormatBoundedPromptBlock(enCtx);
        Assert.Contains("Navigation update: User switched viewing page from tip:3 to recipe:10", formatted);
        Assert.Contains("Scrambled Eggs with Tomatoes", formatted);
        Assert.Contains("320 kcal", formatted);

        var tipCtx = await provider.BuildContextAsync("tip:3", "zh-CN");
        Assert.IsNotNull(tipCtx);
        Assert.AreEqual("油温判断技巧", tipCtx.Title);
        Assert.IsGreaterThanOrEqualTo(2, tipCtx.OutlineHeadings.Count);
        Assert.AreEqual("## 三成热", tipCtx.OutlineHeadings[0]);
    }

    [TestMethod]
    public async Task RecipeSearchAgentTool_FindsRecipesByKeywordAndTips()
    {
        await using var db = CreateDb(nameof(RecipeSearchAgentTool_FindsRecipesByKeywordAndTips));
        var tomato = new Ingredient { Id = 1, Name = "西红柿" };
        var egg = new Ingredient { Id = 2, Name = "鸡蛋" };
        db.Ingredients.AddRange(tomato, egg);
        db.Recipes.Add(new Recipe
        {
            Id = 101,
            Name = "西红柿炒鸡蛋",
            Category = "vegetable_dish",
            FilePath = "dishes/vegetable_dish/西红柿炒鸡蛋.md",
            Difficulty = 2,
            Description = "酸甜可口",
            Ingredients = "西红柿、鸡蛋、盐、白糖",
            Steps = "先炒鸡蛋盛出，再炒西红柿出汁。",
            ConsumedIngredients = [tomato, egg]
        });
        db.Tips.Add(new Tip
        {
            Id = 201,
            Title = "油温判断技巧",
            Category = "learn",
            FilePath = "tips/learn/油温判断技巧.md",
            Content = "油温三成热时适合滑炒鸡蛋。"
        });
        await db.SaveChangesAsync();

        var settings = CreateSettingsService(db);
        var cache = new RecipeEmbeddingCache(NullLogger<RecipeEmbeddingCache>.Instance);
        var vectorSearch = new RecipeVectorSearchService(
            db,
            cache,
            settings,
            new StubHttpClientFactory(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))),
            NullLogger<RecipeVectorSearchService>.Instance);

        var tool = new RecipeSearchAgentTool(db, vectorSearch, new StubLinkGenerator(), new HttpContextAccessor());
        var catalog = new RecipeAgentToolCatalog(tool);
        Assert.HasCount(1, catalog.GetTools());

        var events = new List<RecipeProcessEvent>();
        tool.ConfigureExecution(0, "zh-CN", string.Empty, (ev, _) =>
        {
            events.Add(ev);
            return ValueTask.CompletedTask;
        });

        var result = await tool.ExecuteAsync(new JObject { ["query"] = "鸡蛋" }, CancellationToken.None);
        var resultsArray = result["results"] as JArray;
        Assert.IsNotNull(resultsArray);
        Assert.IsGreaterThanOrEqualTo(2, resultsArray.Count);
        Assert.IsFalse(tool.LastEvidence.UsedVectorSearch);
        Assert.IsGreaterThanOrEqualTo(2, tool.LastEvidence.Citations.Count);
        Assert.IsGreaterThanOrEqualTo(1, tool.LastEvidence.Total);
        Assert.IsTrue(tool.Citations.Any(c => c.Url == "/Recipes/Detail/101" && c.Label == "[R1]"));
        Assert.IsTrue(tool.Citations.Any(c => c.Url == "/Tips/Detail/201"));
        Assert.HasCount(1, events);
        Assert.AreEqual(RecipeProcessEvent.Succeeded, events[0].Status);
    }

    [TestMethod]
    public async Task GroundedRecipeAnswerService_SupportsMultiTurnAndEnforcesFreshSearchOnPageSwitch()
    {
        await using var db = CreateDb(nameof(GroundedRecipeAnswerService_SupportsMultiTurnAndEnforcesFreshSearchOnPageSwitch));
        db.Recipes.Add(new Recipe
        {
            Id = 55,
            Name = "宫保鸡丁",
            Category = "meat_dish",
            FilePath = "dishes/meat_dish/宫保鸡丁.md",
            Difficulty = 3,
            Description = "川菜经典",
            Ingredients = "鸡胸肉 250g、花生米 50g、干辣椒",
            Steps = "鸡丁腌制后滑油，再与花生米和宫保汁爆炒。"
        });
        await db.SaveChangesAsync();

        var settings = CreateSettingsService(db);
        var vectorSearch = new RecipeVectorSearchService(
            db,
            new RecipeEmbeddingCache(NullLogger<RecipeEmbeddingCache>.Instance),
            settings,
            new StubHttpClientFactory(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))),
            NullLogger<RecipeVectorSearchService>.Instance);
        var searchTool = new RecipeSearchAgentTool(db, vectorSearch, new StubLinkGenerator(), new HttpContextAccessor());
        var catalog = new RecipeAgentToolCatalog(searchTool);
        var limiter = new AgentRequestLimiter();

        // Turn 1: searches search_recipes and cites [R1]
        var model = new ScriptedModelClient(
            _ => new AgentModelResponse(
                [new ToolCallBlock(new ToolCall("c1", RecipeSearchAgentTool.Name, new JObject { ["query"] = "宫保鸡丁" }))],
                AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse(
                [new TextBlock("宫保鸡丁需要鸡胸肉和花生米 [R1]。")]),
            // Turn 2 (same page follow-up): reuses [R1] without calling search_recipes again
            _ => new AgentModelResponse(
                [new TextBlock("步骤是先腌制鸡丁再爆炒 [R1]。")]),
            // Turn 3 (switched page): tries to reuse [R1] without searching -> must be rejected as InsufficientEvidence
            _ => new AgentModelResponse(
                [new TextBlock("还是引用旧的 [R1]。")]));

        var runner = AgentRunnerFactory.CreateBounded(model);
        var service = new GroundedRecipeAnswerService(runner, catalog, searchTool, limiter, settings);

        var turn1 = await service.ExecuteTurnAsync(
            "宫保鸡丁需要什么食材？", [], 0, "zh-CN", "", null, null, CancellationToken.None);
        Assert.AreEqual(RecipeAnswerStatus.Completed, turn1.Answer.Status);
        Assert.IsTrue(turn1.Answer.HasSufficientEvidence);
        Assert.HasCount(1, turn1.Answer.Citations);
        Assert.AreEqual("[R1]", turn1.Answer.Citations[0].Label);

        // Turn 2: same page, prior citations available
        var turn2 = await service.ExecuteTurnAsync(
            "步骤更通俗点说呢？",
            turn1.Transcript,
            turn1.NextLabel,
            "zh-CN",
            "",
            null,
            null,
            CancellationToken.None,
            new RecipeTurnContext(turn1.TurnCitations!, null, SwitchedPage: false));
        Assert.AreEqual(RecipeAnswerStatus.Completed, turn2.Answer.Status);
        Assert.IsTrue(turn2.Answer.HasSufficientEvidence);
        Assert.AreEqual("[R1]", turn2.Answer.Citations[0].Label);

        // Turn 3: switched page without fresh search -> rejected
        var turn3 = await service.ExecuteTurnAsync(
            "这道新菜怎么做？",
            turn2.Transcript,
            turn2.NextLabel,
            "zh-CN",
            "",
            null,
            null,
            CancellationToken.None,
            new RecipeTurnContext(turn1.TurnCitations!, null, SwitchedPage: true));
        Assert.AreEqual(RecipeAnswerStatus.InsufficientEvidence, turn3.Answer.Status);
        Assert.IsFalse(turn3.Answer.HasSufficientEvidence);
        Assert.HasCount(4, model.Requests);
    }

    [TestMethod]
    public async Task GroundedRecipeAnswerService_MaxIterationsSynthesizesGroundedAnswerWithoutTools()
    {
        await using var db = CreateDb(nameof(GroundedRecipeAnswerService_MaxIterationsSynthesizesGroundedAnswerWithoutTools));
        db.Recipes.Add(new Recipe
        {
            Id = 56,
            Name = "麻婆豆腐",
            Category = "meat_dish",
            FilePath = "dishes/meat_dish/麻婆豆腐.md",
            Difficulty = 3,
            Description = "麻辣鲜香",
            Ingredients = "嫩豆腐 400g、牛肉末 100g、郫县豆瓣酱",
            Steps = "豆腐焯水，炒香豆瓣酱和牛肉末后烧制勾芡。"
        });
        await db.SaveChangesAsync();

        var settings = CreateSettingsService(db);
        var vectorSearch = new RecipeVectorSearchService(
            db,
            new RecipeEmbeddingCache(NullLogger<RecipeEmbeddingCache>.Instance),
            settings,
            new StubHttpClientFactory(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))),
            NullLogger<RecipeVectorSearchService>.Instance);
        var searchTool = new RecipeSearchAgentTool(db, vectorSearch, new StubLinkGenerator(), new HttpContextAccessor());
        var catalog = new RecipeAgentToolCatalog(searchTool);
        var limiter = new AgentRequestLimiter();

        var model = new ScriptedModelClient(
            _ => new AgentModelResponse(
                [new ToolCallBlock(new ToolCall("c1", RecipeSearchAgentTool.Name, new JObject { ["query"] = "麻婆豆腐" }))],
                AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse(
                [new ToolCallBlock(new ToolCall("c2", RecipeSearchAgentTool.Name, new JObject { ["query"] = "豆瓣酱" }))],
                AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse(
                [new ToolCallBlock(new ToolCall("c3", RecipeSearchAgentTool.Name, new JObject { ["query"] = "豆腐" }))],
                AgentFinishReason.ToolCalls),
            req =>
            {
                Assert.IsEmpty(req.Tools);
                return new AgentModelResponse([new TextBlock("麻婆豆腐需要嫩豆腐、牛肉末和郫县豆瓣酱 [R1]。")]);
            });

        var runner = AgentRunnerFactory.CreateBounded(model);
        var service = new GroundedRecipeAnswerService(runner, catalog, searchTool, limiter, settings);

        var turn = await service.ExecuteTurnAsync(
            "麻婆豆腐怎么做？", [], 0, "zh-CN", "", null, null, CancellationToken.None);

        Assert.AreEqual(RecipeAnswerStatus.Completed, turn.Answer.Status);
        Assert.IsTrue(turn.Answer.HasSufficientEvidence);
        Assert.AreEqual("麻婆豆腐需要嫩豆腐、牛肉末和郫县豆瓣酱 [R1]。", turn.Answer.Answer);
        Assert.HasCount(1, turn.Answer.Citations);
        Assert.AreEqual("[R1]", turn.Answer.Citations[0].Label);
        Assert.HasCount(4, model.Requests);
        Assert.IsEmpty(model.Requests[3].Tools);
        var synthesisReminder = model.Requests[3].Transcript.Last();
        Assert.AreEqual(TranscriptRole.User, synthesisReminder.Role);
        Assert.IsTrue(synthesisReminder.IsMeta);
        TranscriptValidator.Validate(turn.Transcript);
        Assert.IsFalse(turn.Transcript.Any(m =>
            m.Content.OfType<TextBlock>().Any(b => b.Text.Contains("search step limit", StringComparison.OrdinalIgnoreCase))));
    }

    [TestMethod]
    public async Task OpenAiCompatibleAgentModelClient_ParsesToolCallAndStopAndSendsBearerToken()
    {
        await using var db = CreateDb(nameof(OpenAiCompatibleAgentModelClient_ParsesToolCallAndStopAndSendsBearerToken));
        var settings = CreateSettingsService(db, new Dictionary<string, string?>
        {
            [$"GlobalSettings:{SettingsMap.OpenAiAgentInstance}"] = "https://ollama.example.com/v1/chat/completions",
            [$"GlobalSettings:{SettingsMap.OpenAiAgentModel}"] = "aiursoft-instruct:latest",
            [$"GlobalSettings:{SettingsMap.OpenAiAgentApiToken}"] = "test-secret-token"
        });

        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"finish_reason":"tool_calls","message":{"content":"","tool_calls":[{"id":"call_1","type":"function","function":{"name":"search_recipes","arguments":"{\"query\":\"蛋炒饭\"}"}}]}}]}""",
                Encoding.UTF8,
                "application/json")
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("怎么做蛋炒饭")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.ToolCalls, response.FinishReason);
        Assert.AreEqual("Bearer", handler.LastRequest?.Headers.Authorization?.Scheme);
        Assert.AreEqual("test-secret-token", handler.LastRequest?.Headers.Authorization?.Parameter);
        Assert.Contains("aiursoft-instruct:latest", handler.LastBody!);
        Assert.DoesNotContain("\"tools\"", handler.LastBody!);
        var toolBlock = response.Content.OfType<ToolCallBlock>().Single();
        Assert.AreEqual("search_recipes", toolBlock.Call.Name);
        Assert.AreEqual("蛋炒饭", toolBlock.Call.Arguments["query"]?.Value<string>());
    }

    [TestMethod]
    public async Task RecipeConversationService_ListsSwitchesDeletesAndEnforcesOwnerIsolation()
    {
        var services = new ServiceCollection();
        services.AddScoped<IRecipeTurnExecutor>(_ => new StubTurnExecutor());
        await using var provider = services.BuildServiceProvider();

        var queue = new ImmediateQueue();
        var limiter = new AgentRequestLimiter();
        using var conversationService = new RecipeConversationService(
            queue,
            provider.GetRequiredService<IServiceScopeFactory>(),
            limiter,
            new FakeHostApplicationLifetime(),
            TimeProvider.System,
            NullLogger<RecipeConversationService>.Instance);

        var admission = await conversationService.SendAsync("user-a", "番茄炒蛋怎么做", null, "zh-CN", "", CancellationToken.None, "recipe:10");
        Assert.IsNull(admission.Error);
        Assert.IsNotNull(admission.ConversationId);
        await Task.WhenAll(queue.Pending);

        var snap = conversationService.Status("user-a", admission.ConversationId.Value);
        Assert.IsNotNull(snap);
        Assert.AreEqual("Completed", snap.State);
        Assert.HasCount(2, snap.Messages);

        // Other user cannot inspect or delete user-a's conversation
        Assert.IsNull(conversationService.Status("user-b", admission.ConversationId.Value));
        Assert.IsFalse(conversationService.Delete("user-b", admission.ConversationId.Value));

        var list = conversationService.ListConversations("user-a");
        Assert.HasCount(1, list);
        Assert.AreEqual("番茄炒蛋怎么做", list[0].Title);

        Assert.IsTrue(conversationService.Delete("user-a", admission.ConversationId.Value));
        Assert.IsEmpty(conversationService.ListConversations("user-a"));
    }

    [TestMethod]
    public async Task RecipeConversationService_InsufficientEvidenceClearsPriorCitations()
    {
        var recordingExecutor = new RecordingSequenceTurnExecutor();
        var citation = new RecipeCitation("[R1]", "西红柿炒鸡蛋", "dishes/vegetable_dish/西红柿炒鸡蛋.md", "先炒蛋", "/Recipes/Detail/10");
        recordingExecutor.Results.Enqueue(new RecipeTurnResult(
            new GroundedRecipeAnswer("先炒鸡蛋 [R1]。", [citation], true),
            [TranscriptMessage.User("q1"), TranscriptMessage.Assistant([new TextBlock("先炒鸡蛋 [R1]。")])],
            1,
            TurnCitations: [citation]));
        recordingExecutor.Results.Enqueue(new RecipeTurnResult(
            new GroundedRecipeAnswer("Insufficient", [], false, RecipeAnswerStatus.InsufficientEvidence),
            [TranscriptMessage.User("q1"), TranscriptMessage.Assistant([new TextBlock("先炒鸡蛋 [R1]。")]),
                TranscriptMessage.User("chitchat"), TranscriptMessage.Assistant([new TextBlock("Insufficient")])],
            1));
        recordingExecutor.Results.Enqueue(new RecipeTurnResult(
            new GroundedRecipeAnswer("Insufficient", [], false, RecipeAnswerStatus.InsufficientEvidence),
            [TranscriptMessage.User("follow-up"), TranscriptMessage.Assistant([new TextBlock("Insufficient")])],
            1));

        var services = new ServiceCollection();
        services.AddScoped<IRecipeTurnExecutor>(_ => recordingExecutor);
        await using var provider = services.BuildServiceProvider();

        var queue = new ImmediateQueue();
        var limiter = new AgentRequestLimiter();
        using var conversationService = new RecipeConversationService(
            queue,
            provider.GetRequiredService<IServiceScopeFactory>(),
            limiter,
            new FakeHostApplicationLifetime(),
            TimeProvider.System,
            NullLogger<RecipeConversationService>.Instance);

        var t1 = await conversationService.SendAsync("user-a", "q1", null, "zh-CN", "", CancellationToken.None);
        await Task.WhenAll(queue.Pending);
        queue.Pending.Clear();

        await conversationService.SendAsync("user-a", "chitchat", t1.ConversationId, "zh-CN", "", CancellationToken.None);
        await Task.WhenAll(queue.Pending);
        queue.Pending.Clear();

        await conversationService.SendAsync("user-a", "follow-up", t1.ConversationId, "zh-CN", "", CancellationToken.None);
        await Task.WhenAll(queue.Pending);

        Assert.HasCount(1, recordingExecutor.Contexts[1]!.PriorCitations);
        Assert.IsEmpty(recordingExecutor.Contexts[2]!.PriorCitations);
    }

    [TestMethod]
    public void AgentControllerStatusHasDedicatedPollingLimitWithoutClassLevelCap()
    {
        var controllerType = typeof(AgentController);
        Assert.IsEmpty(controllerType.GetCustomAttributes(typeof(LimitPerMin), false));
        var statusMethod = controllerType.GetMethod(nameof(AgentController.Status));
        Assert.IsNotNull(statusMethod);
        Assert.HasCount(1, statusMethod.GetCustomAttributes(typeof(LimitPerMin), false));
    }

    [TestMethod]
    public async Task GroundedRecipeAnswerService_ModelExceptionCallbackLogsStructuredFailure()
    {
        await using var db = CreateDb(nameof(GroundedRecipeAnswerService_ModelExceptionCallbackLogsStructuredFailure));
        var settings = CreateSettingsService(db);
        var vectorSearch = new RecipeVectorSearchService(
            db,
            new RecipeEmbeddingCache(NullLogger<RecipeEmbeddingCache>.Instance),
            settings,
            new StubHttpClientFactory(new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError))),
            NullLogger<RecipeVectorSearchService>.Instance);
        var searchTool = new RecipeSearchAgentTool(db, vectorSearch, new StubLinkGenerator(), new HttpContextAccessor());
        var catalog = new RecipeAgentToolCatalog(searchTool);
        var limiter = new AgentRequestLimiter();
        var logger = new CapturingLogger<GroundedRecipeAnswerService>();
        var service = new GroundedRecipeAnswerService(
            AgentRunnerFactory.CreateBounded(new ThrowingModelClient(new InvalidOperationException("internal-provider-detail"))),
            catalog,
            searchTool,
            limiter,
            settings,
            null,
            logger);

        var turn = await service.ExecuteTurnAsync(
            "番茄炒蛋怎么做？",
            [],
            0,
            "zh-CN",
            "",
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(RecipeAnswerStatus.ModelFailure, turn.Answer.Status);
        Assert.AreEqual(ModelFailureKind.ClientException, turn.Run?.Failure?.ModelFailureKind);
        Assert.AreEqual(nameof(InvalidOperationException), turn.Run?.Failure?.ExceptionType);
        Assert.IsTrue(logger.Messages.Any(message =>
            message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal) &&
            message.Contains("iteration 1", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RecipeConversationService_StructuredFailureMetadataPreservesSafeBoundaryAndLogsDetailedFailure()
    {
        var modelException = new HttpRequestException("sensitive-provider-secret");
        var toolException = new InvalidOperationException("sensitive-tool-secret");
        var executor = new StructuredFailureTurnExecutor(
            [
                new(1, 1, AgentRunEventKind.ToolExecutionCompleted,
                    ToolCallId: "call-1",
                    ToolName: RecipeSearchAgentTool.Name,
                    ToolOutcome: ToolOutcome.Failed,
                    Error: "sensitive-tool-secret",
                    FailureExceptionType: nameof(InvalidOperationException)),
                new(2, 1, AgentRunEventKind.RunCompleted,
                    RunOutcome: AgentRunOutcome.ModelFailure,
                    Error: "sensitive-provider-secret",
                    FailureKind: ModelFailureKind.ClientException,
                    FailureExceptionType: nameof(HttpRequestException))
            ],
            new RecipeTurnResult(
                new GroundedRecipeAnswer(string.Empty, [], false, RecipeAnswerStatus.ModelFailure),
                [TranscriptMessage.System("rules"), TranscriptMessage.User("question")],
                0,
                Run: new AgentRunResult(
                    AgentRunOutcome.ModelFailure,
                    string.Empty,
                    [],
                    [new ToolResult("call-1", RecipeSearchAgentTool.Name, ToolOutcome.Failed, Error: "sensitive-tool-secret")],
                    [new ToolTrace("call-1", RecipeSearchAgentTool.Name, ToolOutcome.Failed, TimeSpan.FromMilliseconds(12), "sensitive-tool-secret", toolException)],
                    [TranscriptMessage.System("rules"), TranscriptMessage.User("question")],
                    1,
                    Failure: new AgentRunFailure("sensitive-provider-secret", nameof(HttpRequestException), modelException, ModelFailureKind.ClientException))));

        var services = new ServiceCollection();
        services.AddScoped<IRecipeTurnExecutor>(_ => executor);
        await using var provider = services.BuildServiceProvider();

        var queue = new ImmediateQueue();
        var limiter = new AgentRequestLimiter();
        var logger = new CapturingLogger<RecipeConversationService>();
        using var conversationService = new RecipeConversationService(
            queue,
            provider.GetRequiredService<IServiceScopeFactory>(),
            limiter,
            new FakeHostApplicationLifetime(),
            TimeProvider.System,
            logger);

        var admission = await conversationService.SendAsync("user-a", "番茄炒蛋怎么做", null, "zh-CN", "", CancellationToken.None);
        Assert.IsNull(admission.Error);
        await Task.WhenAll(queue.Pending);

        var snapshot = conversationService.Status("user-a", admission.ConversationId!.Value)!;
        Assert.AreEqual("Error", snapshot.State);
        Assert.AreEqual("ModelFailure", snapshot.ErrorMessage);
        var serializedMeta = Newtonsoft.Json.JsonConvert.SerializeObject(snapshot.MetaEvents);
        Assert.IsFalse(serializedMeta.Contains("sensitive-provider-secret", StringComparison.Ordinal));
        Assert.IsFalse(serializedMeta.Contains("sensitive-tool-secret", StringComparison.Ordinal));

        var runCompleted = snapshot.MetaEvents!.Single(item => item.Kind == AgentRunEventKind.RunCompleted.ToString());
        Assert.AreEqual("ModelFailure", runCompleted.FailureCategory);
        Assert.AreEqual(ModelFailureKind.ClientException, runCompleted.FailureKind);
        Assert.AreEqual(nameof(HttpRequestException), runCompleted.FailureExceptionType);

        var runResult = snapshot.MetaEvents!.Single(item => item.Kind == "RunResult");
        Assert.AreEqual("ModelFailure", runResult.FailureCategory);
        Assert.AreEqual(ModelFailureKind.ClientException, runResult.FailureKind);
        Assert.AreEqual(nameof(HttpRequestException), runResult.FailureExceptionType);

        var toolCompleted = snapshot.MetaEvents!.Single(item => item.Kind == AgentRunEventKind.ToolExecutionCompleted.ToString());
        Assert.AreEqual(nameof(InvalidOperationException), toolCompleted.FailureExceptionType);

        var logs = string.Join("\n", logger.Messages);
        Assert.IsTrue(logs.Contains("sensitive-provider-secret", StringComparison.Ordinal));
        Assert.IsTrue(logs.Contains(nameof(HttpRequestException), StringComparison.Ordinal));
        Assert.IsTrue(logs.Contains("ClientException", StringComparison.Ordinal));
        Assert.IsTrue(logs.Contains("sensitive-tool-secret", StringComparison.Ordinal));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add($"{logLevel}: {formatter(state, exception)}");
    }

    private sealed class ThrowingModelClient(Exception exception) : IAgentModelClient
    {
        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            throw exception;
    }

    private sealed class StructuredFailureTurnExecutor(
        IReadOnlyList<AgentRunEvent> agentEvents,
        RecipeTurnResult result) : IRecipeTurnExecutor
    {
        public async Task<RecipeTurnResult> ExecuteTurnAsync(
            string question,
            IReadOnlyList<TranscriptMessage> history,
            int nextLabel,
            string culture,
            string? pathBase,
            Func<AgentRunEvent, CancellationToken, ValueTask>? onProgress,
            Func<RecipeProcessEvent, CancellationToken, ValueTask>? onProcess,
            CancellationToken cancellationToken,
            RecipeTurnContext? turnContext = null)
        {
            if (onProgress is not null)
            {
                foreach (var agentEvent in agentEvents)
                {
                    await onProgress(agentEvent, cancellationToken);
                }
            }
            return result;
        }
    }

    private sealed class RecordingSequenceTurnExecutor : IRecipeTurnExecutor
    {
        public Queue<RecipeTurnResult> Results { get; } = new();
        public List<RecipeTurnContext?> Contexts { get; } = [];

        public Task<RecipeTurnResult> ExecuteTurnAsync(
            string question,
            IReadOnlyList<TranscriptMessage> history,
            int nextLabel,
            string culture,
            string? pathBase,
            Func<AgentRunEvent, CancellationToken, ValueTask>? onProgress,
            Func<RecipeProcessEvent, CancellationToken, ValueTask>? onProcess,
            CancellationToken cancellationToken,
            RecipeTurnContext? turnContext = null)
        {
            Contexts.Add(turnContext);
            return Task.FromResult(Results.Dequeue());
        }
    }

    private sealed class StubTurnExecutor : IRecipeTurnExecutor
    {
        public Task<RecipeTurnResult> ExecuteTurnAsync(
            string question,
            IReadOnlyList<TranscriptMessage> history,
            int nextLabel,
            string culture,
            string? pathBase,
            Func<AgentRunEvent, CancellationToken, ValueTask>? onProgress,
            Func<RecipeProcessEvent, CancellationToken, ValueTask>? onProcess,
            CancellationToken cancellationToken,
            RecipeTurnContext? turnContext = null)
        {
            var citation = new RecipeCitation("[R1]", "西红柿炒鸡蛋", "dishes/vegetable_dish/西红柿炒鸡蛋.md", "先炒蛋", "/Recipes/Detail/10");
            return Task.FromResult(new RecipeTurnResult(
                new GroundedRecipeAnswer("先炒鸡蛋再炒西红柿 [R1]。", [citation], true),
                [TranscriptMessage.User(question), TranscriptMessage.Assistant([new TextBlock("先炒鸡蛋再炒西红柿 [R1]。")])],
                nextLabel + 1,
                TurnCitations: [citation]));
        }
    }
}
