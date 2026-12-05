using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Processing;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Blocks.ReceiveViewport;

public sealed class ContentAppendedEventArgs : EventArgs
{
    public static readonly ContentAppendedEventArgs TailOnly = new(layoutShiftExpected: false);

    public static readonly ContentAppendedEventArgs WithLayoutShift = new(layoutShiftExpected: true);

    private ContentAppendedEventArgs(bool layoutShiftExpected)
    {
        LayoutShiftExpected = layoutShiftExpected;
    }

    public bool LayoutShiftExpected { get; }

    public static ContentAppendedEventArgs For(bool layoutShiftExpected) =>
        layoutShiftExpected ? WithLayoutShift : TailOnly;
}

public sealed partial class ReceiveViewportViewModel
{
    [ObservableProperty]
    public partial bool IsScrollPaused { get; set; }

    [ObservableProperty]
    public partial bool IsAnchored { get; set; }

    [ObservableProperty]
    public partial int PendingNewCount { get; set; }

    [ObservableProperty]
    public partial string JumpToBottomText { get; set; }

    public bool ShowJumpToBottomPill => (IsScrollPaused || IsAnchored) && Items.Count > 0;

    public event EventHandler<ContentAppendedEventArgs>? ScrollToBottomRequested;

    public event EventHandler<ContentAppendedEventArgs>? PinToBottomRequested;

    public event EventHandler<int>? ScrollToIndexRequested;

    // Anchored state is owned by the view-layer AutoScrollController; it is the single writer.
    partial void OnIsAnchoredChanged(bool value)
    {
        if (!value)
        {
            PendingNewCount = 0;
        }

        UpdateJumpToBottomText();
        NotifyShowJumpToBottomPillIfChanged();
    }

    public void ToggleRowSelection(RenderedFrameItem item, bool multiSelect)
    {
        if (!multiSelect)
        {
            foreach (var existing in Items)
            {
                if (existing.IsSelected && existing.SequenceId != item.SequenceId)
                {
                    existing.IsSelected = false;
                }
            }

            _selectedSequenceIds.Clear();
        }

        item.IsSelected = !item.IsSelected;
        if (item.IsSelected)
        {
            _selectedSequenceIds.Add(item.SequenceId);
        }
        else
        {
            _selectedSequenceIds.Remove(item.SequenceId);
        }
    }

    public bool CopySelectedRows()
    {
        if (_selectedSequenceIds.Count == 0)
        {
            return false;
        }

        var sb = new StringBuilder();
        var first = true;
        for (var i = 0; i < Items.Count; i++)
        {
            var item = Items[i];
            if (!_selectedSequenceIds.Contains(item.SequenceId))
            {
                continue;
            }

            if (!first)
            {
                sb.AppendLine();
            }

            sb.Append(item.FormatForCopy(ShowTimestamps));
            first = false;
        }

        if (sb.Length == 0)
        {
            return false;
        }

        _dialogService.CopyTextToClipboard(sb.ToString());
        return true;
    }

    [RelayCommand]
    public void TogglePauseScroll()
    {
        IsScrollPaused = !IsScrollPaused;
        if (!IsScrollPaused)
        {
            PendingNewCount = 0;
            EnsureBatchTimerRunning();
            PullDeltaFramesNow(notifyScroll: false);
            PinToBottomRequested?.Invoke(this, ContentAppendedEventArgs.WithLayoutShift);
        }

        UpdateJumpToBottomText();
        NotifyShowJumpToBottomPillIfChanged();
    }

    [RelayCommand]
    public void JumpToBottom()
    {
        IsScrollPaused = false;
        PendingNewCount = 0;
        EnsureBatchTimerRunning();
        PullDeltaFramesNow(notifyScroll: false);
        PinToBottomRequested?.Invoke(this, ContentAppendedEventArgs.WithLayoutShift);
        UpdateJumpToBottomText();
        NotifyShowJumpToBottomPillIfChanged();
    }

    [RelayCommand]
    public void ClearViewport()
    {
        _workspace.ClearFrames();
        Items.Clear();
        _selectedSequenceIds.Clear();
        _matchIndices.Clear();
        _currentMatchIndex = -1;
        PendingNewCount = 0;
        IsEmptyState = true;
        ShowGarbledHint = false;
        _garbledHintDismissed = false;
        _garbledSampleRawBytes = 0;
        _garbledSampleEscapedBytes = 0;
        _garbledSampleControlBytes = 0;
        _pumpEngine.ResetCursor(_workspace.Frames.LatestSequenceId, 0);
        UpdateMatchCountText();
        if (!IsScrollPaused)
        {
            PinToBottomRequested?.Invoke(this, ContentAppendedEventArgs.WithLayoutShift);
        }

        NotifyShowJumpToBottomPillIfChanged();

        if (_workspace.Recorder.IsRecording)
        {
            _messenger.Send(new ShowBannerMessage(
                _localization.GetString("Banner_InfoTitle"),
                _localization.GetString("ReceiveViewport_ClearWhileRecordingNotice"),
                InfoBarSeverity.Informational));
        }
    }

    [RelayCommand]
    public void CopyRow(RenderedFrameItem? item)
    {
        if (item is null)
        {
            return;
        }

        _dialogService.CopyTextToClipboard(item.FormatForCopy(ShowTimestamps));
    }

