using ChingSerials.Core.Storage;
using ChingSerials.Core.Waveform;

namespace ChingSerials.App.Shell;

public sealed partial class SessionWorkspace
{
    private const double MinWaveformSplitRatio = 0.15;
    private const double MaxWaveformSplitRatio = 0.85;

    private CenterLayoutMode _centerLayout = CenterLayoutMode.LogOnly;
    private double _waveformSplitRatio = 0.45;

    public IWaveformEngine Waveform { get; }

    public CenterLayoutMode CenterLayout
    {
        get
        {
            lock (_stateLock)
            {
                return _centerLayout;
            }
        }
    }

    public double WaveformSplitRatio
    {
        get
        {
            lock (_stateLock)
            {
                return _waveformSplitRatio;
            }
        }

        set
        {
            var ratio = double.IsFinite(value)
                ? Math.Clamp(value, MinWaveformSplitRatio, MaxWaveformSplitRatio)
                : 0.45;
            lock (_stateLock)
            {
                if (Math.Abs(_waveformSplitRatio - ratio) < 0.0001)
                {
                    return;
                }

                _waveformSplitRatio = ratio;
            }

            PersistWaveformDefaults();
        }
    }

    public event EventHandler<CenterLayoutMode>? CenterLayoutChanged;

    public void SetCenterLayout(CenterLayoutMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            return;
        }

        lock (_stateLock)
        {
            if (_centerLayout == mode)
            {
                return;
            }

            _centerLayout = mode;
        }

        // LogOnly must never pay waveform ingestion cost; Split/PlotOnly resume parsing.
        Waveform.IsEnabled = mode != CenterLayoutMode.LogOnly;
        CenterLayoutChanged?.Invoke(this, mode);
        PersistWaveformDefaults();
    }

    /// <summary>
    /// Applies the saved defaults to this tab without writing them back. Used when a tab is
    /// created so seeding cannot trigger a settings.json save on every startup/new tab.
    /// </summary>
    internal void ApplySeededLayout(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        SeedWaveformLayout(settings);
        CenterLayoutChanged?.Invoke(this, CenterLayout);
    }

    private void SeedWaveformLayout(AppSettings settings)
    {
        var mode = ParseCenterLayout(settings.DefaultCenterLayout);
        var ratio = double.IsFinite(settings.DefaultWaveformSplitRatio)
            ? Math.Clamp(settings.DefaultWaveformSplitRatio, MinWaveformSplitRatio, MaxWaveformSplitRatio)
            : 0.45;

        lock (_stateLock)
        {
            _centerLayout = mode;
            _waveformSplitRatio = ratio;
        }

        Waveform.IsEnabled = mode != CenterLayoutMode.LogOnly;
    }

    private static CenterLayoutMode ParseCenterLayout(string? value) =>
        value?.Trim().ToUpperInvariant() switch
        {
            "SPLIT" => CenterLayoutMode.Split,
            "PLOTONLY" => CenterLayoutMode.PlotOnly,
            _ => CenterLayoutMode.LogOnly,
        };

    private void PersistWaveformDefaults()
    {
        var settings = _settingsStore.Current with
        {
            DefaultCenterLayout = CenterLayout.ToString(),
            DefaultWaveformSplitRatio = WaveformSplitRatio,
        };

        PersistWaveformDefaultsAsync(settings).Forget();
    }

    private async Task PersistWaveformDefaultsAsync(AppSettings settings)
    {
        try
        {
            await _settingsStore.SaveAsync(settings);
        }
        catch (StorageException)
        {
            // Non-fatal layout preference save failure.
        }
    }
}
