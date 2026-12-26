using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;

namespace CleanTB;

public readonly record struct HardwareStats(
    int CpuPercent,
    int RamPercent,
    double RamUsedGB,
    double RamTotalGB,
    long DownloadSpeedBps,
    long UploadSpeedBps,
    int GpuPercent,
    int? CpuTempC,
    int? RamTempC,
    int? GpuTempC
);

public class HardwareMonitor : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(
        out System.Runtime.InteropServices.ComTypes.FILETIME idleTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME kernelTime,
        out System.Runtime.InteropServices.ComTypes.FILETIME userTime
    );

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    // --- Native GetIfTable2 (zero-allocation Task Manager matched NIC throughput) ---
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MIB_IF_ROW2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        public string Alias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 257)]
        public string Description;
        public uint PhysicalAddressLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] PhysicalAddress;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] PermanentPhysicalAddress;
        public uint Mtu;
        public uint Type;
        public uint TunnelType;
        public uint MediaType;
        public uint PhysicalMediumType;
        public uint AccessType;
        public uint DirectionType;
        public byte Flags; // bit0=HardwareInterface, bit1=FilterInterface, bit2=ConnectorPresent
        public uint OperStatus;
        public uint AdminStatus;
        public uint MediaConnectState;
        public Guid NetworkGuid;
        public uint ConnectionType;
        public ulong TransmitLinkSpeed;
        public ulong ReceiveLinkSpeed;
        public ulong InOctets;
        public ulong InUcastPkts;
        public ulong InNUcastPkts;
        public ulong InDiscards;
        public ulong InErrors;
        public ulong InUnknownProtos;
        public ulong InUcastOctets;
        public ulong InMulticastOctets;
        public ulong InBroadcastOctets;
        public ulong OutOctets;
        public ulong OutUcastPkts;
        public ulong OutNUcastPkts;
        public ulong OutDiscards;
        public ulong OutErrors;
        public ulong OutUcastOctets;
        public ulong OutMulticastOctets;
        public ulong OutBroadcastOctets;
        public ulong OutQLen;
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetIfTable2(out IntPtr Table);

    [DllImport("iphlpapi.dll")]
    private static extern void FreeMibTable(IntPtr Memory);

    // --- Native PDH for Task Manager synced CPU % & GPU % ---
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhGetFormattedCounterValue(
        IntPtr hCounter,
        uint dwFormat,
        out uint lpdwType,
        out PDH_FMT_COUNTERVALUE_DOUBLE pValue
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_DOUBLE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_DOUBLE
    {
        public IntPtr szName;
        public PDH_FMT_COUNTERVALUE_DOUBLE TaggedValue;
    }

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArrayW(
        IntPtr hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        IntPtr lpItemBuffer
    );

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhCloseQuery(IntPtr hQuery);

    private static ulong FileTimeToUInt64(System.Runtime.InteropServices.ComTypes.FILETIME ft)
    {
        return ((ulong)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;
    }

    private readonly System.Threading.Timer _timer;
    private readonly AppConfig _config;
    private readonly MEMORYSTATUSEX _memStatus = new();

    private ulong _prevIdleTime;
    private ulong _prevKernelTime;
    private ulong _prevUserTime;

    // Native CPU measurement: Windows 11 24H2 KB5058411+ / 25H2 / 26H2 Task Manager uses % Processor Time (GetSystemTimes),
    // while Windows 10 and pre-24H2 Win11 Task Manager Performance tab uses % Processor Utility.
    private readonly bool _useProcessorUtility;
    private IntPtr _hCpuQuery = IntPtr.Zero;
    private IntPtr _hCpuCounter = IntPtr.Zero;
    private bool _cpuPdhInitialized = false;

    // High-precision per-interface LUID tracking
    private long _prevNetTimestamp;
    private readonly Dictionary<ulong, (ulong rx, ulong tx)> _prevNicOctets = new();
    private readonly Dictionary<ulong, (ulong rx, ulong tx)> _currNicOctets = new();
    private bool _isFirstNetSample = true;
    private int _tickCount = 0;

    // Native PDH GPU query handles across all GPU engines (3D, Copy, VideoDecode, Compute, etc.)
    private IntPtr _hGpuQuery = IntPtr.Zero;
    private IntPtr _hGpuCounter = IntPtr.Zero;
    private bool _gpuInitialized = false;
    private IntPtr _gpuPdhBuffer = IntPtr.Zero;
    private uint _gpuPdhBufferSize = 0;
    private readonly Dictionary<string, double> _gpuEngineTotals = new(StringComparer.OrdinalIgnoreCase);

    // Temperature telemetry monitor (Only active when user enables temperature toggles)
    private readonly ThermalMonitor _thermalMonitor = new();
    private int _isSampling;
    private bool _tempsWereEnabled;

    public HardwareStats CurrentStats { get; private set; }
    public ThermalAccessStatus ThermalStatus => _thermalMonitor.Status;
    public event Action<HardwareStats>? StatsUpdated;

    public void ResetRamSensorProbe() => _thermalMonitor.ResetRamSensorProbe();
    public void ResetAllSensorProbes() => _thermalMonitor.ResetAllSensorProbes();

    public void TriggerRefresh()
    {
        try
        {
            _timer.Change(0, 1000);
        }
        catch { }
    }

    public HardwareMonitor(AppConfig config)
    {
        _config = config;

        // Initialize GetSystemTimes baseline
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _prevIdleTime = FileTimeToUInt64(idle);
            _prevKernelTime = FileTimeToUInt64(kernel);
            _prevUserTime = FileTimeToUInt64(user);
        }

        // Match the exact CPU formula Task Manager uses on this Windows build
        _useProcessorUtility = ShouldUseLegacyProcessorUtility();
        if (_useProcessorUtility)
        {
            InitializeCpuPdh();
        }

        // Initialize Network baseline
        SampleNetworkOctets(_prevNicOctets);
        _prevNetTimestamp = Stopwatch.GetTimestamp();

        // Poll every 1000ms
        _timer = new System.Threading.Timer(OnTick, null, 500, 1000);
    }

    private static bool ShouldUseLegacyProcessorUtility()
    {
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false);
            if (key != null)
            {
                string? buildStr = key.GetValue("CurrentBuild") as string ?? key.GetValue("CurrentBuildNumber") as string;
                if (int.TryParse(buildStr, out int build))
                {
                    if (build > 26100) return false; // Win11 25H2 / 26H2+ uses % Processor Time across all Task Manager tabs
                    if (build == 26100)
                    {
                        int ubr = key.GetValue("UBR") is int u ? u : 0;
                        if (ubr >= 4061) return false; // Win11 24H2 KB5058411+
                    }
                    return true;
                }
            }
        }
        catch { }

        return Environment.OSVersion.Version.Build < 26100;
    }

    private void InitializeCpuPdh()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out _hCpuQuery) == 0)
            {
                if (PdhAddEnglishCounterW(_hCpuQuery, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _hCpuCounter) == 0)
                {
                    PdhCollectQueryData(_hCpuQuery);
                    _cpuPdhInitialized = true;
                }
                else
                {
                    PdhCloseQuery(_hCpuQuery);
                    _hCpuQuery = IntPtr.Zero;
                }
            }
        }
        catch
        {
            _cpuPdhInitialized = false;
        }
    }

    private void OnTick(object? state)
    {
        if (Interlocked.Exchange(ref _isSampling, 1) != 0) return;

        try
        {
            _tickCount++;

            // 1. CPU Measurement (skip when CPU % is disabled)
            bool wantCpuPct = _config.ShowHardwareStats && _config.ShowCpu;
            int cpuPercent = wantCpuPct ? SampleCpuUsage() : 0;

            // 2. RAM Measurement (skip when RAM % is disabled)
            int ramPercent = 0;
            double ramUsedGB = 0;
            double ramTotalGB = 0;
            if (_config.ShowHardwareStats && _config.ShowRam &&
                GlobalMemoryStatusEx(_memStatus) && _memStatus.ullTotalPhys > 0)
            {
                ulong usedPhys = _memStatus.ullTotalPhys - _memStatus.ullAvailPhys;
                ramPercent = (int)Math.Clamp(Math.Round((double)usedPhys * 100.0 / _memStatus.ullTotalPhys), 0, 100);
                ramTotalGB = _memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                ramUsedGB = usedPhys / (1024.0 * 1024.0 * 1024.0);
            }

            // 3. Network Speed Measurement (skip GetIfTable2 completely when DL & UL are both disabled)
            long downloadSpeedBps = 0;
            long uploadSpeedBps = 0;
            if (_config.ShowHardwareStats && (_config.ShowDownloadSpeed || _config.ShowUploadSpeed))
            {
                long nowTs = Stopwatch.GetTimestamp();
                double elapsedSeconds = (nowTs - _prevNetTimestamp) / (double)Stopwatch.Frequency;
                if (elapsedSeconds < 0.2) elapsedSeconds = 1.0;

                _currNicOctets.Clear();
                SampleNetworkOctets(_currNicOctets);

                if (!_isFirstNetSample)
                {
                    ulong downDelta = 0;
                    ulong upDelta = 0;
                    foreach (var kv in _currNicOctets)
                    {
                        if (_prevNicOctets.TryGetValue(kv.Key, out var prev))
                        {
                            if (kv.Value.rx >= prev.rx) downDelta += kv.Value.rx - prev.rx;
                            if (kv.Value.tx >= prev.tx) upDelta += kv.Value.tx - prev.tx;
                        }
                    }

                    downloadSpeedBps = (long)(downDelta / elapsedSeconds);
                    uploadSpeedBps = (long)(upDelta / elapsedSeconds);
                }
                else
                {
                    _isFirstNetSample = false;
                }

                _prevNicOctets.Clear();
                foreach (var kv in _currNicOctets)
                {
                    _prevNicOctets[kv.Key] = kv.Value;
                }
                _prevNetTimestamp = nowTs;
            }
            else
            {
                _isFirstNetSample = true;
            }

            // 4. GPU Measurement (Task Manager synced all-engine max per GPU via native PDH)
            int gpuPercent = 0;
            if (_config.ShowHardwareStats && _config.ShowGpu)
            {
                gpuPercent = SampleGpuUsageNative();
            }

            // 5. Temperatures Measurement (Only initialized & polled when user enables temp toggles)
            bool wantCpuTemp = _config.ShowHardwareStats && _config.ShowCpu && _config.ShowCpuTemp;
            bool wantRamTemp = _config.ShowHardwareStats && _config.ShowRam && _config.ShowRamTemp;
            bool wantGpuTemp = _config.ShowHardwareStats && _config.ShowGpu && _config.ShowGpuTemp;
            bool anyTempWanted = wantCpuTemp || wantRamTemp || wantGpuTemp;

            int? cpuTempC = null, ramTempC = null, gpuTempC = null;
            if (anyTempWanted)
            {
                _tempsWereEnabled = true;
                (cpuTempC, ramTempC, gpuTempC) = _thermalMonitor.SampleTemperatures(wantCpuTemp, wantRamTemp, wantGpuTemp);
            }
            else if (_tempsWereEnabled)
            {
                _tempsWereEnabled = false;
                _thermalMonitor.ShutdownAll();
                try
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                    EmptyWorkingSet(GetCurrentProcess());
                }
                catch { }
            }

            CurrentStats = new HardwareStats(
                cpuPercent,
                ramPercent,
                Math.Round(ramUsedGB, 1),
                Math.Round(ramTotalGB, 1),
                downloadSpeedBps,
                uploadSpeedBps,
                gpuPercent,
                cpuTempC,
                ramTempC,
                gpuTempC
            );

            StatsUpdated?.Invoke(CurrentStats);

            // 6. Periodic Working Set & Memory Trimmer (Early at tick 2, post-update at tick 8, then every 10s)
            if (_tickCount == 2 || _tickCount == 8 || _tickCount % 10 == 0)
            {
                try
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                    EmptyWorkingSet(GetCurrentProcess());
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _isSampling, 0);
        }
    }

    private int SampleCpuUsage()
    {
        if (_useProcessorUtility && _cpuPdhInitialized && _hCpuQuery != IntPtr.Zero && _hCpuCounter != IntPtr.Zero)
        {
            try
            {
                if (PdhCollectQueryData(_hCpuQuery) == 0 &&
                    PdhGetFormattedCounterValue(_hCpuCounter, PDH_FMT_DOUBLE, out _, out var val) == 0 &&
                    val.CStatus == 0)
                {
                    // Update GetSystemTimes baseline in background cleanly
                    if (GetSystemTimes(out var i2, out var k2, out var u2))
                    {
                        _prevIdleTime = FileTimeToUInt64(i2);
                        _prevKernelTime = FileTimeToUInt64(k2);
                        _prevUserTime = FileTimeToUInt64(u2);
                    }
                    return (int)Math.Clamp(Math.Round(val.doubleValue), 0, 100);
                }
            }
            catch { }
        }

        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            ulong currentIdle = FileTimeToUInt64(idle);
            ulong currentKernel = FileTimeToUInt64(kernel);
            ulong currentUser = FileTimeToUInt64(user);

            ulong idleDelta = currentIdle - _prevIdleTime;
            ulong kernelDelta = currentKernel - _prevKernelTime;
            ulong userDelta = currentUser - _prevUserTime;
            ulong totalDelta = kernelDelta + userDelta;

            _prevIdleTime = currentIdle;
            _prevKernelTime = currentKernel;
            _prevUserTime = currentUser;

            if (totalDelta > 0)
            {
                double usage = (double)(totalDelta - idleDelta) * 100.0 / totalDelta;
                return (int)Math.Clamp(Math.Round(usage), 0, 100);
            }
        }

        return 0;
    }

    private static bool IsVirtualOrTunnelAdapter(in MIB_IF_ROW2 r)
    {
        // Loopback (24), Tunnel (131)
        if (r.Type == 24 || r.Type == 131) return true;
        string desc = r.Description ?? string.Empty;
        string alias = r.Alias ?? string.Empty;

        return desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("WAN Miniport", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
               desc.Contains("NordLynx", StringComparison.OrdinalIgnoreCase) ||
               alias.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase) ||
               alias.Contains("Loopback", StringComparison.OrdinalIgnoreCase);
    }

    private static void SampleNetworkOctets(Dictionary<ulong, (ulong rx, ulong tx)> target)
    {
        IntPtr tablePtr = IntPtr.Zero;
        try
        {
            if (GetIfTable2(out tablePtr) != 0 || tablePtr == IntPtr.Zero) return;

            int count = Marshal.ReadInt32(tablePtr);
            IntPtr rowPtr = IntPtr.Add(tablePtr, 8);
            int rowSize = Marshal.SizeOf<MIB_IF_ROW2>();

            bool anyHardwareFound = false;
            for (int i = 0; i < count; i++)
            {
                var r = Marshal.PtrToStructure<MIB_IF_ROW2>(IntPtr.Add(rowPtr, i * rowSize));
                if (r.OperStatus != 1) continue; // IfOperStatusUp

                bool isHardware = (r.Flags & 0x01) != 0;
                bool isFilter = (r.Flags & 0x02) != 0;
                bool hasConnector = (r.Flags & 0x04) != 0;

                if (isHardware && !isFilter && hasConnector && !IsVirtualOrTunnelAdapter(in r))
                {
                    target[r.InterfaceLuid] = (r.InOctets, r.OutOctets);
                    anyHardwareFound = true;
                }
            }

            // Fallback (e.g. USB/PPP tethering where HardwareInterface flag may be unset)
            if (!anyHardwareFound)
            {
                for (int i = 0; i < count; i++)
                {
                    var r = Marshal.PtrToStructure<MIB_IF_ROW2>(IntPtr.Add(rowPtr, i * rowSize));
                    if (r.OperStatus != 1) continue;
                    bool isFilter = (r.Flags & 0x02) != 0;
                    if (!isFilter && !IsVirtualOrTunnelAdapter(in r))
                    {
                        target[r.InterfaceLuid] = (r.InOctets, r.OutOctets);
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (tablePtr != IntPtr.Zero)
            {
                try { FreeMibTable(tablePtr); } catch { }
            }
        }
    }

    private int SampleGpuUsageNative()
    {
        try
        {
            if (!_gpuInitialized)
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out _hGpuQuery) == 0)
                {
                    if (PdhAddEnglishCounterW(_hGpuQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _hGpuCounter) == 0)
                    {
                        PdhCollectQueryData(_hGpuQuery);
                        _gpuInitialized = true;
                    }
                    else
                    {
                        PdhCloseQuery(_hGpuQuery);
                        _hGpuQuery = IntPtr.Zero;
                        return 0;
                    }
                }
                else
                {
                    return 0;
                }
            }

            if (PdhCollectQueryData(_hGpuQuery) != 0) return 0;

            uint bufferSize = 0;
            uint itemCount = 0;
            int status = PdhGetFormattedCounterArrayW(_hGpuCounter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, IntPtr.Zero);

            if (status == unchecked((int)PDH_MORE_DATA) && bufferSize > 0)
            {
                if (_gpuPdhBuffer == IntPtr.Zero || _gpuPdhBufferSize < bufferSize)
                {
                    if (_gpuPdhBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_gpuPdhBuffer);
                    _gpuPdhBufferSize = bufferSize + 2048;
                    _gpuPdhBuffer = Marshal.AllocHGlobal((int)_gpuPdhBufferSize);
                }

                uint actualSize = _gpuPdhBufferSize;
                if (PdhGetFormattedCounterArrayW(_hGpuCounter, PDH_FMT_DOUBLE, ref actualSize, ref itemCount, _gpuPdhBuffer) == 0)
                {
                    // Task Manager computes GPU % by summing per (LUID, Phys, Engine, EngType) across all PIDs,
                    // then taking the MAX across engines of each GPU.
                    _gpuEngineTotals.Clear();
                    int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>();

                    for (int i = 0; i < itemCount; i++)
                    {
                        IntPtr itemPtr = IntPtr.Add(_gpuPdhBuffer, i * itemSize);
                        var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>(itemPtr);
                        if (item.TaggedValue.CStatus == 0 && item.TaggedValue.doubleValue > 0 && item.szName != IntPtr.Zero)
                        {
                            string? instName = Marshal.PtrToStringUni(item.szName);
                            if (string.IsNullOrEmpty(instName)) continue;

                            int luidIdx = instName.IndexOf("luid_", StringComparison.OrdinalIgnoreCase);
                            string engineKey = luidIdx >= 0 ? instName.Substring(luidIdx) : instName;

                            _gpuEngineTotals.TryGetValue(engineKey, out double acc);
                            _gpuEngineTotals[engineKey] = acc + item.TaggedValue.doubleValue;
                        }
                    }

                    double maxEngine = 0;
                    foreach (double val in _gpuEngineTotals.Values)
                    {
                        if (val > maxEngine) maxEngine = val;
                    }

                    return (int)Math.Clamp(Math.Round(maxEngine), 0, 100);
                }
            }
        }
        catch { }

        return 0;
    }

    public static string FormatSpeed(long bytesPerSec) => FormatSpeed(bytesPerSec, useBitsPerSecond: true);

    public static string FormatSpeed(long bytesPerSec, bool useBitsPerSecond)
    {
        if (useBitsPerSecond)
        {
            // Matches Windows Task Manager (Performance & Processes tabs): Kbps / Mbps / Gbps (decimal 1000)
            long bitsPerSec = bytesPerSec * 8L;
            if (bitsPerSec < 100)
            {
                return "0 Kbps";
            }
            if (bitsPerSec < 1_000_000)
            {
                double kbps = bitsPerSec / 1000.0;
                return kbps >= 100 ? $"{kbps:F0} Kbps" : $"{kbps:F1} Kbps";
            }
            if (bitsPerSec < 1_000_000_000)
            {
                double mbps = bitsPerSec / 1_000_000.0;
                return mbps >= 100 ? $"{mbps:F0} Mbps" : $"{mbps:F1} Mbps";
            }
            double gbps = bitsPerSec / 1_000_000_000.0;
            return $"{gbps:F2} Gbps";
        }

        if (bytesPerSec < 1024)
        {
            return $"{bytesPerSec} B/s";
        }
        else if (bytesPerSec < 1024 * 1024)
        {
            double kb = bytesPerSec / 1024.0;
            return kb >= 100 ? $"{kb:F0} KB/s" : $"{kb:F1} KB/s";
        }
        else if (bytesPerSec < 1024L * 1024 * 1024)
        {
            double mb = bytesPerSec / (1024.0 * 1024.0);
            return mb >= 100 ? $"{mb:F0} MB/s" : $"{mb:F1} MB/s";
        }
        else
        {
            double gb = bytesPerSec / (1024.0 * 1024.0 * 1024.0);
            return $"{gb:F1} GB/s";
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _thermalMonitor.Dispose();
        if (_hCpuQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(_hCpuQuery); } catch { }
            _hCpuQuery = IntPtr.Zero;
            _hCpuCounter = IntPtr.Zero;
        }
        if (_gpuPdhBuffer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_gpuPdhBuffer);
            _gpuPdhBuffer = IntPtr.Zero;
            _gpuPdhBufferSize = 0;
        }
        if (_hGpuQuery != IntPtr.Zero)
        {
            try { PdhCloseQuery(_hGpuQuery); } catch { }
            _hGpuQuery = IntPtr.Zero;
            _hGpuCounter = IntPtr.Zero;
        }
    }
}
