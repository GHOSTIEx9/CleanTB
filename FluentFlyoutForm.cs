using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CleanTB;

public sealed record FlyoutCallbacks(
    Action<TaskbarMode> SetMode,
    Action ToggleHideBorder,
    Action ToggleHardwareStats,
    Action<StatsPosition> SetStatsDock,
    Action ToggleDownloadSpeed,
    Action ToggleUploadSpeed,
    Action ToggleNetArrows,
    Action<bool> SetUseBitsPerSecond,
    Action ToggleCpu,
    Action ToggleRam,
    Action ToggleGpu,
    Action ToggleCpuTemp,
    Action ToggleRamTemp,
    Action ToggleGpuTemp,
    Action ToggleThermalAccents,
    Action<bool> SetUseFahrenheit,
    Func<ThermalAccessStatus> GetThermalStatus,
    Action OnTempStatusClick,
    Action ToggleBatteryStats,
    Action<StatsPosition> SetBatteryDock,
    Action ToggleBatteryHeadphones,
    Action ToggleBatteryMouse,
    Action ToggleBatteryKeyboard,
    Action ToggleBatteryController,
    Action ToggleBatteryOther,
    Action ToggleBatteryPreview,
    Action ToggleMediaControls,
    Action<StatsPosition> SetMediaDock,
    Action ToggleMediaDurationBar,
    Action ToggleMediaAutoHideIdle,
    Func<bool> IsStartupEnabled,
    Action ToggleStartup,
    Action ToggleAutoUpdate,
    Action OnCheckUpdates,
    Action OnExitRequested
);

/// <summary>
/// Pure Win32/DWM + GDI+ layered Windows 11 Quick-Settings-style flyout card.
/// Supports sticky toggles, keyboard Enter/Esc/outside-click dismiss, and dragging anywhere on non-control surfaces.
/// </summary>
public sealed class FluentFlyoutForm : Form
{
    private readonly AppConfig _config;
    private readonly FlyoutCallbacks _cb;
    private readonly List<HitTarget> _targets = new();
    private string? _hoveredId;
    private string? _pressedId;
    private float _dpiScale = 1.0f;

    private bool _isDragging;
    private bool _hasMovedDuringDrag;
    private Point _dragStartCursor;
    private Point _dragStartForm;
    private Point? _customLocation;
    private long _lastDismissedUtcTicks;

    private Icon? _logoIcon;
    private Bitmap? _logoBitmap;

    private sealed record HitTarget(string Id, RectangleF Bounds, Action OnClick);

