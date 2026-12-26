using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace DC07Pro.Wpf;

/// <summary>One row of the tray menu: a command, a submenu or a separator.</summary>
internal sealed record TrayMenuItem(string Text, Action? Click = null, bool Enabled = true, bool Checked = false,
    IReadOnlyList<TrayMenuItem>? Children = null)
{
    public static readonly TrayMenuItem Separator = new("-");
}

/// <summary>
/// Shows the tray menu as a native Windows popup menu, so it looks like other apps' tray menus
/// (Windows 11 style, and dark when Windows uses dark mode for apps).
/// </summary>
internal static class NativeTrayMenu
{
    private const uint MfString = 0x0, MfGrayed = 0x1, MfChecked = 0x8, MfPopup = 0x10, MfSeparator = 0x800;
    private const uint TpmRightButton = 0x2, TpmReturnCmd = 0x100;
    private const int WmNull = 0;

    private static Forms.NativeWindow? _owner;

    public static void Show(IReadOnlyList<TrayMenuItem> items)
    {
        EnableDarkMenus();
        if (_owner is null)
        {
            _owner = new Forms.NativeWindow();
            _owner.CreateHandle(new Forms.CreateParams());
        }
        IntPtr hwnd = _owner.Handle;
        var actions = new List<Action?>();
        IntPtr menu = Build(items, actions);
        try
        {
            GetCursorPos(out var point);
            // Without this the menu stays open when the user clicks elsewhere.
            SetForegroundWindow(hwnd);
            int command = TrackPopupMenuEx(menu, TpmRightButton | TpmReturnCmd, point.X, point.Y, hwnd, IntPtr.Zero);
            PostMessage(hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
            if (command > 0 && command <= actions.Count) actions[command - 1]?.Invoke();
        }
        finally { DestroyMenu(menu); }
    }

    private static IntPtr Build(IReadOnlyList<TrayMenuItem> items, List<Action?> actions)
    {
        IntPtr menu = CreatePopupMenu();
        foreach (var item in items)
        {
            if (ReferenceEquals(item, TrayMenuItem.Separator))
            {
                AppendMenuW(menu, MfSeparator, UIntPtr.Zero, null);
                continue;
            }
            uint flags = (item.Enabled ? 0 : MfGrayed) | (item.Checked ? MfChecked : 0);
            if (item.Children is { Count: > 0 } children)
            {
                IntPtr sub = Build(children, actions);
                AppendMenuW(menu, flags | MfPopup, (UIntPtr)(ulong)sub, item.Text.Replace("&", "&&"));
            }
            else
            {
                actions.Add(item.Click);
                AppendMenuW(menu, flags | MfString, (UIntPtr)(uint)actions.Count, item.Text.Replace("&", "&&"));
            }
        }
        return menu;
    }

    private static bool _darkTried;

    // Popup menus only turn dark when the app opts in through uxtheme's (unnamed) exports, which
    // Explorer and other apps use. "Allow dark" follows the Windows app mode setting.
    private static void EnableDarkMenus()
    {
        if (_darkTried) return;
        _darkTried = true;
        if (Environment.OSVersion.Version.Build < 18362) return;
        try
        {
            SetPreferredAppMode(1);
            FlushMenuThemes();
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();
}
