namespace ChingSerials.Core.Mcp;

/// <summary>
/// Pure wire-time arithmetic shared by the policy gate and the MCP workspace bridge.
/// Bit accounting per Spec 12 §5.3: start bit + data bits + parity bit (when enabled) + stop bits.
/// </summary>
public static class WireTimeEstimator
{
    public const int MaxWireTimeMs = 30_000;
    public const int ExpectTotalBudgetMs = 55_000;
    private const int MinimumWriteTimeoutMs = 10_000;

    public static double ComputeBitsPerChar(SerialConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var parityBits = config.Parity == SerialParity.None ? 0 : 1;
        var stopBits = config.StopBits switch
        {
            SerialStopBits.OnePointFive => 1.5,
            SerialStopBits.Two => 2.0,
            _ => 1.0,
        };

        return 1 + config.DataBits + parityBits + stopBits;
    }

    public static double EstimateWireTimeMs(int payloadBytes, SerialConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentOutOfRangeException.ThrowIfNegative(payloadBytes);

        if (config.BaudRate <= 0)
        {
            return double.PositiveInfinity;
        }

        return payloadBytes * ComputeBitsPerChar(config) * 1_000.0 / config.BaudRate;
    }

    public static bool IsPayloadTooSlow(int payloadBytes, SerialConfig config) =>
        EstimateWireTimeMs(payloadBytes, config) > MaxWireTimeMs;

    public static int ComputeWriteTimeoutMs(int payloadBytes, SerialConfig config)
    {
        var wireMs = EstimateWireTimeMs(payloadBytes, config);
        if (double.IsPositiveInfinity(wireMs))
        {
            return int.MaxValue;
        }

        var scaled = (wireMs * 1.5) + 2_000.0;
        return (int)Math.Min(int.MaxValue, Math.Max(MinimumWriteTimeoutMs, Math.Ceiling(scaled)));
    }

    public static bool ExceedsExpectTotalBudget(int payloadBytes, SerialConfig config, int expectTimeoutMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectTimeoutMs);

        var wireMs = EstimateWireTimeMs(payloadBytes, config);
        return wireMs + expectTimeoutMs > ExpectTotalBudgetMs;
    }
}
