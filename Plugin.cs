using System.IO;
using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.UniversityWallpaper.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
namespace ClassIsland.UniversityWallpaper;
[PluginEntrance]
public sealed class Plugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        Directory.CreateDirectory(Path.Combine(PluginConfigFolder, "Wallpapers"));
        services.AddSingleton(new PluginOptions(PluginConfigFolder));
        services.AddHostedService<LessonWallpaperService>();
    }
}
public sealed record PluginOptions(string ConfigFolder);