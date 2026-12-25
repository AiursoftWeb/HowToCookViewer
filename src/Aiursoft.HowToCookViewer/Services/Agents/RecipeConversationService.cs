using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json.Linq;

namespace Aiursoft.HowToCookViewer.Services.Agents;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record RecipeProcessEvent(
    long Sequence,
    int Iteration,
    string Kind,
    string Status,
    string? ToolName = null,
    JToken? Arguments = null,
    int? ResultCount = null,
    IReadOnlyList<ConversationCitation>? Citations = null,
    string? ToolCallId = null)
{
    public const string ToolCall = "ToolCall";
    public const string ToolExecution = "ToolExecution";
    public const string Proposed = "Proposed";
    public const string Started = "Started";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string Deferred = "Deferred";

    public RecipeProcessEvent DeepCopy() => this with
    {
        Arguments = Arguments?.DeepClone(),
        Citations = Citations?.ToArray()
    };
}
// ReSharper restore NotAccessedPositionalProperty.Global

public sealed record RecipeTurnResult(
    GroundedRecipeAnswer Answer,
    IReadOnlyList<TranscriptMessage> Transcript,
    int NextLabel,
    IReadOnlyList<RecipeProcessEvent>? ProcessEvents = null,
    AgentRunResult? Run = null,
    IReadOnlyList<RecipeCitation>? TurnCitations = null);

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record ConversationCitation(string Label, string Title, string Url);
// ReSharper restore NotAccessedPositionalProperty.Global
public sealed record ConversationMessage(
    string Role,
    string Content,
    IReadOnlyList<ConversationCitation> Citations,
    IReadOnlyList<RecipeProcessEvent>? ProcessEvents = null);

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record ConversationSnapshot(
    Guid ConversationId,
    string State,
    IReadOnlyList<ConversationMessage> Messages,
    IReadOnlyList<object> PendingAdvice,
    string? ErrorMessage,
    long Version,
    IReadOnlyList<RecipeProcessEvent>? ActiveProcessEvents = null,
    IReadOnlyList<AgentDiagnosticEvent>? MetaEvents = null,
    string? StreamingText = null);

public sealed record ConversationStreamEvent(string Kind, string? Text = null, bool Reset = false);

public sealed record ConversationSubscription(
    ConversationSnapshot InitialSnapshot,
    ChannelReader<ConversationStreamEvent> Reader,
    IDisposable Lease);

public sealed record ConversationSummary(
    Guid ConversationId,
    string Title,
    string State,
    DateTimeOffset UpdatedAt,
    int TurnCount,
    bool Active);
// ReSharper restore NotAccessedPositionalProperty.Global

public sealed record ConversationAdmission(Guid? ConversationId, string? Error, TimeSpan? RetryAfter = null);

/// <summary>Process-local, owned conversations. Queue and worker lifetime are independent of HTTP requests.</summary>
public sealed class RecipeConversationService : IDisposable
{
    public const int MaxGlobalConversations = 200;
    public const int MaxAnonymousGlobalConversations = 120;
    public const int MaxConversationsPerOwner = 5;
    public const int MaxConversationsPerAnonymousOwner = 2;
    public static readonly TimeSpan AuthenticatedIdleTimeout = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan AnonymousIdleTimeout = TimeSpan.FromMinutes(20);
    private const int MaxHistoryCharacters = 100_000;
    private const int MaxSessionCitations = 100;
    private readonly object sync = new();
    private readonly Dictionary<Guid, Conversation> conversations = [];
    private readonly IRecipeConversationQueue queue;
    private readonly IServiceScopeFactory scopes;
    private readonly AgentRequestLimiter limiter;
    private readonly ILogger<RecipeConversationService> logger;
    private readonly TimeProvider clock;
    private readonly CancellationTokenRegistration stoppingRegistration;
    private bool stopping;
    private int lane;

    public RecipeConversationService(
        IRecipeConversationQueue queue,
        IServiceScopeFactory scopes,
        AgentRequestLimiter limiter,
        IHostApplicationLifetime lifetime,
        TimeProvider clock,
        ILogger<RecipeConversationService> logger)
    {
        this.queue = queue;
        this.scopes = scopes;
        this.limiter = limiter;
        this.clock = clock;
        this.logger = logger;
        stoppingRegistration = lifetime.ApplicationStopping.Register(Stop);
    }

