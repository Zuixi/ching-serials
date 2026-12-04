using System.Diagnostics;
using ChingSerials.App.Blocks.BusMonitorBar;
using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Blocks.StatusStrip;
using ChingSerials.App.Blocks.Waveform;
using ChingSerials.App.Panels.AutoReply;
using ChingSerials.App.Panels.LineSignals;
using ChingSerials.App.Panels.NetworkForward;
using ChingSerials.App.Panels.PeriodicSend;
using ChingSerials.App.Panels.QuickCommands;
using ChingSerials.App.Panels.SequenceRunner;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Core.Waveform;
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
            _services.GetRequiredService<TabShellCoordinator>().InitialDemoMode = true;
        }

        _mainWindow = _services.GetRequiredService<MainWindow>();
        _mainWindow.AppWindow.Closing += OnMainWindowClosing;
        _mainWindow.Activate();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddChingSerialsCore();

        // Per-tab waveform engine: one scoped instance shared by SessionWorkspace and the viewport VM.
        services.AddScoped<IWaveformEngine, WaveformTap>();

        // Root singletons (process-wide shell, services, and Settings window)
        services.AddSingleton<IUiDispatcher, WinUiDispatcher>();
        services.AddSingleton<ILocalizationService, MrtLocalizationService>();
        services.AddSingleton<IThemeService, ThemeService>();
        services.AddSingleton<IDialogService, WinUiDialogService>();
        services.AddSingleton<ISettingsWindowService, SettingsWindowService>();
        services.AddSingleton<TabShellCoordinator>();
        services.AddSingleton<ITabShellCoordinator>(static sp => sp.GetRequiredService<TabShellCoordinator>());
        services.AddSingleton<SettingsViewModel>();
        services.AddTransient<SettingsView>();
        services.AddTransient<SettingsWindow>();
        services.AddTransient<MainWindow>();

        // Per-tab scoped messaging & transport routing (zero cross-tab shared state)
        services.AddScoped<IMessenger>(static _ => new WeakReferenceMessenger());
        services.AddScoped<SwitchableSerialTransportFactory>();
        services.AddScoped<ISerialTransportFactory>(static sp => sp.GetRequiredService<SwitchableSerialTransportFactory>());

        // Per-tab scoped workbench shell & workspace
        services.AddScoped<TabScopeContext>();
        services.AddScoped<ISessionWorkspace, SessionWorkspace>();
        services.AddScoped<BusMonitorWorkspace>();
        services.AddScoped<IBusMonitorWorkspace>(static sp => sp.GetRequiredService<BusMonitorWorkspace>());
        services.AddScoped<ITabWorkspaceBase>(static sp =>
        {
            var context = sp.GetRequiredService<TabScopeContext>();
            return context.Kind == TabKind.BusMonitor
                ? sp.GetRequiredService<IBusMonitorWorkspace>()
                : sp.GetRequiredService<ISessionWorkspace>();
        });
        services.AddScoped<IToolPanelRegistry, ToolPanelRegistry>();
        services.AddScoped<WorkbenchHostViewModel>();
        services.AddScoped<BusMonitorHostViewModel>();

        // Per-tab scoped independent UI blocks (views resolved transiently within the tab's scope)
        services.AddScoped<ConnectionBarViewModel>();
        services.AddTransient<ConnectionBarView>();
        services.AddScoped<BusMonitorBarViewModel>();
        services.AddTransient<BusMonitorBarView>();
        services.AddScoped<ReceiveViewportViewModel>();
        services.AddTransient<ReceiveViewportView>();
        services.AddScoped<WaveformViewportViewModel>();
        services.AddTransient<WaveformViewportView>();
        services.AddScoped<SendComposerViewModel>();
        services.AddTransient<SendComposerView>();
        services.AddScoped<StatusStripViewModel>();
        services.AddTransient<StatusStripView>();

        // Lazy-loaded per-tab IToolPanel plugins (views are only resolved when CreateView() is called)
        services.AddScoped<IToolPanel, QuickCommandsPanel>();
        services.AddScoped<IToolPanel, PeriodicSendPanel>();
        services.AddScoped<IToolPanel, LineSignalsPanel>();
        services.AddScoped<IToolPanel, AutoReplyPanel>();
        services.AddScoped<IToolPanel, SequenceRunnerPanel>();
        services.AddScoped<IToolPanel, NetworkForwardPanel>();

        services.AddScoped<QuickCommandsViewModel>();
        services.AddTransient<QuickCommandsView>();
        services.AddScoped<PeriodicSendViewModel>();
        services.AddTransient<PeriodicSendView>();
        services.AddScoped<LineSignalsViewModel>();
        services.AddTransient<LineSignalsView>();
        services.AddScoped<AutoReplyViewModel>();
        services.AddTransient<AutoReplyView>();
        services.AddScoped<SequenceRunnerViewModel>();
        services.AddTransient<SequenceRunnerView>();
        services.AddScoped<NetworkForwardViewModel>();
        services.AddTransient<NetworkForwardView>();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;
        var loc = _services.GetService<ILocalizationService>();
        var activeMessenger = _services.GetService<ITabShellCoordinator>()?.ActiveTabMessenger;

        if (ex is SerialTransportException serialEx && loc is not null)
        {
            e.Handled = true;
            var message = ErrorMessageMapper.FormatSerialError(loc, serialEx.Kind, detail: serialEx.Message);
            activeMessenger?.Send(new ShowBannerMessage(
                loc.GetString("Banner_ErrorTitle"),
                message,
                InfoBarSeverity.Error));
            return;
        }

        if (ex is StorageException storageEx && loc is not null)
        {
            e.Handled = true;
            var message = ErrorMessageMapper.FormatStorageError(loc, storageEx.Kind, storageEx.Message, storageEx.FilePath);
            activeMessenger?.Send(new ShowBannerMessage(
                loc.GetString("Banner_ErrorTitle"),
                message,
                InfoBarSeverity.Error));
            return;
        }

        if (ex is IOException or UnauthorizedAccessException && loc is not null)
        {
            e.Handled = true;
            var message = ErrorMessageMapper.FormatStorageError(loc, StorageErrorKind.IoFailure, ex.Message);
            activeMessenger?.Send(new ShowBannerMessage(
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
            dispatcherQueue.TryEnqueue(() => ShutdownAndCloseAsync(sender).Forget());
        }
        else
        {
            ShutdownAndCloseAsync(sender).Forget();
        }
    }

    private async Task ShutdownAndCloseAsync(AppWindow sender)
    {
        var windowToClose = _mainWindow;
        var dispatcherQueue = windowToClose?.DispatcherQueue;
        if (windowToClose is not null)
        {
            var confirmed = false;
            try
            {
                confirmed = await windowToClose.ConfirmWindowCloseAsync();
            }
            catch (Exception ex)
            {
                Trace.TraceWarning($"[ChingSerials.App] Failed displaying close confirmation dialog: {ex.Message}");
            }

            if (!confirmed)
            {
                _isShuttingDown = false;
                return;
            }
        }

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
