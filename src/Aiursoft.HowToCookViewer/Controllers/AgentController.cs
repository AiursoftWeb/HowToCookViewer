using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Models.AgentViewModels;
using Aiursoft.HowToCookViewer.Services;
using Aiursoft.HowToCookViewer.Services.Agents;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Aiursoft.HowToCookViewer.Controllers;

public sealed class AgentController(
    GlobalSettingsService settings,
    RecipeConversationService conversations,
    IStringLocalizer<AgentController> localizer) : Controller
{
    public const string AnonymousOwnerCookieName = "HowToCookViewer.AnonAgent";

    public static bool IsAgentConfigured(string? endpoint, string? agentModel) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) &&
        uri.Scheme is "https" or "http" &&
        !string.IsNullOrWhiteSpace(agentModel);

    [HttpGet]
    [LimitPerMin(60)]
    public async Task<IActionResult> Index()
    {
        if (!await CanAccessAgentAsync()) return Challenge();
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        return this.StackView(await CreateModelAsync());
    }

    public sealed record SendMessageRequest(string Message, Guid? ConversationId, string? CurrentDocumentPath = null);

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public async Task<IActionResult> SendMessage([FromBody] SendMessageRequest input, CancellationToken cancellationToken)
    {
        if (!await CanAccessAgentAsync()) return Challenge();
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(input.Message) || input.Message.Length > 2000)
            return ConversationJson(new { ErrorMessage = localizer["Please enter a question of at most 2000 characters."].Value }, 400);
        if (!(await CreateModelAsync()).Configured)
            return ConversationJson(new { ErrorMessage = localizer["The assistant is not configured."].Value }, 400);
        var actor = ResolveActor(createAnonymousCookieIfMissing: true);
        if (actor?.Owner is null) return Challenge();

        var result = await conversations.SendAsync(
            actor.Owner,
            input.Message,
            input.ConversationId,
            CultureInfo.CurrentCulture.Name,
            Request.PathBase.Value ?? string.Empty,
            cancellationToken,
            input.CurrentDocumentPath,
            actor.IsAnonymous,
            actor.RateLimitKey);
        if (result.Error == "NotFound") return NotFound();
        if (result.Error is not null)
        {
            int? retryAfterSeconds = null;
            if (result.RetryAfter is { } retryAfter)
            {
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
                Response.Headers.RetryAfter = retryAfterSeconds.Value.ToString(CultureInfo.InvariantCulture);
            }

            var isRateOrBusy = result.Error is "Busy" or "RateLimited" or "AnonymousRateLimited" or "AnonymousGlobalRateLimited";
            var errorMessage = result.Error switch
            {
                "AnonymousRateLimited" => string.Format(
                    localizer["Anonymous visitors can ask up to 4 questions every 15 minutes. Try again in {0} min, or sign in for higher limits."].Value,
                    FormatRetryMinutes(result.RetryAfter)),
                "AnonymousGlobalRateLimited" => string.Format(
                    localizer["Guest assistant usage is temporarily at capacity. Try again in {0} min, or sign in to continue immediately."].Value,
                    FormatRetryMinutes(result.RetryAfter)),
                "RateLimited" => string.Format(
                    localizer["You can ask up to 20 questions every 15 minutes. Try again in {0} min."].Value,
                    FormatRetryMinutes(result.RetryAfter)),
                "Busy" when actor.IsAnonymous => localizer["The assistant is busy right now. Please try again shortly, or sign in for priority access."].Value,
                "Busy" => localizer["The assistant is busy or you already have a question in progress. Please try again shortly."].Value,
                _ => localizer["The request could not be started. Wait a moment or start a new conversation."].Value
            };

            return ConversationJson(
                new
                {
                    ErrorMessage = errorMessage,
                    Code = result.Error,
                    RetryAfterSeconds = retryAfterSeconds,
                    SignInSuggested = actor.IsAnonymous && isRateOrBusy
                },
                isRateOrBusy ? 429 : 400);
        }

        return ConversationJson(new { result.ConversationId });
    }

    [HttpGet]
    [LimitPerMin(60)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Conversations()
    {
        if (!await CanAccessAgentAsync()) return Challenge();
        var actor = ResolveActor(createAnonymousCookieIfMissing: false);
        if (actor is null) return Challenge();
        if (string.IsNullOrWhiteSpace(actor.Owner))
            return ConversationJson(new { Conversations = Array.Empty<ConversationSummary>() });
        return ConversationJson(new { Conversations = conversations.ListConversations(actor.Owner) });
    }

    [HttpGet]
    [LimitPerMin(240)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Status(Guid conversationId)
    {
        if (!await CanAccessAgentAsync()) return Challenge();
        var actor = ResolveActor(createAnonymousCookieIfMissing: false);
        if (actor is null) return Challenge();
        if (string.IsNullOrWhiteSpace(actor.Owner)) return NotFound();
        var result = conversations.Status(actor.Owner, conversationId);
        if (result is null) return NotFound();
        return ConversationJson(LocalizeSnapshot(result));
    }

    [HttpGet]
    [LimitPerMin(120)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task Stream(Guid conversationId, CancellationToken cancellationToken)
    {
        if (!await CanAccessAgentAsync())
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var actor = ResolveActor(createAnonymousCookieIfMissing: false);
        if (actor is null)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (string.IsNullOrWhiteSpace(actor.Owner))
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var subscription = conversations.Subscribe(actor.Owner, conversationId);
        if (subscription is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using var lease = subscription.Lease;
        Response.Headers.ContentType = "text/event-stream; charset=utf-8";
        Response.Headers.CacheControl = "no-cache, no-transform";
        Response.Headers["X-Accel-Buffering"] = "no";

        await WriteSseEventAsync("snapshot", LocalizeSnapshot(subscription.InitialSnapshot), cancellationToken);
        if (subscription.InitialSnapshot.State is not ("Thinking" or "Cancelling"))
        {
            return;
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var keepaliveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                keepaliveCts.CancelAfter(TimeSpan.FromSeconds(15));
                bool hasNext;
                try
                {
                    hasNext = await subscription.Reader.WaitToReadAsync(keepaliveCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await Response.WriteAsync(": keepalive\n\n", cancellationToken);
                    await Response.Body.FlushAsync(cancellationToken);
                    continue;
                }

                if (!hasNext)
                {
                    var finalSnapshot = conversations.Status(actor.Owner, conversationId);
                    if (finalSnapshot is not null)
                    {
                        await WriteSseEventAsync("snapshot", LocalizeSnapshot(finalSnapshot), cancellationToken);
                    }
                    break;
                }

                while (subscription.Reader.TryRead(out var ev))
                {
                    if (ev.Kind == "delta")
                    {
                        await WriteSseEventAsync("delta", new { ev.Text, ev.Reset }, cancellationToken);
                    }
                    else
                    {
                        var snapshot = conversations.Status(actor.Owner, conversationId);
                        if (snapshot is null) return;
                        await WriteSseEventAsync("snapshot", LocalizeSnapshot(snapshot), cancellationToken);
                        if (snapshot.State is not ("Thinking" or "Cancelling"))
                        {
                            return;
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected.
        }
    }

    private ConversationSnapshot LocalizeSnapshot(ConversationSnapshot result) =>
        result with
        {
            ErrorMessage = result.ErrorMessage switch
            {
                "MaxIterations" => localizer["The assistant reached its step limit before completing this answer. Send a follow-up message to continue from the current conversation."].Value,
                null => null,
                _ => localizer["The assistant could not complete this turn. Please try again or start a new conversation."].Value
            }
        };

    private async Task WriteSseEventAsync(string eventName, object payload, CancellationToken cancellationToken)
    {
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(payload);
        await Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public async Task<IActionResult> Cancel(Guid conversationId)
    {
        if (!await CanAccessAgentAsync()) return Challenge();
        var actor = ResolveActor(createAnonymousCookieIfMissing: false);
        if (actor is null) return Challenge();
        if (string.IsNullOrWhiteSpace(actor.Owner)) return NotFound();
        return conversations.Cancel(actor.Owner, conversationId)
            ? ConversationJson(new { success = true })
            : NotFound();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [LimitPerMin(60)]
    public async Task<IActionResult> Delete(Guid conversationId)
    {
        if (!await CanAccessAgentAsync()) return Challenge();
        var actor = ResolveActor(createAnonymousCookieIfMissing: false);
        if (actor is null) return Challenge();
        if (string.IsNullOrWhiteSpace(actor.Owner))
            return ConversationJson(new { Deleted = false });
        var deleted = conversations.Delete(actor.Owner, conversationId);
        return ConversationJson(new { Deleted = deleted });
    }

    private async Task<bool> CanAccessAgentAsync()
    {
        if (User.Identity?.IsAuthenticated == true)
            return true;
        return await settings.GetBoolSettingAsync(SettingsMap.AllowAnonymousAgent);
    }

    private AgentActor? ResolveActor(bool createAnonymousCookieIfMissing)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            return string.IsNullOrWhiteSpace(userId)
                ? null
                : new AgentActor(userId, userId, IsAnonymous: false);
        }

        var rateLimitKey = $"ip:{GetClientIp(HttpContext)}";
        var existingToken = Request.Cookies[AnonymousOwnerCookieName];
        if (IsValidAnonymousToken(existingToken))
        {
            return new AgentActor($"anon:{existingToken}", rateLimitKey, IsAnonymous: true);
        }

        if (!createAnonymousCookieIfMissing)
        {
            return new AgentActor(null, rateLimitKey, IsAnonymous: true);
        }

        var freshToken = RandomNumberGenerator.GetHexString(32, lowercase: true);
        Response.Cookies.Append(AnonymousOwnerCookieName, freshToken, new CookieOptions
        {
            HttpOnly = true,
            IsEssential = true,
            SameSite = SameSiteMode.Lax,
            Secure = Request.IsHttps,
            MaxAge = TimeSpan.FromDays(1)
        });
        return new AgentActor($"anon:{freshToken}", rateLimitKey, IsAnonymous: true);
    }

    private static bool IsValidAnonymousToken(string? value)
    {
        if (value is not { Length: 32 }) return false;
        foreach (var ch in value)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
        return true;
    }

    private static string GetClientIp(HttpContext context) =>
        // Use only the address already validated by ForwardedHeadersMiddleware, never raw request headers.
        NormalizeIpForRateLimit(context.Connection.RemoteIpAddress);

    public static string NormalizeIpForRateLimit(IPAddress? address, int ipv6PrefixLength = 64)
    {
        if (ipv6PrefixLength is < 1 or > 128)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ipv6PrefixLength),
                ipv6PrefixLength,
                "IPv6 prefix length must be between 1 and 128.");
        }

        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return address.MapToIPv4().ToString();
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return address.ToString();
        }

        if (IPAddress.IsLoopback(address))
        {
            return IPAddress.IPv6Loopback.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var written) || written != 16)
        {
            return address.ToString();
        }

        if (ipv6PrefixLength == 128)
        {
            return new IPAddress(bytes).ToString();
        }

        var fullBytes = ipv6PrefixLength / 8;
        var remainingBits = ipv6PrefixLength % 8;
        if (remainingBits > 0)
        {
            var mask = (byte)(0xFF << (8 - remainingBits));
            bytes[fullBytes] = (byte)(bytes[fullBytes] & mask);
            fullBytes++;
        }

        for (var i = fullBytes; i < bytes.Length; i++)
        {
            bytes[i] = 0;
        }

        return $"{new IPAddress(bytes)}/{ipv6PrefixLength}";
    }

    private static int FormatRetryMinutes(TimeSpan? retryAfter) =>
        Math.Max(1, (int)Math.Ceiling((retryAfter ?? TimeSpan.FromMinutes(1)).TotalMinutes));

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

    private sealed record AgentActor(string? Owner, string RateLimitKey, bool IsAnonymous);
}
