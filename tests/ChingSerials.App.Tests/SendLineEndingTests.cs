using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Panels.PeriodicSend;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Discovery;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class SendLineEndingTests
{
    private static PortDescriptor CreateRealPort(string portName, string serial) => new(
        PortName: portName,
        FriendlyName: "USB-SERIAL CH340",
        DisplayName: $"{portName} · USB-SERIAL CH340",
        Description: "USB-SERIAL CH340",
        Manufacturer: "WCH",
        DriverName: "CH341SER",
        DeviceInstanceId: $@"USB\VID_1A86&PID_7523\{serial}",
        IsUsb: true,
        Identity: new DeviceIdentity(
            Fingerprint: $"vid:1a86|pid:7523|sn:{serial.ToLowerInvariant()}",
            Confidence: DeviceIdentityConfidence.SerialNumber,
            VendorId: "1A86",
            ProductId: "7523",
            SerialNumber: serial,
            UsbInterface: null,
            LocationPath: null));

    [Fact]
    public async Task HistoryAndQuickCommandLoadIntoComposer_PreserveActiveDeviceLineEnding()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        await workspace.ConnectSelectedAsync();

        using var history = new SendHistoryStore(env.Paths, env.JsonStore);
        await history.RecordAsync(new SendRequest("ls", PayloadFormat.Text, LineEnding: LineEndingKind.CrLf));

        var dispatcher = new WinUiDispatcher();
        using var composer = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        Assert.Equal(LineEndingKind.Cr, composer.SelectedLineEnding.Kind);

        // History Up/Down and click recall must keep the device's \r.
        composer.NavigateHistory(older: true);
        Assert.Equal("ls", composer.InputText);
        Assert.Equal(LineEndingKind.Cr, composer.SelectedLineEnding.Kind);
        Assert.Equal(LineEndingKind.Cr, workspace.SendLineEnding);

        composer.SelectedLineEnding = composer.LineEndingOptions.First(static o => o.Kind == LineEndingKind.Lf);
        composer.SelectHistoryItem(composer.FilteredHistory[0]);
        Assert.Equal(LineEndingKind.Lf, composer.SelectedLineEnding.Kind);
        Assert.Equal(LineEndingKind.Lf, workspace.SendLineEnding);

        // Quick Commands "Load into composer" must also preserve the device's active line ending.
        env.Messenger.Send(new PopulateSendComposerMessage("AT+GMR", PayloadFormat.Text, LineEndingKind.CrLf, null));
        Assert.Equal("AT+GMR", composer.InputText);
        Assert.Equal(LineEndingKind.Lf, composer.SelectedLineEnding.Kind);
        Assert.Equal(LineEndingKind.Lf, workspace.SendLineEnding);
    }

    [Fact]
    public async Task GlobalDefaultAndDeviceProfile_InheritUntilPinnedAndSyncAfterDisconnect()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.LoadAsync();
        Assert.Equal(LineEndingKind.Cr, env.SettingsStore.Current.DefaultSendLineEnding);

        await using var workspace = env.CreateSerialWorkspace();
        var portA = CreateRealPort("COM9", "SN-A");
        workspace.SelectedPort = portA;

        // Applying a legacy profile (SendLineEnding == null) or resetting to null keeps the tab
        // unpinned so global DefaultSendLineEnding updates still take effect.
        workspace.ApplyProfileSendLineEnding(null);
        await workspace.PersistActiveProfileAsync();
        Assert.Null(env.ProfileStore.FindByFingerprint(portA.Identity.Fingerprint)?.SendLineEnding);

        using var dialogService = new WinUiDialogService();
        using var settingsVm = new SettingsViewModel(
            new EmptyTabCoordinator(),
            new SettingsWindowService(null!),
            env.SettingsStore,
            env.Paths,
            new ThemeService(),
            env.Localization,
            dialogService,
            new WinUiDispatcher());

        // While disconnected and unpinned, changing Settings updates the tab immediately.
        settingsVm.SelectDefaultLineEnding(nameof(LineEndingKind.Lf));
        await WaitUntilAsync(() => workspace.SendLineEnding == LineEndingKind.Lf);
        Assert.Equal(LineEndingKind.Lf, workspace.SendLineEnding);

        // While connected and unpinned, changing Settings defers until disconnect so mid-session
        // wire framing never shifts unexpectedly.
        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        await workspace.ConnectSelectedAsync();
        settingsVm.SelectDefaultLineEnding(nameof(LineEndingKind.Cr));
        await WaitUntilAsync(() => env.SettingsStore.Current.DefaultSendLineEnding == LineEndingKind.Cr);
        Assert.Equal(LineEndingKind.Lf, workspace.SendLineEnding);

        await workspace.DisconnectAsync();
        Assert.Equal(LineEndingKind.Cr, workspace.SendLineEnding);

        // Explicit user selection pins the device and persists via the workspace's single snapshot owner.
        var portB = CreateRealPort("COM10", "SN-B");
        workspace.SelectedPort = portA;
        workspace.SetUserSendLineEnding(LineEndingKind.CrLf, persistImmediately: false);
        // Switching SelectedPort during the 300 ms debounce must NOT write portA's line ending to portB.
        workspace.SelectedPort = portB;
        await WaitUntilAsync(() => env.ProfileStore.FindByFingerprint(portA.Identity.Fingerprint)?.SendLineEnding == LineEndingKind.CrLf);
        Assert.Equal(LineEndingKind.CrLf, env.ProfileStore.FindByFingerprint(portA.Identity.Fingerprint)?.SendLineEnding);
        Assert.Null(env.ProfileStore.FindByFingerprint(portB.Identity.Fingerprint));
    }

    [Fact]
    public async Task ReleaseForFlashDisconnect_AppliesPendingGlobalDefaultSendLineEnding()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.LoadAsync();
        await using var workspace = env.CreateSerialWorkspace();

        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        workspace.SetMcpAuthorized(true, env.DemoPort.Identity.Fingerprint);
        await workspace.ConnectSelectedAsync();
        Assert.Equal(LineEndingKind.Cr, workspace.SendLineEnding);

        // Change global default while connected (unpinned) -> deferred until disconnect.
        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { DefaultSendLineEnding = LineEndingKind.Lf });
        Assert.Equal(LineEndingKind.Cr, workspace.SendLineEnding);

        // Release port for external flashing -> transitions to Disconnected with IsReleasedForFlash=true.
        var release = await workspace.ExecuteConnectionFromMcpAsync(
            new Core.Mcp.McpConnectionRequest(Core.Mcp.McpConnectionAction.ReleaseForFlash, workspace.TabId));
        Assert.True(release.Success, release.Message);
        Assert.True(workspace.IsReleasedForFlash);
        Assert.Equal(LineEndingKind.Lf, workspace.SendLineEnding);
    }

    [Fact]
    public async Task PeriodicSend_InheritsWorkspaceSendLineEnding()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();

        using var periodic = new PeriodicSendViewModel(
            workspace,
            env.Checksums,
            env.Localization,
            new WinUiDispatcher(),
            env.Messenger);

        Assert.Equal(LineEndingKind.Cr, periodic.SelectedLineEnding);
    }

    [Fact]
    public async Task ReceiveViewport_DetectsAnyCrLfDoublePromptAndShowsSwitchActionOnlyWhenComposerIsCrLf()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        using var history = new SendHistoryStore(env.Paths, env.JsonStore);
        var dispatcher = new WinUiDispatcher();
        using var dialogService = new WinUiDialogService();

        using var composer = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        using var viewport = new ReceiveViewportViewModel(
            workspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            dispatcher,
            env.Messenger);

        // Case 1: Composer is \r, but a Quick Command / Sequence Step / MCP sends \r\n and triggers
        // bare canonical TTY "# # ". Detector still catches it, shows external diagnostic copy, and
        // hides the Switch-to-\r button.
        workspace.Frames.Append(new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Tx, "ls\r\n"u8.ToArray()));
        workspace.Frames.Append(new DataFrame(2, DateTimeOffset.UtcNow, FrameDirection.Rx, "# # "u8.ToArray()));
        viewport.ProcessBatchTick();
        await WaitUntilAsync(() => viewport.ShowLineEndingHint);
        Assert.False(viewport.CanSwitchLineEndingToCr);
        Assert.Equal("ReceiveViewport_LineEndingHintMessageExternal", viewport.LineEndingHintMessage);

        // Closing the hint mutes it for the current state, but switching line ending re-arms eligibility.
        viewport.ShowLineEndingHint = false;
        workspace.Frames.Append(new DataFrame(3, DateTimeOffset.UtcNow, FrameDirection.Tx, "ls\r\n"u8.ToArray()));
        workspace.Frames.Append(new DataFrame(4, DateTimeOffset.UtcNow, FrameDirection.Rx, "# # "u8.ToArray()));
        viewport.ProcessBatchTick();
        await Task.Delay(50);
        Assert.False(viewport.ShowLineEndingHint);

        // Case 2: Composer switches to \r\n -> dismiss flag resets, next CRLF double prompt shows
        // actionable copy + Switch-to-\r button that updates workspace + composer and hides the hint.
        composer.SelectedLineEnding = composer.LineEndingOptions.First(static o => o.Kind == LineEndingKind.CrLf);
        Assert.Equal(LineEndingKind.CrLf, workspace.SendLineEnding);

        workspace.Frames.Append(new DataFrame(5, DateTimeOffset.UtcNow, FrameDirection.Tx, "ls\r\n"u8.ToArray()));
        workspace.Frames.Append(new DataFrame(6, DateTimeOffset.UtcNow, FrameDirection.Rx, "ls\r\r\n"u8.ToArray()));
        workspace.Frames.Append(new DataFrame(7, DateTimeOffset.UtcNow, FrameDirection.Rx, "# \r\r\n"u8.ToArray()));
        workspace.Frames.Append(new DataFrame(8, DateTimeOffset.UtcNow, FrameDirection.Rx, "# "u8.ToArray()));
        viewport.ProcessBatchTick();
        await WaitUntilAsync(() => viewport.ShowLineEndingHint);
        Assert.True(viewport.CanSwitchLineEndingToCr);
        Assert.Equal("ReceiveViewport_LineEndingHintMessage", viewport.LineEndingHintMessage);

        viewport.SwitchLineEndingToCr();
        Assert.False(viewport.ShowLineEndingHint);
        Assert.Equal(LineEndingKind.Cr, workspace.SendLineEnding);
        Assert.Equal(LineEndingKind.Cr, composer.SelectedLineEnding.Kind);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "Timed out waiting for expected asynchronous condition.");
    }

    private sealed class EmptyTabCoordinator : ITabShellCoordinator
    {
        public IReadOnlyList<ITabWorkspaceBase> OpenTabs => [];

        public ITabWorkspaceBase? ActiveTab => null;

        public ISessionWorkspace? ActiveSerialWorkspace => null;

        public IMessenger? ActiveTabMessenger => null;

        public event EventHandler? ActiveTabChanged
        {
            add { }
            remove { }
        }

        public event EventHandler? TabsChanged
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
