using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.ReceiveViewport.Engine;
using Xunit;

namespace ChingSerials.Core.Tests.Viewport;

public sealed class LogViewportEngineTests
{
    [Fact]
    public void LogFrameBuffer_AppendEvictAndBinarySearch_StaysConsistentAcrossWraparound()
    {
        var buffer = new LogFrameBuffer(initialCapacity: 16);

        for (var batchIdx = 0; batchIdx < 50; batchIdx++)
        {
            var batch = new List<RenderedFrameItem>(10);
            for (var i = 0; i < 10; i++)
            {
                var seq = (batchIdx * 10L) + i + 1;
                batch.Add(MakeFrame(seq, $"line-{seq}"));
            }

            buffer.AppendRange(batch, maxItems: 100);
        }

        Assert.Equal(100, buffer.Count);
        Assert.Equal(401, buffer.FirstSequenceId);
        Assert.Equal(500, buffer.LastSequenceId);
        Assert.Equal("line-401", buffer[0].PlainText);
        Assert.Equal("line-500", buffer[99].PlainText);

        Assert.False(buffer.TryFindIndexBySequenceId(400, out _));
        Assert.True(buffer.TryFindIndexBySequenceId(450, out var idx450));
        Assert.Equal(49, idx450);
        Assert.Equal(0, buffer.FindLowerBoundIndex(350));
        Assert.Equal(49, buffer.FindLowerBoundIndex(450));
        Assert.Equal(100, buffer.FindLowerBoundIndex(999));
    }

    [Fact]
    public void LogFrameBuffer_BatchLargerThanCap_KeepsOnlyTailSlice()
    {
        var buffer = new LogFrameBuffer();
        buffer.AppendRange([MakeFrame(1, "old")], maxItems: 5);

        var large = Enumerable.Range(2, 10).Select(i => MakeFrame(i, $"f{i}")).ToArray();
        var evicted = buffer.AppendRange(large, maxItems: 4);

        Assert.Equal(7, evicted);
        Assert.Equal(4, buffer.Count);
        Assert.Equal(8, buffer.FirstSequenceId);
        Assert.Equal(11, buffer.LastSequenceId);
    }

    [Fact]
    public void LogRowHeightIndex_100kRows_AppendUpdateEvictAndLookupAreExact()
    {
        var index = new LogRowHeightIndex();
        const int total = 100_000;
        for (var i = 0; i < total; i++)
        {
            index.Append(20.0 + (i % 3) * 10.0);
        }

        // Update a row in the middle and verify exact delta & total.
        var delta = index.UpdateHeight(50_000, 75.0);
        var expectedBefore = 20.0 + (50_000 % 3) * 10.0;
        Assert.Equal(75.0 - expectedBefore, delta, precision: 6);

        var rowTop50k = index.GetRowTopY(50_000);
        var found = index.FindRowAtY(rowTop50k + 30.0, out var foundTop);
        Assert.Equal(50_000, found);
        Assert.Equal(rowTop50k, foundTop, precision: 6);

        // Evict across multiple 256-row block boundaries (1,000 rows).
        var expectedEvicted = 0.0;
        for (var i = 0; i < 1000; i++)
        {
            expectedEvicted += 20.0 + (i % 3) * 10.0;
        }

        var actualEvicted = index.EvictHead(1000);
        Assert.Equal(expectedEvicted, actualEvicted, precision: 6);
        Assert.Equal(total - 1000, index.Count);
        Assert.Equal(75.0, index.GetHeight(49_000), precision: 6);
        Assert.Equal(rowTop50k - expectedEvicted, index.GetRowTopY(49_000), precision: 6);
        Assert.Equal(49_000, index.FindRowAtY(rowTop50k - expectedEvicted + 10.0, out var postEvictTop));
        Assert.Equal(rowTop50k - expectedEvicted, postEvictTop, precision: 6);
    }

