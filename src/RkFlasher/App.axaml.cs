using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace RkFlasher;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Close when the main window closes, rather than when the last
            // window does, so nothing keeps the process alive off-screen.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var main = new MainWindow
            {
                Title = "RKFlasher " + typeof(App).Assembly.GetName().Version.ToString(3),
            };
            desktop.MainWindow = main;
            // First launch: the setup window, over the main one.
            main.Opened += async (_, _) =>
            {
                if (RkSetup.Needed())
                    await new SetupWindow().ShowDialog<bool>(main);
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
