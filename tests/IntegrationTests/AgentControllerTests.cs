using System.Net;
using System.Text;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Entities;
using Aiursoft.HowToCookViewer.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.HowToCookViewer.Tests.IntegrationTests;

[TestClass]
public class AgentControllerTests : TestBase
{
    private async Task SetAgentConfigAsync(string endpoint, string model)
    {
        using var scope = Server.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, endpoint);
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, model);
    }

    [TestMethod]
    public async Task StaticAssetsAreServed()
    {
        var css = await Http.GetAsync("/styles/agent-widget.css");
        Assert.AreEqual(HttpStatusCode.OK, css.StatusCode);
        Assert.Contains("doc-assistant-panel", await css.Content.ReadAsStringAsync());

        var js = await Http.GetAsync("/scripts/agent-chat.js");
        Assert.AreEqual(HttpStatusCode.OK, js.StatusCode);
        Assert.Contains("howtocookviewer.floatingAssistant.v1", await js.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task FloatingWidgetRespectsAuthAndConfigAndAnchorsRecipeAndTipContext()
    {
        // Seed a recipe and a tip for context verification
        int recipeId;
        int tipId;
        using (var scope = Server.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var recipe = new Recipe
            {
                Name = "测试红烧肉",
                Category = "meat_dish",
                FilePath = $"dishes/meat_dish/test-{Guid.NewGuid()}.md",
                Difficulty = 3,
                Description = "测试描述",
                Ingredients = "五花肉 500g",
                Steps = "焯水后炖煮。"
            };
            var tip = new Tip
            {
                Title = "测试焯水技巧",
                Category = "learn",
                FilePath = $"tips/learn/test-tip-{Guid.NewGuid()}.md",
                Content = "## 冷水下锅\n肉类建议冷水下锅。"
            };
            db.Recipes.Add(recipe);
            db.Tips.Add(tip);
            await db.SaveChangesAsync();
            recipeId = recipe.Id;
            tipId = tip.Id;
        }

        try
        {
            await SetAgentConfigAsync("https://ollama.example.com/v1/chat/completions", "aiursoft-instruct:latest");

            // Anonymous user: redirected on /Agent, no widget on /
            var anonAgent = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.Found, anonAgent.StatusCode);

            var anonHome = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, anonHome.StatusCode);
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", await anonHome.Content.ReadAsStringAsync());

            // Authenticated user with agent configured: sees floating widget everywhere with page context
            await RegisterAndLoginAsync();

            var homeHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/")).Content.ReadAsStringAsync());
            Assert.Contains("id=\"doc-assistant-widget\"", homeHtml);
            Assert.Contains("data-current-doc-path=\"\"", homeHtml);

            var recipeHtml = WebUtility.HtmlDecode(await (await Http.GetAsync($"/Recipes/Detail/{recipeId}")).Content.ReadAsStringAsync());
            Assert.Contains("id=\"doc-assistant-widget\"", recipeHtml);
            Assert.Contains($"data-current-doc-path=\"recipe:{recipeId}\"", recipeHtml);
            Assert.Contains("data-current-doc-title=\"测试红烧肉\"", recipeHtml);

            var tipHtml = WebUtility.HtmlDecode(await (await Http.GetAsync($"/Tips/Detail/{tipId}")).Content.ReadAsStringAsync());
            Assert.Contains("id=\"doc-assistant-widget\"", tipHtml);
            Assert.Contains($"data-current-doc-path=\"tip:{tipId}\"", tipHtml);
            Assert.Contains("data-current-doc-title=\"测试焯水技巧\"", tipHtml);

            // Standalone /Agent page does NOT render duplicate floating widget
            var agentHtml = await (await Http.GetAsync("/Agent")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", agentHtml);
            Assert.Contains("id=\"agent-form\"", agentHtml);

            // Conversations endpoint returns valid JSON array
            var convResp = await Http.GetAsync("/Agent/Conversations");
            Assert.AreEqual(HttpStatusCode.OK, convResp.StatusCode);
            var convJson = JObject.Parse(await convResp.Content.ReadAsStringAsync());
            Assert.IsNotNull(convJson["Conversations"]);

            // Unknown conversation status returns 404
            var statusResp = await Http.GetAsync($"/Agent/Status?conversationId={Guid.NewGuid()}");
            Assert.AreEqual(HttpStatusCode.NotFound, statusResp.StatusCode);

            // Empty message returns 400 with CSRF token
            var csrf = await GetAntiCsrfToken("/Agent");
            using var badReq = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            badReq.Content = new StringContent(JsonConvert.SerializeObject(new { Message = "   " }), Encoding.UTF8, "application/json");
            badReq.Headers.Add("RequestVerificationToken", csrf);
            var badResp = await Http.SendAsync(badReq);
            Assert.AreEqual(HttpStatusCode.BadRequest, badResp.StatusCode);

            // Unconfigured hides widget
            await SetAgentConfigAsync("", "");
            var unconfiguredHome = await (await Http.GetAsync("/")).Content.ReadAsStringAsync();
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", unconfiguredHome);
        }
        finally
        {
            await SetAgentConfigAsync("", "");
        }
    }
}
