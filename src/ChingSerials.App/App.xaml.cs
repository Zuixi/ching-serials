using System.Diagnostics;
using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Blocks.StatusStrip;
using ChingSerials.App.Panels.AutoReply;
using ChingSerials.App.Panels.LineSignals;
using ChingSerials.App.Panels.PeriodicSend;
using ChingSerials.App.Panels.QuickCommands;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App;

public sealed partial class App : Application
{
    private readonly ServiceProvider _services;
    private MainWindow? _mainWindow;
    private bool _isShuttingDown;
    private bool _shutdownCompleted;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;

        var serviceCollection = new ServiceCollection();
        ConfigureServices(serviceCollection);
        _services = serviceCollection.BuildServiceProvider(new ServiceProviderOptions
        {
#if DEBUG
            ValidateScopes = true,
            ValidateOnBuild = true,
#endif
        });
    }

    public static App CurrentApp => (App)Current;

    public IServiceProvider Services => _services;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Any(static a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase)))
        {
            _services.GetRequiredService<ISessionWorkspace>().IsDemoMode = true;
        }

        _mainWindow = _services.GetRequiredService<MainWindow>();
        _mainWindow.AppWindow.Closing += OnMainWindowClosing;
        _mainWindow.Activate();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddChingSerialsCore();

        // Replace default transport factory with switchable factory supporting Demo/Loopback + 921600 flood mode.
        services.AddSingleton<SwitchableSerialTransportFactory>();
        services.AddSingleton<ISerialTransportFactory>(static sp => sp.GetRequiredService<SwitchableSerialTransportFactory>());

        // App services
        services.AddSingleton<IUiDispatcher, WinUiDispatcher>();
        services.AddSingleton<ILocalizationService, MrtLocalizationService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IDialogService, WinUiDialogService>();
        services.AddSingleton<ISettingsWindowService, SettingsWindowService>();

        // Workbench shell & workspace
        services.AddSingleton<ISessionWorkspace, SessionWorkspace>();
        services.AddSingleton<IToolPanelRegistry, ToolPanelRegistry>();
        services.AddSingleton<WorkbenchHostViewModel>();
        services.AddTransient<MainWindow>();

        // Independent UI blocks
        services.AddSingleton<ConnectionBarViewModel>();
        services.AddSingleton<ReceiveViewportViewModel>();
        services.AddSingleton<SendComposerViewModel>();
        services.AddSingleton<StatusStripViewModel>();
        services.AddSingleton<SettingsViewModel>();
        services.AddTransient<SettingsWindow>();

        // Lazy-loaded IToolPanel plugins (views are only resolved when CreateView() is called)
        services.AddSingleton<IToolPanel, QuickCommandsPanel>();
        services.AddSingleton<IToolPanel, PeriodicSendPanel>();
        services.AddSingleton<IToolPanel, LineSignalsPanel>();
        services.AddSingleton<IToolPanel, AutoReplyPanel>();

        services.AddSingleton<QuickCommandsViewModel>();
        services.AddTransient<QuickCommandsView>();
        services.AddSingleton<PeriodicSendViewModel>();
        services.AddTransient<PeriodicSendView>();
        services.AddSingleton<LineSignalsViewModel>();
        services.AddTransient<LineSignalsView>();
        services.AddSingleton<AutoReplyViewModel>();
        services.AddTransient<AutoReplyView>();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;
        var loc = _services.GetService<ILocalizationService>();

        if (ex is SerialTransportException serialEx && loc is not null)
        {
            e.Handled = true;
            var message = ErrorMessageMapper.FormatSerialError(loc, serialEx.Kind, detail: serialEx.Message);
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                loc.GetString("Banner_ErrorTitle"),
                message,
                InfoBarSeverity.Error));
            return;
        }

        if (ex is StorageException storageEx && loc is not null)
        {
            e.Handled = true;
            var message = ErrorMessageMapper.FormatStorageError(loc, storageEx.Kind, storageEx.Message, storageEx.FilePath);
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                loc.GetString("Banner_ErrorTitle"),
                message,
                InfoBarSeverity.Error));
            return;
        }

        if (ex is IOException or UnauthorizedAccessException && loc is not null)
        {
            e.Handled = true;
            var message = ErrorMessageMapper.FormatStorageError(loc, StorageErrorKind.IoFailure, ex.Message);
            WeakReferenceMessenger.Default.Send(new ShowBannerMessage(
                loc.GetString("Banner_ErrorTitle"),
                message,
                InfoBarSeverity.Error));
            return;
        }

        Trace.TraceError($"[ChingSerials.App] Unhandled exception: {ex}");
        TryWriteCrashLog(ex);
    }

    private static void TryWriteCrashLog(Exception ex)
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "ChingSerials-crash.log");
            File.WriteAllText(path, $"[{DateTimeOffset.Now:O}] {ex}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // Never throw from crash handler.
        }
    }

    private void OnMainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownCompleted)
        {
            return;
        }

        // Cancel synchronous close so IAsyncDisposable services and state persistence finish cleanly.
        args.Cancel = true;

        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;

        // Dispatch through DispatcherQueue so SynchronizationContext is preserved across awaits
        // (AppWindow.Closing fires outside XAML's SynchronizationContext).
        var dispatcherQueue = _mainWindow?.DispatcherQueue;
        if (dispatcherQueue is not null)
        {
            dispatcherQueue.TryEnqueue(() => _ = ShutdownAndCloseAsync(sender));
        }
        else
        {
            _ = ShutdownAndCloseAsync(sender);
        }
    }

    private async Task ShutdownAndCloseAsync(AppWindow sender)
    {
        var windowToClose = _mainWindow;
        var dispatcherQueue = windowToClose?.DispatcherQueue;
        try
        {
            if (windowToClose is not null)
            {
                await windowToClose.ShutdownGracefullyAsync();
            }

            await _services.DisposeAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.App] Failed to dispose services during window shutdown: {ex}");
        }
        finally
        {
            _shutdownCompleted = true;
            _mainWindow = null;

            void FinishClose()
            {
                try
                {
                    sender.Closing -= OnMainWindowClosing;
                    windowToClose?.Close();
                }
                finally
                {
                    Exit();
                }
            }

            if (dispatcherQueue is not null && !dispatcherQueue.HasThreadAccess)
            {
                dispatcherQueue.TryEnqueue(FinishClose);
            }
            else
            {
                FinishClose();
            }
        }
    }
}