    [RelayCommand]
    public void CopyVisible()
    {
        if (Items.Count == 0)
        {
            return;
        }

        var sb = new StringBuilder(Items.Count * 48);
        for (var i = 0; i < Items.Count; i++)
        {
            if (i > 0)
            {
                sb.AppendLine();
            }

            sb.Append(Items[i].FormatForCopy(ShowTimestamps));
        }

        _dialogService.CopyTextToClipboard(sb.ToString());
    }

    [RelayCommand]
    public void DismissGarbledHint()
    {
        _garbledHintDismissed = true;
        ShowGarbledHint = false;
    }

    [RelayCommand]
    public void ZoomIn() => ApplyViewportZoom(1.0, reset: false);

    [RelayCommand]
    public void ZoomOut() => ApplyViewportZoom(-1.0, reset: false);

    [RelayCommand]
    public void ResetZoom() => ApplyViewportZoom(0.0, reset: true);

    [RelayCommand]
    public void OpenFontSettings() => _settingsWindowService.ShowAppearance();

    public void Receive(ClearViewportMessage message) => _dispatcher.Enqueue(ClearViewport);

    public void Receive(TogglePauseScrollMessage message) => _dispatcher.Enqueue(TogglePauseScroll);

    public void Receive(ZoomViewportMessage message) =>
        _dispatcher.Enqueue(() => ApplyViewportZoom(message.DeltaPoints, message.Reset));

    private void ApplyViewportZoom(double deltaPoints, bool reset)
    {
        var currentSize = _workspace.DisplayOptions.FontSize;
        var targetSize = reset ? 13.0 : Math.Clamp(Math.Round(currentSize + deltaPoints), 10.0, 24.0);
        if (Math.Abs(targetSize - currentSize) < 0.05)
        {
            return;
        }

        _workspace.UpdateDisplayOptions(d => d with { FontSize = targetSize });
        ScheduleZoomPersist(targetSize);
    }

    public async Task CancelPendingZoomPersistenceAsync()
    {
        CancelPendingZoomPersistCts();
        try
        {
            await _pendingZoomPersistTask;
        }
        catch (Exception ex) when (ex is OperationCanceledException or StorageException or ObjectDisposedException)
        {
            // Non-fatal; caller writes the authoritative settings snapshot next.
        }
    }

    private void ScheduleZoomPersist(double fontSize)
    {
        if (_disposed)
        {
            return;
        }

        CancelPendingZoomPersistCts();
        var cts = new CancellationTokenSource();
        _zoomPersistCts = cts;
        _pendingZoomPersistSize = fontSize;
        var persistTask = PersistZoomDebouncedAsync(fontSize, cts.Token);
        _pendingZoomPersistTask = persistTask;
        persistTask.Forget();
    }

    private void CancelPendingZoomPersistCts()
    {
        _pendingZoomPersistSize = null;
        var previous = Interlocked.Exchange(ref _zoomPersistCts, null);
        if (previous is not null)
        {
            try
            {
                previous.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore concurrent disposal.
            }

            previous.Dispose();
        }
    }

    private async Task PersistZoomDebouncedAsync(double fontSize, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ZoomPersistDebounceMs, ct);
            if (_disposed
                || ct.IsCancellationRequested
                || Math.Abs(_workspace.DisplayOptions.FontSize - fontSize) >= 0.05
                || Math.Abs(_settingsStore.Current.ViewportFontSize - fontSize) < 0.05)
            {
                return;
            }

            await _settingsStore.SaveAsync(_settingsStore.Current with { ViewportFontSize = fontSize }, ct);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer zoom step or disposal.
        }
        catch (StorageException ex)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed persisting viewport zoom: {ex.Message}");
        }
    }

    private void UpdateFontReadouts()
    {
        var rounded = (int)Math.Round(Math.Clamp(ViewportFontSize, 10.0, 24.0));
        ViewportFontSizeText = string.Create(CultureInfo.InvariantCulture, $"{rounded} pt");
        ViewportFontFamilyLabel = string.IsNullOrWhiteSpace(ViewportFontFamily)
            ? _localization.GetString("Settings_FontFamilyDefaultShort")
            : ViewportFontFamily;
    }

    private void UpdateGarbledDetection(int rawBytes, int escapedBytes, int controlBytes)
    {
        if (ViewMode != ReceiveViewMode.Text || _garbledHintDismissed || rawBytes <= 0)
        {
            return;
        }

        _garbledSampleRawBytes += rawBytes;
        _garbledSampleEscapedBytes += escapedBytes;
        _garbledSampleControlBytes += controlBytes;

        if (GarbledDataDetector.LooksLikeBaudMismatch(
            (int)Math.Min(int.MaxValue, _garbledSampleRawBytes),
            (int)Math.Min(int.MaxValue, _garbledSampleEscapedBytes),
            (int)Math.Min(int.MaxValue, _garbledSampleControlBytes)))
        {
            ShowGarbledHint = true;
        }
    }

    private void UpdateJumpToBottomText()
    {
        JumpToBottomText = PendingNewCount > 0
            ? _localization.Format("ReceiveViewport_JumpToBottomFormat", PendingNewCount)
            : _localization.GetString("ReceiveViewport_JumpToBottomSimple");
    }
}
