using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Controllers;
using Aiursoft.HowToCookViewer.Entities;
using Aiursoft.HowToCookViewer.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.HowToCookViewer.Tests.IntegrationTests;

[TestClass]
public class AgentControllerTests : TestBase
{
    private async Task SetAgentConfigAsync(string endpoint, string model, bool allowAnonymous = true)
    {
        using var scope = Server.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, endpoint);
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, model);
        await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, allowAnonymous ? "True" : "False");
    }

    private HttpClient CreateFreshAnonymousClient()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = false
        };
        return new HttpClient(handler) { BaseAddress = Http.BaseAddress };
    }

    private static async Task<string> GetAntiCsrfTokenAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var match = Regex.Match(html,
            @"<input name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)"" />");
        Assert.IsTrue(match.Success, $"Could not find anti-CSRF token on {url}");
        return match.Groups[1].Value;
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
            await SetAgentConfigAsync("https://ollama.example.com/v1/chat/completions", "aiursoft-instruct:latest", allowAnonymous: true);

            // Default AllowAnonymousAgent=True: anonymous visitor CAN access /Agent and sees widget + guest note on /
            var anonAgentAllowed = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.OK, anonAgentAllowed.StatusCode);
            Assert.IsTrue(anonAgentAllowed.Headers.TryGetValues("X-Robots-Tag", out var robotsHeaders));
            Assert.AreEqual("noindex, nofollow", robotsHeaders.Single());
            Assert.Contains("Guest mode: up to 4 questions every 15 minutes.", await anonAgentAllowed.Content.ReadAsStringAsync());

            var anonHomeAllowed = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, anonHomeAllowed.StatusCode);
            var anonHomeHtml = await anonHomeAllowed.Content.ReadAsStringAsync();
            Assert.Contains("id=\"doc-assistant-widget\"", anonHomeHtml);
            Assert.Contains("Guest mode: up to 4 questions every 15 minutes.", anonHomeHtml);

            // When AllowAnonymousAgent=False: anonymous user is redirected on /Agent and sees no widget on /
            await SetAgentConfigAsync("https://ollama.example.com/v1/chat/completions", "aiursoft-instruct:latest", allowAnonymous: false);
            var anonAgentBlocked = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.Found, anonAgentBlocked.StatusCode);
            var anonConvBlocked = await Http.GetAsync("/Agent/Conversations");
            Assert.AreEqual(HttpStatusCode.Found, anonConvBlocked.StatusCode);

            var anonHomeBlocked = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, anonHomeBlocked.StatusCode);
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", await anonHomeBlocked.Content.ReadAsStringAsync());

            // Authenticated user with agent configured: sees floating widget everywhere with page context (even when AllowAnonymousAgent=False)
            await RegisterAndLoginAsync();

            var homeHtml = WebUtility.HtmlDecode(await (await Http.GetAsync("/")).Content.ReadAsStringAsync());
            Assert.Contains("id=\"doc-assistant-widget\"", homeHtml);
            Assert.Contains("data-current-doc-path=\"\"", homeHtml);
            Assert.DoesNotContain("Guest mode: up to 4 questions every 15 minutes.", homeHtml);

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
            Assert.DoesNotContain("<form id=\"agent-form\" method=\"post\"", agentHtml);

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
            await SetAgentConfigAsync("", "", allowAnonymous: true);
        }
    }

    [TestMethod]
    public async Task AnonymousVisitorsHaveIsolatedConversationsAndSharePerIpFourPerFifteenMinutesLimit()
    {
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", () => Results.Json(new
        {
            choices = new[]
            {
                new
                {
                    finish_reason = "stop",
                    message = new { role = "assistant", content = "Quick cooking reply." }
                }
            }
        }));
        await provider.StartAsync();

        try
        {
            await SetAgentConfigAsync($"{provider.Urls.Single()}/v1/chat/completions", "local-test-model", allowAnonymous: true);

            using var visitorA = CreateFreshAnonymousClient();
            using var visitorB = CreateFreshAnonymousClient();

            var tokenA = await GetAntiCsrfTokenAsync(visitorA, "/Agent");
            using var sendA = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            sendA.Content = new StringContent(JsonConvert.SerializeObject(new { Message = "番茄炒蛋怎么做？", ConversationId = (Guid?)null }), Encoding.UTF8, "application/json");
            sendA.Headers.Add("RequestVerificationToken", tokenA);
            var respA = await visitorA.SendAsync(sendA);
            Assert.AreEqual(HttpStatusCode.OK, respA.StatusCode);

            // Verify an HttpOnly anonymous owner cookie was issued.
            Assert.IsTrue(respA.Headers.TryGetValues("Set-Cookie", out var setCookies));
            Assert.IsNotNull(setCookies);
            var anonCookieHeader = setCookies.FirstOrDefault(c => c.StartsWith($"{AgentController.AnonymousOwnerCookieName}=", StringComparison.Ordinal));
            Assert.IsNotNull(anonCookieHeader, "Expected anonymous owner cookie to be set.");
            Assert.Contains("httponly", anonCookieHeader.ToLowerInvariant());

            var payloadA = await respA.Content.ReadFromJsonAsync<JsonElement>();
            var convIdA = payloadA.GetProperty("ConversationId").GetGuid();

            // Visitor B on the exact same localhost IP MUST NOT see Visitor A's conversation or status.
            var listB = await visitorB.GetAsync("/Agent/Conversations");
            Assert.AreEqual(HttpStatusCode.OK, listB.StatusCode);
            var listBJson = await listB.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(0, listBJson.GetProperty("Conversations").GetArrayLength());

            var statusB = await visitorB.GetAsync($"/Agent/Status?conversationId={convIdA}");
            Assert.AreEqual(HttpStatusCode.NotFound, statusB.StatusCode);

            // Visitor A sees its own conversation.
            var statusA = await visitorA.GetAsync($"/Agent/Status?conversationId={convIdA}");
            Assert.AreEqual(HttpStatusCode.OK, statusA.StatusCode);

            // Exhaust the remaining 3 messages (total 4 from this IP) using fresh anonymous clients (simulating cookie clears).
            for (var i = 0; i < 3; i++)
            {
                using var freshVisitor = CreateFreshAnonymousClient();
                var token = await GetAntiCsrfTokenAsync(freshVisitor, "/Agent");
                using var req = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
                req.Content = new StringContent(JsonConvert.SerializeObject(new { Message = $"Guest recipe question {i + 2}", ConversationId = (Guid?)null }), Encoding.UTF8, "application/json");
                req.Headers.Add("RequestVerificationToken", token);
                var resp = await freshVisitor.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode, $"Expected guest message #{i + 2} to succeed.");
                var cid = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ConversationId").GetGuid();
                for (var poll = 0; poll < 30; poll++)
                {
                    var st = await freshVisitor.GetFromJsonAsync<JsonElement>($"/Agent/Status?conversationId={cid}");
                    if (st.GetProperty("State").GetString() is "Completed" or "Error" or "Cancelled") break;
                    await Task.Delay(50);
                }
            }

            // 5th anonymous message from the same IP (even with a brand new client / cleared cookies) MUST be 429 rate limited.
            using var fifthVisitor = CreateFreshAnonymousClient();
            var token5 = await GetAntiCsrfTokenAsync(fifthVisitor, "/Agent");
            using var req5 = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            req5.Content = new StringContent(JsonConvert.SerializeObject(new { Message = "Guest recipe question 5 should be blocked", ConversationId = (Guid?)null }), Encoding.UTF8, "application/json");
            req5.Headers.Add("RequestVerificationToken", token5);
            var resp5 = await fifthVisitor.SendAsync(req5);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, resp5.StatusCode);
            Assert.IsTrue(resp5.Headers.Contains("Retry-After"));
            var payload5 = await resp5.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("AnonymousRateLimited", payload5.GetProperty("Code").GetString());
            Assert.IsTrue(payload5.GetProperty("SignInSuggested").GetBoolean());
            Assert.Contains("4 questions every 15 minutes", payload5.GetProperty("ErrorMessage").GetString()!);
        }
        finally
        {
            await SetAgentConfigAsync("", "", allowAnonymous: true);
            await provider.StopAsync();
        }
    }

    [TestMethod]
    public async Task LegacyFormPostToAgentIndexIsRejectedWithoutCallingProvider()
    {
        var providerCalls = 0;
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", () =>
        {
            Interlocked.Increment(ref providerCalls);
            return Results.Json(new { choices = Array.Empty<object>() });
        });
        await provider.StartAsync();

        try
        {
            await SetAgentConfigAsync($"{provider.Urls.Single()}/v1/chat/completions", "local-test-model", allowAnonymous: true);

            using var visitor = CreateFreshAnonymousClient();
            var token = await GetAntiCsrfTokenAsync(visitor, "/Agent");
            using var formReq = new HttpRequestMessage(HttpMethod.Post, "/Agent");
            formReq.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Question"] = "spam contact form message",
                ["__RequestVerificationToken"] = token
            });
            var resp = await visitor.SendAsync(formReq);
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, resp.StatusCode);

            using var rawReq = new HttpRequestMessage(HttpMethod.Post, "/Agent");
            rawReq.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["Question"] = "spam without token"
            });
            var rawResp = await visitor.SendAsync(rawReq);
            Assert.AreEqual(HttpStatusCode.MethodNotAllowed, rawResp.StatusCode);

            Assert.AreEqual(0, providerCalls);
        }
        finally
        {
            await SetAgentConfigAsync("", "", allowAnonymous: true);
            await provider.StopAsync();
        }
    }
}
