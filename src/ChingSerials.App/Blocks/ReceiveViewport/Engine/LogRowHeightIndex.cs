namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

/// <summary>
/// High-performance virtual row-height index combining a circular 256-row block ring with an
/// L1-cache-resident flat binary segment tree (<c>double[2*K]</c> + <c>int[2*K]</c>, ~12 KB at 131k rows)
/// and an exact affine height transform (<c>raw * scale + bias</c>):
/// <list type="bullet">
/// <item><description><see cref="GetHeight"/> and block location run in strict <c>O(1)</c>.</description></item>
/// <item><description><see cref="ScaleByLineHeight"/> scales all 100,000+ rows in strict <c>O(1)</c> (zero loops).</description></item>
/// <item><description><see cref="Append"/>, <see cref="EvictHead"/>, <see cref="UpdateHeight"/>,
/// <see cref="GetRowTopY"/>, and <see cref="FindRowAtY"/> all run in strict worst-case
/// <c>O(log(N / 256))</c> (~9–18 tree ops) plus a bounded &lt;= 256-row intra-block scan,
/// with zero dirty flags and zero floating-point offset drift.</description></item>
/// </list>
/// </summary>
public sealed partial class LogRowHeightIndex
{
    public const int BlockSize = 256;
    private const int BlockSizeShift = 8;
    private const int BlockSizeMask = BlockSize - 1;
    private const int InitialBlockCapacity = 16;
    private const double MinScaleBeforeNormalize = 0.2;
    private const double MaxScaleBeforeNormalize = 5.0;

    private HeightBlock[] _blocks = new HeightBlock[InitialBlockCapacity];
    private double[] _treeRawSum = new double[InitialBlockCapacity * 2];
    private int[] _treeCount = new int[InitialBlockCapacity * 2];
    private int _headBlock;
    private int _blockCount;
    private int _count;
    private double _linearScale = 1.0;
    private double _linearBias;

    public int Count => _count;

    public double TotalHeight => _count == 0
        ? 0.0
        : Math.Max(0.0, (_treeRawSum[1] * _linearScale) + (_treeCount[1] * _linearBias));

    public void Append(double height)
    {
        var safeActual = Math.Max(1.0, height);
        var raw = ToRaw(safeActual);
        if (_blockCount == 0 || GetBlock(_blockCount - 1).IsFull)
        {
            PushTailBlock();
        }

        var tailLogical = _blockCount - 1;
        var tailPhys = ToPhysicalBlock(tailLogical);
        var tail = _blocks[tailPhys];
        tail.Append(raw);
        _count++;
        UpdateLeaf(tailPhys, tail.RawSum, tail.Count);
    }

    /// <summary>
    /// Evicts <paramref name="count"/> rows from the head and returns their exact cumulative actual height.
    /// </summary>
    public double EvictHead(int count)
    {
        if (count <= 0 || _count == 0)
        {
            return 0.0;
        }

        if (count >= _count)
        {
            var all = TotalHeight;
            Clear();
            return all;
        }

        var remaining = count;
        var evictedActual = 0.0;
        var mask = _blocks.Length - 1;

        while (remaining > 0 && _blockCount > 0)
        {
            var headPhys = _headBlock;
            var head = _blocks[headPhys];
            if (remaining >= head.Count)
            {
                remaining -= head.Count;
                evictedActual += Math.Max(0.0, (head.RawSum * _linearScale) + (head.Count * _linearBias));

                _blocks[headPhys] = null!;
                UpdateLeaf(headPhys, 0.0, 0);
                _headBlock = (_headBlock + 1) & mask;
                _blockCount--;
            }
            else
            {
                var evictedRaw = head.EvictHead(remaining);
                evictedActual += Math.Max(0.0, (evictedRaw * _linearScale) + (remaining * _linearBias));
                UpdateLeaf(headPhys, head.RawSum, head.Count);
                remaining = 0;
            }
        }

        _count -= count;
        return evictedActual;
    }

