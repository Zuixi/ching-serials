using System.Globalization;

namespace ChingSerials.Core;

/// <summary>
/// Baud-rate parsing, validation, and presentation-ordering rules shared by the UI and storage layers.
/// Custom (non-standard) rates are first-class: any integer in the supported range is accepted.
/// </summary>
public static class BaudRateRules
{
    public const int MinBaudRate = 110;

    public const int MaxBaudRate = 4_000_000;

    public const int MaxRecentBaudRates = 5;

    public static readonly IReadOnlyList<int> StandardBaudRates = Array.AsReadOnly<int>(
    [
        110,
        300,
        600,
        1200,
        2400,
        4800,
        9600,
        14400,
        19200,
        38400,
        57600,
        115200,
        128000,
        230400,
        256000,
        460800,
        500000,
        921600,
        1000000,
        1500000,
        2000000,
        3000000,
        4000000,
    ]);

    public static bool IsValid(int baudRate) => baudRate is >= MinBaudRate and <= MaxBaudRate;

    public static bool TryParse(string? text, out int baudRate)
    {
        baudRate = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        if (!IsValid(parsed))
        {
            return false;
        }

        baudRate = parsed;
        return true;
    }

    /// <summary>
    /// Validates, de-duplicates (first occurrence wins), and caps a recent-rates list. This is the
    /// single normalization path shared by <see cref="BuildOptions"/>, <see cref="RecordRecent"/>,
    /// and settings sanitization.
    /// </summary>
    public static int[] NormalizeRecent(IReadOnlyList<int>? recentRates)
    {
        if (recentRates is null || recentRates.Count == 0)
        {
            return [];
        }

        var seen = new HashSet<int>();
        var normalized = new List<int>(MaxRecentBaudRates);
        foreach (var rate in recentRates)
        {
            if (normalized.Count >= MaxRecentBaudRates)
            {
                break;
            }

            if (IsValid(rate) && seen.Add(rate))
            {
                normalized.Add(rate);
            }
        }

        return [.. normalized];
    }

    /// <summary>
    /// Builds the dropdown order: recently used rates first (most recent first, capped), then the
    /// standard rates that are not already present.
    /// </summary>
    public static IReadOnlyList<int> BuildOptions(IReadOnlyList<int>? recentRates)
    {
        var recent = NormalizeRecent(recentRates);
        var options = new List<int>(MaxRecentBaudRates + StandardBaudRates.Count);
        var seen = new HashSet<int>(recent);

        options.AddRange(recent);
        foreach (var rate in StandardBaudRates)
        {
            if (seen.Add(rate))
            {
                options.Add(rate);
            }
        }

        return [.. options];
    }

    /// <summary>
    /// Returns a new most-recent-first list with <paramref name="baudRate"/> promoted to the front.
    /// Invalid input rates are dropped rather than persisted.
    /// </summary>
    public static int[] RecordRecent(IReadOnlyList<int>? recentRates, int baudRate)
    {
        if (!IsValid(baudRate))
        {
            return NormalizeRecent(recentRates);
        }

        var combined = new List<int>(MaxRecentBaudRates + 1) { baudRate };
        if (recentRates is not null)
        {
            combined.AddRange(recentRates);
        }

        return NormalizeRecent(combined);
    }
}
