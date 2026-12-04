using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Mcp.Headless;
using ChingSerials.Mcp.Protocol;
using ChingSerials.Mcp.Relay;
using ChingSerials.Mcp.Tests.Support;
using Xunit;

namespace ChingSerials.Mcp.Tests;

public sealed class McpProtocolHardeningTests
{
    private const string LegacyVersion = TestCatalog.LegacyVersion;
    private const string ProtocolVersionKey = McpRelayRouterOptions.ProtocolVersionMetaKey;
    private const string CatalogHashKey = McpRelayRouterOptions.CatalogHashMetaKey;

    [Fact]
    public async Task ServerDiscover_UsesSupportedVersions_AndTopLevelCatalogHashMeta()
    {
        var catalog = TestCatalog.Create();
        await using var harness = RelayHarness.Create(catalog);

        await harness.SendRequestAsync(1, "server/discover");
        var response = await harness.Client.ReadRequiredAsync();
        var result = response["result"]!.AsObject();

        Assert.True(result.ContainsKey("supportedVersions"));
        Assert.False(result.ContainsKey("supportedProtocolVersions"));
        Assert.Equal("complete", result["resultType"]!.GetValue<string>());
        Assert.Equal(catalog.CatalogHash, result["_meta"]![CatalogHashKey]!.GetValue<string>());
    }

    [Fact]
    public async Task RelayRouter_LegacyMetaVersion_DoesNotEmitModernFields()
    {
        await using var harness = RelayHarness.Create();

        await harness.SendRequestAsync(
            1,
            "tools/list",
            new JsonObject
            {
                ["_meta"] = new JsonObject { [ProtocolVersionKey] = LegacyVersion },
            });

        var response = await harness.Client.ReadRequiredAsync();
        var result = response["result"]!.AsObject();

        Assert.False(result.ContainsKey("resultType"));
        Assert.False(result.ContainsKey("ttlMs"));
    }

