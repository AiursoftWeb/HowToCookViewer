using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;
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
public class RecipeReadAndRetrievalTests
{
    private sealed class TestTemplateDbContext(DbContextOptions<TemplateDbContext> options)
        : TemplateDbContext(options);

    private sealed class StubLinkGenerator : LinkGenerator
    {
        public override string? GetPathByAddress<TAddress>(HttpContext httpContext, TAddress address, RouteValueDictionary values, RouteValueDictionary? ambientValues = null, PathString? pathBase = null, FragmentString fragment = default, LinkOptions? options = null) => null;
        public override string? GetPathByAddress<TAddress>(TAddress address, RouteValueDictionary values, PathString pathBase = default, FragmentString fragment = default, LinkOptions? options = null) => null;
        public override string? GetUriByAddress<TAddress>(HttpContext httpContext, TAddress address, RouteValueDictionary values, RouteValueDictionary? ambientValues = null, string? scheme = null, HostString? host = null, PathString? pathBase = null, FragmentString fragment = default, LinkOptions? options = null) => null;
        public override string? GetUriByAddress<TAddress>(TAddress address, RouteValueDictionary values, string? scheme, HostString host, PathString pathBase = default, FragmentString fragment = default, LinkOptions? options = null) => null;
    }

    private sealed class ScriptedModelClient(params Func<AgentModelRequest, AgentModelResponse>[] steps) : IAgentModelClient
    {
        private int index;

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            if (index >= steps.Length)
                throw new InvalidOperationException("Unexpected extra model call.");
            return ValueTask.FromResult(steps[index++](request));
        }
    }

    private static (TemplateDbContext Db, GlobalSettingsService Settings, RecipeSearchAgentTool SearchTool, RecipeReadAgentTool ReadTool)
        CreateFixture(string dbName)
    {
        var options = new DbContextOptionsBuilder<TemplateDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var db = new TestTemplateDbContext(options);
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var cache = new MemoryCache(new MemoryCacheOptions());
        var settings = new GlobalSettingsService(
            db,
            config,
            null!,
            cache,
            DataProtectionProvider.Create("HowToCookReadTests"),
            NullLogger<GlobalSettingsService>.Instance);
        var vectorSearch = new RecipeVectorSearchService(
            db,
            new RecipeEmbeddingCache(NullLogger<RecipeEmbeddingCache>.Instance),
            settings,
            null!,
            NullLogger<RecipeVectorSearchService>.Instance);
        var searchTool = new RecipeSearchAgentTool(db, vectorSearch, new StubLinkGenerator(), new HttpContextAccessor());
        var readTool = new RecipeReadAgentTool(db, searchTool);
        return (db, settings, searchTool, readTool);
    }

    [TestMethod]
    public async Task ReadRecipeTool_ReadsByPathAndPageKey_JumpsToSection_Paginates_DeduplicatesCitations_AndRejectsInvalidOrDeleted()
    {
        var (db, _, searchTool, readTool) = CreateFixture(nameof(ReadRecipeTool_ReadsByPathAndPageKey_JumpsToSection_Paginates_DeduplicatesCitations_AndRejectsInvalidOrDeleted));
        await using var _ = db;

        var longSteps = new StringBuilder();
        for (var i = 1; i <= 120; i++)
        {
            longSteps.AppendLine($"Step {i}: Simmer gently over medium-low heat and stir evenly so the sauce does not burn.");
        }

        var recipe = new Recipe
        {
            Name = "红烧肉",
            FilePath = "dishes/meat_dish/红烧肉/红烧肉.md",
            Category = "meat_dish",
            Description = "经典家常红烧肉。",
            Ingredients = "- 五花肉 500g\n- 冰糖 30g",
            Steps = longSteps.ToString(),
            Notes = "出锅前记得大火收汁，秘诀代号：SECRET-TAIL-99881。",
            IsDeleted = false
        };
        var deletedRecipe = new Recipe
        {
            Name = "已删除菜谱",
            FilePath = "dishes/meat_dish/deleted.md",
            Category = "meat_dish",
            Steps = "不应被读到",
            IsDeleted = true
        };
        db.Recipes.AddRange(recipe, deletedRecipe);
        await db.SaveChangesAsync();

        searchTool.ConfigureExecution(0, "zh-CN", string.Empty);

        // 1. Paginated read by path
        var page1 = (JObject)await readTool.ExecuteAsync(new JObject { ["path"] = recipe.FilePath }, CancellationToken.None);
        Assert.IsTrue(page1["found"]!.Value<bool>());
        Assert.AreEqual("[R1]", page1["citation"]!.Value<string>());
        Assert.IsTrue(page1["has_more"]!.Value<bool>());
        var nextOffset = page1["next_offset"]!.Value<int>();
        Assert.AreEqual(RecipeReadAgentTool.MaxChunkLength, nextOffset);

        // 2. Section jump by page key ("recipe:{id}") reuses same citation [R1]
        var notesChunk = (JObject)await readTool.ExecuteAsync(
            new JObject { ["path"] = $"recipe:{recipe.Id}", ["section"] = "Additional Notes" },
            CancellationToken.None);
        Assert.IsTrue(notesChunk["found"]!.Value<bool>());
        Assert.IsTrue(notesChunk["matched_section"]!.Value<bool>());
        Assert.AreEqual("[R1]", notesChunk["citation"]!.Value<string>());
        Assert.Contains("SECRET-TAIL-99881", notesChunk["content"]!.Value<string>()!);
        Assert.AreEqual(1, searchTool.Citations.Count);

        // 3. Path traversal and deleted recipes return found=false and emit no new citations
        var traversal = (JObject)await readTool.ExecuteAsync(new JObject { ["path"] = "../secrets.md" }, CancellationToken.None);
        Assert.IsFalse(traversal["found"]!.Value<bool>());

        var deleted = (JObject)await readTool.ExecuteAsync(new JObject { ["path"] = deletedRecipe.FilePath }, CancellationToken.None);
        Assert.IsFalse(deleted["found"]!.Value<bool>());
        Assert.AreEqual(1, searchTool.Citations.Count);
    }

    [TestMethod]
    public async Task ReadRecipeTool_ReadsCookingTipByPathAndPageKey()
    {
        var (db, _, searchTool, readTool) = CreateFixture(nameof(ReadRecipeTool_ReadsCookingTipByPathAndPageKey));
        await using var _ = db;

        var tip = new Tip
        {
            Title = "焯水技巧",
            FilePath = "tips/learn/焯水.md",
            Category = "learn",
            Content = "# 焯水技巧\n\n## 冷水下锅\n肉类一般冷水下锅。\n\n## 沸水下锅\n绿叶蔬菜沸水下锅并加几滴油。",
            IsDeleted = false
        };
        db.Tips.Add(tip);
        await db.SaveChangesAsync();

        searchTool.ConfigureExecution(0, "zh-CN", string.Empty);

        var res = (JObject)await readTool.ExecuteAsync(
            new JObject { ["path"] = $"tip:{tip.Id}", ["section"] = "沸水下锅" },
            CancellationToken.None);
        Assert.IsTrue(res["found"]!.Value<bool>());
        Assert.IsTrue(res["matched_section"]!.Value<bool>());
        Assert.AreEqual("[R1]", res["citation"]!.Value<string>());
        Assert.Contains("绿叶蔬菜沸水下锅", res["content"]!.Value<string>()!);
    }

    [TestMethod]
    public void FindBestExcerptStart_FindsRareTailTermDespiteRepeatedEarlyTokens()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Braised Pork Guide");
        for (var i = 1; i <= 20; i++)
        {
            sb.AppendLine($"## Early Step {i}");
            sb.AppendLine("Cook the pork slowly in the pot with water and stir the pork carefully so the pork stays tender.");
        }
        sb.AppendLine("## Additional Notes");
        sb.AppendLine("For smoky aroma, add cardamom-pod-77412 right before finishing the pork.");
        var content = sb.ToString();

        var start = RecipeSearchAgentTool.FindBestExcerptStart(content, "what can we use for pork cardamom-pod-77412");
        var excerpt = content.Substring(start, Math.Min(1800, content.Length - start));
        Assert.Contains("cardamom-pod-77412", excerpt);
    }

    [TestMethod]
    public void ExtractOutlineHeadings_PrioritizeTopLevel_PreservesTailH2Sections()
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Ingredients and Tools");
        for (var i = 1; i <= 15; i++)
        {
            sb.AppendLine($"### Sub Ingredient Group {i}");
            sb.AppendLine("Details.");
        }
        sb.AppendLine("## Steps");
        sb.AppendLine("Do this.");
        sb.AppendLine("## Additional Notes");
        sb.AppendLine("Tail tip.");

        var headings = CurrentRecipeContextProvider.ExtractOutlineHeadings(sb.ToString(), maxHeadings: 8, prioritizeTopLevel: true);
        CollectionAssert.Contains(headings.ToList(), "## Ingredients and Tools");
        CollectionAssert.Contains(headings.ToList(), "## Steps");
        CollectionAssert.Contains(headings.ToList(), "## Additional Notes");
    }

    [TestMethod]
    public async Task GroundedRecipeAnswerService_AcceptsReadRecipeAsValidEvidence()
    {
        var (db, settings, searchTool, readTool) = CreateFixture(nameof(GroundedRecipeAnswerService_AcceptsReadRecipeAsValidEvidence));
        await using var _ = db;

        var recipe = new Recipe
        {
            Name = "番茄炒蛋",
            FilePath = "dishes/vegetable_dish/番茄炒蛋.md",
            Category = "vegetable_dish",
            Steps = "先炒鸡蛋盛出，再炒番茄出汁后倒回鸡蛋。",
            Notes = "加少许白糖可以中和酸味。",
            IsDeleted = false
        };
        db.Recipes.Add(recipe);
        await db.SaveChangesAsync();

        var catalog = new RecipeAgentToolCatalog(searchTool, readTool);
        var limiter = new AgentRequestLimiter();
        var client = new ScriptedModelClient(
            _ => new AgentModelResponse(
                [new ToolCallBlock(new ToolCall("r1", RecipeReadAgentTool.Name, new JObject { ["path"] = recipe.FilePath, ["section"] = "Additional Notes" }))],
                AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse([new TextBlock("加少许白糖可以中和酸味 [R1]。")]));

        var runner = AgentRunnerFactory.CreateBounded(client);
        var service = new GroundedRecipeAnswerService(runner, catalog, searchTool, limiter, settings);

        var turn = await service.ExecuteTurnAsync(
            "番茄炒蛋有什么注意事项？",
            [],
            0,
            "zh-CN",
            string.Empty,
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(RecipeAnswerStatus.Completed, turn.Answer.Status);
        Assert.IsTrue(turn.Answer.HasSufficientEvidence);
        Assert.AreEqual(1, turn.Answer.Citations.Count);
        Assert.AreEqual("[R1]", turn.Answer.Citations[0].Label);
    }
}
