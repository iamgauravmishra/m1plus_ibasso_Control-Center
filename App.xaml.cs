using System.Windows;

namespace DC07Pro.Wpf;

// Explicitly qualify WPF Application because enabling Windows Forms also
// brings System.Windows.Forms.Application into the implicit global usings.
public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Load the saved light/dark choice before the main window is created.
        ThemeManager.Apply(AppSettings.Load().Theme);
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeManager.Shutdown();
        base.OnExit(e);
    }
}
