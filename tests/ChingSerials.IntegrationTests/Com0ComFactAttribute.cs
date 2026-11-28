using Xunit;

namespace ChingSerials.IntegrationTests;

public sealed class Com0ComFactAttribute : FactAttribute
{
    public const string PortAEnvVar = "CHINGSERIALS_TEST_PORT_A";
    public const string PortBEnvVar = "CHINGSERIALS_TEST_PORT_B";

    public Com0ComFactAttribute()
    {
        var portA = Environment.GetEnvironmentVariable(PortAEnvVar);
        var portB = Environment.GetEnvironmentVariable(PortBEnvVar);

        if (string.IsNullOrWhiteSpace(portA) || string.IsNullOrWhiteSpace(portB))
        {
            Skip = $"Skipped because {PortAEnvVar} and {PortBEnvVar} environment variables are not configured.";
        }
    }
}
