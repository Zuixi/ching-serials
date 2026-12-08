using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.App.Tests.Support;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Session;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.Messaging;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class SendComposerAndFontTests
{
    [Fact]
    public async Task ControlKeyCommands_TransmitExactBytesWithoutMutatingDraftOrHistory()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        await workspace.ConnectSelectedAsync();

        var history = new SendHistoryStore(env.Paths, env.JsonStore);
        var dispatcher = new WinUiDispatcher();
        using var vm = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        vm.InputText = "draft-stays-intact";
        Assert.True(vm.CanSendControlKey);

        await vm.SendCtrlCAsync();
        await vm.SendCtrlDAsync();
        await vm.SendCtrlZAsync();
        await vm.SendEscAsync();

        var txPayloads = workspace.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Tx)
            .Select(static f => f.Payload.ToArray())
            .ToArray();

        Assert.Equal(4, txPayloads.Length);
        Assert.Equal(new byte[] { 0x03 }, txPayloads[0]);
        Assert.Equal(new byte[] { 0x04 }, txPayloads[1]);
        Assert.Equal(new byte[] { 0x1A }, txPayloads[2]);
        Assert.Equal(new byte[] { 0x1B }, txPayloads[3]);
        Assert.Equal("draft-stays-intact", vm.InputText);
        Assert.Empty(history.GetAll());

        // Alt+C messenger dispatch delivers Ctrl+C (0x03) as well.
        env.Messenger.Send(new SendControlKeyMessage(0x03));
        var txAfterMessenger = workspace.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Tx)
            .ToArray();
        Assert.Equal(5, txAfterMessenger.Length);
        Assert.Equal(new byte[] { 0x03 }, txAfterMessenger[^1].Payload.ToArray());
    }

    [Fact]
    public async Task ControlKeyCommands_RespectDisconnectedAndManualTxLockout()
    {
        await using var env = new TestEnvironment();
        var userRunner = new FakeInteractiveSequenceRunner();
        await using var workspace = env.CreateSerialWorkspace(userRunner: userRunner);

        var history = new SendHistoryStore(env.Paths, env.JsonStore);
        var dispatcher = new WinUiDispatcher();
        using var vm = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        // Disconnected: disabled and sends nothing.
        Assert.False(vm.CanSendControlKey);
        await vm.SendCtrlCAsync();
        Assert.Empty(workspace.Frames.SnapshotAll());

        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        await workspace.ConnectSelectedAsync();
        Assert.True(vm.CanSendControlKey);

        // Sequence runner active -> manual TX blocked -> control keys blocked too.
        userRunner.Mode = SequenceRunMode.RunningAll;
        Assert.True(vm.IsManualTxBlocked);
        Assert.False(vm.CanSendControlKey);

        await vm.SendCtrlCAsync();
        Assert.DoesNotContain(workspace.Frames.SnapshotAll(), static f => f.Direction == FrameDirection.Tx);
    }

    [Fact]
    public async Task EmptyInputEol_AllowsBareNewlineOnlyWithoutChecksumAndUpdatesByteCount()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        await workspace.ConnectSelectedAsync();

        var history = new SendHistoryStore(env.Paths, env.JsonStore);
        var dispatcher = new WinUiDispatcher();
        var localization = new FormatEchoLocalization();
        using var vm = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        // Default Text + \r (LineEndingKind.Cr) + None checksum -> empty input can send 1-byte CR.
        Assert.Equal(string.Empty, vm.InputText);
        Assert.Equal(LineEndingKind.Cr, vm.SelectedLineEnding.Kind);
        Assert.True(vm.CanSend);
        Assert.False(vm.CanSaveQuickCommand);
        Assert.Equal("SendComposer_ByteCountFormat:1", vm.ByteCountBadge);

        await vm.SendAsync();
        var txFrames = workspace.Frames.SnapshotAll()
            .Where(static f => f.Direction == FrameDirection.Tx)
            .ToArray();
        Assert.Single(txFrames);
        Assert.Equal(new byte[] { (byte)'\r' }, txFrames[0].Payload.ToArray());
        Assert.Empty(history.GetAll());

        // Switching LineEnding to None disables empty send and reports 0 bytes.
        vm.SelectedLineEnding = vm.LineEndingOptions.First(static o => o.Kind == LineEndingKind.None);
        Assert.False(vm.CanSend);
        Assert.Equal("SendComposer_ByteCountFormat:0", vm.ByteCountBadge);

        // Switching back to LF reports 1 byte and enables empty send.
        vm.SelectedLineEnding = vm.LineEndingOptions.First(static o => o.Kind == LineEndingKind.Lf);
        Assert.True(vm.CanSend);
        Assert.Equal("SendComposer_ByteCountFormat:1", vm.ByteCountBadge);

        // Selecting a checksum disables empty send (never sends bare EOL + CRC).
        var nonNoneChecksum = vm.ChecksumOptions.First(static c => !string.Equals(c.Id, "none", StringComparison.OrdinalIgnoreCase));
        vm.SelectedChecksum = nonNoneChecksum;
        Assert.False(vm.CanSend);
        Assert.Equal("SendComposer_ByteCountFormat:0", vm.ByteCountBadge);

        // HEX mode always disables empty send.
        vm.SelectedChecksum = vm.ChecksumOptions[0];
        vm.SetHexMode();
        Assert.False(vm.CanSend);
        Assert.Equal("SendComposer_ByteCountFormat:0", vm.ByteCountBadge);
    }

    [Fact]
    public async Task ViewportFontFamily_SyncsToSerialAndBusMonitorWorkspacesAndComposer()
    {
        await using var env = new TestEnvironment();
        await using var serialWorkspace = env.CreateSerialWorkspace();
        await using var busWorkspace = env.CreateBusMonitorWorkspace();

        var history = new SendHistoryStore(env.Paths, env.JsonStore);
        var dispatcher = new WinUiDispatcher();
        using var composer = new SendComposerViewModel(
            serialWorkspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        Assert.Equal(ViewportFontResolver.DefaultFallbackStack, composer.InputFontFamilySource);

        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { ViewportFontFamily = "Consolas" });

        Assert.Equal("Consolas", serialWorkspace.DisplayOptions.FontFamily);
        Assert.Equal("Consolas", busWorkspace.DisplayOptions.FontFamily);
        Assert.Equal("Consolas, Cascadia Mono, Consolas, Courier New", composer.InputFontFamilySource);
    }

    [Fact]
    public void ViewportFontResolverAndCatalog_ReturnSanitizedFallbackChains()
    {
        Assert.Equal(ViewportFontResolver.DefaultFallbackStack, ViewportFontResolver.BuildFontFamilySource(null));
        Assert.Equal(ViewportFontResolver.DefaultFallbackStack, ViewportFontResolver.BuildFontFamilySource("   "));
        Assert.Equal(
            ViewportFontResolver.DefaultFallbackStack,
            ViewportFontResolver.BuildFontFamilySource(ViewportFontResolver.DefaultFallbackStack));
        Assert.Equal(
            ViewportFontResolver.DefaultFallbackStack,
            ViewportFontResolver.BuildFontFamilySource(", " + ViewportFontResolver.DefaultFallbackStack));
        Assert.Equal(
            "JetBrains Mono, Cascadia Mono, Consolas, Courier New",
            ViewportFontResolver.BuildFontFamilySource("  JetBrains Mono  "));
        Assert.Equal(
            "JetBrains Mono, Cascadia Mono, Consolas, Courier New",
            ViewportFontResolver.BuildFontFamilySource(ViewportFontResolver.BuildFontFamilySource("JetBrains Mono")));

        var installed = FontFamilyCatalog.EnumerateInstalled();
        Assert.NotEmpty(installed);
        Assert.All(installed, static item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.FamilyName));
            Assert.True(item.FamilyName.Length <= 128);
            Assert.DoesNotContain(item.FamilyName, static c => char.IsControl(c));
        });
    }

    [Fact]
    public async Task SettingsViewModel_UnavailableFont_FormatsFallbackLabelAndUpdatesOnLanguageSwitch()
    {
        await using var env = new TestEnvironment();
        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with
        {
            ViewportFontFamily = "MissingBenchFont_9999",
        });

        var localization = new LocaleAwareEchoLocalization();
        using var dialogService = new WinUiDialogService();
        using var vm = new SettingsViewModel(
            new EmptyTabCoordinator(),
            new SettingsWindowService(null!),
            env.SettingsStore,
            env.Paths,
            new ThemeService(),
            localization,
            dialogService,
            new WinUiDispatcher());

        // Constructor runs with enumerateInstalledFonts: false; opening Settings triggers full enumeration.
        vm.RefreshFromCurrentState();

        Assert.NotNull(vm.SelectedFontFamily);
        Assert.Equal("MissingBenchFont_9999", vm.SelectedFontFamily!.Key);
        Assert.True(vm.SelectedFontFamily.IsUnavailable);
        Assert.Equal("[en-US]Settings_FontFamilyUnavailableFormat:MissingBenchFont_9999", vm.SelectedFontFamily.Label);

        localization.SetLanguage("zh-CN");
        Assert.Equal("[zh-CN]Settings_FontFamilyUnavailableFormat:MissingBenchFont_9999", vm.SelectedFontFamily.Label);
        Assert.Equal("[zh-CN]Settings_FontFamilyDefault", vm.FontFamilyOptions[0].Label);
    }

    [Fact]
    public async Task ReceiveViewportZoom_PersistsToAppSettingsAndPropagatesToSiblingTabs()
    {
        await using var env = new TestEnvironment();
        await using var serialWorkspace = env.CreateSerialWorkspace();
        await using var busWorkspace = env.CreateBusMonitorWorkspace();

        using var dialogService = new WinUiDialogService();
        using var viewportVm = new ReceiveViewportViewModel(
            serialWorkspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            new WinUiDispatcher(),
            env.Messenger);

        var persisted = new TaskCompletionSource<AppSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        env.SettingsStore.Changed += (_, settings) =>
        {
            if (Math.Abs(settings.ViewportFontSize - 15.0) < 0.05)
            {
                persisted.TrySetResult(settings);
            }
        };

        viewportVm.ZoomIn();
        viewportVm.ZoomIn();
        Assert.Equal(15.0, serialWorkspace.DisplayOptions.FontSize);

        var saved = await persisted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(15.0, saved.ViewportFontSize);
        Assert.Equal(15.0, env.SettingsStore.Current.ViewportFontSize);
        Assert.Equal(15.0, busWorkspace.DisplayOptions.FontSize);
    }

    [Fact]
    public async Task ReceiveViewportZoom_SupersededByExternalUpdateOrCancelled_DoesNotClobberNewerFontSize()
    {
        await using var env = new TestEnvironment();
        await using var serialWorkspace = env.CreateSerialWorkspace();

        using var dialogService = new WinUiDialogService();
        using var viewportVm = new ReceiveViewportViewModel(
            serialWorkspace,
            env.SettingsStore,
            new SettingsWindowService(null!),
            env.Localization,
            dialogService,
            new WinUiDispatcher(),
            env.Messenger);

        // User zooms to 14 (arms 200 ms debounce), then an external Settings save immediately sets 18.
        viewportVm.ZoomIn();
        Assert.Equal(14.0, serialWorkspace.DisplayOptions.FontSize);

        await env.SettingsStore.SaveAsync(env.SettingsStore.Current with { ViewportFontSize = 18.0 });
        Assert.Equal(18.0, serialWorkspace.DisplayOptions.FontSize);

        // Wait past the 200 ms debounce window and ensure the stale 14 pt write never reverts 18 pt.
        await Task.Delay(320);
        Assert.Equal(18.0, env.SettingsStore.Current.ViewportFontSize);
        Assert.Equal(18.0, serialWorkspace.DisplayOptions.FontSize);

        // Cancelling pending zoom persistence before shutdown prevents any late overwrite.
        viewportVm.ZoomIn();
        Assert.Equal(19.0, serialWorkspace.DisplayOptions.FontSize);
        await viewportVm.CancelPendingZoomPersistenceAsync();
        await Task.Delay(300);
        Assert.Equal(18.0, env.SettingsStore.Current.ViewportFontSize);
    }

    [Fact]
    public async Task SendAsync_WhileSendInFlight_DropsOverlappingRepeatsWithoutDisablingCommand()
    {
        await using var env = new TestEnvironment();
        var gatedTransport = new GatedWriteSerialTransport();
        var session = new PortSession(new SingleInstanceTransportFactory(gatedTransport), env.Discovery, env.Checksums);
        await using var workspace = new SessionWorkspace(
            session,
            new FileRecorderTap(),
            new PeriodicSender(env.Checksums),
            new QuickCommandSequenceRunner(),
            new AutoReplyTap(),
            new FakeInteractiveSequenceRunner(),
            new FakeForwarderEngine(),
            new Core.Waveform.WaveformTap(),
            env.TransportFactory,
            env.Leases,
            env.ProfileStore,
            env.SettingsStore,
            env.Localization,
            env.Messenger,
            env.Coordinator,
            env.Discovery,
            env.McpSettings);

        await session.ConnectAsync(env.DemoPort, new SerialConfig());

        using var history = new SendHistoryStore(env.Paths, env.JsonStore);
        var dispatcher = new WinUiDispatcher();
        using var vm = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        vm.InputText = "AT";
        Assert.True(vm.CanSend);
        Assert.False(vm.IsSendInFlight);

        // Hold the first write open to simulate a slow serial port during continuous Enter key-repeat.
        var firstSendTask = vm.SendAsync();
        await gatedTransport.WriteEntered.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(vm.IsSendInFlight);
        Assert.True(vm.SendCommand.CanExecute(null));

        // Overlapping sends (e.g. 30 Hz key-repeat) must return immediately without queueing writes.
        for (var i = 0; i < 5; i++)
        {
            await vm.SendAsync();
        }

        Assert.Equal(1, gatedTransport.WriteCallCount);

        gatedTransport.ReleaseWrite();
        await firstSendTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.IsSendInFlight);

        // A failed send must also clear the in-flight guard cleanly.
        gatedTransport.FailNextWrite = true;
        await vm.SendAsync();
        Assert.False(vm.IsSendInFlight);
        Assert.Equal(2, gatedTransport.WriteCallCount);

        // Subsequent send succeeds once the transport recovers.
        gatedTransport.FailNextWrite = false;
        gatedTransport.AutoCompleteWrites = true;
        await vm.SendAsync();
        Assert.False(vm.IsSendInFlight);
        Assert.Equal(3, gatedTransport.WriteCallCount);
    }

    [Fact]
    public async Task SendAsync_RepeatedIdenticalCommand_CoalescesHistoryWritesUntilMetadataOrOrderChanges()
    {
        await using var env = new TestEnvironment();
        await using var workspace = env.CreateSerialWorkspace();
        workspace.IsDemoMode = true;
        workspace.SelectedPort = env.DemoPort;
        await workspace.ConnectSelectedAsync();

        using var innerHistory = new SendHistoryStore(env.Paths, env.JsonStore);
        var history = new CountingSendHistoryStore(innerHistory);
        var dispatcher = new WinUiDispatcher();
        using var vm = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            dispatcher,
            env.Messenger,
            env.Coordinator);

        // Holding Enter on "AT" sends 8 frames on the wire, but persists send history only once.
        vm.InputText = "AT";
        for (var i = 0; i < 8; i++)
        {
            await vm.SendAsync();
            await history.WaitForIdleAsync();
        }

        Assert.Equal(1, history.RecordCallCount);
        Assert.Equal(8, workspace.Frames.SnapshotAll().Count(static f => f.Direction == FrameDirection.Tx));

        // Changing line ending alone does not duplicate history (line ending belongs to the device, not history).
        vm.SelectedLineEnding = vm.LineEndingOptions.First(static o => o.Kind == LineEndingKind.Lf);
        await vm.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(1, history.RecordCallCount);

        // Changing checksum changes command framing metadata -> must persist updated metadata.
        vm.SelectedChecksum = vm.ChecksumOptions.First(static c => !string.Equals(c.Id, "none", StringComparison.OrdinalIgnoreCase));
        await vm.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(2, history.RecordCallCount);
        vm.SelectedChecksum = vm.ChecksumOptions[0];

        // Sending a different command moves it to the top of unpinned history.
        vm.InputText = "AT+GMR";
        await vm.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(3, history.RecordCallCount);

        // Sending "AT" again must re-record so it bubbles back to the top.
        vm.InputText = "AT";
        await vm.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(4, history.RecordCallCount);
        Assert.Equal("AT", history.GetAll()[0].Payload);

        // Repeating "AT" again now stays coalesced.
        for (var i = 0; i < 4; i++)
        {
            await vm.SendAsync();
            await history.WaitForIdleAsync();
        }

        Assert.Equal(4, history.RecordCallCount);

        // After clearing unpinned history, sending "AT" records it again immediately.
        await vm.ClearUnpinnedHistoryAsync();
        await vm.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(5, history.RecordCallCount);

        // Pinning "AT" keeps it at the top of the pinned partition; sending another unpinned command
        // and then repeating "AT" with identical metadata avoids redundant writes.
        var atEntry = history.GetAll().Single(static e => e.Payload == "AT");
        await history.TogglePinAsync(atEntry.Id);
        vm.InputText = "AT+RST";
        await vm.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(6, history.RecordCallCount);

        vm.InputText = "AT";
        for (var i = 0; i < 3; i++)
        {
            await vm.SendAsync();
            await history.WaitForIdleAsync();
        }

        Assert.Equal(6, history.RecordCallCount);

        // Even when another tab updates the store before this tab's UI dispatcher processes Changed,
        // reading the store directly ensures "AT" (or an unpinned command) never hits a stale cache.
        var deferredDispatcher = new DeferredUiDispatcher();
        using var vmDeferred = new SendComposerViewModel(
            workspace,
            env.Checksums,
            history,
            env.Localization,
            deferredDispatcher,
            env.Messenger,
            env.Coordinator);

        vmDeferred.SelectedLineEnding = vmDeferred.LineEndingOptions.First(static o => o.Kind == LineEndingKind.Lf);
        vmDeferred.InputText = "AT+RST";
        await vmDeferred.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(6, history.RecordCallCount);

        // External write moves "AT+VER" to the top of unpinned history while vmDeferred's dispatcher is queued.
        await innerHistory.RecordAsync(new SendRequest("AT+VER", PayloadFormat.Text, LineEnding: LineEndingKind.Lf));
        Assert.True(deferredDispatcher.PendingCount > 0);

        await vmDeferred.SendAsync();
        await history.WaitForIdleAsync();
        Assert.Equal(7, history.RecordCallCount);
        Assert.Equal("AT+RST", history.GetAll()[1].Payload);
    }

    private sealed class FormatEchoLocalization : ILocalizationService
    {
        public string CurrentLanguage => "en-US";

        public event EventHandler<string>? LanguageChanged
        {
            add { }
            remove { }
        }

        public string GetString(string key) => key;

        public bool TryGetString(string key, out string value)
        {
            value = key;
            return true;
        }

        public string Format(string key, params object[] args) => $"{key}:{string.Join(",", args)}";

        public void SetLanguage(string languageTag)
        {
        }
    }

    private sealed class LocaleAwareEchoLocalization : ILocalizationService
    {
        public string CurrentLanguage { get; private set; } = "en-US";

        public event EventHandler<string>? LanguageChanged;

        public string GetString(string key) => $"[{CurrentLanguage}]{key}";

        public bool TryGetString(string key, out string value)
        {
            value = GetString(key);
            return true;
        }

        public string Format(string key, params object[] args) =>
            $"[{CurrentLanguage}]{key}:{string.Join(",", args)}";

        public void SetLanguage(string languageTag)
        {
            CurrentLanguage = languageTag;
            LanguageChanged?.Invoke(this, languageTag);
        }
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

    private sealed class SingleInstanceTransportFactory(ISerialTransport transport) : ISerialTransportFactory
    {
        public ISerialTransport Create() => transport;
    }

    private sealed class GatedWriteSerialTransport : ISerialTransport
    {
        private readonly TaskCompletionSource _writeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCallCount;

        public bool IsOpen { get; private set; }

        public string? PortName { get; private set; }

        public PinSignals CurrentPins { get; private set; }

        public bool FailNextWrite { get; set; }

        public bool AutoCompleteWrites { get; set; }

        public int WriteCallCount => Volatile.Read(ref _writeCallCount);

        public Task WriteEntered => _writeEntered.Task;

        public event EventHandler<PinSignals>? PinChanged
        {
            add { }
            remove { }
        }

        public void ReleaseWrite() => _releaseWrite.TrySetResult();

        public Task OpenAsync(string portName, SerialConfig config, CancellationToken ct = default)
        {
            PortName = portName;
            IsOpen = true;
            CurrentPins = new PinSignals(config.InitialDtr, config.InitialRts, false, false, false, false);
            return Task.CompletedTask;
        }

        public Task CloseAsync(CancellationToken ct = default)
        {
            IsOpen = false;
            _closed.TrySetResult();
            return Task.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            using var reg = ct.Register(static state => ((TaskCompletionSource)state!).TrySetCanceled(), _closed);
            await _closed.Task.ConfigureAwait(false);
            return 0;
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _writeCallCount);
            if (FailNextWrite)
            {
                throw new SerialTransportException(SerialErrorKind.WriteFailed, "Simulated write failure.");
            }

            if (AutoCompleteWrites)
            {
                return;
            }

            _writeEntered.TrySetResult();
            await _releaseWrite.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        public void SetDtr(bool enabled) => CurrentPins = CurrentPins with { Dtr = enabled };

        public void SetRts(bool enabled) => CurrentPins = CurrentPins with { Rts = enabled };

        public Task SendBreakAsync(int durationMs = 250, CancellationToken ct = default) => Task.CompletedTask;

        public void FlushBuffers()
        {
        }

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            _closed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CountingSendHistoryStore(ISendHistoryStore inner) : ISendHistoryStore
    {
        private int _recordCallCount;
        private Task _lastRecordTask = Task.CompletedTask;

        public int RecordCallCount => Volatile.Read(ref _recordCallCount);

        public event EventHandler? Changed
        {
            add => inner.Changed += value;
            remove => inner.Changed -= value;
        }

        public IReadOnlyList<SendHistoryEntry> GetAll() => inner.GetAll();

        public Task LoadAsync(CancellationToken ct = default) => inner.LoadAsync(ct);

        public Task RecordAsync(SendRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _recordCallCount);
            var task = inner.RecordAsync(request, ct);
            Volatile.Write(ref _lastRecordTask, task);
            return task;
        }

        public Task TogglePinAsync(string id, CancellationToken ct = default) => inner.TogglePinAsync(id, ct);

        public Task DeleteAsync(string id, CancellationToken ct = default) => inner.DeleteAsync(id, ct);

        public Task ClearUnpinnedAsync(CancellationToken ct = default) => inner.ClearUnpinnedAsync(ct);

        public Task WaitForIdleAsync() => Volatile.Read(ref _lastRecordTask);
    }

    private sealed class DeferredUiDispatcher : IUiDispatcher
    {
        private readonly Queue<Action> _pending = new();

        public int PendingCount => _pending.Count;

        public bool HasThreadAccess => true;

        public void Initialize(Microsoft.UI.Dispatching.DispatcherQueue dispatcherQueue)
        {
        }

        public void Enqueue(Action action) => _pending.Enqueue(action);

        public bool TryEnqueueLowPriority(Action action)
        {
            _pending.Enqueue(action);
            return true;
        }

        public Task EnqueueAsync(Func<Task> action)
        {
            _pending.Enqueue(() => action().Forget());
            return Task.CompletedTask;
        }
    }
}
