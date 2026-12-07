namespace ChingSerials.Core.Updates;

public enum InstallationFlavor : byte
{
    Portable = 0,
    Installed = 1,
    Store = 2,
}

public enum UpdateCheckTrigger : byte
{
    Automatic = 0,
    Manual = 1,
}

public enum UpdateCheckStatus : byte
{
    UpToDate = 0,
    UpdateAvailable = 1,
    Skipped = 2,
    Throttled = 3,
    Disabled = 4,
    Failed = 5,
}

public enum UpdateErrorKind : byte
{
    None = 0,
    Network = 1,
    Timeout = 2,
    HttpError = 3,
    InvalidManifest = 4,
    UntrustedHost = 5,
    ArtifactUnavailable = 6,
    SizeLimitExceeded = 7,
    HashMismatch = 8,
    IoError = 9,
    Cancelled = 10,
}

public enum UpdateDownloadStage : byte
{
    Connecting = 0,
    Downloading = 1,
    Verifying = 2,
    Completed = 3,
    Cancelled = 4,
    Failed = 5,
}

public sealed record UpdateArtifact(
    string FileName,
    Uri DownloadUri,
    string Sha256,
    long SizeBytes);

public sealed record UpdateReleaseInfo(
    SemanticVersion Version,
    string Tag,
    DateTimeOffset PublishedAtUtc,
    Uri ReleasePageUri,
    string ReleaseNotes,
    bool IsPreRelease,
    UpdateArtifact? Installer,
    UpdateArtifact? Portable);

public sealed record UpdateManifest(
    int SchemaVersion,
    DateTimeOffset GeneratedAtUtc,
    UpdateReleaseInfo? Stable,
    UpdateReleaseInfo? PreRelease)
{
    public UpdateReleaseInfo? SelectCandidate(bool includePreReleases)
    {
        if (!includePreReleases)
        {
            return Stable;
        }

        if (Stable is null)
        {
            return PreRelease;
        }

        if (PreRelease is null)
        {
            return Stable;
        }

        return PreRelease.Version > Stable.Version ? PreRelease : Stable;
    }
}

public sealed record UpdateCheckRequest(
    SemanticVersion CurrentVersion,
    bool IncludePreReleases,
    string? SkippedVersion,
    UpdateCheckTrigger Trigger,
    DateTimeOffset? LastCheckUtc,
    bool AutoCheckEnabled,
    string? InMemoryETag = null,
    UpdateManifest? InMemoryManifest = null);

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    SemanticVersion CurrentVersion,
    UpdateReleaseInfo? AvailableRelease = null,
    UpdateManifest? Manifest = null,
    string? ResponseETag = null,
    bool WasNotModified = false,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null);

public sealed record UpdateDownloadProgress(
    UpdateDownloadStage Stage,
    long DownloadedBytes,
    long? TotalBytes,
    double BytesPerSecond,
    double? Percent);

public sealed record UpdateDownloadResult(
    bool Succeeded,
    bool WasCancelled,
    string? LocalFilePath,
    string? VerifiedSha256,
    UpdateErrorKind ErrorKind = UpdateErrorKind.None,
    string? ErrorDetail = null);

public sealed record SiblingProcessInfo(
    int ProcessId,
    string ProcessName,
    string ExecutablePath);

public sealed record SiblingProcessScanResult(
    IReadOnlyList<SiblingProcessInfo> RunningSiblings,
    int UninspectableProcessCount = 0);

public sealed record UpdateState(
    DateTimeOffset? LastUpdateCheckUtc = null,
    string? SkippedUpdateVersion = null);

public interface IUpdateStateStore
{
    UpdateState Current { get; }

    Task LoadAsync(CancellationToken ct = default);

    Task UpdateAsync(Func<UpdateState, UpdateState> updater, CancellationToken ct = default);
}

public sealed record UpdateServiceOptions
{
    public TimeSpan AutoCheckThrottleInterval { get; init; } = TimeSpan.FromHours(24);

    public TimeSpan ManifestRequestTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan DownloadStallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ProgressReportInterval { get; init; } = TimeSpan.FromMilliseconds(150);

    public TimeSpan StaleDownloadAge { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan StaleArtifactAge { get; init; } = TimeSpan.FromDays(14);

    public int MaxRedirects { get; init; } = 5;

    public long MaxManifestBytes { get; init; } = 1L * 1024 * 1024;

    public long MaxArtifactBytes { get; init; } = 512L * 1024 * 1024;

    public int StreamBufferBytes { get; init; } = 81_920;
}

public interface IUpdateService : IDisposable
{
    Task<UpdateCheckResult> CheckForUpdatesAsync(
        UpdateCheckRequest request,
        CancellationToken ct = default);

    Task<UpdateDownloadResult> DownloadArtifactAsync(
        UpdateArtifact artifact,
        string destinationFilePath,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken ct = default);

    Task<bool> VerifyArtifactAsync(
        string filePath,
        string expectedSha256,
        bool deleteOnMismatch = true,
        CancellationToken ct = default);

    Task CleanupStaleCacheAsync(
        string cacheDirectory,
        SemanticVersion currentVersion,
        string? protectedFilePath = null,
        CancellationToken ct = default);
}

public interface IInstallationFlavorDetector
{
    InstallationFlavor Detect(string baseDirectory, bool isPortableMode);
}

public interface ISiblingProcessInspector
{
    SiblingProcessScanResult FindRunningInDirectory(string baseDirectory, int currentProcessId);
}
