using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChingSerials.Core;
using ChingSerials.Core.Transport;
using ChingSerials.IntegrationTests.Mcp;
using Xunit;

namespace ChingSerials.IntegrationTests.Cli;

/// <summary>
/// End-to-end coverage for the real <c>cserial.exe</c> binary (Spec 13 §11.2). Always-run tests
/// exercise argument handling, discovery, exit codes, and store non-mutation without hardware.
/// The <see cref="Com0ComFactAttribute"/> group drives stream mode over a virtual port pair.
/// </summary>
public sealed class CliIntegrationTests
{
    private const int ProcessTimeoutMs = 20_000;

    [Fact]
    public async Task Version_ExitsZeroAndPrintsBanner()
    {
        using var harness = CliExecutableHarness.Create();

        var result = await harness.RunAsync(["--version"], timeoutMs: ProcessTimeoutMs);

        Assert.Equal(0, result.ExitCode);
        Assert.StartsWith("cserial ", result.StdoutText.Trim(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task LsJson_ExitsZeroReturnsValidJsonArrayAndCreatesNoStorageFiles()
    {
        using var harness = CliExecutableHarness.Create();

        var result = await harness.RunAsync(["ls", "--json"], timeoutMs: ProcessTimeoutMs);

        Assert.Equal(0, result.ExitCode);
        var json = result.StdoutText.Trim();
        Assert.StartsWith("[", json, StringComparison.Ordinal);
        Assert.EndsWith("]", json, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(JsonValueKind.Array, document.RootElement.ValueKind);

        // C3: `ls` reads no stores and creates no directories or files.
        Assert.False(Directory.Exists(harness.DataDirectory));
    }

    [Fact]
    public async Task ConnectMissingPort_AndBadFlags_ReturnExactExitCodesAndSpawnNoGui()
    {
        using var harness = CliExecutableHarness.Create();
        var guiProcessesBefore = GuiProcessProbe.Count();

        Assert.Equal(3, (await harness.RunAsync(["connect", "COM999"], timeoutMs: ProcessTimeoutMs)).ExitCode);
        Assert.Equal(
            6,
            (await harness.RunAsync(["connect", "COM999", "--baud", "10"], timeoutMs: ProcessTimeoutMs)).ExitCode);
        Assert.Equal(
            2,
            (await harness.RunAsync(["connect", "COM999", "--baud", "abc"], timeoutMs: ProcessTimeoutMs)).ExitCode);
        Assert.Equal(
            2,
            (await harness.RunAsync(["connect", "last", "--no-profile"], timeoutMs: ProcessTimeoutMs)).ExitCode);

        // C4: no GUI interaction and no child ChingSerials.App process.
        Assert.True(
            GuiProcessProbe.Count() <= guiProcessesBefore,
            "cserial must never spawn a ChingSerials.App process.");

        // C3: a failed connect creates no store files or data directory.
        Assert.False(Directory.Exists(harness.DataDirectory));
    }

    [Fact]
    public async Task ConnectWithPreSeededStores_NeverMutatesSettingsOrProfiles()
    {
        using var harness = CliExecutableHarness.Create();
        Directory.CreateDirectory(harness.DataDirectory);

        var settingsPath = Path.Combine(harness.DataDirectory, "settings.json");
        var profilesPath = Path.Combine(harness.DataDirectory, "device-profiles.json");

        // A well-formed envelope (so profile loading really parses it) plus a deliberately corrupt
        // profiles file: ReadOnlyJsonStore must leave both byte-identical and never back them up (C3).
        File.WriteAllText(
            settingsPath,
            "{\"schemaVersion\":1,\"data\":{\"lastDeviceFingerprint\":\"usb:ffff:ffff\"}}",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(
            profilesPath,
            "{ this is not valid json",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var before = DescribeDirectory(harness.DataDirectory);

        // `connect last` resolves the seeded fingerprint against present ports; it must not exist.
        Assert.Equal(3, (await harness.RunAsync(["connect", "COM999"], timeoutMs: ProcessTimeoutMs)).ExitCode);
        Assert.Equal(3, (await harness.RunAsync(["connect", "last"], timeoutMs: ProcessTimeoutMs)).ExitCode);

        Assert.Equal(before, DescribeDirectory(harness.DataDirectory));
    }

    [Com0ComFact]
    public async Task StreamMode_RoundTripEchoAndIdleExit()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar)!;
        using var harness = CliExecutableHarness.Create();

        await using var peer = new SerialPortStreamTransport();
        await peer.OpenAsync(portB, new SerialConfig(BaudRate: 115200));

        using var echoCts = new CancellationTokenSource();
        var echoTask = EchoAsync(peer, echoCts.Token);
        try
        {
            var payload = Encoding.ASCII.GetBytes("hello cserial\r");
            var result = await harness.RunAsync(
                ["connect", portA, "--idle-exit", "300"],
                payload,
                timeoutMs: ProcessTimeoutMs);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(payload, result.StdoutBytes);
        }
        finally
        {
            echoCts.Cancel();
            await echoTask;
        }
    }

    [Com0ComFact]
    public async Task StreamMode_PortBusy_ExitsFour_AndWaitRetriesUntilFree()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        using var harness = CliExecutableHarness.Create();

        await using var holder = new SerialPortStreamTransport();
        await holder.OpenAsync(portA, new SerialConfig(BaudRate: 115200));

        var busy = await harness.RunAsync(["connect", portA], timeoutMs: ProcessTimeoutMs);
        Assert.Equal(4, busy.ExitCode);

        // Release the port half a second into the waiting run; it re-attempts every second.
        var releaseTask = Task.Run(async () =>
        {
            await Task.Delay(500);
            await holder.CloseAsync();
        });

        var waited = await harness.RunAsync(
            ["connect", portA, "--wait", "--wait-timeout", "5000", "--duration", "400"],
            timeoutMs: ProcessTimeoutMs);
        await releaseTask;

        Assert.Equal(0, waited.ExitCode);
    }

    [Com0ComFact]
    public async Task StreamMode_LogFile_RecordsAndRefusesOverwriteWithoutFlag()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar)!;
        using var harness = CliExecutableHarness.Create();
        var logPath = Path.Combine(harness.RootDirectory, "cli-capture.log");

        await using var peer = new SerialPortStreamTransport();
        await peer.OpenAsync(portB, new SerialConfig(BaudRate: 115200));

        var payload = Encoding.ASCII.GetBytes("log-payload\r\n");

        await using (var cli = harness.Start("connect", portA, "--log", logPath, "--duration", "300"))
        {
            cli.StandardInput.Close();
            await cli.WaitForStderrContentAsync("connected", ProcessTimeoutMs);
            await peer.WriteAsync(payload);
            var result = await cli.CompleteAsync(ProcessTimeoutMs);
            Assert.Equal(0, result.ExitCode);
        }

        Assert.True(File.Exists(logPath), "Expected --log to create the capture file.");
        var loggedBytes = File.ReadAllBytes(logPath);
        Assert.NotEmpty(loggedBytes);

        var hashBefore = Convert.ToHexString(SHA256.HashData(loggedBytes));
        var refused = await harness.RunAsync(
            ["connect", portA, "--log", logPath, "--duration", "300"],
            timeoutMs: ProcessTimeoutMs);

        Assert.Equal(2, refused.ExitCode);
        Assert.Equal(hashBefore, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(logPath))));
    }

    [Com0ComFact]
    public async Task StreamMode_VtSafeDropsUnsafeSequences_WhileVtRawPassesThrough()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar)!;
        using var harness = CliExecutableHarness.Create();

        await using var peer = new SerialPortStreamTransport();
        await peer.OpenAsync(portB, new SerialConfig(BaudRate: 115200));

        // OSC 52 clipboard write, alternate-screen switch, then plain text. A pipe defaults to safe.
        var payload = Encoding.UTF8.GetBytes("\u001b]52;c;AAAA\u0007\u001b[?1049hHELLO\n");

        var safeResult = await SendAfterConnectAsync(
            harness,
            ["connect", portA, "--duration", "400"],
            peer,
            payload);
        Assert.Equal(0, safeResult.ExitCode);
        Assert.Equal("HELLO\n", safeResult.StdoutText);

        var rawResult = await SendAfterConnectAsync(
            harness,
            ["connect", portA, "--vt", "raw", "--duration", "400"],
            peer,
            payload);
        Assert.Equal(0, rawResult.ExitCode);
        Assert.Equal(payload, rawResult.StdoutBytes);
    }

    [Com0ComFact]
    public async Task StreamMode_HexMode_FormatsLowercaseHexLines()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar)!;
        using var harness = CliExecutableHarness.Create();

        await using var peer = new SerialPortStreamTransport();
        await peer.OpenAsync(portB, new SerialConfig(BaudRate: 115200));

        var payload = new byte[16];
        for (var index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)index;
        }

        var result = await SendAfterConnectAsync(
            harness,
            ["connect", portA, "--hex", "--duration", "400"],
            peer,
            payload);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            "00 01 02 03 04 05 06 07 08 09 0a 0b 0c 0d 0e 0f",
            result.StdoutText.TrimEnd('\r', '\n'));
    }

    private static async Task<CliRunResult> SendAfterConnectAsync(
        CliExecutableHarness harness,
        string[] arguments,
        SerialPortStreamTransport peer,
        byte[] payload)
    {
        await using var cli = harness.Start(arguments);
        cli.StandardInput.Close();
        await cli.WaitForStderrContentAsync("connected", ProcessTimeoutMs);
        await peer.WriteAsync(payload);
        return await cli.CompleteAsync(ProcessTimeoutMs);
    }

    private static async Task EchoAsync(SerialPortStreamTransport transport, CancellationToken ct)
    {
        var buffer = new byte[1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await transport.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read > 0)
                {
                    await transport.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Test shutdown.
        }
        catch (SerialTransportException)
        {
            // Peer closed while the CLI was exiting.
        }
        catch (ObjectDisposedException)
        {
            // Peer disposed during teardown.
        }
    }

    private static string DescribeDirectory(string directory)
    {
        var builder = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(directory, file);
            builder.Append(relative)
                .Append('=')
                .Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))))
                .Append('\n');
        }

        return builder.ToString();
    }
}
