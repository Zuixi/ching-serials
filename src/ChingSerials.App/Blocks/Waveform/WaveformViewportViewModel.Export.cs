using System.Diagnostics;
using ChingSerials.Core.Storage;
using CommunityToolkit.Mvvm.Input;

namespace ChingSerials.App.Blocks.Waveform;

public sealed partial class WaveformViewportViewModel
{
    [RelayCommand]
    public async Task ExportCsvAsync()
    {
        var path = await _dialogService.PickSaveFileAsync(
            $"waveform-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            new Dictionary<string, IList<string>>
            {
                [_localization.GetString("Waveform_CsvFileType")] = new List<string> { ".csv" },
            });

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await _engine.ExportCsvAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StorageException)
        {
            SurfaceExportError(ex);
        }
    }

    [RelayCommand]
    public void ExportPng()
    {
        ExportPngAsync().Forget();
    }

    private async Task ExportPngAsync()
    {
        var plotControl = _plotControl;
        if (plotControl is null)
        {
            return;
        }

        var path = await _dialogService.PickSaveFileAsync(
            $"waveform-{DateTime.Now:yyyyMMdd-HHmmss}.png",
            new Dictionary<string, IList<string>>
            {
                [_localization.GetString("Waveform_PngFileType")] = new List<string> { ".png" },
            });

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var scale = plotControl.DisplayScale <= 0 ? 1.0 : plotControl.DisplayScale;
            var width = (int)Math.Clamp(plotControl.ActualWidth * scale, 640, 4096);
            var height = (int)Math.Clamp(plotControl.ActualHeight * scale, 360, 2160);
            await plotControl.SavePngAsync(path, width, height);
        }
        catch (OperationCanceledException)
        {
            // Tab closed before background PNG export completed.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SurfaceExportError(ex);
        }
    }

    private void SurfaceExportError(Exception ex)
    {
        Trace.TraceWarning($"[ChingSerials.App] Waveform export failed: {ex.Message}");
        ConfigError = _localization.Format("Waveform_ExportErrorFormat", ex.Message);
        HasConfigError = true;
    }
}