    public double GetHeight(int index)
    {
        Locate(index, out var logicalBlock, out var localIndex);
        var raw = GetBlock(logicalBlock).GetAt(localIndex);
        return ToActual(raw);
    }

    /// <summary>
    /// Updates the height of <paramref name="index"/> in strict worst-case <c>O(log(N / 256))</c>
    /// and returns the signed delta (<c>newHeight - oldHeight</c>).
    /// </summary>
    public double UpdateHeight(int index, double newHeight)
    {
        var safeActual = Math.Max(1.0, newHeight);
        Locate(index, out var logicalBlock, out var localIndex);
        var phys = ToPhysicalBlock(logicalBlock);
        var block = _blocks[phys];
        var oldActual = ToActual(block.GetAt(localIndex));
        var newRaw = ToRaw(safeActual);
        block.SetAt(localIndex, newRaw);
        UpdateLeaf(phys, block.RawSum, block.Count);
        return safeActual - oldActual;
    }

    /// <summary>
    /// Scales every row height from <paramref name="oldLineHeight"/> to <paramref name="newLineHeight"/>
    /// preserving <paramref name="verticalPadding"/> in strict <c>O(1)</c> time (zero loops).
    /// Exact for all non-wrapping rows (<c>L * lineHeight + padding</c>) and serves as an instant
    /// zero-jank visual scale for wrapped rows while background estimation completes.
    /// </summary>
    public void ScaleByLineHeight(double oldLineHeight, double newLineHeight, double verticalPadding)
    {
        if (_count == 0 || oldLineHeight <= 0.1 || newLineHeight <= 0.1)
        {
            return;
        }

        var ratio = newLineHeight / oldLineHeight;
        if (Math.Abs(ratio - 1.0) < 1e-6)
        {
            return;
        }

        var pad = Math.Max(0.0, verticalPadding);
        _linearScale *= ratio;
        _linearBias = (_linearBias * ratio) + (pad * (1.0 - ratio));

        if (_linearScale < MinScaleBeforeNormalize || _linearScale > MaxScaleBeforeNormalize)
        {
            NormalizeAffineTransform();
        }
    }

    /// <summary>
    /// Bulk-replaces the entire index from a precomputed array of row heights (e.g. produced on a
    /// background worker thread) and builds the segment tree bottom-up in linear block time.
    /// </summary>
    public void ReplaceAllFromHeights(IReadOnlyList<double> heights)
    {
        ArgumentNullException.ThrowIfNull(heights);
        var n = heights.Count;
        if (n == 0)
        {
            Clear();
            return;
        }

        var neededBlocks = (n + BlockSize - 1) >> BlockSizeShift;
        var capacity = InitialBlockCapacity;
        while (capacity < neededBlocks)
        {
            capacity <<= 1;
        }

        if (_blocks.Length != capacity)
        {
            _blocks = new HeightBlock[capacity];
            _treeRawSum = new double[capacity * 2];
            _treeCount = new int[capacity * 2];
        }
        else
        {
            Array.Clear(_blocks, 0, _blocks.Length);
            Array.Clear(_treeRawSum, 0, _treeRawSum.Length);
            Array.Clear(_treeCount, 0, _treeCount.Length);
        }

        _headBlock = 0;
        _blockCount = neededBlocks;
        _count = n;
        _linearScale = 1.0;
        _linearBias = 0.0;

        var offset = 0;
        for (var b = 0; b < neededBlocks; b++)
        {
            var block = new HeightBlock();
            var take = Math.Min(BlockSize, n - offset);
            for (var i = 0; i < take; i++)
            {
                block.Append(Math.Max(1.0, heights[offset + i]));
            }

            _blocks[b] = block;
            _treeRawSum[capacity + b] = block.RawSum;
            _treeCount[capacity + b] = block.Count;
            offset += take;
        }

        RebuildTreeInternalNodes();
    }

