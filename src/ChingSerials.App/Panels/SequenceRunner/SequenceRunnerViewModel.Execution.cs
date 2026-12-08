using ChingSerials.App.Shell;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App.Panels.SequenceRunner;

public sealed partial class SequenceRunnerViewModel
{
    [RelayCommand]
    public async Task RunAsync()
    {
        if (!EnsureRunnable())
        {
            return;
        }

        var definition = BuildDefinition();
        if (definition is null)
        {
            return;
        }

        try
        {
            await _workspace.StartInteractiveSequenceAsync(definition);
        }
        catch (OperationCanceledException)
        {
            // Workspace is tearing down.
        }
        catch (SerialTransportException ex)
        {
            ShowTransportError(ex);
        }
        catch (InvalidOperationException ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    public async Task StopAsync()
    {
        try
        {
            await _workspace.StopInteractiveSequenceAsync();
        }
        catch (ObjectDisposedException)
        {
            // Workspace is tearing down.
        }
    }

    [RelayCommand]
    public async Task StepAsync()
    {
        if (!EnsureRunnable())
        {
            return;
        }

        var definition = BuildDefinition();
        if (definition is null)
        {
            return;
        }

        try
        {
            await _workspace.StepInteractiveSequenceAsync(definition);
        }
        catch (OperationCanceledException)
        {
            // Step or workspace was cancelled.
        }
        catch (SerialTransportException ex)
        {
            ShowTransportError(ex);
        }
        catch (InvalidOperationException ex)
        {
            ShowError(ex.Message);
        }
    }

    [RelayCommand]
    public void ResetResults()
    {
        _workspace.InteractiveSequenceRunner.ResetResults();
        ApplyStatus(_workspace.InteractiveSequenceRunner.Status);
    }

    [RelayCommand]
    public void SetLoopOne() => LoopCount = 1;

    [RelayCommand]
    public void SetLoopTen() => LoopCount = 10;

    [RelayCommand]
    public void SetLoopInfinite() => LoopCount = 0;

    [RelayCommand]
    public async Task AddStepAsync()
    {
        if (!CanEditSteps || SelectedSequence is null)
        {
            return;
        }

        await ShowStepDialogAsync(existing: null);
    }

    [RelayCommand]
    public async Task EditStepAsync(SequenceStepItem? item)
    {
        if (!CanEditSteps || item is null)
        {
            return;
        }

        await ShowStepDialogAsync(item);
    }

    [RelayCommand]
    public async Task DeleteStepAsync(SequenceStepItem? item)
    {
        if (!CanEditSteps || item is null || !Steps.Remove(item))
        {
            return;
        }

        item.EnabledChanged -= OnStepEnabledChanged;
        await PersistStepsAsync();
    }

    /// <summary>Persists the order produced by the drag-reorderable step list.</summary>
    public async Task CommitReorderAsync()
    {
        if (!CanEditSteps || _isSyncing || SelectedSequence is null)
        {
            return;
        }

        await PersistStepsAsync();
    }

    private async Task ShowStepDialogAsync(SequenceStepItem? existing)
    {
        var dialog = new SequenceStepEditDialog(
            existing?.Step,
            _checksumRegistry,
            _localization,
            _workspace.DisplayOptions.Encoding,
            _workspace.SendLineEnding);
        var result = await _dialogService.ShowContentDialogAsync(dialog);
        if (result != ContentDialogResult.Primary || dialog.Result is not { } step)
        {
            return;
        }

        if (existing is null)
        {
            var item = CreateStepItem(step, Steps.Count + 1);
            Steps.Add(item);
        }
        else
        {
            var index = Steps.IndexOf(existing);
            if (index < 0)
            {
                return;
            }

            existing.EnabledChanged -= OnStepEnabledChanged;
            Steps[index] = CreateStepItem(step, index + 1);
        }

        await PersistStepsAsync();
    }

    private bool EnsureRunnable()
    {
        if (SelectedSequence is null)
        {
            return false;
        }

        if (!IsConnected)
        {
            ShowWarning("Error_NotConnected");
            return false;
        }

        if (!Steps.Any(static item => item.IsEnabled))
        {
            ShowWarning("SequenceRunner_NoEnabledStepsWarning");
            return false;
        }

        return true;
    }

    private void ShowTransportError(SerialTransportException ex) =>
        ShowError(ErrorMessageMapper.FormatSerialError(
            _localization,
            ex.Kind,
            _workspace.Session.CurrentPort?.PortName,
            ex.Message));

    private void ShowError(string message) =>
        _messenger.Send(new ShowBannerMessage(
            _localization.GetString("Banner_ErrorTitle"),
            message,
            InfoBarSeverity.Error));
}
