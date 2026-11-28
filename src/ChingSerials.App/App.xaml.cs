using ChingSerials.App.Shell;
using ChingSerials.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace ChingSerials.App;

public sealed partial class App : Application
{
    private readonly ServiceProvider _services;
    private Window? _mainWindow;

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
        _mainWindow.Closed += OnMainWindowClosed;
        _mainWindow.Activate();
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddChingSerialsCore();
        services.AddTransient<MainWindow>();
    }

    private void OnMainWindowClosed(object sender, WindowEventArgs args)
    {
        if (_mainWindow is not null)
        {
            _mainWindow.Closed -= OnMainWindowClosed;
            _mainWindow = null;
        }

        _services.Dispose();
    }
}
