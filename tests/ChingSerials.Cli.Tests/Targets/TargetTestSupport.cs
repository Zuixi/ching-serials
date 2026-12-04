using ChingSerials.Core.Discovery;
using ChingSerials.Core.Storage;

namespace ChingSerials.Cli.Tests.Targets;

/// <summary>An <see cref="IStoragePaths"/> rooted in a throwaway temp directory (no Portable mode).</summary>
internal sealed class TempStoragePaths : IStoragePaths, IDisposable
{
    public TempStoragePaths()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), "ChingSerialsCliTests", Guid.NewGuid().ToString("N"));
        DataDirectory = Path.Combine(RootDirectory, "data");
        Directory.CreateDirectory(DataDirectory);

        SettingsFilePath = Path.Combine(DataDirectory, "settings.json");
        DeviceProfilesFilePath = Path.Combine(DataDirectory, "device-profiles.json");
        QuickCommandsFilePath = Path.Combine(DataDirectory, "quick-commands.json");
        AutoReplyRulesFilePath = Path.Combine(DataDirectory, "auto-reply-rules.json");
        SendHistoryFilePath = Path.Combine(DataDirectory, "send-history.json");
        SequencesFilePath = Path.Combine(DataDirectory, "sequences.json");
        ForwardRulesFilePath = Path.Combine(DataDirectory, "forward-rules.json");
        McpSettingsFilePath = Path.Combine(DataDirectory, "mcp.json");
        CapturesDirectory = Path.Combine(DataDirectory, "captures");
    }

    public string RootDirectory { get; }

    public bool IsPortableMode => false;

    public string DataDirectory { get; }

    public string SettingsFilePath { get; }

    public string DeviceProfilesFilePath { get; }

    public string QuickCommandsFilePath { get; }

    public string AutoReplyRulesFilePath { get; }

    public string SendHistoryFilePath { get; }

    public string SequencesFilePath { get; }

    public string ForwardRulesFilePath { get; }

    public string McpSettingsFilePath { get; }

    public string CapturesDirectory { get; }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort temp cleanup.
        }
    }
}

/// <summary>Builds realistic <see cref="PortDescriptor"/> values for resolver/config tests.</summary>
internal static class Ports
{
    public static PortDescriptor Usb(
        string portName,
        string vendorId,
        string productId,
        string serialNumber,
        string? friendlyName = null,
        string? description = null)
    {
        var instanceId = $@"USB\VID_{vendorId}&PID_{productId}\{serialNumber}";
        var (isUsb, identity) = DeviceIdentityParser.Parse(portName, instanceId);
        return Create(portName, friendlyName ?? $"USB Serial Device ({portName})", description, isUsb, identity);
    }

    public static PortDescriptor Virtual(
        string portName,
        string? friendlyName = null,
        string? description = null)
    {
        var (isUsb, identity) = DeviceIdentityParser.Parse(portName, null);
        return Create(portName, friendlyName ?? $"Virtual Port ({portName})", description, isUsb, identity);
    }

    private static PortDescriptor Create(
        string portName,
        string friendlyName,
        string? description,
        bool isUsb,
        DeviceIdentity identity) =>
        new(
            portName,
            friendlyName,
            DeviceIdentityParser.CleanDisplayName(friendlyName, portName, description),
            description,
            Manufacturer: null,
            DriverName: null,
            DeviceInstanceId: null,
            isUsb,
            identity);
}
