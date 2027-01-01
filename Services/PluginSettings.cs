using System.IO;
using System.Text.Json;

namespace ClassIsland.UniversityWallpaper.Services;

public sealed class PluginSettings
{
    private readonly string _filePath;
    public PluginSettings(string configFolder)
    {
        ConfigFolder = configFolder;
        _filePath = Path.Combine(configFolder, "settings.json");
        Directory.CreateDirectory(configFolder);
        if (File.Exists(_filePath))
        {
            try
            {
                var saved = JsonSerializer.Deserialize<PluginSettingsData>(File.ReadAllText(_filePath));
                if (saved is not null) Data = saved;
            }
            catch { }
        }
    }

    public string ConfigFolder { get; }
    public PluginSettingsData Data { get; private set; } = new();

    public void Save()
    {
        var temp = _filePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, _filePath, true);
    }
}

public sealed class PluginSettingsData
{
    public bool AutomaticWallpaperEnabled { get; set; } = true;
    public int RefreshIntervalHours { get; set; } = 24;\n    public DateTime? LastContentRefreshUtc { get; set; }
    public string PreferredLanguage { get; set; } = "zh";
}
