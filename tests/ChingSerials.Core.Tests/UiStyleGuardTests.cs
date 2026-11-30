using System.Text.RegularExpressions;
using Xunit;

namespace ChingSerials.Core.Tests;

/// <summary>
/// Anti-drift guards for the App UI layer: the design-token type scale must be used instead of
/// per-file numeric font sizes, and localization must stay single-track on <c>res:Res.Key</c>
/// (which hot-swaps on language change) rather than <c>x:Uid</c> (which is resolved once at load).
/// </summary>
public sealed partial class UiStyleGuardTests
{
    private static readonly string[] _uiDirectories = ["Blocks", "Panels", "Shell", "Controls"];

    // These apply their accessible name at runtime: StableDropdown from Header + selection
    // (UpdateAccessibleName), ManageGroupsDialog buttons from localized Content in code-behind.
    private static readonly string[] _accessibleNameAllowlist =
    [
        "Controls/StableDropdown.xaml",
        "Panels/QuickCommands/ManageGroupsDialog.xaml",
    ];

    [GeneratedRegex(@"FontSize\s*=\s*""[0-9.]+""", RegexOptions.CultureInvariant)]
    private static partial Regex NumericFontSizeRegex();

    [GeneratedRegex(@"x:Uid\s*=\s*""[^""]+""", RegexOptions.CultureInvariant)]
    private static partial Regex XamlUidRegex();

    [GeneratedRegex(@"(?<![A-Za-z])(?:Padding|ColumnSpacing|RowSpacing|Spacing|CornerRadius)\s*=\s*""[0-9][0-9,\s]*""", RegexOptions.CultureInvariant)]
    private static partial Regex NumericPanelSpacingRegex();

