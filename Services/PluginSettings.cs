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
        // Migrate existing installations that already fetched campus resources before
        // the explicit first-pull gate was introduced.
        var migratedInitialPull = false;
        if (!Data.InitialResourcePullCompleted && HasExistingPairedWallpaper(configFolder))
        {
            Data.InitialResourcePullCompleted = true;
            migratedInitialPull = true;
        }

        Data.Sources ??= new List<SourceDefinition>();
        if (Data.Sources.Count == 0)
        {
            Data.Sources.Add(new SourceDefinition { Name = "Wikimedia Commons（可选）", Kind = "builtin", Endpoint = "https://commons.wikimedia.org/w/api.php", Enabled = false, IsBuiltIn = true, Order = 100 });
        }
        // Existing installations must explicitly accept the special-source disclaimer
        // before any undocumented/non-redistributable source is enabled.
        var migratedSpecialConsent = false;
        if (Data.EnablePersonalUseOfficialImages && !Data.SpecialResourceDisclaimerAccepted)
        {
            Data.EnablePersonalUseOfficialImages = false;
            migratedSpecialConsent = true;
        }
        if (migratedInitialPull || migratedSpecialConsent) Save();
    }

    private static bool HasExistingPairedWallpaper(string configFolder)
    {
        var folder = Path.Combine(configFolder, "Wallpapers");
        if (!Directory.Exists(folder)) return false;
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            if (Path.GetExtension(path).ToLowerInvariant() is not (".jpg" or ".jpeg" or ".png" or ".bmp"))
                continue;
            var metadataPath = Path.ChangeExtension(path, ".source.json");
            try
            {
                if (!File.Exists(metadataPath) || new FileInfo(path).Length == 0 ||
                    new FileInfo(metadataPath).Length == 0 || new FileInfo(metadataPath).Length > 1024 * 1024)
                    continue;
                using var metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
                if (metadata.RootElement.ValueKind == JsonValueKind.Object)
                    return true;
            }
            catch { /* Ignore incomplete or corrupt legacy resource pairs. */ }
        }
        return false;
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
    public int RefreshIntervalHours { get; set; } = 24;
    public DateTime? LastContentRefreshUtc { get; set; }
    // Automatic resource refresh is enabled only after the user completes the first manual pull.
    public bool InitialResourcePullCompleted { get; set; } = false;
    public string PreferredLanguage { get; set; } = "zh";
    // Disabled by default so a mainland-first install never waits on international endpoints.
    public bool EnableInternationalSources { get; set; } = false;
    // Official provincial admissions portals are scanned incrementally for university profile links.
    public bool EnableProvincialAdmissionsSources { get; set; } = true;
    // User-approved local-only use of public university/admissions-page images; never redistribute.
    public bool EnablePersonalUseOfficialImages { get; set; } = false;
    public bool SpecialResourceDisclaimerAccepted { get; set; } = false;
    public bool UsePersonalUseSourcesNextRefresh { get; set; } = true;
    // University categories are independently selectable; 985 takes precedence over 211.
    public bool Show985Universities { get; set; } = true;
    public bool Show211Universities { get; set; } = true;
    public bool ShowOtherUniversities { get; set; } = true;
    // Remote GitHub configuration is opt-out; disabling it uses only local/bundled configuration.
    public bool RemoteConfigurationEnabled { get; set; } = true;
    public bool EnableSubjectProminence { get; set; } = true;
    public string TextLayoutMode { get; set; } = "auto";
    public bool TextPositionLocked { get; set; }
    public double ManualTextPositionX { get; set; } = 0.04;
    public double ManualTextPositionY { get; set; } = 0.60;
    // 0 = full glass, 1 = medium, 2 = light.
    public int GlassStrength { get; set; } = 1;
    public List<SourceDefinition> Sources { get; set; } = new();
}

public sealed class SourceDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "自定义来源";
    // website: HTML/OpenGraph; feed: RSS/Atom; json: JSON API; builtin: built-in provider.
    public string Kind { get; set; } = "website";
    public string Endpoint { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool IsBuiltIn { get; set; }
    public int Order { get; set; }
    // JSON property paths (dot-separated); RSS/HTML use standard metadata extraction.
    public string ImageUrlPath { get; set; } = "image";
    public string TitlePath { get; set; } = "title";
    public string LicensePath { get; set; } = "license";
    public string ArtistPath { get; set; } = "author";
    public string LicenseUrlPath { get; set; } = "licenseUrl";
    public string SourcePagePath { get; set; } = "url";
    // Custom sources are strict by default: a recognized open license is mandatory.
    public bool TrustUserAuthorizedContent { get; set; }
}
