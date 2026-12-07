using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using Microsoft.Win32;

namespace CleanTB;

internal readonly record struct TaskbarButtonBounds(string AutomationId, string Name, int Left, int Right);

/// <summary>
/// Computes exact, screen-size-independent left docking coordinates on Windows 10/11 taskbars
/// by inspecting live taskbar button rectangles via UI Automation with registry/policy fallbacks.
/// </summary>
internal static class TaskbarLayoutHelper
{
    private static readonly object _cacheLock = new();
    private static DateTime _lastScanUtc = DateTime.MinValue;
    private static IntPtr _lastTrayHwnd = IntPtr.Zero;
    private static int _lastTrayWidth;
    private static int _lastNotifyLeft;
    private static IReadOnlyList<TaskbarButtonBounds>? _cachedButtons;

    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    public static int GetLeftDockX(IntPtr hTray, int trayLeft, int trayRight, int overlayWidth, float dpiScale, bool forceRefresh = false)
    {
        int notifyLeft = 0;
        IntPtr hNotify = FindWindowEx(hTray, IntPtr.Zero, "TrayNotifyWnd", null);
        if (hNotify != IntPtr.Zero && GetWindowRect(hNotify, out RECT notifyRect))
        {
            notifyLeft = notifyRect.Left;
        }

        ReadTaskbarRegistryFlags(out bool taskbarCentered, out bool widgetsSettingEnabled, out bool widgetsPolicyAllowed);
        var liveButtons = GetCachedTaskbarButtons(hTray, trayRight - trayLeft, notifyLeft, forceRefresh);

        return ResolveLeftDockX(
            trayLeft,
            trayRight,
            notifyLeft,
            overlayWidth,
            dpiScale,
            taskbarCentered,
            widgetsSettingEnabled,
            widgetsPolicyAllowed,
            liveButtons
        );
    }

    internal static int ResolveLeftDockX(
        int trayLeft,
        int trayRight,
        int notifyLeft,
        int overlayWidth,
        float dpiScale,
        bool taskbarCentered,
        bool widgetsSettingEnabled,
        bool widgetsPolicyAllowed,
        IReadOnlyList<TaskbarButtonBounds>? liveButtons)
    {
        float scale = dpiScale > 0.5f ? dpiScale : 1.0f;
        int basePad = Math.Max(6, (int)Math.Round(8f * scale));
        int gapPad = Math.Max(6, (int)Math.Round(8f * scale));
        int trayWidth = Math.Max(1, trayRight - trayLeft);
        int rightLimit = (notifyLeft > trayLeft + 50)
            ? notifyLeft
            : (trayRight - (int)Math.Round(140f * scale));

        if (liveButtons != null && liveButtons.Count > 0)
        {
            if (taskbarCentered)
            {
                int widgetsRight = 0;
                int centerClusterLeft = int.MaxValue;
                int widgetsZoneMax = trayLeft + (int)(trayWidth * 0.25);
                int centerMinX = trayLeft + (int)(trayWidth * 0.16);

                foreach (var btn in liveButtons)
                {
                    if (btn.Right <= btn.Left || btn.Right <= trayLeft || btn.Left >= rightLimit) continue;

                    bool isWidget = IsWidgetsButton(btn) && btn.Left < widgetsZoneMax;
                    if (isWidget)
                    {
                        if (btn.Right > widgetsRight) widgetsRight = btn.Right;
                    }
                    else if (btn.Left >= centerMinX)
                    {
                        if (btn.Left < centerClusterLeft) centerClusterLeft = btn.Left;
                    }
                }

                int targetX = (widgetsRight > trayLeft)
                    ? widgetsRight + gapPad
                    : trayLeft + basePad;

                if (centerClusterLeft < int.MaxValue && overlayWidth > 0 && targetX + overlayWidth + gapPad > centerClusterLeft)
                {
                    targetX = Math.Max(trayLeft + basePad, centerClusterLeft - overlayWidth - gapPad);
                }

                return targetX;
            }
            else
            {
                // Left-aligned taskbar (Windows 11 TaskbarAl=0 or Windows 10): place immediately after pinned/running app icons
                int leftClusterRight = 0;
                int maxLeftIconX = rightLimit - (int)Math.Round(40f * scale);
                int maxSingleBarSpan = (int)(trayWidth * 0.7);

                foreach (var btn in liveButtons)
                {
                    if (btn.Right <= btn.Left || btn.Left < trayLeft || btn.Right > maxLeftIconX) continue;
                    if (btn.Right - btn.Left > maxSingleBarSpan) continue;

                    if (btn.Right > leftClusterRight)
                    {
                        leftClusterRight = btn.Right;
                    }
                }

                int targetX = (leftClusterRight > trayLeft)
                    ? leftClusterRight + gapPad
                    : trayLeft + basePad;

                if (overlayWidth > 0 && targetX + overlayWidth + gapPad > rightLimit)
                {
                    targetX = Math.Max(trayLeft + basePad, rightLimit - overlayWidth - gapPad);
                }

                return targetX;
            }
        }

        // UIA not ready yet (e.g., cold logon before Explorer finishes initializing XAML taskbar):
        // stay cleanly on the far left unless Widgets is both enabled AND allowed by policy AND taskbar is wide enough.
        if (taskbarCentered && widgetsSettingEnabled && widgetsPolicyAllowed && trayWidth >= (int)Math.Round(1200f * scale))
        {
            return trayLeft + basePad;
        }

        return trayLeft + basePad;
    }

