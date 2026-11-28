using System.Diagnostics;
using ChingSerials.App.Shell;
using ChingSerials.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;

namespace ChingSerials.App;

public sealed partial class App : Application
{
    private readonly ServiceProvider _services;
    private Window? _mainWindow;
    private bool _isShuttingDown;
    private bool _shutdownCompleted;

    public App()
    {
        InitializeComponent();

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

    public IServiceProvider Services => _services;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _mainWindow = _services.GetRequiredService<MainWindow>();
        _mainWindow.AppWindow.Closing += OnMainWindowClosing;
        _mainWindow.Activate();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddChingSerialsCore();
        services.AddTransient<MainWindow>();
    }

    private void OnMainWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_shutdownCompleted)
        {
            return;
        }

        // Cancel synchronous close so IAsyncDisposable services (e.g., PortSession) tear down cleanly.
        args.Cancel = true;

        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        _ = ShutdownAndCloseAsync(sender);
    }

    private async Task ShutdownAndCloseAsync(AppWindow sender)
    {
        try
        {
            await _services.DisposeAsync();
        }
        catch (Exception ex)
        {
            Trace.TraceError($"[ChingSerials.App] Failed to dispose services during window shutdown: {ex}");
        }
        finally
        {
            _shutdownCompleted = true;
            sender.Closing -= OnMainWindowClosing;
            var windowToClose = _mainWindow;
            _mainWindow = null;
            windowToClose?.Close();
        }
    }
}
