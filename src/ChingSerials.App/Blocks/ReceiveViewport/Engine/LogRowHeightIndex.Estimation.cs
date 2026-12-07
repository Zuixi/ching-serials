namespace ChingSerials.App.Blocks.ReceiveViewport.Engine;

public sealed partial class LogRowHeightIndex
{
    private const int TabStopCells = 8;

    /// <summary>
    /// Fast O(text.Length) height estimator before DirectWrite measures a row. Exact for
    /// non-wrapping modes (HEX / HEX+ASCII) and closely approximates wrapped Text mode
    /// including wide CJK characters, tabs, and standalone CR line breaks.
    /// </summary>
    public static double EstimateRowHeight(
        string plainText,
        bool wrapsPayload,
        double payloadWidth,
        double charAdvance,
        double lineHeight,
        double verticalPadding)
    {
        var safeLineHeight = Math.Max(8.0, lineHeight);
        var safePad = Math.Max(0.0, verticalPadding);
        if (string.IsNullOrEmpty(plainText))
        {
            return safeLineHeight + safePad;
        }

        var lineCount = 1;
        if (!wrapsPayload || payloadWidth <= 0.0 || charAdvance <= 0.0)
        {
            for (var i = 0; i < plainText.Length; i++)
            {
                var c = plainText[i];
                if (c == '\n')
                {
                    lineCount++;
                }
                else if (c == '\r' && (i + 1 >= plainText.Length || plainText[i + 1] != '\n'))
                {
                    // DirectWrite treats a standalone CR (not paired with LF) as a mandatory line break.
                    lineCount++;
                }
            }

            return (lineCount * safeLineHeight) + safePad;
        }

        var cellsPerLine = Math.Max(1, (int)Math.Floor(payloadWidth / charAdvance));
        var cellsInLine = 0;
        var currentWordCells = 0;
        var hasBreakOpportunity = false;

        for (var i = 0; i < plainText.Length; i++)
        {
            var c = plainText[i];
            if (c == '\r')
            {
                if (i + 1 < plainText.Length && plainText[i + 1] == '\n')
                {
                    continue;
                }

                lineCount++;
                cellsInLine = 0;
                currentWordCells = 0;
                hasBreakOpportunity = false;
                continue;
            }

            if (c == '\n')
            {
                lineCount++;
                cellsInLine = 0;
                currentWordCells = 0;
                hasBreakOpportunity = false;
                continue;
            }

            var isWide = IsWideChar(c);
            var cellWidth = c == '\t'
                ? TabStopCells - (cellsInLine % TabStopCells)
                : (isWide ? 2 : 1);
            var isBreak = isWide || c is ' ' or '\t' or '-' or '/' or ',' or ';' or ':';

            if (cellsInLine + cellWidth > cellsPerLine && cellsInLine > 0)
            {
                lineCount++;
                if (!isBreak && hasBreakOpportunity && currentWordCells > 0 && currentWordCells + cellWidth <= cellsPerLine)
                {
                    // Word-wrap: carry the trailing word cleanly onto the next line, matching DirectWrite.
                    cellsInLine = currentWordCells + cellWidth;
                    currentWordCells = cellsInLine;
                    hasBreakOpportunity = false;
                }
                else
                {
                    // On a wrapped line starting at column 0, a tab advances a full tab stop
                    // (DirectWrite refines exact fractional metrics when visible).
                    cellsInLine = c == '\t' ? TabStopCells : cellWidth;
                    currentWordCells = isBreak ? 0 : cellWidth;
                    hasBreakOpportunity = isBreak;
                }
            }
            else
            {
                cellsInLine += cellWidth;
                if (isBreak)
                {
                    currentWordCells = 0;
                    hasBreakOpportunity = true;
                }
                else
                {
                    currentWordCells += cellWidth;
                }
            }
        }

        return (lineCount * safeLineHeight) + safePad;
    }

    /// <summary>
    /// Estimates the horizontal pixel width of the widest explicit line in <paramref name="plainText"/>
    /// (used for HEX / HEX+ASCII horizontal scrolling).
    /// </summary>
    public static double EstimateUnwrappedWidth(string plainText, double charAdvance)
    {
        if (string.IsNullOrEmpty(plainText) || charAdvance <= 0.0)
        {
            return 0.0;
        }

        var maxCells = 0;
        var currentCells = 0;
        for (var i = 0; i < plainText.Length; i++)
        {
            var c = plainText[i];
            if (c == '\r')
            {
                if (i + 1 < plainText.Length && plainText[i + 1] == '\n')
                {
                    continue;
                }

                if (currentCells > maxCells)
                {
                    maxCells = currentCells;
                }

                currentCells = 0;
                continue;
            }

            if (c == '\n')
            {
                if (currentCells > maxCells)
                {
                    maxCells = currentCells;
                }

                currentCells = 0;
                continue;
            }

            currentCells += c == '\t'
                ? TabStopCells - (currentCells % TabStopCells)
                : (IsWideChar(c) ? 2 : 1);
        }

        if (currentCells > maxCells)
        {
            maxCells = currentCells;
        }

        return maxCells * charAdvance;
    }

    private static bool IsWideChar(char c) =>
        (c >= 0x1100 && c <= 0x115F)
        || (c >= 0x2E80 && c <= 0xA4CF)
        || (c >= 0xAC00 && c <= 0xD7A3)
        || (c >= 0xF900 && c <= 0xFAFF)
        || (c >= 0xFE10 && c <= 0xFE6F)
        || (c >= 0xFF00 && c <= 0xFF60);
}
