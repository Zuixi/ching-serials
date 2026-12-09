using ChingSerials.Core;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Shell;

public sealed record FocusPortPickerMessage;

public sealed record FocusSearchMessage;

public sealed record FocusSendComposerMessage;

public sealed record TogglePauseScrollMessage;

public sealed record ClearViewportMessage;

public sealed record ToggleConnectMessage;

public sealed record ToggleBusMonitorMessage;

public sealed record ToggleBusModbusDecoderMessage;

public sealed record BusModbusDecoderStateChangedMessage(bool IsOpen);

public sealed record OpenToolPanelMessage(string PanelId);

public sealed record ZoomViewportMessage(double DeltaPoints, bool Reset = false);

public sealed record SendControlKeyMessage(byte ControlByte);

public sealed record SyncFramingOptionsMessage;

public sealed record BusChannelAliasesChangedMessage;

public sealed record PopulateSendComposerMessage(
    string Payload,
    PayloadFormat Format,
    LineEndingKind LineEnding,
    string? ChecksumProviderId);

public sealed record TriggerQuickCommandSlotMessage(int Slot);

public sealed record SaveToQuickCommandMessage(SendRequest Draft);

public sealed record CreateQuickCommandFromDraftMessage(SendRequest Draft);

public sealed record ShowBannerMessage(
    string Title,
    string Message,
    InfoBarSeverity Severity = InfoBarSeverity.Error,
    bool AllowRetryConnect = false,
    Guid? SwitchToTabId = null);

public sealed class RequestComposerSnapshotMessage : RequestMessage<SendRequest?>;
