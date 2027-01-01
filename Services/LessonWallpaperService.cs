using System;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace ClassIsland.UniversityWallpaper.Services;
public sealed class LessonWallpaperService : IHostedService
{
    private readonly ILessonsService _lessons;
    private readonly ILogger<LessonWallpaperService> _logger;
    private readonly WallpaperController _wallpaper;
    private bool _showingPluginWallpaper;
    public LessonWallpaperService(ILessonsService lessons, PluginOptions options, ILogger<LessonWallpaperService> logger)
    {
        _lessons = lessons; _logger = logger;
        _wallpaper = new WallpaperController(options.ConfigFolder, logger);
    }
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lessons.PostMainTimerTicked += OnTimerTick;
        _lessons.CurrentTimeStateChanged += OnStateChanged;
        Synchronize();
        _logger.LogInformation("大学校园动态壁纸已启动。");
        return Task.CompletedTask;
    }
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _lessons.PostMainTimerTicked -= OnTimerTick;
        _lessons.CurrentTimeStateChanged -= OnStateChanged;
        // 不在进程退出时恢复，放学后的壁纸持续到次日准备上课。
        return Task.CompletedTask;
    }
    private TimeSpan PrepareThreshold => TimeSpan.FromSeconds(_lessons.NextClassSubject.IsOutDoor ? 600 : 60);
    private void OnTimerTick(object? sender, EventArgs e)
    {
        if ((_lessons.CurrentState is TimeState.Breaking or TimeState.None) &&
            _lessons.OnClassLeftTime > TimeSpan.Zero && _lessons.OnClassLeftTime <= PrepareThreshold)
            RestoreOriginal();
    }
    private void OnStateChanged(object? sender, EventArgs e) => Synchronize();
    private void Synchronize()
    {
        switch (_lessons.CurrentState)
        {
            case TimeState.OnClass: RestoreOriginal(); break;
            case TimeState.Breaking:
            case TimeState.AfterSchool: ApplyLatest(); break;
            case TimeState.None:
                if (_lessons.OnClassLeftTime > TimeSpan.Zero && _lessons.OnClassLeftTime <= PrepareThreshold)
                    RestoreOriginal();
                break;
        }
    }
    private void ApplyLatest()
    {
        if (_showingPluginWallpaper) return;
        if (_wallpaper.ApplyLatest()) _showingPluginWallpaper = true;
    }
    private void RestoreOriginal()
    {
        if (!_showingPluginWallpaper && !_wallpaper.HasBackup) return;
        if (_wallpaper.Restore()) _showingPluginWallpaper = false;
    }
}