using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CleanTB;

internal readonly record struct TaskbarButtonBounds(string AutomationId, string Name, int Left, int Right);

/// <summary>
/// Computes exact, screen-size-independent left docking coordinates on Windows 10/11 taskbars
/// using native COM UIAutomationCore (zero WPF dependency) with registry/policy fallbacks.
/// </summary>
internal static unsafe class TaskbarLayoutHelper
{
    private static readonly Guid CLSID_CUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
    private static readonly Guid IID_IUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");
    private const uint CLSCTX_INPROC_SERVER = 1;
    private const int TreeScope_Descendants = 4;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_ButtonControlTypeId = 50000;
    private const ushort VT_I4 = 3;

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

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT_I4
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public int lVal;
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

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        IntPtr* vtbl = *(IntPtr**)ptr;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(ptr);
        ptr = IntPtr.Zero;
    }

    internal static IReadOnlyList<TaskbarButtonBounds> QueryTaskbarButtons(IntPtr hTray)
    {
        var list = new List<TaskbarButtonBounds>();
        if (hTray == IntPtr.Zero) return list;

        IntPtr pUia = IntPtr.Zero;
        IntPtr pRoot = IntPtr.Zero;
        IntPtr pCond = IntPtr.Zero;
        IntPtr pArr = IntPtr.Zero;

        try
        {
            Guid clsid = CLSID_CUIAutomation;
            Guid iid = IID_IUIAutomation;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_INPROC_SERVER, ref iid, out pUia) != 0 || pUia == IntPtr.Zero)
            {
                return list;
            }

            IntPtr* uiaVtbl = *(IntPtr**)pUia;
            // IUIAutomation slot 6 = ElementFromHandle
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)uiaVtbl[6])(pUia, hTray, &pRoot);
            if (hr != 0 || pRoot == IntPtr.Zero) return list;

            // IUIAutomation slot 23 = CreatePropertyCondition
            var vBtn = new VARIANT_I4 { vt = VT_I4, lVal = UIA_ButtonControlTypeId };
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, VARIANT_I4, IntPtr*, int>)uiaVtbl[23])(pUia, UIA_ControlTypePropertyId, vBtn, &pCond);
            if (hr != 0 || pCond == IntPtr.Zero) return list;

            IntPtr* rootVtbl = *(IntPtr**)pRoot;
            // IUIAutomationElement slot 6 = FindAll
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr, IntPtr*, int>)rootVtbl[6])(pRoot, TreeScope_Descendants, pCond, &pArr);
            if (hr != 0 || pArr == IntPtr.Zero) return list;

            IntPtr* arrVtbl = *(IntPtr**)pArr;
            int count = 0;
            // IUIAutomationElementArray slot 3 = get_Length
            if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)arrVtbl[3])(pArr, &count) != 0 || count <= 0)
            {
                return list;
            }

            for (int i = 0; i < count; i++)
            {
                IntPtr pEl = IntPtr.Zero;
                try
                {
                    // slot 4 = GetElement
                    if (((delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)arrVtbl[4])(pArr, i, &pEl) != 0 || pEl == IntPtr.Zero)
                        continue;

                    IntPtr* elVtbl = *(IntPtr**)pEl;
                    RECT rc = default;
                    // slot 43 = get_CurrentBoundingRectangle
                    if (((delegate* unmanaged[Stdcall]<IntPtr, RECT*, int>)elVtbl[43])(pEl, &rc) != 0)
                        continue;

                    if (rc.Right <= rc.Left || rc.Bottom <= rc.Top) continue;

                    IntPtr bstrName = IntPtr.Zero;
                    IntPtr bstrAid = IntPtr.Zero;
                    string name = "";
                    string aid = "";
                    try
                    {
                        // slot 23 = get_CurrentName
                        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)elVtbl[23])(pEl, &bstrName) == 0 && bstrName != IntPtr.Zero)
                        {
                            name = Marshal.PtrToStringBSTR(bstrName) ?? "";
                        }
                        // slot 29 = get_CurrentAutomationId
                        if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)elVtbl[29])(pEl, &bstrAid) == 0 && bstrAid != IntPtr.Zero)
                        {
                            aid = Marshal.PtrToStringBSTR(bstrAid) ?? "";
                        }
                    }
                    finally
                    {
                        if (bstrName != IntPtr.Zero) Marshal.FreeBSTR(bstrName);
                        if (bstrAid != IntPtr.Zero) Marshal.FreeBSTR(bstrAid);
                    }

                    list.Add(new TaskbarButtonBounds(aid, name, rc.Left, rc.Right));
                }
                catch { }
                finally
                {
                    ReleaseCom(ref pEl);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(ref pArr);
            ReleaseCom(ref pCond);
            ReleaseCom(ref pRoot);
            ReleaseCom(ref pUia);
        }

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
