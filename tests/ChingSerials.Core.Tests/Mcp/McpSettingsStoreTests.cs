using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.Core.Tests.Mcp;

public sealed class McpSettingsStoreTests
{
    [Fact]
    public async Task LoadAsync_WhenFileMissing_ReturnsDefaultsAndNeverCreatesMcpJson()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());

        await store.LoadAsync();

        Assert.Equal(McpSettings.Default, store.Current);
        Assert.False(File.Exists(fixture.McpFilePath));
    }

    [Fact]
    public async Task McpCode_NeverReadsOrWritesSettingsJson()
    {
        using var fixture = new TempStorageFixture();
        Directory.CreateDirectory(fixture.DataDirectory);
        var settingsPath = Path.Combine(fixture.DataDirectory, "settings.json");
        await File.WriteAllTextAsync(settingsPath, "{\"sentinel\":true}");
        var before = await File.ReadAllBytesAsync(settingsPath);

        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();
        await store.UpdateAsync(static s => s with { IsEnabled = true });

        var after = await File.ReadAllBytesAsync(settingsPath);
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task UpdateAsync_IncrementsRevisionAndPersists()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        var updated = await store.UpdateAsync(static s => s with { IsEnabled = true, AllowWrite = true });

        Assert.Equal(1, updated.Revision);
        Assert.True(updated.IsEnabled);
        Assert.True(updated.AllowWrite);
        Assert.True(File.Exists(fixture.McpFilePath));

        using var reopened = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await reopened.LoadAsync();
        Assert.Equal(1, reopened.Current.Revision);
        Assert.True(reopened.Current.IsEnabled);
    }

    [Fact]
    public async Task UpdateAsync_CallbackThatChangesRevision_IsRejected()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.UpdateAsync(static s => s with { Revision = 99 }));

        Assert.Contains("Revision", ex.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.McpFilePath));
        Assert.Equal(0, store.Current.Revision);
    }

    [Fact]
    public async Task UpdateAsync_FromTwoStoreInstances_LosesNoUpdate()
    {
        using var fixture = new TempStorageFixture();
        var jsonStore = new AtomicJsonStore();
        using var storeA = new McpSettingsStore(fixture.Paths, jsonStore);
        using var storeB = new McpSettingsStore(fixture.Paths, jsonStore);
        await storeA.LoadAsync();
        await storeB.LoadAsync();

        async Task IncrementAsync(McpSettingsStore store)
        {
            for (var i = 0; i < 10; i++)
            {
                await store.UpdateAsync(static s => s with { HttpPort = s.HttpPort + 1 });
            }
        }

        await Task.WhenAll(IncrementAsync(storeA), IncrementAsync(storeB));

        using var reader = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await reader.LoadAsync();

        Assert.Equal(20, reader.Current.Revision);
        Assert.Equal(11228 + 20, reader.Current.HttpPort);
    }

    [Fact]
    public async Task StaleWholeRecordWrite_CannotRollBackRegeneratedToken()
    {
        using var fixture = new TempStorageFixture();
        using var storeA = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        using var storeB = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await storeA.LoadAsync();
        await storeB.LoadAsync();

        var staleSnapshot = storeA.Current;
        var token = await storeA.RegenerateBearerTokenAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => storeB.UpdateAsync(_ => staleSnapshot));

        using var reader = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await reader.LoadAsync();
        Assert.Equal(token, reader.GetBearerToken());
    }

    [Fact]
    public async Task BearerToken_RoundTripsThroughDpapiAndIsNotPlaintextOnDisk()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        var token = await store.RegenerateBearerTokenAsync();

        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        Assert.Equal(token, store.GetBearerToken());
        Assert.Equal(1, store.Current.Revision);

        var raw = await File.ReadAllTextAsync(fixture.McpFilePath);
        Assert.DoesNotContain(token, raw, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(raw);
        Assert.True(document.RootElement.TryGetProperty("data", out var data));
        Assert.False(string.IsNullOrWhiteSpace(
            data.GetProperty("protectedBearerToken").GetString()));

        using var reopened = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await reopened.LoadAsync();
        Assert.Equal(token, reopened.GetBearerToken());
        Assert.False(reopened.LastTokenDecryptFailed);
    }

    [Fact]
    public async Task UpdateAsync_PreservesProtectedBearerToken()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();
        var token = await store.RegenerateBearerTokenAsync();

        await store.UpdateAsync(static s => s with { IsEnabled = false });

        Assert.Equal(token, store.GetBearerToken());
    }

    [Fact]
    public async Task GetBearerToken_WhenProtectedTokenIsCorrupt_ReturnsNullAndFlags()
    {
        using var fixture = new TempStorageFixture();
        Directory.CreateDirectory(fixture.DataDirectory);
        await new AtomicJsonStore().WriteAsync(
            fixture.McpFilePath,
            new McpSettingsDocument(McpSettings.Default, "not-a-valid-dpapi-blob"));

        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        Assert.Null(store.GetBearerToken());
        Assert.True(store.LastTokenDecryptFailed);
    }

    [Fact]
    public async Task GetBearerToken_WhenAbsent_ReturnsNull()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        Assert.Null(store.GetBearerToken());
        Assert.False(store.LastTokenDecryptFailed);
    }

    [Fact]
    public async Task UpdateAsync_SanitizesClampedValuesBeforePersisting()
    {
        using var fixture = new TempStorageFixture();
        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        var updated = await store.UpdateAsync(static s => s with
        {
            HttpPort = 80,
            MaxCallsPerSecond = 1_000,
            MaxConcurrentWaits = 2,
            MaxConcurrentWaitsPerTab = 9,
            DefaultMaxReadBytes = 1,
            MaxSendPayloadBytes = 1,
            MaxCaptureMegabytes = 1,
        });

        Assert.Equal(11228, updated.HttpPort);
        Assert.Equal(100, updated.MaxCallsPerSecond);
        Assert.Equal(2, updated.MaxConcurrentWaits);
        Assert.Equal(2, updated.MaxConcurrentWaitsPerTab);
        Assert.Equal(1024, updated.DefaultMaxReadBytes);
        Assert.Equal(256, updated.MaxSendPayloadBytes);
        Assert.Equal(16, updated.MaxCaptureMegabytes);
    }

    [Fact]
    public async Task Dispose_WhileAnOperationHoldsTheIoLock_NeverThrowsAndTheOperationCompletes()
    {
        using var fixture = new TempStorageFixture();
        var jsonStore = new GateableJsonStore();
        var store = new McpSettingsStore(fixture.Paths, jsonStore);

        var load = store.LoadAsync();
        await jsonStore.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Dispose must not dispose the semaphore under the in-flight LoadAsync; it waits briefly.
        var dispose = Task.Run(store.Dispose);
        await Task.Delay(50);

        jsonStore.Release();
        await load.WaitAsync(TimeSpan.FromSeconds(5));
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));

        // Once disposed, later callers fail fast with ObjectDisposedException rather than hanging.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => store.LoadAsync());
    }

    [Fact]
    public void Sanitize_NormalizesInvalidEnumsAndGlobalWaitBound()
    {
        var sanitized = McpSettingsStore.Sanitize(McpSettings.Default with
        {
            HttpPort = 70_000,
            Scope = (McpAccessScope)9,
            OutputMode = (McpOutputMode)9,
            HttpBindMode = (McpHttpBindMode)9,
            MaxConcurrentWaits = 999,
            MaxConcurrentWaitsPerTab = 99,
            Revision = -5,
        });

        Assert.Equal(11228, sanitized.HttpPort);
        Assert.Equal(McpAccessScope.PerTab, sanitized.Scope);
        Assert.Equal(McpOutputMode.Full, sanitized.OutputMode);
        Assert.Equal(McpHttpBindMode.Loopback, sanitized.HttpBindMode);
        Assert.Equal(64, sanitized.MaxConcurrentWaits);
        Assert.Equal(16, sanitized.MaxConcurrentWaitsPerTab);
        Assert.Equal(0, sanitized.Revision);
    }

    [Fact]
    public async Task UpdateAsync_PersistsHttpBindModeAndDefaultsToLoopback()
    {
        using var fixture = new TempStorageFixture();
        using var writer = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        Assert.Equal(McpHttpBindMode.Loopback, writer.Current.HttpBindMode);

        var updated = await writer.UpdateAsync(static s => s with { HttpBindMode = McpHttpBindMode.Lan });
        Assert.Equal(McpHttpBindMode.Lan, updated.HttpBindMode);

        using var reader = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await reader.LoadAsync();
        Assert.Equal(McpHttpBindMode.Lan, reader.Current.HttpBindMode);
    }

    [Fact]
    public async Task LoadAsync_LegacyMcpJsonWithoutHttpBindMode_DefaultsToLoopbackAndPreservesFields()
    {
        using var fixture = new TempStorageFixture();
        const string legacyJson = """
            {
              "schemaVersion": 1,
              "data": {
                "settings": {
                  "isEnabled": true,
                  "enableHttpTransport": true,
                  "httpPort": 12345,
                  "allowWrite": true,
                  "revision": 7
                },
                "protectedBearerToken": null
              }
            }
            """;
        Directory.CreateDirectory(Path.GetDirectoryName(fixture.Paths.McpSettingsFilePath)!);
        await File.WriteAllTextAsync(fixture.Paths.McpSettingsFilePath, legacyJson);

        using var store = new McpSettingsStore(fixture.Paths, new AtomicJsonStore());
        await store.LoadAsync();

        Assert.True(store.Current.IsEnabled);
        Assert.True(store.Current.EnableHttpTransport);
        Assert.Equal(12345, store.Current.HttpPort);
        Assert.True(store.Current.AllowWrite);
        Assert.Equal(7, store.Current.Revision);
        Assert.Equal(McpHttpBindMode.Loopback, store.Current.HttpBindMode);
    }

    [Theory]
    [InlineData(@"\\server\share\ChingSerials", true)]
    [InlineData("//server/share/ChingSerials", true)]
    [InlineData(@"\\?\UNC\server\share", true)]
    [InlineData(@"C:\Users\test\AppData", false)]
    [InlineData("data", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsUncOrRemotePath_ClassifiesPaths(string? path, bool expected) =>
        Assert.Equal(expected, McpFileSecurity.IsUncOrRemotePath(path));

    [Fact]
    public void ApplyCurrentUserOnlyDacl_ProtectsTheFileForTheCurrentUser()
    {
        using var fixture = new TempStorageFixture();
        Directory.CreateDirectory(fixture.DataDirectory);
        var filePath = Path.Combine(fixture.DataDirectory, "acl-target.json");
        File.WriteAllText(filePath, "{}");

        McpFileSecurity.ApplyCurrentUserOnlyDacl(filePath);

        var security = new FileInfo(filePath).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        using var identity = WindowsIdentity.GetCurrent();
        Assert.Equal(identity.User, (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier)));
        Assert.True(security.AreAccessRulesProtected);
    }

    /// <summary>Blocks the first read until released so a concurrent Dispose can be exercised.</summary>
    private sealed class GateableJsonStore : IAtomicJsonStore
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<T> ReadOrDefaultAsync<T>(
            string filePath,
            Func<T> defaultFactory,
            CancellationToken ct = default)
        {
            ReadStarted.TrySetResult();
            await _gate.Task.WaitAsync(ct);
            return defaultFactory();
        }

        public Task WriteAsync<T>(string filePath, T value, CancellationToken ct = default) =>
            Task.CompletedTask;

        public void Release() => _gate.TrySetResult();
    }
}
