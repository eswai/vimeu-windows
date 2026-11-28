using System.Windows;

namespace Vimeu.Setup;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool uninstallMode = e.Args.Any(static a =>
            string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase));

        var window = new MainWindow(uninstallMode);
        MainWindow = window;
        window.Show();
    }
}
