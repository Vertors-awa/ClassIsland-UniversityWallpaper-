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
    private readonly WallpaperTransitionService _transitions;
    private readonly CampusContentService _content;
    private readonly PluginSettings _settings;
    private readonly RemoteConfigurationService _remoteConfiguration;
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
        RemoteConfigurationService remoteConfiguration,
        WallpaperController wallpaper,
        WallpaperTransitionService transitions,
        ILogger<LessonWallpaperService> logger)
    {
        _lessons = lessons;
        _notifications = notifications;
        _logger = logger;
        _settings = settings;
        _content = content;
        _remoteConfiguration = remoteConfiguration;
        _wallpaper = wallpaper;
        _transitions = transitions;
    }

    public bool AutomaticEnabled => _settings.Data.AutomaticWallpaperEnabled;
    public CampusResourceRefreshReport LastRefreshReport => _content.LastRefreshReport;
    public bool? LastRefreshWasApplied { get; private set; }
    public bool HasUsableCachedWallpaper => _wallpaper.GetLatestWallpaperPath() is not null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _lessons.PostMainTimerTicked += OnTimerTick;
        _lessons.CurrentTimeStateChanged += OnStateChanged;
        _remoteConfiguration.ConfigurationUpdated += OnRemoteConfigurationUpdated;
        _showingPluginWallpaper = _wallpaper.IsLatestApplied;
        Synchronize();
        if (_settings.Data.AutomaticWallpaperEnabled && _settings.Data.InitialResourcePullCompleted && ShouldRefreshContent() && _lessons.CurrentState is not (TimeState.Breaking or TimeState.AfterSchool)) _ = RefreshContentAsync();
        _logger.LogInformation("大学校园动态壁纸已启动。");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _lessons.PostMainTimerTicked -= OnTimerTick;
        _lessons.CurrentTimeStateChanged -= OnStateChanged;
        _remoteConfiguration.ConfigurationUpdated -= OnRemoteConfigurationUpdated;
        // 保留当前壁纸与原壁纸备份，避免 ClassIsland 退出时产生意外闪回。
        return Task.CompletedTask;
    }

    public async Task<string> StartTestAsync()
    {
        if (!_settings.Data.AutomaticWallpaperEnabled)
            return "开启失败：全局自动壁纸管理已关闭。";
        if (MustRestoreNow())
            return "开启失败：当前处于准备上课或上课时间，课程状态优先，已阻止切换。";

        _suppressUntilNextStateChange = false;
        _testMode = true;
        var latest = _wallpaper.GetLatestWallpaperPath();
        if (latest is not null && await _transitions.ApplyCampusAsync(_wallpaper, latest))
        {
            _showingPluginWallpaper = true;
            return "测试壁纸已通过平滑动画切换。";
        }

        // Test mode may fetch a temporary resource, but it must not satisfy the explicit
        // first-pull requirement that unlocks background silent updates.
        var refreshed = await RefreshContentAsync();
        if (!refreshed)
            return "开启失败：未找到可用校园图片。请配置可访问且具有合规许可的图片来源，或启用可访问的国际来源；详情请查看 ClassIsland 日志。";

        if (MustRestoreNow() || !_settings.Data.AutomaticWallpaperEnabled)
        {
            _testMode = false;
            return "壁纸已生成，但课程状态或全局管理状态已阻止应用。";
        }

        latest = _wallpaper.GetLatestWallpaperPath();
        if (latest is not null && await _transitions.ApplyCampusAsync(_wallpaper, latest))
        {
            _showingPluginWallpaper = true;
            return "测试壁纸已生成并通过平滑动画切换。";
        }

        return "壁纸文件已生成，但 Windows 应用壁纸失败。请查看 ClassIsland 日志。";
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

    public async Task<bool> RefreshContentAsync(bool userInitiated = false, bool onlyIfDue = false)
    {
        await _refreshLock.WaitAsync();
        try
        {
            if (onlyIfDue && !ShouldRefreshContent()) return false;
            LastRefreshWasApplied = null;
            var path = await _content.RefreshAsync(CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(path))
            {
                _settings.Data.LastContentRefreshUtc = DateTime.UtcNow;
                if (userInitiated) _settings.Data.InitialResourcePullCompleted = true;
                _settings.Save();
                _logger.LogInformation("已生成新的高校壁纸及配套介绍资源：{Path}", path);
                _ = PrepareProfileQuietlyAsync(path);
                var canShow = _settings.Data.AutomaticWallpaperEnabled &&
                              !_suppressUntilNextStateChange && !MustRestoreNow() &&
                              (_testMode || _lessons.CurrentState is TimeState.Breaking or TimeState.AfterSchool);
                if (canShow)
                    LastRefreshWasApplied = await ApplyLatestAnimatedAsync().ConfigureAwait(false);
                return true;
            }
            // Do not advance the successful-refresh timestamp on failure: otherwise a
            // transient outage would suppress retries for the whole configured interval.
            _logger.LogWarning("在线获取高校资料或合规图片失败；将使用已有缓存。原因：{Reason}", LastRefreshReport.FailureReason);
            return false;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task PrepareProfileQuietlyAsync(string path)
    {
        try
        {
            var result = await _transitions.PrepareWallpaperProfileAsync(path);
            _logger.LogInformation("壁纸主体突出配置后台准备结果：{Result}", result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "壁纸主体突出配置后台生成失败；壁纸仍可使用普通淡化切换。");
        }
    }

    private void OnRemoteConfigurationUpdated(object? sender, EventArgs e)
    {
        _logger.LogInformation("远程配置已热更新；下一次内容刷新将采用新目录、来源和筛选规则。");
        if (_settings.Data.AutomaticWallpaperEnabled &&
            _settings.Data.InitialResourcePullCompleted &&
            !_suppressUntilNextStateChange &&
            _lessons.CurrentState is TimeState.Breaking or TimeState.AfterSchool)
        {
            _ = RefreshContentAsync();
        }
    }

    private int _backgroundRefreshRunning;

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (MustRestoreForPrepare())
        {
            _testMode = false;
            RestoreOriginal();
        }

        // The lesson timer is already active. Use it to enforce the configured silent
        // refresh interval without creating another long-lived timer or queuing requests.
        if (_settings.Data.AutomaticWallpaperEnabled &&
            _settings.Data.InitialResourcePullCompleted &&
            ShouldRefreshContent())
        {
            _ = RefreshDueContentAsync();
        }
    }

    private async Task RefreshDueContentAsync()
    {
        if (Interlocked.Exchange(ref _backgroundRefreshRunning, 1) != 0) return;
        try
        {
            if (ShouldRefreshContent())
                await RefreshContentAsync(onlyIfDue: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "后台静默更新校园壁纸资源失败；继续保留当前可用版本。");
        }
        finally
        {
            Interlocked.Exchange(ref _backgroundRefreshRunning, 0);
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
                    if (_settings.Data.InitialResourcePullCompleted && ShouldRefreshContent()) _ = RefreshAndApplyAsync();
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
        var latest = _wallpaper.GetLatestWallpaperPath();
        if (latest is not null) { _ = ApplyLatestAnimatedAsync(); return true; }
        if (_settings.Data.InitialResourcePullCompleted) _ = RefreshAndApplyAsync();
        return false;
    }

    private async Task<bool> ApplyLatestAnimatedAsync()
    {
        var latest = _wallpaper.GetLatestWallpaperPath();
        if (latest is null) return false;
        var applied = await _transitions.ApplyCampusAsync(_wallpaper, latest);
        if (applied) _showingPluginWallpaper = true;
        else if (!_wallpaper.HasBackup) _showingPluginWallpaper = false; // A failed transition may have restored the original wallpaper.
        return applied;
    }

    private async Task RefreshAndApplyAsync()
    {
        await RefreshContentAsync();
    }

    private bool RestoreOriginal()
    {
        if (!_showingPluginWallpaper && !_wallpaper.HasBackup) return true;
        var original = _wallpaper.GetOriginalBackupImagePath();
        if (original is null)
        {
            var restored = _wallpaper.Restore();
            if (restored) _showingPluginWallpaper = false;
            return restored;
        }
        _ = RestoreOriginalAnimatedAsync(original);
        return true;
    }

    private async Task RestoreOriginalAnimatedAsync(string original)
    {
        var ok = await _transitions.RestoreOriginalAsync(_wallpaper, original);
        if (ok && _wallpaper.Restore()) { _showingPluginWallpaper = false; return; }
        _logger.LogWarning("壁纸动画恢复未完成；改为直接恢复以确保原壁纸优先。");
        if (_wallpaper.Restore()) _showingPluginWallpaper = false;
    }
}
