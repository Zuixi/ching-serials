using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed partial class ReceiveViewportViewModel
{
    private readonly LineEndingMismatchDetector _lineEndingDetector = new();
    private bool _lineEndingHintDismissed;
    private bool _isUpdatingLineEndingHint;
    private long _lastLineEndingObservedSeqId;

    [ObservableProperty]
    public partial bool ShowLineEndingHint { get; set; }

    [ObservableProperty]
    public partial string LineEndingHintTitle { get; set; }

    [ObservableProperty]
    public partial string LineEndingHintMessage { get; set; }

    public bool CanSwitchLineEndingToCr =>
        _workspace is ISessionWorkspace { SendLineEnding: LineEndingKind.CrLf };

    [RelayCommand]
    public void SwitchLineEndingToCr()
    {
        if (_workspace is ISessionWorkspace serial)
        {
            serial.SetUserSendLineEnding(LineEndingKind.Cr, persistImmediately: true);
        }

        HideLineEndingHintProgrammatically();
    }

    partial void OnShowLineEndingHintChanged(bool value)
    {
        if (!value && !_isInitializing && !_isUpdatingLineEndingHint)
        {
            _lineEndingHintDismissed = true;
            _lineEndingDetector.Reset();
        }
    }

    private bool IsLineEndingDetectionActive =>
        !_lineEndingHintDismissed
        && !ShowLineEndingHint
        && ViewMode == ReceiveViewMode.Text
        && _workspace is ISessionWorkspace;

    private void ObserveLineEndingFrames(IReadOnlyList<DataFrame> rawFrames)
    {
        if (!IsLineEndingDetectionActive)
        {
            return;
        }

        for (var i = 0; i < rawFrames.Count; i++)
        {
            var frame = rawFrames[i];
            if (frame.SequenceId <= _lastLineEndingObservedSeqId)
            {
                continue;
            }

            _lastLineEndingObservedSeqId = frame.SequenceId;
            if (_lineEndingDetector.Observe(in frame))
            {
                OnPropertyChanged(nameof(CanSwitchLineEndingToCr));
                RefreshLineEndingHintText();
                ShowLineEndingHint = true;
                return;
            }
        }
    }

    private void RefreshLineEndingHintText()
    {
        LineEndingHintTitle = _localization.GetString("ReceiveViewport_LineEndingHintTitle");
        LineEndingHintMessage = _localization.GetString(
            CanSwitchLineEndingToCr
                ? "ReceiveViewport_LineEndingHintMessage"
                : "ReceiveViewport_LineEndingHintMessageExternal");
    }

    private void ResetLineEndingHintState(bool resetWatermark)
    {
        _lineEndingHintDismissed = false;
        if (resetWatermark)
        {
            _lastLineEndingObservedSeqId = 0;
        }

        HideLineEndingHintProgrammatically();
    }

    private void HideLineEndingHintProgrammatically()
    {
        _lineEndingDetector.Reset();
        if (!ShowLineEndingHint)
        {
            return;
        }

        _isUpdatingLineEndingHint = true;
        try
        {
            ShowLineEndingHint = false;
        }
        finally
        {
            _isUpdatingLineEndingHint = false;
        }
    }

    private void OnSessionSendLineEndingChanged(object? sender, LineEndingKind lineEnding) =>
        _dispatcher.Enqueue(() =>
        {
            if (_disposed)
            {
                return;
            }

            // Re-arm hint eligibility when the user switches devices or changes line ending.
            _lineEndingHintDismissed = false;
            OnPropertyChanged(nameof(CanSwitchLineEndingToCr));
            RefreshLineEndingHintText();
            if (lineEnding != LineEndingKind.CrLf)
            {
                HideLineEndingHintProgrammatically();
            }
            else
            {
                _lineEndingDetector.Reset();
            }
        });
}
