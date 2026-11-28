namespace ChingSerials.Core.Transport;

public static class SerialErrorClassifier
{
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorBadCommand = 22;
    private const int ErrorGenFailure = 31;
    private const int ErrorSharingViolation = 32;
    private const int ErrorInvalidParameter = 87;
    private const int ErrorSemTimeout = 121;
    private const int ErrorBadPathname = 161;
    private const int ErrorNoSuchDevice = 433;
    private const int ErrorOperationAborted = 995;
    private const int ErrorDeviceNotConnected = 1167;

    public static SerialErrorKind Classify(
        Exception exception,
        bool duringActiveIo = false,
        bool isWrite = false,
        bool? portStillExists = null)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is SerialTransportException transportException)
        {
            return transportException.Kind;
        }

        if (exception is TimeoutException)
        {
            return SerialErrorKind.Timeout;
        }

        if (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return SerialErrorKind.PortNotFound;
        }

        if (exception is ArgumentOutOfRangeException or ArgumentException)
        {
            return SerialErrorKind.InvalidConfig;
        }

        if (exception is UnauthorizedAccessException)
        {
            if (duringActiveIo)
            {
                return SerialErrorKind.DeviceRemoved;
            }

            var win32 = ExtractWin32Error(exception.HResult);
            if (win32 == ErrorSharingViolation || portStillExists == true)
            {
                return SerialErrorKind.PortBusy;
            }

            return SerialErrorKind.AccessDenied;
        }

        if (exception is ObjectDisposedException)
        {
            return duringActiveIo ? SerialErrorKind.DeviceRemoved : SerialErrorKind.PortNotFound;
        }

        if (exception is IOException ioEx)
        {
            return ClassifyIoException(ioEx, duringActiveIo, isWrite, portStillExists);
        }

        if (exception is InvalidOperationException)
        {
            return duringActiveIo
                ? (isWrite ? SerialErrorKind.WriteFailed : SerialErrorKind.ReadFailed)
                : SerialErrorKind.InvalidConfig;
        }

        return SerialErrorKind.Unknown;
    }

    private static SerialErrorKind ClassifyIoException(
        IOException ioEx,
        bool duringActiveIo,
        bool isWrite,
        bool? portStillExists)
    {
        var win32 = ExtractWin32Error(ioEx.HResult);

        switch (win32)
        {
            case ErrorFileNotFound:
            case ErrorPathNotFound:
            case ErrorBadPathname:
                return duringActiveIo ? SerialErrorKind.DeviceRemoved : SerialErrorKind.PortNotFound;

            case ErrorAccessDenied:
                if (duringActiveIo)
                {
                    return SerialErrorKind.DeviceRemoved;
                }

                return portStillExists == true ? SerialErrorKind.PortBusy : SerialErrorKind.AccessDenied;

            case ErrorSharingViolation:
                return duringActiveIo ? SerialErrorKind.DeviceRemoved : SerialErrorKind.PortBusy;

            case ErrorBadCommand:
            case ErrorGenFailure:
            case ErrorNoSuchDevice:
            case ErrorOperationAborted:
            case ErrorDeviceNotConnected:
                return SerialErrorKind.DeviceRemoved;

            case ErrorInvalidParameter:
                return SerialErrorKind.InvalidConfig;

            case ErrorSemTimeout:
                return SerialErrorKind.Timeout;

            default:
                if (duringActiveIo)
                {
                    return isWrite ? SerialErrorKind.WriteFailed : SerialErrorKind.ReadFailed;
                }

                return SerialErrorKind.Unknown;
        }
    }

    private static int? ExtractWin32Error(int hResult)
    {
        // Standard Win32 HRESULTs use facility 7 (0x8007xxxx) or raw positive Win32 error codes.
        if ((hResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            return hResult & 0xFFFF;
        }

        if (hResult > 0 && hResult <= 0xFFFF)
        {
            return hResult;
        }

        return null;
    }
}
