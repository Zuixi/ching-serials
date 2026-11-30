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