    [Fact]
    public void LogRowHeightIndex_RingWraparoundAndBlockBoundaryLookups_RemainExact()
    {
        var index = new LogRowHeightIndex();
        var reference = new List<double>();
        const int cap = 1_500;

        // Churn 10,000 rows through a 1,500-row ring so the block ring wraps multiple times
        // with both partial-block and multi-block head evictions plus mid-stream height updates.
        for (var wave = 0; wave < 40; wave++)
        {
            for (var i = 0; i < 250; i++)
            {
                var h = 18.0 + (((wave * 250) + i) % 5) * 6.0;
                index.Append(h);
                reference.Add(h);
            }

            if (reference.Count > cap)
            {
                var evict = reference.Count - cap;
                var expectedEvicted = 0.0;
                for (var e = 0; e < evict; e++)
                {
                    expectedEvicted += reference[e];
                }

                reference.RemoveRange(0, evict);
                var actualEvicted = index.EvictHead(evict);
                Assert.Equal(expectedEvicted, actualEvicted, precision: 6);
            }

            // Mutate a row near head, middle, and tail to exercise lazy prefix invalidation.
            var mid = reference.Count / 2;
            var updatedHeight = 64.0 + (wave % 3) * 8.0;
            var expectedDelta = updatedHeight - reference[mid];
            reference[mid] = updatedHeight;
            Assert.Equal(expectedDelta, index.UpdateHeight(mid, updatedHeight), precision: 6);
        }

        Assert.Equal(reference.Count, index.Count);

        var runningY = 0.0;
        for (var i = 0; i < reference.Count; i++)
        {
            Assert.Equal(reference[i], index.GetHeight(i), precision: 6);
            Assert.Equal(runningY, index.GetRowTopY(i), precision: 6);

            var hit = index.FindRowAtY(runningY + (reference[i] * 0.5), out var hitTop);
            Assert.Equal(i, hit);
            Assert.Equal(runningY, hitTop, precision: 6);
            runningY += reference[i];
        }

        Assert.Equal(runningY, index.TotalHeight, precision: 6);
    }

    [Fact]
    public void LogRowHeightIndex_AffineScaleAndBulkReplace_StayExactAcrossZoomSequences()
    {
        var index = new LogRowHeightIndex();
        const double pad = 2.0;
        const double lh1 = 18.0;
        const double lh2 = 24.0;
        const double lh3 = 14.0;
        const double lhExtreme = 120.0; // Triggers NormalizeAffineTransform (> 5x scale)

        // Seed 600 rows with 1..4 logical lines each.
        var lineCounts = new int[600];
        for (var i = 0; i < lineCounts.Length; i++)
        {
            lineCounts[i] = 1 + (i % 4);
            index.Append((lineCounts[i] * lh1) + pad);
        }

        // O(1) zoom 18 -> 24 -> 14 -> 120 -> 20
        index.ScaleByLineHeight(lh1, lh2, pad);
        index.ScaleByLineHeight(lh2, lh3, pad);
        Assert.Equal((lineCounts[300] * lh3) + pad, index.GetHeight(300), precision: 6);

        // Append and update while scaled, then trigger normalization at extreme scale.
        index.Append((2 * lh3) + pad);
        var updateDelta = index.UpdateHeight(10, (5 * lh3) + pad);
        Assert.Equal(((5 - lineCounts[10]) * lh3), updateDelta, precision: 6);
        lineCounts[10] = 5;

        index.ScaleByLineHeight(lh3, lhExtreme, pad);
        Assert.Equal((5 * lhExtreme) + pad, index.GetHeight(10), precision: 6);
        Assert.Equal((2 * lhExtreme) + pad, index.GetHeight(600), precision: 6);

        // Bulk replace via ReplaceAllFromHeights builds exact segment tree.
        var bulk = Enumerable.Range(0, 1_024).Select(i => 20.0 + ((i % 7) * 5.0)).ToArray();
        index.ReplaceAllFromHeights(bulk);
        Assert.Equal(bulk.Length, index.Count);
        Assert.Equal(bulk.Sum(), index.TotalHeight, precision: 6);
        Assert.Equal(bulk.Take(512).Sum(), index.GetRowTopY(512), precision: 6);
        Assert.Equal(512, index.FindRowAtY(bulk.Take(512).Sum() + 5.0, out var top512));
        Assert.Equal(bulk.Take(512).Sum(), top512, precision: 6);
    }

