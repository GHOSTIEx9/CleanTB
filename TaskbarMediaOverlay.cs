using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CleanTB;

/// <summary>
/// Transparent taskbar media controls widget: Previous / Play-Pause / Next buttons + sleek 2px duration progress line.
/// Skips redundant GDI+ redraws when state/position/progress pixels are unchanged.
/// </summary>
public sealed class TaskbarMediaOverlay : Form
{
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_HIDE = 0;

    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_EXCLUDED_FROM_PEEK = 12;
    private const int DWMWA_DISALLOW_PEEK = 11;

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
    private struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hObject);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private readonly AppConfig _config;
    private readonly MediaControlService _mediaService;
    private readonly FullscreenWatcher _fullscreenWatcher;
    private readonly Action<Point> _onOpenMenu;
    private readonly ToolTip _toolTip;
    private TaskbarStatsOverlay? _statsOverlay;
    private TaskbarBatteryOverlay? _batteryOverlay;

    private float _dpiScale = 1.0f;
    private Font _fontGlyph;
    private readonly StringFormat _sfCenter = new(StringFormat.GenericTypographic)
    {
        Alignment = StringAlignment.Center,
        LineAlignment = StringAlignment.Center,
        FormatFlags = StringFormatFlags.NoWrap
    };

    private Bitmap? _cachedBmp;
    private Graphics? _cachedG;
    private string _lastRenderKey = "";
    private string _lastTooltipText = "";

    private RectangleF _prevRect;
    private RectangleF _playRect;
    private RectangleF _nextRect;
    private int _hoverBtn = -1; // 0=prev, 1=play, 2=next

    private bool _isDragging;
    private bool _didMoveDuringDrag;
    private Point _dragStartCursor;
    private Point _dragStartForm;
    private bool _isHiddenByFullscreen;

    public bool IsOverlayVisible => Visible && !_isHiddenByFullscreen;
    public event Action? LayoutChanged;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override bool ShowWithoutActivation => true;

    public TaskbarMediaOverlay(
        AppConfig config,
        MediaControlService mediaService,
        FullscreenWatcher fullscreenWatcher,
        Action<Point> onOpenMenu)
    {
        _config = config;
        _mediaService = mediaService;
        _fullscreenWatcher = fullscreenWatcher;
        _onOpenMenu = onOpenMenu;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;

        _toolTip = new ToolTip
        {
            AutoPopDelay = 5000,
            InitialDelay = 450,
            ReshowDelay = 200,
            ShowAlways = true
        };

        _fontGlyph = CreateGlyphFont(10.0f);
        RecomputeDpiAndSize();

        _ = Handle;

        _fullscreenWatcher.StateChanged += _ => CheckVisibilityAndRender();
        _fullscreenWatcher.ForegroundChanged += () => CheckVisibilityAndRender();
        _mediaService.MediaUpdated += _ =>
        {
            if (IsHandleCreated && !IsDisposed)
            {
                try { BeginInvoke(new Action(CheckVisibilityAndRender)); } catch { }
            }
        };

        MouseDown += OnMouseDown;
        MouseMove += OnMouseMove;
        MouseUp += OnMouseUp;
        MouseLeave += (s, e) =>
        {
            if (_hoverBtn != -1)
            {
                _hoverBtn = -1;
                RenderLayeredWindow();
            }
        };
    }

    public void SetPeerOverlays(TaskbarStatsOverlay stats, TaskbarBatteryOverlay battery)
    {
        _statsOverlay = stats;
        _batteryOverlay = battery;
    }

    private static Font CreateGlyphFont(float size)
    {
        foreach (var fam in new[] { "Segoe Fluent Icons", "Segoe MDL2 Assets" })
        {
            try
            {
                using var test = new FontFamily(fam);
                if (string.Equals(test.Name, fam, StringComparison.OrdinalIgnoreCase))
                    return new Font(fam, size, FontStyle.Regular, GraphicsUnit.Point);
            }
            catch { }
        }
        return new Font("Segoe UI Symbol", size, FontStyle.Regular, GraphicsUnit.Point);
    }

    private void RecomputeDpiAndSize()
    {
        uint dpi = 96;
        if (IsHandleCreated)
        {
            try { dpi = GetDpiForWindow(Handle); } catch { }
        }
        if (dpi == 0) dpi = 96;
        _dpiScale = Math.Max(0.5f, dpi / 96.0f);

        _fontGlyph?.Dispose();
        _fontGlyph = CreateGlyphFont(9.5f);

        float padX = 4f * _dpiScale;
        float btnW = 24f * _dpiScale;
        float btnGap = 2f * _dpiScale;
        float totalW = padX * 2 + btnW * 3 + btnGap * 2;
        int targetW = (int)Math.Ceiling(totalW);
        int targetH = Math.Max(26, (int)Math.Round(28f * _dpiScale));

        _prevRect = new RectangleF(padX, 2f * _dpiScale, btnW, targetH - 6f * _dpiScale);
        _playRect = new RectangleF(padX + btnW + btnGap, 2f * _dpiScale, btnW, targetH - 6f * _dpiScale);
        _nextRect = new RectangleF(padX + (btnW + btnGap) * 2, 2f * _dpiScale, btnW, targetH - 6f * _dpiScale);

        Size = new Size(targetW, targetH);
        _lastRenderKey = "";
    }

    private void ApplyDwmAttributes()
    {
        try
        {
            int disableTrans = 1;
            DwmSetWindowAttribute(Handle, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTrans, sizeof(int));
            int excludePeek = 1;
            DwmSetWindowAttribute(Handle, DWMWA_EXCLUDED_FROM_PEEK, ref excludePeek, sizeof(int));
            int disallowPeek = 1;
            DwmSetWindowAttribute(Handle, DWMWA_DISALLOW_PEEK, ref disallowPeek, sizeof(int));
        }
        catch { }
    }

    public void CheckVisibilityAndRender()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(CheckVisibilityAndRender)); } catch { }
            return;
        }

        if (!IsHandleCreated) _ = Handle;

        var snap = _mediaService.Current;
        bool shouldShow = _config.ShowMediaControls && (!_config.MediaAutoHideIdle || snap.HasSession);
        bool wasVisible = IsOverlayVisible;

        if (!shouldShow)
        {
            if (Visible) ShowWindow(Handle, SW_HIDE);
            _isHiddenByFullscreen = false;
            if (wasVisible) LayoutChanged?.Invoke();
            return;
        }

        if (_fullscreenWatcher.IsFullscreenActive)
        {
            if (Visible)
            {
                _isHiddenByFullscreen = true;
                ShowWindow(Handle, SW_HIDE);
            }
            return;
        }

        IntPtr hTray = FindWindow("Shell_TrayWnd", null);
        if (hTray != IntPtr.Zero && GetWindowRect(hTray, out RECT trayRect))
        {
            if (trayRect.Height <= 4)
            {
                if (Visible) ShowWindow(Handle, SW_HIDE);
                return;
            }
            IntPtr hMon = MonitorFromWindow(hTray, MONITOR_DEFAULTTONEAREST);
            MONITORINFO mi = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(hMon, ref mi) &&
                (trayRect.Top >= mi.rcMonitor.Bottom - 4 || trayRect.Bottom <= mi.rcMonitor.Top + 4))
            {
                if (Visible) ShowWindow(Handle, SW_HIDE);
                return;
            }
        }

        if (_isHiddenByFullscreen || !Visible)
        {
            _isHiddenByFullscreen = false;
            ShowWindow(Handle, SW_SHOWNOACTIVATE);
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            ApplyDwmAttributes();
            UpdateDockPosition(force: true);
            if (!wasVisible) LayoutChanged?.Invoke();
        }
        else
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            UpdateDockPosition();
        }

        RenderLayeredWindow();
    }

    public void UpdateDockPosition(bool force = false)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => UpdateDockPosition(force))); } catch { }
            return;
        }
        if (_isDragging && !force) return;

        if (_config.MediaCustomX.HasValue && _config.MediaCustomY.HasValue)
        {
            Point pt = new(_config.MediaCustomX.Value, _config.MediaCustomY.Value);
            foreach (var screen in Screen.AllScreens)
            {
                if (screen.Bounds.Contains(pt))
                {
                    if (Location != pt) Location = pt;
                    return;
                }
            }
            _config.MediaCustomX = null;
            _config.MediaCustomY = null;
            _config.Save();
        }

        IntPtr hTray = FindWindow("Shell_TrayWnd", null);
        if (hTray == IntPtr.Zero || !GetWindowRect(hTray, out RECT trayRect)) return;

        int calcH = Math.Min(Math.Max(trayRect.Height - 4, 20), Math.Max(26, (int)Math.Round(28f * _dpiScale)));
        if (Height != calcH)
        {
            Height = calcH;
            _prevRect = new RectangleF(_prevRect.X, 1f * _dpiScale, _prevRect.Width, calcH - 5f * _dpiScale);
            _playRect = new RectangleF(_playRect.X, 1f * _dpiScale, _playRect.Width, calcH - 5f * _dpiScale);
            _nextRect = new RectangleF(_nextRect.X, 1f * _dpiScale, _nextRect.Width, calcH - 5f * _dpiScale);
            _lastRenderKey = "";
        }

        int gap = (int)Math.Round(8f * _dpiScale);
        int targetX;
        int targetY = trayRect.Top + (trayRect.Height - Height) / 2;

        if (_config.MediaPosition == StatsPosition.Left)
        {
            int anchorRight = 0;
            if (_statsOverlay != null && _statsOverlay.IsOverlayVisible && _config.StatsPosition == StatsPosition.Left && !_config.StatsCustomX.HasValue)
            {
                anchorRight = Math.Max(anchorRight, _statsOverlay.Location.X + _statsOverlay.Width + gap);
            }
            if (_batteryOverlay != null && _batteryOverlay.IsOverlayVisible && _config.BatteryPosition == StatsPosition.Left && !_config.BatteryCustomX.HasValue)
            {
                anchorRight = Math.Max(anchorRight, _batteryOverlay.Location.X + _batteryOverlay.Width + gap);
            }
            targetX = anchorRight > 0
                ? anchorRight
                : TaskbarLayoutHelper.GetLeftDockX(hTray, trayRect.Left, trayRect.Right, Width, _dpiScale, force);
        }
        else
        {
            IntPtr hNotify = FindWindowEx(hTray, IntPtr.Zero, "TrayNotifyWnd", null);
            int rightEdge = (hNotify != IntPtr.Zero && GetWindowRect(hNotify, out RECT nr))
                ? nr.Left - (int)Math.Round(12f * _dpiScale)
                : trayRect.Right - (int)Math.Round(140f * _dpiScale);

            if (_batteryOverlay != null && _batteryOverlay.IsOverlayVisible && _config.BatteryPosition == StatsPosition.Right && !_config.BatteryCustomX.HasValue)
            {
                rightEdge = Math.Min(rightEdge, _batteryOverlay.Location.X - gap);
            }
            if (_statsOverlay != null && _statsOverlay.IsOverlayVisible && _config.StatsPosition == StatsPosition.Right && !_config.StatsCustomX.HasValue)
            {
                rightEdge = Math.Min(rightEdge, _statsOverlay.Location.X - gap);
            }
            targetX = rightEdge - Width;
        }

        if (Location.X != targetX || Location.Y != targetY)
        {
            Location = new Point(targetX, targetY);
            _lastRenderKey = "";
        }
    }

    public void SetDockPosition(StatsPosition side)
    {
        _config.MediaPosition = side;
        _config.MediaCustomX = null;
        _config.MediaCustomY = null;
        _config.Save();
        UpdateDockPosition(force: true);
        CheckVisibilityAndRender();
    }

    public void BringToTopMost()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (IsOverlayVisible)
        {
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
            ApplyDwmAttributes();
        }
    }

    public void RenderLayeredWindow()
    {
        if (!IsHandleCreated || IsDisposed || _isHiddenByFullscreen) return;

        var snap = _mediaService.Current;
        bool isPlaying = snap.HasSession && snap.State == MediaPlaybackState.Playing;
        bool showBar = _config.MediaShowDurationBar && snap.HasSession && snap.HasDuration;

        float trackX = 6f * _dpiScale;
        float trackW = Math.Max(8f, Width - trackX * 2f);
        int fillPx = showBar ? Math.Clamp((int)Math.Round(trackW * snap.ProgressRatio), 1, (int)trackW) : 0;

        UpdateTooltipText(snap);

        string renderKey = $"{Width}x{Height}|{Location.X},{Location.Y}|{(isPlaying ? 1 : 0)}|{(snap.HasSession ? 1 : 0)}|{_hoverBtn}|{(showBar ? 1 : 0)}|{fillPx}";
        if (renderKey == _lastRenderKey) return;
        _lastRenderKey = renderKey;

        try
        {
            if (_cachedBmp == null || _cachedBmp.Width != Width || _cachedBmp.Height != Height)
            {
                _cachedG?.Dispose();
                _cachedBmp?.Dispose();
                _cachedBmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
                _cachedG = Graphics.FromImage(_cachedBmp);
                _cachedG.SmoothingMode = SmoothingMode.AntiAlias;
                _cachedG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            }

            var g = _cachedG!;
            g.Clear(Color.Transparent);

            Color fgActive = Color.FromArgb(255, 255, 255, 255);
            Color fgMuted = Color.FromArgb(180, 225, 228, 234);
            Color fgShadow = Color.FromArgb(135, 0, 0, 0);
            Color hoverFill = Color.FromArgb(52, 255, 255, 255);
            Color accent = ReadWindowsAccentColor();

            void DrawBtn(RectangleF r, string glyph, int idx, bool enabled)
            {
                if (_hoverBtn == idx)
                {
                    using var bHov = new SolidBrush(hoverFill);
                    g.FillRoundedRectangle(bHov, r.X, r.Y, r.Width, r.Height, 4f * _dpiScale, 4f * _dpiScale);
                }
                Color c = !enabled && snap.HasSession ? fgMuted : fgActive;
                var shRect = new RectangleF(r.X + 1f, r.Y + 1f, r.Width, r.Height);
                using var bSh = new SolidBrush(fgShadow);
                using var bFg = new SolidBrush(c);
                g.DrawString(glyph, _fontGlyph, bSh, shRect, _sfCenter);
                g.DrawString(glyph, _fontGlyph, bFg, r, _sfCenter);
            }

            DrawBtn(_prevRect, "\uE892", 0, !snap.HasSession || snap.CanPrevious);
            DrawBtn(_playRect, isPlaying ? "\uE769" : "\uE768", 1, !snap.HasSession || snap.CanPlayPause);
            DrawBtn(_nextRect, "\uE893", 2, !snap.HasSession || snap.CanNext);

            if (showBar)
            {
                float barH = Math.Max(2f, 2f * _dpiScale);
                float barY = Height - barH - 1f;
                using var bTrack = new SolidBrush(Color.FromArgb(72, 255, 255, 255));
                using var bFill = new SolidBrush(accent);
                g.FillRectangle(bTrack, trackX, barY, trackW, barH);
                g.FillRectangle(bFill, trackX, barY, fillPx, barH);
            }

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = _cachedBmp.GetHbitmap(Color.FromArgb(0));
            IntPtr oldBitmap = SelectObject(memDc, hBitmap);
            try
            {
                POINT ptSrc = new(0, 0);
                SIZE size = new(Width, Height);
                POINT ptDst = new(Location.X, Location.Y);
                BLENDFUNCTION blend = new()
                {
                    BlendOp = AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = AC_SRC_ALPHA
                };
                UpdateLayeredWindow(Handle, screenDc, ref ptDst, ref size, memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
            finally
            {
                SelectObject(memDc, oldBitmap);
                DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
        catch { }
    }

    private void UpdateTooltipText(MediaSnapshot snap)
    {
        string tip;
        if (!snap.HasSession)
        {
            tip = "No active media player • Click ▶ to toggle system playback";
        }
        else
        {
            string main = string.IsNullOrWhiteSpace(snap.Title)
                ? (string.IsNullOrWhiteSpace(snap.SourceApp) ? "Media Playing" : snap.SourceApp)
                : (string.IsNullOrWhiteSpace(snap.Artist) ? snap.Title : $"{snap.Title} — {snap.Artist}");
            if (snap.HasDuration)
            {
                tip = $"{main}\n{FormatTime(snap.CurrentPosition)} / {FormatTime(snap.TotalDuration)}";
            }
            else
            {
                tip = main;
            }
        }

        if (tip != _lastTooltipText)
        {
            _lastTooltipText = tip;
            _toolTip.SetToolTip(this, tip);
        }
    }

    private static string FormatTime(TimeSpan ts)
    {
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }

    private static Color ReadWindowsAccentColor()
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
                float lum = (0.299f * r + 0.587f * g + 0.114f * b) / 255f;
                if (lum < 0.35f) return Color.FromArgb(255, 96, 205, 255);
                return Color.FromArgb(255, r, g, b);
            }
        }
        catch { }
        return Color.FromArgb(255, 96, 205, 255);
    }

    private int HitButton(Point pt)
    {
        if (_prevRect.Contains(pt)) return 0;
        if (_playRect.Contains(pt)) return 1;
        if (_nextRect.Contains(pt)) return 2;
        return -1;
    }

    private void OnMouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            _onOpenMenu(Cursor.Position);
            return;
        }
        if (e.Button == MouseButtons.Left)
        {
            _isDragging = true;
            _didMoveDuringDrag = false;
            _dragStartCursor = Cursor.Position;
            _dragStartForm = Location;
        }
    }

    private void OnMouseMove(object? sender, MouseEventArgs e)
    {
        if (_isDragging)
        {
            Point diff = Point.Subtract(Cursor.Position, new Size(_dragStartCursor));
            if (Math.Abs(diff.X) > 4 || Math.Abs(diff.Y) > 4)
            {
                _didMoveDuringDrag = true;
                Location = Point.Add(_dragStartForm, new Size(diff));
                RenderLayeredWindow();
            }
            return;
        }

        int hit = HitButton(e.Location);
        if (hit != _hoverBtn)
        {
            _hoverBtn = hit;
            RenderLayeredWindow();
        }
    }

    private void OnMouseUp(object? sender, MouseEventArgs e)
    {
        if (_isDragging)
        {
            _isDragging = false;
            if (_didMoveDuringDrag)
            {
                _config.MediaCustomX = Location.X;
                _config.MediaCustomY = Location.Y;
                _config.Save();
                RenderLayeredWindow();
                return;
            }
        }

        if (e.Button == MouseButtons.Left)
        {
            switch (HitButton(e.Location))
            {
                case 0: _mediaService.SendPrevious(); break;
                case 1: _mediaService.SendPlayPause(); break;
                case 2: _mediaService.SendNext(); break;
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fontGlyph?.Dispose();
            _sfCenter?.Dispose();
            _toolTip?.Dispose();
            _cachedG?.Dispose();
            _cachedBmp?.Dispose();
        }
        base.Dispose(disposing);
    }
}
