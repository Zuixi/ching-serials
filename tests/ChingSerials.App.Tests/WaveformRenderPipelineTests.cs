using System.Diagnostics;
using System.Text;
using ChingSerials.App.Blocks.Waveform;
using ChingSerials.Core;
using ChingSerials.Core.Waveform;
using ScottPlot;
using ScottPlot.Interactivity.UserActions;
using Xunit;

namespace ChingSerials.App.Tests;

public sealed class WaveformRenderPipelineTests
{
    [Theory]
    [InlineData(1.0f, 150.0, 100.0, 15.0, 20.0, 220.0)]
    [InlineData(1.5f, 100.0, 80.0, 15.0, 13.333333333333334, 146.66666666666666)]
    [InlineData(2.0f, 100.0, 60.0, 17.5, 10.0, 110.0)]
    public void PlotFrameSnapshot_TryMapDipToDataX_MapsAcrossDpiScales(
        float scale,
        double xDip,
        double yDip,
        double expectedDataX,
        double expectedTopDip,
        double expectedBottomDip)
    {
        var snapshot = new PlotFrameSnapshot(
            DataRect: new PixelRect(left: 50, right: 250, bottom: 220, top: 20),
            XMin: 10.0,
            XMax: 20.0,
            DisplayScale: scale,
            ChannelCount: 1,
            LatestValues: [1.0],
            HasLatestValue: [true]);

        var mapped = snapshot.TryMapDipToDataX(xDip, yDip, out var dataX, out var topDip, out var bottomDip);

        Assert.True(mapped);
        Assert.Equal(expectedDataX, dataX, precision: 5);
        Assert.Equal(expectedTopDip, topDip, precision: 5);
        Assert.Equal(expectedBottomDip, bottomDip, precision: 5);
    }

    [Fact]
    public void PlotFrameSnapshot_TryMapDipToDataX_RejectsOutsideEmptyOrNonFinite()
    {
        var snapshot = new PlotFrameSnapshot(
            DataRect: new PixelRect(left: 50, right: 250, bottom: 220, top: 20),
            XMin: 10.0,
            XMax: 20.0,
            DisplayScale: 1.0f,
            ChannelCount: 0,
            LatestValues: [],
            HasLatestValue: []);

        Assert.False(snapshot.TryMapDipToDataX(10, 100, out _, out _, out _));
        Assert.False(snapshot.TryMapDipToDataX(100, 5, out _, out _, out _));
        Assert.False(PlotFrameSnapshot.Empty.TryMapDipToDataX(100, 100, out _, out _, out _));

        var nanLimits = snapshot with { XMin = double.NaN };
        Assert.False(nanLimits.TryMapDipToDataX(100, 100, out _, out _, out _));
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(1.0, 0)]
    [InlineData(1.4, 0)]
    [InlineData(1.5, 0)]
    [InlineData(1.6, 1)]
    [InlineData(2.0, 1)]
    [InlineData(3.0, 2)]
    [InlineData(99.0, 2)]
    public void SurfaceState_FindNearestIndex_HandlesBoundariesAndMidpoints(double target, int expectedIndex)
    {
        double[] xs = [1.0, 2.0, 3.0];
        Assert.Equal(expectedIndex, WaveformPlotSurfaceState.FindNearestIndex(xs, target));
        Assert.Equal(0, WaveformPlotSurfaceState.FindNearestIndex([42.0], target));
    }

