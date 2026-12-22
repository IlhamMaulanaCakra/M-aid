using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MaidDesktop.Services;

public sealed record ActiveWindowInfo(IntPtr Handle, string Title, string ProcessName);

public static class Win32Interop
{
    public const int WM_HOTKEY = 0x0312;
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_NOREPEAT = 0x4000;

    public const int HOTKEY_LOOK_SCREEN = 9001; // Alt + M
    public const int HOTKEY_GHOST_MODE = 9002;  // Alt + G
    public const int HOTKEY_VOICE_MIC = 9003;   // Alt + V

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    public static ActiveWindowInfo GetActiveWindowInfo()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return new ActiveWindowInfo(IntPtr.Zero, string.Empty, string.Empty);
        }

        var sb = new StringBuilder(512);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        var title = sb.ToString().Trim();

        var procName = string.Empty;
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid > 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
            }
        }
        catch
        {
            // Elevated or exited process — title alone is still useful
        }

        return new ActiveWindowInfo(hwnd, title, procName);
    }

    public static void HideFromAltTab(IntPtr hwnd)
    {
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        _ = SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TOOLWINDOW);
    }

    /// <summary>
    /// Toggles native Win32 WS_EX_TRANSPARENT so clicks pass directly through M'aid
    /// onto games or IDEs underneath ("Gaming Ghost Mode").
    /// </summary>
    public static void SetClickThrough(IntPtr hwnd, bool clickThrough)
    {
        var style = GetWindowLong(hwnd, GWL_EXSTYLE);
        if (clickThrough)
        {
            _ = SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TRANSPARENT);
        }
        else
        {
            _ = SetWindowLong(hwnd, GWL_EXSTYLE, style & ~WS_EX_TRANSPARENT);
        }
    }

    public static void RegisterGlobalHotKeys(IntPtr hwnd)
    {
        // Alt + M (0x4D) => Look at screen + hear desktop audio
        _ = RegisterHotKey(hwnd, HOTKEY_LOOK_SCREEN, MOD_ALT | MOD_NOREPEAT, 0x4D);
        // Alt + G (0x47) => Toggle Gaming Ghost Click-Through Mode
        _ = RegisterHotKey(hwnd, HOTKEY_GHOST_MODE, MOD_ALT | MOD_NOREPEAT, 0x47);
        // Alt + V (0x56) => Toggle Voice Mic recording (Talk to M'aid)
        _ = RegisterHotKey(hwnd, HOTKEY_VOICE_MIC, MOD_ALT | MOD_NOREPEAT, 0x56);
    }

    public static void UnregisterGlobalHotKeys(IntPtr hwnd)
    {
        _ = UnregisterHotKey(hwnd, HOTKEY_LOOK_SCREEN);
        _ = UnregisterHotKey(hwnd, HOTKEY_GHOST_MODE);
        _ = UnregisterHotKey(hwnd, HOTKEY_VOICE_MIC);
    }
}
