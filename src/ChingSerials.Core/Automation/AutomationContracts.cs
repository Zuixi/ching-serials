using ChingSerials.Core.Session;

namespace ChingSerials.Core.Automation;

public sealed record QuickCommandGroup(
    string Id,
    string Name,
    int Order = 0,
    int DefaultDelayMs = 100);

public sealed record QuickCommand(
    string Id,
    string Name,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.None,
    string? ChecksumProviderId = null,
    string GroupName = "Default",
    int Order = 0,
    int? ShortcutSlot = null,
    string? GroupId = null,
    int? DelayAfterMs = null)
{
    public SendRequest ToSendRequest(FrameOrigin origin = FrameOrigin.User) =>
        new(
            RawInput: Payload,
            Format: Format,
            Encoding: Encoding,
            LineEnding: Format == PayloadFormat.Hex ? LineEndingKind.None : LineEnding,
            ChecksumProviderId: ChecksumProviderId,
            Origin: origin);
}

public sealed record QuickCommandsDocument(
    int SchemaVersion,
    IReadOnlyList<QuickCommandGroup> Groups,
    IReadOnlyList<QuickCommand> Commands);

public interface IQuickCommandStore
{
    IReadOnlyList<QuickCommandGroup> GetGroups();

    IReadOnlyList<QuickCommand> GetAll();

    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task UpsertGroupAsync(QuickCommandGroup group, CancellationToken ct = default);

    Task RenameGroupAsync(string groupId, string newName, CancellationToken ct = default);

    Task DeleteGroupAsync(string groupId, bool deleteCommands = false, CancellationToken ct = default);

    Task ReorderGroupsAsync(IReadOnlyList<string> orderedGroupIds, CancellationToken ct = default);

    Task UpsertAsync(QuickCommand command, CancellationToken ct = default);

    Task DeleteAsync(string id, CancellationToken ct = default);

    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);

    Task MoveCommandsToGroupAsync(IReadOnlyList<string> commandIds, string targetGroupId, CancellationToken ct = default);

    Task ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);

    Task<int> ImportSscomAsync(string filePath, string? targetGroupName = null, CancellationToken ct = default);

    Task ExportAsync(string filePath, CancellationToken ct = default);

    Task ExportGroupAsync(string filePath, string groupId, CancellationToken ct = default);
}

public sealed record PeriodicSendOptions(
    SendRequest Request,
    int IntervalMs,
    int? MaxCount = null);

public readonly record struct PeriodicSendStatus(
    bool IsRunning,
    long SentCount,
    int IntervalMs,
    int? MaxCount);

public interface IPeriodicSender : IAsyncDisposable
{
    PeriodicSendStatus Status { get; }

    event EventHandler<PeriodicSendStatus>? StatusChanged;

    void Start(IPortSession session, PeriodicSendOptions options);

    Task StopAsync();
}

public readonly record struct SequenceRunStatus(
    bool IsRunning,
    int CurrentIndex,
    int TotalCount,
    string? CurrentCommandId,
    string? CurrentCommandName);

public interface IQuickCommandSequenceRunner : IAsyncDisposable
{
    SequenceRunStatus Status { get; }

    event EventHandler<SequenceRunStatus>? StatusChanged;

    void Start(
        IPortSession session,
        IReadOnlyList<QuickCommand> commands,
        int defaultDelayMs = 100);

    Task StopAsync();
}
