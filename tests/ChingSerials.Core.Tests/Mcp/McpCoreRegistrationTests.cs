using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

/// <summary>
/// M11.4 zero-side-effect guarantees for the SDK-free Core MCP block (Spec 12 Z2/Z3/Z9):
/// registering and resolving the MCP domain must never create <c>mcp.json</c> and must never load
/// ASP.NET Core or the MCP SDK.
/// </summary>
public sealed class McpCoreRegistrationTests
{
    private static readonly string[] _forbiddenAssemblyPrefixes =
    [
        "Microsoft.AspNetCore",
        "ModelContextProtocol",
    ];

    [Fact]
    public void AddChingSerialsCore_RegistersMcpDomainAsSingletons()
    {
        using var temp = new TempStorage();
        using var provider = BuildProvider(temp);

        var store = provider.GetRequiredService<IMcpSettingsStore>();
        Assert.IsType<McpSettingsStore>(store);
        Assert.Same(store, provider.GetRequiredService<IMcpSettingsStore>());

        var audit = provider.GetRequiredService<McpAuditLog>();
        Assert.Same(audit, provider.GetRequiredService<McpAuditLog>());
        Assert.Same(audit, provider.GetRequiredService<IMcpAuditSink>());

        Assert.Same(
            provider.GetRequiredService<McpOperationCoordinator>(),
            provider.GetRequiredService<McpOperationCoordinator>());
        Assert.Same(
            provider.GetRequiredService<FrameReadQueryEngine>(),
            provider.GetRequiredService<FrameReadQueryEngine>());
    }

    [Fact]
    public void ResolvingMcpDomain_DoesNotCreateMcpJson()
    {
        using var temp = new TempStorage();
        using var provider = BuildProvider(temp);

        _ = provider.GetRequiredService<IMcpSettingsStore>().Current;
        _ = provider.GetRequiredService<McpAuditLog>();
        _ = provider.GetRequiredService<McpOperationCoordinator>();
        _ = provider.GetRequiredService<FrameReadQueryEngine>();

        Assert.False(File.Exists(temp.Paths.McpSettingsFilePath));
        Assert.False(Directory.Exists(temp.Paths.DataDirectory));
    }

    [Fact]
    public void ResolvingMcpDomain_DoesNotLoadAspNetCoreOrMcpSdk()
    {
        using var temp = new TempStorage();
        using var provider = BuildProvider(temp);

        _ = provider.GetRequiredService<IMcpSettingsStore>();
        _ = provider.GetRequiredService<McpOperationCoordinator>();
        _ = provider.GetRequiredService<FrameReadQueryEngine>();

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            var name = assembly.GetName().Name ?? string.Empty;
            foreach (var prefix in _forbiddenAssemblyPrefixes)
            {
                Assert.False(
                    name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase),
                    $"Unexpected assembly loaded while MCP is disabled: {name}");
            }
        }
    }

    [Fact]
    public void CoreDomainAssembly_DoesNotReferenceMcpSdkOrAspNetCore()
    {
        var references = typeof(IMcpSettingsStore).Assembly.GetReferencedAssemblies();
        foreach (var reference in references)
        {
            foreach (var prefix in _forbiddenAssemblyPrefixes)
            {
                Assert.False(
                    reference.Name?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true,
                    $"ChingSerials.Core must not reference {reference.Name}");
            }
        }
    }

    private static ServiceProvider BuildProvider(TempStorage temp)
    {
        var services = new ServiceCollection();
        services.AddChingSerialsCore();

        // Override only the storage root so the test never touches the real user profile.
        services.AddSingleton<IStoragePaths>(temp.Paths);
        return services.BuildServiceProvider();
    }

    private sealed class TempStorage : IDisposable
    {
        private readonly DirectoryInfo _directory =
            Directory.CreateTempSubdirectory("ching-serials-core-mcp-");

        public TempStorage()
        {
            Paths = new StoragePaths(_directory.FullName, _directory.FullName);
        }

        public StoragePaths Paths { get; }

        public void Dispose()
        {
            try
            {
                _directory.Delete(recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup; the OS temp folder is disposable.
            }
        }
    }
}
