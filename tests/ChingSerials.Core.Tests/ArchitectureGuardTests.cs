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
