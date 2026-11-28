using Xunit;

namespace ChingSerials.IntegrationTests;

public sealed class IntegrationSmokeTests
{
    [Com0ComFact]
    public void VirtualPortPair_EnvironmentVariablesAreDistinct()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar);
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar);

        Assert.False(string.IsNullOrWhiteSpace(portA));
        Assert.False(string.IsNullOrWhiteSpace(portB));
        Assert.NotEqual(portA, portB, StringComparer.OrdinalIgnoreCase);
    }
}
