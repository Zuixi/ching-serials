using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using ScottPlot;
using ScottPlot.Interactivity;
using SkiaSharp;

namespace ChingSerials.App.Blocks.Waveform;

/// <summary>
/// Single-flight off-thread renderer that exclusively owns a <see cref="Plot"/>, its
/// <see cref="UserInputProcessor"/>, an offscreen <see cref="SKSurface"/>, and a private two-slot
/// pixel buffer pair. All mutations, data pulls, pan/zoom interactions, crosshair lookups, PNG
/// exports, and Skia rasterization run serially on one background worker so the WinUI UI thread
/// never executes Skia rendering or blocks on plot/data locks.
/// </summary>
internal sealed class WaveformRenderWorker : IDisposable
{
    internal const int MinPixelDimension = 1;
    internal const int MaxPixelDimension = 4096;

    private readonly Plot _plot;
    private readonly Multiplot _multiplot;
    private readonly WorkerPlotControlAdapter _controlAdapter;
    private readonly UserInputProcessor _inputProcessor;
    private readonly Func<Plot, bool>? _onDataTick;
    private readonly Func<Plot, float, PlotFrameSnapshot> _buildSnapshot;
    private readonly Action _onFrameReady;
    private readonly Func<double, CrosshairReadoutSnapshot>? _onCrosshairQuery;
    private readonly Action? _onCrosshairReadoutReady;
    private readonly Action<Exception>? _onWorkerFaulted;
    private readonly Action<Pixel>? _onShowContextMenu;

    private readonly ConcurrentQueue<Action<Plot, UserInputProcessor>> _commands = new();
    private readonly ConcurrentQueue<TaskCompletionSource> _pendingExports = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _presentLock = new();
    private readonly CancellationTokenSource _cts = new();

    private SKSurface? _surface;
    private int _surfaceWidth;
    private int _surfaceHeight;
    private int _lastRenderedWidth;
    private int _lastRenderedHeight;
    private float _lastRenderedScale = 1.0f;

    private int _targetWidth;
    private int _targetHeight;
    private float _targetScale = 1.0f;
    private int _signaled;
    private int _renderDirty;
    private int _dataTickPending;
    private int _suspended;
    private int _disposed;
    private int _faulted;
    private long _completedRenderCount;
    private long _bufferAllocationCount;

    private long _pendingCrosshairXBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private int _crosshairActive;
    private int _crosshairDirty;

    private byte[]? _readyBuffer;
    private byte[]? _spareBuffer;
    private int _readyWidth;
    private int _readyHeight;
    private int _readyByteLength;
    private PlotFrameSnapshot _readySnapshot = PlotFrameSnapshot.Empty;
    private CrosshairReadoutSnapshot? _readyCrosshair;

    public WaveformRenderWorker(
        Func<Plot, bool>? onDataTick,
        Func<Plot, float, PlotFrameSnapshot> buildSnapshot,
        Action onFrameReady,
        Action<Pixel>? onShowContextMenu = null,
        Func<double, CrosshairReadoutSnapshot>? onCrosshairQuery = null,
        Action? onCrosshairReadoutReady = null,
        Action<Exception>? onWorkerFaulted = null)
    {
        ArgumentNullException.ThrowIfNull(buildSnapshot);
        ArgumentNullException.ThrowIfNull(onFrameReady);

        _onDataTick = onDataTick;
        _buildSnapshot = buildSnapshot;
        _onFrameReady = onFrameReady;
        _onShowContextMenu = onShowContextMenu;
        _onCrosshairQuery = onCrosshairQuery;
        _onCrosshairReadoutReady = onCrosshairReadoutReady;
        _onWorkerFaulted = onWorkerFaulted;

        _plot = new Plot();
        _multiplot = new Multiplot(_plot);
        _controlAdapter = new WorkerPlotControlAdapter(this);
        _plot.PlotControl = _controlAdapter;
        _inputProcessor = new UserInputProcessor(_controlAdapter);

        var shutdownToken = _cts.Token;
        _ = Task.Run(() => RunLoopAsync(shutdownToken));
    }

    public long CompletedRenderCount => Volatile.Read(ref _completedRenderCount);

    public long BufferAllocationCount => Volatile.Read(ref _bufferAllocationCount);

    public bool IsFaulted => Volatile.Read(ref _faulted) != 0;