    [Fact]
    public void LogMatchSequenceRing_AppendWrapEvictAndSearch_RemainExact()
    {
        var ring = new LogMatchSequenceRing(initialCapacity: 16);
        for (var i = 1; i <= 100; i++)
        {
            ring.Append(i * 10L);
        }

        Assert.Equal(100, ring.Count);
        Assert.Equal(10L, ring[0]);
        Assert.Equal(1000L, ring[99]);

        // Evict first 35 entries (< 360) and append more to exercise circular wraparound.
        var evicted = ring.EvictOlderThan(360L);
        Assert.Equal(35, evicted);
        Assert.Equal(65, ring.Count);
        Assert.Equal(360L, ring[0]);

        for (var i = 101; i <= 150; i++)
        {
            ring.Append(i * 10L);
        }

        Assert.Equal(115, ring.Count);
        Assert.True(ring.TryFindIndex(700L, out var idx700));
        Assert.Equal(700L, ring[idx700]);
        Assert.False(ring.TryFindIndex(350L, out _));
        Assert.Equal(0, ring.FindLowerBoundIndex(100L));
        Assert.Equal(idx700, ring.FindLowerBoundIndex(695L));
        Assert.Equal(ring.Count, ring.FindLowerBoundIndex(9999L));
    }

    [Fact]
    public void LogMaxWidthWindow_ShrinksWhenWideFramesEvictAndSupportsPromotionAndScaling()
    {
        var window = new LogMaxWidthWindow();
        window.Push(1, 200.0);
        window.Push(2, 1200.0); // single huge frame
        window.Push(3, 350.0);
        window.Push(4, 180.0);

        Assert.Equal(1200.0, window.CurrentMaxWidth, precision: 6);

        // Evict seq <= 2 -> width automatically shrinks back to 350.0.
        window.EvictOlderThan(3);
        Assert.Equal(350.0, window.CurrentMaxWidth, precision: 6);

        // DirectWrite measured promotion on seq 4 -> updates max cleanly, then shrinks when evicted.
        window.PromoteMeasuredWidth(4, 520.0);
        Assert.Equal(520.0, window.CurrentMaxWidth, precision: 6);

        window.ScaleAll(1.5);
        Assert.Equal(780.0, window.CurrentMaxWidth, precision: 6);

        window.EvictOlderThan(5);
        Assert.Equal(0.0, window.CurrentMaxWidth, precision: 6);
    }

    [Fact]
    public void LogRowHeightIndex_ReplaceAllUniform_BuildsExactSegmentTreeWithoutScanning()
    {
        var index = new LogRowHeightIndex();
        index.ReplaceAllUniform(10_000, 22.0);

        Assert.Equal(10_000, index.Count);
        Assert.Equal(220_000.0, index.TotalHeight, precision: 6);
        Assert.Equal(5_000 * 22.0, index.GetRowTopY(5_000), precision: 6);
        Assert.Equal(7_500, index.FindRowAtY((7_500 * 22.0) + 5.0, out var top));
        Assert.Equal(7_500 * 22.0, top, precision: 6);
    }

