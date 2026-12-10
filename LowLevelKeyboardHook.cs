using System.Runtime.InteropServices;

namespace DC07Pro.Wpf;

/// <summary>
/// Catches the keyboard volume keys system-wide. The handler gets (up, altHeld) and returns
/// true to swallow the key, or false to let Windows handle it as usual.
/// </summary>
internal sealed class LowLevelKeyboardHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x0100, WM_SYSKEYDOWN = 0x0104;
    private const int VK_VOLUME_UP = 0xAF, VK_VOLUME_DOWN = 0xAE, VK_MENU = 0x12;

    private readonly HookProc _proc;
    private readonly IntPtr _hook;
    private readonly Func<bool, bool, bool> _handler;

    public LowLevelKeyboardHook(Func<bool, bool, bool> handler)
    {
        _handler = handler;
        _proc = Callback;
        _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (wParam.ToInt32() == WM_KEYDOWN || wParam.ToInt32() == WM_SYSKEYDOWN))
        {
            int vk = Marshal.ReadInt32(lParam);
            if (vk == VK_VOLUME_UP || vk == VK_VOLUME_DOWN)
            {
                bool alt = (GetKeyState(VK_MENU) & 0x8000) != 0;
                if (_handler(vk == VK_VOLUME_UP, alt)) return new IntPtr(1);
            }
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr GetModuleHandle(string? name);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);
}
