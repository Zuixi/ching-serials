using ChingSerials.App.Services;
using ChingSerials.Core;
using ChingSerials.Core.Storage;

namespace ChingSerials.App.Shell;

public static class ErrorMessageMapper
{
    public static string FormatSerialError(
        ILocalizationService loc,
        SerialErrorKind kind,
        string? portName = null,
        string? detail = null)
    {
        var portLabel = string.IsNullOrWhiteSpace(portName) ? "COM" : portName;

        return kind switch
        {
            SerialErrorKind.PortBusy => loc.Format("Error_PortBusy", portLabel),
            SerialErrorKind.AccessDenied => loc.Format("Error_AccessDenied", portLabel),
            SerialErrorKind.PortNotFound => loc.Format("Error_PortNotFound", portLabel),
            SerialErrorKind.DeviceRemoved => loc.Format("Error_DeviceRemoved", portLabel),
            SerialErrorKind.InvalidConfig => string.IsNullOrWhiteSpace(detail)
                ? loc.GetString("Error_InvalidConfig")
                : loc.Format("Error_InvalidConfigDetail", detail),
            SerialErrorKind.Timeout => loc.GetString("Error_Timeout"),
            SerialErrorKind.WriteFailed => loc.GetString("Error_WriteFailed"),
            SerialErrorKind.ReadFailed => loc.GetString("Error_ReadFailed"),
            _ => string.IsNullOrWhiteSpace(detail)
                ? loc.GetString("Error_Unknown")
                : loc.Format("Error_UnknownDetail", detail),
        };
    }

    public static string FormatStorageError(
        ILocalizationService loc,
        StorageErrorKind kind,
        string? detail = null,
        string? filePath = null)
    {
        var baseMessage = kind switch
        {
            StorageErrorKind.AccessDenied => loc.GetString("Error_StorageAccessDenied"),
            StorageErrorKind.DiskFull => loc.GetString("Error_StorageDiskFull"),
            StorageErrorKind.PathNotFound => loc.GetString("Error_StoragePathNotFound"),
            StorageErrorKind.InvalidFormat => loc.GetString("Error_StorageInvalidFormat"),
            _ => string.IsNullOrWhiteSpace(detail)
                ? loc.GetString("Error_StorageIoFailure")
                : loc.Format("Error_UnknownDetail", detail),
        };

        return string.IsNullOrWhiteSpace(filePath)
            ? baseMessage
            : loc.Format("Error_StorageWithFileFormat", baseMessage, filePath);
    }
}
