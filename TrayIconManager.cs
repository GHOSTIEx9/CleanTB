using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CleanTB;

public class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly FluentFlyoutForm _flyout;
    private readonly TaskbarController _controller;
    private readonly AppConfig _config;
    private readonly TaskbarMessageListener _listener;
    private readonly FullscreenWatcher _fullscreenWatcher;
    private readonly HardwareMonitor _hardwareMonitor;
    private readonly PeripheralBatteryMonitor _batteryMonitor;
    private readonly MediaControlService _mediaService;
    private readonly TaskbarStatsOverlay _statsOverlay;
    private readonly TaskbarBatteryOverlay _batteryOverlay;
    private readonly TaskbarMediaOverlay _mediaOverlay;

    private bool _cachedScheduledTaskEnabled;
    private bool _autoPawnIoAttempted;
    private System.Windows.Forms.Timer? _autoUpdateTimer;
    private System.Windows.Forms.Timer? _tapRetryTimer;
    private int _tapRetryAttempts;

    public TrayIconManager(TaskbarController controller, AppConfig config)
    {
        _controller = controller;
        _config = config;

        _fullscreenWatcher = new FullscreenWatcher();
        _hardwareMonitor = new HardwareMonitor(_config);
        _batteryMonitor = new PeripheralBatteryMonitor(_config);
        _mediaService = new MediaControlService(_config);

        Action<Point> openFlyoutAt = pt => _flyout?.ShowNearPoint(pt);
        _batteryOverlay = new TaskbarBatteryOverlay(_config, _batteryMonitor, _fullscreenWatcher, openFlyoutAt);
        _statsOverlay = new TaskbarStatsOverlay(_config, _hardwareMonitor, _fullscreenWatcher, openFlyoutAt, _batteryOverlay);
        _mediaOverlay = new TaskbarMediaOverlay(_config, _mediaService, _fullscreenWatcher, openFlyoutAt);

        _batteryOverlay.SetStatsOverlay(_statsOverlay);
        _batteryOverlay.SetMediaOverlay(_mediaOverlay);
        _statsOverlay.SetMediaOverlay(_mediaOverlay);
        _mediaOverlay.SetPeerOverlays(_statsOverlay, _batteryOverlay);
        _mediaOverlay.LayoutChanged += () =>
        {
            _statsOverlay.UpdateDockPosition(force: true);
            _batteryOverlay.UpdateDockPosition(force: true);
        };

        _flyout = new FluentFlyoutForm(_config, BuildFlyoutCallbacks());

        _notifyIcon = new NotifyIcon
        {
            Icon = CreateCleanIcon(),
            Text = $"CleanTB: {_config.Mode}",
            Visible = true
        };

        _notifyIcon.MouseClick += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                var nextMode = (_config.Mode == TaskbarMode.Clear) ? TaskbarMode.Normal : TaskbarMode.Clear;
                SetMode(nextMode);
            }
        };

        _notifyIcon.MouseUp += (s, e) =>
        {
            if (e.Button == MouseButtons.Right)
            {
                _flyout.ToggleNearTray();
            }
        };

        if (_config.ShowBatteryStats)
        {
            _batteryOverlay.CheckVisibilityAndRender();
        }

        if (_config.ShowHardwareStats)
        {
            _statsOverlay.CheckVisibilityAndRender();
        }

        if (_config.ShowMediaControls)
        {
            _mediaOverlay.CheckVisibilityAndRender();
        }

        // Window message listener for TaskbarCreated, DisplayChange, and DeviceChange (instant wireless plug/unplug)
        _listener = new TaskbarMessageListener(
            onRefreshNeeded: () =>
            {
                _controller.ApplyAppearance(_config.Mode, _config.HideBorder);
                ReassertOverlaysOnTop();
            },
            onDeviceChange: () =>
            {
                _batteryMonitor.ForceRefresh();
            }
        );

        // Apply saved configuration on startup
        _cachedScheduledTaskEnabled = QueryScheduledTaskExists();
        EnsureCorrectStartupPath();
        if (_config.RunAtStartup && !IsStartupEnabled())
        {
            SetStartupRegistry(true);
        }
        UpdateTrayTooltip();
        _controller.ApplyAppearance(_config.Mode, _config.HideBorder);
        ReassertOverlaysOnTop();

        // Retry TAP injection automatically if Explorer XAML taskbar wasn't ready at cold login
        if (!_controller.IsConnected)
        {
            _tapRetryTimer = new System.Windows.Forms.Timer { Interval = 2500 };
            _tapRetryTimer.Tick += (s, e) =>
            {
                _tapRetryAttempts++;
                _controller.ApplyAppearance(_config.Mode, _config.HideBorder);
                ReassertOverlaysOnTop();

                if (_controller.IsConnected || _tapRetryAttempts >= 3)
                {
                    _tapRetryTimer?.Stop();
                    _tapRetryTimer?.Dispose();
                    _tapRetryTimer = null;
                }
                else
                {
                    _tapRetryTimer!.Interval = 6000;
                }
            };
            _tapRetryTimer.Start();
        }

        if (_config.NeedsElevationForTemps &&
            ThermalMonitor.IsRunningAsAdministrator() &&
            (!ThermalMonitor.IsPawnIoInstalled() || !ThermalMonitor.IsPawnIoVersionSupported() || !ThermalMonitor.EnsurePawnIoDriverRunning()) &&
            _hardwareMonitor.ThermalStatus != ThermalAccessStatus.ExternalBridge)
        {
            _ = AutoInstallEmbeddedPawnIoOnStartupAsync();
        }

        if (_config.AutoCheckUpdates)
        {
            // Delay background check by 6 seconds so CleanTB boots instantly without network waiting
            _autoUpdateTimer = new System.Windows.Forms.Timer { Interval = 6000 };
            _autoUpdateTimer.Tick += async (s, e) =>
            {
                _autoUpdateTimer.Stop();
                _autoUpdateTimer.Dispose();
                _autoUpdateTimer = null;
                await UpdateManager.CheckForUpdatesAsync(_config, isManualCheck: false);
            };
            _autoUpdateTimer.Start();
        }
    }

    private FlyoutCallbacks BuildFlyoutCallbacks()
    {
        return new FlyoutCallbacks(
            SetMode: SetMode,
            ToggleHideBorder: () =>
            {
                _config.HideBorder = !_config.HideBorder;
                _config.Save();
                _controller.ApplyAppearance(_config.Mode, _config.HideBorder);
                ReassertOverlaysOnTop();
            },
            ToggleHardwareStats: () =>
            {
                _config.ShowHardwareStats = !_config.ShowHardwareStats;
                _config.Save();
                if (_config.ShowHardwareStats)
                {
                    _statsOverlay.Show();
                    _statsOverlay.CheckVisibilityAndRender();
                }
                else
                {
                    _statsOverlay.Hide();
                }
            },
            SetStatsDock: side => _statsOverlay.SetDockPosition(side),
            ToggleDownloadSpeed: () =>
            {
                _config.ShowDownloadSpeed = !_config.ShowDownloadSpeed;
                _config.Save();
                _statsOverlay.CheckVisibilityAndRender();
            },
            ToggleUploadSpeed: () =>
            {
                _config.ShowUploadSpeed = !_config.ShowUploadSpeed;
                _config.Save();
                _statsOverlay.CheckVisibilityAndRender();
            },
            ToggleNetArrows: () =>
            {
                _config.ShowNetArrows = !_config.ShowNetArrows;
                _config.Save();
                _statsOverlay.CheckVisibilityAndRender();
            },
            SetUseBitsPerSecond: useBps =>
            {
                if (_config.UseBitsPerSecond != useBps)
                {
                    _config.UseBitsPerSecond = useBps;
                    _config.Save();
                    _statsOverlay.CheckVisibilityAndRender();
                }
            },
            ToggleCpu: () =>
            {
                _config.ShowCpu = !_config.ShowCpu;
                _config.Save();
                _statsOverlay.CheckVisibilityAndRender();
            },
            ToggleRam: () =>
            {
                _config.ShowRam = !_config.ShowRam;
                _config.Save();
                _statsOverlay.CheckVisibilityAndRender();
            },
            ToggleGpu: () =>
            {
                _config.ShowGpu = !_config.ShowGpu;
                _config.Save();
                _hardwareMonitor.TriggerRefresh();
                _statsOverlay.CheckVisibilityAndRender();
            },
            ToggleCpuTemp: () =>
            {
                _config.ShowCpuTemp = !_config.ShowCpuTemp;
                _config.Save();
                if (_config.ShowCpuTemp) _hardwareMonitor.ResetAllSensorProbes();
                _hardwareMonitor.TriggerRefresh();
                _statsOverlay.CheckVisibilityAndRender();
                _ = HandleDirectSensorLifecycleChangeAsync(justEnabled: _config.ShowCpuTemp);
            },
            ToggleRamTemp: () =>
            {
                _config.ShowRamTemp = !_config.ShowRamTemp;
                _config.Save();
                if (_config.ShowRamTemp) _hardwareMonitor.ResetRamSensorProbe();
                _hardwareMonitor.TriggerRefresh();
                _statsOverlay.CheckVisibilityAndRender();
                _ = HandleDirectSensorLifecycleChangeAsync(justEnabled: _config.ShowRamTemp);
            },
            ToggleGpuTemp: () =>
            {
                _config.ShowGpuTemp = !_config.ShowGpuTemp;
                _config.Save();
                if (_config.ShowGpuTemp) _hardwareMonitor.ResetAllSensorProbes();
                _hardwareMonitor.TriggerRefresh();
                _statsOverlay.CheckVisibilityAndRender();
            },
            ToggleThermalAccents: () =>
            {
                _config.ThermalWarningAccents = !_config.ThermalWarningAccents;
                _config.Save();
                _statsOverlay.CheckVisibilityAndRender();
            },
            SetUseFahrenheit: useF =>
            {
                if (_config.UseFahrenheit != useF)
                {
                    _config.UseFahrenheit = useF;
                    _config.Save();
                    _statsOverlay.RefreshLayoutMetrics();
                }
            },
            GetThermalStatus: () => _hardwareMonitor.ThermalStatus,
            OnTempStatusClick: () => { _ = HandleTempStatusClickAsync(); },
            ToggleBatteryStats: () =>
            {
                _config.ShowBatteryStats = !_config.ShowBatteryStats;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
                _statsOverlay.UpdateDockPosition(force: true);
                _statsOverlay.CheckVisibilityAndRender();
            },
            SetBatteryDock: side => _batteryOverlay.SetDockPosition(side),
            ToggleBatteryHeadphones: () =>
            {
                _config.ShowBatteryHeadphones = !_config.ShowBatteryHeadphones;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
            },
            ToggleBatteryMouse: () =>
            {
                _config.ShowBatteryMouse = !_config.ShowBatteryMouse;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
            },
            ToggleBatteryKeyboard: () =>
            {
                _config.ShowBatteryKeyboard = !_config.ShowBatteryKeyboard;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
            },
            ToggleBatteryController: () =>
            {
                _config.ShowBatteryController = !_config.ShowBatteryController;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
            },
            ToggleBatteryOther: () =>
            {
                _config.ShowBatteryOther = !_config.ShowBatteryOther;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
            },
            ToggleBatteryPreview: () =>
            {
                _config.BatteryPreviewMode = !_config.BatteryPreviewMode;
                _config.Save();
                _batteryOverlay.CheckVisibilityAndRender();
            },
            ToggleMediaControls: () =>
            {
                _config.ShowMediaControls = !_config.ShowMediaControls;
                _config.Save();
                if (_config.ShowMediaControls) _mediaService.TriggerRefresh();
                _mediaOverlay.CheckVisibilityAndRender();
                _statsOverlay.UpdateDockPosition(force: true);
                _batteryOverlay.UpdateDockPosition(force: true);
            },
            SetMediaDock: side => _mediaOverlay.SetDockPosition(side),
            ToggleMediaDurationBar: () =>
            {
                _config.MediaShowDurationBar = !_config.MediaShowDurationBar;
                _config.Save();
                _mediaOverlay.CheckVisibilityAndRender();
            },
            ToggleMediaAutoHideIdle: () =>
            {
                _config.MediaAutoHideIdle = !_config.MediaAutoHideIdle;
                _config.Save();
                _mediaOverlay.CheckVisibilityAndRender();
                _statsOverlay.UpdateDockPosition(force: true);
                _batteryOverlay.UpdateDockPosition(force: true);
            },
            IsStartupEnabled: IsStartupEnabled,
            ToggleStartup: () =>
            {
                bool nextState = !IsStartupEnabled();
                _config.RunAtStartup = nextState;
                SetStartupRegistry(nextState);
                _config.Save();
            },
            ToggleAutoUpdate: () =>
            {
                _config.AutoCheckUpdates = !_config.AutoCheckUpdates;
                _config.Save();
            },
            OnCheckUpdates: () => { _ = UpdateManager.CheckForUpdatesAsync(_config, isManualCheck: true); },
            OnExitRequested: () =>
            {
                _controller.RestoreDefault();
                _statsOverlay.Hide();
                _batteryOverlay.Hide();
                _mediaOverlay.Hide();
                Application.Exit();
            }
        );
    }

    private void SetMode(TaskbarMode mode)
    {
        _config.Mode = mode;
        _config.Save();
        UpdateTrayTooltip();
        _controller.ApplyAppearance(_config.Mode, _config.HideBorder);
        ReassertOverlaysOnTop();
        _flyout.RefreshIfVisible();
    }

    private void UpdateTrayTooltip()
    {
        _notifyIcon.Text = $"CleanTB: {_config.Mode}";
    }

    private void ReassertOverlaysOnTop()
    {
        if (_config.ShowBatteryStats && !_batteryOverlay.IsDisposed)
        {
            _batteryOverlay.CheckVisibilityAndRender();
            _batteryOverlay.BringToTopMost();
        }
        if (_config.ShowMediaControls && !_mediaOverlay.IsDisposed)
        {
            _mediaOverlay.CheckVisibilityAndRender();
            _mediaOverlay.BringToTopMost();
        }
        if (_config.ShowHardwareStats && !_statsOverlay.IsDisposed)
        {
            _statsOverlay.CheckVisibilityAndRender();
            _statsOverlay.BringToTopMost();
        }

        // Explorer's DirectComposition and XAML tree updates asynchronously after setting taskbar appearance.
        // Schedule staggered re-assertions so HUD overlays stay on top across all modes (Blur, Acrylic, Tinted, Normal).
        int[] delays = { 50, 150, 300, 600 };
        foreach (int delay in delays)
        {
            Task.Delay(delay).ContinueWith(_ =>
            {
                if (!_batteryOverlay.IsDisposed) _batteryOverlay.BringToTopMost();
                if (!_statsOverlay.IsDisposed) _statsOverlay.BringToTopMost();
            });
        }
    }

    private bool IsStartupEnabled()
    {
        if (_cachedScheduledTaskEnabled) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            return key?.GetValue("CleanTB") != null;
        }
        catch { return false; }
    }

    private void SetStartupRegistry(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            string exePath = Program.GetUserExecutablePath();

            if (enable)
            {
                if (ThermalMonitor.IsRunningAsAdministrator() && CreateOrUpdateScheduledTask(exePath))
                {
                    key?.DeleteValue("CleanTB", false);
                    _cachedScheduledTaskEnabled = true;
                    return;
                }

                DeleteScheduledTask();
                _cachedScheduledTaskEnabled = false;
                key?.SetValue("CleanTB", $"\"{exePath}\"");
            }
            else
            {
                key?.DeleteValue("CleanTB", false);
                DeleteScheduledTask();
                _cachedScheduledTaskEnabled = false;
            }
        }
        catch { }
    }

    private void EnsureCorrectStartupPath()
    {
        try
        {
            bool isAdmin = ThermalMonitor.IsRunningAsAdministrator();
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true);
            var currentVal = key?.GetValue("CleanTB") as string;
            string exePath = Program.GetUserExecutablePath();

            if (!string.IsNullOrEmpty(currentVal))
            {
                if (isAdmin && CreateOrUpdateScheduledTask(exePath))
                {
                    key?.DeleteValue("CleanTB", false);
                    _cachedScheduledTaskEnabled = true;
                    return;
                }

                string expectedVal = $"\"{exePath}\"";
                if (!string.Equals(currentVal.Trim('\"'), exePath, StringComparison.OrdinalIgnoreCase))
                {
                    key?.SetValue("CleanTB", expectedVal);
                }
            }
            else if (isAdmin && _cachedScheduledTaskEnabled)
            {
                CreateOrUpdateScheduledTask(exePath);
            }
        }
        catch { }
    }

    private static bool QueryScheduledTaskExists()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Query /TN \"CleanTB\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(1500);
            return p?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool CreateOrUpdateScheduledTask(string exePath)
    {
        string? xmlPath = null;
        try
        {
            string exeDir = Path.GetDirectoryName(exePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            string escapedExe = System.Security.SecurityElement.Escape(exePath) ?? exePath;
            string escapedDir = System.Security.SecurityElement.Escape(exeDir) ?? exeDir;

            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <Triggers>\r\n" +
                "    <LogonTrigger>\r\n" +
                "      <Enabled>true</Enabled>\r\n" +
                "    </LogonTrigger>\r\n" +
                "  </Triggers>\r\n" +
                "  <Principals>\r\n" +
                "    <Principal id=\"Author\">\r\n" +
                "      <RunLevel>HighestAvailable</RunLevel>\r\n" +
                "    </Principal>\r\n" +
                "  </Principals>\r\n" +
                "  <Settings>\r\n" +
                "    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n" +
                "    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n" +
                "    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n" +
                "    <AllowHardTerminate>false</AllowHardTerminate>\r\n" +
                "    <StartWhenAvailable>true</StartWhenAvailable>\r\n" +
                "    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n" +
                "    <IdleSettings>\r\n" +
                "      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n" +
                "      <RestartOnIdle>false</RestartOnIdle>\r\n" +
                "    </IdleSettings>\r\n" +
                "    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n" +
                "    <Enabled>true</Enabled>\r\n" +
                "    <Hidden>false</Hidden>\r\n" +
                "    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n" +
                "    <WakeToRun>false</WakeToRun>\r\n" +
                "    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n" +
                "    <Priority>7</Priority>\r\n" +
                "    <RestartOnFailure>\r\n" +
                "      <Interval>PT1M</Interval>\r\n" +
                "      <Count>3</Count>\r\n" +
                "    </RestartOnFailure>\r\n" +
                "  </Settings>\r\n" +
                "  <Actions Context=\"Author\">\r\n" +
                "    <Exec>\r\n" +
                $"      <Command>{escapedExe}</Command>\r\n" +
                $"      <WorkingDirectory>{escapedDir}</WorkingDirectory>\r\n" +
                "    </Exec>\r\n" +
                "  </Actions>\r\n" +
                "</Task>\r\n";

            xmlPath = Path.Combine(Path.GetTempPath(), $"CleanTB_Task_{Environment.ProcessId}.xml");
            File.WriteAllText(xmlPath, xml, System.Text.Encoding.Unicode);

            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"CleanTB\" /XML \"{xmlPath}\" /F",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(3000);
            if (p?.ExitCode == 0) return true;

            using var pFallback = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Create /TN \"CleanTB\" /TR \"\\\"{exePath}\\\"\" /SC ONLOGON /RL HIGHEST /F",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            pFallback?.WaitForExit(3000);
            return pFallback?.ExitCode == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (!string.IsNullOrEmpty(xmlPath))
            {
                try { File.Delete(xmlPath); } catch { }
            }
        }
    }

    private static void DeleteScheduledTask()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Delete /TN \"CleanTB\" /F",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            p?.WaitForExit(2000);
        }
        catch { }
    }

    private async Task AutoInstallEmbeddedPawnIoOnStartupAsync()
    {
        if (_autoPawnIoAttempted) return;
        _autoPawnIoAttempted = true;

        await Task.Delay(250);
        if ((ThermalMonitor.IsPawnIoInstalled() && ThermalMonitor.IsPawnIoVersionSupported() && ThermalMonitor.EnsurePawnIoDriverRunning()) ||
            _hardwareMonitor.ThermalStatus == ThermalAccessStatus.ExternalBridge)
        {
            _hardwareMonitor.ResetAllSensorProbes();
            _hardwareMonitor.TriggerRefresh();
            _flyout.RefreshIfVisible();
            return;
        }

        if (await TryInstallPawnIoAsync())
        {
            _hardwareMonitor.ResetAllSensorProbes();
            _hardwareMonitor.TriggerRefresh();
            _flyout.RefreshIfVisible();
        }
    }

    private async Task HandleDirectSensorLifecycleChangeAsync(bool justEnabled)
    {
        if (!justEnabled) return;

        await Task.Delay(250);
        _flyout.RefreshIfVisible();
        if (_hardwareMonitor.ThermalStatus == ThermalAccessStatus.ExternalBridge)
        {
            return;
        }

        if (ThermalMonitor.IsRunningAsAdministrator() &&
            (!ThermalMonitor.IsPawnIoInstalled() || !ThermalMonitor.IsPawnIoVersionSupported() || !ThermalMonitor.EnsurePawnIoDriverRunning()))
        {
            if (await TryInstallPawnIoAsync())
            {
                _hardwareMonitor.ResetAllSensorProbes();
                _hardwareMonitor.TriggerRefresh();
                _flyout.RefreshIfVisible();
                return;
            }
        }

        if (!ThermalMonitor.IsRunningAsAdministrator() || !ThermalMonitor.IsPawnIoInstalled() || !ThermalMonitor.IsPawnIoVersionSupported())
        {
            await HandleTempStatusClickAsync();
        }
    }

    private async Task HandleTempStatusClickAsync()
    {
        bool isAdmin = ThermalMonitor.IsRunningAsAdministrator();
        bool hasValidPawnIo = ThermalMonitor.IsPawnIoInstalled() && ThermalMonitor.IsPawnIoVersionSupported();

        if (isAdmin && hasValidPawnIo && ThermalMonitor.EnsurePawnIoDriverRunning())
        {
            _hardwareMonitor.ResetAllSensorProbes();
            _hardwareMonitor.TriggerRefresh();
            _flyout.RefreshIfVisible();
            return;
        }

        _flyout.DismissFlyout();

        if (_hardwareMonitor.ThermalStatus == ThermalAccessStatus.ExternalBridge)
        {
            var bridgeRes = MessageBox.Show(
                "CPU/RAM temperatures are currently being read seamlessly via your running background hardware monitor.\n\n" +
                "Would you also like to enable standalone direct sensors (PawnIO driver + Administrator mode) so CleanTB can read CPU & RAM temperatures independently?",
                "CleanTB Temperature Sensors",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information
            );
            if (bridgeRes != DialogResult.Yes) return;
        }

        if (hasValidPawnIo && !isAdmin)
        {
            var res = MessageBox.Show(
                "GPU temperature works in standard mode, while Windows requires Administrator privileges to read CPU & RAM hardware sensors directly.\n\n" +
                "Restart CleanTB as Administrator now to unlock CPU & RAM temperatures?",
                "CleanTB - Unlock CPU & RAM Temperatures",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question
            );
            if (res == DialogResult.Yes)
            {
                RestartAsAdministrator();
            }
            return;
        }

        bool installed = await TryInstallPawnIoAsync();
        if (!installed)
        {
            installed = ThermalMonitor.IsPawnIoInstalled() && ThermalMonitor.EnsurePawnIoDriverRunning();
        }

        if (installed)
        {
            if (!ThermalMonitor.IsRunningAsAdministrator())
            {
                RestartAsAdministrator();
            }
            else
            {
                _hardwareMonitor.ResetAllSensorProbes();
                _hardwareMonitor.TriggerRefresh();
                _flyout.RefreshIfVisible();
            }
        }
        else
        {
            MessageBox.Show(
                "PawnIO driver setup was not completed. GPU temperature and Windows Thermal Zone CPU fallback will continue running normally.\n\nYou can retry anytime from the CleanTB settings flyout.",
                "CleanTB",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information
            );
        }
    }

    private static async Task<bool> RunPawnIoSetupExeAsync(string exePath, string arguments, bool isAdmin)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = arguments,
            UseShellExecute = !isAdmin,
            Verb = isAdmin ? "" : "runas",
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        });
        if (proc != null)
        {
            await proc.WaitForExitAsync();
            return proc.ExitCode == 0;
        }
        return false;
    }

    private static async Task<bool> TryInstallPawnIoAsync()
    {
        // Primary path: Install or repair directly from embedded signed PawnIO_setup.exe (zero downloads, zero prompts)
        try
        {
            using var resStream = typeof(TrayIconManager).Assembly.GetManifestResourceStream("CleanTB.PawnIO_setup.exe");
            if (resStream != null)
            {
                Directory.CreateDirectory(Program.AppDataDir);
                string tempExe = Path.Combine(Program.AppDataDir, "PawnIO_setup.exe");
                using (var fs = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await resStream.CopyToAsync(fs);
                }

                try
                {
                    bool isAdmin = ThermalMonitor.IsRunningAsAdministrator();
                    await RunPawnIoSetupExeAsync(tempExe, "-install -silent", isAdmin);
                    if (ThermalMonitor.IsPawnIoInstalled() && (!isAdmin || ThermalMonitor.EnsurePawnIoDriverRunning()))
                        return true;

                    // Repair path: if an older/broken PawnIO install prevented clean start, uninstall & reinstall
                    await RunPawnIoSetupExeAsync(tempExe, "-uninstall -silent", isAdmin);
                    await Task.Delay(300);
                    await RunPawnIoSetupExeAsync(tempExe, "-install -silent", isAdmin);
                    if (ThermalMonitor.IsPawnIoInstalled() && (!isAdmin || ThermalMonitor.EnsurePawnIoDriverRunning()))
                        return true;
                }
                finally
                {
                    try { File.Delete(tempExe); } catch { }
                }
            }
        }
        catch { }

        // Fallback 1: winget
        try
        {
            using var wg = Process.Start(new ProcessStartInfo
            {
                FileName = "winget.exe",
                Arguments = "install -e --id namazso.PawnIO --silent --accept-package-agreements --accept-source-agreements",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            });
            if (wg != null)
            {
                await wg.WaitForExitAsync();
                if (ThermalMonitor.IsPawnIoInstalled()) return true;
            }
        }
        catch { }

        // Fallback 2: Download official PawnIO_setup.exe from GitHub releases
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CleanTB-App", UpdateManager.CurrentVersion.ToString()));

            var resp = await client.GetAsync("https://api.github.com/repos/namazso/PawnIO.Setup/releases/latest");
            if (!resp.IsSuccessStatusCode) return false;

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            string setupUrl = "";

            if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    if (asset.TryGetProperty("name", out var nameProp))
                    {
                        string assetName = nameProp.GetString() ?? "";
                        if (assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                            asset.TryGetProperty("browser_download_url", out var urlProp))
                        {
                            setupUrl = urlProp.GetString() ?? "";
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrEmpty(setupUrl)) return false;

            Directory.CreateDirectory(Program.AppDataDir);
            string tempExe = Path.Combine(Program.AppDataDir, "PawnIO_setup.exe");
            byte[] installerBytes = await client.GetByteArrayAsync(setupUrl);
            await File.WriteAllBytesAsync(tempExe, installerBytes);

            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = tempExe,
                    Arguments = "-install -silent",
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (proc != null)
                {
                    await proc.WaitForExitAsync();
                }
            }
            finally
            {
                try { File.Delete(tempExe); } catch { }
            }

            return ThermalMonitor.IsPawnIoInstalled();
        }
        catch
        {
            return false;
        }
    }

    private void RestartAsAdministrator()
    {
        try
        {
            string? portablePath = Program.IsPortableEdition ? Program.ResolvePortableLauncherPath() : null;
            string extraArg = !string.IsNullOrEmpty(portablePath) ? $" --portable-exe \"{portablePath}\"" : string.Empty;

            var startInfo = new ProcessStartInfo
            {
                FileName = Application.ExecutablePath,
                Arguments = $"--wait-pid {Environment.ProcessId}{extraArg}",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            };
            Process.Start(startInfo);

            _controller.RestoreDefault();
            _statsOverlay.Hide();
            _batteryOverlay.Hide();
            _notifyIcon.Visible = false;
            Application.Exit();
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not restart CleanTB as Administrator:\n{ex.Message}",
                "CleanTB",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning
            );
        }
    }

    private static Icon? LoadLogoIcon(int width, int height)
    {
        try
        {
            string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "app.ico");
            if (File.Exists(icoPath))
            {
                return new Icon(icoPath, width, height);
            }
        }
        catch { }

        try
        {
            using var resStream = typeof(TrayIconManager).Assembly.GetManifestResourceStream("CleanTB.app.ico");
            if (resStream != null)
            {
                return new Icon(resStream, width, height);
            }
        }
        catch { }

        try
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exePath))
            {
                return Icon.ExtractAssociatedIcon(exePath);
            }
        }
        catch { }

        return null;
    }

    private static Icon CreateCleanIcon()
    {
        var loaded = LoadLogoIcon(32, 32);
        if (loaded != null) return loaded;

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var screenPen = new Pen(Color.FromArgb(180, 255, 255, 255), 1.5f);
            g.DrawRoundedRectangle(screenPen, 3, 3, 26, 26, 4, 4);

            using var dockBrush = new SolidBrush(Color.FromArgb(160, 0, 162, 237));
            g.FillRoundedRectangle(dockBrush, 6, 21, 20, 5, 2, 2);

            using var dotBrush = new SolidBrush(Color.White);
            g.FillEllipse(dotBrush, 9, 22.5f, 2, 2);
            g.FillEllipse(dotBrush, 15, 22.5f, 2, 2);
            g.FillEllipse(dotBrush, 21, 22.5f, 2, 2);
        }

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        _tapRetryTimer?.Stop();
        _tapRetryTimer?.Dispose();
        _tapRetryTimer = null;
        _autoUpdateTimer?.Stop();
        _autoUpdateTimer?.Dispose();
        _autoUpdateTimer = null;
        _flyout.Dispose();
        _statsOverlay.Hide();
        _statsOverlay.Dispose();
        _batteryOverlay.Hide();
        _batteryOverlay.Dispose();
        _mediaOverlay.Hide();
        _mediaOverlay.Dispose();
        _fullscreenWatcher.Dispose();
        _mediaService.Dispose();
        _hardwareMonitor.Dispose();
        _batteryMonitor.Dispose();
        _listener.Dispose();
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }

    private class TaskbarMessageListener : NativeWindow, IDisposable
    {
        [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        private readonly uint _wmTaskbarCreated;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DEVICECHANGE = 0x0219;
        private readonly Action _onRefreshNeeded;
        private readonly Action _onDeviceChange;

        public TaskbarMessageListener(Action onRefreshNeeded, Action onDeviceChange)
        {
            _onRefreshNeeded = onRefreshNeeded;
            _onDeviceChange = onDeviceChange;
            _wmTaskbarCreated = RegisterWindowMessage("TaskbarCreated");

            CreateHandle(new CreateParams
            {
                Caption = "CleanTB_Listener",
                Style = 0
            });
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == _wmTaskbarCreated || m.Msg == WM_DISPLAYCHANGE)
            {
                _onRefreshNeeded?.Invoke();
            }
            else if (m.Msg == WM_DEVICECHANGE)
            {
                _onDeviceChange?.Invoke();
            }
            base.WndProc(ref m);
        }

        public void Dispose()
        {
            DestroyHandle();
        }
    }
}

public static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics g, Brush brush, float x, float y, float width, float height, float radiusX, float radiusY)
    {
        using var path = CreateRoundedRectanglePath(x, y, width, height, radiusX);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(this Graphics g, Pen pen, float x, float y, float width, float height, float radiusX, float radiusY)
    {
        using var path = CreateRoundedRectanglePath(x, y, width, height, radiusX);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath CreateRoundedRectanglePath(float x, float y, float width, float height, float radius)
    {
        var path = new GraphicsPath();
        float diameter = radius * 2;
        path.AddArc(x, y, diameter, diameter, 180, 90);
        path.AddArc(x + width - diameter, y, diameter, diameter, 270, 90);
        path.AddArc(x + width - diameter, y + height - diameter, diameter, diameter, 0, 90);
        path.AddArc(x, y + height - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
