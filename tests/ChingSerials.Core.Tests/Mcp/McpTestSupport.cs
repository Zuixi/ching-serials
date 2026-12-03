using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;

namespace ChingSerials.Core.Tests.Mcp;

/// <summary>Creates a unique on-disk storage root for a test and deletes it afterwards.</summary>
internal sealed class TempStorageFixture : IDisposable
{
    public TempStorageFixture()
    {
        Root = Path.Combine(Path.GetTempPath(), "ChingSerialsTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
        Paths = new StoragePaths(Root, Root);
    }

    public string Root { get; }

    public StoragePaths Paths { get; }

    public string DataDirectory => Paths.DataDirectory;

    public string McpFilePath => Path.Combine(DataDirectory, "mcp.json");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the temporary test directory.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of the temporary test directory.
        }
    }
}

internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _utcNow = start;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow += delta;
}

internal sealed class FakeAuthorizationContext : IMcpAuthorizationContext
{
    private readonly Dictionary<Guid, McpTabAuthorizationSnapshot> _tabs = new();

    public void Add(McpTabAuthorizationSnapshot tab) => _tabs[tab.TabId] = tab;

    public McpTabAuthorizationSnapshot? TryGetTab(Guid tabId) =>
        _tabs.TryGetValue(tabId, out var tab) ? tab : null;

    public IReadOnlyList<McpTabAuthorizationSnapshot> GetOpenTabs() => _tabs.Values.ToArray();
}

internal sealed class FakeRuntimeState : IMcpRuntimeState
{
    public McpSettings CurrentSettings { get; set; } = McpSettings.Default;

    public McpPolicyProfile Profile { get; set; } = new(
        BypassMasterSettingsSwitch: false,
        EffectiveScope: McpAccessScope.PerTab,
        AllowRead: true,
        AllowWrite: false,
        AllowHardwareControl: false,
        AllowCapture: false);

    public bool IsEmergencyPaused { get; set; }

    public event EventHandler? PolicyOrPauseChanged;

    public McpPolicyProfile GetEffectiveProfile() => Profile;

    public void RaisePolicyOrPauseChanged() => PolicyOrPauseChanged?.Invoke(this, EventArgs.Empty);
}

internal sealed class FakeMcpSettingsStore : IMcpSettingsStore
{
    public McpSettings Current { get; private set; } = McpSettings.Default;

    public bool LastTokenDecryptFailed { get; set; }

    public bool ThrowOnUpdate { get; set; }

    public bool UpdateCalled { get; private set; }

    public McpSettings? LastPersisted { get; private set; }

    public event EventHandler<McpSettings>? Changed;

    public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task<McpSettings> UpdateAsync(
        Func<McpSettings, McpSettings> update,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        UpdateCalled = true;

        if (ThrowOnUpdate)
        {
            return Task.FromException<McpSettings>(
                new StorageException(StorageErrorKind.IoFailure, "Simulated mcp.json persist failure."));
        }

        var next = update(Current);
        Current = next;
        LastPersisted = next;
        Changed?.Invoke(this, next);
        return Task.FromResult(next);
    }

    public string? GetBearerToken() => null;

    public Task<string> RegenerateBearerTokenAsync(CancellationToken ct = default) =>
        Task.FromResult("test-token");
}
