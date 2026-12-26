using System;
using System.IO;
using System.Text.Json;

namespace CleanTB;

public enum TaskbarMode
{
    Clear = 0,
    Blur = 1,
    Acrylic = 2,
    TintedDark = 3,
    TintedLight = 4,
    Normal = 5
}

public enum StatsPosition
{
    Right = 0,
    Left = 1
}

public class AppConfig
{
    public TaskbarMode Mode { get; set; } = TaskbarMode.Clear;
    public bool HideBorder { get; set; } = true;
    public bool RunAtStartup { get; set; } = true;

    // Hardware Stats Display Settings
    public bool ShowHardwareStats { get; set; } = true;
    public StatsPosition StatsPosition { get; set; } = StatsPosition.Left;
    public bool ShowDownloadSpeed { get; set; } = true;
    public bool ShowUploadSpeed { get; set; } = false;
    public bool ShowNetArrows { get; set; } = false;
    public bool ShowCpu { get; set; } = true;
    public bool ShowRam { get; set; } = true;
    public bool ShowGpu { get; set; } = true;
    public bool ShowCpuTemp { get; set; } = true;
    public bool ShowRamTemp { get; set; } = true;
    public bool ShowGpuTemp { get; set; } = true;
    public bool UseFahrenheit { get; set; } = false;
    public bool UseBitsPerSecond { get; set; } = true;
    public bool ThermalWarningAccents { get; set; } = true;
    public bool StatsClickThrough { get; set; } = false;
    public int? StatsCustomX { get; set; } = null;
    public int? StatsCustomY { get; set; } = null;
    public bool? FlyoutDarkTheme { get; set; } = null;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool NeedsElevationForTemps => ShowHardwareStats && ((ShowCpu && ShowCpuTemp) || (ShowRam && ShowRamTemp));

    [System.Text.Json.Serialization.JsonIgnore]
    public bool AnyTempEnabled => ShowHardwareStats && ((ShowCpu && ShowCpuTemp) || (ShowRam && ShowRamTemp) || (ShowGpu && ShowGpuTemp));

    // Backwards compatibility for legacy config.json with ShowDownloadOnly
    public bool? ShowDownloadOnly
    {
        get => null;
        set
        {
            if (value.HasValue)
            {
                ShowDownloadSpeed = true;
            }
        }
    }

    // Peripheral Battery HUD Settings
    public bool ShowBatteryStats { get; set; } = true;
    public StatsPosition BatteryPosition { get; set; } = StatsPosition.Right;
    public int? BatteryCustomX { get; set; } = null;
    public int? BatteryCustomY { get; set; } = null;
    public bool ShowBatteryHeadphones { get; set; } = true;
    public bool ShowBatteryMouse { get; set; } = true;
    public bool ShowBatteryKeyboard { get; set; } = true;
    public bool ShowBatteryController { get; set; } = true;
    public bool ShowBatteryOther { get; set; } = true;
    public bool BatteryPreviewMode { get; set; } = false;

    // Taskbar Media Player Controls HUD Settings
    public bool ShowMediaControls { get; set; } = true;
    public StatsPosition MediaPosition { get; set; } = StatsPosition.Left;
    public bool MediaShowDurationBar { get; set; } = true;
    public bool MediaAutoHideIdle { get; set; } = false;
    public int? MediaCustomX { get; set; } = null;
    public int? MediaCustomY { get; set; } = null;

    // Automatic Update Check
    public bool AutoCheckUpdates { get; set; } = true;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly string LegacyConfigPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "config.json"
    );

    private static string ConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CleanTB"
    );

    private static string ConfigPath => Path.Combine(ConfigDir, "config.json");
    private static string BackupConfigPath => Path.Combine(ConfigDir, "config.json.bak");

    private static AppConfig? TryReadConfig(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public static AppConfig Load()
    {
        try
        {
            if (TryReadConfig(ConfigPath) is AppConfig primary)
            {
                return primary;
            }

            if (TryReadConfig(BackupConfigPath) is AppConfig backup)
            {
                backup.Save();
                return backup;
            }

            string? userExeDir = Path.GetDirectoryName(Program.GetUserExecutablePath());
            if (!string.IsNullOrEmpty(userExeDir))
            {
                string nextToUserExe = Path.Combine(userExeDir, "config.json");
                if (TryReadConfig(nextToUserExe) is AppConfig portableCfg)
                {
                    portableCfg.Save();
                    try { File.Delete(nextToUserExe); } catch { }
                    return portableCfg;
                }
            }

            if (TryReadConfig(LegacyConfigPath) is AppConfig legacyCfg)
            {
                legacyCfg.Save();
                try { File.Delete(LegacyConfigPath); } catch { }
                return legacyCfg;
            }
        }
        catch { }
        return new AppConfig();
    }

    public void Save()
    {
        try
        {
            string dir = ConfigDir;
            Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(this, JsonOptions);

            string tmpPath = Path.Combine(dir, $"config.{Environment.ProcessId}.tmp");
            File.WriteAllText(tmpPath, json);

            // Preserve last known good config as .bak before atomic swap
            if (File.Exists(ConfigPath))
            {
                try { File.Copy(ConfigPath, BackupConfigPath, overwrite: true); } catch { }
            }

            File.Move(tmpPath, ConfigPath, overwrite: true);

            if (!File.Exists(BackupConfigPath))
            {
                try { File.Copy(ConfigPath, BackupConfigPath, overwrite: true); } catch { }
            }
        }
        catch { }
    }
}
