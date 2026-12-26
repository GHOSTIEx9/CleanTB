using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CleanTB;

public enum MediaPlaybackState
{
    None = 0,
    Playing = 1,
    Paused = 2,
    Stopped = 3
}

public readonly record struct MediaSnapshot(
    bool HasSession,
    MediaPlaybackState State,
    string Title,
    string Artist,
    string SourceApp,
    long PositionTicks,
    long EndTimeTicks,
    long StartTimeTicks,
    long LastUpdatedUtcTicks,
    bool CanPlayPause,
    bool CanPrevious,
    bool CanNext
)
{
    public bool HasDuration => EndTimeTicks > StartTimeTicks && (EndTimeTicks - StartTimeTicks) >= TimeSpan.TicksPerSecond;

    public double ProgressRatio
    {
        get
        {
            if (!HasDuration) return 0.0;
            long total = EndTimeTicks - StartTimeTicks;
            long pos = PositionTicks;
            if (State == MediaPlaybackState.Playing && LastUpdatedUtcTicks > 0)
            {
                long elapsed = Math.Max(0L, DateTime.UtcNow.Ticks - LastUpdatedUtcTicks);
                pos += elapsed;
            }
            long rel = Math.Clamp(pos - StartTimeTicks, 0L, total);
            return (double)rel / total;
        }
    }

    public TimeSpan CurrentPosition
    {
        get
        {
            long pos = PositionTicks;
            if (State == MediaPlaybackState.Playing && LastUpdatedUtcTicks > 0 && HasDuration)
            {
                pos += Math.Max(0L, DateTime.UtcNow.Ticks - LastUpdatedUtcTicks);
                pos = Math.Clamp(pos, StartTimeTicks, EndTimeTicks);
            }
            return TimeSpan.FromTicks(Math.Max(0L, pos - StartTimeTicks));
        }
    }

    public TimeSpan TotalDuration => TimeSpan.FromTicks(Math.Max(0L, EndTimeTicks - StartTimeTicks));
}

/// <summary>
/// Lightweight WinRT SMTC client using combase.dll COM vtables directly (~0 KB binary overhead, no WinRT SDK bloat).
/// Samples playback state, title/artist, timeline progress, and sends Prev / PlayPause / Next commands.
/// </summary>
public sealed unsafe class MediaControlService : IDisposable
{
    private const string RuntimeClass_SessionManager = "Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager";
    private static readonly Guid IID_ISessionManagerStatics = new("2050c4ee-11a0-57de-aed7-c97c70338245");
    private static readonly Guid IID_IAsyncInfo = new("00000036-0000-0000-C000-000000000046");

