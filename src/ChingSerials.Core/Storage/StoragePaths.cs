namespace ChingSerials.Core.Storage;

public sealed class StoragePaths : IStoragePaths
{
    private const string AppFolderName = "ChingSerials";
    private const string PortableDataFolderName = "data";
    private const string PortableMarkerTxt = "portable.txt";
    private const string PortableMarkerNoExt = "portable";

    public StoragePaths()
        : this(
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            WindowsPackageIdentity.Current.PackageFamilyName)
    {
    }

    public StoragePaths(string baseDirectory, string localAppDataDirectory)
        : this(baseDirectory, localAppDataDirectory, packageFamilyName: null)
    {
    }

    public StoragePaths(string baseDirectory, string localAppDataDirectory, string? packageFamilyName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var isPackaged = !string.IsNullOrWhiteSpace(packageFamilyName);
        var hasPortableTxt = !isPackaged && File.Exists(Path.Combine(baseDirectory, PortableMarkerTxt));
        var hasPortableFile = !isPackaged && File.Exists(Path.Combine(baseDirectory, PortableMarkerNoExt));
        IsPortableMode = hasPortableTxt || hasPortableFile;

        if (IsPortableMode)
        {
            DataDirectory = Path.Combine(baseDirectory, PortableDataFolderName);
        }
        else
        {
            var root = string.IsNullOrWhiteSpace(localAppDataDirectory)
                ? Path.Combine(baseDirectory, PortableDataFolderName)
                : WindowsPackageIdentity.ResolvePhysicalLocalAppDataPath(
                    localAppDataDirectory,
                    AppFolderName,
                    packageFamilyName);
            DataDirectory = root;
        }

        SettingsFilePath = Path.Combine(DataDirectory, "settings.json");
        DeviceProfilesFilePath = Path.Combine(DataDirectory, "device-profiles.json");
        QuickCommandsFilePath = Path.Combine(DataDirectory, "quick-commands.json");
        AutoReplyRulesFilePath = Path.Combine(DataDirectory, "auto-reply-rules.json");
        SendHistoryFilePath = Path.Combine(DataDirectory, "send-history.json");
        SequencesFilePath = Path.Combine(DataDirectory, "sequences.json");
        ForwardRulesFilePath = Path.Combine(DataDirectory, "forward-rules.json");
        McpSettingsFilePath = Path.Combine(DataDirectory, "mcp.json");
        CapturesDirectory = Path.Combine(DataDirectory, "captures");
        UpdateStateFilePath = Path.Combine(DataDirectory, "update-state.json");
        ModbusConfigFilePath = Path.Combine(DataDirectory, "modbus-config.json");
    }

    public bool IsPortableMode { get; }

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

    public string UpdateStateFilePath { get; }

    public string ModbusConfigFilePath { get; }
}
