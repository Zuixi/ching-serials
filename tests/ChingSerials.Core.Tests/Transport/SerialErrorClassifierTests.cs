using ChingSerials.Core.Transport;
using Xunit;

namespace ChingSerials.Core.Tests.Transport;

public sealed class SerialErrorClassifierTests
{
    [Fact]
    public void Classify_MapsCoreExceptionsCorrectly()
    {
        Assert.Equal(SerialErrorKind.PortNotFound, SerialErrorClassifier.Classify(new FileNotFoundException()));
        Assert.Equal(SerialErrorKind.PortNotFound, SerialErrorClassifier.Classify(new DirectoryNotFoundException()));
        Assert.Equal(SerialErrorKind.InvalidConfig, SerialErrorClassifier.Classify(new ArgumentOutOfRangeException("BaudRate")));
        Assert.Equal(SerialErrorKind.InvalidConfig, SerialErrorClassifier.Classify(new ArgumentException("Bad parity")));
        Assert.Equal(SerialErrorKind.Timeout, SerialErrorClassifier.Classify(new TimeoutException()));
        Assert.Equal(
            SerialErrorKind.PortBusy,
            SerialErrorClassifier.Classify(new SerialTransportException(SerialErrorKind.PortBusy, "Busy")));
    }

    [Fact]
    public void Classify_UnauthorizedAccess_DistinguishesPortBusyAccessDeniedAndDeviceRemoved()
    {
        var ex = new UnauthorizedAccessException("Access denied");

        Assert.Equal(SerialErrorKind.PortBusy, SerialErrorClassifier.Classify(ex, duringActiveIo: false, portStillExists: true));
        Assert.Equal(SerialErrorKind.AccessDenied, SerialErrorClassifier.Classify(ex, duringActiveIo: false, portStillExists: false));
        Assert.Equal(SerialErrorKind.DeviceRemoved, SerialErrorClassifier.Classify(ex, duringActiveIo: true));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070016), SerialErrorKind.DeviceRemoved)] // ERROR_BAD_COMMAND (22)
    [InlineData(unchecked((int)0x8007001F), SerialErrorKind.DeviceRemoved)] // ERROR_GEN_FAILURE (31)
    [InlineData(unchecked((int)0x8007048F), SerialErrorKind.DeviceRemoved)] // ERROR_DEVICE_NOT_CONNECTED (1167)
    [InlineData(unchecked((int)0x800703E3), SerialErrorKind.DeviceRemoved)] // ERROR_OPERATION_ABORTED (995)
    [InlineData(unchecked((int)0x80070057), SerialErrorKind.InvalidConfig)] // ERROR_INVALID_PARAMETER (87)
    [InlineData(unchecked((int)0x80070079), SerialErrorKind.Timeout)]       // ERROR_SEM_TIMEOUT (121)
    public void Classify_IoExceptionWin32HResult_MapsToExpectedKind(int hResult, SerialErrorKind expected)
    {
        var ioEx = new IOException("Win32 I/O error", hResult);
        Assert.Equal(expected, SerialErrorClassifier.Classify(ioEx, duringActiveIo: true));
    }

    [Fact]
    public void Classify_GenericIoExceptionDuringActiveIo_DistinguishesReadVsWrite()
    {
        var ioEx = new IOException("Generic error");

        Assert.Equal(SerialErrorKind.ReadFailed, SerialErrorClassifier.Classify(ioEx, duringActiveIo: true, isWrite: false));
        Assert.Equal(SerialErrorKind.WriteFailed, SerialErrorClassifier.Classify(ioEx, duringActiveIo: true, isWrite: true));
    }
}
