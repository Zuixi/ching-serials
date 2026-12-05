using System.Text;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Shell;
using ChingSerials.Core.Processing;
using Xunit;

namespace ChingSerials.Core.Tests.Viewport;

public sealed class FrameViewProjectorTests
{
    [Fact]
    public void ProjectText_Utf8AndGbkAndNulByteSafety_WorkLosslessly()
    {
        EncodingRegistry.EnsureRegistered();
        var gbkBytes = EncodingRegistry.GetEncoding(TextEncodingKind.Gbk).GetBytes("串口测试");
        var frame = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, gbkBytes);

        var gbkDisplay = new DisplayOptions(ViewMode: ReceiveViewMode.Text, Encoding: TextEncodingKind.Gbk);
        var projectedGbk = FrameViewProjector.Project(in frame, gbkDisplay, CompiledSearchFilter.Empty, out _, out var escapedGbk, out _);
        Assert.NotNull(projectedGbk);
        Assert.Equal("串口测试", projectedGbk.PlainText);
        Assert.Equal(0, escapedGbk);
        Assert.Null(projectedGbk.AnsiRuns);

        // Embedded NUL byte must be escaped so WinUI TextBlock never truncates text.
        var nulFrame = new DataFrame(2, DateTimeOffset.UtcNow, FrameDirection.Rx, new byte[] { (byte)'A', 0x00, (byte)'B' });
        var utf8Display = new DisplayOptions(ViewMode: ReceiveViewMode.Text, Encoding: TextEncodingKind.Utf8);
        var projectedNul = FrameViewProjector.Project(in nulFrame, utf8Display, CompiledSearchFilter.Empty, out _, out _, out _);
        Assert.NotNull(projectedNul);
        Assert.Equal(@"A\x00B", projectedNul.PlainText);
    }

    [Fact]
    public void ProjectHexAndHexAscii_FormatPayloadAccurately()
    {
        var payload = new byte[] { 0x48, 0x65, 0x6C, 0x6C, 0x6F, 0x00, 0xFF };
        var frame = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, payload);

        var hexItem = FrameViewProjector.Project(
            in frame,
            new DisplayOptions(ViewMode: ReceiveViewMode.Hex),
            CompiledSearchFilter.Empty,
            out _,
            out _,
            out _);

        Assert.NotNull(hexItem);
        Assert.Equal("48 65 6C 6C 6F 00 FF", hexItem.PlainText);
        Assert.Null(hexItem.AnsiRuns);

        var hexAsciiItem = FrameViewProjector.Project(
            in frame,
            new DisplayOptions(ViewMode: ReceiveViewMode.HexAscii),
            CompiledSearchFilter.Empty,
            out _,
            out _,
            out _);

        Assert.NotNull(hexAsciiItem);
        Assert.Contains("0000  48 65 6C 6C 6F 00 FF", hexAsciiItem.PlainText, StringComparison.Ordinal);
        Assert.Contains("|Hello..|", hexAsciiItem.PlainText, StringComparison.Ordinal);
    }

    [Fact]
    public void ProjectAnsi_ParsesWhenEnabledAndStripsWhenDisabled()
    {
        var payload = Encoding.UTF8.GetBytes("\x1b[32mREADY\x1b[0m OK");
        var frame = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, payload);

        var parsed = FrameViewProjector.Project(
            in frame,
            new DisplayOptions(ViewMode: ReceiveViewMode.Text, ParseAnsiColors: true),
            CompiledSearchFilter.Empty,
            out _,
            out _,
            out _);

        Assert.NotNull(parsed);
        Assert.Equal("READY OK", parsed.PlainText);
        Assert.NotNull(parsed.AnsiRuns);
        Assert.Equal(2, parsed.AnsiRuns.Count);
        Assert.Equal(AnsiStandardColor.Green, parsed.AnsiRuns[0].Foreground);

        var stripped = FrameViewProjector.Project(
            in frame,
            new DisplayOptions(ViewMode: ReceiveViewMode.Text, ParseAnsiColors: false),
            CompiledSearchFilter.Empty,
            out _,
            out _,
            out _);

        Assert.NotNull(stripped);
        Assert.Equal("READY OK", stripped.PlainText);
        Assert.Null(stripped.AnsiRuns);
    }

    [Theory]
    [InlineData("hello\r\n", "hello")]
    [InlineData("hello\n", "hello")]
    [InlineData("hello\r", "hello")]
    [InlineData("hello\r\r\n", "hello\r")]
    [InlineData("line1\r\nline2\r\n", "line1\r\nline2")]
    [InlineData("\r\n", "")]
    [InlineData("\n\n", "\n")]
    public void ProjectText_TrimsSingleTrailingLineBreak_WithoutDroppingInternalNewlines(string raw, string expected)
    {
        var frame = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes(raw));
        var display = new DisplayOptions(ViewMode: ReceiveViewMode.Text);

        var projected = FrameViewProjector.Project(in frame, display, CompiledSearchFilter.Empty, out _, out _, out _);

        Assert.NotNull(projected);
        Assert.Equal(expected, projected.PlainText);
        Assert.Null(projected.AnsiRuns);

        // Lossless raw bytes stay intact when switching to HEX view.
        var asHex = FrameViewProjector.Project(
            in frame,
            display with { ViewMode = ReceiveViewMode.Hex },
            CompiledSearchFilter.Empty,
            out _,
            out _,
            out _);
        Assert.NotNull(asHex);
        Assert.Equal(HexCodec.FormatHex(frame.Payload.Span), asHex.PlainText);
    }

    [Fact]
    public void ProjectAnsi_TrimsSingleTrailingLineBreak_AcrossRunBoundariesAndPreservesInternalNewlines()
    {
        var display = new DisplayOptions(ViewMode: ReceiveViewMode.Text, ParseAnsiColors: true);

        // Trailing CRLF after SGR reset -> drops trailing "\r\n" run cleanly.
        var afterReset = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("\x1b[32mOK\x1b[0m\r\n"));
        var p1 = FrameViewProjector.Project(in afterReset, display, CompiledSearchFilter.Empty, out _, out _, out _);
        Assert.NotNull(p1);
        Assert.Equal("OK", p1.PlainText);
        Assert.NotNull(p1.AnsiRuns);
        Assert.Single(p1.AnsiRuns);
        Assert.Equal("OK", p1.AnsiRuns[0].Text);
        Assert.Equal(AnsiStandardColor.Green, p1.AnsiRuns[0].Foreground);

        // Trailing CRLF before SGR reset -> slices inside the green run.
        var beforeReset = new DataFrame(2, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("\x1b[32mOK\r\n\x1b[0m"));
        var p2 = FrameViewProjector.Project(in beforeReset, display, CompiledSearchFilter.Empty, out _, out _, out _);
        Assert.NotNull(p2);
        Assert.Equal("OK", p2.PlainText);
        Assert.NotNull(p2.AnsiRuns);
        Assert.Single(p2.AnsiRuns);
        Assert.Equal("OK", p2.AnsiRuns[0].Text);

        // Cross-run CRLF ("\r" in green run, "\n" in default run) -> trims both across boundary.
        var crossRun = new DataFrame(3, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("\x1b[32mOK\r\x1b[0m\n"));
        var p3 = FrameViewProjector.Project(in crossRun, display, CompiledSearchFilter.Empty, out _, out _, out _);
        Assert.NotNull(p3);
        Assert.Equal("OK", p3.PlainText);
        Assert.NotNull(p3.AnsiRuns);
        Assert.Single(p3.AnsiRuns);
        Assert.Equal("OK", p3.AnsiRuns[0].Text);

        // Internal CRLF followed by more text must NOT be stripped.
        var internalBreak = new DataFrame(4, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("\x1b[32mOK\r\n\x1b[0mX"));
        var p4 = FrameViewProjector.Project(in internalBreak, display, CompiledSearchFilter.Empty, out _, out _, out _);
        Assert.NotNull(p4);
        Assert.Equal("OK\r\nX", p4.PlainText);
        Assert.NotNull(p4.AnsiRuns);
        Assert.Equal(2, p4.AnsiRuns.Count);

        // ANSI-only blank line trims to empty string with null runs (fast path).
        var blankAnsi = new DataFrame(5, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("\x1b[32m\r\n\x1b[0m"));
        var p5 = FrameViewProjector.Project(in blankAnsi, display, CompiledSearchFilter.Empty, out _, out _, out _);
        Assert.NotNull(p5);
        Assert.Equal(string.Empty, p5.PlainText);
        Assert.Null(p5.AnsiRuns);
    }

    [Fact]
    public void ProjectText_EscapesNonPrintableControlBytesForTxOnly_WithoutAffectingRxOrGarbledCounts()
    {
        var display = new DisplayOptions(ViewMode: ReceiveViewMode.Text, ParseAnsiColors: true);

        // TX control bytes (Ctrl+C, Ctrl+D, Ctrl+Z, standalone ESC) render visibly as \xHH.
        var ctrlC = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Tx, new byte[] { 0x03 });
        var txC = FrameViewProjector.Project(in ctrlC, display, CompiledSearchFilter.Empty, out var rawC, out var escC, out var ctlC);
        Assert.NotNull(txC);
        Assert.Equal(@"\x03", txC.PlainText);
        Assert.Equal(0, rawC);
        Assert.Equal(0, escC);
        Assert.Equal(0, ctlC);

        var ctrlD = new DataFrame(2, DateTimeOffset.UtcNow, FrameDirection.Tx, new byte[] { 0x04 });
        Assert.Equal(@"\x04", FrameViewProjector.Project(in ctrlD, display, CompiledSearchFilter.Empty, out _, out _, out _)!.PlainText);

        var ctrlZ = new DataFrame(3, DateTimeOffset.UtcNow, FrameDirection.Tx, new byte[] { 0x1A });
        Assert.Equal(@"\x1A", FrameViewProjector.Project(in ctrlZ, display, CompiledSearchFilter.Empty, out _, out _, out _)!.PlainText);

        var esc = new DataFrame(4, DateTimeOffset.UtcNow, FrameDirection.Tx, new byte[] { 0x1B });
        Assert.Equal(@"\x1B", FrameViewProjector.Project(in esc, display, CompiledSearchFilter.Empty, out _, out _, out _)!.PlainText);

        // Trailing CRLF on TX is still trimmed BEFORE control-char escaping.
        var txCmd = new DataFrame(5, DateTimeOffset.UtcNow, FrameDirection.Tx, Encoding.ASCII.GetBytes("AT+GMR\r\n"));
        Assert.Equal("AT+GMR", FrameViewProjector.Project(in txCmd, display, CompiledSearchFilter.Empty, out _, out _, out _)!.PlainText);

        // RX control bytes are NOT escaped (preserves existing RX display/search/garbled-detection semantics).
        var rxCtrl = new DataFrame(6, DateTimeOffset.UtcNow, FrameDirection.Rx, new byte[] { 0x03 });
        var rxProjected = FrameViewProjector.Project(in rxCtrl, display, CompiledSearchFilter.Empty, out var rxRaw, out var rxEsc, out var rxCtl);
        Assert.NotNull(rxProjected);
        Assert.Equal("\u0003", rxProjected.PlainText);
        Assert.Equal(1, rxRaw);
        Assert.Equal(0, rxEsc);
        Assert.Equal(1, rxCtl);
    }

    [Fact]
    public void SearchAndFilter_SupportsSubstringCaseSensitiveRegexAndHandlesInvalidRegex()
    {
        var frameA = new DataFrame(1, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("ERR: timeout 42"));
        var frameB = new DataFrame(2, DateTimeOffset.UtcNow, FrameDirection.Rx, Encoding.UTF8.GetBytes("ok: nominal"));
        var display = new DisplayOptions();

        // Highlight mode (non-filter) keeps non-matching frames with IsSearchMatch = false
        var highlightFilter = CompiledSearchFilter.Compile(new SearchFilterOptions("err", IsFilterMode: false, CaseSensitive: false));
        Assert.True(highlightFilter.IsValid);
        Assert.True(FrameViewProjector.Project(in frameA, display, highlightFilter, out _, out _, out _)!.IsSearchMatch);
        Assert.False(FrameViewProjector.Project(in frameB, display, highlightFilter, out _, out _, out _)!.IsSearchMatch);

        // Case-sensitive filter mode hides non-matching frames
        var caseFilter = CompiledSearchFilter.Compile(new SearchFilterOptions("ERR", IsFilterMode: true, CaseSensitive: true));
        Assert.NotNull(FrameViewProjector.Project(in frameA, display, caseFilter, out _, out _, out _));
        Assert.Null(FrameViewProjector.Project(in frameB, display, caseFilter, out _, out _, out _));

        // Regex filter mode
        var regexFilter = CompiledSearchFilter.Compile(new SearchFilterOptions(@"timeout\s+\d+", IsFilterMode: true, UseRegex: true));
        Assert.True(regexFilter.IsValid);
        Assert.NotNull(FrameViewProjector.Project(in frameA, display, regexFilter, out _, out _, out _));
        Assert.Null(FrameViewProjector.Project(in frameB, display, regexFilter, out _, out _, out _));

        // Invalid regex does not throw
        var badRegex = CompiledSearchFilter.Compile(new SearchFilterOptions("[unclosed(", IsFilterMode: true, UseRegex: true));
        Assert.False(badRegex.IsValid);
        Assert.NotNull(badRegex.ErrorMessage);
    }

    [Fact]
    public void RenderedFrameItem_RaisesPropertyChanged_ForSelectionAndSearchHighlight()
    {
        var item = new RenderedFrameItem { SequenceId = 1, PlainText = "hello" };
        var raised = new List<string?>();
        item.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        item.IsSelected = true;
        item.IsSelected = true; // no-op should not raise twice
        item.IsSearchMatch = true;

        Assert.Equal(
            [
                nameof(RenderedFrameItem.IsSelected),
                nameof(RenderedFrameItem.ShowRowActions),
                nameof(RenderedFrameItem.ShowRxSelectionRule),
                nameof(RenderedFrameItem.ShowTxSelectionRule),
                nameof(RenderedFrameItem.ShowMarkerSelectionRule),
                nameof(RenderedFrameItem.IsSearchMatch),
            ],
            raised);
    }

    [Fact]
    public void BulkObservableCollection_SmallBatch_EmitsIncrementalAddAndRemoveWithoutReset()
    {
        var collection = new BulkObservableCollection<int>();
        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => actions.Add(e.Action);

        var firstShifted = collection.AddRange([1, 2, 3], maxItems: 4);
        var secondShifted = collection.AddRange([4, 5], maxItems: 4);

        Assert.False(firstShifted);
        Assert.True(secondShifted);

        Assert.Equal([2, 3, 4, 5], collection.ToArray());
        Assert.DoesNotContain(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, actions);
        Assert.Equal(5, actions.Count(static a => a == System.Collections.Specialized.NotifyCollectionChangedAction.Add));
        Assert.Equal(1, actions.Count(static a => a == System.Collections.Specialized.NotifyCollectionChangedAction.Remove));
    }

    [Fact]
    public void BulkObservableCollection_LargeBurst_UsesSingleBatchedResetAndEnforcesCap()
    {
        var collection = new BulkObservableCollection<int>();
        var actions = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        collection.CollectionChanged += (_, e) => actions.Add(e.Action);

        var burst = Enumerable.Range(1, 100).ToArray();
        var shifted = collection.AddRange(burst, maxItems: 60);

        Assert.True(shifted);

        Assert.Equal(60, collection.Count);
        Assert.Equal(41, collection[0]);
        Assert.Equal(100, collection[^1]);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Reset], actions);
    }
}
