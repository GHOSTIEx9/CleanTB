using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;
using Microsoft.Win32;
using RAMSPDToolkit.I2CSMBus;
using RAMSPDToolkit.SPD;
using RAMSPDToolkit.SPD.Interfaces;
using RAMSPDToolkit.SPD.Interop.Shared;
using RAMSPDToolkit.Windows.Driver;

namespace CleanTB;

public enum ThermalAccessStatus
{
    DirectPawnIo,
    ExternalBridge,
    OsThermalZone,
    NeedsPawnIo,
    NeedsAdmin,
    NeedsPawnIoAndAdmin
}

public sealed class ThermalMonitor : IDisposable
{
    private readonly object _lock = new();
    private bool _disposed;

    // --- LibreHardwareMonitorLib & RAMSPDToolkit (Direct MSR / DDR3-DDR5 RAM SPD via PawnIO) ---
    private Computer? _lhmComputer;
    private bool _lhmInitAttempted;
    private bool _lhmCpuEnabled;
    private bool _lhmMemoryEnabled;
    private bool _forceCpuOnlyLhm;
    private string? _lhmLastError;
    private int? _cachedLhmRamTempC;
    private int _ramSampleCounter;
    private readonly List<IThermalSensor> _directSpdSensors = new();
    private bool _directSpdProbed;
    private bool _ramNoSensorConfirmed;
    private bool _cpuSensorFound;
    private int _lhmRetryCount;
    private DateTime _lastLhmInitUtc = DateTime.MinValue;
    private DateTime _lastSlowCpuRetryUtc = DateTime.MinValue;

    // Direct PawnIO fallbacks for newest Intel (ArrowLake/LunarLake/PantherLake/120U) & AMD Zen (Family 17h/19h/1Ah)
    private IntelMsr? _intelMsr;
    private bool _intelMsrInitAttempted;
    private int _intelMsrTjMax = 100;
    private AmdFamily17? _amdSmn;
    private bool _amdSmnInitAttempted;

    // Isolated LHM GPU fallback for integrated GPUs where D3DKMT reports 0°C (e.g. Intel Iris Xe / Arc)
    private Computer? _lhmGpuComputer;
    private bool _lhmGpuInitAttempted;
    private int _lhmGpuFailCount;
    private bool _lhmGpuUnavailable;

    // Native PDH Thermal Zone fallback (works across laptops, PCs & handhelds even if MSR/PawnIO is blocked)
    private IntPtr _hTzQuery = IntPtr.Zero;
    private IntPtr _hTzCounter = IntPtr.Zero;
    private bool _tzInitialized;
    private bool _tzUnavailable;
    private IntPtr _hTzHpQuery = IntPtr.Zero;
    private IntPtr _hTzHpCounter = IntPtr.Zero;
    private bool _tzHpInitialized;
    private bool _tzHpUnavailable;
    private IntPtr _tzPdhBuffer = IntPtr.Zero;
    private uint _tzPdhBufferSize = 0;
    private DateTime _lastCimTzUtc = DateTime.MinValue;
    private int? _cachedCimTzTempC;
    private DateTime _lastAcpiWmiUtc = DateTime.MinValue;
    private int? _cachedAcpiWmiTempC;
    private bool _thermalDiagLogged;

    // Reusable unmanaged buffers to prevent per-second native heap allocations
    private IntPtr _d3dAdaptersPtr = IntPtr.Zero;
    private uint _d3dAdaptersCap = 0;
    private IntPtr _d3dTypePtr = IntPtr.Zero;
    private IntPtr _d3dPerfPtr = IntPtr.Zero;
    private IntPtr _nvBufPtr = IntPtr.Zero;

