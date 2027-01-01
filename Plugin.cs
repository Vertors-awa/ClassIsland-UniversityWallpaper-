using System.IO;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.UniversityWallpaper.Services;
using ClassIsland.UniversityWallpaper.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClassIsland.UniversityWallpaper;

[PluginEntrance]
public sealed class Plugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        Directory.CreateDirectory(Path.Combine(PluginConfigFolder, "Wallpapers"));
        Directory.CreateDirectory(Path.Combine(PluginConfigFolder, "Cache"));
        services.AddSingleton(new PluginOptions(PluginConfigFolder));
        services.AddSingleton<PluginSettings>();
        services.AddSingleton<CampusContentService>();
        services.AddSingleton<LessonWallpaperService>();
        services.AddHostedService(provider => provider.GetRequiredService<LessonWallpaperService>());
        services.AddSettingsPage<SettingsPage>();
    }
}

public sealed record PluginOptions(string ConfigFolder);
