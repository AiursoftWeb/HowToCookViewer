using Aiursoft.AgentKit;

namespace Aiursoft.HowToCookViewer.Services.Agents;

/// <summary>
/// HowToCookViewer's application-owned agent tool policy for one turn. Tool discovery and
/// invocation remain extensible, while exposure, risk, approval UX and public progress
/// are decided by HowToCookViewer rather than by an MCP attribute or model prompt.
/// </summary>
public enum RecipeAgentToolRisk
{
    ReadOnly,
    Mutating,
    Destructive,
    ExternalSideEffect
}

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record RecipeAgentToolPolicy(
    string Name,
    RecipeAgentToolRisk Risk,
    bool RequiresApproval,
    bool ExposeToModel);
// ReSharper restore NotAccessedPositionalProperty.Global

public interface IRecipeAgentToolCatalog
{
    IReadOnlyList<IAgentTool> GetTools();
}

public sealed class RecipeAgentToolCatalog : IRecipeAgentToolCatalog
{
    private static readonly IReadOnlyDictionary<string, RecipeAgentToolPolicy> Policies =
        new Dictionary<string, RecipeAgentToolPolicy>(StringComparer.Ordinal)
        {
            [RecipeSearchAgentTool.Name] = new(
                RecipeSearchAgentTool.Name,
                RecipeAgentToolRisk.ReadOnly,
                RequiresApproval: false,
                ExposeToModel: true),
            [RecipeReadAgentTool.Name] = new(
                RecipeReadAgentTool.Name,
                RecipeAgentToolRisk.ReadOnly,
                RequiresApproval: false,
                ExposeToModel: true)
        };

    private readonly IReadOnlyList<IAgentTool> configuredTools;

    public RecipeAgentToolCatalog(RecipeSearchAgentTool searchTool)
    {
        ArgumentNullException.ThrowIfNull(searchTool);
        configuredTools = [searchTool];
    }

    [ActivatorUtilitiesConstructor]
    public RecipeAgentToolCatalog(
        RecipeSearchAgentTool searchTool,
        RecipeReadAgentTool readTool)
    {
        ArgumentNullException.ThrowIfNull(searchTool);
        ArgumentNullException.ThrowIfNull(readTool);
        configuredTools = [searchTool, readTool];
    }

    public IReadOnlyList<IAgentTool> GetTools()
    {
        foreach (var tool in configuredTools)
        {
            if (!Policies.TryGetValue(tool.Definition.Name, out var policy) ||
                !policy.ExposeToModel ||
                policy.RequiresApproval ||
                policy.Risk != RecipeAgentToolRisk.ReadOnly)
            {
                throw new InvalidOperationException("The HowToCookViewer agent catalog contains an unsupported tool policy.");
            }
        }

        return configuredTools;
    }
}
