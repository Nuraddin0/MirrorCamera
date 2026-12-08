using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using MirrorCamera.App.Services;
using MirrorCamera.App.ViewModels;

namespace MirrorCamera.App;

public partial class App : Application
{
    private IServiceProvider? _serviceProvider;
    private MainViewModel? _mainViewModel;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
        };

        bool isHeadlessSmoke = e.Args.Any(a => string.Equals(a, "--headless-smoke", StringComparison.OrdinalIgnoreCase));
        bool disableTrayClose = e.Args.Any(a => string.Equals(a, "--no-tray-close", StringComparison.OrdinalIgnoreCase));

        _serviceProvider = ServiceBootstrap.BuildServiceProvider();
        _mainViewModel = _serviceProvider.GetRequiredService<MainViewModel>();

        var window = new MainWindow(_mainViewModel)
        {
            BypassTrayOnClose = disableTrayClose
        };
        MainWindow = window;

        if (!isHeadlessSmoke)
        {
            window.Show();
        }

        await _mainViewModel.InitializeAsync();

        if (isHeadlessSmoke)
        {
            await Task.Delay(600);
            window.ForceExplicitClose();
            await _mainViewModel.DisposeAsync();
            Shutdown(0);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_mainViewModel is not null)
        {
            await _mainViewModel.DisposeAsync();
        }

        if (_serviceProvider is IDisposable disposable)
        {
            disposable.Dispose();
        }

        base.OnExit(e);
    }
}