    // --- D3DKMT (Native Windows User-Mode GPU Thermal Telemetry) ---
    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTERINFO
    {
        public uint hAdapter;
        public LUID AdapterLuid;
        public uint NumOfSources;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bPresentMoveRegionsPreferred;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ENUMADAPTERS2
    {
        public uint NumAdapters;
        public IntPtr pAdapters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_QUERYADAPTERINFO
    {
        public uint hAdapter;
        public int Type;
        public IntPtr pPrivateDriverData;
        public uint PrivateDriverDataSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_CLOSEADAPTER
    {
        public uint hAdapter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DKMT_ADAPTER_PERFDATA
    {
        public uint PhysicalAdapterIndex;
        public ulong MemoryFrequency;
        public ulong MaxMemoryFrequency;
        public ulong MaxMemoryFrequencyOC;
        public ulong MemoryBandwidth;
        public ulong PCIEBandwidth;
        public uint FanRPM;
        public uint Power;
        public uint Temperature; // tenths of Celsius
        public byte PowerStateOverride;
    }

    private const int KMTQAITYPE_ADAPTERTYPE = 15;
    private const int KMTQAITYPE_ADAPTERPERFDATA = 62;
    private const uint ADAPTERTYPE_RENDER_SUPPORTED = 0x0001;
    private const uint ADAPTERTYPE_SOFTWARE_DEVICE = 0x0004;
    private const uint ADAPTERTYPE_HYBRID_DISCRETE = 0x0010;

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTEnumAdapters2(ref D3DKMT_ENUMADAPTERS2 pEnum);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTQueryAdapterInfo(ref D3DKMT_QUERYADAPTERINFO pQuery);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern int D3DKMTCloseAdapter(ref D3DKMT_CLOSEADAPTER pClose);

    // --- NVAPI (NVIDIA User-Mode Fallback) ---
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr NvAPI_QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiInitializeDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiUnloadDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiEnumPhysicalGpusDelegate([Out] IntPtr[] handles, out int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvApiGpuGetThermalSettingsDelegate(IntPtr hPhysicalGpu, int sensorIndex, IntPtr pThermalSettings);

    private bool _nvChecked;
    private bool _nvAvailable;
    private int _nvRetryCount;
    private DateTime _nvLastAttemptUtc = DateTime.MinValue;
    private NvApiEnumPhysicalGpusDelegate? _nvEnumGpus;
    private NvApiGpuGetThermalSettingsDelegate? _nvGetThermal;
    private NvApiUnloadDelegate? _nvUnload;

    // --- AMD ADL2 (Radeon / APU User-Mode Fallback) ---
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr AdlMainMallocCallback(int size);

    private static readonly AdlMainMallocCallback s_adlMalloc = size => Marshal.AllocHGlobal(size);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Create(AdlMainMallocCallback callback, int enumConnectedAdapters, out IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Main_Control_Destroy(IntPtr context);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Adapter_NumberOfAdapters_Get(IntPtr context, ref int numAdapters);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, out AdlPmLogDataOutput dataOutput);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_OverdriveN_Temperature_Get(IntPtr context, int adapterIndex, int tempType, ref int tempMilliC);

    [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int ADL2_Overdrive5_Temperature_Get(IntPtr context, int adapterIndex, int thermalControllerIndex, ref AdlTemperature temp);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlSingleSensorData
    {
        public int Supported;
        public int Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlPmLogDataOutput
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public AdlSingleSensorData[] Sensors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdlTemperature
    {
        public int Size;
        public int Temperature; // millidegrees Celsius
    }

    private bool _adlChecked;
    private bool _adlAvailable;
    private IntPtr _adlContext = IntPtr.Zero;

    // --- Native Win32 Shared Memory (Zero-exception probe) ---
    private const uint FILE_MAP_READ = 0x0004;

    [DllImport("kernel32.dll", EntryPoint = "OpenFileMappingW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenFileMapping(uint dwDesiredAccess, bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr MapViewOfFile(IntPtr hFileMappingObject, uint dwDesiredAccess, uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // --- Native PawnIO Device & Service Control Manager (SCM) ---
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ_WRITE = 0x00000003;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const int SC_STATUS_PROCESS_INFO = 0;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_STOPPED = 0x00000001;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile
    );

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(
        IntPtr hService,
        int infoLevel,
        out SERVICE_STATUS_PROCESS lpBuffer,
        uint cbBufSize,
        out uint pcbBytesNeeded
    );

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    // --- Native PDH Thermal Zone Query ---
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern int PdhCollectQueryData(IntPtr hQuery);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public UIntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr VirtualQuery(IntPtr lpAddress, out MEMORY_BASIC_INFORMATION lpBuffer, UIntPtr dwLength);

    private static ulong GetMappedRegionSize(IntPtr lpBaseAddress)
    {
        if (lpBaseAddress == IntPtr.Zero) return 0;
        if (VirtualQuery(lpBaseAddress, out MEMORY_BASIC_INFORMATION mbi, (UIntPtr)Marshal.SizeOf<MEMORY_BASIC_INFORMATION>()) == UIntPtr.Zero)
        {
            return 0;
        }
        return mbi.RegionSize.ToUInt64();
    }

    // Core Temp shared memory struct (x86/x64 4-byte packed SDK layout)
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 4)]
    private struct CoreTempSharedDataEx
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public uint[] uiLoad;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 128)]
        public uint[] uiTjMax;
        public uint uiCoreCnt;
        public uint uiCPUCnt;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)]
        public float[] fTemp;
        public float fVID;
        public float fCPUSpeed;
        public float fFSBSpeed;
        public float fMultiplier;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 100)]
        public string sCPUName;
        public byte ucFahrenheit;
        public byte ucDeltaToTjMax;
    }

    // WMI fallback cooldown for LibreHardwareMonitor / OpenHardwareMonitor
    private DateTime _lastWmiCheckUtc = DateTime.MinValue;
    private string? _activeWmiNamespace;

    public ThermalAccessStatus Status { get; private set; } = DetermineBaseStatus();

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static Version? GetInstalledPawnIoVersion()
    {
        try
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key64 = hklm64.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO", false);
            if (Version.TryParse(key64?.GetValue("DisplayVersion") as string, out var v64))
                return v64;
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO", false);
            if (Version.TryParse(key?.GetValue("DisplayVersion") as string, out var v))
                return v;
        }
        catch { }

        return null;
    }

    public static bool IsPawnIoInstalled()
    {
        try
        {
            if (GetInstalledPawnIoVersion() is Version v && v.Major >= 2)
                return true;
        }
        catch { }

        try
        {
            using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var svc = hklm64.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO", false);
            if (svc != null) return true;
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO", false);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsPawnIoVersionSupported()
    {
        var ver = GetInstalledPawnIoVersion();
        return ver != null && ver.Major >= 2;
    }

    public static bool IsPawnIoDeviceAccessible()
    {
        IntPtr h = INVALID_HANDLE_VALUE;
        try
        {
            h = CreateFileW(
                @"\\?\GLOBALROOT\Device\PawnIO",
                GENERIC_READ | GENERIC_WRITE,
                FILE_SHARE_READ_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                FILE_ATTRIBUTE_NORMAL,
                IntPtr.Zero);
            return h != IntPtr.Zero && h != INVALID_HANDLE_VALUE;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (h != IntPtr.Zero && h != INVALID_HANDLE_VALUE)
            {
                try { CloseHandle(h); } catch { }
            }
        }
    }

    public static bool EnsurePawnIoDriverRunning()
    {
        if (IsPawnIoDeviceAccessible()) return true;
        if (!IsRunningAsAdministrator()) return false;

        IntPtr hScm = IntPtr.Zero;
        IntPtr hSvc = IntPtr.Zero;
        try
        {
            hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (hScm == IntPtr.Zero) return false;

            hSvc = OpenServiceW(hScm, "PawnIO", SERVICE_QUERY_STATUS | SERVICE_START);
            if (hSvc == IntPtr.Zero) return false;

            if (QueryServiceStatusEx(hSvc, SC_STATUS_PROCESS_INFO, out var status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _))
            {
                if (status.dwCurrentState == SERVICE_STOPPED)
                {
                    StartServiceW(hSvc, 0, IntPtr.Zero);
                }
            }

            // Wait up to 2.5s for PawnIO driver to enter RUNNING and expose \\.\Device\PawnIO
            for (int i = 0; i < 25; i++)
            {
                if (IsPawnIoDeviceAccessible()) return true;
                System.Threading.Thread.Sleep(100);
            }
        }
        catch { }
        finally
        {
            if (hSvc != IntPtr.Zero) CloseServiceHandle(hSvc);
            if (hScm != IntPtr.Zero) CloseServiceHandle(hScm);
        }

        return IsPawnIoDeviceAccessible();
    }

    private static ThermalAccessStatus DetermineBaseStatus()
    {
        bool isAdmin = IsRunningAsAdministrator();
        bool hasPawnIo = IsPawnIoInstalled() && IsPawnIoVersionSupported();
        if (isAdmin && hasPawnIo) return ThermalAccessStatus.DirectPawnIo;
        if (isAdmin) return ThermalAccessStatus.NeedsPawnIo;
        if (hasPawnIo) return ThermalAccessStatus.NeedsAdmin;
        return ThermalAccessStatus.NeedsPawnIoAndAdmin;
    }

    public (int? cpuTempC, int? ramTempC, int? gpuTempC) SampleTemperatures(bool wantCpu, bool wantRam, bool wantGpu)
    {
        lock (_lock)
        {
            if (_disposed) return (null, null, null);

            int? cpuTemp = null;
            int? ramTemp = null;
            int? gpuTemp = null;

            bool isAdmin = IsRunningAsAdministrator();
            bool hasPawnIo = IsPawnIoInstalled();
            bool pawnIoReady = isAdmin && hasPawnIo && EnsurePawnIoDriverRunning();

            // 1. Direct Kernel Sensors via LibreHardwareMonitorLib + RAMSPDToolkit + PawnIO
            bool directPawnIoProvidedCpu = false;
            if ((wantCpu || wantRam) && pawnIoReady)
            {
                bool needLhm = wantCpu || (wantRam && !_ramNoSensorConfirmed);
                if (needLhm)
                {
                    SampleFromLhm(wantCpu, wantRam && !_ramNoSensorConfirmed, out cpuTemp, out ramTemp);
                }
                else if (_lhmComputer != null)
                {
                    ReleaseLhmEngine();
                }

                // Direct architectural Intel MSR (0x1A2/0x1B1/0x19C) & AMD SMN (0x59800) fallback
                // Covers newest Core Ultra / Core 120U / PantherLake / Zen 5 Family 1Ah even if LHM CPUID table lags
                if (wantCpu && !cpuTemp.HasValue)
                {
                    cpuTemp = TryReadDirectPawnIoCpuTemp();
                }

                directPawnIoProvidedCpu = wantCpu && cpuTemp.HasValue;
            }
            else if (!wantCpu && !wantRam && _lhmComputer != null)
            {
                ReleaseLhmEngine();
            }

            // 2. Native User-Mode GPU Temperature (WDDM D3DKMT -> Optimus-safe)
            bool dGPUAsleepInD3Cold = false;
            if (wantGpu)
            {
                gpuTemp = SampleGpuTempD3dkmt(out dGPUAsleepInD3Cold);
            }

            // 3. External Zero-Admin Bridges (HWiNFO64, Core Temp, AIDA64, LibreHardwareMonitor WMI)
            bool needCpu = wantCpu && !cpuTemp.HasValue;
            bool needRam = wantRam && !ramTemp.HasValue;
            bool needGpu = wantGpu && !gpuTemp.HasValue && !dGPUAsleepInD3Cold;

            bool bridgeProvidedCpuOrRam = false;
            if (needCpu || needRam || needGpu)
            {
                TryReadExternalBridges(needCpu, needRam, needGpu, ref cpuTemp, ref ramTemp, ref gpuTemp, out bridgeProvidedCpuOrRam);
            }

            // 4. Universal Windows Thermal Zone / CIM / ACPI CPU Temperature Fallback
            // Works on laptops (Samsung/HP/Dell/Lenovo/ASUS), desktops & handheld PCs even if PawnIO/MSR is blocked
            bool osThermalProvidedCpu = false;
            if (wantCpu && !cpuTemp.HasValue)
            {
                cpuTemp = SampleCpuTempThermalZone(isAdmin);
                osThermalProvidedCpu = cpuTemp.HasValue;
            }

            // 5. Native Vendor User-Mode + iGPU Fallbacks for GPU (only if D3DKMT did not find sleeping discrete GPU)
            if (wantGpu && !gpuTemp.HasValue && !dGPUAsleepInD3Cold)
            {
                gpuTemp = SampleGpuTempNvApi() ?? SampleGpuTempAdl2() ?? SampleGpuTempLhm();
            }

            // Update diagnostic status cleanly for the tray UI
            if (pawnIoReady && (directPawnIoProvidedCpu || ramTemp.HasValue || !wantCpu))
            {
                Status = ThermalAccessStatus.DirectPawnIo;
            }
            else if (bridgeProvidedCpuOrRam)
            {
                Status = ThermalAccessStatus.ExternalBridge;
            }
            else if (osThermalProvidedCpu)
            {
                Status = ThermalAccessStatus.OsThermalZone;
            }
            else if (pawnIoReady)
            {
                Status = ThermalAccessStatus.DirectPawnIo;
            }
            else if (isAdmin)
            {
                Status = ThermalAccessStatus.NeedsPawnIo;
            }
            else
            {
                Status = hasPawnIo ? ThermalAccessStatus.NeedsAdmin : ThermalAccessStatus.NeedsPawnIoAndAdmin;
            }

            if (wantCpu && !cpuTemp.HasValue && !_thermalDiagLogged)
            {
                _thermalDiagLogged = true;
                WriteDiagnosticSnapshot(isAdmin, hasPawnIo, pawnIoReady);
            }

            return (cpuTemp, ramTemp, gpuTemp);
        }
    }

    public void ResetRamSensorProbe()
    {
        lock (_lock)
        {
            _ramNoSensorConfirmed = false;
            _directSpdProbed = false;
            _directSpdSensors.Clear();
            _ramSampleCounter = 0;
            _cachedLhmRamTempC = null;
        }
    }

    public void ResetAllSensorProbes()
    {
        lock (_lock)
        {
            ReleaseLhmEngine();
            ReleaseLhmGpuEngine();
            _forceCpuOnlyLhm = false;
            _lhmLastError = null;
            _ramNoSensorConfirmed = false;
            _cpuSensorFound = false;
            _lhmRetryCount = 0;
            _lastSlowCpuRetryUtc = DateTime.MinValue;
            _cachedLhmRamTempC = null;
            _ramSampleCounter = 0;
            _directSpdProbed = false;
            _directSpdSensors.Clear();
            _lhmGpuFailCount = 0;
            _lhmGpuUnavailable = false;
            _tzUnavailable = false;
            _tzHpUnavailable = false;
            _thermalDiagLogged = false;
        }
    }

    private void SampleFromLhm(bool wantCpu, bool wantRam, out int? cpuTemp, out int? ramTemp)
    {
        cpuTemp = null;
        ramTemp = null;

        try
        {
            bool effectiveRam = wantRam && !_forceCpuOnlyLhm;

            if (!_lhmInitAttempted)
            {
                _lhmInitAttempted = true;
                _lastLhmInitUtc = DateTime.UtcNow;
                _lhmCpuEnabled = wantCpu;
                _lhmMemoryEnabled = effectiveRam;
                _lhmComputer = new Computer
                {
                    IsCpuEnabled = wantCpu,
                    IsMemoryEnabled = effectiveRam,
                    IsGpuEnabled = false,
                    IsMotherboardEnabled = false,
                    IsStorageEnabled = false,
                    IsNetworkEnabled = false,
                    IsControllerEnabled = false,
                    IsPsuEnabled = false,
                    IsBatteryEnabled = false
                };

                try
                {
                    _lhmComputer.Open();
                }
                catch (Exception ex) when (wantCpu && effectiveRam)
                {
                    // Soldered LPDDR / locked OEM SMBus can throw inside MemoryGroup.Open() and poison CPU init
                    _lhmLastError = $"LHM Open (CPU+RAM): {ex.Message}";
                    ReleaseLhmEngine();
                    _forceCpuOnlyLhm = true;
                    _lhmInitAttempted = true;
                    _lastLhmInitUtc = DateTime.UtcNow;
                    _lhmCpuEnabled = true;
                    _lhmMemoryEnabled = false;
                    _lhmComputer = new Computer { IsCpuEnabled = true };
                    _lhmComputer.Open();
                }
            }
            else if (_lhmComputer != null)
            {
                if (wantCpu && !_lhmCpuEnabled)
                {
                    _lhmCpuEnabled = true;
                    _lhmComputer.IsCpuEnabled = true;
                }
                if (effectiveRam && !_lhmMemoryEnabled)
                {
                    _lhmMemoryEnabled = true;
                    _lhmComputer.IsMemoryEnabled = true;
                    _directSpdProbed = false;
                    _ramSampleCounter = 0;
                }
            }

            if (_lhmComputer == null) return;

            _ramSampleCounter++;
            bool pollRamThisTick = wantRam && !_forceCpuOnlyLhm && (_ramSampleCounter == 1 || _ramSampleCounter % 2 == 0);

            float? packageTemp = null;
            float? coreMaxTemp = null;
            float? tctlTemp = null;
            float? maxIndividualCore = null;
            float? maxRamTemp = null;

            // Snapshot Hardware list because MemoryGroup.StartRetryTask may append DIMMs asynchronously
            IHardware[] hardwareSnapshot = new IHardware[_lhmComputer.Hardware.Count];
            for (int i = 0; i < hardwareSnapshot.Length; i++)
            {
                hardwareSnapshot[i] = _lhmComputer.Hardware[i];
            }

            foreach (var hw in hardwareSnapshot)
            {
                if (hw.HardwareType == HardwareType.Cpu && wantCpu)
                {
                    try
                    {
                        hw.Update();
                        foreach (var s in hw.Sensors)
                        {
                            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
                            float val = s.Value.Value;
                            if (val < 5f || val > 130f) continue;

                            string name = s.Name ?? "";
                            if (name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase)) continue;

                            if (name.Equals("Core Max", StringComparison.OrdinalIgnoreCase))
                            {
                                coreMaxTemp = val;
                            }
                            else if (name.Equals("CPU Package", StringComparison.OrdinalIgnoreCase) ||
                                     name.Equals("Package", StringComparison.OrdinalIgnoreCase))
                            {
                                packageTemp = val;
                            }
                            else if (name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) ||
                                     name.Contains("Tdie", StringComparison.OrdinalIgnoreCase) ||
                                     name.Contains("Tctl", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!tctlTemp.HasValue || val > tctlTemp.Value) tctlTemp = val;
                            }
                            else
                            {
                                if (!maxIndividualCore.HasValue || val > maxIndividualCore.Value) maxIndividualCore = val;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _lhmLastError = $"LHM CPU update: {ex.Message}";
                    }
                }
                else if (hw.HardwareType == HardwareType.Memory && pollRamThisTick)
                {
                    try
                    {
                        hw.Update();
                        ExtractMemoryTempFromHardware(hw, ref maxRamTemp);
                        foreach (var sub in hw.SubHardware)
                        {
                            sub.Update();
                            ExtractMemoryTempFromHardware(sub, ref maxRamTemp);
                        }
                    }
                    catch (Exception ex)
                    {
                        _lhmLastError = $"LHM RAM update: {ex.Message}";
                    }
                }
            }

            // Direct RAMSPDToolkit SMBus fallback (e.g. Intel I801 / Raptor Lake where UseWMI=true is needed for DDR4/DDR5)
            if (pollRamThisTick && !maxRamTemp.HasValue)
            {
                if (!_directSpdProbed && _ramSampleCounter >= 2)
                {
                    _directSpdProbed = true;
                    TryProbeDirectSpdSensors();
                }

                foreach (var sensor in _directSpdSensors)
                {
                    try
                    {
                        if (!sensor.UpdateTemperature()) continue;
                        float val = sensor.Temperature;
                        if (val >= 5f && val <= 115f)
                        {
                            if (!maxRamTemp.HasValue || val > maxRamTemp.Value) maxRamTemp = val;
                        }
                    }
                    catch { }
                }
            }

            float? chosenCpu = packageTemp ?? tctlTemp ?? coreMaxTemp ?? maxIndividualCore;
            if (chosenCpu.HasValue)
            {
                _cpuSensorFound = true;
                cpuTemp = (int)Math.Round(chosenCpu.Value);
            }
            else if (wantCpu && !_cpuSensorFound)
            {
                bool quickRetry = _lhmRetryCount < 6 && (DateTime.UtcNow - _lastLhmInitUtc).TotalSeconds >= 3;
                bool slowRetry = _lhmRetryCount >= 6 && (DateTime.UtcNow - _lastSlowCpuRetryUtc).TotalSeconds >= 30;
                if (quickRetry || slowRetry)
                {
                    _lhmRetryCount++;
                    _lastSlowCpuRetryUtc = DateTime.UtcNow;
                    ReleaseLhmEngine();
                    return;
                }
            }

            if (pollRamThisTick)
            {
                _cachedLhmRamTempC = maxRamTemp.HasValue ? (int)Math.Round(maxRamTemp.Value) : null;

                // If RAM modules lack a readable thermal sensor (e.g. soldered laptop LPDDR or locked SMBus),
                // release MemoryGroup so LHM CPU sensors stay clean and idle RAM returns to minimal footprint.
                if (!maxRamTemp.HasValue && _ramSampleCounter >= 8)
                {
                    _ramNoSensorConfirmed = true;
                    if (!wantCpu)
                    {
                        ReleaseLhmEngine();
                        return;
                    }
                    else if (_lhmComputer != null && _lhmMemoryEnabled)
                    {
                        _lhmMemoryEnabled = false;
                        try { _lhmComputer.IsMemoryEnabled = false; } catch { }
                    }
                }
            }
            if (wantRam)
            {
                ramTemp = _cachedLhmRamTempC;
            }
        }
        catch (Exception ex)
        {
            // Release half-initialized LHM instance so the next probe cycle can recover cleanly
            _lhmLastError = $"LHM Init/Run: {ex.Message}";
            ReleaseLhmEngine();
        }
    }

    private int? TryReadDirectPawnIoCpuTemp()
    {
        var (vendor, family) = GetCpuVendorAndFamily();
        if (vendor == "GenuineIntel")
        {
            return TryReadIntelMsrTemp();
        }
        if (vendor == "AuthenticAMD" && family >= 0x17)
        {
            return TryReadAmdSmnTemp();
        }
        return null;
    }

    public static (string vendor, int family) GetCpuVendorAndFamily()
    {
        if (!X86Base.IsSupported)
        {
            string regVendor = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "VendorIdentifier", "") as string)?.Trim() ?? "";
            return (regVendor, 0);
        }

        try
        {
            var (_, ebx, ecx, edx) = X86Base.CpuId(0, 0);
            Span<byte> v = stackalloc byte[12];
            BitConverter.TryWriteBytes(v[0..4], ebx);
            BitConverter.TryWriteBytes(v[4..8], edx);
            BitConverter.TryWriteBytes(v[8..12], ecx);
            string vendor = Encoding.ASCII.GetString(v);

            var (eax1, _, _, _) = X86Base.CpuId(1, 0);
            int baseFamily = (eax1 >> 8) & 0xF;
            int extFamily = baseFamily == 0xF ? ((eax1 >> 20) & 0xFF) : 0;
            return (vendor, baseFamily + extFamily);
        }
        catch
        {
            return ("", 0);
        }
    }

    private int? TryReadIntelMsrTemp()
    {
        try
        {
            if (!_intelMsrInitAttempted)
            {
                _intelMsrInitAttempted = true;
                _intelMsr = new IntelMsr();

                if (_intelMsr.ReadMsr(0x1A2u, out uint tjEax, out _))
                {
                    int rawTjMax = (int)((tjEax >> 16) & 0xFFu);
                    if (rawTjMax >= 60 && rawTjMax <= 125)
                    {
                        _intelMsrTjMax = rawTjMax;
                    }
                }
            }

            if (_intelMsr == null) return null;

            // Prefer Package Digital Readout MSR 0x1B1 (bit 31 = valid, bits [22:16] = delta from TjMax)
            if (_intelMsr.ReadMsr(0x1B1u, out uint pkgEax, out _) && (pkgEax & 0x80000000u) != 0)
            {
                int delta = (int)((pkgEax >> 16) & 0x7Fu);
                int pkgTemp = _intelMsrTjMax - delta;
                if (pkgTemp >= 5 && pkgTemp <= 125)
                {
                    return pkgTemp;
                }
            }

            // Fallback across logical processors using per-core IA32_THERM_STATUS MSR 0x19C
            int maxCoreTemp = int.MinValue;
            int count = Math.Min(Environment.ProcessorCount, 64);
            for (int cpuIdx = 0; cpuIdx < count; cpuIdx++)
            {
                if (_intelMsr.ReadMsr(0x19Cu, out uint coreEax, out _, GroupAffinity.Single(0, cpuIdx)) &&
                    (coreEax & 0x80000000u) != 0)
                {
                    int delta = (int)((coreEax >> 16) & 0x7Fu);
                    int temp = _intelMsrTjMax - delta;
                    if (temp >= 5 && temp <= 125 && temp > maxCoreTemp)
                    {
                        maxCoreTemp = temp;
                    }
                }
            }

            return maxCoreTemp > int.MinValue ? maxCoreTemp : null;
        }
        catch (Exception ex)
        {
            _lhmLastError = $"Direct IntelMsr: {ex.Message}";
            try { _intelMsr?.Close(); } catch { }
            _intelMsr = null;
            return null;
        }
    }

    private int? TryReadAmdSmnTemp()
    {
        try
        {
            if (!_amdSmnInitAttempted)
            {
                _amdSmnInitAttempted = true;
                _amdSmn = new AmdFamily17();
            }

            if (_amdSmn == null) return null;

            uint raw = _amdSmn.ReadSmn(0x00059800u); // THM_TCON_CUR_TMP (Zen 1 / 2 / 3 / 4 / 5 Family 17h/19h/1Ah)
            if (raw == 0 || raw == 0xFFFFFFFFu) return null;

            float tempC = ((raw >> 21) & 0x7FFu) * 0.125f;
            if ((raw & (1u << 19)) != 0)
            {
                tempC -= 49.0f;
            }

            if (tempC >= 5f && tempC <= 125f)
            {
                return (int)Math.Round(tempC);
            }
            return null;
        }
        catch (Exception ex)
        {
            _lhmLastError = $"Direct AmdSmn: {ex.Message}";
            try { _amdSmn?.Close(); } catch { }
            _amdSmn = null;
            return null;
        }
    }

    private int? SampleGpuTempLhm()
    {
        if (_lhmGpuUnavailable) return null;

        try
        {
            if (!_lhmGpuInitAttempted)
            {
                _lhmGpuInitAttempted = true;
                _lhmGpuComputer = new Computer { IsGpuEnabled = true };
                _lhmGpuComputer.Open();
            }

            if (_lhmGpuComputer == null) return null;

            float? maxTemp = null;
            foreach (var hw in _lhmGpuComputer.Hardware)
            {
                if (hw.HardwareType != HardwareType.GpuIntel &&
                    hw.HardwareType != HardwareType.GpuAmd &&
                    hw.HardwareType != HardwareType.GpuNvidia)
                {
                    continue;
                }

                try
                {
                    hw.Update();
                    foreach (var s in hw.Sensors)
                    {
                        if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
                        float val = s.Value.Value;
                        if (val >= 5f && val <= 125f && (!maxTemp.HasValue || val > maxTemp.Value))
                        {
                            maxTemp = val;
                        }
                    }
                }
                catch { }
            }

            if (maxTemp.HasValue)
            {
                _lhmGpuFailCount = 0;
                return (int)Math.Round(maxTemp.Value);
            }

            _lhmGpuFailCount++;
            if (_lhmGpuFailCount >= 4)
            {
                _lhmGpuUnavailable = true;
                ReleaseLhmGpuEngine();
            }
            return null;
        }
        catch
        {
            _lhmGpuUnavailable = true;
            ReleaseLhmGpuEngine();
            return null;
        }
    }

    private void TryProbeDirectSpdSensors()
    {
        _directSpdSensors.Clear();
        try
        {
            if (DriverManager.Driver == null || !DriverManager.Driver.IsOpen)
                return;

            // LHM's MemoryGroup tries UseWMI = false; try UseWMI = true here to recover I801 / laptop SMBus chips
            SMBusManager.UseWMI = true;
            SMBusManager.DetectSMBuses();

            foreach (var smbus in SMBusManager.RegisteredSMBuses)
            {
                for (byte addr = SPDConstants.SPD_BEGIN; addr <= SPDConstants.SPD_END; addr++)
                {
                    try
                    {
                        var detector = new SPDDetector(smbus, addr);
                        if (detector.Accessor is IThermalSensor ts && ts.HasThermalSensor)
                        {
                            _directSpdSensors.Add(ts);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
    }

    private static bool IsStaticThermalMetadataName(string name)
    {
        return name.Contains("Limit", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Resolution", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Critical", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Threshold", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Warning", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Offset", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("High", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Low", StringComparison.OrdinalIgnoreCase);
    }

    private static void ExtractMemoryTempFromHardware(IHardware hw, ref float? maxRamTemp)
    {
        foreach (var s in hw.Sensors)
        {
            if (s.SensorType != SensorType.Temperature || !s.Value.HasValue) continue;
            if (IsStaticThermalMetadataName(s.Name ?? "")) continue;

            float val = s.Value.Value;
            if (val >= 5f && val <= 115f)
            {
                if (!maxRamTemp.HasValue || val > maxRamTemp.Value) maxRamTemp = val;
            }
        }
    }

    private int? SampleCpuTempThermalZone(bool isAdmin)
    {
        int? pdhTemp = SampleCpuTempPdhThermalZone(
            @"\Thermal Zone Information(*)\High Precision Temperature",
            ref _hTzHpQuery, ref _hTzHpCounter, ref _tzHpInitialized, ref _tzHpUnavailable)
            ?? SampleCpuTempPdhThermalZone(
                @"\Thermal Zone Information(*)\Temperature",
                ref _hTzQuery, ref _hTzCounter, ref _tzInitialized, ref _tzUnavailable);
        if (pdhTemp.HasValue) return pdhTemp;

        int? cimTemp = SampleCpuTempCimThermalZone();
        if (cimTemp.HasValue) return cimTemp;

        if (!isAdmin) return null;

        DateTime now = DateTime.UtcNow;
        if ((now - _lastAcpiWmiUtc).TotalSeconds < 2)
        {
            return _cachedAcpiWmiTempC;
        }
        _lastAcpiWmiUtc = now;

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using var results = searcher.Get();
            double? preferred = null;
            double? fallback = null;

            foreach (ManagementObject obj in results)
            {
                if (obj["CurrentTemperature"] == null) continue;
                double raw = Convert.ToDouble(obj["CurrentTemperature"], CultureInfo.InvariantCulture);
                if (!TryParseThermalZoneKelvinToCelsius(raw, out double tempC)) continue;

                string name = obj["InstanceName"]?.ToString() ?? "";
                if (IsPreferredCpuZoneName(name))
                {
                    if (!preferred.HasValue || tempC > preferred.Value) preferred = tempC;
                }
                else if (!IsLowPriorityZoneName(name))
                {
                    if (!fallback.HasValue || tempC > fallback.Value) fallback = tempC;
                }
            }

            double? chosen = preferred ?? fallback;
            _cachedAcpiWmiTempC = chosen.HasValue ? (int)Math.Round(chosen.Value) : null;
            return _cachedAcpiWmiTempC;
        }
        catch
        {
            return _cachedAcpiWmiTempC;
        }
    }

    public static bool TryParseThermalZoneKelvinToCelsius(double raw, out double tempC)
    {
        tempC = 0;
        if (raw <= 0) return false;
        double candidate = raw > 1000.0 ? (raw / 10.0 - 273.15) : (raw - 273.15);
        if (candidate < 15.0 || candidate > 125.0) return false;
        tempC = candidate;
        return true;
    }

    private int? SampleCpuTempCimThermalZone()
    {
        DateTime now = DateTime.UtcNow;
        if ((now - _lastCimTzUtc).TotalSeconds < 2)
        {
            return _cachedCimTzTempC;
        }
        _lastCimTzUtc = now;

        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\CIMV2", "SELECT Name, Temperature, HighPrecisionTemperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation");
            using var results = searcher.Get();
            double? preferred = null;
            double? fallback = null;

            foreach (ManagementObject obj in results)
            {
                double tempC = 0;
                bool valid = false;
                if (obj["HighPrecisionTemperature"] != null)
                {
                    double hp = Convert.ToDouble(obj["HighPrecisionTemperature"], CultureInfo.InvariantCulture);
                    valid = TryParseThermalZoneKelvinToCelsius(hp, out tempC);
                }
                if (!valid && obj["Temperature"] != null)
                {
                    double std = Convert.ToDouble(obj["Temperature"], CultureInfo.InvariantCulture);
                    valid = TryParseThermalZoneKelvinToCelsius(std, out tempC);
                }
                if (!valid) continue;

                string name = obj["Name"]?.ToString() ?? "";
                if (IsPreferredCpuZoneName(name))
                {
                    if (!preferred.HasValue || tempC > preferred.Value) preferred = tempC;
                }
                else if (!IsLowPriorityZoneName(name))
                {
                    if (!fallback.HasValue || tempC > fallback.Value) fallback = tempC;
                }
            }

            double? chosen = preferred ?? fallback;
            _cachedCimTzTempC = chosen.HasValue ? (int)Math.Round(chosen.Value) : null;
            return _cachedCimTzTempC;
        }
        catch
        {
            return _cachedCimTzTempC;
        }
    }

    private int? SampleCpuTempPdhThermalZone(string counterPath, ref IntPtr hQuery, ref IntPtr hCounter, ref bool initialized, ref bool unavailable)
    {
        if (unavailable) return null;

        try
        {
            if (!initialized)
            {
                if (PdhOpenQuery(null, IntPtr.Zero, out hQuery) == 0)
                {
                    if (PdhAddEnglishCounterW(hQuery, counterPath, IntPtr.Zero, out hCounter) == 0)
                    {
                        PdhCollectQueryData(hQuery);
                        initialized = true;
                    }
                    else
                    {
                        PdhCloseQuery(hQuery);
                        hQuery = IntPtr.Zero;
                        unavailable = true;
                        return null;
                    }
                }
                else
                {
                    unavailable = true;
                    return null;
                }
            }

            if (PdhCollectQueryData(hQuery) != 0) return null;

            uint bufferSize = 0;
            uint itemCount = 0;
            int status = PdhGetFormattedCounterArrayW(hCounter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, IntPtr.Zero);
            if (status != unchecked((int)PDH_MORE_DATA) || bufferSize == 0) return null;

            if (_tzPdhBuffer == IntPtr.Zero || _tzPdhBufferSize < bufferSize)
            {
                if (_tzPdhBuffer != IntPtr.Zero) Marshal.FreeHGlobal(_tzPdhBuffer);
                _tzPdhBufferSize = bufferSize + 1024;
                _tzPdhBuffer = Marshal.AllocHGlobal((int)_tzPdhBufferSize);
            }

            uint actualSize = _tzPdhBufferSize;
            if (PdhGetFormattedCounterArrayW(hCounter, PDH_FMT_DOUBLE, ref actualSize, ref itemCount, _tzPdhBuffer) != 0)
                return null;

            double? preferred = null;
            double? fallback = null;
            int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>();

            for (int i = 0; i < itemCount; i++)
            {
                IntPtr itemPtr = IntPtr.Add(_tzPdhBuffer, i * itemSize);
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_DOUBLE>(itemPtr);
                if (item.TaggedValue.CStatus != 0) continue;

                if (!TryParseThermalZoneKelvinToCelsius(item.TaggedValue.doubleValue, out double tempC)) continue;

                string name = item.szName != IntPtr.Zero ? (Marshal.PtrToStringUni(item.szName) ?? "") : "";
                if (IsPreferredCpuZoneName(name))
                {
                    if (!preferred.HasValue || tempC > preferred.Value) preferred = tempC;
                }
                else if (!IsLowPriorityZoneName(name))
                {
                    if (!fallback.HasValue || tempC > fallback.Value) fallback = tempC;
                }
            }

            double? chosen = preferred ?? fallback;
            return chosen.HasValue ? (int)Math.Round(chosen.Value) : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsPreferredCpuZoneName(string name)
    {
        return name.Contains("cpu", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("pkg", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("soc", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("apu", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("core", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("cput", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("pch", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("acpitz", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("tz00", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("tz01", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("thm", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLowPriorityZoneName(string name)
    {
        return name.Contains("bat", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("chg", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("skin", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("amb", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("wifi", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("wlan", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("nvme", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("ssd", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("hdd", StringComparison.OrdinalIgnoreCase);
    }

    private int? SampleGpuTempD3dkmt(out bool discreteAdapterAsleep)
    {
        discreteAdapterAsleep = false;
        try
        {
            var enumArgs = new D3DKMT_ENUMADAPTERS2 { NumAdapters = 0, pAdapters = IntPtr.Zero };
            int st = D3DKMTEnumAdapters2(ref enumArgs);
            if (enumArgs.NumAdapters == 0) return null;

            int itemSize = Marshal.SizeOf<D3DKMT_ADAPTERINFO>();
            if (_d3dAdaptersPtr == IntPtr.Zero || _d3dAdaptersCap < enumArgs.NumAdapters)
            {
                if (_d3dAdaptersPtr != IntPtr.Zero) Marshal.FreeHGlobal(_d3dAdaptersPtr);
                _d3dAdaptersCap = enumArgs.NumAdapters + 4;
                _d3dAdaptersPtr = Marshal.AllocHGlobal(itemSize * (int)_d3dAdaptersCap);
            }
            enumArgs.pAdapters = _d3dAdaptersPtr;

            st = D3DKMTEnumAdapters2(ref enumArgs);
            if (st != 0 || enumArgs.NumAdapters == 0) return null;

            int? discreteTemp = null;
            int? fallbackTemp = null;

            int perfSize = Marshal.SizeOf<D3DKMT_ADAPTER_PERFDATA>();
            if (_d3dTypePtr == IntPtr.Zero) _d3dTypePtr = Marshal.AllocHGlobal(4);
            if (_d3dPerfPtr == IntPtr.Zero) _d3dPerfPtr = Marshal.AllocHGlobal(perfSize);

            for (int i = 0; i < enumArgs.NumAdapters; i++)
            {
                var info = Marshal.PtrToStructure<D3DKMT_ADAPTERINFO>(IntPtr.Add(_d3dAdaptersPtr, i * itemSize));
                try
                {
                    Marshal.WriteInt32(_d3dTypePtr, 0);
                    var qType = new D3DKMT_QUERYADAPTERINFO
                    {
                        hAdapter = info.hAdapter,
                        Type = KMTQAITYPE_ADAPTERTYPE,
                        pPrivateDriverData = _d3dTypePtr,
                        PrivateDriverDataSize = 4
                    };

                    uint typeFlags = 0;
                    if (D3DKMTQueryAdapterInfo(ref qType) == 0)
                    {
                        typeFlags = (uint)Marshal.ReadInt32(_d3dTypePtr);
                    }

                    // Skip software adapters (Microsoft Basic Render Driver) and non-render adapters
                    if ((typeFlags & ADAPTERTYPE_RENDER_SUPPORTED) == 0 || (typeFlags & ADAPTERTYPE_SOFTWARE_DEVICE) != 0)
                    {
                        continue;
                    }

                    bool isDiscrete = (typeFlags & ADAPTERTYPE_HYBRID_DISCRETE) != 0;

                    for (int b = 0; b < perfSize; b++) Marshal.WriteByte(_d3dPerfPtr, b, 0);
                    var qPerf = new D3DKMT_QUERYADAPTERINFO
                    {
                        hAdapter = info.hAdapter,
                        Type = KMTQAITYPE_ADAPTERPERFDATA,
                        pPrivateDriverData = _d3dPerfPtr,
                        PrivateDriverDataSize = (uint)perfSize
                    };

                    int perfSt = D3DKMTQueryAdapterInfo(ref qPerf);
                    if (perfSt == 0)
                    {
                        var perf = Marshal.PtrToStructure<D3DKMT_ADAPTER_PERFDATA>(_d3dPerfPtr);
                        if (perf.Temperature > 0 && perf.Temperature < 1500)
                        {
                            int tempC = (int)Math.Round(perf.Temperature / 10.0);
                            if (isDiscrete)
                            {
                                if (!discreteTemp.HasValue || tempC > discreteTemp.Value) discreteTemp = tempC;
                            }
                            else
                            {
                                if (!fallbackTemp.HasValue || tempC > fallbackTemp.Value) fallbackTemp = tempC;
                            }
                        }
                        else if (isDiscrete && perf.Temperature == 0)
                        {
                            // Discrete adapter supports D3DKMT perf data but is sleeping (Optimus D3Cold)
                            discreteAdapterAsleep = true;
                        }
                    }
                }
                finally
                {
                    var close = new D3DKMT_CLOSEADAPTER { hAdapter = info.hAdapter };
                    D3DKMTCloseAdapter(ref close);
                }
            }

            if (discreteTemp.HasValue)
            {
                discreteAdapterAsleep = false;
                return discreteTemp;
            }
            return fallbackTemp;
        }
        catch
        {
            return null;
        }
    }

    private int? SampleGpuTempNvApi()
    {
        if (!Environment.Is64BitProcess) return null;

        try
        {
            if (!_nvChecked && (DateTime.UtcNow - _nvLastAttemptUtc).TotalSeconds >= 5)
            {
                _nvLastAttemptUtc = DateTime.UtcNow;
                if (NativeLibrary.TryLoad("nvapi64.dll", out _))
                {
                    IntPtr pInit = NvAPI_QueryInterface(0x0150E828);
                    IntPtr pEnum = NvAPI_QueryInterface(0xE5AC921F);
                    IntPtr pTherm = NvAPI_QueryInterface(0xE3640A56);
                    IntPtr pUnload = NvAPI_QueryInterface(0xD22BDD7E);

                    if (pInit != IntPtr.Zero && pEnum != IntPtr.Zero && pTherm != IntPtr.Zero)
                    {
                        var init = Marshal.GetDelegateForFunctionPointer<NvApiInitializeDelegate>(pInit);
                        if (init() == 0)
                        {
                            _nvEnumGpus = Marshal.GetDelegateForFunctionPointer<NvApiEnumPhysicalGpusDelegate>(pEnum);
                            _nvGetThermal = Marshal.GetDelegateForFunctionPointer<NvApiGpuGetThermalSettingsDelegate>(pTherm);
                            if (pUnload != IntPtr.Zero)
                            {
                                _nvUnload = Marshal.GetDelegateForFunctionPointer<NvApiUnloadDelegate>(pUnload);
                            }
                            _nvAvailable = true;
                            _nvChecked = true;
                        }
                    }

                    if (!_nvAvailable && ++_nvRetryCount >= 5)
                    {
                        _nvChecked = true;
                    }
                }
                else
                {
                    _nvChecked = true;
                }
            }

            if (!_nvAvailable || _nvEnumGpus == null || _nvGetThermal == null) return null;

            var handles = new IntPtr[64];
            if (_nvEnumGpus(handles, out int count) != 0 || count <= 0) return null;

            if (_nvBufPtr == IntPtr.Zero) _nvBufPtr = Marshal.AllocHGlobal(68);
            int? maxTemp = null;
            for (int i = 0; i < count; i++)
            {
                for (int b = 0; b < 68; b++) Marshal.WriteByte(_nvBufPtr, b, 0);
                Marshal.WriteInt32(_nvBufPtr, 0, 68 | (2 << 16)); // NV_GPU_THERMAL_SETTINGS_VER_2

                if (_nvGetThermal(handles[i], 15, _nvBufPtr) == 0)
                {
                    int sensorCount = Math.Min(Marshal.ReadInt32(_nvBufPtr, 4), 3);
                    for (int s = 0; s < sensorCount; s++)
                    {
                        int curTemp = Marshal.ReadInt32(_nvBufPtr, 8 + s * 20 + 12);
                        if (curTemp > 5 && curTemp < 140)
                        {
                            if (!maxTemp.HasValue || curTemp > maxTemp.Value) maxTemp = curTemp;
                        }
                    }
                }
            }
            return maxTemp;
        }
        catch
        {
            return null;
        }
    }

    private int? SampleGpuTempAdl2()
    {
        if (!Environment.Is64BitProcess) return null;

        try
        {
            if (!_adlChecked)
            {
                _adlChecked = true;
                if (NativeLibrary.TryLoad("atiadlxx.dll", out _))
                {
                    if (ADL2_Main_Control_Create(s_adlMalloc, 1, out _adlContext) == 0 && _adlContext != IntPtr.Zero)
                    {
                        _adlAvailable = true;
                    }
                }
            }

            if (!_adlAvailable || _adlContext == IntPtr.Zero) return null;

            int numAdapters = 0;
            if (ADL2_Adapter_NumberOfAdapters_Get(_adlContext, ref numAdapters) != 0 || numAdapters <= 0)
                return null;

            int? bestTemp = null;
            for (int i = 0; i < numAdapters; i++)
            {
                try
                {
                    var pmLog = new AdlPmLogDataOutput { Size = Marshal.SizeOf<AdlPmLogDataOutput>() };
                    if (ADL2_New_QueryPMLogData_Get(_adlContext, i, out pmLog) == 0 && pmLog.Sensors != null)
                    {
                        // 8 = PMLOG_TEMPERATURE_EDGE, 28 = PMLOG_TEMPERATURE_GFX
                        int[] indices = { 8, 28 };
                        foreach (int idx in indices)
                        {
                            if (idx < pmLog.Sensors.Length && pmLog.Sensors[idx].Supported != 0)
                            {
                                int t = pmLog.Sensors[idx].Value;
                                if (t > 5 && t < 140)
                                {
                                    if (!bestTemp.HasValue || t > bestTemp.Value) bestTemp = t;
                                }
                            }
                        }
                    }
                }
                catch { }

                if (!bestTemp.HasValue)
                {
                    try
                    {
                        int milliC = 0;
                        if (ADL2_OverdriveN_Temperature_Get(_adlContext, i, 1, ref milliC) == 0 && milliC > 5000)
                        {
                            int t = (int)Math.Round(milliC / 1000.0);
                            if (t > 5 && t < 140) bestTemp = t;
                        }
                    }
                    catch { }
                }

                if (!bestTemp.HasValue)
                {
                    try
                    {
                        var od5 = new AdlTemperature { Size = Marshal.SizeOf<AdlTemperature>() };
                        if (ADL2_Overdrive5_Temperature_Get(_adlContext, i, 0, ref od5) == 0 && od5.Temperature > 5000)
                        {
                            int t = (int)Math.Round(od5.Temperature / 1000.0);
                            if (t > 5 && t < 140) bestTemp = t;
                        }
                    }
                    catch { }
                }
            }

            return bestTemp;
        }
        catch
        {
            return null;
        }
    }

    private void TryReadExternalBridges(
        bool needCpu,
        bool needRam,
        bool needGpu,
        ref int? cpuTemp,
        ref int? ramTemp,
        ref int? gpuTemp,
        out bool bridgeProvidedCpuOrRam)
    {
        bridgeProvidedCpuOrRam = false;

        // 1. HWiNFO64 Shared Memory (supports CPU, RAM DIMM, and GPU)
        if (TryReadHwInfo(needCpu, needRam, needGpu, out int? hwCpu, out int? hwRam, out int? hwGpu))
        {
            if (needCpu && hwCpu.HasValue) { cpuTemp = hwCpu; needCpu = false; bridgeProvidedCpuOrRam = true; }
            if (needRam && hwRam.HasValue) { ramTemp = hwRam; needRam = false; bridgeProvidedCpuOrRam = true; }
            if (needGpu && hwGpu.HasValue) { gpuTemp = hwGpu; needGpu = false; }
        }

        // 2. Core Temp Shared Memory (CPU)
        if (needCpu && TryReadCoreTemp(out int? ctCpu) && ctCpu.HasValue)
        {
            cpuTemp = ctCpu;
            needCpu = false;
            bridgeProvidedCpuOrRam = true;
        }

        // 3. AIDA64 Shared Memory (CPU, RAM DIMM, GPU)
        if ((needCpu || needRam || needGpu) && TryReadAida64(needCpu, needRam, needGpu, out int? aCpu, out int? aRam, out int? aGpu))
        {
            if (needCpu && aCpu.HasValue) { cpuTemp = aCpu; needCpu = false; bridgeProvidedCpuOrRam = true; }
            if (needRam && aRam.HasValue) { ramTemp = aRam; needRam = false; bridgeProvidedCpuOrRam = true; }
            if (needGpu && aGpu.HasValue) { gpuTemp = aGpu; needGpu = false; }
        }

        // 4. LibreHardwareMonitor / OpenHardwareMonitor WMI Bridge (throttled discovery every 15s when inactive)
        if (needCpu || needRam || needGpu)
        {
            if (TryReadLhmWmi(needCpu, needRam, needGpu, out int? wCpu, out int? wRam, out int? wGpu))
            {
                if (needCpu && wCpu.HasValue) { cpuTemp = wCpu; bridgeProvidedCpuOrRam = true; }
                if (needRam && wRam.HasValue) { ramTemp = wRam; bridgeProvidedCpuOrRam = true; }
                if (needGpu && wGpu.HasValue) { gpuTemp = wGpu; }
            }
        }
    }

    private static bool TryReadHwInfo(
        bool wantCpu,
        bool wantRam,
        bool wantGpu,
        out int? cpuTemp,
        out int? ramTemp,
        out int? gpuTemp)
    {
        cpuTemp = null;
        ramTemp = null;
        gpuTemp = null;

        IntPtr hMap = OpenFileMapping(FILE_MAP_READ, false, "Global\\HWiNFO_SENS_SM2");
        if (hMap == IntPtr.Zero) return false;

        IntPtr pBase = IntPtr.Zero;
        try
        {
            pBase = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, UIntPtr.Zero);
            if (pBase == IntPtr.Zero) return false;

            ulong regionSize = GetMappedRegionSize(pBase);
            if (regionSize < 44) return false;

            uint magic = (uint)Marshal.ReadInt32(pBase, 0);
            if (magic != 0x53695748) return false; // "SiWH"

            uint sensorOffset = (uint)Marshal.ReadInt32(pBase, 20);
            uint sensorElemSize = (uint)Marshal.ReadInt32(pBase, 24);
            uint sensorCount = (uint)Marshal.ReadInt32(pBase, 28);
            uint entryOffset = (uint)Marshal.ReadInt32(pBase, 32);
            uint entryElemSize = (uint)Marshal.ReadInt32(pBase, 36);
            uint entryCount = (uint)Marshal.ReadInt32(pBase, 40);

            if (sensorCount > 512 || entryCount > 8192 || sensorElemSize < 264 || entryElemSize < 292)
                return false;

            ulong sensorEnd = (ulong)sensorOffset + (ulong)sensorCount * sensorElemSize;
            ulong entryEnd = (ulong)entryOffset + (ulong)entryCount * entryElemSize;
            if (sensorEnd > regionSize || entryEnd > regionSize)
                return false;

            var scratchBuf = new byte[256];
            var sensorNames = new string[sensorCount];
            for (uint s = 0; s < sensorCount; s++)
            {
                IntPtr sPtr = IntPtr.Add(pBase, (int)(sensorOffset + s * sensorElemSize));
                string user = ReadNullTerminatedAnsi(IntPtr.Add(sPtr, 136), 128, scratchBuf);
                sensorNames[s] = string.IsNullOrEmpty(user) ? ReadNullTerminatedAnsi(IntPtr.Add(sPtr, 8), 128, scratchBuf) : user;
            }

            double? cpuPkg = null, cpuMaxCore = null;
            double? maxRam = null;
            double? maxGpu = null;

            for (uint i = 0; i < entryCount; i++)
            {
                IntPtr ePtr = IntPtr.Add(pBase, (int)(entryOffset + i * entryElemSize));
                int tReading = Marshal.ReadInt32(ePtr, 0);
                if (tReading != 1) continue; // SENSOR_TYPE_TEMP = 1

                uint sensorIdx = (uint)Marshal.ReadInt32(ePtr, 4);
                string sensorName = sensorIdx < sensorCount ? sensorNames[sensorIdx] : "";
                string labelOrig = ReadNullTerminatedAnsi(IntPtr.Add(ePtr, 12), 128, scratchBuf);
                string labelUser = ReadNullTerminatedAnsi(IntPtr.Add(ePtr, 140), 128, scratchBuf);
                string label = string.IsNullOrEmpty(labelUser) ? labelOrig : labelUser;
                string unit = ReadNullTerminatedAnsi(IntPtr.Add(ePtr, 268), 16, scratchBuf);

                long valBits = Marshal.ReadInt64(ePtr, 284);
                double val = BitConverter.Int64BitsToDouble(valBits);
                if (double.IsNaN(val) || double.IsInfinity(val)) continue;

                // Normalize Fahrenheit to Celsius if HWiNFO is configured in °F
                if (unit.EndsWith("F", StringComparison.OrdinalIgnoreCase))
                {
                    val = (val - 32.0) * 5.0 / 9.0;
                }

                if (val < 5.0 || val > 135.0) continue;

                bool isGpuSensor = sensorName.Contains("GPU", StringComparison.OrdinalIgnoreCase) ||
                                   sensorName.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
                                   sensorName.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
                                   sensorName.Contains("Arc", StringComparison.OrdinalIgnoreCase);

                if (wantCpu && !isGpuSensor &&
                               (sensorName.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
                                sensorName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase) ||
                                sensorName.Contains("Intel Core", StringComparison.OrdinalIgnoreCase)))
                {
                    if (label.Contains("Distance to", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("Throttle", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (label.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("Core Max", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!cpuPkg.HasValue || val > cpuPkg.Value) cpuPkg = val;
                    }
                    else if (label.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                             label.Equals("CPU", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!cpuMaxCore.HasValue || val > cpuMaxCore.Value) cpuMaxCore = val;
                    }
                }
                else if (wantRam && !isGpuSensor &&
                                    !sensorName.Contains("CPU", StringComparison.OrdinalIgnoreCase) &&
                                    !label.Contains("GPU", StringComparison.OrdinalIgnoreCase) &&
                                    !label.Contains("VRAM", StringComparison.OrdinalIgnoreCase) &&
                                    !label.Contains("Memory Controller", StringComparison.OrdinalIgnoreCase) &&
                                    !IsStaticThermalMetadataName(label) &&
                                    (sensorName.Contains("DIMM", StringComparison.OrdinalIgnoreCase) ||
                                     sensorName.Contains("DDR", StringComparison.OrdinalIgnoreCase) ||
                                     sensorName.Contains("SPD", StringComparison.OrdinalIgnoreCase) ||
                                     sensorName.Contains("DRAM", StringComparison.OrdinalIgnoreCase) ||
                                     sensorName.Contains("Memory", StringComparison.OrdinalIgnoreCase) ||
                                     label.Contains("DIMM", StringComparison.OrdinalIgnoreCase) ||
                                     label.Contains("SPD Hub", StringComparison.OrdinalIgnoreCase) ||
                                     label.Contains("DDR", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!maxRam.HasValue || val > maxRam.Value) maxRam = val;
                }
                else if (wantGpu && isGpuSensor)
                {
                    if (label.Equals("GPU Temperature", StringComparison.OrdinalIgnoreCase) ||
                        label.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("GPU Temp", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!maxGpu.HasValue || val > maxGpu.Value) maxGpu = val;
                    }
                }
            }

            if (wantCpu && (cpuPkg ?? cpuMaxCore).HasValue) cpuTemp = (int)Math.Round((cpuPkg ?? cpuMaxCore)!.Value);
            if (wantRam && maxRam.HasValue) ramTemp = (int)Math.Round(maxRam.Value);
            if (wantGpu && maxGpu.HasValue) gpuTemp = (int)Math.Round(maxGpu.Value);

            return cpuTemp.HasValue || ramTemp.HasValue || gpuTemp.HasValue;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pBase != IntPtr.Zero) UnmapViewOfFile(pBase);
            CloseHandle(hMap);
        }
    }

    private static bool TryReadCoreTemp(out int? cpuTemp)
    {
        cpuTemp = null;
        IntPtr hMap = OpenFileMapping(FILE_MAP_READ, false, "CoreTempMappingObjectEx");
        if (hMap == IntPtr.Zero)
        {
            hMap = OpenFileMapping(FILE_MAP_READ, false, "CoreTempMappingObject");
        }
        if (hMap == IntPtr.Zero) return false;

        IntPtr pBase = IntPtr.Zero;
        try
        {
            pBase = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, UIntPtr.Zero);
            if (pBase == IntPtr.Zero) return false;

            ulong regionSize = GetMappedRegionSize(pBase);
            if (regionSize < (ulong)Marshal.SizeOf<CoreTempSharedDataEx>()) return false;

            var data = Marshal.PtrToStructure<CoreTempSharedDataEx>(pBase);
            int totalCores = (int)Math.Clamp(data.uiCoreCnt * Math.Max(1u, data.uiCPUCnt), 1u, 256u);

            float? maxTempC = null;
            for (int i = 0; i < totalCores; i++)
            {
                float t = data.fTemp[i];
                if (float.IsNaN(t) || float.IsInfinity(t)) continue;

                if (data.ucDeltaToTjMax != 0)
                {
                    int cpuIdx = Math.Clamp(i / (int)Math.Max(1u, data.uiCoreCnt), 0, 127);
                    float tjMax = data.uiTjMax[cpuIdx];
                    if (tjMax > 0) t = tjMax - t;
                }

                if (data.ucFahrenheit != 0)
                {
                    t = (t - 32f) * 5f / 9f;
                }

                if (t >= 5f && t <= 130f)
                {
                    if (!maxTempC.HasValue || t > maxTempC.Value) maxTempC = t;
                }
            }

            if (maxTempC.HasValue)
            {
                cpuTemp = (int)Math.Round(maxTempC.Value);
                return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pBase != IntPtr.Zero) UnmapViewOfFile(pBase);
            CloseHandle(hMap);
        }
    }

    private static bool TryReadAida64(
        bool wantCpu,
        bool wantRam,
        bool wantGpu,
        out int? cpuTemp,
        out int? ramTemp,
        out int? gpuTemp)
    {
        cpuTemp = null;
        ramTemp = null;
        gpuTemp = null;

        IntPtr hMap = OpenFileMapping(FILE_MAP_READ, false, "AIDA64_SensorValues");
        if (hMap == IntPtr.Zero) return false;

        IntPtr pBase = IntPtr.Zero;
        try
        {
            pBase = MapViewOfFile(hMap, FILE_MAP_READ, 0, 0, UIntPtr.Zero);
            if (pBase == IntPtr.Zero) return false;

            ulong regionSize = GetMappedRegionSize(pBase);
            int maxRead = (int)Math.Min(regionSize, 65536UL);
            if (maxRead <= 0) return false;

            string rawXml = ReadNullTerminatedAnsi(pBase, maxRead);
            if (string.IsNullOrWhiteSpace(rawXml)) return false;

            var doc = XDocument.Parse($"<AIDA64>{rawXml}</AIDA64>");
            double? cVal = null, cPkg = null, rVal = null, gVal = null;

            foreach (var node in doc.Root?.Elements("temp") ?? Array.Empty<XElement>())
            {
                string id = node.Element("id")?.Value ?? "";
                string label = node.Element("label")?.Value ?? "";
                string valStr = node.Element("value")?.Value ?? "";

                if (!double.TryParse(valStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                    continue;

                if (val < 5.0 || val > 135.0) continue;

                if (wantCpu)
                {
                    if (id.Equals("TCPUPKG", StringComparison.OrdinalIgnoreCase) ||
                        label.Contains("CPU Package", StringComparison.OrdinalIgnoreCase))
                    {
                        cPkg = val;
                    }
                    else if (id.Equals("TCPU", StringComparison.OrdinalIgnoreCase) ||
                             id.Equals("TCPUDIO", StringComparison.OrdinalIgnoreCase) ||
                             label.Equals("CPU", StringComparison.OrdinalIgnoreCase) ||
                             label.Contains("CPU Diode", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!cVal.HasValue || val > cVal.Value) cVal = val;
                    }
                }

                if (wantRam && (id.StartsWith("TDIMM", StringComparison.OrdinalIgnoreCase) ||
                                label.Contains("DIMM", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!rVal.HasValue || val > rVal.Value) rVal = val;
                }

                if (wantGpu && (id.StartsWith("TGPU", StringComparison.OrdinalIgnoreCase) ||
                                label.Equals("GPU", StringComparison.OrdinalIgnoreCase) ||
                                label.Contains("GPU Diode", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!gVal.HasValue || val > gVal.Value) gVal = val;
                }
            }

            if (wantCpu && (cPkg ?? cVal).HasValue) cpuTemp = (int)Math.Round((cPkg ?? cVal)!.Value);
            if (wantRam && rVal.HasValue) ramTemp = (int)Math.Round(rVal.Value);
            if (wantGpu && gVal.HasValue) gpuTemp = (int)Math.Round(gVal.Value);

            return cpuTemp.HasValue || ramTemp.HasValue || gpuTemp.HasValue;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pBase != IntPtr.Zero) UnmapViewOfFile(pBase);
            CloseHandle(hMap);
        }
    }

    private bool TryReadLhmWmi(
        bool wantCpu,
        bool wantRam,
        bool wantGpu,
        out int? cpuTemp,
        out int? ramTemp,
        out int? gpuTemp)
    {
        cpuTemp = null;
        ramTemp = null;
        gpuTemp = null;

        DateTime now = DateTime.UtcNow;
        if (_activeWmiNamespace == null && (now - _lastWmiCheckUtc).TotalSeconds < 20)
        {
            return false;
        }
        _lastWmiCheckUtc = now;

        string[] namespaces = _activeWmiNamespace != null
            ? new[] { _activeWmiNamespace }
            : new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" };

        foreach (string ns in namespaces)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(ns, "SELECT Name, Identifier, Value FROM Sensor WHERE SensorType='Temperature'");
                using var results = searcher.Get();
                bool anyRow = false;

                double? cpuPkg = null, cpuCoreMax = null;
                double? maxRam = null;
                double? maxGpu = null;

                foreach (ManagementObject obj in results)
                {
                    anyRow = true;
                    string name = obj["Name"]?.ToString() ?? "";
                    string id = obj["Identifier"]?.ToString() ?? "";
                    if (obj["Value"] == null) continue;
                    double val = Convert.ToDouble(obj["Value"], CultureInfo.InvariantCulture);
                    if (val < 5.0 || val > 135.0) continue;

                    if (wantCpu && id.Contains("cpu", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase)) continue;
                        if (name.Contains("Package", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Core Max", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!cpuPkg.HasValue || val > cpuPkg.Value) cpuPkg = val;
                        }
                        else if (!cpuCoreMax.HasValue || val > cpuCoreMax.Value)
                        {
                            cpuCoreMax = val;
                        }
                    }
                    else if (wantRam && !IsStaticThermalMetadataName(name) &&
                                         (id.Contains("ram", StringComparison.OrdinalIgnoreCase) ||
                                          id.Contains("memory", StringComparison.OrdinalIgnoreCase) ||
                                          name.Contains("DIMM", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!maxRam.HasValue || val > maxRam.Value) maxRam = val;
                    }
                    else if (wantGpu && id.Contains("gpu", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name.Contains("Core", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("Edge", StringComparison.OrdinalIgnoreCase) ||
                            name.Contains("GPU", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!maxGpu.HasValue || val > maxGpu.Value) maxGpu = val;
                        }
                    }
                }

                if (anyRow)
                {
                    _activeWmiNamespace = ns;
                    if (wantCpu && (cpuPkg ?? cpuCoreMax).HasValue) cpuTemp = (int)Math.Round((cpuPkg ?? cpuCoreMax)!.Value);
                    if (wantRam && maxRam.HasValue) ramTemp = (int)Math.Round(maxRam.Value);
                    if (wantGpu && maxGpu.HasValue) gpuTemp = (int)Math.Round(maxGpu.Value);
                    return cpuTemp.HasValue || ramTemp.HasValue || gpuTemp.HasValue;
                }
            }
            catch
            {
                if (_activeWmiNamespace == ns) _activeWmiNamespace = null;
            }
        }

        return false;
    }

    private static string ReadNullTerminatedAnsi(IntPtr ptr, int maxBytes, byte[]? reuseBuffer = null)
    {
        int size = Math.Min(maxBytes, 65536);
        byte[] buffer = reuseBuffer != null && reuseBuffer.Length >= size ? reuseBuffer : new byte[size];
        Marshal.Copy(ptr, buffer, 0, size);
        int len = Array.IndexOf(buffer, (byte)0, 0, size);
        if (len < 0) len = size;
        return len == 0 ? "" : Encoding.Latin1.GetString(buffer, 0, len);
    }

    private void ReleaseLhmEngine()
    {
        if (_lhmComputer != null)
        {
            try { _lhmComputer.Close(); } catch { }
            _lhmComputer = null;
        }
        if (_intelMsr != null)
        {
            try { _intelMsr.Close(); } catch { }
            _intelMsr = null;
        }
        _intelMsrInitAttempted = false;
        if (_amdSmn != null)
        {
            try { _amdSmn.Close(); } catch { }
            _amdSmn = null;
        }
        _amdSmnInitAttempted = false;
        _lhmInitAttempted = false;
        _lhmCpuEnabled = false;
        _lhmMemoryEnabled = false;
        _cachedLhmRamTempC = null;
        _ramSampleCounter = 0;
        _directSpdProbed = false;
        _directSpdSensors.Clear();
    }

    private void ReleaseLhmGpuEngine()
    {
        if (_lhmGpuComputer != null)
        {
            try { _lhmGpuComputer.Close(); } catch { }
            _lhmGpuComputer = null;
        }
        _lhmGpuInitAttempted = false;
    }

    private void WriteDiagnosticSnapshot(bool isAdmin, bool hasPawnIo, bool pawnIoReady)
    {
        try
        {
            var (vendor, family) = GetCpuVendorAndFamily();
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CleanTB");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "thermal.log");
            string ver = typeof(ThermalMonitor).Assembly.GetName().Version?.ToString() ?? "unknown";
            string line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} v={ver} cpu={vendor} fam=0x{family:X} admin={isAdmin} pawnInstalled={hasPawnIo} pawnReady={pawnIoReady} lhmErr=\"{_lhmLastError ?? "none"}\" tzUnavail={_tzUnavailable}/{_tzHpUnavailable}{Environment.NewLine}";
            File.WriteAllText(logPath, line);
        }
        catch { }
    }

    public void ShutdownAll()
    {
        lock (_lock)
        {
            if (_disposed) return;

            ReleaseLhmEngine();
            ReleaseLhmGpuEngine();
            _forceCpuOnlyLhm = false;
            _ramNoSensorConfirmed = false;
            _cpuSensorFound = false;
            _lhmRetryCount = 0;
            _lhmGpuFailCount = 0;
            _lhmGpuUnavailable = false;
            _thermalDiagLogged = false;

            if (_nvAvailable && _nvUnload != null)
            {
                try { _nvUnload(); } catch { }
                _nvAvailable = false;
                _nvChecked = false;
                _nvRetryCount = 0;
                _nvEnumGpus = null;
                _nvGetThermal = null;
                _nvUnload = null;
            }

            if (_adlAvailable && _adlContext != IntPtr.Zero)
            {
                try { ADL2_Main_Control_Destroy(_adlContext); } catch { }
                _adlContext = IntPtr.Zero;
                _adlAvailable = false;
                _adlChecked = false;
            }

            if (_d3dAdaptersPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_d3dAdaptersPtr); _d3dAdaptersPtr = IntPtr.Zero; _d3dAdaptersCap = 0; }
            if (_d3dTypePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_d3dTypePtr); _d3dTypePtr = IntPtr.Zero; }
            if (_d3dPerfPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_d3dPerfPtr); _d3dPerfPtr = IntPtr.Zero; }
            if (_nvBufPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_nvBufPtr); _nvBufPtr = IntPtr.Zero; }
            if (_tzPdhBuffer != IntPtr.Zero) { Marshal.FreeHGlobal(_tzPdhBuffer); _tzPdhBuffer = IntPtr.Zero; _tzPdhBufferSize = 0; }
            if (_hTzQuery != IntPtr.Zero) { try { PdhCloseQuery(_hTzQuery); } catch { } _hTzQuery = IntPtr.Zero; _hTzCounter = IntPtr.Zero; _tzInitialized = false; }
            if (_hTzHpQuery != IntPtr.Zero) { try { PdhCloseQuery(_hTzHpQuery); } catch { } _hTzHpQuery = IntPtr.Zero; _hTzHpCounter = IntPtr.Zero; _tzHpInitialized = false; }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;

            ReleaseLhmEngine();
            ReleaseLhmGpuEngine();

            if (_d3dAdaptersPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_d3dAdaptersPtr); _d3dAdaptersPtr = IntPtr.Zero; }
            if (_d3dTypePtr != IntPtr.Zero) { Marshal.FreeHGlobal(_d3dTypePtr); _d3dTypePtr = IntPtr.Zero; }
            if (_d3dPerfPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_d3dPerfPtr); _d3dPerfPtr = IntPtr.Zero; }
            if (_nvBufPtr != IntPtr.Zero) { Marshal.FreeHGlobal(_nvBufPtr); _nvBufPtr = IntPtr.Zero; }
            if (_tzPdhBuffer != IntPtr.Zero) { Marshal.FreeHGlobal(_tzPdhBuffer); _tzPdhBuffer = IntPtr.Zero; _tzPdhBufferSize = 0; }
            if (_hTzQuery != IntPtr.Zero) { try { PdhCloseQuery(_hTzQuery); } catch { } _hTzQuery = IntPtr.Zero; _hTzCounter = IntPtr.Zero; }
            if (_hTzHpQuery != IntPtr.Zero) { try { PdhCloseQuery(_hTzHpQuery); } catch { } _hTzHpQuery = IntPtr.Zero; _hTzHpCounter = IntPtr.Zero; }

            if (_nvAvailable && _nvUnload != null)
            {
                try { _nvUnload(); } catch { }
                _nvAvailable = false;
            }

            if (_adlAvailable && _adlContext != IntPtr.Zero)
            {
                try { ADL2_Main_Control_Destroy(_adlContext); } catch { }
                _adlContext = IntPtr.Zero;
                _adlAvailable = false;
            }
        }
    }
}
