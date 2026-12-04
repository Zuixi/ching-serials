using System.Text.Json;
using Xunit;

namespace ChingSerials.Cli.Tests;

public sealed class CliArchitectureGuardTests
{
    private static readonly string[] _forbiddenPrefixes =
    [
        "ChingSerials.App",
        "ChingSerials.Mcp",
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
    public void CliAssembly_DoesNotReferenceForbiddenAssemblies()
    {
        var cliAssembly = typeof(Program).Assembly;
        var referencedNames = cliAssembly
            .GetReferencedAssemblies()
            .Select(static name => name.Name ?? string.Empty)
            .ToArray();

        var violations = referencedNames
            .Where(static name => _forbiddenPrefixes.Any(prefix =>
                name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }

    [Fact]
    public void CliTestHostDependencyClosure_DoesNotContainForbiddenPackages()
    {
        var depsPath = Path.Combine(AppContext.BaseDirectory, "ChingSerials.Cli.Tests.deps.json");
        Assert.True(File.Exists(depsPath), $"Missing dependency manifest: {depsPath}");

        using var document = JsonDocument.Parse(File.ReadAllText(depsPath));
        var libraryNames = document.RootElement
            .GetProperty("libraries")
            .EnumerateObject()
            .Select(static property => property.Name.Split('/')[0])
            .ToArray();

        var violations = libraryNames
            .Where(static name => _forbiddenPrefixes.Any(prefix =>
                name.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)))
            .ToArray();

        Assert.Empty(violations);
    }
}
