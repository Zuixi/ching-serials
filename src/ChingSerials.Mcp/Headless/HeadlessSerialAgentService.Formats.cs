using System.Security.AccessControl;
using System.Security.Principal;
using ChingSerials.Core;
using ChingSerials.Core.Automation;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;

namespace ChingSerials.Mcp.Headless;

/// <summary>Shared parsing, formatting, and capture-sandbox helpers for the headless agent.</summary>
internal sealed partial class HeadlessSerialAgentService
{
    private const string CaptureNameFallback = "capture";
    private const int MinCaptureMegabytes = 1;
    private const int MaxCaptureMegabytes = 4_096;
    private const int MaxSequenceTimeoutMs = 120_000;

    private static long DescribeDuration(HeadlessTab tab) =>
        tab.CaptureStartedUtc is { } started
            ? Math.Max(0, (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds)
            : 0;

    private static string SanitizeCaptureFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return $"{CaptureNameFallback}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.bin";
        }

        var name = Path.GetFileName(fileName.Trim());
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (var character in name)
        {
            builder.Append(char.IsLetterOrDigit(character) || character is '.' or '_' or '-' ? character : '_');
        }

        var sanitized = builder.ToString().Trim('.', ' ');
        return string.IsNullOrWhiteSpace(sanitized)
            ? $"{CaptureNameFallback}-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.bin"
            : sanitized;
    }

    private static void ApplyCurrentUserOnlyAcl(string directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User
            ?? throw new InvalidOperationException("The current process has no user SID.");

        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            user,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, domainSid: null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, domainSid: null),
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));

        new DirectoryInfo(directory).SetAccessControl(security);
    }

    private static SequenceStepExpectation ParseExpectation(McpExpectSpec spec) => new(
        spec.Pattern ?? string.Empty,
        ParseMatchMode(spec.MatchMode),
        spec.CaseSensitive,
        spec.MatchEncoding,
        spec.TimeoutMs);

    private static AutoReplyMatchMode ParseMatchMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "equals" or "equal" => AutoReplyMatchMode.Equals,
        "starts_with" or "startswith" or "prefix" => AutoReplyMatchMode.StartsWith,
        "regex" => AutoReplyMatchMode.Regex,
        "hex_prefix" => AutoReplyMatchMode.HexPrefix,
        _ => AutoReplyMatchMode.Contains,
    };

    private static SequenceFailurePolicy ParseFailurePolicy(string? policy) =>
        policy?.Trim().ToLowerInvariant() switch
        {
            "retry" or "retry_then_stop" => SequenceFailurePolicy.RetryThenStop,
            "continue" => SequenceFailurePolicy.Continue,
            _ => SequenceFailurePolicy.Stop,
        };

    private static bool TryParsePayloadFormat(string? format, out PayloadFormat parsed)
    {
        switch (format?.Trim().ToLowerInvariant())
        {
            case null or "" or "text":
                parsed = PayloadFormat.Text;
                return true;
            case "hex":
                parsed = PayloadFormat.Hex;
                return true;
            case "mixed":
                parsed = PayloadFormat.Mixed;
                return true;
            default:
                parsed = PayloadFormat.Text;
                return false;
        }
    }

    private static bool TryParseLineEnding(string? lineEnding, out LineEndingKind parsed)
    {
        switch (lineEnding?.Trim().ToLowerInvariant())
        {
            case null or "" or "none":
                parsed = LineEndingKind.None;
                return true;
            case "lf":
                parsed = LineEndingKind.Lf;
                return true;
            case "cr":
                parsed = LineEndingKind.Cr;
                return true;
            case "crlf":
                parsed = LineEndingKind.CrLf;
                return true;
            default:
                parsed = LineEndingKind.None;
                return false;
        }
    }

    private static RecordingFormat ParseRecordingFormat(string? format) => format?.Trim().ToLowerInvariant() switch
    {
        "text" or "txt" => RecordingFormat.TimestampedTextLog,
        "hex" => RecordingFormat.TimestampedHexLog,
        _ => RecordingFormat.RawBinary,
    };

    private static string DescribeStepState(SequenceStepState state) => state switch
    {
        SequenceStepState.Idle => "idle",
        SequenceStepState.Sending => "sending",
        SequenceStepState.WaitingExpect => "waiting_expect",
        SequenceStepState.Delaying => "delaying",
        SequenceStepState.Passed => "passed",
        SequenceStepState.FailedTimeout => "failed_timeout",
        SequenceStepState.FailedQueueOverflow => "failed_queue_overflow",
        SequenceStepState.FailedTransport => "failed_transport",
        SequenceStepState.Skipped => "skipped",
        SequenceStepState.Cancelled => "cancelled",
        _ => "unknown",
    };
}
