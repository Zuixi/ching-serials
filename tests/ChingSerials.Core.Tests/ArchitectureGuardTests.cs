using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace ChingSerials.Core.Tests;

public sealed class ArchitectureGuardTests
{
    private static readonly string[] _forbiddenAssemblyPrefixes =
    [
        "Microsoft.WindowsAppSDK",
        "Microsoft.UI",
        "Microsoft.WinUI",
        "WinRT.Runtime",
        "System.Management",
        "System.IO.Ports",
        "ScottPlot",
        "SkiaSharp",
        "HarfBuzzSharp",
        "ModelContextProtocol",
        "Microsoft.AspNetCore",
    ];

    private static readonly string[] _forbiddenCorePackagePrefixes =
    [
        "Microsoft.WindowsAppSDK",
        "Microsoft.UI",
        "Microsoft.WinUI",
        "WinRT.Runtime",
        "System.Management",
        "System.IO.Ports",
        "CommunityToolkit.Mvvm",
        "CommunityToolkit.WinUI",
        "ScottPlot",
        "SkiaSharp",
        "HarfBuzzSharp",
        "ModelContextProtocol",
        "Microsoft.AspNetCore",
    ];

    [Fact]
    public void CoreAssembly_DoesNotReferenceForbiddenAssemblies()
    {
        var coreAssembly = typeof(CoreServiceCollectionExtensions).Assembly;
        var referencedNames = coreAssembly
            .GetReferencedAssemblies()
            .Select(static name => name.Name ?? string.Empty)
            .ToArray();

        var violations = referencedNames
            .Where(static name => _forbiddenAssemblyPrefixes.Any(prefix =>
                name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void CoreProject_DoesNotDeclareForbiddenPackages()
    {
        var coreCsprojPath = FindCoreProjectPath();
        var document = XDocument.Load(coreCsprojPath);

        var declaredReferences = document
            .Descendants()
            .Where(static element => element.Name.LocalName is "PackageReference" or "Reference")
            .Select(static element => (string?)element.Attribute("Include") ?? string.Empty)
            .Select(static include => include.Split(',')[0].Trim())
            .ToArray();

        var violations = declaredReferences
            .Where(static name => _forbiddenCorePackagePrefixes.Any(prefix =>
                name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void TestHostDependencyClosure_DoesNotContainForbiddenPackages()
    {
        // The test host deps.json merges the full transitive closure of ChingSerials.Core,
        // catching forbidden packages that sneak in transitively without a direct reference.
        var depsPath = Path.Combine(AppContext.BaseDirectory, "ChingSerials.Core.Tests.deps.json");
        Assert.True(File.Exists(depsPath), $"Missing dependency manifest: {depsPath}");

        using var document = JsonDocument.Parse(File.ReadAllText(depsPath));
        var libraryNames = document.RootElement
            .GetProperty("libraries")
            .EnumerateObject()
            .Select(static property => property.Name.Split('/')[0])
            .ToArray();

        var violations = libraryNames
            .Where(static name => _forbiddenCorePackagePrefixes.Any(prefix =>
                name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void AppUiBlocksAndPanels_DoNotReferenceEachOtherDirectly()
    {
        var appRoot = Path.GetDirectoryName(FindCoreProjectPath())!;
        var appDir = Path.GetFullPath(Path.Combine(appRoot, "..", "ChingSerials.App"));
        var violations = new List<string>();

        var blocksDir = Path.Combine(appDir, "Blocks");
        var panelsDir = Path.Combine(appDir, "Panels");

        var blockDirs = Directory.Exists(blocksDir) ? Directory.GetDirectories(blocksDir) : [];
        var panelDirs = Directory.Exists(panelsDir) ? Directory.GetDirectories(panelsDir) : [];

        var allUnits = blockDirs.Select(d => (Kind: "Blocks", Name: Path.GetFileName(d), Dir: d))
            .Concat(panelDirs.Select(d => (Kind: "Panels", Name: Path.GetFileName(d), Dir: d)))
            .ToArray();

        foreach (var unit in allUnits)
        {
            var otherNamespaces = allUnits
                .Where(other => !(other.Kind == unit.Kind && other.Name == unit.Name))
                .Select(other => $"ChingSerials.App.{other.Kind}.{other.Name}")
                .ToArray();

            foreach (var file in Directory.GetFiles(unit.Dir, "*.*", SearchOption.AllDirectories)
                .Where(static f => f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)))
            {
                var content = File.ReadAllText(file);
                foreach (var forbiddenNs in otherNamespaces)
                {
                    if (content.Contains(forbiddenNs, StringComparison.Ordinal))
                    {
                        violations.Add($"{Path.GetRelativePath(appDir, file)} references forbidden sibling UI namespace '{forbiddenNs}'");
                    }
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void TabScopedAppUi_DoesNotUseWeakReferenceMessengerDefaultOrRootServiceLocator()
    {
        var appRoot = Path.GetDirectoryName(FindCoreProjectPath())!;
        var appDir = Path.GetFullPath(Path.Combine(appRoot, "..", "ChingSerials.App"));
        var violations = new List<string>();

        var filesToInspect = new List<string>();
        foreach (var subDir in new[] { "Blocks", "Panels" })
        {
            var fullDir = Path.Combine(appDir, subDir);
            if (Directory.Exists(fullDir))
            {
                filesToInspect.AddRange(Directory.GetFiles(fullDir, "*.cs", SearchOption.AllDirectories));
            }
        }

        var shellDir = Path.Combine(appDir, "Shell");
        if (Directory.Exists(shellDir))
        {
            filesToInspect.AddRange(Directory.GetFiles(shellDir, "WorkbenchHost*.cs", SearchOption.TopDirectoryOnly));
            filesToInspect.AddRange(Directory.GetFiles(shellDir, "BusMonitorHost*.cs", SearchOption.TopDirectoryOnly));
        }

        foreach (var file in filesToInspect)
        {
            var content = File.ReadAllText(file);
            var relativePath = Path.GetRelativePath(appDir, file);

            if (content.Contains("WeakReferenceMessenger.Default", StringComparison.Ordinal))
            {
                violations.Add($"{relativePath} references forbidden WeakReferenceMessenger.Default (inject tab-scoped IMessenger instead)");
            }

            if (content.Contains("App.CurrentApp.Services", StringComparison.Ordinal))
            {
                violations.Add($"{relativePath} references forbidden App.CurrentApp.Services (inject scoped dependencies instead)");
            }
        }

        Assert.Empty(violations);
    }

    private static string FindCoreProjectPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "ChingSerials.Core", "ChingSerials.Core.csproj");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate src/ChingSerials.Core/ChingSerials.Core.csproj from test output directory.");
    }
}
