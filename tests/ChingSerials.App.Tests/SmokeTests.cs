using Xunit;

namespace ChingSerials.App.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void AppAssemblyLoadsWithoutWinUiActivation() =>
        Assert.NotNull(typeof(ChingSerials.App.Mcp.McpRuntimeStatus));
}