    #region Native Win32 / DWM

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int x, y; public POINT(int x, int y) { this.x = x; this.y = y; } }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; } }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const uint ULW_ALPHA = 0x02;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, [In] ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    #endregion

    public FluentFlyoutForm(AppConfig config, FlyoutCallbacks callbacks)
    {
        _config = config;
        _cb = callbacks;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        KeyPreview = true;

        LoadEmbeddedLogo();

        // Dismiss cleanly on click outside, Enter, or Esc — stays open across clicks inside!
        Deactivate += (_, _) => DismissFlyout();
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Escape)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                DismissFlyout();
            }
        };

        MouseMove += (_, e) =>
        {
            if (_isDragging)
            {
                Point cur = Cursor.Position;
                int dx = cur.X - _dragStartCursor.X;
                int dy = cur.Y - _dragStartCursor.Y;
                if (Math.Abs(dx) > 2 || Math.Abs(dy) > 2) _hasMovedDuringDrag = true;

                int nx = _dragStartForm.X + dx;
                int ny = _dragStartForm.Y + dy;
                SetWindowPos(Handle, IntPtr.Zero, nx, ny, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                Location = new Point(nx, ny);
                return;
            }

            string? hit = HitTest(e.Location);
            if (hit != _hoveredId)
            {
                _hoveredId = hit;
                Cursor = hit != null ? Cursors.Hand : Cursors.SizeAll;
                Redraw();
            }
            else if (hit == null && Cursor != Cursors.SizeAll)
            {
                Cursor = Cursors.SizeAll;
            }
        };

        MouseLeave += (_, _) =>
        {
            if (_isDragging) return;
            if (_hoveredId != null || _pressedId != null)
            {
                _hoveredId = null;
                _pressedId = null;
                Cursor = Cursors.Default;
                Redraw();
            }
        };

        MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            string? hit = HitTest(e.Location);
            if (hit == null)
            {
                _isDragging = true;
                _hasMovedDuringDrag = false;
                _dragStartCursor = Cursor.Position;
                _dragStartForm = Location;
                Capture = true;
                Cursor = Cursors.SizeAll;
                return;
            }

            if (hit != _pressedId)
            {
                _pressedId = hit;
                Redraw();
            }
        };

        MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;

            if (_isDragging)
            {
                _isDragging = false;
                Capture = false;
                if (_hasMovedDuringDrag)
                {
                    Point clamped = ClampToScreen(Location, Size);
                    if (clamped != Location)
                    {
                        SetWindowPos(Handle, IntPtr.Zero, clamped.X, clamped.Y, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
                        Location = clamped;
                    }
                    _customLocation = clamped;
                }
                return;
            }

            string? wasPressed = _pressedId;
            _pressedId = null;
            string? hit = HitTest(e.Location);
            if (hit != null && hit == wasPressed)
            {
                for (int i = 0; i < _targets.Count; i++)
                {
                    if (_targets[i].Id == hit)
                    {
                        _targets[i].OnClick();
                        break;
                    }
                }
            }
            if (Visible && !IsDisposed) Redraw();
        };

        // Double-click empty background to reset custom dragged position back near tray
        DoubleClick += (_, e) =>
        {
            Point local = PointToClient(Cursor.Position);
            if (HitTest(local) == null && _customLocation.HasValue)
            {
                _customLocation = null;
                ShowNearPoint(Cursor.Position, forceAnchorToTray: true);
            }
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST;
            return cp;
        }
    }

    private void LoadEmbeddedLogo()
    {
        try
        {
            using Stream? s = Assembly.GetExecutingAssembly().GetManifestResourceStream("CleanTB.app.ico");
            if (s != null)
            {
                _logoIcon = new Icon(s, new Size(32, 32));
                _logoBitmap = _logoIcon.ToBitmap();
            }
        }
        catch { }
    }

    public void ToggleNearTray()
    {
        if (Visible)
        {
            DismissFlyout();
            return;
        }

        // Guard against immediate re-open when tray click causes Deactivate right before MouseUp
        if (DateTime.UtcNow.Ticks - _lastDismissedUtcTicks < TimeSpan.FromMilliseconds(220).Ticks)
        {
            return;
        }

        ShowNearPoint(Cursor.Position);
    }

    public void ShowNearPoint(Point anchorScreenPoint, bool forceAnchorToTray = false)
    {
        if (IsDisposed) return;

        _hoveredId = null;
        _pressedId = null;
        _isDragging = false;

        if (!IsHandleCreated) _ = Handle;

        try
        {
            uint dpi = GetDpiForWindow(Handle);
            _dpiScale = dpi > 0 ? dpi / 96f : 1.0f;
        }
        catch
        {
            _dpiScale = 1.0f;
        }

        ApplyDwmGlass();

        using var bmp = RenderCardBitmap(out int width, out int height);
        Size = new Size(width, height);

        Point targetPos;
        if (!forceAnchorToTray && _customLocation.HasValue)
        {
            targetPos = ClampToScreen(_customLocation.Value, Size);
        }
        else
        {
            Screen targetScreen = Screen.FromPoint(anchorScreenPoint);
            Rectangle work = targetScreen.WorkingArea;
            int margin = S(12);
            int x = work.Right - width - margin;
            int y = work.Bottom - height - margin;
            if (anchorScreenPoint.X < work.Left + work.Width / 2 && anchorScreenPoint.Y >= work.Bottom - S(80))
            {
                // Right-clicked HUD near left side of taskbar: keep near bottom-left unless screen is small
                x = Math.Min(work.Right - width - margin, Math.Max(work.Left + margin, anchorScreenPoint.X - width / 4));
            }
            if (x < work.Left + margin) x = work.Left + margin;
            if (y < work.Top + margin) y = work.Top + margin;
            targetPos = new Point(x, y);
        }

        Location = targetPos;
        PresentLayeredBitmap(bmp, targetPos.X, targetPos.Y);

        Show();
        Activate();
        BringToFront();
        try { SetForegroundWindow(Handle); } catch { }
    }

    public void RefreshIfVisible()
    {
        if (Visible && !IsDisposed)
        {
            ApplyDwmGlass();
            Redraw();
        }
    }

    public void DismissFlyout()
    {
        if (!IsDisposed && Visible)
        {
            _hoveredId = null;
            _pressedId = null;
            _isDragging = false;
            Capture = false;
            _lastDismissedUtcTicks = DateTime.UtcNow.Ticks;
            Hide();
            TrimWorkingSet();
        }
    }

    private Point ClampToScreen(Point pt, Size sz)
    {
        var center = new Point(pt.X + sz.Width / 2, pt.Y + sz.Height / 2);
        Rectangle work = Screen.FromPoint(center).WorkingArea;
        int margin = S(6);
        int x = Math.Clamp(pt.X, work.Left + margin, Math.Max(work.Left + margin, work.Right - sz.Width - margin));
        int y = Math.Clamp(pt.Y, work.Top + margin, Math.Max(work.Top + margin, work.Bottom - sz.Height - margin));
        return new Point(x, y);
    }

    private static void TrimWorkingSet()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch { }
    }

    private void Redraw()
    {
        if (!Visible || IsDisposed || !IsHandleCreated) return;
        using var bmp = RenderCardBitmap(out int width, out int height);
        if (Size.Width != width || Size.Height != height)
        {
            Size = new Size(width, height);
            Location = ClampToScreen(Location, Size);
        }
        PresentLayeredBitmap(bmp, Location.X, Location.Y);
    }

    private string? HitTest(Point pt)
    {
        for (int i = _targets.Count - 1; i >= 0; i--)
        {
            if (_targets[i].Bounds.Contains(pt)) return _targets[i].Id;
        }
        return null;
    }

    private void ApplyDwmGlass()
    {
        try
        {
            bool dark = IsDarkTheme();
            int darkVal = dark ? 1 : 0;
            DwmSetWindowAttribute(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkVal, sizeof(int));

            int corner = DWMWCP_ROUND;
            DwmSetWindowAttribute(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

            var accent = new AccentPolicy
            {
                AccentState = ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = dark ? 0x01202020u : 0x01F6F6F6u
            };
            int size = Marshal.SizeOf<AccentPolicy>();
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WCA_ACCENT_POLICY,
                    Data = ptr,
                    SizeOfData = size
                };
                SetWindowCompositionAttribute(Handle, ref data);
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch { }
    }

    private void PresentLayeredBitmap(Bitmap bmp, int x, int y)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);
            var dstPt = new POINT(x, y);
            var srcPt = new POINT(0, 0);
            var size = new SIZE(bmp.Width, bmp.Height);
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };
            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private bool IsDarkTheme()
    {
        if (_config.FlyoutDarkTheme.HasValue) return _config.FlyoutDarkTheme.Value;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v)
                return v == 0;
        }
        catch { }
        return true;
    }

    private static Color ReadWindowsAccentColor(bool dark)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int abgrInt)
            {
                uint abgr = (uint)abgrInt;
                byte r = (byte)(abgr & 0xFF);
                byte g = (byte)((abgr >> 8) & 0xFF);
                byte b = (byte)((abgr >> 16) & 0xFF);
                Color raw = Color.FromArgb(255, r, g, b);
                float lum = (0.299f * r + 0.587f * g + 0.114f * b) / 255f;
                if (dark && lum < 0.35f) return Color.FromArgb(255, 96, 205, 255);
                if (!dark && lum > 0.65f) return Color.FromArgb(255, 0, 95, 184);
                return raw;
            }
        }
        catch { }
        return dark ? Color.FromArgb(255, 96, 205, 255) : Color.FromArgb(255, 0, 95, 184);
    }

    private int S(float px) => (int)Math.Round(px * _dpiScale);
    private float Sf(float px) => px * _dpiScale;

    public Bitmap RenderCardBitmap(out int widthPx, out int heightPx)
    {
        _targets.Clear();
        bool dark = IsDarkTheme();
        Color accent = ReadWindowsAccentColor(dark);

        Color bgOuter = dark ? Color.FromArgb(238, 32, 32, 32) : Color.FromArgb(242, 243, 243, 243);
        Color outerBorder = dark ? Color.FromArgb(75, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0);
        Color cardBg = dark ? Color.FromArgb(210, 44, 44, 44) : Color.FromArgb(235, 255, 255, 255);
        Color cardBorder = dark ? Color.FromArgb(28, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0);
        Color pillInactive = dark ? Color.FromArgb(220, 56, 56, 56) : Color.FromArgb(235, 249, 249, 249);
        Color pillHover = dark ? Color.FromArgb(235, 68, 68, 68) : Color.FromArgb(245, 238, 238, 238);
        Color pillBorder = dark ? Color.FromArgb(30, 255, 255, 255) : Color.FromArgb(28, 0, 0, 0);
        Color textPrimary = dark ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 26, 26, 26);
        Color textSecondary = dark ? Color.FromArgb(255, 185, 185, 192) : Color.FromArgb(255, 96, 96, 102);
        Color onAccent = (0.299f * accent.R + 0.587f * accent.G + 0.114f * accent.B) / 255f > 0.56f
            ? Color.FromArgb(255, 16, 16, 16)
            : Color.FromArgb(255, 255, 255, 255);

        float pad = Sf(14);
        float cardPad = Sf(11);
        float gap = Sf(8);
        float width = Sf(408);
        float innerW = width - pad * 2;
        float contentW = innerW - cardPad * 2;

        float y = pad;

        float headerH = Sf(30);
        float yStyleCard = y + headerH + Sf(8);
        float tileH = Sf(38);
        float rowBorderH = Sf(30);
        float styleCardH = cardPad + Sf(18) + Sf(6) + tileH * 2 + Sf(6) + Sf(10) + rowBorderH + cardPad;

        float yStatsCard = yStyleCard + styleCardH + gap;
        float chipH = Sf(28);
        float statsCardH = cardPad + Sf(26) + Sf(8) + chipH * 2 + Sf(6) + Sf(10) + Sf(20) + Sf(6) + chipH + cardPad;

        float yBatteryCard = yStatsCard + statsCardH + gap;
        float batteryCardH = cardPad + Sf(26) + Sf(8) + chipH * 2 + Sf(6) + cardPad;

        float yMediaCard = yBatteryCard + batteryCardH + gap;
        float mediaCardH = cardPad + Sf(26) + Sf(8) + chipH + cardPad;

        float yFooterCard = yMediaCard + mediaCardH + gap;
        float footerH = Sf(42);
        float totalH = yFooterCard + footerH + pad;

        widthPx = (int)Math.Ceiling(width);
        heightPx = (int)Math.Ceiling(totalH);

        var bmp = new Bitmap(widthPx, heightPx, PixelFormat.Format32bppPArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.Clear(Color.Transparent);

        using var fTitle = CreateFont("Segoe UI Variable Display", 10.5f, FontStyle.Bold);
        using var fSection = CreateFont("Segoe UI Variable Text", 8.5f, FontStyle.Bold);
        using var fBody = CreateFont("Segoe UI Variable Text", 8.8f, FontStyle.Regular);
        using var fBodyBold = CreateFont("Segoe UI Variable Text", 8.8f, FontStyle.Bold);
        using var fSmall = CreateFont("Segoe UI Variable Text", 7.8f, FontStyle.Regular);
        using var fTiny = CreateFont("Segoe UI Variable Text", 7.2f, FontStyle.Regular);
        using var fIcon = CreateFont("Segoe Fluent Icons", 10.5f, FontStyle.Regular);

        using var sfLeft = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Near, FormatFlags = StringFormatFlags.NoWrap };
        using var sfCenter = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };

        // Outer Rounded Flyout Shell
        var outerRect = new RectangleF(0.5f, 0.5f, width - 1.5f, totalH - 1.5f);
        FillRoundRect(g, outerRect, Sf(10), bgOuter, outerBorder);

        // --- Header ---
        float hx = pad;
        if (_logoBitmap != null)
        {
            float iconSize = Sf(20);
            g.DrawImage(_logoBitmap, new RectangleF(hx, y + (headerH - iconSize) / 2f, iconSize, iconSize));
            hx += iconSize + Sf(8);
        }
        using (var bTxt = new SolidBrush(textPrimary))
            g.DrawString($"CleanTB v{UpdateManager.CurrentVersion}", fTitle, bTxt, new PointF(hx, y + (headerH - fTitle.GetHeight(g)) / 2f));

        float badgeW = Sf(84);
        var themeBtnRect = new RectangleF(width - pad - Sf(30), y + Sf(2), Sf(28), Sf(26));
        DrawIconButton(g, themeBtnRect, dark ? "\uE706" : "\uE708", "btn_theme", pillInactive, pillHover, pillBorder, textPrimary, fIcon, sfCenter, () =>
        {
            _config.FlyoutDarkTheme = !dark;
            _config.Save();
            ApplyDwmGlass();
        });

        var quickClearRect = new RectangleF(themeBtnRect.Left - badgeW - Sf(6), y + Sf(2), badgeW, Sf(26));
        bool isClear = _config.Mode == TaskbarMode.Clear;
        DrawChip(g, quickClearRect, isClear ? "Quick: Clear" : "Quick: Normal", "btn_quick_clear", isClear, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, () =>
        {
            _cb.SetMode(_config.Mode == TaskbarMode.Clear ? TaskbarMode.Normal : TaskbarMode.Clear);
        });

        // --- Card 1: Taskbar Appearance ---
        var styleRect = new RectangleF(pad, yStyleCard, innerW, styleCardH);
        FillRoundRect(g, styleRect, Sf(8), cardBg, cardBorder);
        float sy = yStyleCard + cardPad;
        using (var bSec = new SolidBrush(textSecondary))
            g.DrawString("TASKBAR APPEARANCE", fSection, bSec, new PointF(pad + cardPad, sy));
        sy += Sf(18) + Sf(6);

        var modes = new (TaskbarMode mode, string label, string icon)[]
        {
            (TaskbarMode.Clear, "Clear", "\uE746"),
            (TaskbarMode.Blur, "Blur", "\uE790"),
            (TaskbarMode.Acrylic, "Acrylic", "\uEF20"),
            (TaskbarMode.TintedDark, "Dark Tint", "\uE708"),
            (TaskbarMode.TintedLight, "Light Tint", "\uE706"),
            (TaskbarMode.Normal, "Default", "\uE770"),
        };

        float tileGap = Sf(6);
        float tileW = (contentW - tileGap * 2) / 3f;
        for (int i = 0; i < modes.Length; i++)
        {
            int col = i % 3;
            int row = i / 3;
            float tx = pad + cardPad + col * (tileW + tileGap);
            float ty = sy + row * (tileH + tileGap);
            var m = modes[i];
            var tr = new RectangleF(tx, ty, tileW, tileH);
            bool active = _config.Mode == m.mode;
            DrawTileButton(g, tr, m.icon, m.label, $"mode_{m.mode}", active, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fIcon, fSmall, () =>
            {
                _cb.SetMode(m.mode);
            });
        }

        float borderRowY = sy + tileH * 2 + tileGap + Sf(10);
        DrawToggleRow(g, new RectangleF(pad + cardPad, borderRowY, contentW, rowBorderH), "Hide Top Border Line", "tog_border",
            _config.HideBorder, accent, dark, textPrimary, fBody, sfLeft, _cb.ToggleHideBorder);

        // --- Card 2: Hardware Stats & Temperatures ---
        var statsRect = new RectangleF(pad, yStatsCard, innerW, statsCardH);
        FillRoundRect(g, statsRect, Sf(8), cardBg, cardBorder);
        float hy = yStatsCard + cardPad;

        StatsPosition? statsDock = _config.StatsCustomX.HasValue ? null : _config.StatsPosition;
        DrawHeaderWithDockAndSwitch(g, pad + cardPad, hy, contentW, "Hardware Stats", "hw", _config.ShowHardwareStats, statsDock,
            accent, onAccent, dark, pillInactive, pillHover, pillBorder, textPrimary, fBodyBold, fSmall, sfLeft, sfCenter,
            _cb.ToggleHardwareStats,
            _cb.SetStatsDock);

        hy += Sf(26) + Sf(8);
        float chipGap = Sf(6);
        float speedUnitW = Sf(84);
        float netChipsW = contentW - speedUnitW - chipGap;
        float netChip3W = (netChipsW - chipGap * 2) / 3f;

        DrawChip(g, new RectangleF(pad + cardPad, hy, netChip3W, chipH), "DL Speed", "hw_dl", _config.ShowDownloadSpeed, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleDownloadSpeed);
        DrawChip(g, new RectangleF(pad + cardPad + netChip3W + chipGap, hy, netChip3W, chipH), "UL Speed", "hw_ul", _config.ShowUploadSpeed, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleUploadSpeed);
        DrawChip(g, new RectangleF(pad + cardPad + (netChip3W + chipGap) * 2, hy, netChip3W, chipH), "Arrows ▲▼", "hw_arr", _config.ShowNetArrows, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleNetArrows);

        float sux = pad + cardPad + netChipsW + chipGap;
        DrawSegmentedPair(g, new RectangleF(sux, hy, speedUnitW / 2f, chipH), new RectangleF(sux + speedUnitW / 2f, hy, speedUnitW / 2f, chipH),
            "bps", "B/s", "su_bps", "su_bs", _config.UseBitsPerSecond,
            accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter,
            () => _cb.SetUseBitsPerSecond(true), () => _cb.SetUseBitsPerSecond(false));

        hy += chipH + Sf(6);
        float chip3W = (contentW - chipGap * 2) / 3f;
        DrawChip(g, new RectangleF(pad + cardPad, hy, chip3W, chipH), "CPU %", "hw_cpu", _config.ShowCpu, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleCpu);
        DrawChip(g, new RectangleF(pad + cardPad + chip3W + chipGap, hy, chip3W, chipH), "RAM %", "hw_ram", _config.ShowRam, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleRam);
        DrawChip(g, new RectangleF(pad + cardPad + (chip3W + chipGap) * 2, hy, chip3W, chipH), "GPU %", "hw_gpu", _config.ShowGpu, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleGpu);

        hy += chipH + Sf(10);
        using (var bSec = new SolidBrush(textSecondary))
            g.DrawString("TEMPERATURES", fSection, bSec, new RectangleF(pad + cardPad, hy, Sf(140), Sf(20)), sfLeft);

        ThermalAccessStatus tStatus = _cb.GetThermalStatus();
        (string statusLabel, bool statusClickable, bool statusOk) = tStatus switch
        {
            ThermalAccessStatus.DirectPawnIo => ("✓ Direct Sensors Active", false, true),
            ThermalAccessStatus.ExternalBridge => ("✓ Background Monitor", true, true),
            ThermalAccessStatus.OsThermalZone => ("✓ OS Thermal Sensor", true, true),
            ThermalAccessStatus.NeedsPawnIo => ("Enable Direct Sensors", true, false),
            ThermalAccessStatus.NeedsAdmin => ("Unlock (Admin)", true, false),
            _ => ("Enable Direct Sensors", true, false)
        };
        float statusW = Sf(148);
        var statusRect = new RectangleF(pad + cardPad + contentW - statusW, hy + Sf(1), statusW, Sf(18));
        if (statusClickable)
        {
            DrawChip(g, statusRect, statusLabel, "btn_temp_status", false, accent, onAccent, pillInactive, pillHover, pillBorder, statusOk ? accent : textSecondary, fTiny, sfCenter, () =>
            {
                DismissFlyout();
                _cb.OnTempStatusClick();
            });
        }
        else
        {
            using var bOk = new SolidBrush(accent);
            using var sfRight = new StringFormat(StringFormat.GenericTypographic) { LineAlignment = StringAlignment.Center, Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(statusLabel, fTiny, bOk, statusRect, sfRight);
        }

        hy += Sf(20) + Sf(6);

        float unitW = Sf(58);
        float tChipsW = contentW - unitW - chipGap;
        float tChip4W = (tChipsW - chipGap * 3) / 4f;
        DrawChip(g, new RectangleF(pad + cardPad, hy, tChip4W, chipH), "CPU", "t_cpu", _config.ShowCpuTemp, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleCpuTemp);
        DrawChip(g, new RectangleF(pad + cardPad + (tChip4W + chipGap), hy, tChip4W, chipH), "RAM", "t_ram", _config.ShowRamTemp, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleRamTemp);
        DrawChip(g, new RectangleF(pad + cardPad + (tChip4W + chipGap) * 2, hy, tChip4W, chipH), "GPU", "t_gpu", _config.ShowGpuTemp, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleGpuTemp);
        DrawChip(g, new RectangleF(pad + cardPad + (tChip4W + chipGap) * 3, hy, tChip4W, chipH), "Colors", "t_col", _config.ThermalWarningAccents, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleThermalAccents);

        float ux = pad + cardPad + tChipsW + chipGap;
        DrawSegmentedPair(g, new RectangleF(ux, hy, unitW / 2f, chipH), new RectangleF(ux + unitW / 2f, hy, unitW / 2f, chipH),
            "°C", "°F", "u_c", "u_f", !_config.UseFahrenheit,
            accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter,
            () => _cb.SetUseFahrenheit(false), () => _cb.SetUseFahrenheit(true));

        // --- Card 3: Wireless Device Batteries ---
        var batRect = new RectangleF(pad, yBatteryCard, innerW, batteryCardH);
        FillRoundRect(g, batRect, Sf(8), cardBg, cardBorder);
        float by = yBatteryCard + cardPad;

        StatsPosition? batDock = (_config.BatteryCustomX.HasValue && _config.BatteryCustomY.HasValue) ? null : _config.BatteryPosition;
        DrawHeaderWithDockAndSwitch(g, pad + cardPad, by, contentW, "Device Batteries", "bat", _config.ShowBatteryStats, batDock,
            accent, onAccent, dark, pillInactive, pillHover, pillBorder, textPrimary, fBodyBold, fSmall, sfLeft, sfCenter,
            _cb.ToggleBatteryStats,
            _cb.SetBatteryDock);

        by += Sf(26) + Sf(8);
        DrawChip(g, new RectangleF(pad + cardPad, by, chip3W, chipH), "Headset", "b_hp", _config.ShowBatteryHeadphones, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleBatteryHeadphones);
        DrawChip(g, new RectangleF(pad + cardPad + chip3W + chipGap, by, chip3W, chipH), "Mouse", "b_ms", _config.ShowBatteryMouse, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleBatteryMouse);
        DrawChip(g, new RectangleF(pad + cardPad + (chip3W + chipGap) * 2, by, chip3W, chipH), "Keyboard", "b_kb", _config.ShowBatteryKeyboard, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleBatteryKeyboard);

        by += chipH + Sf(6);
        DrawChip(g, new RectangleF(pad + cardPad, by, chip3W, chipH), "Controller", "b_ctrl", _config.ShowBatteryController, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleBatteryController);
        DrawChip(g, new RectangleF(pad + cardPad + chip3W + chipGap, by, chip3W, chipH), "Other", "b_oth", _config.ShowBatteryOther, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleBatteryOther);
        DrawChip(g, new RectangleF(pad + cardPad + (chip3W + chipGap) * 2, by, chip3W, chipH), "Demo", "b_demo", _config.BatteryPreviewMode, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleBatteryPreview);

        // --- Card 4: Music Player Controls ---
        var mediaRect = new RectangleF(pad, yMediaCard, innerW, mediaCardH);
        FillRoundRect(g, mediaRect, Sf(8), cardBg, cardBorder);
        float my = yMediaCard + cardPad;

        StatsPosition? mediaDock = (_config.MediaCustomX.HasValue && _config.MediaCustomY.HasValue) ? null : _config.MediaPosition;
        DrawHeaderWithDockAndSwitch(g, pad + cardPad, my, contentW, "Media Controls", "med", _config.ShowMediaControls, mediaDock,
            accent, onAccent, dark, pillInactive, pillHover, pillBorder, textPrimary, fBodyBold, fSmall, sfLeft, sfCenter,
            _cb.ToggleMediaControls,
            _cb.SetMediaDock);

        my += Sf(26) + Sf(8);
        float chip2W = (contentW - chipGap) / 2f;
        DrawChip(g, new RectangleF(pad + cardPad, my, chip2W, chipH), "Duration Line", "med_bar", _config.MediaShowDurationBar, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleMediaDurationBar);
        DrawChip(g, new RectangleF(pad + cardPad + chip2W + chipGap, my, chip2W, chipH), "Auto-Hide Idle", "med_hide", _config.MediaAutoHideIdle, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, _cb.ToggleMediaAutoHideIdle);

        // --- Footer Bar (Start with Windows + Auto Update + Updates + Exit) ---
        var footRect = new RectangleF(pad, yFooterCard, innerW, footerH);
        FillRoundRect(g, footRect, Sf(8), cardBg, cardBorder);

        float exitW = Sf(46);
        float updW = Sf(62);
        float autoW = Sf(82);
        float btnGap = Sf(6);

        float exitX = width - pad - cardPad - exitW;
        float updX = exitX - updW - btnGap;
        float autoX = updX - autoW - btnGap;
        float fLeftW = autoX - (pad + cardPad) - Sf(10);

        DrawToggleRow(g, new RectangleF(pad + cardPad, yFooterCard + Sf(6), fLeftW, Sf(30)), "Start with Windows", "tog_startup",
            _cb.IsStartupEnabled(), accent, dark, textPrimary, fSmall, sfLeft, _cb.ToggleStartup);

        DrawChip(g, new RectangleF(autoX, yFooterCard + Sf(7), autoW, Sf(28)), "Auto Update", "btn_auto_upd", _config.AutoCheckUpdates, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter,
            _cb.ToggleAutoUpdate);

        DrawChip(g, new RectangleF(updX, yFooterCard + Sf(7), updW, Sf(28)), "Updates", "btn_upd", false, accent, onAccent, pillInactive, pillHover, pillBorder, textPrimary, fSmall, sfCenter, () =>
        {
            DismissFlyout();
            _cb.OnCheckUpdates();
        });

        DrawChip(g, new RectangleF(exitX, yFooterCard + Sf(7), exitW, Sf(28)), "Exit", "btn_exit", false, accent, onAccent,
            Color.FromArgb(dark ? 190 : 210, 175, 45, 52), Color.FromArgb(240, 200, 50, 58), pillBorder,
            Color.White, fSmall, sfCenter, () =>
            {
                DismissFlyout();
                _cb.OnExitRequested();
            });

        return bmp;
    }

    private void DrawHeaderWithDockAndSwitch(
        Graphics g, float x, float y, float w, string title, string keyPrefix, bool enabled, StatsPosition? dock,
        Color accent, Color onAccent, bool dark, Color pillInactive, Color pillHover, Color pillBorder, Color textPrimary,
        Font fTitle, Font fSmall, StringFormat sfLeft, StringFormat sfCenter,
        Action onToggle, Action<StatsPosition> onDock)
    {
        float swW = Sf(38);
        float dockW = Sf(82);
        float dockX = x + w - swW - Sf(8) - dockW;

        using (var bTitle = new SolidBrush(textPrimary))
            g.DrawString(title, fTitle, bTitle, new RectangleF(x, y, dockX - x - Sf(4), Sf(26)), sfLeft);

        float halfW = dockW / 2f;
        var leftRect = new RectangleF(dockX, y + Sf(2), halfW, Sf(22));
        var rightRect = new RectangleF(dockX + halfW, y + Sf(2), halfW, Sf(22));

        var outer = new RectangleF(leftRect.X, leftRect.Y, dockW, leftRect.Height);
        FillRoundRect(g, outer, Sf(5), pillInactive, pillBorder);

        void DrawHalf(RectangleF hr, string txt, string id, bool active, Action act)
        {
            _targets.Add(new HitTarget(id, hr, act));
            bool hov = _hoveredId == id;
            Color bg = active ? accent : (hov ? pillHover : Color.Transparent);
            if (bg.A > 0)
            {
                var padR = RectangleF.Inflate(hr, -1.5f, -1.5f);
                FillRoundRect(g, padR, Sf(4), bg, Color.Transparent);
            }
            using var bTxt = new SolidBrush(active ? onAccent : textPrimary);
            g.DrawString(txt, fSmall, bTxt, hr, sfCenter);
        }

        DrawHalf(leftRect, "L", $"{keyPrefix}_dock_l", dock == StatsPosition.Left, () => onDock(StatsPosition.Left));
        DrawHalf(rightRect, "R", $"{keyPrefix}_dock_r", dock == StatsPosition.Right, () => onDock(StatsPosition.Right));

        DrawSwitch(g, new RectangleF(x + w - swW, y + Sf(4), swW, Sf(18)), $"{keyPrefix}_sw", enabled, accent, dark, onToggle);
    }

    private void DrawSegmentedPair(
        Graphics g, RectangleF r1, RectangleF r2, string t1, string t2, string id1, string id2, bool firstActive,
        Color accent, Color onAccent, Color pillInactive, Color pillHover, Color pillBorder, Color textPrimary,
        Font font, StringFormat sfCenter, Action onFirst, Action onSecond)
    {
        var outer = new RectangleF(r1.X, r1.Y, r1.Width + r2.Width, r1.Height);
        FillRoundRect(g, outer, Sf(5), pillInactive, pillBorder);

        void DrawHalf(RectangleF hr, string txt, string id, bool active, Action act)
        {
            _targets.Add(new HitTarget(id, hr, act));
            bool hov = _hoveredId == id;
            Color bg = active ? accent : (hov ? pillHover : Color.Transparent);
            if (bg.A > 0)
            {
                var padR = RectangleF.Inflate(hr, -1.5f, -1.5f);
                FillRoundRect(g, padR, Sf(4), bg, Color.Transparent);
            }
            using var bTxt = new SolidBrush(active ? onAccent : textPrimary);
            g.DrawString(txt, font, bTxt, hr, sfCenter);
        }

        DrawHalf(r1, t1, id1, firstActive, onFirst);
        DrawHalf(r2, t2, id2, !firstActive, onSecond);
    }

    private void DrawToggleRow(
        Graphics g, RectangleF r, string label, string id, bool isOn,
        Color accent, bool dark, Color textPrimary, Font font, StringFormat sfLeft, Action onClick)
    {
        float swW = Sf(38);
        float swH = Sf(18);
        using (var bTxt = new SolidBrush(textPrimary))
            g.DrawString(label, font, bTxt, new RectangleF(r.X, r.Y, r.Width - swW - Sf(6), r.Height), sfLeft);
        DrawSwitch(g, new RectangleF(r.Right - swW, r.Y + (r.Height - swH) / 2f, swW, swH), id, isOn, accent, dark, onClick, hitBounds: r);
    }

    private void DrawSwitch(Graphics g, RectangleF swRect, string id, bool isOn, Color accent, bool dark, Action onClick, RectangleF? hitBounds = null)
    {
        _targets.Add(new HitTarget(id, hitBounds ?? swRect, onClick));
        bool hov = _hoveredId == id;
        Color track = isOn
            ? (hov ? ControlPaint.Light(accent, 0.12f) : accent)
            : (dark ? Color.FromArgb(200, 72, 72, 76) : Color.FromArgb(220, 170, 170, 175));
        Color border = isOn ? Color.Transparent : (dark ? Color.FromArgb(140, 150, 150, 155) : Color.FromArgb(140, 110, 110, 115));

        FillRoundRect(g, swRect, swRect.Height / 2f, track, border);

        float thumbD = swRect.Height - Sf(6);
        float thumbX = isOn ? (swRect.Right - thumbD - Sf(3)) : (swRect.X + Sf(3));
        float thumbY = swRect.Y + Sf(3);
        Color thumbColor = isOn ? (dark ? Color.FromArgb(255, 18, 18, 18) : Color.White) : (dark ? Color.FromArgb(255, 220, 220, 224) : Color.White);
        using var bThumb = new SolidBrush(thumbColor);
        g.FillEllipse(bThumb, thumbX, thumbY, thumbD, thumbD);
    }

    private void DrawTileButton(
        Graphics g, RectangleF r, string iconGlyph, string label, string id, bool active,
        Color accent, Color onAccent, Color pillInactive, Color pillHover, Color pillBorder, Color textPrimary,
        Font fIcon, Font fText, Action onClick)
    {
        _targets.Add(new HitTarget(id, r, onClick));
        bool hov = _hoveredId == id;
        bool prs = _pressedId == id;

        Color bg = active
            ? (prs ? ControlPaint.Dark(accent, 0.08f) : (hov ? ControlPaint.Light(accent, 0.1f) : accent))
            : (prs ? pillInactive : (hov ? pillHover : pillInactive));
        FillRoundRect(g, r, Sf(6), bg, active ? Color.Transparent : pillBorder);

        Color fg = active ? onAccent : textPrimary;
        using var bFg = new SolidBrush(fg);
        using var sf = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

        g.DrawString(iconGlyph, fIcon, bFg, new RectangleF(r.X, r.Y + Sf(4), r.Width, Sf(16)), sf);
        g.DrawString(label, fText, bFg, new RectangleF(r.X, r.Y + Sf(20), r.Width, Sf(14)), sf);
    }

    private void DrawChip(
        Graphics g, RectangleF r, string text, string id, bool active,
        Color accent, Color onAccent, Color pillInactive, Color pillHover, Color pillBorder, Color textPrimary,
        Font font, StringFormat sfCenter, Action onClick)
    {
        _targets.Add(new HitTarget(id, r, onClick));
        bool hov = _hoveredId == id;
        bool prs = _pressedId == id;

        Color bg = active
            ? (prs ? ControlPaint.Dark(accent, 0.08f) : (hov ? ControlPaint.Light(accent, 0.1f) : accent))
            : (prs ? pillInactive : (hov ? pillHover : pillInactive));
        FillRoundRect(g, r, Sf(5), bg, active ? Color.Transparent : pillBorder);

        using var bTxt = new SolidBrush(active ? onAccent : textPrimary);
        g.DrawString(text, font, bTxt, r, sfCenter);
    }

    private void DrawIconButton(
        Graphics g, RectangleF r, string glyph, string id,
        Color pillInactive, Color pillHover, Color pillBorder, Color textPrimary,
        Font fIcon, StringFormat sfCenter, Action onClick)
    {
        _targets.Add(new HitTarget(id, r, onClick));
        bool hov = _hoveredId == id;
        FillRoundRect(g, r, Sf(5), hov ? pillHover : pillInactive, pillBorder);
        using var bTxt = new SolidBrush(textPrimary);
        g.DrawString(glyph, fIcon, bTxt, r, sfCenter);
    }

    private static void FillRoundRect(Graphics g, RectangleF rect, float radius, Color fill, Color border)
    {
        using var path = CreateRoundPath(rect, radius);
        using (var b = new SolidBrush(fill))
            g.FillPath(b, path);
        if (border.A > 0)
        {
            using var p = new Pen(border, 1f);
            g.DrawPath(p, path);
        }
    }

    private static GraphicsPath CreateRoundPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Font CreateFont(string preferred, float size, FontStyle style)
    {
        try
        {
            using var ff = new FontFamily(preferred);
            if (string.Equals(ff.Name, preferred, StringComparison.OrdinalIgnoreCase))
                return new Font(preferred, size, style, GraphicsUnit.Point);
        }
        catch { }

        if (preferred.Contains("Icons"))
        {
            try
            {
                using var ff2 = new FontFamily("Segoe MDL2 Assets");
                if (string.Equals(ff2.Name, "Segoe MDL2 Assets", StringComparison.OrdinalIgnoreCase))
                    return new Font("Segoe MDL2 Assets", size, style, GraphicsUnit.Point);
            }
            catch { }
        }
        return new Font("Segoe UI", size, style, GraphicsUnit.Point);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _logoBitmap?.Dispose();
            _logoIcon?.Dispose();
        }
        base.Dispose(disposing);
    }
}
