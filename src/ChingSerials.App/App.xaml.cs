using System.Diagnostics;
using ChingSerials.App.Blocks.BusMonitorBar;
using ChingSerials.App.Blocks.ConnectionBar;
using ChingSerials.App.Blocks.ReceiveViewport;
using ChingSerials.App.Blocks.SendComposer;
using ChingSerials.App.Blocks.Settings;
using ChingSerials.App.Blocks.StatusStrip;
using ChingSerials.App.Blocks.Waveform;
using ChingSerials.App.Controls;
using ChingSerials.App.Mcp;
using ChingSerials.App.Panels.AutoReply;
using ChingSerials.App.Panels.LineSignals;
using ChingSerials.App.Panels.Modbus;
using ChingSerials.App.Panels.NetworkForward;
using ChingSerials.App.Panels.PeriodicSend;
using ChingSerials.App.Panels.QuickCommands;
using ChingSerials.App.Panels.SequenceRunner;
using ChingSerials.App.Services;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using ChingSerials.Core.Mcp;
using ChingSerials.Core.Storage;
using ChingSerials.Core.Transport;
using ChingSerials.Core.Waveform;
using ChingSerials.Mcp.Protocol;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ChingSerials.App;

public sealed partial class App : Application
{
    private const int MaxUnobservedTaskLogsPerSession = 16;

    private readonly int _uiThreadId;
    private readonly ServiceProvider? _services;
    private MainWindow? _mainWindow;
    private int _unobservedTaskLogCount;
    private bool _isShuttingDown;
    private volatile bool _shutdownCompleted;

    public App()
    {
        _uiThreadId = Environment.CurrentManagedThreadId;

        // Hook process-wide handlers before XAML/DI initialization so startup failures are logged.
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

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
        _services.GetRequiredService<AppUpdateApplyHost>().Attach(this);
    }

    public static App CurrentApp => (App)Current;

