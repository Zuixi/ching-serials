using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using ChingSerials.App.Mcp;
using ChingSerials.App.Mcp.Http;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Protocol;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// Real Z2 runtime assembly-load verification (Spec 12 Z2 / Audit 4 C2). Executes the real
/// <see cref="McpHostManager"/> with the real <see cref="McpHttpHostFactory.Create"/> delegate inside
/// an isolated <see cref="AssemblyLoadContext"/> so that even when <see cref="McpHttpHostTests"/> runs
/// in the same process, any accidental eager load of <c>Microsoft.AspNetCore.*</c> or
/// <c>ModelContextProtocol.AspNetCore.*</c> is caught immediately.
/// </summary>
public sealed class McpZeroSideEffectZ2Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealHostManager_WithHttpDisabled_NeverLoadsAspNetCoreAssemblies(bool enableMcpPipeOnly)
    {
        var loaded = await RunInIsolatedContextAsync(enableMcpPipeOnly, invokeHttpFactory: false);

        var offenders = loaded
            .Where(IsAspNetCoreAssembly)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public async Task IsolatedContextProbe_IsNotTautological_AndDetectsAspNetCoreWhenFactoryRuns()
    {
        var loaded = await RunInIsolatedContextAsync(enableMcpPipeOnly: false, invokeHttpFactory: true);

        Assert.Contains(loaded, IsAspNetCoreAssembly);
    }

    private static bool IsAspNetCoreAssembly(string name) =>
        name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("ModelContextProtocol.AspNetCore", StringComparison.OrdinalIgnoreCase);

    private static async Task<string[]> RunInIsolatedContextAsync(bool enableMcpPipeOnly, bool invokeHttpFactory)
    {
        var alc = new Z2InspectionLoadContext(AppContext.BaseDirectory);
        try
        {
            var testsAssembly = alc.LoadFromAssemblyName(typeof(McpZeroSideEffectZ2Tests).Assembly.GetName());
            var probeType = testsAssembly.GetType(typeof(Z2ProbeEntrypoint).FullName!, throwOnError: true)!;
            var method = probeType.GetMethod(
                nameof(Z2ProbeEntrypoint.RunAsync),
                BindingFlags.Public | BindingFlags.Static)!;

            var task = (Task)method.Invoke(null, [enableMcpPipeOnly, invokeHttpFactory])!;
            await task.ConfigureAwait(false);

            return alc.LoadedNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        finally
        {
            alc.Unload();
        }
    }

    private sealed class Z2InspectionLoadContext(string baseDirectory)
        : AssemblyLoadContext("z2-aspnetcore-probe", isCollectible: true)
    {
        private static readonly HashSet<string> _isolatedAssemblies = new(StringComparer.OrdinalIgnoreCase)
        {
            "ChingSerials.App",
            "ChingSerials.App.Tests",
            "ChingSerials.Core",
            "ChingSerials.Mcp.Protocol",
            "ModelContextProtocol",
            "ModelContextProtocol.Core",
            "ModelContextProtocol.AspNetCore",
        };

        private readonly ConcurrentBag<string> _loadedNames = [];

        public IEnumerable<string> LoadedNames => _loadedNames;

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var simpleName = assemblyName.Name ?? string.Empty;
            _loadedNames.Add(simpleName);

            if (_isolatedAssemblies.Contains(simpleName)
                || simpleName.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase))
            {
                var candidate = Path.Combine(baseDirectory, simpleName + ".dll");
                if (File.Exists(candidate))
                {
                    return LoadFromAssemblyPath(candidate);
                }
            }

            // Defer BCL / xUnit / WinRT assemblies to the default context while still recording the name.
            return null;
        }
    }
}

/// <summary>Invoked inside <c>Z2InspectionLoadContext</c> to exercise real production types.</summary>
public static class Z2ProbeEntrypoint
{
    public static async Task RunAsync(bool enableMcpPipeOnly, bool invokeHttpFactory)
    {
        var tempDir = Directory.CreateTempSubdirectory("ching-z2-probe-");
        try
        {
            var paths = new StoragePaths(tempDir.FullName, tempDir.FullName);
            var settingsStore = new McpSettingsStore(paths, new AtomicJsonStore());
            await settingsStore.LoadAsync().ConfigureAwait(false);

            if (enableMcpPipeOnly)
            {
                await settingsStore
                    .UpdateAsync(static s => s with { IsEnabled = true, EnableHttpTransport = false })
                    .ConfigureAwait(false);
            }

            using var coordinator = new McpOperationCoordinator();
            using var hub = new McpResourceSubscriptionHub();
            var roleProvider = new McpHostRoleProvider();
            var agent = new FakeSerialAgentService();

            Func<IMcpHttpHost> realHttpFactory = () => McpHttpHostFactory.Create(
                agent,
                coordinator,
                () => settingsStore.Current.OutputMode,
                hub,
                () => settingsStore.Current.DefaultMaxReadBytes);

            await using var manager = new McpHostManager(
                settingsStore,
                coordinator,
                hub,
                roleProvider,
                agent,
                paths,
                realHttpFactory);

            await manager.StartAsync().ConfigureAwait(false);

            if (!enableMcpPipeOnly && File.Exists(paths.McpSettingsFilePath))
            {
                throw new InvalidOperationException("Z1 violation: mcp.json was created while MCP is disabled.");
            }

            if (invokeHttpFactory)
            {
                await using var host = realHttpFactory();
                _ = host.IsRunning;
            }

            await manager.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                tempDir.Delete(recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }
}
