using System.Runtime.CompilerServices;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 7: zero side effects. DataFrame stays exactly 48 bytes on x64 (Z10), a read-only
/// load never creates MCP files (Z1), and the always-loaded process graph never pulls ASP.NET Core in
/// (Z2).
/// </summary>
public sealed class McpZeroSideEffectTests
{
    [Fact]
    public void DataFrame_IsExactly48BytesOnX64()
    {
        if (!Environment.Is64BitProcess)
        {
            return;
        }

        Assert.Equal(48, Unsafe.SizeOf<DataFrame>());
    }

    [Fact]
    public async Task LoadAsync_OnAMissingPath_CreatesNoMcpFilesAndNoSettingsFile()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());

        await store.LoadAsync();

        Assert.False(File.Exists(paths.McpSettingsFilePath));
        Assert.False(File.Exists(paths.McpSettingsFilePath + ".lock"));
        Assert.False(File.Exists(paths.SettingsFilePath));
        Assert.Empty(Directory.GetFiles(paths.Root));
    }

    [Fact]
    public void LoadedProcessGraph_ContainsNoAspNetCoreOrAspNetCoreMcpAssemblies()
    {
        var offenders = AppDomain.CurrentDomain.GetAssemblies()
            .Select(static assembly => assembly.GetName().Name ?? string.Empty)
            .Where(static name =>
                name.StartsWith("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("ModelContextProtocol.AspNetCore", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public async Task ReadingSettings_DoesNotCreateTheCapturesDirectoryOrAnyOtherArtifact()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());

        await store.LoadAsync();
        await store.LoadAsync();

        Assert.False(Directory.Exists(paths.CapturesDirectory));
        Assert.Empty(Directory.GetFileSystemEntries(paths.Root));
    }
}
