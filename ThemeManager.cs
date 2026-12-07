using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace DC07Pro.Wpf;

/// <summary>
/// Swaps the light or dark colour palette (Themes/Light.xaml, Themes/Dark.xaml) in the application
/// resources. Controls reference the palette with DynamicResource, so a swap restyles open windows live.
/// </summary>
internal static class ThemeManager
{
    public const string FollowSystem = "system";
    public const string LightMode = "light";
    public const string DarkMode = "dark";

    private static string _mode = FollowSystem;
    private static bool _listening;

    public static bool IsDark { get; private set; } = true;
    public static string Mode => _mode;
    public static event EventHandler? Changed;

    public static void Apply(string? mode)
    {
        _mode = mode is LightMode or DarkMode ? mode : FollowSystem;
        if (!_listening)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _listening = true;
        }
        Refresh();
    }

    public static void Shutdown()
    {
        if (!_listening) return;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _listening = false;
    }

    private static void Refresh()
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;
        bool dark = _mode == DarkMode || (_mode == FollowSystem && !SystemUsesLightTheme());
        var palette = new ResourceDictionary
        {
            Source = new Uri(dark ? "pack://application:,,,/Themes/Dark.xaml" : "pack://application:,,,/Themes/Light.xaml")
        };
        var merged = app.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(palette);
        IsDark = dark;
        foreach (Window window in app.Windows)
            if (!window.AllowsTransparency) ApplyWindowFrame(window);
        Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_mode != FollowSystem || e.Category != UserPreferenceCategory.General) return;
        // SystemEvents can raise on its own thread; palette changes must happen on the UI thread.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        dispatcher?.InvokeAsync(() =>
        {
            bool dark = !SystemUsesLightTheme();
            if (dark != IsDark) Refresh();
        });
    }

    private static bool SystemUsesLightTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int value && value != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// Asks Windows 11 for rounded window corners and a frame that matches the theme.
    /// Both calls are ignored on Windows versions that do not support them.
    /// </summary>
    public static void ApplyWindowFrame(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        int corners = DwmwcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corners, sizeof(int));
    }

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
