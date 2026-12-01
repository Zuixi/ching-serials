using System.Text;
using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Transport;

public sealed class ReadOnlySerialTransportDecoratorTests
{
    [Fact]
    public async Task OpenAsync_StripsDtrRtsAndFlowControl()
    {
        var inner = new LoopbackSerialTransport { EchoWrites = false };
        await using var decorator = new ReadOnlySerialTransportDecorator(inner);

        await decorator.OpenAsync(
            "COM5",
            new SerialConfig(
                BaudRate: 115200,
                FlowControl: SerialFlowControl.RtsCtsXonXoff,
                InitialDtr: true,
                InitialRts: true));

        Assert.True(decorator.IsOpen);
        Assert.Equal("COM5", decorator.PortName);
        Assert.False(inner.ActiveConfig.InitialDtr);
        Assert.False(inner.ActiveConfig.InitialRts);
        Assert.Equal(SerialFlowControl.None, inner.ActiveConfig.FlowControl);
        Assert.False(decorator.CurrentPins.Dtr);
        Assert.False(decorator.CurrentPins.Rts);
    }

    [Fact]
    public async Task WriteAndPinMutationOperations_ThrowInvalidOperation()
    {
        var inner = new LoopbackSerialTransport { EchoWrites = false };
        await using var decorator = new ReadOnlySerialTransportDecorator(inner);
        await decorator.OpenAsync("COM5", new SerialConfig());

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await decorator.WriteAsync(new byte[] { 0x01 }));
        Assert.Throws<InvalidOperationException>(() => decorator.SetDtr(true));
        Assert.Throws<InvalidOperationException>(() => decorator.SetRts(true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => decorator.SendBreakAsync());

        Assert.Empty(inner.GetWrittenChunksSnapshot());
        Assert.Equal(0, inner.BreakCount);
    }

    [Fact]
    public async Task ReadAsync_ForwardsIncomingBytes()
    {
        var inner = new LoopbackSerialTransport { EchoWrites = false };
        await using var decorator = new ReadOnlySerialTransportDecorator(inner);
        await decorator.OpenAsync("COM5", new SerialConfig());

        inner.InjectRx(Encoding.ASCII.GetBytes("sniffed"));

        var buffer = new byte[32];
        var read = await decorator.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal("sniffed", Encoding.ASCII.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task Factory_WrapsEveryCreatedTransport()
    {
        var created = new List<LoopbackSerialTransport>();
        var factory = new ReadOnlySerialTransportFactory(new FuncTransportFactory(() =>
        {
            var transport = new LoopbackSerialTransport { EchoWrites = false };
            created.Add(transport);
            return transport;
        }));

        var first = factory.Create();
        var second = factory.Create();

        Assert.IsType<ReadOnlySerialTransportDecorator>(first);
        Assert.IsType<ReadOnlySerialTransportDecorator>(second);
        Assert.NotSame(first, second);
        Assert.Equal(2, created.Count);

        await first.DisposeAsync();
        await second.DisposeAsync();
    }

    private sealed class FuncTransportFactory(Func<ISerialTransport> create) : ISerialTransportFactory
    {
        public ISerialTransport Create() => create();
    }
}