    [Fact]
    public async Task RelayRouter_StdinEofDuringSlowUpstreamConnect_ExitsPromptly()
    {
        var connectStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connectCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var duplex = new InMemoryDuplex();
        var connector = new BlockingConnector(connectStarted, connectCancelled);
        await using var router = new McpRelayRouter(
            TestCatalog.Create(),
            connector,
            duplex.RouterInput,
            duplex.RouterOutput);

        var runTask = router.RunAsync(CancellationToken.None);
        using var client = new JsonLineChannel(duplex.ClientInput, duplex.ClientOutput);
        await client.SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "serial_discover",
                ["arguments"] = new JsonObject(),
            },
        });

        await connectStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var sw = Stopwatch.StartNew();
        duplex.CloseClientInput();

        await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        await connectCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RelayRouter_ReplaysResourceSubscriptions_AfterUpstreamReconnect()
    {
        var subscribeCount = 0;
        var replayedUri = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstDisconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempt = 0;

        await using var harness = RelayHarness.Create(
            TestCatalog.Create(),
            async connection =>
            {
                var currentAttempt = Interlocked.Increment(ref attempt);
                using var server = new JsonLineChannel(connection.ServerInput, connection.ServerOutput);

                while (await server.ReadAsync() is { } incoming)
                {
                    var method = incoming["method"]?.GetValue<string>();
                    var id = incoming["id"]?.DeepClone();

                    if (method == "initialize" && id is not null)
                    {
                        await server.SendAsync(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = new JsonObject
                            {
                                ["protocolVersion"] = LegacyVersion,
                                ["capabilities"] = new JsonObject(),
                                ["serverInfo"] = new JsonObject { ["name"] = "upstream", ["version"] = "1" },
                            },
                        });
                    }
                    else if (method == "resources/subscribe" && id is not null)
                    {
                        var uri = incoming["params"]?["uri"]?.GetValue<string>() ?? string.Empty;
                        var seen = Interlocked.Increment(ref subscribeCount);
                        await server.SendAsync(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = new JsonObject(),
                        });

                        if (currentAttempt == 1)
                        {
                            firstDisconnect.TrySetResult();
                            connection.DisconnectFromServer();
                            return;
                        }

                        if (seen >= 2)
                        {
                            replayedUri.TrySetResult(uri);
                        }
                    }
                    else if (method == "tools/call" && id is not null)
                    {
                        await server.SendAsync(new JsonObject
                        {
                            ["jsonrpc"] = "2.0",
                            ["id"] = id,
                            ["result"] = new JsonObject { ["content"] = new JsonArray() },
                        });
                    }
                }
            });

        await harness.SendRequestAsync(
            1,
            "initialize",
            new JsonObject
            {
                ["protocolVersion"] = LegacyVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "test", ["version"] = "1" },
            });
        _ = await harness.Client.ReadRequiredAsync();

        await harness.SendRequestAsync(
            2,
            "resources/subscribe",
            new JsonObject { ["uri"] = McpCatalog.PortsUri });
        _ = await harness.Client.ReadRequiredAsync();
        await firstDisconnect.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await Task.Delay(50);

        await harness.SendRequestAsync(
            3,
            "tools/call",
            new JsonObject
            {
                ["name"] = "serial_discover",
                ["arguments"] = new JsonObject(),
            });
        _ = await harness.Client.ReadRequiredAsync();

        var replayed = await replayedUri.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(McpCatalog.PortsUri, replayed);
    }

    [Fact]
    public async Task PipeHost_WaitUntilElectionSettled_AndOnConnectionClosed_FireCleanly()
    {
        var pipeName = $"ching-serials-hardening-{Guid.NewGuid():N}";
        var closedIds = new ConcurrentBag<string>();
        var connectionClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var host = new McpPipeHost(
            pipeName,
            optionsFactory: connection => McpServerOptionsFactory.Create(
                new FakeSerialAgentService(),
                new McpServerHostConfig
                {
                    Transport = McpTransportKind.NamedPipe,
                    ConnectionId = connection.ConnectionId,
                    ClientProcessId = connection.ClientProcessId,
                }),
            onConnectionClosed: id =>
            {
                closedIds.Add(id);
                connectionClosed.TrySetResult();
            });

        await host.StartAsync();
        await host.WaitUntilElectionSettledAsync(CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(McpPipeHostRole.Primary, host.Role);

        await using (var client = await PipeJsonClient.ConnectAsync(pipeName))
        {
            await client.SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "ping",
                ["params"] = new JsonObject(),
            });
        }

        await connectionClosed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.NotEmpty(closedIds);
    }

    [Fact]
    public async Task SettingsWatcher_DetectsExternalDeletion_AndSupportsStopRestart()
    {
        using var paths = new TestStoragePaths();
        var store = new McpSettingsStore(paths, new AtomicJsonStore());
        await store.UpdateAsync(static current => current with { IsEnabled = true });

        var changes = 0;
        var deletedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recreatedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var watcher = new McpSettingsWatcher(
            paths.McpSettingsFilePath,
            store,
            debounce: TimeSpan.FromMilliseconds(30));

        watcher.Changed += (_, _) =>
        {
            var count = Interlocked.Increment(ref changes);
            if (count == 1)
            {
                deletedSignal.TrySetResult();
            }
            else if (count >= 2)
            {
                recreatedSignal.TrySetResult();
            }
        };

        watcher.Start();
        File.Delete(paths.McpSettingsFilePath);
        await deletedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(store.Current.IsEnabled);

        watcher.Stop();
        watcher.Start();

        var writerStore = new McpSettingsStore(paths, new AtomicJsonStore());
        await writerStore.UpdateAsync(static current => current with { IsEnabled = true });
        await recreatedSignal.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(store.Current.IsEnabled);
        Assert.True(changes >= 2);
    }

    [Fact]
    public async Task GuiLaunchWorkflow_CancelsMutexWait_WhenTokenCancelled()
    {
        var mutexName = $"Local\\ching-serials-test-mutex-{Guid.NewGuid():N}";
        using var acquiredSignal = new ManualResetEventSlim(false);
        using var releaseSignal = new ManualResetEventSlim(false);
        var holderThread = new Thread(() =>
        {
            using var heldMutex = new Mutex(initiallyOwned: true, name: mutexName, out var createdNew);
            if (!createdNew)
            {
                heldMutex.WaitOne();
            }

            acquiredSignal.Set();
            releaseSignal.Wait();
            heldMutex.ReleaseMutex();
        })
        {
            IsBackground = true,
        };
        holderThread.Start();
        Assert.True(acquiredSignal.Wait(TimeSpan.FromSeconds(2)));

        try
        {
            var connector = new FakePipeConnector();
            var launcher = new FakeGuiLauncher();
            var workflow = new GuiLaunchWorkflow(
                $"ching-test-{Guid.NewGuid():N}",
                mutexName,
                connector,
                new FakeSessionProcessProbe(),
                new FakeExecutableValidator(),
                launcher,
                new GuiPipeConnectorOptions
                {
                    LaunchMutexWait = TimeSpan.FromSeconds(30),
                    DirectConnectTimeout = TimeSpan.FromMilliseconds(20),
                    LaunchReadinessTimeout = TimeSpan.FromSeconds(2),
                });

            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => workflow.LaunchAndConnectAsync(minimized: true, cts.Token));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
            Assert.Empty(launcher.Calls);
        }
        finally
        {
            releaseSignal.Set();
            holderThread.Join(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task HeadlessAgent_SendAsync_RejectsInvalidHex_AndReturnsPartialResultOnExpectTimeout()
    {
        using var paths = new TestStoragePaths();
        var port = TestPorts.Create("COM31");
        var discovery = new FakePortDiscovery(port);
        var factory = new LoopbackTransportFactory();
        await using var agent = new HeadlessSerialAgentService(
            new HeadlessOptions("COM31", 115200, AllowWrite: true, AllowHardwareControl: true, AllowCapture: true, AllPorts: false),
            factory,
            discovery,
            paths);

        await agent.InitializeAsync();
        var tabId = HeadlessSerialAgentService.ComputeSyntheticTabId("COM31");
        var ctx = new McpRequestContext(McpTransportKind.NamedPipe, "test-conn");

        var invalidHex = await agent.SendAsync(ctx, new McpSendRequest(tabId, "ZZ GG", Format: "hex"));
        Assert.False(invalidHex.Success);
        Assert.Equal(McpErrorCodes.InvalidHex, invalidHex.ErrorCode);

        var tooLargeHex = string.Join(' ', Enumerable.Repeat("AA", McpSettings.Default.MaxSendPayloadBytes + 1));
        var oversize = await agent.SendAsync(ctx, new McpSendRequest(tabId, tooLargeHex, Format: "hex"));
        Assert.False(oversize.Success);
        Assert.Equal(McpErrorCodes.PayloadTooLarge, oversize.ErrorCode);

        var timeoutResult = await agent.SendAsync(
            ctx,
            new McpSendRequest(
                tabId,
                "PING",
                Format: "text",
                LineEnding: "lf",
                Expect: new McpExpectSpec("contains", "NEVER_ARRIVES", TimeoutMs: 80)));

        Assert.False(timeoutResult.Success);
        Assert.Equal(McpErrorCodes.ExpectTimeout, timeoutResult.ErrorCode);
        Assert.NotNull(timeoutResult.Value);
        Assert.True(timeoutResult.Value!.TimedOut);
        Assert.False(timeoutResult.Value.Matched);
        Assert.True(timeoutResult.Value.BytesSent > 0);
        Assert.True(timeoutResult.Value.TxSequenceId > 0);
    }

    [Fact]
    public async Task HeadlessAgent_RunSequenceAndControlPins_RejectWhenDisconnected()
    {
        using var paths = new TestStoragePaths();
        var port = TestPorts.Create("COM32");
        var discovery = new FakePortDiscovery(port);
        var factory = new LoopbackTransportFactory();
        await using var agent = new HeadlessSerialAgentService(
            new HeadlessOptions("COM32", 115200, AllowWrite: true, AllowHardwareControl: true, AllowCapture: false, AllPorts: false),
            factory,
            discovery,
            paths);

        await agent.InitializeAsync();
        var tabId = HeadlessSerialAgentService.ComputeSyntheticTabId("COM32");
        var ctx = new McpRequestContext(McpTransportKind.NamedPipe, "test-conn");

        var closed = await agent.ExecuteConnectionAsync(
            ctx,
            new McpConnectionRequest(McpConnectionAction.Close, tabId));
        Assert.True(closed.Success);

        var seq = await agent.RunSequenceAsync(
            ctx,
            new McpRunSequenceRequest(tabId, Steps: [new McpInlineSequenceStep("AT")]));
        Assert.False(seq.Success);
        Assert.Equal(McpErrorCodes.NotConnected, seq.ErrorCode);

        var pins = await agent.ControlPinsAsync(
            ctx,
            new McpLineControlRequest(tabId, McpLineAction.Set, Dtr: true));
        Assert.False(pins.Success);
        Assert.Equal(McpErrorCodes.NotConnected, pins.ErrorCode);
    }

    [Fact]
    public async Task HeadlessAgent_LogNoteRateLimit_AndCaptureReservedNameAndUncRejection()
    {
        using var paths = new TestStoragePaths();
        var port = TestPorts.Create("COM33");
        var discovery = new FakePortDiscovery(port);
        var factory = new LoopbackTransportFactory();
        await using var agent = new HeadlessSerialAgentService(
            new HeadlessOptions("COM33", 115200, AllowWrite: true, AllowHardwareControl: false, AllowCapture: true, AllPorts: false),
            factory,
            discovery,
            paths);

        await agent.InitializeAsync();
        var tabId = HeadlessSerialAgentService.ComputeSyntheticTabId("COM33");
        var ctx = new McpRequestContext(McpTransportKind.NamedPipe, "test-conn");

        for (var i = 0; i < 5; i++)
        {
            var ok = await agent.ExecuteLogAsync(ctx, new McpLogRequest(tabId, McpLogAction.Note, Text: $"note {i}"));
            Assert.True(ok.Success);
        }

        var rateLimited = await agent.ExecuteLogAsync(ctx, new McpLogRequest(tabId, McpLogAction.Note, Text: "note 6"));
        Assert.False(rateLimited.Success);
        Assert.Equal(McpErrorCodes.RateLimited, rateLimited.ErrorCode);

        var started = await agent.ExecuteLogAsync(
            ctx,
            new McpLogRequest(tabId, McpLogAction.CaptureStart, FileName: "CON.txt", Format: "text", MaxMb: 1, MaxDurationSeconds: 60));
        Assert.True(started.Success);
        Assert.NotNull(started.Value?.FilePath);
        Assert.Equal("_CON.txt", Path.GetFileName(started.Value!.FilePath!));

        var stopped = await agent.ExecuteLogAsync(ctx, new McpLogRequest(tabId, McpLogAction.CaptureStop));
        Assert.True(stopped.Success);

        var uncPaths = new UncStoragePaths();
        await using var uncAgent = new HeadlessSerialAgentService(
            new HeadlessOptions("COM33", 115200, AllowWrite: false, AllowHardwareControl: false, AllowCapture: true, AllPorts: false),
            factory,
            discovery,
            uncPaths);
        await uncAgent.InitializeAsync();
        var uncResult = await uncAgent.ExecuteLogAsync(
            ctx,
            new McpLogRequest(tabId, McpLogAction.CaptureStart, FileName: "unc.bin"));
        Assert.False(uncResult.Success);
        Assert.Equal(McpErrorCodes.StorageError, uncResult.ErrorCode);
    }

    [Fact]
    public void ServerOptionsFactory_WiresSubscriptionsListenHandler()
    {
        using var hub = new McpResourceSubscriptionHub();
        var options = McpServerOptionsFactory.Create(
            new FakeSerialAgentService(),
            new McpServerHostConfig
            {
                Transport = McpTransportKind.NamedPipe,
                ConnectionId = "pipe-1",
                SubscriptionHub = hub,
            });

        Assert.NotNull(options.Handlers.SubscriptionsListenHandler);
        Assert.NotNull(options.Handlers.SubscribeToResourcesHandler);
        Assert.NotNull(options.Handlers.UnsubscribeFromResourcesHandler);
    }

    private sealed class BlockingConnector(
        TaskCompletionSource started,
        TaskCompletionSource cancelled) : IMcpUpstreamConnector
    {
        public async Task<IMcpUpstreamConnection> ConnectAsync(CancellationToken cancellationToken)
        {
            started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled.TrySetResult();
                throw;
            }

            throw new InvalidOperationException("Unreachable");
        }
    }

    private sealed class UncStoragePaths : IStoragePaths
    {
        public bool IsPortableMode => false;
        public string DataDirectory => @"\\unc-server\share\ching";
        public string SettingsFilePath => @"\\unc-server\share\ching\settings.json";
        public string DeviceProfilesFilePath => @"\\unc-server\share\ching\device-profiles.json";
        public string QuickCommandsFilePath => @"\\unc-server\share\ching\quick-commands.json";
        public string AutoReplyRulesFilePath => @"\\unc-server\share\ching\auto-reply-rules.json";
        public string SendHistoryFilePath => @"\\unc-server\share\ching\send-history.json";
        public string SequencesFilePath => @"\\unc-server\share\ching\sequences.json";
        public string ForwardRulesFilePath => @"\\unc-server\share\ching\forward-rules.json";
        public string McpSettingsFilePath => @"\\unc-server\share\ching\mcp.json";
        public string CapturesDirectory => @"\\unc-server\share\ching\captures";
    }
}