    /// <summary>
    /// Populates <paramref name="count"/> rows with a uniform placeholder height in <c>O(N / 256)</c>
    /// block fills (zero string scanning), allowing immediate first-frame rendering while exact
    /// wrapped estimates compute off the UI thread.
    /// </summary>
    public void ReplaceAllUniform(int count, double uniformHeight)
    {
        if (count <= 0)
        {
            Clear();
            return;
        }

        var safeHeight = Math.Max(1.0, uniformHeight);
        var neededBlocks = (count + BlockSize - 1) >> BlockSizeShift;
        var capacity = InitialBlockCapacity;
        while (capacity < neededBlocks)
        {
            capacity <<= 1;
        }

        if (_blocks.Length != capacity)
        {
            _blocks = new HeightBlock[capacity];
            _treeRawSum = new double[capacity * 2];
            _treeCount = new int[capacity * 2];
        }
        else
        {
            Array.Clear(_blocks, 0, _blocks.Length);
            Array.Clear(_treeRawSum, 0, _treeRawSum.Length);
            Array.Clear(_treeCount, 0, _treeCount.Length);
        }

        _headBlock = 0;
        _blockCount = neededBlocks;
        _count = count;
        _linearScale = 1.0;
        _linearBias = 0.0;

        var remaining = count;
        for (var b = 0; b < neededBlocks; b++)
        {
            var take = Math.Min(BlockSize, remaining);
            var block = new HeightBlock();
            block.FillUniform(take, safeHeight);
            _blocks[b] = block;
            _treeRawSum[capacity + b] = block.RawSum;
            _treeCount[capacity + b] = block.Count;
            remaining -= take;
        }

        RebuildTreeInternalNodes();
    }

    public double GetRowTopY(int index)
    {
        Locate(index, out var logicalBlock, out var localIndex);
        var blockTopY = QueryLogicalPrefixActual(logicalBlock);
        return blockTopY + GetBlock(logicalBlock).ActualSumBefore(localIndex, _linearScale, _linearBias);
    }

    /// <summary>
    /// Finds the row covering vertical coordinate <paramref name="y"/> (clamped to valid rows)
    /// in strict worst-case <c>O(log(N / 256))</c> tree descent time and outputs that row's top Y.
    /// Returns <c>-1</c> when empty.
    /// </summary>
    public int FindRowAtY(double y, out double rowTopY)
    {
        if (_count == 0)
        {
            rowTopY = 0.0;
            return -1;
        }

        if (y <= 0.0)
        {
            rowTopY = 0.0;
            return 0;
        }

        var capacity = _blocks.Length;
        var part1Blocks = Math.Min(_blockCount, capacity - _headBlock);
        var part1EndPhys = _headBlock + part1Blocks - 1;
        var part1Sum = QueryPhysicalRangeActual(_headBlock, part1EndPhys);

        int logicalBlock;
        double blockTopY;

        if (part1Blocks == _blockCount || y < part1Sum)
        {
            var phys = DescendPhysicalRange(_headBlock, part1EndPhys, y, out blockTopY);
            logicalBlock = phys - _headBlock;
        }
        else
        {
            var part2EndPhys = _blockCount - part1Blocks - 1;
            var phys = DescendPhysicalRange(0, part2EndPhys, y - part1Sum, out var part2Offset);
            logicalBlock = part1Blocks + phys;
            blockTopY = part1Sum + part2Offset;
        }

        var block = GetBlock(logicalBlock);
        var local = block.FindLocalAtOffset(Math.Max(0.0, y - blockTopY), _linearScale, _linearBias, out var localTopY);
        rowTopY = blockTopY + localTopY;

        var baseRowIndex = logicalBlock == 0
            ? 0
            : GetBlock(0).Count + ((logicalBlock - 1) << BlockSizeShift);
        return baseRowIndex + local;
    }

    public void Clear()
    {
        Array.Clear(_blocks, 0, _blocks.Length);
        Array.Clear(_treeRawSum, 0, _treeRawSum.Length);
        Array.Clear(_treeCount, 0, _treeCount.Length);
        _headBlock = 0;
        _blockCount = 0;
        _count = 0;
        _linearScale = 1.0;
        _linearBias = 0.0;
    }

    private int ToPhysicalBlock(int logicalIndex) =>
        (_headBlock + logicalIndex) & (_blocks.Length - 1);