    [GeneratedRegex(@"<(?:Button|ToggleButton|DropDownButton)(?=[\s/>])[^>]*>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex ButtonOpeningTagRegex();

    [GeneratedRegex(@"AccentButtonStyle|AccentFillColorDefaultBrush|AccentTextFillColorPrimaryBrush|ToolbarAccentButtonStyle", RegexOptions.CultureInvariant)]
    private static partial Regex AccentUsageRegex();

    [GeneratedRegex(@"x:Key=""(?<key>[A-Za-z]+)""\s+Color=""(?<color>#[0-9A-Fa-f]{6})""", RegexOptions.CultureInvariant)]
    private static partial Regex ThemeBrushRegex();

    // DESIGN.md is the value source of truth; these pairs pin contrast-checked and accent values.
    private static readonly (string Dictionary, string Key, string Color)[] _designTokenValues =
    [
        ("Light", "AccentFillColorDefaultBrush", "#0F7B0F"),
        ("Default", "AccentFillColorDefaultBrush", "#6CCB5F"),
        ("Light", "SelectedRowBackgroundBrush", "#F0F1F2"),
        ("Default", "SelectedRowBackgroundBrush", "#292929"),
        ("Light", "MarkerBadgeBrush", "#5C6C82"),
        ("Light", "RecordingBrush", "#C81E1E"),
        ("Light", "LedActiveBrush", "#15803D"),
        ("Default", "SearchMatchHighlightBrush", "#362311"),
    ];

    // Filled accent is a budget: connect, send, jump-to-latest, the shelf's active-tab rule, one
    // dialog primary, plus the pinned brushes and the two accent-based style definitions.
    private static readonly Dictionary<string, int> _accentBudget = new(StringComparer.Ordinal)
    {
        ["Styles/ControlStyles.xaml"] = 3,
        ["Styles/ThemeTokens.xaml"] = 8,
        ["Blocks/ConnectionBar/ConnectionBarView.xaml"] = 1,
        ["Blocks/SendComposer/SendComposerView.xaml"] = 1,
        ["Blocks/ReceiveViewport/ReceiveViewportView.xaml"] = 1,
        ["Shell/WorkbenchHost.xaml"] = 1,
        ["Panels/QuickCommands/ManageGroupsDialog.xaml"] = 1,
    };

    [Fact]
    public void AppXaml_FontSizes_ComeFromDesignTokens()
    {
        var violations = new List<string>();

        foreach (var file in EnumerateUiXamlFiles(_uiDirectories))
        {
            var content = File.ReadAllText(file);
            foreach (Match match in NumericFontSizeRegex().Matches(content))
            {
                violations.Add($"{RelativePath(file)}: {match.Value}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Use a Font*/IconSize* token from Styles/DesignTokens.xaml instead of a numeric FontSize:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void AppXaml_UsesResKeyInsteadOfXamlUid()
    {
        var violations = new List<string>();

        foreach (var file in EnumerateUiXamlFiles(_uiDirectories))
        {
            var content = File.ReadAllText(file);
            foreach (Match match in XamlUidRegex().Matches(content))
            {
                violations.Add($"{RelativePath(file)}: {match.Value}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"x:Uid is resolved once at load and cannot hot-swap; use res:Res.Key (Services/Res.cs):{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void PanelsXaml_SpacingComesFromDesignTokens()
    {
        var violations = new List<string>();

        foreach (var file in EnumerateUiXamlFiles("Panels"))
        {
            var content = File.ReadAllText(file);
            foreach (Match match in NumericPanelSpacingRegex().Matches(content))
            {
                violations.Add($"{RelativePath(file)}: {match.Value}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Tool-shelf drawers must take Padding/Spacing/CornerRadius from Styles/DesignTokens.xaml:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void AppXaml_ButtonsCarryAccessibleNames()
    {
        var violations = new List<string>();

        foreach (var file in EnumerateUiXamlFiles(_uiDirectories))
        {
            var relative = RelativePath(file);
            if (Array.IndexOf(_accessibleNameAllowlist, relative.Replace('\\', '/')) >= 0)
            {
                continue;
            }

            var content = File.ReadAllText(file);
            foreach (Match match in ButtonOpeningTagRegex().Matches(content))
            {
                var tag = match.Value;
                if (tag.Contains("res:Res.Key=", StringComparison.Ordinal)
                    || tag.Contains("AutomationProperties.Name=", StringComparison.Ordinal)
                    || tag.Contains("Content=", StringComparison.Ordinal))
                {
                    continue;
                }

                var line = content.AsSpan(0, match.Index).Count('\n') + 1;
                violations.Add($"{relative}:{line}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Every button needs an accessible name via res:Res.Key, AutomationProperties.Name, or Content:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void ThemeTokens_MatchDesignLanguageValues()
    {
        var content = File.ReadAllText(Path.Combine(GetAppDir(), "Styles", "ThemeTokens.xaml"));
        var violations = new List<string>();

        foreach (var (dictionary, key, expected) in _designTokenValues)
        {
            var section = ExtractThemeDictionary(content, dictionary);
            var actual = ThemeBrushRegex()
                .Matches(section)
                .Where(match => match.Groups["key"].Value == key)
                .Select(match => match.Groups["color"].Value)
                .FirstOrDefault();

            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"{dictionary}/{key}: expected {expected}, found {actual ?? "<missing>"}");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"ThemeTokens.xaml drifted from DESIGN.md values:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [Fact]
    public void AppXaml_AccentUsageStaysWithinBudget()
    {
        var violations = new List<string>();

        foreach (var file in EnumerateUiXamlFiles(_uiDirectories))
        {
            var relative = RelativePath(file).Replace('\\', '/');
            var count = AccentUsageRegex().Count(File.ReadAllText(file));
            var allowed = _accentBudget.TryGetValue(relative, out var budget) ? budget : 0;
            if (count > allowed)
            {
                violations.Add($"{relative}: {count} accent usages (budget {allowed})");
            }
        }

        Assert.True(
            violations.Count == 0,
            $"Filled accent is reserved for connect/send/jump/active-tab/one dialog primary (DESIGN.md accent budget):{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    private static string ExtractThemeDictionary(string content, string key)
    {
        var start = content.IndexOf($"<ResourceDictionary x:Key=\"{key}\">", StringComparison.Ordinal);
        Assert.True(start >= 0, $"ThemeTokens.xaml is missing the '{key}' dictionary.");
        var end = content.IndexOf("</ResourceDictionary>", start, StringComparison.Ordinal);
        return content[start..end];
    }

    private static IEnumerable<string> EnumerateUiXamlFiles(params string[] directories)
    {
        var appDir = GetAppDir();
        foreach (var directory in directories)
        {
            var path = Path.Combine(appDir, directory);
            if (!Directory.Exists(path))
            {
                continue;
            }

            foreach (var file in Directory.GetFiles(path, "*.xaml", SearchOption.AllDirectories))
            {
                yield return file;
            }
        }
    }

    private static string RelativePath(string file) => Path.GetRelativePath(GetAppDir(), file);

    private static string GetAppDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ChingSerials.App", "ChingSerials.App.csproj");
            if (File.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "src", "ChingSerials.App");
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate src/ChingSerials.App from test output directory.");
    }
}