    private static bool IsWidgetsButton(TaskbarButtonBounds btn)
    {
        return btn.AutomationId.Contains("Widgets", StringComparison.OrdinalIgnoreCase) ||
               btn.Name.Contains("Widgets", StringComparison.OrdinalIgnoreCase) ||
               btn.Name.Contains("Weather", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<TaskbarButtonBounds>? GetCachedTaskbarButtons(IntPtr hTray, int trayWidth, int notifyLeft, bool forceRefresh)
    {
        lock (_cacheLock)
        {
            DateTime now = DateTime.UtcNow;
            if (!forceRefresh &&
                _cachedButtons != null &&
                _cachedButtons.Count > 0 &&
                _lastTrayHwnd == hTray &&
                _lastTrayWidth == trayWidth &&
                _lastNotifyLeft == notifyLeft &&
                (now - _lastScanUtc).TotalSeconds < 3.5)
            {
                return _cachedButtons;
            }

            if (!forceRefresh && _cachedButtons != null && _cachedButtons.Count == 0 && (now - _lastScanUtc).TotalSeconds < 1.5)
            {
                return _cachedButtons;
            }

            _lastScanUtc = now;
            _lastTrayHwnd = hTray;
            _lastTrayWidth = trayWidth;
            _lastNotifyLeft = notifyLeft;
            _cachedButtons = QueryTaskbarButtons(hTray);
            return _cachedButtons;
        }
    }

    private static IReadOnlyList<TaskbarButtonBounds> QueryTaskbarButtons(IntPtr hTray)
    {
        var list = new List<TaskbarButtonBounds>();
        try
        {
            var root = AutomationElement.FromHandle(hTray);
            if (root == null) return list;

            var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            var buttons = root.FindAll(TreeScope.Descendants, cond);
            foreach (AutomationElement el in buttons)
            {
                try
                {
                    var rc = el.Current.BoundingRectangle;
                    if (rc.IsEmpty || double.IsNaN(rc.Left) || double.IsNaN(rc.Right) || rc.Width <= 0 || rc.Height <= 0)
                        continue;

                    string aid = el.Current.AutomationId ?? "";
                    string name = el.Current.Name ?? "";
                    list.Add(new TaskbarButtonBounds(aid, name, (int)Math.Floor(rc.Left), (int)Math.Ceiling(rc.Right)));
                }
                catch { }
            }
        }
        catch { }

        return list;
    }

    private static void ReadTaskbarRegistryFlags(out bool taskbarCentered, out bool widgetsSettingEnabled, out bool widgetsPolicyAllowed)
    {
        bool isWin11 = Environment.OSVersion.Version.Build >= 22000;
        taskbarCentered = isWin11;
        widgetsSettingEnabled = false;
        widgetsPolicyAllowed = true;

        try
        {
            using var advKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            if (advKey != null)
            {
                if (advKey.GetValue("TaskbarAl") is int al)
                    taskbarCentered = (al == 1);
                if (advKey.GetValue("TaskbarDa") is int da)
                    widgetsSettingEnabled = (da == 1);
            }
        }
        catch { }

        try
        {
            using var dshKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Dsh");
            if (dshKey?.GetValue("AllowNewsAndInterests") is int allow && allow == 0)
            {
                widgetsPolicyAllowed = false;
            }
        }
        catch { }
    }
}
