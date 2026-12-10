using ChingSerials.App.Blocks.BusMonitorBar;
using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Mcp;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core.Discovery;
using ChingSerials.Core.Mcp;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace ChingSerials.App.Tests;

/// <summary>
/// Issue #8 toolbar MCP toggle affordance and state machine: the per-tab toggle disables cleanly
/// with a helpful tooltip when no port (or bus pair) is selected, toggles cleanly with
/// state-specific tooltips, and allows revoking an existing grant even after the port unplugs.
/// </summary>
public sealed class McpBadgeViewModelTests
{
    [Fact]
    public async Task ConnectionBar_McpBadge_TracksPortSelectionAuthorizationAndScope()
    {
        await using var env = new TestEnvironment();
        env.Discovery.SetPorts();
        await using var workspace = env.CreateSerialWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = CreateHostManager(env, hub);
        await hostManager.StartAsync();

        using var vm = new ConnectionBarViewModel(
            workspace,
            env.Discovery,
            env.Leases,
            env.ProfileStore,
            env.SettingsStore,
            CreateSettingsWindowService(),
            env.Localization,
            new WinUiDispatcher(),
            env.Messenger,
            env.McpSettings,
            hostManager);

        // Master switch off: both PerTab and AllPorts indicators stay hidden.
        Assert.False(vm.IsMcpPerTabBadgeVisible);
        Assert.False(vm.IsMcpAllBadgeVisible);

        // Enable MCP (PerTab) with no port selected: visible, disabled, explains why.
        await env.McpSettings.UpdateAsync(s => s with { IsEnabled = true, Scope = McpAccessScope.PerTab });
        Assert.True(vm.IsMcpPerTabBadgeVisible);
        Assert.False(vm.IsMcpAllBadgeVisible);
        Assert.False(vm.IsMcpAuthorized);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_NoPortTooltip", vm.McpBadgeTooltip);

        // A port arrives and auto-selects: toggle becomes interactive with the off-state tooltip.
        env.Discovery.SetPorts(env.DemoPort);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);
        Assert.False(vm.IsMcpAuthorized);
        Assert.Equal("McpBadge_PerTabTooltip", vm.McpBadgeTooltip);

