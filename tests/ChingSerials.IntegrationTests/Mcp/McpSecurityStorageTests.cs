using System.Security.AccessControl;
using System.Security.Principal;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using Xunit;

namespace ChingSerials.IntegrationTests.Mcp;

/// <summary>
/// Acceptance group 6: security &amp; DPAPI/ACL. The Bearer token must never appear as plaintext in
/// <c>mcp.json</c>, the file DACL must be current-user-only, and cross-instance updates must not lose
/// fields.
/// </summary>
public sealed class McpSecurityStorageTests
{
    [Fact]
    public async Task BearerToken_IsDpapiProtectedOnDisk_AndSurvivesAFreshStoreLoad()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.LoadAsync();

        var token = await store.RegenerateBearerTokenAsync();
        Assert.Equal(43, token.Length);
        Assert.Equal(token, store.GetBearerToken());

        var raw = await File.ReadAllTextAsync(paths.McpSettingsFilePath);
        Assert.DoesNotContain(token, raw, StringComparison.Ordinal);
        Assert.Contains("protectedBearerToken", raw, StringComparison.Ordinal);

        using var fresh = new McpSettingsStore(paths, new AtomicJsonStore());
        await fresh.LoadAsync();
        Assert.Equal(token, fresh.GetBearerToken());
        Assert.False(fresh.LastTokenDecryptFailed);
    }

    [Fact]
    public async Task McpJson_HasACurrentUserOnlyDacl_WithInheritanceDisabled()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.LoadAsync();
        await store.UpdateAsync(static settings => settings with { IsEnabled = true });

        var fileInfo = new FileInfo(paths.McpSettingsFilePath);
        var security = fileInfo.GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User ?? throw new InvalidOperationException("No current user SID.");
        var rules = security
            .GetAccessRules(includeExplicit: true, includeInherited: true, targetType: typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.NotEmpty(rules);
        Assert.All(rules, rule =>
        {
            Assert.Equal(currentUser, rule.IdentityReference);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        });
    }

    [Fact]
    public async Task ConcurrentUpdates_FromTwoStoreInstances_DoNotLoseFields()
    {
        using var paths = new TempStoragePaths();
        using var first = new McpSettingsStore(paths, new AtomicJsonStore());
        using var second = new McpSettingsStore(paths, new AtomicJsonStore());
        await first.LoadAsync();
        await second.LoadAsync();

        var updateA = first.UpdateAsync(static settings => settings with { MaxCallsPerSecond = 33 });
        var updateB = second.UpdateAsync(static settings => settings with { HttpPort = 12345 });
        await Task.WhenAll(updateA, updateB).WaitAsync(TimeSpan.FromSeconds(15));

        using var fresh = new McpSettingsStore(paths, new AtomicJsonStore());
        await fresh.LoadAsync();
        Assert.Equal(33, fresh.Current.MaxCallsPerSecond);
        Assert.Equal(12_345, fresh.Current.HttpPort);
        Assert.Equal(2, fresh.Current.Revision);
    }

    [Fact]
    public async Task UpdateAsync_RejectsACallbackThatMutatesRevision()
    {
        using var paths = new TempStoragePaths();
        using var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.LoadAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.UpdateAsync(static settings => settings with { Revision = settings.Revision + 10 }));
    }
}
