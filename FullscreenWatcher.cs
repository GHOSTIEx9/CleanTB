using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace CleanTB;

/// <summary>
/// Single shared foreground + fullscreen monitor across all taskbar overlays.
/// Eliminates duplicate 200ms timers and WinEvent hooks per overlay.
/// </summary>
public sealed class FullscreenWatcher : IDisposable
{
    private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int attrValue, int attrSize);

    private const int DWMWA_CLOAKED = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;

    private readonly IntPtr _hWinEventHook;
    private readonly WinEventDelegate _winEventProc;
    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly StringBuilder _clsBuf = new(64);
    private bool _disposed;

    public bool IsFullscreenActive { get; private set; }
    public event Action<bool>? StateChanged;
    public event Action? ForegroundChanged;

    public FullscreenWatcher()
    {
        IsFullscreenActive = ComputeFullscreenActive();

        _winEventProc = (hHook, evt, hwnd, idObj, idChild, thread, time) =>
        {
            if (_disposed) return;
            UpdateState();
            ForegroundChanged?.Invoke();
        };

        _hWinEventHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS
        );

        _pollTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _pollTimer.Tick += (s, e) => UpdateState();
        _pollTimer.Start();
    }

    private void UpdateState()
    {
        bool fs = ComputeFullscreenActive();
        if (fs != IsFullscreenActive)
        {
            IsFullscreenActive = fs;
            StateChanged?.Invoke(fs);
        }
    }

    private bool ComputeFullscreenActive()
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || !IsWindowVisible(fg)) return false;

            if (fg == FindWindow("Shell_TrayWnd", null) || fg == FindWindow("Shell_SecondaryTrayWnd", null) ||
                fg == FindWindow("Progman", null) || fg == FindWindow("WorkerW", null))
            {
                return false;
            }

            _clsBuf.Clear();
            int len = GetClassNameW(fg, _clsBuf, _clsBuf.Capacity);
            if (len > 0)
            {
                string cls = _clsBuf.ToString();
                if (cls.StartsWith("Shell_", StringComparison.OrdinalIgnoreCase) ||
                    cls.StartsWith("TaskList", StringComparison.OrdinalIgnoreCase) ||
                    cls == "Progman" || cls == "WorkerW" || cls == "NotifyIconOverflowWindow" ||
                    cls == "Windows.UI.Core.CoreWindow" ||
                    cls == "XamlExplorerHostIslandWindow" ||
                    cls == "TopLevelWindowForOverflowXamlIsland")
                {
                    return false;
                }
            }

            if (DwmGetWindowAttribute(fg, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return false;

            if (GetWindowRect(fg, out RECT r))
            {
                var scr = Screen.FromHandle(fg).Bounds;
                if (r.Width >= scr.Width - 2 && r.Height >= scr.Height - 2 &&
                    r.Left <= scr.Left + 2 && r.Top <= scr.Top + 2)
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Dispose();
        if (_hWinEventHook != IntPtr.Zero)
        {
            UnhookWinEvent(_hWinEventHook);
        }
    }
}