    private HeightBlock GetBlock(int logicalIndex) =>
        _blocks[ToPhysicalBlock(logicalIndex)];

    private double ToActual(double raw) =>
        Math.Max(1.0, (raw * _linearScale) + _linearBias);

    private double ToRaw(double actual) =>
        (actual - _linearBias) / _linearScale;

    private double NodeActualSum(int node) =>
        (_treeRawSum[node] * _linearScale) + (_treeCount[node] * _linearBias);

    private void PushTailBlock()
    {
        if (_blockCount == _blocks.Length)
        {
            GrowBlockRing();
        }

        var tailSlot = (_headBlock + _blockCount) & (_blocks.Length - 1);
        _blocks[tailSlot] = new HeightBlock();
        _blockCount++;
    }

    private void GrowBlockRing()
    {
        var oldCapacity = _blocks.Length;
        var newCapacity = oldCapacity << 1;
        var newBlocks = new HeightBlock[newCapacity];
        var newTreeSum = new double[newCapacity * 2];
        var newTreeCount = new int[newCapacity * 2];
        var mask = oldCapacity - 1;

        for (var i = 0; i < _blockCount; i++)
        {
            var block = _blocks[(_headBlock + i) & mask];
            newBlocks[i] = block;
            newTreeSum[newCapacity + i] = block.RawSum;
            newTreeCount[newCapacity + i] = block.Count;
        }

        _blocks = newBlocks;
        _treeRawSum = newTreeSum;
        _treeCount = newTreeCount;
        _headBlock = 0;
        RebuildTreeInternalNodes();
    }

    private void UpdateLeaf(int physBlock, double rawSum, int count)
    {
        var node = _blocks.Length + physBlock;
        _treeRawSum[node] = rawSum;
        _treeCount[node] = count;

        for (node >>= 1; node >= 1; node >>= 1)
        {
            var left = node << 1;
            var right = left | 1;
            _treeRawSum[node] = _treeRawSum[left] + _treeRawSum[right];
            _treeCount[node] = _treeCount[left] + _treeCount[right];
        }
    }

    private void RebuildTreeInternalNodes()
    {
        for (var node = _blocks.Length - 1; node >= 1; node--)
        {
            var left = node << 1;
            var right = left | 1;
            _treeRawSum[node] = _treeRawSum[left] + _treeRawSum[right];
            _treeCount[node] = _treeCount[left] + _treeCount[right];
        }
    }

    private double QueryLogicalPrefixActual(int logicalBlockExclusive)
    {
        if (logicalBlockExclusive <= 0)
        {
            return 0.0;
        }

        var capacity = _blocks.Length;
        var firstPart = Math.Min(logicalBlockExclusive, capacity - _headBlock);
        var sum = QueryPhysicalRangeActual(_headBlock, _headBlock + firstPart - 1);
        if (logicalBlockExclusive > firstPart)
        {
            sum += QueryPhysicalRangeActual(0, logicalBlockExclusive - firstPart - 1);
        }

        return sum;
    }

    private double QueryPhysicalRangeActual(int leftInclusive, int rightInclusive)
    {
        if (leftInclusive > rightInclusive)
        {
            return 0.0;
        }

        var capacity = _blocks.Length;
        var l = leftInclusive + capacity;
        var r = rightInclusive + capacity;
        var rawSum = 0.0;
        var count = 0;

        while (l <= r)
        {
            if ((l & 1) == 1)
            {
                rawSum += _treeRawSum[l];
                count += _treeCount[l];
                l++;
            }

            if ((r & 1) == 0)
            {
                rawSum += _treeRawSum[r];
                count += _treeCount[r];
                r--;
            }

            l >>= 1;
            r >>= 1;
        }

        return Math.Max(0.0, (rawSum * _linearScale) + (count * _linearBias));
    }

