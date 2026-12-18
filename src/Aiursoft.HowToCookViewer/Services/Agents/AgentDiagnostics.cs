using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;
using Newtonsoft.Json.Linq;

namespace Aiursoft.HowToCookViewer.Services.Agents;

/// <summary>
/// Process-local agent execution metadata returned only to the conversation owner through
/// Status. Clients must not render entries marked <see cref="IsMeta"/>.
/// </summary>
// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record AgentDiagnosticEvent(
    long Sequence,
    long Generation,
    int Iteration,
    string Kind,
    bool IsMeta = true,
    string? Text = null,
    string? ToolCallId = null,
    string? ToolName = null,
    JToken? Arguments = null,
    JToken? Output = null,
    ToolOutcome? ToolOutcome = null,
    AgentRunOutcome? RunOutcome = null,
    string? FailureCategory = null,
    ModelFailureKind? FailureKind = null,
    string? FailureExceptionType = null)
{
    public AgentDiagnosticEvent DeepCopy() => this with
    {
        Arguments = Arguments?.DeepClone(),
        Output = Output?.DeepClone()
    };
}
// ReSharper restore NotAccessedPositionalProperty.Global
