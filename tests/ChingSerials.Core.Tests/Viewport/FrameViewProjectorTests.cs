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
