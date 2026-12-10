using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Nexus.App.ViewModels;
using Nexus.App.Views;

namespace Nexus.App;

public partial class App : Application
{
    private AppHost? _host;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainWindowViewModel();
#if DEBUG
            // NEXUS_UI_DEMO=1: sample run for UI work; =idle: the empty screen.
            // No host, no CLIs, nothing touches disk.
            var demo = Environment.GetEnvironmentVariable("NEXUS_UI_DEMO");
            if (demo is "1" or "idle")
            {
                desktop.MainWindow = new MainWindow { DataContext = vm };
                if (demo == "1") vm.LoadDemo();
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif
            _host = new AppHost();
            vm.SetHost(_host);

            desktop.MainWindow = new MainWindow { DataContext = vm };

            desktop.ShutdownRequested += async (_, _) =>
            {
                if (_host is not null)
                    await _host.DisposeAsync();
            };

            _ = _host.StartAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
