using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace ChingSerials.Mcp.Protocol;

/// <summary>Argument shape for the optional <c>serial_send.expect</c> assertion (Spec 12 §6.5).</summary>
public sealed class McpExpectArguments
{
    [Description("Match mode: contains, equals, starts_with, regex, or hex_prefix.")]
    [JsonPropertyName("match_mode")]
    public string MatchMode { get; init; } = "contains";

    [Description("Pattern to match against received data.")]
    [JsonPropertyName("pattern")]
    public string Pattern { get; init; } = string.Empty;

    [Description("Time to wait for a match, in milliseconds.")]
    [Range(50, 30_000)]
    [JsonPropertyName("timeout_ms")]
    public int TimeoutMs { get; init; } = 2_000;

    [Description("Whether text matching is case-sensitive.")]
    [JsonPropertyName("case_sensitive")]
    public bool CaseSensitive { get; init; }

    [Description("Encoding used to decode text while matching: utf8, gbk, gb18030, or ascii.")]
    [JsonPropertyName("match_encoding")]
    public string MatchEncoding { get; init; } = "utf8";
}

/// <summary>One inline step of <c>serial_run_sequence</c> (Spec 12 §6.5).</summary>
public sealed class McpSequenceStepArguments
{
    [Description("Optional human-readable step name.")]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [Description("Payload to send.")]
    [JsonPropertyName("payload")]
    public string Payload { get; init; } = string.Empty;

    [Description("Payload format: text, hex, or mixed.")]
    [JsonPropertyName("format")]
    public string Format { get; init; } = "text";

    [Description("Text encoding: utf8, gbk, gb18030, or ascii.")]
    [JsonPropertyName("encoding")]
    public string Encoding { get; init; } = "utf8";

    [Description("Line ending appended to text payloads: none, lf, cr, or crlf.")]
    [JsonPropertyName("line_ending")]
    public string LineEnding { get; init; } = "crlf";

    [Description("Optional checksum provider id.")]
    [JsonPropertyName("checksum_id")]
    public string? ChecksumId { get; init; }

    [Description("Delay after the step completes, in milliseconds.")]
    [Range(0, 60_000)]
    [JsonPropertyName("delay_after_ms")]
    public int DelayAfterMs { get; init; } = 100;

    [Description("Optional expected response assertion.")]
    [JsonPropertyName("expect")]
    public McpExpectArguments? Expect { get; init; }

    [Description("Failure policy: stop, retry_then_stop, or continue.")]
    [JsonPropertyName("on_failure")]
    public string OnFailure { get; init; } = "stop";

    [Description("Retry count applied when the step fails.")]
    [Range(0, 10)]
    [JsonPropertyName("max_retries")]
    public int MaxRetries { get; init; }

    [Description("Delay between retries, in milliseconds.")]
    [Range(0, 10_000)]
    [JsonPropertyName("retry_delay_ms")]
    public int RetryDelayMs { get; init; } = 200;
}