    public IServiceProvider Services => _services ?? throw new InvalidOperationException("Application services are not initialized.");

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Any(static a => a.Equals("--demo", StringComparison.OrdinalIgnoreCase)))
        {
            Services.GetRequiredService<TabShellCoordinator>().InitialDemoMode = true;
        }

        _mainWindow = Services.GetRequiredService<MainWindow>();
        _mainWindow.AppWindow.Closing += OnMainWindowClosing;

        if (cmdArgs.Any(static a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)))
        {
            _mainWindow.MarkMinimizedLaunch();
            _mainWindow.AppWindow.Show(activateWindow: false);
            if (_mainWindow.AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.Minimize();
            }

            _mainWindow.StartInitialization();
        }
        else
        {
            _mainWindow.Activate();
        }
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
        services.AddSingleton<AppUpdateApplyHost>();
        services.AddSingleton<IUpdateApplyHost>(static sp => sp.GetRequiredService<AppUpdateApplyHost>());
        services.AddSingleton<IUpdateCoordinator, UpdateCoordinator>();
        services.AddSingleton<TabShellCoordinator>();
        services.AddSingleton<ITabShellCoordinator>(static sp => sp.GetRequiredService<TabShellCoordinator>());

        // v2.1 MCP host: zero side effects until mcp.json enables the master switch.
        services.AddSingleton<McpHostRoleProvider>();
        services.AddSingleton<IMcpHostRoleProvider>(static sp => sp.GetRequiredService<McpHostRoleProvider>());
        services.AddSingleton<McpResourceSubscriptionHub>();
        services.AddSingleton<GuiSerialAgentService>();
        services.AddSingleton<ISerialAgentService>(static sp => sp.GetRequiredService<GuiSerialAgentService>());
        services.AddSingleton<McpHostManager>();

        services.AddSingleton<SettingsViewModel>();
        services.AddSingleton<ILanAddressProvider, SystemLanAddressProvider>();
        services.AddSingleton<AiMcpSettingsViewModel>();
        services.AddSingleton<AboutSettingsViewModel>();
        services.AddSingleton<IMcpSettingsNavigator, McpSettingsNavigator>();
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
        services.AddScoped<UpdateBanner>();

        // Lazy-loaded per-tab IToolPanel plugins (views are only resolved when CreateView() is called)
        services.AddScoped<IToolPanel, QuickCommandsPanel>();
        services.AddScoped<IToolPanel, PeriodicSendPanel>();
        services.AddScoped<IToolPanel, LineSignalsPanel>();
        services.AddScoped<IToolPanel, AutoReplyPanel>();
        services.AddScoped<IToolPanel, SequenceRunnerPanel>();
        services.AddScoped<IToolPanel, NetworkForwardPanel>();
        services.AddScoped<IToolPanel, ModbusPanel>();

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
        services.AddScoped<ModbusDecoderViewModel>();
        services.AddTransient<ModbusDecoderView>();
        services.AddScoped<ModbusViewModel>();
        services.AddTransient<ModbusView>();
    }

    private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        var ex = e.Exception;
        ILocalizationService? loc = null;
        IMessenger? activeMessenger = null;

        if (!_shutdownCompleted && _services is { } services)
        {
            try
            {
                loc = services.GetService<ILocalizationService>();
                activeMessenger = services.GetService<ITabShellCoordinator>()?.ActiveTabMessenger;
            }
            catch (Exception)
            {
                // ServiceProvider may be disposing during shutdown; fall through to crash logging.
            }
        }

        if (loc is not null)
        {
            try
            {
                if (ex is SerialTransportException serialEx)
                {
                    var message = ErrorMessageMapper.FormatSerialError(loc, serialEx.Kind, detail: serialEx.Message);
                    activeMessenger?.Send(new ShowBannerMessage(
                        loc.GetString("Banner_ErrorTitle"),
                        message,
                        InfoBarSeverity.Error));
                    e.Handled = true;
                    return;
                }

                if (ex is StorageException storageEx)
                {
                    var message = ErrorMessageMapper.FormatStorageError(loc, storageEx.Kind, storageEx.Message, storageEx.FilePath);
                    activeMessenger?.Send(new ShowBannerMessage(
                        loc.GetString("Banner_ErrorTitle"),
                        message,
                        InfoBarSeverity.Error));
                    e.Handled = true;
                    return;
                }

                if (ex is IOException or UnauthorizedAccessException)
                {
                    var message = ErrorMessageMapper.FormatStorageError(loc, StorageErrorKind.IoFailure, ex.Message);
                    activeMessenger?.Send(new ShowBannerMessage(
                        loc.GetString("Banner_ErrorTitle"),
                        message,
                        InfoBarSeverity.Error));
                    e.Handled = true;
                    return;
                }
            }
            catch (Exception)
            {
                // If surfacing a recoverable banner fails during teardown, fall through to crash logging.
                e.Handled = false;
            }
        }

        Trace.TraceError($"[ChingSerials.App] Unhandled exception: {ex}");
        TryWriteCrashLog("Xaml.UnhandledException", ex, isTerminating: null);
    }

    private void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        var raw = ex is null ? e.ExceptionObject?.ToString() : null;
        Trace.TraceError($"[ChingSerials.App] AppDomain unhandled exception (IsTerminating={e.IsTerminating}): {ex?.ToString() ?? raw}");
        TryWriteCrashLog("AppDomain.UnhandledException", ex, e.IsTerminating, raw);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        var ex = e.Exception;
        e.SetObserved();
        Trace.TraceError($"[ChingSerials.App] Unobserved task exception: {ex}");

        if (Interlocked.Increment(ref _unobservedTaskLogCount) <= MaxUnobservedTaskLogsPerSession)
        {
            // Offload disk I/O off the GC finalizer thread and isolate unobserved-task noise into
            // its own bounded file so it can never rotate away fatal crash.log entries.
            _ = ThreadPool.UnsafeQueueUserWorkItem(
                state => TryWriteCrashLog(
                    "TaskScheduler.UnobservedTaskException",
                    state,
                    isTerminating: null,
                    isUnobservedTask: true),
                ex,
                preferLocal: false);
        }
    }

    private void TryWriteCrashLog(
        string source,
        Exception? ex,
        bool? isTerminating,
        string? rawExceptionText = null,
        bool isUnobservedTask = false)
    {
        try
        {
            string? primaryPath = null;
            if (!_shutdownCompleted && _services is { } services)
            {
                try
                {
                    var storagePaths = services.GetService<IStoragePaths>();
                    if (!string.IsNullOrWhiteSpace(storagePaths?.DataDirectory))
                    {
                        primaryPath = isUnobservedTask
                            ? CrashLogWriter.GetUnobservedTaskLogPath(storagePaths.DataDirectory)
                            : CrashLogWriter.GetPrimaryLogPath(storagePaths.DataDirectory);
                    }
                }
                catch (Exception)
                {
                    // Fall back to %TEMP% crash log if primary storage paths cannot be resolved.
                }
            }

            var fallbackPath = isUnobservedTask
                ? CrashLogWriter.GetUnobservedTaskFallbackLogPath()
                : CrashLogWriter.GetFallbackLogPath();
            var maxFileBytes = isUnobservedTask
                ? CrashLogWriter.UnobservedTaskMaxFileBytes
                : CrashLogWriter.DefaultMaxFileBytes;
            var maxEntryCharacters = isUnobservedTask
                ? CrashLogWriter.MaxUnobservedTaskEntryCharacters
                : CrashLogWriter.MaxEntryCharacters;

            var context = CaptureCrashContext(source, isTerminating);
            CrashLogWriter.TryAppend(
                primaryPath,
                fallbackPath,
                ex,
                context,
                rawExceptionText,
                maxFileBytes,
                maxEntryCharacters);
        }
        catch (Exception)
        {
            // Never throw from crash handler.
        }
    }

    private CrashDiagnosticContext CaptureCrashContext(string source, bool? isTerminating)
    {
        var appVersion = typeof(App).Assembly.GetName().Version?.ToString() ?? "unknown";
        string? windowSize = null;
        double? dpiScale = null;
        int? openTabCount = null;
        string? activeTabSummary = null;

        // Only touch the WinUI Window and workspace state on the UI thread; never touch
        // non-agile WinRT objects or session locks from background or finalizer threads.
        var isUiThread = Environment.CurrentManagedThreadId == _uiThreadId;
        var hasUiThreadDiagnostics = false;
        if (isUiThread)
        {
            try
            {
                hasUiThreadDiagnostics = _mainWindow?.TryGetDiagnostics(out windowSize, out dpiScale) == true;
            }
            catch (Exception)
            {
                // Ignore window diagnostic failures during teardown.
            }
        }

        if (hasUiThreadDiagnostics && !_shutdownCompleted && _services is { } services)
        {
            try
            {
                var coordinator = services.GetService<ITabShellCoordinator>();
                if (coordinator is not null)
                {
                    openTabCount = coordinator.OpenTabs.Count;
                    if (coordinator.ActiveTab is { } activeTab)
                    {
                        var state = activeTab switch
                        {
                            ISessionWorkspace serial => serial.Session.State.ToString(),
                            IBusMonitorWorkspace bus => bus.MonitorSession.State.ToString(),
                            _ => "Unknown",
                        };
                        activeTabSummary = $"{activeTab.Kind} (View={activeTab.DisplayOptions.ViewMode}, Layout={activeTab.CenterLayout}, State={state}, Frames={activeTab.Frames.Count})";
                    }
                }
            }
            catch (Exception)
            {
                // Ignore coordinator diagnostic failures during shutdown or crash.
            }
        }

        return new CrashDiagnosticContext(
            Source: source,
            IsTerminating: isTerminating,
            AppVersion: appVersion,
            WindowSize: windowSize,
            DpiScale: dpiScale,
            OpenTabCount: openTabCount,
            ActiveTabSummary: activeTabSummary);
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

    private async Task ShutdownAndCloseAsync(AppWindow sender) =>
        await ExecuteShutdownAndExitAsync(sender, requireConfirmation: true);

    internal async Task<bool> ConfirmCloseForUpdateAsync(XamlRoot? dialogHostRoot)
    {
        var window = _mainWindow;
        if (window is null)
        {
            return true;
        }

        var dispatcher = Services.GetRequiredService<IUiDispatcher>();
        var confirmed = false;
        await dispatcher.EnqueueAsync(async () =>
        {
            confirmed = await window.ConfirmWindowCloseAsync(dialogHostRoot);
        });
        return confirmed;
    }

    internal async Task<bool> PrepareForInstallerLaunchAsync()
    {
        var window = _mainWindow;
        if (window is null)
        {
            return true;
        }

        var dispatcher = Services.GetRequiredService<IUiDispatcher>();
        await dispatcher.EnqueueAsync(() => window.PrepareForInstallerLaunchAsync());
        return true;
    }

    internal async Task CompleteUpdateExitAsync()
    {
        var window = _mainWindow;
        if (window is null || _shutdownCompleted)
        {
            return;
        }

        var dispatcher = Services.GetRequiredService<IUiDispatcher>();
        await dispatcher.EnqueueAsync(async () =>
        {
            if (_isShuttingDown || _shutdownCompleted)
            {
                return;
            }

            _isShuttingDown = true;
            await ExecuteShutdownAndExitAsync(window.AppWindow, requireConfirmation: false);
        });
    }

    private async Task ExecuteShutdownAndExitAsync(AppWindow sender, bool requireConfirmation)
    {
        var windowToClose = _mainWindow;
        var dispatcherQueue = windowToClose?.DispatcherQueue;
        if (requireConfirmation && windowToClose is not null)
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

            if (_services is not null)
            {
                await _services.DisposeAsync();
            }
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.App] Failed to dispose services during window shutdown: {ex}");
        }
        finally
        {
            _shutdownCompleted = true;
            _mainWindow = null;
            AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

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

    private sealed class AppUpdateApplyHost : IUpdateApplyHost
    {
        private App? _app;

        public void Attach(App app) => _app = app;

        public Task<bool> ConfirmCloseForUpdateAsync(XamlRoot? dialogHostRoot) =>
            _app is { } app ? app.ConfirmCloseForUpdateAsync(dialogHostRoot) : Task.FromResult(false);

        public Task<bool> PrepareForInstallerLaunchAsync() =>
            _app is { } app ? app.PrepareForInstallerLaunchAsync() : Task.FromResult(false);

        public Task CompleteUpdateExitAsync() =>
            _app is { } app ? app.CompleteUpdateExitAsync() : Task.CompletedTask;
    }
}