    public float CurrentDisplayScale => Volatile.Read(ref _targetScale);

    public void SetViewportSize(int pixelWidth, int pixelHeight, float displayScale)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var clampedScale = float.IsFinite(displayScale) && displayScale > 0 ? displayScale : 1.0f;
        var clampedW = pixelWidth <= 0 ? 0 : Math.Max(MinPixelDimension, pixelWidth);
        var clampedH = pixelHeight <= 0 ? 0 : Math.Max(MinPixelDimension, pixelHeight);
        if (clampedW > MaxPixelDimension || clampedH > MaxPixelDimension)
        {
            var downscale = Math.Min(
                (double)MaxPixelDimension / Math.Max(1, clampedW),
                (double)MaxPixelDimension / Math.Max(1, clampedH));
            clampedW = Math.Clamp((int)Math.Round(clampedW * downscale), MinPixelDimension, MaxPixelDimension);
            clampedH = Math.Clamp((int)Math.Round(clampedH * downscale), MinPixelDimension, MaxPixelDimension);
            clampedScale = Math.Max(0.01f, (float)(clampedScale * downscale));
        }

        var changed = Volatile.Read(ref _targetWidth) != clampedW
            || Volatile.Read(ref _targetHeight) != clampedH
            || MathF.Abs(Volatile.Read(ref _targetScale) - clampedScale) > 0.001f;

        Volatile.Write(ref _targetWidth, clampedW);
        Volatile.Write(ref _targetHeight, clampedH);
        Volatile.Write(ref _targetScale, clampedScale);