    private const uint RO_INIT_MULTITHREADED = 1;
    private const int AsyncStatus_Completed = 1;
    private const ushort VK_MEDIA_NEXT_TRACK = 0xB0;
    private const ushort VK_MEDIA_PREV_TRACK = 0xB1;
    private const ushort VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint initType);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string sourceString, uint length, out IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("api-ms-win-core-winrt-string-l1-1-0.dll", ExactSpelling = true)]
    private static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT_PAD mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT_PAD
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    private readonly object _lock = new();
    private readonly System.Threading.Timer _timer;
    private readonly AppConfig _config;
    private IntPtr _sessionManager = IntPtr.Zero;
    private bool _initFailed;
    private bool _disposed;
    private string _cachedTitle = "";
    private string _cachedArtist = "";
    private string _cachedSourceApp = "";
    private long _lastMetadataFetchUtc;
    private int _isPolling;

    public MediaSnapshot Current { get; private set; }
    public event Action<MediaSnapshot>? MediaUpdated;

    public MediaControlService(AppConfig config)
    {
        _config = config;
        _timer = new System.Threading.Timer(OnTick, null, 250, 1000);
    }

    public void TriggerRefresh()
    {
        ThreadPool.QueueUserWorkItem(_ => OnTick(null));
    }

    private void OnTick(object? state)
    {
        if (_disposed || !_config.ShowMediaControls) return;
        if (Interlocked.Exchange(ref _isPolling, 1) != 0) return;

        try
        {
            var snap = PollSnapshot();
            bool changed =
                snap.HasSession != Current.HasSession ||
                snap.State != Current.State ||
                snap.Title != Current.Title ||
                snap.Artist != Current.Artist ||
                snap.SourceApp != Current.SourceApp ||
                snap.EndTimeTicks != Current.EndTimeTicks ||
                snap.PositionTicks != Current.PositionTicks ||
                snap.State == MediaPlaybackState.Playing;

            Current = snap;
            if (changed)
            {
                MediaUpdated?.Invoke(snap);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _isPolling, 0);
        }
    }

    private MediaSnapshot PollSnapshot()
    {
        lock (_lock)
        {
            if (_disposed) return default;
            if (!EnsureSessionManager()) return default;

            IntPtr pSession = IntPtr.Zero;
            IntPtr pPlayInfo = IntPtr.Zero;
            IntPtr pControls = IntPtr.Zero;
            IntPtr pTimeline = IntPtr.Zero;

            try
            {
                IntPtr* mgrVtbl = *(IntPtr**)_sessionManager;
                // IGlobalSystemMediaTransportControlsSessionManager slot 6 = GetCurrentSession
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)mgrVtbl[6])(_sessionManager, &pSession) != 0 ||
                    pSession == IntPtr.Zero)
                {
                    _cachedTitle = "";
                    _cachedArtist = "";
                    _cachedSourceApp = "";
                    return default;
                }

                IntPtr* sesVtbl = *(IntPtr**)pSession;

                // Source app ID (slot 6 = get_SourceAppUserModelId)
                string sourceApp = "";
                IntPtr hSrc = IntPtr.Zero;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sesVtbl[6])(pSession, &hSrc) == 0 && hSrc != IntPtr.Zero)
                {
                    sourceApp = ReadAndFreeHString(hSrc);
                }

                // Playback info (slot 9 = GetPlaybackInfo)
                MediaPlaybackState pbState = MediaPlaybackState.Stopped;
                bool canPlayPause = true, canPrev = true, canNext = true;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sesVtbl[9])(pSession, &pPlayInfo) == 0 && pPlayInfo != IntPtr.Zero)
                {
                    IntPtr* piVtbl = *(IntPtr**)pPlayInfo;
                    // slot 7 = get_PlaybackStatus (0=Closed,1=Opened,2=Changing,3=Stopped,4=Playing,5=Paused)
                    int rawStatus = 0;
                    if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)piVtbl[7])(pPlayInfo, &rawStatus) == 0)
                    {
                        pbState = rawStatus switch
                        {
                            4 => MediaPlaybackState.Playing,
                            5 => MediaPlaybackState.Paused,
                            1 or 2 or 3 => MediaPlaybackState.Stopped,
                            _ => MediaPlaybackState.Stopped
                        };
                    }

                    // slot 6 = get_Controls
                    if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)piVtbl[6])(pPlayInfo, &pControls) == 0 && pControls != IntPtr.Zero)
                    {
                        IntPtr* cVtbl = *(IntPtr**)pControls;
                        byte playEn = 0, pauseEn = 0, nextEn = 0, prevEn = 0, togEn = 0;
                        ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)cVtbl[6])(pControls, &playEn);   // get_IsPlayEnabled
                        ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)cVtbl[7])(pControls, &pauseEn);  // get_IsPauseEnabled
                        ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)cVtbl[12])(pControls, &nextEn);  // get_IsNextEnabled
                        ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)cVtbl[13])(pControls, &prevEn);  // get_IsPreviousEnabled
                        ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)cVtbl[16])(pControls, &togEn);   // get_IsPlayPauseToggleEnabled
                        canPlayPause = playEn != 0 || pauseEn != 0 || togEn != 0;
                        canNext = nextEn != 0;
                        canPrev = prevEn != 0;
                    }
                }

                // Timeline (slot 8 = GetTimelineProperties)
                long startTicks = 0, endTicks = 0, posTicks = 0, lastUpdatedTicks = 0;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sesVtbl[8])(pSession, &pTimeline) == 0 && pTimeline != IntPtr.Zero)
                {
                    IntPtr* tlVtbl = *(IntPtr**)pTimeline;
                    ((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)tlVtbl[6])(pTimeline, &startTicks);       // get_StartTime
                    ((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)tlVtbl[7])(pTimeline, &endTicks);         // get_EndTime
                    ((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)tlVtbl[10])(pTimeline, &posTicks);        // get_Position
                    long winrtFileTime = 0;
                    ((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)tlVtbl[11])(pTimeline, &winrtFileTime);  // get_LastUpdatedTime
                    if (winrtFileTime > 0)
                    {
                        try { lastUpdatedTicks = DateTime.FromFileTimeUtc(winrtFileTime).Ticks; } catch { }
                    }
                }

                // Refresh title/artist at most once every 3s or whenever source app / track state changes
                long nowTicks = DateTime.UtcNow.Ticks;
                bool needMetadata = string.IsNullOrEmpty(_cachedTitle) ||
                                    !string.Equals(_cachedSourceApp, sourceApp, StringComparison.Ordinal) ||
                                    (nowTicks - _lastMetadataFetchUtc) > TimeSpan.TicksPerSecond * 3;
                if (needMetadata)
                {
                    _lastMetadataFetchUtc = nowTicks;
                    _cachedSourceApp = sourceApp;
                    TryFetchMediaTitleArtist(pSession, out string t, out string a);
                    _cachedTitle = t;
                    _cachedArtist = a;
                }

                return new MediaSnapshot(
                    HasSession: true,
                    State: pbState,
                    Title: _cachedTitle,
                    Artist: _cachedArtist,
                    SourceApp: FormatSourceApp(sourceApp),
                    PositionTicks: posTicks,
                    EndTimeTicks: endTicks,
                    StartTimeTicks: startTicks,
                    LastUpdatedUtcTicks: lastUpdatedTicks > 0 ? lastUpdatedTicks : nowTicks,
                    CanPlayPause: canPlayPause,
                    CanPrevious: canPrev,
                    CanNext: canNext
                );
            }
            catch
            {
                ReleaseCom(ref _sessionManager);
                return default;
            }
            finally
            {
                ReleaseCom(ref pTimeline);
                ReleaseCom(ref pControls);
                ReleaseCom(ref pPlayInfo);
                ReleaseCom(ref pSession);
            }
        }
    }

    public void SendPrevious()
    {
        if (!TryInvokeSessionAction(slotIndex: 17)) // TrySkipPreviousAsync
        {
            SendMediaVirtualKey(VK_MEDIA_PREV_TRACK);
        }
        TriggerRefresh();
    }

    public void SendPlayPause()
    {
        if (!TryInvokeSessionAction(slotIndex: 20)) // TryTogglePlayPauseAsync
        {
            SendMediaVirtualKey(VK_MEDIA_PLAY_PAUSE);
        }
        TriggerRefresh();
    }

    public void SendNext()
    {
        if (!TryInvokeSessionAction(slotIndex: 16)) // TrySkipNextAsync
        {
            SendMediaVirtualKey(VK_MEDIA_NEXT_TRACK);
        }
        TriggerRefresh();
    }

    private bool TryInvokeSessionAction(int slotIndex)
    {
        lock (_lock)
        {
            if (_disposed || !EnsureSessionManager()) return false;
            IntPtr pSession = IntPtr.Zero;
            IntPtr pAsyncOp = IntPtr.Zero;
            try
            {
                IntPtr* mgrVtbl = *(IntPtr**)_sessionManager;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)mgrVtbl[6])(_sessionManager, &pSession) != 0 ||
                    pSession == IntPtr.Zero)
                {
                    return false;
                }

                IntPtr* sesVtbl = *(IntPtr**)pSession;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sesVtbl[slotIndex])(pSession, &pAsyncOp) != 0 ||
                    pAsyncOp == IntPtr.Zero)
                {
                    return false;
                }

                WaitAsyncCompleted(pAsyncOp, 400);
                IntPtr* opVtbl = *(IntPtr**)pAsyncOp;
                byte ok = 0;
                ((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)opVtbl[8])(pAsyncOp, &ok);
                _lastMetadataFetchUtc = 0;
                return ok != 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                ReleaseCom(ref pAsyncOp);
                ReleaseCom(ref pSession);
            }
        }
    }

    private static void TryFetchMediaTitleArtist(IntPtr pSession, out string title, out string artist)
    {
        title = "";
        artist = "";
        IntPtr pAsyncOp = IntPtr.Zero;
        IntPtr pProps = IntPtr.Zero;
        try
        {
            IntPtr* sesVtbl = *(IntPtr**)pSession;
            // slot 7 = TryGetMediaPropertiesAsync
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)sesVtbl[7])(pSession, &pAsyncOp) != 0 ||
                pAsyncOp == IntPtr.Zero)
            {
                return;
            }

            if (!WaitAsyncCompleted(pAsyncOp, 400)) return;

            IntPtr* opVtbl = *(IntPtr**)pAsyncOp;
            // IAsyncOperation<T> slot 8 = GetResults
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)opVtbl[8])(pAsyncOp, &pProps) != 0 ||
                pProps == IntPtr.Zero)
            {
                return;
            }

            IntPtr* propVtbl = *(IntPtr**)pProps;
            IntPtr hTitle = IntPtr.Zero, hArtist = IntPtr.Zero;
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)propVtbl[6])(pProps, &hTitle) == 0 && hTitle != IntPtr.Zero)
            {
                title = ReadAndFreeHString(hTitle);
            }
            if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)propVtbl[9])(pProps, &hArtist) == 0 && hArtist != IntPtr.Zero)
            {
                artist = ReadAndFreeHString(hArtist);
            }
        }
        catch { }
        finally
        {
            ReleaseCom(ref pProps);
            ReleaseCom(ref pAsyncOp);
        }
    }

    private bool EnsureSessionManager()
    {
        if (_sessionManager != IntPtr.Zero) return true;
        if (_initFailed) return false;

        try
        {
            RoInitialize(RO_INIT_MULTITHREADED);

            IntPtr hClass = IntPtr.Zero;
            IntPtr pFactory = IntPtr.Zero;
            IntPtr pAsyncOp = IntPtr.Zero;
            try
            {
                if (WindowsCreateString(RuntimeClass_SessionManager, (uint)RuntimeClass_SessionManager.Length, out hClass) != 0)
                {
                    _initFailed = true;
                    return false;
                }

                Guid iidStatics = IID_ISessionManagerStatics;
                if (RoGetActivationFactory(hClass, ref iidStatics, out pFactory) != 0 || pFactory == IntPtr.Zero)
                {
                    _initFailed = true;
                    return false;
                }

                IntPtr* facVtbl = *(IntPtr**)pFactory;
                // slot 6 = RequestAsync
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)facVtbl[6])(pFactory, &pAsyncOp) != 0 ||
                    pAsyncOp == IntPtr.Zero)
                {
                    return false;
                }

                if (!WaitAsyncCompleted(pAsyncOp, 1500)) return false;

                IntPtr* opVtbl = *(IntPtr**)pAsyncOp;
                IntPtr pMgr = IntPtr.Zero;
                if (((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)opVtbl[8])(pAsyncOp, &pMgr) != 0 || pMgr == IntPtr.Zero)
                {
                    return false;
                }

                _sessionManager = pMgr;
                return true;
            }
            finally
            {
                ReleaseCom(ref pAsyncOp);
                ReleaseCom(ref pFactory);
                if (hClass != IntPtr.Zero) WindowsDeleteString(hClass);
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitAsyncCompleted(IntPtr pAsyncOp, int timeoutMs)
    {
        IntPtr pInfo = IntPtr.Zero;
        try
        {
            Guid iidInfo = IID_IAsyncInfo;
            IntPtr* opVtbl = *(IntPtr**)pAsyncOp;
            if (((delegate* unmanaged[Stdcall]<IntPtr, ref Guid, IntPtr*, int>)opVtbl[0])(pAsyncOp, ref iidInfo, &pInfo) != 0 ||
                pInfo == IntPtr.Zero)
            {
                return false;
            }

            IntPtr* infoVtbl = *(IntPtr**)pInfo;
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                int status = 0;
                // IAsyncInfo slot 7 = get_Status
                if (((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)infoVtbl[7])(pInfo, &status) != 0) return false;
                if (status == AsyncStatus_Completed) return true;
                if (status > AsyncStatus_Completed) return false;
                Thread.Sleep(1);
            }
            return false;
        }
        finally
        {
            ReleaseCom(ref pInfo);
        }
    }

    private static string ReadAndFreeHString(IntPtr hstr)
    {
        if (hstr == IntPtr.Zero) return "";
        try
        {
            IntPtr buf = WindowsGetStringRawBuffer(hstr, out uint len);
            return buf != IntPtr.Zero && len > 0 ? Marshal.PtrToStringUni(buf, (int)len) : "";
        }
        finally
        {
            WindowsDeleteString(hstr);
        }
    }

    private static string FormatSourceApp(string aumid)
    {
        if (string.IsNullOrWhiteSpace(aumid)) return "";
        int bang = aumid.IndexOf('!');
        string clean = bang >= 0 ? aumid[..bang] : aumid;
        if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        int dot = clean.LastIndexOf('.');
        if (dot >= 0 && dot + 1 < clean.Length) clean = clean[(dot + 1)..];
        return clean;
    }

    private static void SendMediaVirtualKey(ushort vk)
    {
        var inputs = new INPUT[2];
        inputs[0].type = 1; // INPUT_KEYBOARD
        inputs[0].u.ki.wVk = vk;
        inputs[1].type = 1;
        inputs[1].u.ki.wVk = vk;
        inputs[1].u.ki.dwFlags = KEYEVENTF_KEYUP;
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        IntPtr* vtbl = *(IntPtr**)ptr;
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)vtbl[2])(ptr);
        ptr = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        lock (_lock)
        {
            ReleaseCom(ref _sessionManager);
        }
    }
}
