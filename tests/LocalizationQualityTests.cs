using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Aiursoft.HowToCookViewer.Tests;

[TestClass]
public class LocalizationQualityTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string ResourcesRoot = Path.Combine(RepoRoot, "src", "Aiursoft.HowToCookViewer", "Resources");
    private static readonly string ViewsRoot = Path.Combine(RepoRoot, "src", "Aiursoft.HowToCookViewer", "Views");

    private static readonly Regex CjkRegex = new(@"[\u4e00-\u9fff]", RegexOptions.Compiled);
    private static readonly Regex CyrillicRegex = new(@"[\u0400-\u04ff]", RegexOptions.Compiled);
    private static readonly Regex ThaiRegex = new(@"[\u0e00-\u0e7f]", RegexOptions.Compiled);
    private static readonly Regex ArabicRegex = new(@"[\u0600-\u06ff]", RegexOptions.Compiled);
    private static readonly Regex HangulRegex = new(@"[\uac00-\ud7af]", RegexOptions.Compiled);
    private static readonly Regex KanaRegex = new(@"[\u3040-\u30ff]", RegexOptions.Compiled);
    private static readonly Regex PlaceholderRegex = new(@"\{(\d+)(?:[^}]*)\}", RegexOptions.Compiled);
    private static readonly Regex CantoneseRegex = new(@"[嘅喺唔咁冇啲佢哋俾搵睇嚟嘢咗咩]", RegexOptions.Compiled);

    private static readonly HashSet<string> LanguageNameMarkers = new(StringComparer.Ordinal)
    {
        "中文", "日本語", "한국어", "Русский", "العربية", "ไทย", "Ελληνικά", "Українська", "हिन्दी"
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "src", "Aiursoft.HowToCookViewer", "Resources")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Aiursoft.HowToCookViewer repository root.");
    }

    private static IEnumerable<(string RelativePath, string Culture, string Key, string Value)> EnumerateResxEntries()
    {
        foreach (var file in Directory.EnumerateFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories)
                     .OrderBy(x => x, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(ResourcesRoot, file).Replace('\\', '/');
            var parts = Path.GetFileName(file).Split('.');
            var culture = parts.Length >= 3 ? parts[^2] : "neutral";
            var doc = XDocument.Load(file);
            foreach (var data in doc.Root?.Elements("data") ?? [])
            {
                var key = data.Attribute("name")?.Value ?? string.Empty;
                var val = data.Element("value")?.Value ?? string.Empty;
                yield return (rel, culture, key, val);
            }
        }
    }

    private static bool IsLanguageSelectorText(string key, string value)
    {
        return LanguageNameMarkers.Contains(key) || LanguageNameMarkers.Any(m => value.Contains(m, StringComparison.Ordinal));
    }

    [TestMethod]
    public void ResxFiles_ShouldBeValidXmlWithNoDuplicateKeys()
    {
        var violations = new List<string>();
        foreach (var file in Directory.EnumerateFiles(ResourcesRoot, "*.resx", SearchOption.AllDirectories)
                     .OrderBy(x => x, StringComparer.Ordinal))
        {
            var rel = Path.GetRelativePath(ResourcesRoot, file).Replace('\\', '/');
            var doc = XDocument.Load(file);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var data in doc.Root?.Elements("data") ?? [])
            {
                var key = data.Attribute("name")?.Value ?? string.Empty;
                if (!seen.Add(key))
                {
                    violations.Add($"{rel}: duplicate key \"{key}\"");
                }
            }
        }
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations.Take(20)));
    }

    [TestMethod]
    public void ResxValues_ShouldNotHaveEmptyTranslationsForNonEmptyKeys()
    {
        var violations = EnumerateResxEntries()
            .Where(e => !string.IsNullOrWhiteSpace(e.Key) && string.IsNullOrWhiteSpace(e.Value))
            .Select(e => $"{e.RelativePath}: empty value for \"{e.Key}\"")
            .ToList();
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations.Take(20)));
    }

    [TestMethod]
    public void ResxValues_ShouldPreserveFormatPlaceholders()
    {
        var violations = new List<string>();
        foreach (var (rel, _, key, val) in EnumerateResxEntries())
        {
            var keyPlaceholders = PlaceholderRegex.Matches(key).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            if (keyPlaceholders.Count == 0)
            {
                continue;
            }
            var valPlaceholders = PlaceholderRegex.Matches(val).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
            if (!keyPlaceholders.SetEquals(valPlaceholders))
            {
                violations.Add($"{rel}: placeholder mismatch for \"{key}\" -> \"{val}\"");
            }
        }
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations.Take(20)));
    }

    [TestMethod]
    public void ResxValues_ShouldNotLeakCjkIntoNonCjkCultures()
    {
        var cjkCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "zh-CN", "zh-TW", "zh-HK", "ja-JP", "neutral" };
        var violations = EnumerateResxEntries()
            .Where(e => !cjkCultures.Contains(e.Culture) && !IsLanguageSelectorText(e.Key, e.Value) && CjkRegex.IsMatch(e.Value))
            .Select(e => $"{e.RelativePath}: \"{e.Key}\" -> \"{e.Value}\"")
            .ToList();
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations.Take(20)));
    }

    [TestMethod]
    public void ResxValues_ShouldNotLeakForeignScriptsIntoUnrelatedCultures()
    {
        var cyrillicCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ru-RU", "uk-UA", "bg-BG", "sr-Cyrl", "neutral" };
        var arabicCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ar-SA", "fa-IR", "ur-PK", "neutral" };
        var violations = new List<string>();

        foreach (var (rel, culture, key, val) in EnumerateResxEntries())
        {
            if (IsLanguageSelectorText(key, val))
            {
                continue;
            }
            if (!cyrillicCultures.Contains(culture) && CyrillicRegex.IsMatch(val))
            {
                violations.Add($"{rel}: Cyrillic leak \"{val}\"");
            }
            if (!string.Equals(culture, "th-TH", StringComparison.OrdinalIgnoreCase) && !string.Equals(culture, "neutral", StringComparison.OrdinalIgnoreCase) && ThaiRegex.IsMatch(val))
            {
                violations.Add($"{rel}: Thai leak \"{val}\"");
            }
            if (!arabicCultures.Contains(culture) && ArabicRegex.IsMatch(val))
            {
                violations.Add($"{rel}: Arabic leak \"{val}\"");
            }
            if (!string.Equals(culture, "ko-KR", StringComparison.OrdinalIgnoreCase) && !string.Equals(culture, "neutral", StringComparison.OrdinalIgnoreCase) && HangulRegex.IsMatch(val))
            {
                violations.Add($"{rel}: Hangul leak \"{val}\"");
            }
            if (!string.Equals(culture, "ja-JP", StringComparison.OrdinalIgnoreCase) && !string.Equals(culture, "neutral", StringComparison.OrdinalIgnoreCase) && KanaRegex.IsMatch(val))
            {
                violations.Add($"{rel}: Kana leak \"{val}\"");
            }
        }
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations.Take(20)));
    }

    [TestMethod]
    public void ResxValues_ZhHkShouldUseFormalWrittenTraditionalChinese()
    {
        var violations = EnumerateResxEntries()
            .Where(e => string.Equals(e.Culture, "zh-HK", StringComparison.OrdinalIgnoreCase) && CantoneseRegex.IsMatch(e.Value))
            .Select(e => $"{e.RelativePath}: \"{e.Key}\" -> \"{e.Value}\"")
            .ToList();
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations.Take(20)));
    }

    [TestMethod]
    public void RazorViews_ShouldNotShadowViewImportsLocalizer()
    {
        var violations = Directory.EnumerateFiles(ViewsRoot, "*.cshtml", SearchOption.AllDirectories)
            .OrderBy(x => x, StringComparer.Ordinal)
            .Where(f => !string.Equals(Path.GetFileName(f), "_ViewImports.cshtml", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("@inject IViewLocalizer Localizer", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoRoot, f).Replace('\\', '/'))
            .ToList();
        Assert.AreEqual(0, violations.Count, string.Join(Environment.NewLine, violations));
    }
}