        if (changed && clampedW > 0 && clampedH > 0)
        {
            RequestRender();
        }
    }

    public void SetSuspended(bool suspended)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var previous = Interlocked.Exchange(ref _suspended, suspended ? 1 : 0);
        if (suspended)
        {
            Volatile.Write(ref _dataTickPending, 0);
            Volatile.Write(ref _renderDirty, 0);
            ClearCrosshairQuery();
            return;
        }

        if (previous != 0)
        {
            RequestRender();
        }
    }

    public void EnqueueCommand(Action<Plot, UserInputProcessor> action, bool requestRender = true)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _commands.Enqueue(action);
        if (requestRender)
        {
            Volatile.Write(ref _renderDirty, 1);
        }

        SignalWorker();
    }

    public void RequestDataTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _suspended) != 0)
        {
            return;
        }

        Volatile.Write(ref _dataTickPending, 1);
        SignalWorker();
    }

    public void RequestRender()
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _suspended) != 0)
        {
            return;
        }

        Volatile.Write(ref _renderDirty, 1);
        SignalWorker();
    }

    public void RequestCrosshairQuery(double dataX)
    {
        if (Volatile.Read(ref _disposed) != 0
            || Volatile.Read(ref _suspended) != 0
            || !double.IsFinite(dataX)
            || _onCrosshairQuery is null)
        {
            return;
        }

        Volatile.Write(ref _pendingCrosshairXBits, BitConverter.DoubleToInt64Bits(dataX));
        Volatile.Write(ref _crosshairActive, 1);
        Volatile.Write(ref _crosshairDirty, 1);
        SignalWorker();
    }

    public void ClearCrosshairQuery()
    {
        Volatile.Write(ref _crosshairActive, 0);
        Volatile.Write(ref _crosshairDirty, 0);
        lock (_presentLock)
        {
            _readyCrosshair = null;
        }
    }

    public bool TryTakeCrosshairReadout(out CrosshairReadoutSnapshot? readout)
    {
        lock (_presentLock)
        {
            readout = _readyCrosshair;
            _readyCrosshair = null;
            return readout is not null;
        }
    }

    public Task SavePngAsync(string filePath, int width, int height, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return Task.FromCanceled(ct.IsCancellationRequested ? ct : new CancellationToken(canceled: true));
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingExports.Enqueue(tcs);

        EnqueueCommand(
            (plot, _) =>
            {
                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    tcs.TrySetCanceled(ct.IsCancellationRequested ? ct : CancellationToken.None);
                    return;
                }

                try
                {
                    plot.SavePng(filePath, width, height);
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
                finally
                {
                    PruneCompletedExports();
                }
            },
            requestRender: false);

        if (Volatile.Read(ref _disposed) != 0)
        {
            tcs.TrySetCanceled(ct.IsCancellationRequested ? ct : CancellationToken.None);
        }

        return tcs.Task;
    }

    public bool TryTakeReadyFrame(
        out byte[]? buffer,
        out int width,
        out int height,
        out int byteLength,
        out PlotFrameSnapshot snapshot)
    {
        lock (_presentLock)
        {
            if (_readyBuffer is null || _readyWidth <= 0 || _readyHeight <= 0 || _readyByteLength <= 0)
            {
                buffer = null;
                width = 0;
                height = 0;
                byteLength = 0;
                snapshot = PlotFrameSnapshot.Empty;
                return false;
            }

            buffer = _readyBuffer;
            width = _readyWidth;
            height = _readyHeight;
            byteLength = _readyByteLength;
            snapshot = _readySnapshot;
            _readyBuffer = null;
            return true;
        }
    }

    public void ReturnBuffer(byte[] buffer)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        lock (_presentLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            if (_spareBuffer is null || buffer.Length >= _spareBuffer.Length)
            {
                _spareBuffer = buffer;
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            Volatile.Write(ref _disposed, 1);
            _cts.Cancel();
        }

        ReleaseBuffers();
    }

    private void SignalWorker()
    {
        if (Interlocked.Exchange(ref _signaled, 1) != 0)
        {
            return;
        }

        lock (_lifecycleLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            try
            {
                _wakeSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signaled; safe to ignore.
            }
        }
    }

    private void MarkRenderDirtyFromWorker() => Volatile.Write(ref _renderDirty, 1);

    private void NotifyContextMenuFromWorker(Pixel position) => _onShowContextMenu?.Invoke(position);

    private async Task RunLoopAsync(CancellationToken shutdownToken)
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                await _wakeSignal.WaitAsync(shutdownToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _signaled, 0);

                if (Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                // Always drain pending state/input commands even while suspended so plot config
                // stays synchronized with ViewModel properties across tab switches.
                while (_commands.TryDequeue(out var command))
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        break;
                    }

                    try
                    {
                        command(_plot, _inputProcessor);
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning($"[ChingSerials.App] Waveform worker command failed: {ex.Message}");
                    }
                }

                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _suspended) != 0)
                {
                    Volatile.Write(ref _dataTickPending, 0);
                    continue;
                }

                var needRender = Interlocked.Exchange(ref _renderDirty, 0) != 0;
                var dataChanged = false;

                if (Interlocked.Exchange(ref _dataTickPending, 0) != 0 && _onDataTick is not null)
                {
                    try
                    {
                        dataChanged = _onDataTick(_plot);
                        if (dataChanged)
                        {
                            needRender = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        Trace.TraceWarning($"[ChingSerials.App] Waveform data tick failed: {ex.Message}");
                    }
                }

                // Compute crosshair readouts off the UI thread with zero lock contention.
                if (Volatile.Read(ref _crosshairActive) != 0
                    && _onCrosshairQuery is not null
                    && (Interlocked.Exchange(ref _crosshairDirty, 0) != 0 || dataChanged))
                {
                    var x = BitConverter.Int64BitsToDouble(Volatile.Read(ref _pendingCrosshairXBits));
                    if (double.IsFinite(x))
                    {
                        var readout = _onCrosshairQuery(x);
                        lock (_presentLock)
                        {
                            if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _crosshairActive) != 0)
                            {
                                _readyCrosshair = readout;
                            }
                        }

                        _onCrosshairReadoutReady?.Invoke();
                    }
                }

                var width = Volatile.Read(ref _targetWidth);
                var height = Volatile.Read(ref _targetHeight);
                var scale = Volatile.Read(ref _targetScale);
                if (width <= 0 || height <= 0)
                {
                    continue;
                }

                if (width != _lastRenderedWidth
                    || height != _lastRenderedHeight
                    || MathF.Abs(scale - _lastRenderedScale) > 0.001f)
                {
                    needRender = true;
                }

                if (Interlocked.Exchange(ref _renderDirty, 0) != 0)
                {
                    needRender = true;
                }

                if (!needRender)
                {
                    continue;
                }

                RenderFrame(width, height, scale);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _faulted, 1);
            Trace.TraceError($"[ChingSerials.App] Waveform render worker faulted: {ex}");
            try
            {
                _onWorkerFaulted?.Invoke(ex);
            }
            catch (Exception callbackEx)
            {
                Trace.TraceError($"[ChingSerials.App] Waveform fault callback threw: {callbackEx}");
            }
        }
        finally
        {
            _plot.PlotControl = null;
            _surface?.Dispose();
            _surface = null;

            while (_pendingExports.TryDequeue(out var pending))
            {
                pending.TrySetCanceled(shutdownToken);
            }

            ReleaseBuffers();

            lock (_lifecycleLock)
            {
                Volatile.Write(ref _disposed, 1);
                _cts.Dispose();
                _wakeSignal.Dispose();
            }
        }
    }

    private void RenderFrame(int width, int height, float scale)
    {
        if (_surface is null || _surfaceWidth != width || _surfaceHeight != height)
        {
            _surface?.Dispose();
            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _surface = SKSurface.Create(info);
            _surfaceWidth = width;
            _surfaceHeight = height;
        }

        if (_surface is null)
        {
            return;
        }

        var canvas = _surface.Canvas;
        canvas.ResetMatrix();
        var saveCount = canvas.Save();
        try
        {
            _plot.ScaleFactor = scale;
            _multiplot.Render(_surface);
        }
        finally
        {
            canvas.RestoreToCount(saveCount);
        }

        _lastRenderedWidth = width;
        _lastRenderedHeight = height;
        _lastRenderedScale = scale;

        var byteLength = width * height * 4;
        var buffer = RentBuffer(byteLength);
        var copied = false;
        try
        {
            using var pixmap = _surface.PeekPixels();
            var pixelsPtr = pixmap.GetPixels();
            if (pixelsPtr != IntPtr.Zero)
            {
                Marshal.Copy(pixelsPtr, buffer, 0, byteLength);
                copied = true;
            }
        }
        finally
        {
            if (!copied)
            {
                ReturnBuffer(buffer);
            }
        }

        if (!copied)
        {
            return;
        }

        var snapshot = _buildSnapshot(_plot, scale);
        var publishBuffer = false;
        lock (_presentLock)
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                if (_readyBuffer is not null && (_spareBuffer is null || _readyBuffer.Length >= _spareBuffer.Length))
                {
                    _spareBuffer = _readyBuffer;
                }

                _readyBuffer = buffer;
                _readyWidth = width;
                _readyHeight = height;
                _readyByteLength = byteLength;
                _readySnapshot = snapshot;
                publishBuffer = true;
            }
        }

        if (publishBuffer)
        {
            Interlocked.Increment(ref _completedRenderCount);
            _onFrameReady();
        }
    }

    private byte[] RentBuffer(int byteLength)
    {
        lock (_presentLock)
        {
            if (_spareBuffer is not null && _spareBuffer.Length >= byteLength)
            {
                var reused = _spareBuffer;
                _spareBuffer = null;
                return reused;
            }
        }

        Interlocked.Increment(ref _bufferAllocationCount);
        return new byte[byteLength];
    }

    private void PruneCompletedExports()
    {
        while (_pendingExports.TryPeek(out var head) && head.Task.IsCompleted)
        {
            _pendingExports.TryDequeue(out _);
        }
    }

    private void ReleaseBuffers()
    {
        lock (_presentLock)
        {
            _readyBuffer = null;
            _spareBuffer = null;
            _readyCrosshair = null;
        }
    }

    private sealed class WorkerPlotControlAdapter(WaveformRenderWorker owner) : IPlotControl
    {
        public Plot Plot => owner._plot;

        public IMultiplot Multiplot
        {
            get => owner._multiplot;
            set { }
        }

        public UserInputProcessor UserInputProcessor => owner._inputProcessor;

        public IPlotMenu? Menu { get; set; }

        public GRContext? GRContext => null;

        public float DisplayScale
        {
            get => owner.CurrentDisplayScale;
            set { }
        }

        public float DetectDisplayScale() => owner.CurrentDisplayScale;

        public void Refresh() => owner.MarkRenderDirtyFromWorker();

        public void Reset() { }

        public void Reset(Plot plot) { }

        public void SetCursor(Cursor cursor) { }

        public void ShowContextMenu(Pixel position) => owner.NotifyContextMenuFromWorker(position);
    }
}