    public async Task<ConversationAdmission> SendAsync(
        string owner,
        string message,
        Guid? id,
        string culture,
        string pathBase,
        CancellationToken cancellationToken = default,
        string? currentPageKey = null,
        bool isAnonymous = false,
        string? rateLimitKey = null)
    {
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(message) || message.Length > 2000)
            return new(null, "InvalidMessage");
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (stopping) return new(null, "Stopping");
            Cleanup();
            if (id.HasValue && (!conversations.TryGetValue(id.Value, out var current) || current.Owner != owner))
                return new(null, "NotFound");
        }

        var admission = await limiter.AcquireAsync(owner, rateLimitKey ?? owner, isAnonymous, cancellationToken);
        if (admission.Lease is null)
        {
            var error = admission.Status switch
            {
                AgentLimitStatus.RateLimited => isAnonymous ? "AnonymousRateLimited" : "RateLimited",
                AgentLimitStatus.AnonymousGlobalRateLimited => "AnonymousGlobalRateLimited",
                _ => "Busy"
            };
            return new(null, error, admission.RetryAfter);
        }
        var lease = admission.Lease;

        lock (sync)
        {
            if (stopping) { lease.Dispose(); return new(null, "Stopping"); }
            Cleanup();
            Conversation conversation;
            if (id.HasValue)
            {
                if (!conversations.TryGetValue(id.Value, out conversation!) || conversation.Owner != owner)
                { lease.Dispose(); return new(null, "NotFound"); }
                if (conversation.Active) { lease.Dispose(); return new(null, "Busy"); }
            }
            else
            {
                var ownerLimit = isAnonymous ? MaxConversationsPerAnonymousOwner : MaxConversationsPerOwner;
                if (conversations.Values.Count(x => x.Owner == owner) >= ownerLimit)
                {
                    var oldestOwnerIdle = conversations.Values
                        .Where(x => x.Owner == owner && !x.Active)
                        .OrderBy(x => x.Updated)
                        .FirstOrDefault();
                    if (oldestOwnerIdle is not null)
                    {
                        conversations.Remove(oldestOwnerIdle.Id);
                    }
                }

                if (isAnonymous && conversations.Values.Count(x => x.IsAnonymous) >= MaxAnonymousGlobalConversations)
                {
                    var oldestAnonIdle = conversations.Values
                        .Where(x => x.IsAnonymous && !x.Active)
                        .OrderBy(x => x.Updated)
                        .FirstOrDefault();
                    if (oldestAnonIdle is not null)
                    {
                        conversations.Remove(oldestAnonIdle.Id);
                    }
                }

                if (conversations.Count >= MaxGlobalConversations)
                {
                    var evictCandidate = conversations.Values
                        .Where(x => x.IsAnonymous && !x.Active)
                        .OrderBy(x => x.Updated)
                        .FirstOrDefault();

                    if (evictCandidate is null && !isAnonymous)
                    {
                        evictCandidate = conversations.Values
                            .Where(x => !x.Active)
                            .OrderBy(x => x.Updated)
                            .FirstOrDefault();
                    }

                    if (evictCandidate is not null)
                    {
                        conversations.Remove(evictCandidate.Id);
                    }
                }

                if (conversations.Count >= MaxGlobalConversations ||
                    conversations.Values.Count(x => x.Owner == owner) >= ownerLimit ||
                    (isAnonymous && conversations.Values.Count(x => x.IsAnonymous) >= MaxAnonymousGlobalConversations))
                { lease.Dispose(); return new(null, "Capacity"); }
                conversation = new Conversation(owner, isAnonymous, culture, pathBase, clock.GetUtcNow());
                conversations.Add(conversation.Id, conversation);
            }

            if (conversation.Turns >= 20 || HistorySize(conversation.History) >= MaxHistoryCharacters)
            { lease.Dispose(); return new(null, "Capacity"); }

            var normalizedPageKey = CurrentRecipeContextProvider.NormalizePageKey(currentPageKey);
            var previousPageKey = conversation.LastPageKey;
            var switchedPage = conversation.Turns > 0 &&
                !string.IsNullOrEmpty(normalizedPageKey) &&
                !string.Equals(previousPageKey, normalizedPageKey, StringComparison.OrdinalIgnoreCase);
            var priorCitations = conversation.VerifiedCitations.ToArray();

            conversation.Active = true;
            conversation.State = "Thinking";
            conversation.Error = null;
            conversation.StreamingText.Clear();
            conversation.Generation++;
            conversation.Version++;
            conversation.Updated = clock.GetUtcNow();
            var run = new Run(lease);
            conversation.Run = run;
            run.Cancellation.CancelAfter(TimeSpan.FromMinutes(5));
            conversation.Messages.Add(new ConversationMessage("user", message.Trim(), []));
            BroadcastLocked(conversation, new ConversationStreamEvent("snapshot"));
            var generation = conversation.Generation;
            var turnRequest = new TurnRequest(
                message.Trim(),
                normalizedPageKey,
                previousPageKey,
                switchedPage,
                priorCitations);
            try
            {
                queue.Enqueue((lane++ & int.MaxValue) % 4, $"AgentTurn-{conversation.Id}-{generation}",
                    () => ExecuteAsync(conversation, generation, turnRequest, run));
            }
            catch
            {
                conversation.Messages.RemoveAt(conversation.Messages.Count - 1);
                conversation.Active = false;
                conversation.State = "Error";
                conversation.Error = "QueueFailure";
                Finish(conversation, generation, run);
                if (!id.HasValue) conversations.Remove(conversation.Id);
                return new(null, "QueueFailure");
            }

            return new(conversation.Id, null);
        }
    }

    public IReadOnlyList<ConversationSummary> ListConversations(string owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return [];
        lock (sync)
        {
            Cleanup();
            return conversations.Values
                .Where(x => x.Owner == owner)
                .OrderByDescending(x => x.Updated)
                .Select(x => new ConversationSummary(
                    x.Id,
                    SummarizeTitle(x),
                    x.State,
                    x.Updated,
                    Math.Max(x.Turns, x.Messages.Count(m => m.Role == "user")),
                    x.Active))
                .ToArray();
        }
    }

    public bool Delete(string owner, Guid id)
    {
        if (string.IsNullOrWhiteSpace(owner)) return false;
        lock (sync)
        {
            Cleanup();
            if (!conversations.TryGetValue(id, out var conversation) || conversation.Owner != owner)
                return false;
            if (conversation.Active && conversation.Run is { } run)
            {
                conversation.State = "Cancelling";
                conversation.Version++;
                run.Cancellation.Cancel();
                if (!run.Started) Finish(conversation, conversation.Generation, run);
            }
            CompleteSubscribersLocked(conversation);
            conversations.Remove(id);
            return true;
        }
    }

    public ConversationSnapshot? Status(string owner, Guid id)
    {
        lock (sync)
        {
            Cleanup();
            if (!conversations.TryGetValue(id, out var conversation) || conversation.Owner != owner) return null;
            return BuildSnapshotLocked(conversation);
        }
    }

    public ConversationSubscription? Subscribe(string owner, Guid id)
    {
        lock (sync)
        {
            Cleanup();
            if (!conversations.TryGetValue(id, out var conversation) || conversation.Owner != owner) return null;
            var channel = Channel.CreateBounded<ConversationStreamEvent>(new BoundedChannelOptions(256)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            conversation.Subscribers.Add(channel);
            var snapshot = BuildSnapshotLocked(conversation);
            if (!conversation.Active)
            {
                channel.Writer.TryComplete();
            }
            return new ConversationSubscription(
                snapshot,
                channel.Reader,
                new SubscriptionLease(sync, conversation, channel));
        }
    }

    private static ConversationSnapshot BuildSnapshotLocked(Conversation conversation) =>
        new(
            conversation.Id,
            conversation.State,
            conversation.Messages.Select(CloneMessage).ToArray(),
            [],
            conversation.Error,
            conversation.Version,
            conversation.ActiveProcessEvents.Select(process => process.DeepCopy()).ToArray(),
            conversation.DiagnosticEvents.Select(item => item.DeepCopy()).ToArray(),
            conversation.StreamingText.Length > 0 ? conversation.StreamingText.ToString() : null);

    public bool Cancel(string owner, Guid id)
    {
        lock (sync)
        {
            Cleanup();
            if (!conversations.TryGetValue(id, out var conversation) || conversation.Owner != owner) return false;
            if (!conversation.Active) return true;
            conversation.State = "Cancelling";
            conversation.Version++;
            BroadcastLocked(conversation, new ConversationStreamEvent("snapshot"));
            var run = conversation.Run!;
            run.Cancellation.Cancel();
            if (!run.Started) Finish(conversation, conversation.Generation, run);
            return true;
        }
    }

    private static string SummarizeTitle(Conversation conversation)
    {
        var firstUserMessage = conversation.Messages.FirstOrDefault(m => m.Role == "user")?.Content;
        if (string.IsNullOrWhiteSpace(firstUserMessage))
        {
            return "Conversation";
        }

        var singleLine = Regex.Replace(firstUserMessage.Trim(), @"\s+", " ", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        return singleLine.Length <= 48 ? singleLine : $"{singleLine[..47].TrimEnd()}\u2026";
    }

    private async Task ExecuteAsync(Conversation conversation, long generation, TurnRequest request, Run run)
    {
        lock (sync)
        {
            if (run.Finished) return;
            run.Started = true;
        }

        try
        {
            run.Cancellation.Token.ThrowIfCancellationRequested();
            await using var scope = scopes.CreateAsyncScope();
            var oldCulture = CultureInfo.CurrentCulture;
            var oldUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(conversation.Culture);
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(conversation.Culture);

                CurrentRecipeContext? currentPage = null;
                string? repositoryUrl = null;
                var contextProvider = scope.ServiceProvider.GetService<CurrentRecipeContextProvider>();
                if (contextProvider is not null)
                {
                    if (!string.IsNullOrEmpty(request.CurrentPageKey))
                    {
                        currentPage = await contextProvider.BuildContextAsync(
                            request.CurrentPageKey,
                            conversation.Culture,
                            request.SwitchedPage,
                            request.PreviousPageKey,
                            run.Cancellation.Token);
                    }

                    repositoryUrl = currentPage?.RepositoryUrl
                        ?? (await contextProvider.ResolveRepositoryLinksAsync(null, run.Cancellation.Token)).RepositoryWebUrl;
                }

                var turnContext = new RecipeTurnContext(
                    request.PriorCitations,
                    currentPage,
                    request.SwitchedPage,
                    repositoryUrl);

                var modelClient = scope.ServiceProvider.GetService<OpenAiCompatibleAgentModelClient>();
                modelClient?.ConfigureTextDeltaObserver((delta, reset, ct) =>
                    PublishTextDeltaAsync(conversation, generation, run, delta, reset, ct));
                RecipeTurnResult turn;
                try
                {
                    turn = await scope.ServiceProvider.GetRequiredService<IRecipeTurnExecutor>().ExecuteTurnAsync(
                        request.Message,
                        conversation.History,
                        conversation.NextLabel,
                        conversation.Culture,
                        conversation.PathBase,
                        (agentEvent, token) => PublishProgressAsync(conversation, generation, run, agentEvent, token),
                        (processEvent, token) => PublishProcessAsync(conversation, generation, run, processEvent, token),
                        run.Cancellation.Token,
                        turnContext);
                }
                finally
                {
                    modelClient?.ConfigureTextDeltaObserver(null);
                }
                lock (sync)
                {
                    if (generation != conversation.Generation || run.Cancellation.IsCancellationRequested) return;
                    AddDiagnosticRun(conversation, generation, turn.Run);
                    if (HistorySize(turn.Transcript) > MaxHistoryCharacters || turn.NextLabel > 400)
                    {
                        conversation.State = "Error";
                        conversation.Error = "Capacity";
                        conversation.ActiveProcessEvents.Clear();
                    }
                    else
                    {
                        conversation.History = turn.Transcript.Select(item => item.DeepCopy()).ToArray();
                        conversation.NextLabel = turn.NextLabel;
                        if (turn.Answer.Status is RecipeAnswerStatus.ModelFailure or RecipeAnswerStatus.MaxIterations)
                        {
                            conversation.State = "Error";
                            conversation.Error = turn.Answer.Status.ToString();
                            conversation.ActiveProcessEvents.Clear();
                        }
                        else
                        {
                            if (!string.IsNullOrEmpty(request.CurrentPageKey))
                            {
                                conversation.LastPageKey = request.CurrentPageKey;
                            }

                            if (turn.Answer.Status == RecipeAnswerStatus.Completed)
                            {
                                AppendVerifiedCitations(
                                    conversation,
                                    turn.TurnCitations ?? turn.Answer.Citations);
                            }
                            else if (turn.Answer.Status == RecipeAnswerStatus.InsufficientEvidence)
                            {
                                conversation.VerifiedCitations.Clear();
                            }

                            foreach (var processEvent in turn.ProcessEvents ?? [])
                            {
                                if (conversation.ActiveProcessEvents.Count >= 20 || !IsPublicSearchSummary(processEvent))
                                    continue;
                                conversation.ActiveProcessEvents.Add(WithConversationSequence(conversation, processEvent));
                            }
                            conversation.Messages.Add(new ConversationMessage(
                                "assistant",
                                turn.Answer.Answer,
                                turn.Answer.Citations.Select(citation => new ConversationCitation(citation.Label, citation.Title, citation.Url)).ToArray(),
                                conversation.ActiveProcessEvents.Select(process => process.DeepCopy()).ToArray()));
                            conversation.ActiveProcessEvents.Clear();
                            conversation.State = "Completed";
                        }
                    }
                }
                LogDiagnosticRun(conversation.Id, generation, turn.Run);
            }
            finally
            {
                CultureInfo.CurrentCulture = oldCulture;
                CultureInfo.CurrentUICulture = oldUiCulture;
            }
        }
        catch (OperationCanceledException) when (run.Cancellation.IsCancellationRequested)
        {
            // Cancellation wins; Finish publishes the terminal state after clearing active events.
        }
        catch (Exception ex)
        {
            logger.LogError(
                "Recipe agent turn execution failed. Conversation: {ConversationId}; generation: {Generation}; error type: {ErrorType}.",
                conversation.Id,
                generation,
                ex.GetType().Name);
            lock (sync)
            {
                if (generation == conversation.Generation)
                {
                    conversation.State = "Error";
                    conversation.Error = "ModelFailure";
                    conversation.ActiveProcessEvents.Clear();
                    AddDiagnosticEvent(conversation, generation, new AgentRunEvent(0, 0, AgentRunEventKind.RunCompleted,
                        RunOutcome: AgentRunOutcome.ModelFailure,
                        FailureExceptionType: ex.GetType().Name));
                }
            }
        }
        finally
        {
            lock (sync) Finish(conversation, generation, run);
        }
    }

    private static void AppendVerifiedCitations(
        Conversation conversation,
        IReadOnlyList<RecipeCitation> newCitations)
    {
        if (newCitations.Count == 0) return;

        var existing = new HashSet<string>(
            conversation.VerifiedCitations.Select(c => c.Label),
            StringComparer.Ordinal);
        foreach (var citation in newCitations)
        {
            if (existing.Add(citation.Label))
            {
                conversation.VerifiedCitations.Add(citation);
            }
        }

        if (conversation.VerifiedCitations.Count > MaxSessionCitations)
        {
            conversation.VerifiedCitations.RemoveRange(
                0,
                conversation.VerifiedCitations.Count - MaxSessionCitations);
        }
    }

    private ValueTask PublishProgressAsync(
        Conversation conversation,
        long generation,
        Run run,
        AgentRunEvent agentEvent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (generation != conversation.Generation || run.Cancellation.IsCancellationRequested || run.Finished)
                return ValueTask.CompletedTask;

            var changed = false;
            if (AddDiagnosticEvent(conversation, generation, agentEvent))
            {
                changed = true;
            }

            if (agentEvent.Kind is AgentRunEventKind.ToolCallProposed or AgentRunEventKind.ToolExecutionStarted &&
                conversation.StreamingText.Length > 0)
            {
                conversation.StreamingText.Clear();
                BroadcastLocked(conversation, new ConversationStreamEvent("delta", Reset: true));
            }

            var publicChanged = false;
            if (conversation.ActiveProcessEvents.Count < 20 && MapPublicEvent(agentEvent) is { } mapped)
            {
                conversation.ActiveProcessEvents.Add(WithConversationSequence(conversation, mapped));
                changed = true;
                publicChanged = true;
            }

            if (changed)
            {
                conversation.Updated = clock.GetUtcNow();
                conversation.Version++;
            }

            if (publicChanged)
            {
                BroadcastLocked(conversation, new ConversationStreamEvent("snapshot"));
            }
        }
        return ValueTask.CompletedTask;
    }

    private ValueTask PublishTextDeltaAsync(
        Conversation conversation,
        long generation,
        Run run,
        string delta,
        bool reset,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(delta) && !reset) return ValueTask.CompletedTask;
        lock (sync)
        {
            if (generation != conversation.Generation || !ReferenceEquals(conversation.Run, run) ||
                run.Finished || run.Cancellation.IsCancellationRequested)
                return ValueTask.CompletedTask;

            if (reset)
            {
                conversation.StreamingText.Clear();
            }

            if (!string.IsNullOrEmpty(delta) && conversation.StreamingText.Length < 24_000)
            {
                var remaining = 24_000 - conversation.StreamingText.Length;
                conversation.StreamingText.Append(delta.Length <= remaining ? delta : delta[..remaining]);
            }

            conversation.Updated = clock.GetUtcNow();
            BroadcastLocked(conversation, new ConversationStreamEvent("delta", string.IsNullOrEmpty(delta) ? null : delta, reset));
        }
        return ValueTask.CompletedTask;
    }

    private ValueTask PublishProcessAsync(
        Conversation conversation,
        long generation,
        Run run,
        RecipeProcessEvent processEvent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (generation != conversation.Generation || run.Cancellation.IsCancellationRequested || run.Finished)
                return ValueTask.CompletedTask;
            if (conversation.ActiveProcessEvents.Count >= 20 || !IsPublicSearchSummary(processEvent))
                return ValueTask.CompletedTask;
            conversation.ActiveProcessEvents.Add(WithConversationSequence(conversation, processEvent.DeepCopy()));
            conversation.Updated = clock.GetUtcNow();
            conversation.Version++;
            BroadcastLocked(conversation, new ConversationStreamEvent("snapshot"));
        }
        return ValueTask.CompletedTask;
    }

    private static bool AddDiagnosticEvent(Conversation conversation, long generation, AgentRunEvent value)
    {
        if (conversation.DiagnosticEvents.Count >= 100) return false;
        conversation.DiagnosticEvents.Add(new AgentDiagnosticEvent(
            value.Sequence,
            generation,
            value.Iteration,
            value.Kind.ToString(),
            Text: value.Text is { } text ? Limit(text, 2000) : null,
            ToolCallId: value.ToolCallId ?? value.ToolCall?.Id,
            ToolName: value.ToolName ?? value.ToolCall?.Name,
            Arguments: value.ToolCall?.Arguments is { } args ? BoundedJson(args) : null,
            ToolOutcome: value.ToolOutcome,
            RunOutcome: value.RunOutcome,
            FailureCategory: value.RunOutcome is { } outcome && outcome != AgentRunOutcome.Completed ? outcome.ToString() : null,
            FailureKind: value.FailureKind,
            FailureExceptionType: value.FailureExceptionType));
        return true;
    }

    private static void AddDiagnosticRun(Conversation conversation, long generation, AgentRunResult? run)
    {
        if (run is null) return;
        foreach (var result in run.Results)
        {
            if (conversation.DiagnosticEvents.Count >= 100) return;
            conversation.DiagnosticEvents.Add(new AgentDiagnosticEvent(
                0,
                generation,
                run.Iterations,
                "ToolResult",
                ToolCallId: result.CallId,
                ToolName: result.Name,
                Output: result.Output is { } output ? BoundedJson(output) : null,
                ToolOutcome: result.Outcome));
        }
        if (conversation.DiagnosticEvents.Count >= 100) return;
        conversation.DiagnosticEvents.Add(new AgentDiagnosticEvent(
            0,
            generation,
            run.Iterations,
            "RunResult",
            RunOutcome: run.Outcome,
            FailureCategory: run.Outcome == AgentRunOutcome.Completed ? null : run.Outcome.ToString(),
            FailureKind: run.Failure?.ModelFailureKind,
            FailureExceptionType: run.Failure?.ExceptionType));
    }

    private void LogDiagnosticRun(Guid conversationId, long generation, AgentRunResult? run)
    {
        if (run is null) return;
        if (run.Failure is { } failure)
        {
            logger.LogWarning(
                failure.Exception,
                "Recipe agent run failed with {Outcome}. Conversation: {ConversationId}; generation: {Generation}; iterations: {Iterations}; failureKind: {FailureKind}; exceptionType: {ExceptionType}; message: {FailureMessage}.",
                run.Outcome,
                conversationId,
                generation,
                run.Iterations,
                failure.ModelFailureKind,
                failure.ExceptionType,
                failure.Message);
        }
        else if (run.Outcome != AgentRunOutcome.Completed)
        {
            logger.LogWarning(
                "Recipe agent run ended with {Outcome}. Conversation: {ConversationId}; generation: {Generation}; iterations: {Iterations}.",
                run.Outcome,
                conversationId,
                generation,
                run.Iterations);
        }

        foreach (var trace in run.Traces)
        {
            if (trace.Outcome == ToolOutcome.Succeeded && trace.Error is null && trace.Exception is null)
                continue;

            logger.LogWarning(
                trace.Exception,
                "Recipe agent tool trace ended with {ToolOutcome}. Conversation: {ConversationId}; generation: {Generation}; callId: {CallId}; tool: {ToolName}; durationMs: {DurationMs}; error: {ToolError}.",
                trace.Outcome,
                conversationId,
                generation,
                trace.CallId,
                trace.ToolName,
                trace.Duration.TotalMilliseconds,
                trace.Error);
        }
    }

    private static JToken BoundedJson(JToken value)
    {
        var raw = value.ToString(Newtonsoft.Json.Formatting.None);
        return raw.Length <= 10_000 ? value.DeepClone() : new JValue(raw[..10_000]);
    }

    private static RecipeProcessEvent WithConversationSequence(
        Conversation conversation,
        RecipeProcessEvent processEvent) => processEvent with
        {
            Sequence = ++conversation.NextProcessSequence
        };

    private static bool IsSupportedPublicTool(string? toolName) =>
        toolName is RecipeSearchAgentTool.Name or RecipeReadAgentTool.Name;

    private static bool IsPublicSearchSummary(RecipeProcessEvent processEvent) =>
        processEvent.Kind == RecipeProcessEvent.ToolExecution &&
        processEvent.Status == RecipeProcessEvent.Succeeded &&
        IsSupportedPublicTool(processEvent.ToolName) &&
        processEvent.ResultCount is >= 0 and <= 5 &&
        processEvent.Citations is { Count: <= 5 };

    private static RecipeProcessEvent? MapPublicEvent(AgentRunEvent value)
    {
        return value.Kind switch
        {
            AgentRunEventKind.ToolCallProposed when value.ToolName == RecipeSearchAgentTool.Name && value.ToolCall is not null &&
                TryGetSearchArguments(value.ToolCall.Arguments, out var arguments) =>
                new RecipeProcessEvent(value.Sequence, value.Iteration, RecipeProcessEvent.ToolCall, RecipeProcessEvent.Proposed,
                    ToolName: RecipeSearchAgentTool.Name, Arguments: arguments,
                    ToolCallId: value.ToolCallId ?? value.ToolCall.Id),
            AgentRunEventKind.ToolCallProposed when value.ToolName == RecipeReadAgentTool.Name && value.ToolCall is not null &&
                TryGetReadArguments(value.ToolCall.Arguments, out var readArguments) =>
                new RecipeProcessEvent(value.Sequence, value.Iteration, RecipeProcessEvent.ToolCall, RecipeProcessEvent.Proposed,
                    ToolName: RecipeReadAgentTool.Name, Arguments: readArguments,
                    ToolCallId: value.ToolCallId ?? value.ToolCall.Id),
            AgentRunEventKind.ToolExecutionStarted when IsSupportedPublicTool(value.ToolName) =>
                new RecipeProcessEvent(value.Sequence, value.Iteration, RecipeProcessEvent.ToolExecution, RecipeProcessEvent.Started,
                    ToolName: value.ToolName, ToolCallId: value.ToolCallId),
            AgentRunEventKind.ToolExecutionCompleted when IsSupportedPublicTool(value.ToolName) &&
                value.ToolOutcome is not ToolOutcome.Succeeded && value.ToolOutcome is not null =>
                new RecipeProcessEvent(value.Sequence, value.Iteration, RecipeProcessEvent.ToolExecution,
                    value.ToolOutcome == ToolOutcome.Deferred ? RecipeProcessEvent.Deferred : RecipeProcessEvent.Failed,
                    ToolName: value.ToolName, ToolCallId: value.ToolCallId),
            _ => null
        };
    }

    private static bool TryGetSearchArguments(JToken raw, out JToken arguments)
    {
        arguments = default!;
        if (raw is not JObject obj || obj.Properties().Count() != 1 ||
            obj.Property("query")?.Value is not JValue { Type: JTokenType.String } query) return false;
        var value = query.Value<string>();
        if (string.IsNullOrWhiteSpace(value) || value.Length > 500) return false;
        arguments = new JObject { ["query"] = value };
        return true;
    }

    private static bool TryGetReadArguments(JToken raw, out JToken arguments)
    {
        arguments = default!;
        if (raw is not JObject obj) return false;
        if (obj.Property("path")?.Value is not JValue { Type: JTokenType.String } pathProp) return false;
        var pathValue = pathProp.Value<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(pathValue) || pathValue.Length > 300) return false;

        var sanitized = new JObject { ["path"] = pathValue };
        if (obj.Property("section")?.Value is JValue { Type: JTokenType.String } sectionProp)
        {
            var sectionValue = sectionProp.Value<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(sectionValue) && sectionValue.Length <= 120)
            {
                sanitized["section"] = sectionValue;
            }
        }
        if (obj.Property("offset")?.Value is JValue { Type: JTokenType.Integer } offsetProp)
        {
            var offsetValue = offsetProp.Value<long>();
            if (offsetValue >= 0 && offsetValue <= int.MaxValue)
            {
                sanitized["offset"] = offsetValue;
            }
        }
        arguments = sanitized;
        return true;
    }

    private void Finish(Conversation conversation, long generation, Run run)
    {
        if (run.Finished) return;
        run.Finished = true;
        if (generation == conversation.Generation)
        {
            if (run.Cancellation.IsCancellationRequested)
            {
                conversation.State = "Cancelled";
                conversation.Error = null;
                conversation.ActiveProcessEvents.Clear();
            }
            conversation.StreamingText.Clear();
            conversation.Active = false;
            conversation.Turns++;
            conversation.Updated = clock.GetUtcNow();
            conversation.Version++;
            conversation.Run = null;
            BroadcastLocked(conversation, new ConversationStreamEvent("snapshot"));
            CompleteSubscribersLocked(conversation);
        }
        run.Cancellation.Dispose();
        run.Lease.Dispose();
    }

    private static void BroadcastLocked(Conversation conversation, ConversationStreamEvent streamEvent)
    {
        foreach (var subscriber in conversation.Subscribers)
        {
            subscriber.Writer.TryWrite(streamEvent);
        }
    }

    private static void CompleteSubscribersLocked(Conversation conversation)
    {
        foreach (var subscriber in conversation.Subscribers)
        {
            subscriber.Writer.TryComplete();
        }
    }

    private void Stop()
    {
        lock (sync)
        {
            stopping = true;
            foreach (var conversation in conversations.Values.Where(item => item.Active).ToArray())
            {
                var run = conversation.Run!;
                conversation.State = "Cancelling";
                conversation.Version++;
                run.Cancellation.Cancel();
                if (!run.Started) Finish(conversation, conversation.Generation, run);
            }
        }
    }

    public void Dispose()
    {
        Stop();
        stoppingRegistration.Dispose();
    }

    private void Cleanup()
    {
        var now = clock.GetUtcNow();
        var authCutoff = now - AuthenticatedIdleTimeout;
        var anonCutoff = now - AnonymousIdleTimeout;
        foreach (var conversation in conversations.Values
            .Where(item => !item.Active && item.Updated < (item.IsAnonymous ? anonCutoff : authCutoff))
            .ToArray())
        {
            conversations.Remove(conversation.Id);
        }
    }

    private static ConversationMessage CloneMessage(ConversationMessage message) => message with
    {
        Citations = message.Citations.ToArray(),
        ProcessEvents = message.ProcessEvents?.Select(process => process.DeepCopy()).ToArray()
    };

    private static int HistorySize(IReadOnlyList<TranscriptMessage> history) => history.Sum(message => message.Content.Sum(block => block switch
    {
        TextBlock text => text.Text.Length,
        ToolCallBlock call => call.Call.Arguments.ToString(Newtonsoft.Json.Formatting.None).Length,
        ToolResultBlock result => result.Result.Output?.ToString(Newtonsoft.Json.Formatting.None).Length ?? 0,
        _ => 0
    }));

    private static string Limit(string value, int maximum) => value.Length > maximum ? value[..maximum] : value;

    private sealed record TurnRequest(
        string Message,
        string? CurrentPageKey,
        string? PreviousPageKey,
        bool SwitchedPage,
        IReadOnlyList<RecipeCitation> PriorCitations);

    private sealed class Run(IDisposable lease)
    {
        public IDisposable Lease { get; } = lease;
        public CancellationTokenSource Cancellation { get; } = new();
        public bool Started { get; set; }
        public bool Finished { get; set; }
    }

    private sealed class Conversation(string owner, bool isAnonymous, string culture, string pathBase, DateTimeOffset created)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Owner { get; } = owner;
        public bool IsAnonymous { get; } = isAnonymous;
        public string Culture { get; } = culture;
        public string PathBase { get; } = pathBase;
        public List<ConversationMessage> Messages { get; } = [];
        public List<RecipeProcessEvent> ActiveProcessEvents { get; } = [];
        public List<AgentDiagnosticEvent> DiagnosticEvents { get; } = [];
        public List<RecipeCitation> VerifiedCitations { get; } = [];
        public string? LastPageKey { get; set; }
        public IReadOnlyList<TranscriptMessage> History { get; set; } = [];
        public int NextLabel { get; set; }
        public long NextProcessSequence { get; set; }
        public int Turns { get; set; }
        public long Generation { get; set; }
        public long Version { get; set; }
        public bool Active { get; set; }
        public string State { get; set; } = "Completed";
        public string? Error { get; set; }
        public DateTimeOffset Updated { get; set; } = created;
        public StringBuilder StreamingText { get; } = new();
        public HashSet<Channel<ConversationStreamEvent>> Subscribers { get; } = [];
        public Run? Run { get; set; }
    }

    private sealed class SubscriptionLease(
        object sync,
        Conversation conversation,
        Channel<ConversationStreamEvent> channel) : IDisposable
    {
        public void Dispose()
        {
            lock (sync)
            {
                conversation.Subscribers.Remove(channel);
            }
            channel.Writer.TryComplete();
        }
    }
}
