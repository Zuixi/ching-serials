using System.Text.Json;
using System.Xml.Linq;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Updates;
using Microsoft.Extensions.DependencyInjection;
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
        "Microsoft.Graphics.Win2D",
        "Microsoft.Graphics.Canvas",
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
        "Microsoft.Graphics.Win2D",
        "Microsoft.Graphics.Canvas",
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

    [Fact]
    public void McpCompanionProjects_DoNotDeclareAspNetCoreOrWinUiPackages()
    {
        var repositoryRoot = FindRepositoryRoot();
        var projectPaths = new[]
        {
            Path.Combine(repositoryRoot, "src", "ChingSerials.Mcp.Protocol", "ChingSerials.Mcp.Protocol.csproj"),
            Path.Combine(repositoryRoot, "src", "ChingSerials.Mcp", "ChingSerials.Mcp.csproj"),
        };

        var forbiddenPrefixes = new[]
        {
            "Microsoft.AspNetCore",
            "Microsoft.WindowsAppSDK",
            "Microsoft.UI",
            "WinRT.Runtime",
        };

        var violations = new List<string>();
        foreach (var projectPath in projectPaths)
        {
            Assert.True(File.Exists(projectPath), $"Missing project file: {projectPath}");

            var declaredReferences = XDocument.Load(projectPath)
                .Descendants()
                .Where(static element => element.Name.LocalName is "PackageReference" or "Reference")
                .Select(static element => (string?)element.Attribute("Include") ?? string.Empty)
                .Select(static include => include.Split(',')[0].Trim())
                .ToArray();

            foreach (var reference in declaredReferences)
            {
                if (forbiddenPrefixes.Any(prefix =>
                    reference.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || reference.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
                {
                    violations.Add($"{Path.GetFileName(projectPath)} declares forbidden reference '{reference}'");
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void AppAspNetCoreReferences_AreConfinedToMcpHttpFolder()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "ChingSerials.App");
        Assert.True(Directory.Exists(appDir), $"Missing App project directory: {appDir}");

        var allowedPrefix = Path.Combine("Mcp", "Http") + Path.DirectorySeparatorChar;
        var forbiddenTokens = new[]
        {
            "Microsoft.AspNetCore",
            "ModelContextProtocol.AspNetCore",
        };
        var violations = new List<string>();

        foreach (var file in Directory.GetFiles(appDir, "*.*", SearchOption.AllDirectories)
            .Where(static f => (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    || f.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                && !IsBuildArtifactPath(f)))
        {
            var content = File.ReadAllText(file);
            var relativePath = Path.GetRelativePath(appDir, file);
            if (relativePath.StartsWith(allowedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var token in forbiddenTokens)
            {
                if (content.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"{relativePath} references {token} outside Mcp/Http/**");
                }
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void IntegrationTests_DoesNotReferenceAppProject()
    {
        var repoRoot = FindRepositoryRoot();
        var integrationProject = Path.Combine(
            repoRoot,
            "tests",
            "ChingSerials.IntegrationTests",
            "ChingSerials.IntegrationTests.csproj");
        Assert.True(File.Exists(integrationProject), $"Missing project file: {integrationProject}");

        var projectRefs = XDocument.Load(integrationProject)
            .Descendants()
            .Where(static element => element.Name.LocalName == "ProjectReference")
            .Select(static element => (string?)element.Attribute("Include") ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(
            projectRefs,
            static reference => reference.Contains("ChingSerials.App", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsBuildArtifactPath(string filePath)
    {
        var normalized = filePath.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppSettings_ContainsNoMcpProperties()
    {
        // Z1/Z3: MCP configuration lives in the isolated mcp.json store, never in AppSettings.
        var mcpProperties = typeof(AppSettings)
            .GetProperties()
            .Where(static property => property.Name.Contains("Mcp", StringComparison.OrdinalIgnoreCase))
            .Select(static property => property.Name)
            .ToArray();

        Assert.Empty(mcpProperties);
    }

    [Fact]
    public void CoreTestRuntime_DoesNotLoadMcpOrAspNetCoreAssemblies()
    {
        // Z2: the Core test host must stay free of the MCP SDK and ASP.NET Core dependency closure.
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Select(static assembly => assembly.GetName().Name ?? string.Empty)
            .Where(static name =>
                name.StartsWith("ModelContextProtocol", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(loaded);
    }

    [Fact]
    public void CliProject_DeclaresOnlyCoreAndCsWin32References()
    {
        // Spec 13 §11.1 check 1: ChingSerials.Cli may reference only ChingSerials.Core + build-time CsWin32.
        var cliCsprojPath = Path.Combine(FindRepositoryRoot(), "src", "ChingSerials.Cli", "ChingSerials.Cli.csproj");
        Assert.True(File.Exists(cliCsprojPath), $"Missing CLI project file: {cliCsprojPath}");

        var document = XDocument.Load(cliCsprojPath);
        var violations = new List<string>();

        foreach (var element in document.Descendants().Where(static e => e.Name.LocalName is "PackageReference" or "Reference"))
        {
            var include = ((string?)element.Attribute("Include") ?? string.Empty).Split(',')[0].Trim();
            if (!include.Equals("Microsoft.Windows.CsWin32", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"ChingSerials.Cli.csproj declares disallowed {element.Name.LocalName} '{include}'");
            }
        }

        foreach (var element in document.Descendants().Where(static e => e.Name.LocalName == "ProjectReference"))
        {
            var include = ((string?)element.Attribute("Include") ?? string.Empty).Replace('\\', '/').Trim();
            if (!include.EndsWith("ChingSerials.Core.csproj", StringComparison.OrdinalIgnoreCase))
            {
                violations.Add($"ChingSerials.Cli.csproj declares disallowed ProjectReference '{include}'");
            }
        }

        Assert.Empty(violations);
    }

    [Fact]
    public void CoreProject_DoesNotGrantInternalsVisibleToCli()
    {
        // Spec 13 §11.1 check 2: Core must never grant InternalsVisibleTo to cserial / ChingSerials.Cli.
        var coreCsprojPath = FindCoreProjectPath();
        var document = XDocument.Load(coreCsprojPath);

        var forbiddenFriends = document
            .Descendants()
            .Where(static e => e.Name.LocalName == "InternalsVisibleTo")
            .Select(static e => ((string?)e.Attribute("Include") ?? string.Empty).Split(',')[0].Trim())
            .Where(static name =>
                name.Equals("cserial", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ChingSerials.Cli", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ChingSerials.Cli.", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(forbiddenFriends);
    }

    [Fact]
    public void CoreDiRegistration_ValidatesScopesAndResolvesUpdateServices()
    {
        var services = new ServiceCollection();
        services.AddChingSerialsCore();

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });

        Assert.NotNull(provider.GetRequiredService<IUpdateService>());
        Assert.NotNull(provider.GetRequiredService<IUpdateStateStore>());
        Assert.NotNull(provider.GetRequiredService<IInstallationFlavorDetector>());
        Assert.NotNull(provider.GetRequiredService<ISiblingProcessInspector>());
    }

    [Fact]
    public void AppSettings_DoesNotStoreRuntimeUpdateTimestampsOrETag()
    {
        var forbidden = typeof(AppSettings)
            .GetProperties()
            .Select(static p => p.Name)
            .Where(static name =>
                name.Contains("ETag", StringComparison.OrdinalIgnoreCase)
                || name.Contains("LastUpdateCheck", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SkippedUpdate", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.Empty(forbidden);
    }

    [Fact]
    public void CliSource_DoesNotReferenceUpdatesOrHttpClient()
    {
        var cliDir = Path.Combine(FindRepositoryRoot(), "src", "ChingSerials.Cli");
        Assert.True(Directory.Exists(cliDir));

        string[] forbiddenTokens = ["ChingSerials.Core.Updates", "IUpdateService", "System.Net.Http", "HttpClient"];
        var violations = new List<string>();

        foreach (var file in Directory.EnumerateFiles(cliDir, "*.cs", SearchOption.AllDirectories)
            .Where(static f => !IsBuildArtifactPath(f)))
        {
            var content = File.ReadAllText(file);
            foreach (var token in forbiddenTokens)
            {
                if (content.Contains(token, StringComparison.Ordinal))
                {
                    violations.Add($"{Path.GetRelativePath(cliDir, file)} references forbidden token '{token}'");
                }
            }
        }

        Assert.Empty(violations);
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ChingSerials.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate ChingSerials.sln from the test output directory.");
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