    [Fact]
    public async Task SurfaceState_ResetForNewPlot_RebuildsPlottablesAndCrosshairOnFreshPlot()
    {
        await using var tap = new WaveformTap();
        tap.IsEnabled = true;
        var t0 = DateTimeOffset.UtcNow;
        var frame1 = new DataFrame(1, t0, FrameDirection.Rx, Encoding.UTF8.GetBytes("A=10.0 B=20.0\n"));
        var frame2 = new DataFrame(2, t0.AddSeconds(1), FrameDirection.Rx, Encoding.UTF8.GetBytes("A=30.0 B=40.0\n"));
        tap.OnFrame(in frame1);
        tap.OnFrame(in frame2);
        await WaitForChannelCountAsync(tap, expected: 2);

        var channels = tap.GetChannels();
        var descriptors = new[]
        {
            new ChannelRenderDescriptor(channels[0].Key, channels[0].DisplayName, new Color("#4C78A8"), true),
            new ChannelRenderDescriptor(channels[1].Key, channels[1].DisplayName, new Color("#F58518"), true),
        };

        var state = new WaveformPlotSurfaceState(tap);

        // Attach to Plot 1.
        var plot1 = new Plot();
        state.ConfigureBase(plot1, isDark: true);
        state.SyncChannels(plot1, descriptors, structureChanged: true);
        Assert.Equal(2, plot1.GetPlottables().Count());

        // Simulate ShutdownPlotControl + re-attach onto a brand-new Plot 2 (H4 regression).
        state.ResetForNewPlot();
        var plot2 = new Plot();
        state.ConfigureBase(plot2, isDark: false);
        state.SyncChannels(plot2, descriptors, structureChanged: true);

        Assert.Equal(2, plot2.GetPlottables().Count());
        var readout = state.BuildCrosshairReadout(0.95);
        Assert.Equal(2, readout.Values.Length);
        Assert.True(readout.HasValues[0]);
        Assert.True(readout.HasValues[1]);
        Assert.Equal(30.0, readout.Values[0], precision: 4);
        Assert.Equal(40.0, readout.Values[1], precision: 4);
    }

    [Fact]
    public async Task RenderWorker_ReusesDoubleBufferAndClampsMaxPixelDimension()
    {
        var frameReady = new SemaphoreSlim(0);
        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (plot, scale) => new PlotFrameSnapshot(
                plot.RenderManager.LastRender.DataRect,
                plot.Axes.Bottom.Min,
                plot.Axes.Bottom.Max,
                scale,
                0,
                [],
                []),
            onFrameReady: () => frameReady.Release());

        // Trigger initial render at 320x200.
        worker.SetViewportSize(320, 200, 1.0f);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.True(worker.TryTakeReadyFrame(out var buf, out var w, out var h, out var bytes, out _));
        Assert.NotNull(buf);
        Assert.Equal(320, w);
        Assert.Equal(200, h);
        Assert.Equal(320 * 200 * 4, bytes);
        worker.ReturnBuffer(buf);

        var allocsAfterFirst = worker.BufferAllocationCount;

        // 5 more steady-state renders must reuse the returned buffer with zero new allocations.
        for (var i = 0; i < 5; i++)
        {
            worker.RequestRender();
            Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(worker.TryTakeReadyFrame(out var reused, out _, out _, out _, out _));
            Assert.NotNull(reused);
            worker.ReturnBuffer(reused);
        }

        Assert.Equal(allocsAfterFirst, worker.BufferAllocationCount);
        Assert.Equal(6, worker.CompletedRenderCount);

