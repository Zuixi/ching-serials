using ChingSerials.Core;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.IntegrationTests.Transport;

public sealed class SerialPortStreamIntegrationTests
{
    [Com0ComFact]
    public async Task VirtualPortPair_ExchangesAll256BytesAt115200And921600()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;
        var portB = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortBEnvVar)!;

        foreach (var baudRate in new[] { 115200, 921600 })
        {
            await using var transportA = new SerialPortStreamTransport();
            await using var transportB = new SerialPortStreamTransport();

            var config = new SerialConfig(BaudRate: baudRate);
            await transportA.OpenAsync(portA, config);
            await transportB.OpenAsync(portB, config);

            var payload = new byte[256];
            for (var i = 0; i < 256; i++)
            {
                payload[i] = (byte)i;
            }

            await transportA.WriteAsync(payload);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var received = new byte[256];
            var total = 0;
            while (total < payload.Length)
            {
                var read = await transportB.ReadAsync(received.AsMemory(total), cts.Token);
                total += read;
            }

            Assert.Equal(payload, received);
        }
    }

    [Com0ComFact]
    public async Task OpeningAlreadyOpenPort_ThrowsPortBusy()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;

        await using var first = new SerialPortStreamTransport();
        await using var second = new SerialPortStreamTransport();

        await first.OpenAsync(portA, new SerialConfig());

        var ex = await Assert.ThrowsAsync<SerialTransportException>(() =>
            second.OpenAsync(portA, new SerialConfig()));

        Assert.Equal(SerialErrorKind.PortBusy, ex.Kind);
    }

    [Com0ComFact]
    public async Task DtrAndRts_TogglesUpdateCurrentPinsWithoutThrowing()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;

        await using var transport = new SerialPortStreamTransport();
        await transport.OpenAsync(portA, new SerialConfig(InitialDtr: false, InitialRts: false));

        Assert.False(transport.CurrentPins.Dtr);
        Assert.False(transport.CurrentPins.Rts);

        transport.SetDtr(true);
        transport.SetRts(true);

        Assert.True(transport.CurrentPins.Dtr);
        Assert.True(transport.CurrentPins.Rts);
    }

    [Com0ComFact]
    public async Task ConcurrentCloseDuringWriteAndBreak_NeverLeaksRawObjectDisposedException()
    {
        var portA = Environment.GetEnvironmentVariable(Com0ComFactAttribute.PortAEnvVar)!;

        for (var i = 0; i < 10; i++)
        {
            await using var transport = new SerialPortStreamTransport();
            await transport.OpenAsync(portA, new SerialConfig(BaudRate: 115200));

            var payload = new byte[256];
            var writeTask = Task.Run(async () =>
            {
                try
                {
                    await transport.WriteAsync(payload);
                }
                catch (SerialTransportException ex) when (ex.Kind is SerialErrorKind.PortNotFound or SerialErrorKind.WriteFailed or SerialErrorKind.DeviceRemoved)
                {
                    // Expected classified exception when racing with CloseAsync.
                }
            });

            var breakTask = Task.Run(async () =>
            {
                try
                {
                    await transport.SendBreakAsync(durationMs: 25);
                }
                catch (SerialTransportException ex) when (ex.Kind is SerialErrorKind.PortNotFound or SerialErrorKind.DeviceRemoved)
                {
                    // Expected classified exception when racing with CloseAsync.
                }
            });

            var closeTask = transport.CloseAsync();
            await Task.WhenAll(writeTask, breakTask, closeTask);
        }
    }
}