    [Fact]
    public void LogRowHeightIndex_EstimateRowHeight_AccountsForWrappingAndCjkWidth()
    {
        // Non-wrapping HEX+ASCII: 3 lines via 2 newlines.
        var hexHeight = LogRowHeightIndex.EstimateRowHeight(
            "0000: 48 65\n0010: 6C 6C\n0020: 6F",
            wrapsPayload: false,
            payloadWidth: 80.0,
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((3 * 18.0) + 2.0, hexHeight, precision: 6);

        // Wrapping Text: 5 CJK chars (2 cells each); 5 cells/line fits 2 CJK chars per line -> 3 lines.
        var cjkHeight = LogRowHeightIndex.EstimateRowHeight(
            "你好世界啊",
            wrapsPayload: true,
            payloadWidth: 40.0,
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((3 * 18.0) + 2.0, cjkHeight, precision: 6);

        // Word-aware wrapping: "abc defgh" with 7 cells/line carries "defgh" to line 2 (2 lines),
        // and "ab cd efgh" with 6 cells/line wraps "efgh" cleanly onto line 2 instead of splitting mid-word.
        var wordWrapped = LogRowHeightIndex.EstimateRowHeight(
            "abc defgh ijklm",
            wrapsPayload: true,
            payloadWidth: 56.0, // 7 cells/line
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((3 * 18.0) + 2.0, wordWrapped, precision: 6);

        // Standalone CR breaks lines like DirectWrite, while CRLF counts as a single break.
        var standaloneCrWrapped = LogRowHeightIndex.EstimateRowHeight(
            "step1\rstep2\r\nstep3",
            wrapsPayload: true,
            payloadWidth: 400.0,
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((3 * 18.0) + 2.0, standaloneCrWrapped, precision: 6);

        var standaloneCrNoWrap = LogRowHeightIndex.EstimateRowHeight(
            "step1\rstep2\r\nstep3",
            wrapsPayload: false,
            payloadWidth: 400.0,
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((3 * 18.0) + 2.0, standaloneCrNoWrap, precision: 6);

        // Tabs advance to 8-cell stops rather than counting as 1 cell, including on wrapped line starts.
        var tabbedHeight = LogRowHeightIndex.EstimateRowHeight(
            "a\tb\tc",
            wrapsPayload: true,
            payloadWidth: 80.0, // 10 cells/line: "a\t" = 8, "b" = 9, "\t" wraps to column 0 (8 cells), "c" = 9 -> 2 lines
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((2 * 18.0) + 2.0, tabbedHeight, precision: 6);
        Assert.Equal(17 * 8.0, LogRowHeightIndex.EstimateUnwrappedWidth("a\tb\tc", 8.0), precision: 6);

        var wrappedTabFollowedByWord = LogRowHeightIndex.EstimateRowHeight(
            "123456789\tabcd",
            wrapsPayload: true,
            payloadWidth: 80.0, // 10 cells/line: line 1 "123456789" (9), line 2 "\t" (8 at col 0) -> "abcd" wraps to line 3
            charAdvance: 8.0,
            lineHeight: 18.0,
            verticalPadding: 2.0);
        Assert.Equal((3 * 18.0) + 2.0, wrappedTabFollowedByWord, precision: 6);
    }

    [Fact]
    public void LogViewportScrollState_ThumbDragToBottomRelocksAndProgrammaticAnchorPreservesState()
    {
        var scroll = new LogViewportScrollState { StickyThreshold = 32.0, BottomInset = 40.0 };
        scroll.SetViewportSize(800.0, 400.0);
        scroll.OnContentChanged(newTotalContentHeight: 1000.0); // MaxVerticalOffset = 640

        // Scroll up to anchor.
        scroll.OnUserWheelVertical(-200.0);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        Assert.Equal(440.0, scroll.VerticalOffset, precision: 6);

        // Drag thumb down to the bottom; stays Anchored while dragging, then new rows arrive before release.
        scroll.OnUserScrollVerticalTo(640.0, isDraggingThumb: true);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        scroll.OnContentChanged(newTotalContentHeight: 1400.0); // MaxVerticalOffset = 1040 while holding thumb

        // Releasing thumb via ThumbPosition/EndScroll (which passes old bottom 640) still re-locks Following.
        scroll.OnThumbDragEnded(finalOffsetY: 640.0);
        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(1040.0, scroll.VerticalOffset, precision: 6);

        // Trailing EndScroll echo inside sticky bottom after already snapped Following must NOT un-follow.
        scroll.OnThumbDragEnded(finalOffsetY: 1020.0);
        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(1040.0, scroll.VerticalOffset, precision: 6);

        // Direct EndScroll / ThumbPosition without prior ThumbTrack MUST apply the new offset (never swallow it).
        scroll.OnThumbDragEnded(finalOffsetY: 300.0);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        Assert.Equal(300.0, scroll.VerticalOffset, precision: 6);

        // Direct EndScroll / ThumbPosition to the bottom without prior ThumbTrack re-locks Following.
        scroll.OnThumbDragEnded(finalOffsetY: 1040.0);
        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(1040.0, scroll.VerticalOffset, precision: 6);

        // Programmatic SetVerticalOffsetPreservingState while Following preserves the bottom-pin invariant.
        scroll.SetVerticalOffsetPreservingState(200.0);
        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(1040.0, scroll.VerticalOffset, precision: 6);

        // Dragging up out of bottom during a thumb drag disarms relock and stays Anchored on release.
        scroll.OnUserScrollVerticalTo(600.0, isDraggingThumb: true);
        scroll.OnUserScrollVerticalTo(1040.0, isDraggingThumb: true);
        scroll.OnUserScrollVerticalTo(700.0, isDraggingThumb: true);
        scroll.OnThumbDragEnded(finalOffsetY: 700.0);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        Assert.Equal(700.0, scroll.VerticalOffset, precision: 6);

        // Programmatic anchor restore near bottom must NOT snap Anchored back to Following.
        scroll.SetVerticalOffsetPreservingState(1035.0);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        Assert.Equal(1035.0, scroll.VerticalOffset, precision: 6);
    }

    [Fact]
    public void LogViewportScrollState_FollowsAnchorsCompensatesEvictionAndRelocksAtBottom()
    {
        var scroll = new LogViewportScrollState { StickyThreshold = 32.0, BottomInset = 40.0 };
        scroll.SetViewportSize(800.0, 400.0);
        scroll.OnContentChanged(newTotalContentHeight: 1000.0);

        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(640.0, scroll.VerticalOffset, precision: 6);

        // Upward wheel immediately anchors.
        scroll.OnUserWheelVertical(-120.0);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        Assert.Equal(520.0, scroll.VerticalOffset, precision: 6);

        // Head eviction of 100 DIP shifts VerticalOffset by -100 so visible rows do not jump.
        scroll.OnContentChanged(newTotalContentHeight: 1000.0, evictedHeight: 100.0);
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);
        Assert.Equal(420.0, scroll.VerticalOffset, precision: 6);

        // Above-viewport DirectWrite measurement delta shifts offset smoothly.
        scroll.AdjustOffsetForAboveViewportDelta(14.5);
        Assert.Equal(434.5, scroll.VerticalOffset, precision: 6);

        // Scrolling back down within sticky threshold re-locks Following.
        scroll.OnUserWheelVertical(210.0);
        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(scroll.MaxVerticalOffset, scroll.VerticalOffset, precision: 6);

        // Starting drag selection while Following anchors immediately so stream cannot pull text away.
        scroll.OnUserDragSelectionStarted();
        Assert.Equal(LogScrollFollowState.Anchored, scroll.State);

        // Frozen holds until unfrozen, then snaps back to bottom.
        scroll.SetFrozen(true);
        Assert.Equal(LogScrollFollowState.Frozen, scroll.State);
        scroll.OnContentChanged(newTotalContentHeight: 2000.0);
        Assert.Equal(LogScrollFollowState.Frozen, scroll.State);
        scroll.SetFrozen(false);
        Assert.Equal(LogScrollFollowState.Following, scroll.State);
        Assert.Equal(scroll.MaxVerticalOffset, scroll.VerticalOffset, precision: 6);
    }

    [Fact]
    public void LogTextSelectionModel_CrossRowStreamAndReverseDrag_ExtractsExactWysiwygAndMetadataText()
    {
        var buffer = new LogFrameBuffer();
        buffer.AppendRange(
            [
                MakeFrame(10, "alpha beta gamma", timestamp: "10:00:01.000", badge: "RX"),
                MakeFrame(11, "middle full line", timestamp: "10:00:02.000", badge: "TX"),
                MakeFrame(12, "delta epsilon zeta", timestamp: "10:00:03.000", badge: "RX"),
            ],
            maxItems: 100);

        var selection = new LogTextSelectionModel();
        // Drag UPWARD from row 12 char 5 to row 10 char 6.
        selection.BeginStreamSelection(new LogTextPoint(12, 5));
        selection.ExtendStreamSelection(new LogTextPoint(10, 6));

        Assert.True(selection.HasSelection);
        Assert.True(selection.TryGetRowStreamSpan(10, 16, out var span10));
        Assert.Equal(new TextSpan(6, 10), span10);
        Assert.True(selection.TryGetRowStreamSpan(11, 16, out var span11));
        Assert.Equal(new TextSpan(0, 16), span11);
        Assert.True(selection.TryGetRowStreamSpan(12, 18, out var span12));
        Assert.Equal(new TextSpan(0, 5), span12);

        var wysiwyg = selection.ExtractSelectedText(buffer, includeMetadata: false, showTimestampsForFullRows: true);
        Assert.Equal(
            string.Join(Environment.NewLine, "beta gamma", "middle full line", "delta"),
            wysiwyg);

        var withMeta = selection.ExtractSelectedText(buffer, includeMetadata: true, showTimestampsForFullRows: true);
        Assert.Equal(
            string.Join(
                Environment.NewLine,
                "[10:00:01.000] [RX] beta gamma",
                "[10:00:02.000] [TX] middle full line",
                "[10:00:03.000] [RX] delta"),
            withMeta);
    }

    [Fact]
    public void LogTextSelectionModel_WordLineGutterColumnSelectAllAndEvictionClamping()
    {
        var buffer = new LogFrameBuffer();
        buffer.AppendRange(
            [
                MakeFrame(1, "ERR_TIMEOUT addr=0x48 ok", timestamp: "12:00:00.001", badge: "RX"),
                MakeFrame(2, "OK_READY addr=0x49 done", timestamp: "12:00:00.002", badge: "RX"),
                MakeFrame(3, "TAIL_LINE end", timestamp: "12:00:00.003", badge: "TX"),
            ],
            maxItems: 100);

        var selection = new LogTextSelectionModel();

        // Double-click word + drag to second row extends by full words.
        selection.SelectWordAt(1, buffer[0].PlainText, charOffset: 4);
        Assert.Equal("ERR_TIMEOUT", selection.ExtractSelectedText(buffer, false, true));

        selection.ExtendStreamSelection(new LogTextPoint(2, 2), buffer[1].PlainText);
        Assert.Equal(
            string.Join(Environment.NewLine, "ERR_TIMEOUT addr=0x48 ok", "OK_READY"),
            selection.ExtractSelectedText(buffer, false, true));

        // Gutter full-row selection respects ShowTimestamps.
        selection.BeginFullRowSelection(1, extendRange: false);
        selection.ExtendFullRowSelection(2);
        Assert.Equal(
            string.Join(
                Environment.NewLine,
                "[12:00:00.001] [RX] ERR_TIMEOUT addr=0x48 ok",
                "[12:00:00.002] [RX] OK_READY addr=0x49 done"),
            selection.ExtractSelectedText(buffer, includeMetadata: false, showTimestampsForFullRows: true));

        // Alt+Drag column selection uses extractor callback per row.
        selection.BeginColumnSelection(1, payloadLocalX: 40.0);
        selection.ExtendColumnSelection(2, payloadLocalX: 80.0);
        Assert.Equal(LogSelectionKind.Column, selection.Kind);
        var colText = selection.ExtractSelectedText(
            buffer,
            includeMetadata: false,
            showTimestampsForFullRows: false,
            columnSliceExtractor: (item, _, _) => item.PlainText[..3]);
        Assert.Equal(string.Join(Environment.NewLine, "ERR", "OK_"), colText);

        // Ctrl+A selects all and eviction clamps anchor cleanly.
        selection.SelectAll(buffer);
        Assert.Equal(new LogTextPoint(1, 0), selection.Anchor);
        Assert.Equal(new LogTextPoint(3, buffer[2].PlainText.Length), selection.Active);

        selection.OnHeadEvicted(firstRemainingSeqId: 2, bufferIsEmpty: false);
        Assert.Equal(new LogTextPoint(2, 0), selection.Anchor);
        Assert.True(selection.HasSelection);

        selection.OnHeadEvicted(firstRemainingSeqId: 10, bufferIsEmpty: false);
        Assert.False(selection.HasSelection);
    }

    [Fact]
    public void CompiledSearchFilter_FindMatchSpans_FindsPlainAndRegexWithoutZeroWidthHang()
    {
        var plain = CompiledSearchFilter.Compile(new SearchFilterOptions(Query: "ok", CaseSensitive: false));
        var spans = new List<TextSpan>();
        plain.FindMatchSpans("OK then ok and OK!", spans);
        Assert.Equal([new TextSpan(0, 2), new TextSpan(8, 2), new TextSpan(15, 2)], spans);

        var regex = CompiledSearchFilter.Compile(new SearchFilterOptions(Query: @"0x[0-9A-F]{2}|", UseRegex: true));
        regex.FindMatchSpans("a=0x48 b=0xFF", spans);
        Assert.Equal([new TextSpan(2, 4), new TextSpan(9, 4)], spans);
    }

    [Fact]
    public void LogFontFamilyResolver_ResolvesFirstInstalledSingleFamilyForDirectWrite()
    {
        string[] installed = ["Segoe UI", "Consolas", "Courier New", "JetBrains Mono"];

        Assert.Equal("JetBrains Mono", LogFontFamilyResolver.ResolveDirectWriteFamily("JetBrains Mono, Consolas", installed));
        Assert.Equal("Consolas", LogFontFamilyResolver.ResolveDirectWriteFamily("MissingFont, Cascadia Mono, Consolas", installed));
        Assert.Equal("Consolas", LogFontFamilyResolver.ResolveDirectWriteFamily(string.Empty, installed));
    }

    [Fact]
    public void LogColumnLayoutMetrics_ShowTimestampsMatchesColumnGeometry()
    {
        var withTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 800.0,
            showTimestamps: true,
            isBusMonitor: false,
            charAdvance: 8.0,
            lineHeight: 18.0);
        var withoutTs = LogColumnLayoutMetrics.Compute(
            viewportWidth: 800.0,
            showTimestamps: false,
            isBusMonitor: false,
            charAdvance: 8.0,
            lineHeight: 18.0);

        Assert.True(withTs.ShowTimestamps);
        Assert.True(withTs.TimestampWidth > 0.0);
        Assert.True(withTs.BadgeX >= withTs.TimestampX + withTs.TimestampWidth + withTs.ColumnGap);
        Assert.True(withTs.PayloadX > withTs.BadgeX + withTs.BadgeWidth);

        Assert.False(withoutTs.ShowTimestamps);
        Assert.Equal(0.0, withoutTs.TimestampWidth);
        Assert.Equal(withoutTs.LeftPadding, withoutTs.BadgeX);
        Assert.True(withoutTs.PayloadX < withTs.PayloadX);
        Assert.True(withoutTs.PayloadWrapWidth > withTs.PayloadWrapWidth);
    }

    [Fact]
    public void LogHeightRebuildPolicy_PlansAllDisplayConfigurationBranchesAndTracksCumulativeWrapDrift()
    {
        var policy = new LogHeightRebuildPolicy();
        policy.RecordHeightsBuilt(wrapWidth: 600.0);

        // Non-wrapping gutter toggle -> O(1) gutter-only path (no height rebuild, no cache flush).
        Assert.Equal(
            LogLayoutUpdateAction.NonWrappingGutterOnly,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: false,
                wrapsPayload: false,
                typographyChanged: false,
                heightsSynced: true,
                bufferCount: 50_000,
                deferredThreshold: 2_000,
                currentWrapWidth: 690.0,
                isLoaded: true));

        // Non-wrapping typography change -> O(1) affine zoom path.
        Assert.Equal(
            LogLayoutUpdateAction.NonWrappingAffineZoom,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: false,
                wrapsPayload: false,
                typographyChanged: true,
                heightsSynced: true,
                bufferCount: 50_000,
                deferredThreshold: 2_000,
                currentWrapWidth: 690.0,
                isLoaded: true));

        // Wrapping short-alias change (wrap width unchanged within 1 DIP) -> no height rebuild.
        Assert.Equal(
            LogLayoutUpdateAction.WrappingNoHeightChange,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: true,
                wrapsPayload: true,
                typographyChanged: false,
                heightsSynced: true,
                bufferCount: 50_000,
                deferredThreshold: 2_000,
                currentWrapWidth: 600.6,
                isLoaded: true));

        // Cumulative sub-pixel drift (600.0 -> 600.6 -> 601.2) exceeds 1.0 DIP relative to last built width.
        Assert.Equal(
            LogLayoutUpdateAction.WrappingDeferredAsync,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: true,
                wrapsPayload: true,
                typographyChanged: false,
                heightsSynced: true,
                bufferCount: 50_000,
                deferredThreshold: 2_000,
                currentWrapWidth: 601.2,
                isLoaded: true));

        // Same large buffer while unloaded defers rebuild until reload.
        Assert.Equal(
            LogLayoutUpdateAction.WrappingDeferUntilLoad,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: true,
                wrapsPayload: true,
                typographyChanged: false,
                heightsSynced: true,
                bufferCount: 50_000,
                deferredThreshold: 2_000,
                currentWrapWidth: 690.0,
                isLoaded: false));