        // Exceeding MaxPixelDimension must clamp width, height, and DisplayScale proportionally (L2/L9).
        worker.SetViewportSize(8192, 1024, 2.0f);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(worker.TryTakeReadyFrame(out var clampedBuf, out var clampedW, out var clampedH, out _, out var clampedSnap));
        Assert.NotNull(clampedBuf);
        Assert.Equal(WaveformRenderWorker.MaxPixelDimension, clampedW);
        Assert.Equal(512, clampedH);
        Assert.Equal(1.0f, clampedSnap.DisplayScale, precision: 3);
        Assert.Equal(1.0f, worker.CurrentDisplayScale, precision: 3);
        worker.ReturnBuffer(clampedBuf);
        Assert.False(worker.IsFaulted);
    }

    [Fact]
    public async Task RenderWorker_RightClickTriggersContextMenuCallback()
    {
        var frameReady = new SemaphoreSlim(0);
        var menuRequested = new TaskCompletionSource<Pixel>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (plot, scale) => new PlotFrameSnapshot(
                plot.RenderManager.LastRender.DataRect,
                plot.Axes.Bottom.Min,
                plot.Axes.Bottom.Max,
                scale,
                0,
                [],
                []),
            onFrameReady: () => frameReady.Release(),
            onShowContextMenu: pixel => menuRequested.TrySetResult(pixel));

        worker.SetViewportSize(320, 200, 1.0f);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
        if (worker.TryTakeReadyFrame(out var buf, out _, out _, out _, out _) && buf is not null)
        {
            worker.ReturnBuffer(buf);
        }

        var clickPixel = new Pixel(160, 100);
        worker.EnqueueCommand((_, processor) => processor.Process(new RightMouseDown(clickPixel)), requestRender: false);
        worker.EnqueueCommand((_, processor) => processor.Process(new RightMouseUp(clickPixel)), requestRender: false);

        var actual = await menuRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(clickPixel.X, actual.X, precision: 2);
        Assert.Equal(clickPixel.Y, actual.Y, precision: 2);
    }

    [Fact]
    public async Task RenderWorker_FaultInvokesFaultCallbackAndSetsIsFaulted()
    {
        var faulted = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (_, _) => throw new InvalidOperationException("Simulated render fault"),
            onFrameReady: static () => { },
            onWorkerFaulted: ex => faulted.TrySetResult(ex));

        worker.SetViewportSize(160, 120, 1.0f);

        var caught = await faulted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<InvalidOperationException>(caught);
        Assert.Equal("Simulated render fault", caught.Message);
        Assert.True(worker.IsFaulted);
    }

    [Fact]
    public async Task RenderWorker_ConcurrentDoubleBufferHandoffBoundsAllocationsAndNeverTearsDimensions()
    {
        var frameReady = new SemaphoreSlim(0);
        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (_, scale) => PlotFrameSnapshot.Empty with { DisplayScale = scale },
            onFrameReady: () => frameReady.Release());

        worker.SetViewportSize(256, 128, 1.0f);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));

        const int expectedBytes = 256 * 128 * 4;
        var consumed = 0;
        var doneProducing = 0;

        var consumer = Task.Run(async () =>
        {
            while (Volatile.Read(ref doneProducing) == 0 || frameReady.CurrentCount > 0)
            {
                if (!await frameReady.WaitAsync(TimeSpan.FromMilliseconds(20)))
                {
                    continue;
                }

                if (worker.TryTakeReadyFrame(out var buf, out var w, out var h, out var bytes, out _) && buf is not null)
                {
                    try
                    {
                        Assert.Equal(256, w);
                        Assert.Equal(128, h);
                        Assert.Equal(expectedBytes, bytes);
                        Assert.True(buf.Length >= bytes);
                        Interlocked.Increment(ref consumed);
                    }
                    finally
                    {
                        worker.ReturnBuffer(buf);
                    }
                }
            }
        });

        for (var i = 0; i < 40; i++)
        {
            worker.RequestRender();
            await Task.Delay(2);
        }

        Volatile.Write(ref doneProducing, 1);
        await consumer.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(consumed > 0);
        // At most 3 buffers can ever exist concurrently: 1 held by the UI consumer, 1 queued in _readyBuffer, 1 being rendered.
        Assert.True(worker.BufferAllocationCount <= 3, $"Expected <= 3 buffers allocated across 40 concurrent renders, got {worker.BufferAllocationCount}.");
        Assert.False(worker.IsFaulted);
    }

    [Fact]
    public async Task RenderWorker_SuspendDrainsCommandsWithoutRenderingAndResumesCleanly()
    {
        var frameReady = new SemaphoreSlim(0);
        var commandRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (_, scale) => PlotFrameSnapshot.Empty with { DisplayScale = scale },
            onFrameReady: () => frameReady.Release());

        worker.SetViewportSize(240, 160, 1.0f);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
        if (worker.TryTakeReadyFrame(out var initialBuf, out _, out _, out _, out _) && initialBuf is not null)
        {
            worker.ReturnBuffer(initialBuf);
        }

        var countBeforeSuspend = worker.CompletedRenderCount;
        worker.SetSuspended(true);
        worker.EnqueueCommand((_, _) => commandRan.TrySetResult(), requestRender: true);

        await commandRan.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(countBeforeSuspend, worker.CompletedRenderCount);

        // Resuming renders with the state updated while suspended.
        worker.SetSuspended(false);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(worker.CompletedRenderCount > countBeforeSuspend);
    }

    [Fact]
    public async Task RenderWorker_CrosshairQueryRunsOffThreadWithoutTriggeringSkiaRender()
    {
        var frameReady = new SemaphoreSlim(0);
        var crosshairReady = new SemaphoreSlim(0);

        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (_, scale) => PlotFrameSnapshot.Empty with { DisplayScale = scale },
            onFrameReady: () => frameReady.Release(),
            onCrosshairQuery: static x => new CrosshairReadoutSnapshot(x, [x * 2.0], [true]),
            onCrosshairReadoutReady: () => crosshairReady.Release());

        worker.SetViewportSize(240, 160, 1.0f);
        Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
        if (worker.TryTakeReadyFrame(out var buf, out _, out _, out _, out _) && buf is not null)
        {
            worker.ReturnBuffer(buf);
        }

        var rendersBeforeHover = worker.CompletedRenderCount;
        worker.RequestCrosshairQuery(12.5);

        Assert.True(await crosshairReady.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(worker.TryTakeCrosshairReadout(out var readout));
        Assert.NotNull(readout);
        Assert.Equal(12.5, readout.DataX, precision: 6);
        Assert.Equal(25.0, readout.Values[0], precision: 6);
        Assert.Equal(rendersBeforeHover, worker.CompletedRenderCount);
    }

    [Fact]
    public async Task RenderWorker_SavePngWritesValidFileAndDisposeCancelsSubsequentExportsNonBlocking()
    {
        var tempPng = Path.Combine(Path.GetTempPath(), $"ching-wave-test-{Guid.NewGuid():N}.png");
        try
        {
            var worker = new WaveformRenderWorker(
                onDataTick: null,
                buildSnapshot: static (_, scale) => PlotFrameSnapshot.Empty with { DisplayScale = scale },
                onFrameReady: static () => { });

            await worker.SavePngAsync(tempPng, 320, 200).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(File.Exists(tempPng));
            var header = (await File.ReadAllBytesAsync(tempPng)).AsSpan(0, 4).ToArray();
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, header);

            var sw = Stopwatch.StartNew();
            worker.Dispose();
            worker.Dispose(); // idempotent
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 200, $"Dispose blocked unexpectedly for {sw.ElapsedMilliseconds} ms.");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => worker.SavePngAsync(tempPng, 320, 200));
        }
        finally
        {
            if (File.Exists(tempPng))
            {
                File.Delete(tempPng);
            }
        }
    }

    [Fact]
    public async Task RenderWorker_RepeatedRendersAtHighDpi_DoNotCompoundCanvasScale()
    {
        var frameReady = new SemaphoreSlim(0);
        using var worker = new WaveformRenderWorker(
            onDataTick: null,
            buildSnapshot: static (plot, scale) => new PlotFrameSnapshot(
                DataRect: plot.RenderManager.LastRender.DataRect,
                XMin: plot.Axes.Bottom.Min,
                XMax: plot.Axes.Bottom.Max,
                DisplayScale: scale,
                ChannelCount: 0,
                LatestValues: [],
                HasLatestValue: []),
            onFrameReady: () => frameReady.Release());

        worker.EnqueueCommand((plot, _) =>
        {
            plot.FigureBackground.Color = new Color(20, 22, 25);
            plot.DataBackground.Color = new Color(16, 18, 21);
        });

        worker.SetViewportSize(480, 240, 1.5f);
        byte[]? firstPixels = null;
        byte[]? lastPixels = null;

        for (var i = 0; i < 6; i++)
        {
            if (i > 0)
            {
                worker.RequestRender();
            }

            Assert.True(await frameReady.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(worker.TryTakeReadyFrame(out var buf, out var w, out var h, out var bytes, out _));
            Assert.NotNull(buf);
            try
            {
                Assert.Equal(480, w);
                Assert.Equal(240, h);
                var copy = buf.AsSpan(0, bytes).ToArray();
                firstPixels ??= copy;
                lastPixels = copy;
            }
            finally
            {
                worker.ReturnBuffer(buf!);
            }
        }

        Assert.NotNull(firstPixels);
        Assert.NotNull(lastPixels);
        Assert.Equal(firstPixels, lastPixels);
    }

    private static async Task WaitForChannelCountAsync(WaveformTap tap, int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (tap.GetChannels().Count >= expected)
            {
                var xs = new double[4];
                var ys = new double[4];
                if (tap.CopyOrderedWindow(0, xs, ys, WaveformXAxisMode.TimeSeconds, out _) >= 2)
                {
                    return;
                }
            }

            await Task.Delay(10);
        }

        Assert.Fail($"WaveformTap did not ingest expected {expected} channels within timeout.");
    }
}
