using System.ComponentModel.DataAnnotations;
using Aiursoft.HowToCookViewer.Services.Agents;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.HowToCookViewer.Models.AgentViewModels;

public sealed class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel() => PageTitle = "Cooking Assistant";

    [Required]
    [StringLength(2000)]
    public string Question { get; set; } = string.Empty;
    public bool Configured { get; set; }
    public string? Answer { get; set; }
    public string? StatusMessage { get; set; }
    public IReadOnlyList<RecipeCitation> Citations { get; set; } = [];
}
