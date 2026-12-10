using System.IO;
using System.Text.Json;
using IOPath = System.IO.Path;

namespace DC07Pro.Wpf;

internal sealed record AppSettings(bool RunAtStartup, bool MinimizeToTray, bool ShowOnDeviceDetected, int? Dc07Balance = null, string? ShanlingHost = null,
    HeadphoneProfile[]? Dc07Profiles = null, int? Dc07VolumeLimit = null, string? VolumeKeyTarget = null,
    string? Theme = null)
{
    private static string SettingsPath => IOPath.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DAC Control Center", "settings.json");
    public static AppSettings Load()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)) ?? new(false, true, true); }
        catch { return new(false, true, true); }
    }
    public void Save()
    {
        string path = SettingsPath;
        Directory.CreateDirectory(IOPath.GetDirectoryName(path)!);
        string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { File.Delete(temporaryPath); }
    }

}

internal sealed record HeadphoneProfile(string Name, int Filter, bool HpFilter, int Gain, int Balance, int? VolumeLimit);
