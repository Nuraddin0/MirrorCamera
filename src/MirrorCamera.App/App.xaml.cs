using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
        string? capturePngPath = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (string.Equals(e.Args[i], "--capture-png", StringComparison.OrdinalIgnoreCase))
            {
                capturePngPath = e.Args[i + 1];
                disableTrayClose = true;
                break;
            }
        }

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

        if (!string.IsNullOrWhiteSpace(capturePngPath))
        {
            await Task.Delay(3500);
            window.UpdateLayout();
            int w = Math.Max(1, (int)Math.Round(window.ActualWidth));
            int h = Math.Max(1, (int)Math.Round(window.ActualHeight));
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(window);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            Directory.CreateDirectory(Path.GetDirectoryName(capturePngPath)!);
            using (FileStream fs = File.Create(capturePngPath))
            {
                encoder.Save(fs);
            }
            window.ForceExplicitClose();
            await _mainViewModel.DisposeAsync();
            Shutdown(0);
            return;
        }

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
