using ChingSerials.Core.Session;

namespace ChingSerials.Core.Automation;

public sealed record QuickCommand(
    string Id,
    string Name,
    string Payload,
    PayloadFormat Format = PayloadFormat.Text,
    TextEncodingKind Encoding = TextEncodingKind.Utf8,
    LineEndingKind LineEnding = LineEndingKind.CrLf,
    string? ChecksumProviderId = null,
    string GroupName = "Default",
    int Order = 0,
    int? ShortcutSlot = null)
{
    public SendRequest ToSendRequest() => new(Payload, Format, Encoding, LineEnding, ChecksumProviderId);
}

public interface IQuickCommandStore
{
    IReadOnlyList<QuickCommand> GetAll();

    event EventHandler? Changed;

    Task LoadAsync(CancellationToken ct = default);

    Task UpsertAsync(QuickCommand command, CancellationToken ct = default);

    Task DeleteAsync(string id, CancellationToken ct = default);

    Task ReorderAsync(IReadOnlyList<string> orderedIds, CancellationToken ct = default);

    Task ImportAsync(string filePath, bool merge = true, CancellationToken ct = default);

    Task ExportAsync(string filePath, CancellationToken ct = default);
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
