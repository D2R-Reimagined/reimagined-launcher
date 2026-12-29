using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace ReimaginedLauncher;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        Utilities.OsAccentColors.Initialize(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            Program.Instance?.SetActivationHandler(window.RestoreFromTray);
#if DEBUG
            Program.Instance?.SetLocalRigHandler(window.HandleLocalRigActionAsync);
#endif
        }

        base.OnFrameworkInitializationCompleted();
    }
}
