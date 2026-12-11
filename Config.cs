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

    // Automatic Update Check
    public bool AutoCheckUpdates { get; set; } = true;

    private static readonly string ConfigPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory,
        "config.json"
    );

    private static readonly string BackupConfigPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CleanTB",
        "config.json"
    );

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                string json = File.ReadAllText(ConfigPath);
                var config = JsonSerializer.Deserialize<AppConfig>(json);
                if (config != null) return config;
            }
            if (File.Exists(BackupConfigPath))
            {
                string json = File.ReadAllText(BackupConfigPath);
                var config = JsonSerializer.Deserialize<AppConfig>(json);
                if (config != null)
                {
                    config.Save();
                    return config;
                }
            }
        }
        catch { }
        return new AppConfig();
    }

    public void Save()
    {
        string json = string.Empty;
        try
        {
            json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(ConfigPath, json);
        }
        catch { }

        try
        {
            if (string.IsNullOrEmpty(json))
                json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            string? dir = Path.GetDirectoryName(BackupConfigPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(BackupConfigPath, json);
        }
        catch { }
    }
}
