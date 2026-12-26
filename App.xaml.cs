using System.Runtime.InteropServices;
using System.Windows;

namespace DC07Pro.Wpf;

// Explicitly qualify WPF Application because enabling Windows Forms also
// brings System.Windows.Forms.Application into the implicit global usings.
public partial class App : System.Windows.Application
{
    // Also named as AppMutex in installer/DAC-Control-Center.iss.
    private const string InstanceMutexName = "DACControlCenter.SingleInstance";
    private const string ActivateEventName = "DACControlCenter.Activate";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWait;

    protected override void OnStartup(StartupEventArgs e)
    {
        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool firstInstance);
        if (!firstInstance)
        {
            // Another copy is already running. Unless this launch is the silent sign-in start,
            // ask that copy to show its window, then exit without opening a second one.
            bool background = e.Args.Any(a => a.Equals("--background", StringComparison.OrdinalIgnoreCase));
            if (!background && EventWaitHandle.TryOpenExisting(ActivateEventName, out var existing))
            {
                using (existing)
                {
                    AllowSetForegroundWindow(AsfwAny);
                    existing.Set();
                }
            }
            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activateEvent,
            (_, _) => Dispatcher.InvokeAsync(() => (MainWindow as DC07Pro.Wpf.MainWindow)?.BringToFront()),
            null, Timeout.Infinite, executeOnlyOnce: false);

        // A startup failure would otherwise end the app with no window and no message.
        DispatcherUnhandledException += (_, args) => { ReportCrash(args.Exception); args.Handled = true; Shutdown(1); };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => ReportCrash(args.ExceptionObject as Exception);

        try
        {
            // Load the saved light/dark choice before the main window is created.
            ThemeManager.Apply(AppSettings.Load().Theme);
            base.OnStartup(e);
            new DC07Pro.Wpf.MainWindow().Show();
        }
        catch (Exception ex)
        {
            ReportCrash(ex);
            Shutdown(1);
        }
    }

    private static int _crashReported;

    /// <summary>Write the error to crash.log and show it, so a failed start says why.</summary>
    private static void ReportCrash(Exception? ex)
    {
        if (Interlocked.Exchange(ref _crashReported, 1) != 0) return;
        string text = $"{DateTime.Now:O} DAC Control Center {typeof(App).Assembly.GetName().Version}{Environment.NewLine}{ex}{Environment.NewLine}";
        string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DAC Control Center", "crash.log");
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            System.IO.File.AppendAllText(path, text);
        }
        catch { }
        string first = ex?.InnerException is { } inner ? $"{ex.Message}{Environment.NewLine}{inner.GetType().Name}: {inner.Message}" : ex?.Message ?? "Unknown error";
        System.Windows.MessageBox.Show($"DAC Control Center stopped because of an error:{Environment.NewLine}{Environment.NewLine}{first}{Environment.NewLine}{Environment.NewLine}Details are in {path}",
            "DAC Control Center", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ThemeManager.Shutdown();
        _activateWait?.Unregister(null);
        _activateEvent?.Dispose();
        if (_instanceMutex is not null)
        {
            _instanceMutex.ReleaseMutex();
            _instanceMutex.Dispose();
        }
        base.OnExit(e);
    }

    private const int AsfwAny = -1;

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
