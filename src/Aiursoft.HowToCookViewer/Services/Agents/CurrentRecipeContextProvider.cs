using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Aiursoft.HowToCookViewer.Configuration;
using Aiursoft.HowToCookViewer.Entities;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.HowToCookViewer.Services.Agents;

public sealed record CurrentRecipeContext(
    string Title,
    string PageKey,
    string Kind,
    string Category,
    int? Difficulty,
    double? Calories,
    IReadOnlyList<string> OutlineHeadings,
    string Excerpt,
    bool SwitchedFromPreviousPage = false,
    string? PreviousPageKey = null,
    string? RepositoryUrl = null,
    string? EditUrl = null);

public sealed record RepositoryLinks(string? RepositoryWebUrl, string? EditUrl);

/// <summary>
/// Resolves a bounded, sanitized metadata block for the recipe or tip page the user is currently viewing.
/// Accepts strictly formatted page keys ("recipe:{id}" or "tip:{id}").
/// </summary>
public sealed class CurrentRecipeContextProvider(
    TemplateDbContext db,
    GlobalSettingsService settings)
{
    private const int MaxTotalPromptCharacters = 1400;
    private const int MaxHeadingCount = 12;
    private const int MaxHeadingLength = 80;
    private const int MaxExcerptLength = 520;

    private static readonly Regex PageKeyPattern = new(
        @"^(recipe|tip):(\d{1,9})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly MarkdownPipeline AstPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public static string? NormalizePageKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey)) return null;
        var trimmed = rawKey.Trim();
        var match = PageKeyPattern.Match(trimmed);
        if (!match.Success) return null;
        if (!int.TryParse(match.Groups[2].Value, out var id) || id <= 0) return null;
        return $"{match.Groups[1].Value.ToLowerInvariant()}:{id}";
    }

    public static string? NormalizeFilePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var trimmed = rawPath.Trim();
        if (trimmed.Length is 0 or > 300) return null;
        if (trimmed.Any(char.IsControl)) return null;
        if (trimmed.Contains('\\') || trimmed.StartsWith('/') || trimmed.Contains("..", StringComparison.Ordinal))
            return null;
        return trimmed;
    }

    public async Task<RepositoryLinks> ResolveRepositoryLinksAsync(
        string? filePath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var configuredRepoUrl = await settings.GetSettingValueAsync(SettingsMap.HowToCookRepoUrl);
        if (string.IsNullOrWhiteSpace(configuredRepoUrl))
        {
            configuredRepoUrl = "https://github.com/Anduin2017/HowToCook.git";
        }

        var webUrl = configuredRepoUrl.Trim().TrimEnd('/');
        if (webUrl.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            webUrl = webUrl[..^4];
        }

        var safeWebUrl = SanitizeHttpUrl(webUrl, 240);
        string? safeEditUrl = null;
        if (!string.IsNullOrWhiteSpace(safeWebUrl) && !string.IsNullOrWhiteSpace(filePath))
        {
            var cleanedPath = filePath.Replace('\\', '/').TrimStart('/');
            var encodedSegments = string.Join("/", cleanedPath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
            if (!string.IsNullOrWhiteSpace(encodedSegments))
            {
                safeEditUrl = SanitizeHttpUrl($"{safeWebUrl}/blob/master/{encodedSegments}", 320);
            }
        }

        return new RepositoryLinks(safeWebUrl, safeEditUrl);
    }

    public async Task<CurrentRecipeContext?> BuildContextAsync(
        string? rawPageKey,
        string culture,
        bool switchedFromPreviousPage = false,
        string? previousPageKey = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizePageKey(rawPageKey);
        if (normalized is null) return null;

        var parts = normalized.Split(':', 2);
        var kind = parts[0];
        var id = int.Parse(parts[1]);

        if (kind == "recipe")
        {
            var recipe = await db.Recipes
                .AsNoTracking()
                .Include(r => r.LocalizedRecipes)
                .FirstOrDefaultAsync(r => !r.IsDeleted && r.Id == id, cancellationToken);
            if (recipe is null) return null;

            var localized = recipe.LocalizedRecipes.FirstOrDefault(lr =>
                string.Equals(lr.Culture, culture, StringComparison.OrdinalIgnoreCase));

            var title = SanitizeInline(
                !string.IsNullOrWhiteSpace(localized?.LocalizedName) ? localized.LocalizedName : recipe.Name,
                160);
            var description = !string.IsNullOrWhiteSpace(localized?.LocalizedDescription) ? localized.LocalizedDescription : recipe.Description;
            var ingredients = !string.IsNullOrWhiteSpace(localized?.LocalizedIngredients) ? localized.LocalizedIngredients : recipe.Ingredients;
            var steps = !string.IsNullOrWhiteSpace(localized?.LocalizedSteps) ? localized.LocalizedSteps : recipe.Steps;

            var excerptBuilder = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(description))
            {
                excerptBuilder.AppendLine(description.Trim());
            }
            if (!string.IsNullOrWhiteSpace(ingredients))
            {
                excerptBuilder.Append("Ingredients: ").AppendLine(ingredients.Trim());
            }
            if (excerptBuilder.Length < MaxExcerptLength && !string.IsNullOrWhiteSpace(steps))
            {
                excerptBuilder.Append("Steps: ").AppendLine(steps.Trim());
            }

            var excerpt = SanitizeMultiline(excerptBuilder.ToString(), MaxExcerptLength);
            var repoLinks = await ResolveRepositoryLinksAsync(recipe.FilePath, cancellationToken);

            return new CurrentRecipeContext(
                title,
                normalized,
                "recipe",
                SanitizeInline(recipe.Category, 80),
                recipe.Difficulty > 0 ? recipe.Difficulty : null,
                recipe.Calories,
                [],
                excerpt,
                switchedFromPreviousPage,
                SanitizeInline(previousPageKey, 64),
                repoLinks.RepositoryWebUrl,
                repoLinks.EditUrl);
        }

        var tip = await db.Tips
            .AsNoTracking()
            .FirstOrDefaultAsync(t => !t.IsDeleted && t.Id == id, cancellationToken);
        if (tip is null) return null;

        var localizedTip = await db.LocalizedTips
            .AsNoTracking()
            .FirstOrDefaultAsync(lt => lt.TipId == id && lt.Culture == culture, cancellationToken);

        var tipTitle = SanitizeInline(
            !string.IsNullOrWhiteSpace(localizedTip?.LocalizedTitle) ? localizedTip.LocalizedTitle : tip.Title,
            160);
        var tipContent = !string.IsNullOrWhiteSpace(localizedTip?.LocalizedContent) ? localizedTip.LocalizedContent : tip.Content;
        var headings = ExtractOutlineHeadings(tipContent);
        var tipExcerpt = SanitizeMultiline(tipContent, MaxExcerptLength);
        var tipLinks = await ResolveRepositoryLinksAsync(tip.FilePath, cancellationToken);

        return new CurrentRecipeContext(
            tipTitle,
            normalized,
            "tip",
            SanitizeInline(tip.Category, 80),
            null,
            null,
            headings,
            tipExcerpt,
            switchedFromPreviousPage,
            SanitizeInline(previousPageKey, 64),
            tipLinks.RepositoryWebUrl,
            tipLinks.EditUrl);
    }

    public static string FormatBoundedPromptBlock(CurrentRecipeContext context)
    {
        var builder = new StringBuilder(MaxTotalPromptCharacters);
        if (context.SwitchedFromPreviousPage)
        {
            var fromClause = string.IsNullOrWhiteSpace(context.PreviousPageKey)
                ? "another page"
                : context.PreviousPageKey;
            builder.Append("Navigation update: User switched viewing page from ")
                .Append(fromClause)
                .Append(" to ")
                .Append(context.PageKey)
                .AppendLine(". Prioritize this current recipe/tip over earlier turns when resolving relative references.");
        }

        builder.Append(context.Kind == "tip" ? "Tip Title: " : "Recipe Name: ").AppendLine(context.Title);
        builder.Append("Page Key: ").AppendLine(context.PageKey);
        if (!string.IsNullOrWhiteSpace(context.Category))
        {
            builder.Append("Category: ").AppendLine(context.Category);
        }
        if (context.Difficulty.HasValue)
        {
            builder.Append("Difficulty: ").Append(context.Difficulty.Value.ToString(CultureInfo.InvariantCulture)).AppendLine(" stars");
        }
        if (context.Calories.HasValue)
        {
            builder.Append("Estimated Calories: ").Append(Math.Round(context.Calories.Value).ToString(CultureInfo.InvariantCulture)).AppendLine(" kcal");
        }

        var safeRepoUrl = SanitizeHttpUrl(context.RepositoryUrl, 240);
        if (!string.IsNullOrWhiteSpace(safeRepoUrl))
        {
            builder.Append("HowToCook repository URL: ").AppendLine(safeRepoUrl);
        }

        var safeEditUrl = SanitizeHttpUrl(context.EditUrl, 320);
        if (!string.IsNullOrWhiteSpace(safeEditUrl))
        {
            builder.Append("Edit on GitHub URL: ").AppendLine(safeEditUrl);
        }

        if (context.OutlineHeadings.Count > 0)
        {
            builder.AppendLine("Outline (H2/H3):");
            var outlineBudget = Math.Min(420, Math.Max(140, MaxTotalPromptCharacters - builder.Length - 200));
            foreach (var heading in context.OutlineHeadings)
            {
                if (outlineBudget - heading.Length - 3 < 0) break;
                builder.Append("- ").AppendLine(heading);
                outlineBudget -= heading.Length + 3;
            }
        }

        if (!string.IsNullOrWhiteSpace(context.Excerpt))
        {
            var remaining = MaxTotalPromptCharacters - builder.Length - 24;
            if (remaining > 40)
            {
                var clippedExcerpt = context.Excerpt.Length <= remaining
                    ? context.Excerpt
                    : context.Excerpt[..(remaining - 1)].TrimEnd() + "\u2026";
                builder.Append("Summary excerpt: ").AppendLine(clippedExcerpt);
            }
        }

        var formatted = builder.ToString().TrimEnd();
        return formatted.Length <= MaxTotalPromptCharacters
            ? formatted
            : formatted[..(MaxTotalPromptCharacters - 1)].TrimEnd() + "\u2026";
    }

    internal static string? SanitizeHttpUrl(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength ||
            trimmed.Contains('\r') ||
            trimmed.Contains('\n') ||
            trimmed.Contains("---", StringComparison.Ordinal))
        {
            return null;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               uri.Scheme is "http" or "https"
            ? trimmed
            : null;
    }

    internal static IReadOnlyList<string> ExtractOutlineHeadings(string? markdown) =>
        ExtractOutlineHeadings(markdown, MaxHeadingCount, prioritizeTopLevel: false);

    internal static IReadOnlyList<string> ExtractOutlineHeadings(string? markdown, int maxHeadings, bool prioritizeTopLevel)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxHeadings <= 0) return [];

        var boundedInput = markdown.Length <= 60_000 ? markdown : markdown[..60_000];
        var document = Markdown.Parse(boundedInput, AstPipeline);
        var collected = new List<(int Index, int Level, string Label)>();

        var idx = 0;
        foreach (var heading in document.Descendants<HeadingBlock>())
        {
            if (heading.Level is not (2 or 3)) continue;
            var text = SanitizeInline(ExtractInlineText(heading.Inline), MaxHeadingLength);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var prefix = heading.Level == 2 ? "## " : "### ";
            collected.Add((idx++, heading.Level, prefix + text));
            if (!prioritizeTopLevel && collected.Count >= maxHeadings) break;
        }

        if (collected.Count <= maxHeadings || !prioritizeTopLevel)
        {
            return collected.Select(x => x.Label).ToArray();
        }

        var selected = new List<(int Index, int Level, string Label)>(maxHeadings);
        foreach (var item in collected)
        {
            if (item.Level == 2)
            {
                selected.Add(item);
                if (selected.Count >= maxHeadings) break;
            }
        }
        if (selected.Count < maxHeadings)
        {
            foreach (var item in collected)
            {
                if (item.Level == 3)
                {
                    selected.Add(item);
                    if (selected.Count >= maxHeadings) break;
                }
            }
        }

        return selected.OrderBy(x => x.Index).Select(x => x.Label).ToArray();
    }

    private static string ExtractInlineText(ContainerInline? container)
    {
        if (container is null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var inline in container.Descendants())
        {
            switch (inline)
            {
                case LiteralInline literal:
                    sb.Append(literal.Content.AsSpan());
                    break;
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string SanitizeInline(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var flattened = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace("---", "\u2014", StringComparison.Ordinal)
            .Trim();
        return flattened.Length <= maxLength ? flattened : flattened[..(maxLength - 1)].TrimEnd() + "\u2026";
    }

    private static string SanitizeMultiline(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var cleaned = value
            .Replace("---", "\u2014", StringComparison.Ordinal)
            .Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..(maxLength - 1)].TrimEnd() + "\u2026";
    }
}
