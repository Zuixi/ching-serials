namespace ChingSerials.Core.Storage;

public sealed class AppSettingsStore : IAppSettingsStore, IDisposable
{
    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _stateLock = new();

    private AppSettings _current = new();

    public AppSettingsStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public AppSettings Current
    {
        get
        {
            lock (_stateLock)
            {
                return _current;
            }
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var loaded = await _jsonStore.ReadOrDefaultAsync(
                _paths.SettingsFilePath,
                static () => new AppSettings(),
                ct);

            var sanitized = Sanitize(loaded);
            lock (_stateLock)
            {
                _current = sanitized;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var sanitized = Sanitize(settings);
        await _ioLock.WaitAsync(ct);
        try
        {
            await _jsonStore.WriteAsync(_paths.SettingsFilePath, sanitized, ct);
            lock (_stateLock)
            {
                _current = sanitized;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void Dispose() => _ioLock.Dispose();

    private static AppSettings Sanitize(AppSettings settings) =>
        settings with
        {
            Language = string.IsNullOrWhiteSpace(settings.Language) ? "system" : settings.Language.Trim(),
            Theme = string.IsNullOrWhiteSpace(settings.Theme) ? "system" : settings.Theme.Trim(),
            ViewportFontSize = double.IsFinite(settings.ViewportFontSize)
                ? Math.Clamp(settings.ViewportFontSize, 10.0, 24.0)
                : 13.0,
            MaxBufferedFrames = Math.Clamp(settings.MaxBufferedFrames, 500, 100_000),
            RecentBaudRates = BaudRateRules.NormalizeRecent(settings.RecentBaudRates),
            ToolShelfWidth = double.IsFinite(settings.ToolShelfWidth)
                ? Math.Clamp(settings.ToolShelfWidth, 240.0, 560.0)
                : 320.0,
        };
}

public sealed class DeviceProfileStore : IDeviceProfileStore, IDisposable
{
    private readonly IStoragePaths _paths;
    private readonly IAtomicJsonStore _jsonStore;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private readonly Lock _cacheLock = new();

    private Dictionary<string, DeviceProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    public DeviceProfileStore(IStoragePaths paths, IAtomicJsonStore jsonStore)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(jsonStore);

        _paths = paths;
        _jsonStore = jsonStore;
    }

    public DeviceProfile? FindByFingerprint(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            return null;
        }

        lock (_cacheLock)
        {
            return _profiles.TryGetValue(fingerprint.Trim(), out var profile) ? profile : null;
        }
    }

    public IReadOnlyList<DeviceProfile> GetAll()
    {
        lock (_cacheLock)
        {
            return _profiles.Values
                .OrderByDescending(static p => p.LastUsedUtc)
                .ToArray();
        }
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var list = await _jsonStore.ReadOrDefaultAsync(
                _paths.DeviceProfilesFilePath,
                static () => new List<DeviceProfile>(),
                ct);

            var rebuilt = BuildDictionary(list);
            lock (_cacheLock)
            {
                _profiles = rebuilt;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveProfileAsync(DeviceProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.DeviceFingerprint))
        {
            throw new ArgumentException("Device fingerprint must not be empty.", nameof(profile));
        }

        var normalized = profile with
        {
            DeviceFingerprint = profile.DeviceFingerprint.Trim(),
            LastUsedUtc = profile.LastUsedUtc == default ? DateTimeOffset.UtcNow : profile.LastUsedUtc,
        };

        await _ioLock.WaitAsync(ct);
        try
        {
            // Re-read latest file on disk before merging so concurrent Ching Serials instances never clobber other devices.
            var latestOnDisk = await _jsonStore.ReadOrDefaultAsync(
                _paths.DeviceProfilesFilePath,
                static () => new List<DeviceProfile>(),
                ct);

            var merged = BuildDictionary(latestOnDisk);
            lock (_cacheLock)
            {
                foreach (var (key, cached) in _profiles)
                {
                    if (!merged.TryGetValue(key, out var diskProfile) || cached.LastUsedUtc > diskProfile.LastUsedUtc)
                    {
                        merged[key] = cached;
                    }
                }
            }

            merged[normalized.DeviceFingerprint] = normalized;

            var ordered = merged.Values
                .OrderByDescending(static p => p.LastUsedUtc)
                .ToList();

            await _jsonStore.WriteAsync(_paths.DeviceProfilesFilePath, ordered, ct);

            lock (_cacheLock)
            {
                _profiles = merged;
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void Dispose() => _ioLock.Dispose();

    private static Dictionary<string, DeviceProfile> BuildDictionary(IEnumerable<DeviceProfile> items)
    {
        var dict = new Dictionary<string, DeviceProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.DeviceFingerprint))
            {
                continue;
            }

            var key = item.DeviceFingerprint.Trim();
            if (!dict.TryGetValue(key, out var existing) || item.LastUsedUtc >= existing.LastUsedUtc)
            {
                dict[key] = item with { DeviceFingerprint = key };
            }
        }

        return dict;
    }
}