        // Small wrapping buffer (<= 2,000 rows) rebuilds synchronously without flushing layout cache.
        Assert.Equal(
            LogLayoutUpdateAction.RebuildSyncKeepLayouts,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: true,
                wrapsPayload: true,
                typographyChanged: false,
                heightsSynced: true,
                bufferCount: 500,
                deferredThreshold: 2_000,
                currentWrapWidth: 690.0,
                isLoaded: true));

        // Wrapping mode flip (Text <-> HEX) defers height work to the pending NotifyBufferReplaced.
        Assert.Equal(
            LogLayoutUpdateAction.ModeTransitionPendingReproject,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: true,
                wrapsPayload: false,
                typographyChanged: false,
                heightsSynced: true,
                bufferCount: 50_000,
                deferredThreshold: 2_000,
                currentWrapWidth: 690.0,
                isLoaded: true));

        // Desynced heights always fall back to synchronous rebuild + layout invalidation.
        Assert.Equal(
            LogLayoutUpdateAction.RebuildSyncInvalidateLayouts,
            policy.PlanDisplayConfigurationChange(
                wasWrapping: true,
                wrapsPayload: true,
                typographyChanged: false,
                heightsSynced: false,
                bufferCount: 500,
                deferredThreshold: 2_000,
                currentWrapWidth: 690.0,
                isLoaded: true));
    }

    [Fact]
    public void LogHeightRebuildPolicy_UnloadReloadConvergence_PreservesPendingAndInFlightRebuilds()
    {
        var policy = new LogHeightRebuildPolicy();
        policy.RecordHeightsBuilt(600.0);

        // Case 1: Unload during 45 ms deferred settle timer -> reload must rebuild.
        policy.MarkDeferredTimerArmed();
        Assert.False(policy.OnUnloaded(hasRows: true));
        Assert.True(policy.NeedsRebuildOnLoad);
        Assert.True(policy.ConsumeRebuildNeededOnLoad(hasRows: true));
        Assert.False(policy.ConsumeRebuildNeededOnLoad(hasRows: true));

        // Case 2: Unload while async Task.Run rebuild is in flight -> cancels generation and reloads rebuild.
        var gen1 = policy.BeginAsyncRebuild();
        Assert.True(policy.OnUnloaded(hasRows: true));
        Assert.False(policy.TryCompleteAsyncRebuild(gen1, isDisposed: false, isLoaded: false, hasRows: true));
        Assert.True(policy.NeedsRebuildOnLoad);
        Assert.True(policy.ConsumeRebuildNeededOnLoad(hasRows: true));

        // Case 3: Async rebuild callback arrives after unload without explicit cancel -> still marks rebuild on load.
        var gen2 = policy.BeginAsyncRebuild();
        Assert.False(policy.TryCompleteAsyncRebuild(gen2, isDisposed: false, isLoaded: false, hasRows: true));
        Assert.True(policy.NeedsRebuildOnLoad);

        // If SyncSurfaceGeometry already rebuilt on load, RecordHeightsBuilt clears NeedsRebuildOnLoad (no double rebuild).
        policy.RecordHeightsBuilt(690.0);
        Assert.False(policy.ConsumeRebuildNeededOnLoad(hasRows: true));

        // Case 4: Normal completion followed by unload does NOT trigger a redundant rebuild on reload.
        var gen3 = policy.BeginAsyncRebuild();
        Assert.True(policy.TryCompleteAsyncRebuild(gen3, isDisposed: false, isLoaded: true, hasRows: true));
        policy.RecordHeightsBuilt(690.0);
        Assert.False(policy.OnUnloaded(hasRows: true));
        Assert.False(policy.NeedsRebuildOnLoad);

        // Case 5: Enqueue failure aborts only the matching generation and clears HasInFlightAsync.
        var gen4 = policy.BeginAsyncRebuild();
        Assert.True(policy.HasInFlightAsync);
        policy.AbortAsyncRebuild(gen4 - 1);
        Assert.True(policy.HasInFlightAsync);
        policy.AbortAsyncRebuild(gen4);
        Assert.False(policy.HasInFlightAsync);

        // Case 6: Empty/cleared buffer restores double.NaN sentinel; seeding on first append avoids redundant rebuilds.
        policy.RecordEmptyOrCleared();
        Assert.True(double.IsNaN(policy.LastRebuiltWrapWidth));
        Assert.True(policy.HasWrapWidthChanged(690.0));
        policy.RecordWrapWidthIfUnset(690.0);
        Assert.False(policy.HasWrapWidthChanged(690.0));
        policy.RecordWrapWidthIfUnset(500.0);
        Assert.Equal(690.0, policy.LastRebuiltWrapWidth);
    }

    private static RenderedFrameItem MakeFrame(
        long seq,
        string text,
        string timestamp = "10:15:01.024",
        string badge = "RX") =>
        new()
        {
            SequenceId = seq,
            Direction = badge == "TX" ? FrameDirection.Tx : FrameDirection.Rx,
            TimestampText = timestamp,
            DirectionBadge = badge,
            PlainText = text,
            WrapsPayload = true,
        };
}