        // Toggle on: authorizes tab bound to the port fingerprint and switches tooltip + green LED.
        vm.ToggleMcpBadgeCommand.Execute(null);
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);
        Assert.True(vm.IsMcpPerTabLedActive);
        Assert.False(vm.IsMcpPerTabLedPaused);
        Assert.False(vm.IsMcpPerTabLedInactive);
        Assert.Equal(env.DemoPort.Identity.Fingerprint, workspace.AuthorizedDeviceFingerprint);
        Assert.Equal("McpBadge_PerTabAuthorizedTooltip", vm.McpBadgeTooltip);

        // Emergency pause shifts the active LED to paused (caution) and explains pause in tooltip.
        await hostManager.TriggerEmergencyPauseAsync();
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpPaused);
        Assert.False(vm.IsMcpPerTabLedActive);
        Assert.True(vm.IsMcpPerTabLedPaused);
        Assert.Equal("McpBadge_PerTabPausedTooltip", vm.McpBadgeTooltip);

        // Switching to AllPorts while paused shows the paused AllPorts LED & tooltip.
        await env.McpSettings.UpdateAsync(s => s with { Scope = McpAccessScope.AllPorts });
        Assert.False(vm.IsMcpPerTabBadgeVisible);
        Assert.True(vm.IsMcpAllBadgeVisible);
        Assert.False(vm.IsMcpAllLedActive);
        Assert.True(vm.IsMcpAllLedPaused);
        Assert.Equal("McpBadge_AllPortsPausedTooltip", vm.McpBadgeTooltip);

        // Resuming restores the active AllPorts LED & tooltip, then back to PerTab.
        await hostManager.ResumeAsync();
        Assert.False(vm.IsMcpPaused);
        Assert.True(vm.IsMcpAllLedActive);
        Assert.False(vm.IsMcpAllLedPaused);
        Assert.Equal("McpBadge_AllPortsTooltip", vm.McpBadgeTooltip);

        await env.McpSettings.UpdateAsync(s => s with { Scope = McpAccessScope.PerTab });
        Assert.True(vm.IsMcpPerTabLedActive);

        // Port unplugs while authorized: user can still click to revoke.
        env.Discovery.SetPorts();
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);

        vm.ToggleMcpBadgeCommand.Execute(null);
        Assert.False(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpPerTabLedInactive);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_NoPortTooltip", vm.McpBadgeTooltip);
    }

    [Fact]
    public async Task BusMonitorBar_McpBadge_RequiresTwoDistinctPorts_AndUpdatesTooltip()
    {
        await using var env = new TestEnvironment();
        var portA = CreateBusPort(env, "COM21", "usb:bus-a");
        var portB = CreateBusPort(env, "COM22", "usb:bus-b");
        env.Discovery.SetPorts(portA);
        await using var workspace = env.CreateBusMonitorWorkspace();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = CreateHostManager(env, hub);
        await hostManager.StartAsync();

        using var vm = new BusMonitorBarViewModel(
            workspace,
            env.Discovery,
            env.Leases,
            CreateSettingsWindowService(),
            env.Localization,
            new WinUiDispatcher(),
            env.Messenger,
            env.McpSettings,
            hostManager);

        // Single port only: Channel B has no distinct port, so per-tab grant is disabled with guidance.
        await env.McpSettings.UpdateAsync(s => s with { IsEnabled = true, Scope = McpAccessScope.PerTab });
        Assert.True(vm.IsMcpPerTabBadgeVisible);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_BusNoPortsTooltip", vm.McpBadgeTooltip);

        // Second port arrives: both channels select distinct ports and badge enables.
        env.Discovery.SetPorts(portA, portB);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);
        Assert.False(vm.IsMcpAuthorized);
        Assert.Equal("McpBadge_BusPerTabTooltip", vm.McpBadgeTooltip);

        // Picking the same port on both channels triggers conflict and disables badge.
        vm.SelectedPortBItem = vm.PortBOptions.First(o => o.Descriptor.PortName == portA.PortName);
        Assert.True(vm.HasPortConflict);
        Assert.False(vm.IsMcpBadgeInteractionEnabled);
        Assert.Equal("McpBadge_BusNoPortsTooltip", vm.McpBadgeTooltip);

        // Restore distinct port B and toggle on.
        vm.SelectedPortBItem = vm.PortBOptions.First(o => o.Descriptor.PortName == portB.PortName);
        Assert.False(vm.HasPortConflict);
        Assert.True(vm.IsMcpBadgeInteractionEnabled);

        vm.ToggleMcpBadgeCommand.Execute(null);
        Assert.True(vm.IsMcpAuthorized);
        Assert.True(vm.IsMcpPerTabLedActive);
        Assert.Equal("usb:bus-a|usb:bus-b", workspace.AuthorizedDeviceFingerprint);
        Assert.Equal("McpBadge_BusPerTabAuthorizedTooltip", vm.McpBadgeTooltip);

        await hostManager.TriggerEmergencyPauseAsync();
        Assert.True(vm.IsMcpPerTabLedPaused);
        Assert.False(vm.IsMcpPerTabLedActive);
        Assert.Equal("McpBadge_BusPerTabPausedTooltip", vm.McpBadgeTooltip);
    }

    [Fact]
    public async Task AiMcpSettingsViewModel_ToggleTokenRevealCommand_TogglesMasking()
    {
        await using var env = new TestEnvironment();
        using var hub = new McpResourceSubscriptionHub();
        await using var hostManager = CreateHostManager(env, hub);
        using var lanProvider = new StubLanAddressProvider("192.168.50.10");
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new StubTabShellCoordinator(),
            lanProvider);

        Assert.False(vm.IsTokenRevealed);
        vm.ToggleTokenRevealCommand.Execute(null);
        Assert.True(vm.IsTokenRevealed);
        vm.ToggleTokenRevealCommand.Execute(null);
        Assert.False(vm.IsTokenRevealed);
    }

    [Fact]
    public async Task AiMcpSettingsViewModel_BindModeCommands_RequireConfirmationUseCachedLanHostAndRespectHttpToggle()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.SetBearerToken("secret-token-123456");
        using var hub = new McpResourceSubscriptionHub();
        using var lanProvider = new StubLanAddressProvider("192.168.50.10");
        await using var hostManager = CreateHostManager(env, hub);
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new StubTabShellCoordinator(),
            lanProvider);
        vm.OnViewOpened();

        // While EnableHttpTransport is false, template stays loopback and monitoring stays off.
        Assert.Equal(McpHttpBindMode.Loopback, vm.HttpBindMode);
        Assert.False(vm.IsLanHttpActive);
        Assert.False(lanProvider.IsMonitoring);
        Assert.Contains("http://127.0.0.1:11228/mcp", vm.HttpTemplate, StringComparison.Ordinal);

        vm.EnableHttpTransport = true;

        // Fail-closed: with no confirmation delegate wired, switching to LAN must be denied.
        vm.ConfirmLanExposureAsync = null;
        await vm.SelectLanBindModeCommand.ExecuteAsync(null);
        Assert.Equal(McpHttpBindMode.Loopback, vm.HttpBindMode);
        Assert.Equal(McpHttpBindMode.Loopback, env.McpSettings.Current.HttpBindMode);

        // Declining confirmation keeps Loopback and never persists Lan.
        var confirmCalls = 0;
        vm.ConfirmLanExposureAsync = () =>
        {
            confirmCalls++;
            return Task.FromResult(false);
        };
        await vm.SelectLanBindModeCommand.ExecuteAsync(null);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(McpHttpBindMode.Loopback, vm.HttpBindMode);
        Assert.Equal(McpHttpBindMode.Loopback, env.McpSettings.Current.HttpBindMode);
        Assert.Contains("http://127.0.0.1:11228/mcp", vm.HttpTemplate, StringComparison.Ordinal);

        // Accepting confirmation persists Lan and updates both displayed and copyable templates identically.
        vm.ConfirmLanExposureAsync = () =>
        {
            confirmCalls++;
            return Task.FromResult(true);
        };
        await vm.SelectLanBindModeCommand.ExecuteAsync(null);
        Assert.Equal(2, confirmCalls);
        Assert.Equal(McpHttpBindMode.Lan, vm.HttpBindMode);
        Assert.True(vm.IsLanBindMode);
        Assert.True(vm.IsLanHttpActive);
        Assert.True(lanProvider.IsMonitoring);
        Assert.True(lanProvider.RefreshRequests >= 1);
        Assert.Contains("http://192.168.50.10:11228/mcp", vm.HttpTemplate, StringComparison.Ordinal);
        Assert.Contains("http://192.168.50.10:11228/mcp", vm.GetCopyableHttpTemplate(), StringComparison.Ordinal);
        Assert.Contains("Bearer secret-token-123456", vm.GetCopyableHttpTemplate(), StringComparison.Ordinal);

        // Background NIC change updates the template without blocking.
        lanProvider.SetHost("10.0.0.25");
        Assert.Contains("http://10.0.0.25:11228/mcp", vm.HttpTemplate, StringComparison.Ordinal);
        Assert.Contains("http://10.0.0.25:11228/mcp", vm.GetCopyableHttpTemplate(), StringComparison.Ordinal);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (env.McpSettings.Current.HttpBindMode != McpHttpBindMode.Lan && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(McpHttpBindMode.Lan, env.McpSettings.Current.HttpBindMode);

        // Disabling HTTP auto-reverts HttpBindMode back to Loopback, stops monitoring, and resets template.
        vm.EnableHttpTransport = false;
        Assert.False(vm.IsLanHttpActive);
        Assert.False(lanProvider.IsMonitoring);
        Assert.Equal(McpHttpBindMode.Loopback, vm.HttpBindMode);
        Assert.True(vm.IsLoopbackBindMode);
        Assert.Contains("http://127.0.0.1:11228/mcp", vm.HttpTemplate, StringComparison.Ordinal);

        var disableDeadline = DateTime.UtcNow.AddSeconds(3);
        while ((env.McpSettings.Current.EnableHttpTransport || env.McpSettings.Current.HttpBindMode != McpHttpBindMode.Loopback)
            && DateTime.UtcNow < disableDeadline)
        {
            await Task.Delay(25);
        }

        Assert.False(env.McpSettings.Current.EnableHttpTransport);
        Assert.Equal(McpHttpBindMode.Loopback, env.McpSettings.Current.HttpBindMode);

        // If Lan + HTTP-disabled is later loaded externally (e.g. edited mcp.json), re-enabling HTTP
        // must still prompt confirmation: declining reverts EnableHttpTransport to false without persisting.
        await env.McpSettings.UpdateAsync(static s => s with
        {
            EnableHttpTransport = false,
            HttpBindMode = McpHttpBindMode.Lan,
        });
        vm.ConfirmLanExposureAsync = () =>
        {
            confirmCalls++;
            return Task.FromResult(false);
        };
        vm.EnableHttpTransport = true;
        var revertDeadline = DateTime.UtcNow.AddSeconds(3);
        while (vm.EnableHttpTransport && DateTime.UtcNow < revertDeadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(3, confirmCalls);
        Assert.False(vm.EnableHttpTransport);
        Assert.False(env.McpSettings.Current.EnableHttpTransport);

        // Approving re-enable persists EnableHttpTransport = true with LAN host active.
        vm.ConfirmLanExposureAsync = () =>
        {
            confirmCalls++;
            return Task.FromResult(true);
        };
        vm.EnableHttpTransport = true;
        var reenableDeadline = DateTime.UtcNow.AddSeconds(3);
        while (!env.McpSettings.Current.EnableHttpTransport && DateTime.UtcNow < reenableDeadline)
        {
            await Task.Delay(25);
        }

        Assert.Equal(4, confirmCalls);
        Assert.True(vm.EnableHttpTransport);
        Assert.True(env.McpSettings.Current.EnableHttpTransport);
        Assert.True(vm.IsLanHttpActive);

        vm.SelectLoopbackBindModeCommand.Execute(null);
        Assert.Equal(McpHttpBindMode.Loopback, vm.HttpBindMode);
        Assert.True(vm.IsLoopbackBindMode);
        Assert.False(lanProvider.IsMonitoring);
    }

    [Fact]
    public async Task AiMcpSettingsViewModel_ExternalSettingsChangeDuringLanConfirmation_DoesNotDesyncOnCancel()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = false,
            HttpBindMode = McpHttpBindMode.Lan,
        });

        using var hub = new McpResourceSubscriptionHub();
        using var lanProvider = new StubLanAddressProvider("192.168.50.10");
        await using var hostManager = CreateHostManager(env, hub);
        using var vm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new StubTabShellCoordinator(),
            lanProvider);
        vm.OnViewOpened();
        Assert.False(lanProvider.IsMonitoring);

        var confirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.ConfirmLanExposureAsync = () => confirmGate.Task;

        // Flip HTTP on while Lan is persisted: details stay hidden until user confirms, and LAN IP pre-warms.
        vm.EnableHttpTransport = true;
        Assert.True(vm.IsConfirmingLanExposure);
        Assert.False(vm.IsHttpDetailsVisible);
        Assert.False(vm.IsLanHttpActive);
        Assert.True(lanProvider.RefreshRequests >= 1);

        // Simulate another window enabling HTTP in mcp.json while the confirmation modal is still open.
        await env.McpSettings.UpdateAsync(static s => s with { EnableHttpTransport = true });
        Assert.True(vm.IsConfirmingLanExposure);

        // Cancelling the dialog must re-sync from store rather than forcing EnableHttpTransport = false.
        confirmGate.TrySetResult(false);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (vm.IsConfirmingLanExposure && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.False(vm.IsConfirmingLanExposure);
        Assert.True(vm.EnableHttpTransport);
        Assert.True(vm.IsHttpDetailsVisible);
        Assert.True(lanProvider.IsMonitoring);

        vm.OnViewClosed();
        Assert.False(lanProvider.IsMonitoring);
    }

    [Fact]
    public async Task SystemLanAddressProvider_CoalescesConcurrentRefreshesRecoversFromExceptionsAndStopsOnDispose()
    {
        var activeDetections = 0;
        var maxConcurrentDetections = 0;
        var callCount = 0;
        var currentHost = "192.168.10.1";
        var throwOnNext = false;
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedEvents = new System.Collections.Concurrent.ConcurrentQueue<string>();

        using var provider = new SystemLanAddressProvider(
            () =>
            {
                var active = Interlocked.Increment(ref activeDetections);
                if (active > maxConcurrentDetections)
                {
                    maxConcurrentDetections = active;
                }

                try
                {
                    var call = Interlocked.Increment(ref callCount);
                    if (call == 1)
                    {
                        firstEntered.TrySetResult();
                        releaseFirst.Task.GetAwaiter().GetResult();
                    }

                    if (Volatile.Read(ref throwOnNext))
                    {
                        Volatile.Write(ref throwOnNext, false);
                        throw new InvalidOperationException("Simulated adapter failure");
                    }

                    return Volatile.Read(ref currentHost);
                }
                finally
                {
                    Interlocked.Decrement(ref activeDetections);
                }
            },
            allowNetworkChangeSubscription: false);

        // A throwing subscriber must not break the refresh loop.
        provider.LanHostChanged += (_, host) =>
        {
            observedEvents.Enqueue(host);
            throw new InvalidOperationException("Simulated subscriber failure");
        };

        // Zero side effects on construction: monitoring is off and no scan ran until StartMonitoring.
        Assert.False(provider.IsMonitoring);
        Assert.Equal(0, Volatile.Read(ref callCount));

        // Transitioning into monitoring automatically enqueues an initial refresh.
        provider.StartMonitoring();
        Assert.True(provider.IsMonitoring);
        await firstEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Fire burst of concurrent refresh requests while the first detection is paused.
        for (var i = 0; i < 8; i++)
        {
            provider.RequestRefresh();
        }

        provider.StopMonitoring();
        Assert.False(provider.IsMonitoring);
        provider.StartMonitoring();
        Assert.True(provider.IsMonitoring);

        releaseFirst.TrySetResult();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (observedEvents.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal("192.168.10.1", provider.CachedLanHost);
        Assert.Equal(1, maxConcurrentDetections);
        // Unchanged result across coalesced refreshes must emit LanHostChanged only once.
        Assert.Single(observedEvents);

        // An unexpected exception must not kill the loop; a subsequent refresh must still resolve.
        Volatile.Write(ref throwOnNext, true);
        provider.RequestRefresh();
        await Task.Delay(100);

        Volatile.Write(ref currentHost, "10.0.5.7");
        provider.RequestRefresh();
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (observedEvents.Count < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal("10.0.5.7", provider.CachedLanHost);
        Assert.Equal(2, observedEvents.Count);

        // Dispose is idempotent, stops monitoring, and suppresses further refreshes.
        provider.Dispose();
        provider.Dispose();
        Assert.False(provider.IsMonitoring);
        var countAtDispose = Volatile.Read(ref callCount);
        Volatile.Write(ref currentHost, "172.16.0.9");
        provider.RequestRefresh();
        await Task.Delay(100);
        Assert.Equal(countAtDispose, Volatile.Read(ref callCount));
        Assert.Equal("10.0.5.7", provider.CachedLanHost);
    }

    [Fact]
    public async Task StatusStripAndSettings_DistinguishLoopbackAndLanHttpRunningStatus()
    {
        await using var env = new TestEnvironment();
        env.McpSettings.SetBearerToken("secret-token-123456");
        env.McpSettings.Set(McpSettings.Default with
        {
            IsEnabled = true,
            EnableHttpTransport = true,
            HttpPort = 11228,
            HttpBindMode = McpHttpBindMode.Loopback,
        });

        using var hub = new McpResourceSubscriptionHub();
        var stubHttpHost = new StubRunningHttpHost();
        await using var hostManager = new McpHostManager(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => stubHttpHost);
        await hostManager.StartAsync();

        using var lanProvider = new StubLanAddressProvider("192.168.1.99");
        using var settingsVm = new AiMcpSettingsViewModel(
            env.McpSettings,
            hostManager,
            new McpAuditLog(),
            env.Paths,
            env.Localization,
            new WinUiDispatcher(),
            new StubTabShellCoordinator(),
            lanProvider);
        settingsVm.OnViewOpened();

        await using var workspace = env.CreateSerialWorkspace();
        using var statusVm = new ChingSerials.App.Blocks.StatusStrip.StatusStripViewModel(
            workspace,
            new StubFrameExporter(),
            env.Paths,
            env.Localization,
            new StubDialogService(),
            new WinUiDispatcher(),
            new WeakReferenceMessenger(),
            env.McpSettings,
            hostManager,
            new StubMcpSettingsNavigator());

        Assert.Equal("McpSettings_HttpRunningFormat", settingsVm.HttpStatusText);
        Assert.Equal("McpStatus_PortFormat", statusVm.McpStatusText);
        Assert.Equal("McpSettings_HttpRunningFormat", statusVm.McpStatusTooltip);

        await env.McpSettings.UpdateAsync(static s => s with { HttpBindMode = McpHttpBindMode.Lan });
        await hostManager.ApplyAsync();

        Assert.Equal("McpSettings_HttpRunningLanFormat", settingsVm.HttpStatusText);
        Assert.Equal("McpStatus_LanPortFormat", statusVm.McpStatusText);
        Assert.Equal("McpSettings_HttpRunningLanFormat", statusVm.McpStatusTooltip);
    }

    private sealed class StubLanAddressProvider(string initialHost) : ILanAddressProvider
    {
        public string CachedLanHost { get; private set; } = initialHost;

        public int RefreshRequests { get; private set; }

        public bool IsMonitoring { get; private set; }

        public event EventHandler<string>? LanHostChanged;

        public void StartMonitoring() => IsMonitoring = true;

        public void StopMonitoring() => IsMonitoring = false;

        public void RequestRefresh() => RefreshRequests++;

        public void SetHost(string host)
        {
            CachedLanHost = host;
            LanHostChanged?.Invoke(this, host);
        }

        public void Dispose()
        {
        }
    }

    private sealed class StubRunningHttpHost : IMcpHttpHost
    {
        public bool IsRunning { get; private set; }

        public int? BoundPort { get; private set; }

        public McpHttpBindMode? BoundBindMode { get; private set; }

        public string? LastError => null;

        public Task StartAsync(
            int port,
            string bearerToken,
            McpHttpBindMode bindMode = McpHttpBindMode.Loopback,
            CancellationToken ct = default)
        {
            IsRunning = true;
            BoundPort = port;
            BoundBindMode = bindMode;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken ct = default)
        {
            IsRunning = false;
            BoundPort = null;
            BoundBindMode = null;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubFrameExporter : ChingSerials.Core.Storage.IFrameExporter
    {
        public Task ExportAsync(
            IEnumerable<ChingSerials.Core.DataFrame> frames,
            string filePath,
            ChingSerials.Core.Storage.ExportOptions options,
            CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubDialogService : IDialogService
    {
        public void AttachWindow(Microsoft.UI.Xaml.Window window)
        {
        }

        public Task<string?> PickSaveFileAsync(
            string suggestedFileName,
            IReadOnlyDictionary<string, IList<string>> fileTypeChoices) =>
            Task.FromResult<string?>(null);

        public Task<string?> PickOpenFileAsync(IReadOnlyList<string> fileTypeFilters) =>
            Task.FromResult<string?>(null);

        public Task<Microsoft.UI.Xaml.Controls.ContentDialogResult> ShowContentDialogAsync(
            Microsoft.UI.Xaml.Controls.ContentDialog dialog) =>
            Task.FromResult(Microsoft.UI.Xaml.Controls.ContentDialogResult.None);

        public Task<Microsoft.UI.Xaml.Controls.ContentDialogResult> ShowContentDialogAsync(
            Microsoft.UI.Xaml.Controls.ContentDialog dialog,
            Microsoft.UI.Xaml.XamlRoot? targetXamlRoot) =>
            Task.FromResult(Microsoft.UI.Xaml.Controls.ContentDialogResult.None);

        public void CopyTextToClipboard(string text)
        {
        }

        public void OpenFolderInExplorer(string directoryPath)
        {
        }
    }

    private sealed class StubMcpSettingsNavigator : IMcpSettingsNavigator
    {
        public void OpenAiMcpSection()
        {
        }
    }

    private static McpHostManager CreateHostManager(TestEnvironment env, McpResourceSubscriptionHub hub) =>
        new(
            env.McpSettings,
            env.Coordinator,
            hub,
            new McpHostRoleProvider(),
            new FakeSerialAgentService(),
            env.Paths,
            () => throw new InvalidOperationException("HTTP host should not be created"));

    private static PortDescriptor CreateBusPort(TestEnvironment env, string portName, string fingerprint) =>
        env.DemoPort with
        {
            PortName = portName,
            DisplayName = portName,
            DeviceInstanceId = $@"DEMO\BUS\{portName}",
            Identity = env.DemoPort.Identity with
            {
                Fingerprint = fingerprint,
                SerialNumber = portName,
            },
        };

    private static SettingsWindowService CreateSettingsWindowService() =>
        new(new EmptyServiceProvider());

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class StubTabShellCoordinator : ITabShellCoordinator
    {
        public IReadOnlyList<ITabWorkspaceBase> OpenTabs => [];

        public ITabWorkspaceBase? ActiveTab => null;

        public ISessionWorkspace? ActiveSerialWorkspace => null;

        public IMessenger? ActiveTabMessenger => null;

        public event EventHandler? TabsChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? ActiveTabChanged
        {
            add { }
            remove { }
        }

        public Guid CreateSerialTab(bool activate = true) => Guid.Empty;

        public Guid CreateBusMonitorTab(bool activate = true) => Guid.Empty;

        public bool ActivateTab(Guid tabId) => false;

        public Task<bool> RequestCloseTabAsync(Guid tabId) => Task.FromResult(false);
    }
}
