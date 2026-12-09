using System.Security.Claims;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Models.AgentViewModels;
using Aiursoft.HowToCookViewer.Services;
using Aiursoft.HowToCookViewer.Services.Agents;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Aiursoft.HowToCookViewer.Controllers;

[Authorize]
[LimitPerMin]
public sealed class AgentController(
    GlobalSettingsService settings,
    GroundedRecipeAnswerService answers,
    RecipeConversationService conversations,
    IStringLocalizer<AgentController> localizer) : Controller
{
    public static bool IsAgentConfigured(string? endpoint, string? agentModel) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" &&
        !string.IsNullOrWhiteSpace(agentModel);

    [HttpGet]
    public async Task<IActionResult> Index() => this.StackView(await CreateModelAsync());

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index([Bind(nameof(IndexViewModel.Question))] IndexViewModel input,
        CancellationToken cancellationToken)
    {
        var model = await CreateModelAsync();
        model.Question = input.Question;
        if (string.IsNullOrWhiteSpace(input.Question) && ModelState.IsValid)
            ModelState.AddModelError(nameof(input.Question), localizer["Please enter a question."]);
        if (!ModelState.IsValid || !model.Configured) return this.StackView(model);
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId)) return Challenge();
        try
        {
            var result = await answers.AnswerAsync(userId, input.Question.Trim(), cancellationToken);
            switch (result.Status)
            {
                case RecipeAnswerStatus.Completed:
                    model.Answer = result.Answer;
                    model.Citations = result.Citations;
                    break;
                case RecipeAnswerStatus.InsufficientEvidence:
                    model.StatusMessage = localizer["The indexed recipes and cooking tips do not provide enough evidence to answer this question. Please try asking about the available dishes, ingredients, or cooking tips."];
                    break;
                case RecipeAnswerStatus.RateLimited:
                    model.StatusMessage = localizer["Too many questions. Please wait a minute before trying again."];
                    break;
                case RecipeAnswerStatus.Busy:
                    model.StatusMessage = localizer["The assistant is busy or you already have a question in progress. Please try again shortly."];
                    break;
                default:
                    model.StatusMessage = localizer["The assistant could not complete this request. Please try again later."];
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        return this.StackView(model);
    }

    public sealed record SendMessageRequest(string Message, Guid? ConversationId, string? CurrentDocumentPath = null);

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest input, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(input.Message) || input.Message.Length > 2000)
            return ConversationJson(new { ErrorMessage = localizer["Please enter a question of at most 2000 characters."].Value }, 400);
        if (!(await CreateModelAsync()).Configured)
            return ConversationJson(new { ErrorMessage = localizer["The assistant is not configured."].Value }, 400);
        var owner = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return Challenge();
        var result = await conversations.SendAsync(
            owner,
            input.Message,
            input.ConversationId,
            System.Globalization.CultureInfo.CurrentCulture.Name,
            Request.PathBase.Value ?? string.Empty,
            cancellationToken,
            input.CurrentDocumentPath);
        if (result.Error == "NotFound") return NotFound();
        if (result.Error is not null)
            return ConversationJson(
                new { ErrorMessage = localizer["The request could not be started. Wait a moment or start a new conversation."].Value },
                result.Error is "Busy" or "RateLimited" ? 429 : 400);
        return ConversationJson(new { result.ConversationId });
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Conversations()
    {
        var owner = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return Challenge();
        return ConversationJson(new { Conversations = conversations.ListConversations(owner) });
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Status(Guid conversationId)
    {
        var result = conversations.Status(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty, conversationId);
        if (result is null) return NotFound();
        return ConversationJson(result with
        {
            ErrorMessage = result.ErrorMessage switch
            {
                "MaxIterations" => localizer["The assistant reached its step limit before completing this answer. Send a follow-up message to continue from the current conversation."].Value,
                null => null,
                _ => localizer["The assistant could not complete this turn. Please try again or start a new conversation."].Value
            }
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Cancel(Guid conversationId) =>
        conversations.Cancel(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty, conversationId)
            ? ConversationJson(new { success = true }) : NotFound();

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Delete(Guid conversationId)
    {
        var owner = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(owner)) return Challenge();
        var deleted = conversations.Delete(owner, conversationId);
        return ConversationJson(new { Deleted = deleted });
    }

    private static JsonResult ConversationJson(object value, int statusCode = 200) => new(value,
        new Newtonsoft.Json.JsonSerializerSettings
        {
            ContractResolver = new Newtonsoft.Json.Serialization.DefaultContractResolver()
        })
    { StatusCode = statusCode };

    private async Task<IndexViewModel> CreateModelAsync()
    {
        var endpoint = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentInstance);
        var agentModel = await settings.GetSettingValueAsync(SettingsMap.OpenAiAgentModel);
        return new IndexViewModel
        {
            PageTitle = localizer["Cooking Assistant"],
            Configured = IsAgentConfigured(endpoint, agentModel)
        };
    }
}
