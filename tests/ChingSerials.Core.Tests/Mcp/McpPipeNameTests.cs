using ChingSerials.Core.Mcp;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpPipeNameTests
{
    [Fact]
    public void InstalledMode_UsesSessionOnlySuffix()
    {
        var suffix = McpPipeName.ComputeSuffix(3, isPortableMode: false, @"C:\Data\ChingSerials");

        Assert.Equal("s3", suffix);
        Assert.Equal("ChingSerials.Mcp.v1.s3", McpPipeName.ComputePipeName(3, false, @"C:\Data\ChingSerials"));
        Assert.Equal(
            @"Local\ChingSerials.Mcp.Launch.s3",
            McpPipeName.ComputeLaunchMutexName(3, false, @"C:\Data\ChingSerials"));
    }

    [Fact]
    public void PortableMode_AppendsDeterministicEightCharacterHash()
    {
        var first = McpPipeName.ComputeSuffix(7, isPortableMode: true, @"C:\Portable\ChingSerials\data");
        var second = McpPipeName.ComputeSuffix(7, isPortableMode: true, @"C:\Portable\ChingSerials\data");

        Assert.Equal(first, second);
        Assert.Matches(@"^s7\.[0-9a-f]{8}$", first);
    }

    [Fact]
    public void PortableHash_IsPathSensitiveAndIgnoresTrailingSeparator()
    {
        var withoutSeparator = McpPipeName.ComputePortableHash(@"C:\Portable\A");
        var withSeparator = McpPipeName.ComputePortableHash(@"C:\Portable\A\");
        var different = McpPipeName.ComputePortableHash(@"C:\Portable\B");

        Assert.Equal(withoutSeparator, withSeparator);
        Assert.NotEqual(withoutSeparator, different);
        Assert.Matches("^[0-9a-f]{8}$", withoutSeparator);
    }

    [Fact]
    public void SessionId_IsInjectable()
    {
        Assert.Equal("s0", McpPipeName.ComputeSuffix(0, false, @"C:\Data"));
        Assert.Equal("s42", McpPipeName.ComputeSuffix(42, false, @"C:\Data"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ComputeSuffix_RejectsEmptyDataDirectory(string? path) =>
        Assert.ThrowsAny<ArgumentException>(() => McpPipeName.ComputeSuffix(1, isPortableMode: true, path!));
}
