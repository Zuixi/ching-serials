using System.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace ChingSerials.App.Services;

public interface IDialogService
{
    void AttachWindow(Window window);

    Task<string?> PickSaveFileAsync(
        string suggestedFileName,
        IReadOnlyDictionary<string, IList<string>> fileTypeChoices);

    Task<string?> PickOpenFileAsync(IReadOnlyList<string> fileTypeFilters);

    Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog);

    Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog, XamlRoot? targetXamlRoot);

    void CopyTextToClipboard(string text);

    void OpenFolderInExplorer(string directoryPath);
}

public interface ISettingsWindowService
{
    void AttachOwnerWindow(Window ownerWindow);

    void ShowOrActivate();

    void ShowAppearance();

    void ShowAbout(bool triggerUpdateCheck = false);

    void Toggle();

    void CloseIfOpen();

    Task CancelPendingPersistenceAsync();
}

public sealed class WinUiDialogService : IDialogService, IDisposable
{
    private readonly SemaphoreSlim _dialogGate = new(1, 1);
    private Window? _window;

    public void AttachWindow(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window;
    }

    public async Task<string?> PickSaveFileAsync(
        string suggestedFileName,
        IReadOnlyDictionary<string, IList<string>> fileTypeChoices)
    {
        if (_window is null)
        {
            return null;
        }

        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            SuggestedFileName = suggestedFileName,
        };

        foreach (var (label, extensions) in fileTypeChoices)
        {
            picker.FileTypeChoices.Add(label, extensions);
        }

        var hwnd = WindowNative.GetWindowHandle(_window);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }

    public async Task<string?> PickOpenFileAsync(IReadOnlyList<string> fileTypeFilters)
    {
        if (_window is null)
        {
            return null;
        }

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
            ViewMode = PickerViewMode.List,
        };

        foreach (var filter in fileTypeFilters)
        {
            picker.FileTypeFilter.Add(filter);
        }

        var hwnd = WindowNative.GetWindowHandle(_window);
        InitializeWithWindow.Initialize(picker, hwnd);

        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog) =>
        ShowContentDialogAsync(dialog, targetXamlRoot: null);

    public async Task<ContentDialogResult> ShowContentDialogAsync(ContentDialog dialog, XamlRoot? targetXamlRoot)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        var xamlRoot = targetXamlRoot ?? _window?.Content?.XamlRoot;
        if (xamlRoot is null)
        {
            return ContentDialogResult.None;
        }

        // WinUI 3 throws COMException if two ContentDialogs open concurrently; reject re-entrant clicks cleanly.
        if (!await _dialogGate.WaitAsync(0))
        {
            return ContentDialogResult.None;
        }

        try
        {
            dialog.XamlRoot = xamlRoot;
            if (xamlRoot.Content is FrameworkElement targetRoot)
            {
                dialog.RequestedTheme = targetRoot.RequestedTheme;
            }
            else if (_window?.Content is FrameworkElement fallbackRoot)
            {
                dialog.RequestedTheme = fallbackRoot.RequestedTheme;
            }

            return await dialog.ShowAsync();
        }
        finally
        {
            _dialogGate.Release();
        }
    }

    public void CopyTextToClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text ?? string.Empty);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    public void OpenFolderInExplorer(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(directoryPath);
            var startInfo = new ProcessStartInfo
            {
                FileName = "explorer.exe",
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(directoryPath);
            Process.Start(startInfo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Trace.TraceWarning($"[ChingSerials.App] Failed to open folder '{directoryPath}': {ex.Message}");
        }
    }

    public void Dispose() => _dialogGate.Dispose();
}
