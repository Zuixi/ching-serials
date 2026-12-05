using ChingSerials.Core;

namespace ChingSerials.App.Shell;

public sealed record DisplayOptions(
    ReceiveViewMode ViewMode = ReceiveViewMode.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    bool ShowTimestamps = true,
    bool ParseAnsiColors = true,
    bool ShowTxFrames = true,
    double FontSize = 13.0,
    byte BusChannelFilter = 0,
    string FontFamily = "");
