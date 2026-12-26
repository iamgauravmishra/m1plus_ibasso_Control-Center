using System.IO;
using System.Text.Json;
using IOPath = System.IO.Path;

namespace DC07Pro.Wpf;

internal sealed record AppSettings(bool RunAtStartup, bool MinimizeToTray, bool ShowOnDeviceDetected, int? Dc07Balance = null, string? ShanlingHost = null,
    HeadphoneProfile[]? Dc07Profiles = null, int? Dc07VolumeLimit = null, string? VolumeKeyTarget = null,
    string? Theme = null, int? Dc07MutedVolume = null, bool? AlwaysShowTrayIcon = null,
    bool? ShanlingAutoConnect = null)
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

// Volume and Spdif were added in 9.9. Profiles saved by 9.8 have them as null and keep
// the 9.8 behaviour: volume drops to 0 for a higher gain and is otherwise left alone.
internal sealed record HeadphoneProfile(string Name, int Filter, bool HpFilter, int Gain, int Balance, int? VolumeLimit,
    int? Volume = null, int? Spdif = null);
