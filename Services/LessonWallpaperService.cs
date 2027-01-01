using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassIsland.UniversityWallpaper.Services;

public sealed class LessonWallpaperService : IHostedService
{
    private static readonly Guid ClassNotificationProviderId = Guid.Parse("08F0D9C3-C770-4093-A3D0-02F3D90C24BC");
    private readonly ILessonsService _lessons;
    private readonly INotificationHostService _notifications;
    private readonly ILogger<LessonWallpaperService> _logger;
    private readonly WallpaperController _wallpaper;
    private readonly CampusContentService _content;
    private readonly PluginSettings _settings;
    private bool _showingPluginWallpaper;
    private bool _testMode;
    private bool _suppressUntilNextStateChange;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public LessonWallpaperService(
        ILessonsService lessons,
        INotificationHostService notifications,
        PluginOptions options,
        PluginSettings settings,
        CampusContentService content,
        ILogger<LessonWallpaperService> logger)
    {
        _lessons = lessons;
        _notifications = notifications;
        _logger = logger;
        _settings = settings;
        _content = content;
        _wallpaper = new WallpaperController(options.ConfigFolder, logger);
    }

    public bool AutomaticEnabled => _settings.Data.AutomaticWallpaperEnabled;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lessons.PostMainTimerTicked += OnTimerTick;
        _lessons.CurrentTimeStateChanged += OnStateChanged;
        _showingPluginWallpaper = _wallpaper.HasBackup;
        Synchronize();
        if (_settings.Data.AutomaticWallpaperEnabled && ShouldRefreshContent() && _lessons.CurrentState is not (TimeState.Breaking or TimeState.AfterSchool)) _ = RefreshContentAsync();
        _logger.LogInformation("大学校园动态壁纸已启动。");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _lessons.PostMainTimerTicked -= OnTimerTick;
        _lessons.CurrentTimeStateChanged -= OnStateChanged;
        // 保留当前壁纸与原壁纸备份，避免 ClassIsland 退出时产生意外闪回。
        return Task.CompletedTask;
    }

    public bool StartTest()
    {
        if (!_settings.Data.AutomaticWallpaperEnabled || MustRestoreNow()) return false;
        _suppressUntilNextStateChange = false;
        _testMode = true;
        return ApplyLatest();
    }

    public bool StopTest()
    {
        _testMode = false;
        _suppressUntilNextStateChange = true;
        return RestoreOriginal();
    }

    public void SetAutomaticEnabled(bool enabled)
    {
        _settings.Data.AutomaticWallpaperEnabled = enabled;
        _settings.Save();
        if (!enabled)
        {
            _testMode = false;
            _suppressUntilNextStateChange = true;
            RestoreOriginal();
        }
        else
        {
            _suppressUntilNextStateChange = false;
            Synchronize();
        }
    }

    public async Task<bool> RefreshContentAsync()
    {
        await _refreshLock.WaitAsync();
        try
        {
            var path = await _content.RefreshAsync(CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(path))
            {
                _settings.Data.LastContentRefreshUtc = DateTime.UtcNow;
                _settings.Save();
                _logger.LogInformation("已生成新的高校壁纸：{Path}", path);
                var canShow = _settings.Data.AutomaticWallpaperEnabled &&
                              !_suppressUntilNextStateChange && !MustRestoreNow() &&
                              (_testMode || _lessons.CurrentState is TimeState.Breaking or TimeState.AfterSchool);
                if (canShow && _wallpaper.ApplyLatest()) _showingPluginWallpaper = true;
                return true;
            }
            _settings.Data.LastContentRefreshUtc = DateTime.UtcNow;
            _settings.Save();
            _logger.LogWarning("在线获取高校资料或合规图片失败；将使用已有缓存。");
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (MustRestoreForPrepare())
        {
            _testMode = false;
            RestoreOriginal();
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        _suppressUntilNextStateChange = false;
        Synchronize();
    }

    private void Synchronize()
    {
        if (!_settings.Data.AutomaticWallpaperEnabled)
        {
            RestoreOriginal();
            return;
        }

        switch (_lessons.CurrentState)
        {
            case TimeState.OnClass:
                _testMode = false;
                RestoreOriginal();
                break;
            case TimeState.Breaking:
            case TimeState.AfterSchool:
                if (MustRestoreForPrepare())
                {
                    _testMode = false;
                    RestoreOriginal();
                }
                else if (!_suppressUntilNextStateChange)
                {
                    ApplyLatest();
                    if (ShouldRefreshContent()) _ = RefreshAndApplyAsync();
                }
                break;
            case TimeState.None:
                if (MustRestoreForPrepare()) RestoreOriginal();
                break;
        }
    }

    private bool ShouldRefreshContent() =>
        _settings.Data.LastContentRefreshUtc is null ||
        DateTime.UtcNow - _settings.Data.LastContentRefreshUtc.Value >=
        TimeSpan.FromHours(Math.Clamp(_settings.Data.RefreshIntervalHours, 1, 168));

    private bool MustRestoreNow() =>
        _lessons.CurrentState == TimeState.OnClass || MustRestoreForPrepare();

    private bool MustRestoreForPrepare()
    {
        if (_lessons.CurrentState is not (TimeState.Breaking or TimeState.None)) return false;
        var (enabled, seconds) = GetEffectivePrepareSettings();
        return enabled && seconds > 0 && _lessons.OnClassLeftTime > TimeSpan.Zero &&
               _lessons.OnClassLeftTime <= TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// 镜像 ClassIsland 上下课提醒提供方的生效规则：先取科目、时间点、课表、时间表附加设置；
    /// 启用附加设置时优先使用附加值，否则使用提醒提供方全局的室内/室外提前量。
    /// </summary>
    private (bool Enabled, int Seconds) GetEffectivePrepareSettings()
    {
        try
        {
            var baseSettings = _notifications.GetNotificationProviderSettings<object>(ClassNotificationProviderId);
            var attached = GetNextAttachedSettings();
            var attachedEnabled = ReadBool(attached, "IsAttachSettingsEnabled", false);
            var effective = attachedEnabled ? attached : baseSettings;
            var enabled = ReadBool(effective, "IsClassOnPreparingNotificationEnabled",
                ReadBool(baseSettings, "IsClassOnPreparingNotificationEnabled", true));

            var attachedSeconds = attachedEnabled ? ReadNullableInt(attached, "ClassPreparingDeltaTime") : null;
            var seconds = attachedSeconds ??
                (_lessons.NextClassSubject.IsOutDoor
                    ? ReadInt(baseSettings, "OutDoorClassPreparingDeltaTime", 600)
                    : ReadInt(baseSettings, "InDoorClassPreparingDeltaTime", 60));
            return (enabled, Math.Clamp(seconds, 0, 3600));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "读取 ClassIsland 准备上课提醒配置失败；本轮不按猜测阈值提前恢复。");
            return (false, 0);
        }
    }

    private object? GetNextAttachedSettings()
    {
        var attachedType = AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("ClassIsland.Models.AttachedSettings.ClassNotificationAttachedSettings", false))
            .FirstOrDefault(t => t is not null);
        if (attachedType is null) return null;

        var method = typeof(IAttachedSettingsHostService).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(m => m.Name == "GetAttachedSettingsByPriority" && m.IsGenericMethodDefinition);
        if (method is null) return null;
        return method.MakeGenericMethod(attachedType).Invoke(null, new object?[]
        {
            ClassNotificationProviderId,
            _lessons.NextClassSubject,
            _lessons.NextClassTimeLayoutItem,
            _lessons.CurrentClassPlan,
            _lessons.CurrentClassPlan?.TimeLayout
        });
    }

    private static bool ReadBool(object? source, string property, bool fallback) =>
        source?.GetType().GetProperty(property)?.GetValue(source) is bool value ? value : fallback;

    private static int ReadInt(object? source, string property, int fallback) =>
        source?.GetType().GetProperty(property)?.GetValue(source) is int value ? value : fallback;

    private static int? ReadNullableInt(object? source, string property)
    {
        var value = source?.GetType().GetProperty(property)?.GetValue(source);
        return value is int number ? number : null;
    }

    private bool ApplyLatest()
    {
        if (_showingPluginWallpaper) return true;
        if (_wallpaper.ApplyLatest())
        {
            _showingPluginWallpaper = true;
            return true;
        }
        _ = RefreshAndApplyAsync();
        return true; // 没有缓存时已排队在线获取，测试按钮显示为“已启动”。
    }

    private async Task RefreshAndApplyAsync()
    {
        await RefreshContentAsync();
    }

    private bool RestoreOriginal()
    {
        if (!_showingPluginWallpaper && !_wallpaper.HasBackup) return true;
        if (_wallpaper.Restore())
        {
            _showingPluginWallpaper = false;
            return true;
        }
        return false;
    }
}