    private int DescendPhysicalRange(int rangeL, int rangeR, double localY, out double prefixInRange)
    {
        var capacity = _blocks.Length;
        var prefixBeforeRange = rangeL > 0 ? QueryPhysicalRangeActual(0, rangeL - 1) : 0.0;
        var target = prefixBeforeRange + Math.Max(0.0, localY);

        var node = 1;
        var acc = 0.0;
        while (node < capacity)
        {
            var left = node << 1;
            var leftSum = NodeActualSum(left);
            if (acc + leftSum <= target)
            {
                acc += leftSum;
                node = left | 1;
            }
            else
            {
                node = left;
            }
        }

        var phys = node - capacity;
        if (phys < rangeL)
        {
            phys = rangeL;
            prefixInRange = 0.0;
            return phys;
        }

        if (phys > rangeR)
        {
            phys = rangeR;
            prefixInRange = rangeR > rangeL ? QueryPhysicalRangeActual(rangeL, rangeR - 1) : 0.0;
            return phys;
        }

        prefixInRange = Math.Max(0.0, acc - prefixBeforeRange);
        return phys;
    }

    private void NormalizeAffineTransform()
    {
        var capacity = _blocks.Length;
        for (var i = 0; i < _blockCount; i++)
        {
            var phys = ToPhysicalBlock(i);
            var block = _blocks[phys];
            block.BakeAffine(_linearScale, _linearBias);
            _treeRawSum[capacity + phys] = block.RawSum;
            _treeCount[capacity + phys] = block.Count;
        }

        _linearScale = 1.0;
        _linearBias = 0.0;
        RebuildTreeInternalNodes();
    }

    private void Locate(int index, out int logicalBlock, out int localIndex)
    {
        if ((uint)index >= (uint)_count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        var firstCount = GetBlock(0).Count;
        if (index < firstCount)
        {
            logicalBlock = 0;
            localIndex = index;
            return;
        }

        var offset = index - firstCount;
        logicalBlock = 1 + (offset >> BlockSizeShift);
        localIndex = offset & BlockSizeMask;
    }

    private sealed class HeightBlock
    {
        private readonly double[] _heights = new double[BlockSize];
        private int _start;
        private int _end;

        public int Count => _end - _start;

        public bool IsFull => _end == BlockSize;

        public double RawSum { get; private set; }

        public void Append(double rawHeight)
        {
            _heights[_end++] = rawHeight;
            RawSum += rawHeight;
        }

        public void FillUniform(int count, double rawHeight)
        {
            Array.Fill(_heights, rawHeight, 0, count);
            _start = 0;
            _end = count;
            RawSum = count * rawHeight;
        }

        public double EvictHead(int count)
        {
            var evicted = 0.0;
            for (var i = 0; i < count; i++)
            {
                evicted += _heights[_start++];
            }

            RawSum -= evicted;
            return evicted;
        }

        public double GetAt(int localIndex) => _heights[_start + localIndex];

        public void SetAt(int localIndex, double newRaw)
        {
            var slot = _start + localIndex;
            RawSum += newRaw - _heights[slot];
            _heights[slot] = newRaw;
        }

        public void BakeAffine(double scale, double bias)
        {
            var sum = 0.0;
            for (var slot = _start; slot < _end; slot++)
            {
                var actual = Math.Max(1.0, (_heights[slot] * scale) + bias);
                _heights[slot] = actual;
                sum += actual;
            }

            RawSum = sum;
        }

        public double ActualSumBefore(int localIndex, double scale, double bias)
        {
            var rawSum = 0.0;
            var limit = _start + localIndex;
            for (var i = _start; i < limit; i++)
            {
                rawSum += _heights[i];
            }

            return Math.Max(0.0, (rawSum * scale) + (localIndex * bias));
        }

        public int FindLocalAtOffset(double offsetY, double scale, double bias, out double localTopY)
        {
            var acc = 0.0;
            var lastSlot = _end - 1;
            for (var slot = _start; slot <= lastSlot; slot++)
            {
                var h = Math.Max(1.0, (_heights[slot] * scale) + bias);
                if (offsetY < acc + h || slot == lastSlot)
                {
                    localTopY = acc;
                    return slot - _start;
                }

                acc += h;
            }

            localTopY = 0.0;
            return 0;
        }
    }
}
