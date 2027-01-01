using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassIsland.UniversityWallpaper.Services;

/// <summary>
/// Loads a strictly allow-listed remote configuration from this project's public GitHub repository.
/// Remote data can add catalog entries, image sources and additional deny-only title filters; it cannot
/// change local user preferences, credentials, feature switches, or execute code.
/// </summary>
public sealed class RemoteConfigurationService : BackgroundService
{
    private const int SupportedSchemaVersion = 1;
    private static readonly (string Url, string? Accept)[] RemoteConfigurationSources =
    {
        ("https://api.github.com/repos/Vertors-awa/ClassIsland-UniversityWallpaper-/contents/Data/remote-config.json?ref=main", "application/vnd.github.raw+json"),
        ("https://cdn.jsdelivr.net/gh/Vertors-awa/ClassIsland-UniversityWallpaper-@main/Data/remote-config.json", null),
        ("https://raw.githubusercontent.com/Vertors-awa/ClassIsland-UniversityWallpaper-/main/Data/remote-config.json", null)
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly PluginSettings _settings;
    private readonly WallpaperTransitionService _wallpaperTransitions;
    private readonly string _cachePath;
    private readonly ILogger<RemoteConfigurationService> _logger;
    private readonly SemaphoreSlim _updateLock = new(1, 1);
    private RemoteConfiguration _current = new();
    private string _status = "尚未检查远程配置。";
    private DateTime? _lastCheckedUtc;
    private string _activeHash = "";

    public RemoteConfigurationService(
        PluginSettings settings,
        PluginOptions options,
        WallpaperTransitionService wallpaperTransitions,
        ILogger<RemoteConfigurationService> logger)
    {
        _settings = settings;
        _wallpaperTransitions = wallpaperTransitions;
        _logger = logger;
        _cachePath = Path.Combine(options.ConfigFolder, "remote-config.json");
        LoadLastKnownGood();
    }

    public event EventHandler? ConfigurationUpdated;

    public bool IsEnabled => _settings.Data.RemoteConfigurationEnabled;
    public string Status => _status;
    public DateTime? LastCheckedUtc => _lastCheckedUtc;
    public long ActiveRevision => _current.Revision;
    public string ActiveVersion => _current.ConfigVersion;
    public RemoteConfiguration Current => IsEnabled ? _current : RemoteConfiguration.Empty;

    public async Task<string> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsEnabled)
            return _status = "远程配置已关闭；仅使用本地配置。";

        await _updateLock.WaitAsync(cancellationToken);
        try
        {
            var bytes = await FetchRemoteConfigurationAsync(cancellationToken);
            var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var incoming = JsonSerializer.Deserialize<RemoteConfiguration>(bytes, JsonOptions)
                ?? throw new InvalidDataException("远程配置为空。");
            Validate(incoming);

            if (!IsEnabled)
                return _status = "远程配置已关闭；本次下载结果未应用。";

            var configurationMessage = "";

            if (incoming.Revision < _current.Revision)
                throw new InvalidDataException($"远程配置版本倒退（{incoming.Revision} < {_current.Revision}），已拒绝应用。");

            var isSameConfiguration = incoming.Revision == _current.Revision && _current.Revision > 0;
            if (isSameConfiguration &&
                !string.Equals(hash, _activeHash, StringComparison.Ordinal))
                throw new InvalidDataException("远程配置 revision 未递增但内容发生变化，已拒绝应用。");

            // Start the model transfer only after the configuration revision has passed
            // rollback/tampering checks. Local config caching continues during the download.
            var modelUpdateTask = _wallpaperTransitions.UpdateModelAsync(incoming.Model, cancellationToken);

            if (isSameConfiguration)
            {
                configurationMessage = $"配置已是最新版本：{_current.ConfigVersion}（修订号 {_current.Revision}）。";
            }
            else
            {
                var tempPath = _cachePath + ".tmp";
                await File.WriteAllBytesAsync(tempPath, bytes, cancellationToken);
                if (File.Exists(_cachePath))
                    File.Copy(_cachePath, _cachePath + ".bak", true);
                File.Move(tempPath, _cachePath, true);

                _current = incoming;
                _activeHash = hash;
                configurationMessage = $"远程配置已热更新：{incoming.ConfigVersion}（修订号 {incoming.Revision}，SHA-256 {hash[..12]}…）。";
                _logger.LogInformation("远程配置已更新到 {Version}（revision {Revision}）。", incoming.ConfigVersion, incoming.Revision);
                ConfigurationUpdated?.Invoke(this, EventArgs.Empty);
            }

            var modelMessage = await modelUpdateTask.ConfigureAwait(false);
            _lastCheckedUtc = DateTime.UtcNow;
            _status = configurationMessage + " " + modelMessage;
            return _status;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A transient configuration outage must not prevent retrying the last
            // accepted model descriptor. This also repairs an interrupted first download
            // without trusting an unvalidated configuration response.
            var cachedModelStatus = "";
            if (IsEnabled && _current.Model is not null)
            {
                try
                {
                    cachedModelStatus = await _wallpaperTransitions
                        .UpdateModelAsync(_current.Model, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception modelException)
                {
                    _logger.LogWarning(modelException, "远程配置失败后，使用本地模型清单重试也失败。");
                    cachedModelStatus = "本地模型清单重试失败：" + modelException.Message;
                }
            }

            _lastCheckedUtc = DateTime.UtcNow;
            _status = $"远程配置检查失败，继续使用上一次有效配置：{ex.Message}";
            if (!string.IsNullOrWhiteSpace(cachedModelStatus))
                _status += " " + cachedModelStatus;
            _logger.LogWarning(ex, "远程配置更新失败；保留最后一份有效配置。");
            return _status;
        }
        finally
        {
            _updateLock.Release();
        }
    }

    private static async Task<byte[]> FetchRemoteConfigurationAsync(CancellationToken cancellationToken)
    {
        var failures = new List<string>();
        foreach (var source in RemoteConfigurationSources)
        {
            try
            {
                return await SafeHttp.GetBytesAsync(source.Url, 1_000_000, cancellationToken,
                    requireImage: false, accept: source.Accept);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                failures.Add($"{new Uri(source.Url).Host}: {DescribeException(ex)}");
            }
        }
        throw new AggregateException("所有远程配置下载入口均失败：" + string.Join(" | ", failures));
    }

    private static string DescribeException(Exception ex)
    {
        var parts = new List<string>();
        for (var current = ex; current is not null; current = current.InnerException!)
        {
            var detail = current.Message;
            if (current is HttpRequestException http && http.StatusCode is not null)
                detail += $"（HTTP {(int)http.StatusCode}）";
            parts.Add($"{current.GetType().Name}: {detail}");
            if (current.InnerException is null) break;
        }
        return string.Join(" → ", parts);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (IsEnabled)
            await CheckNowAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (IsEnabled)
                await CheckNowAsync(stoppingToken);
        }
    }

    private void LoadLastKnownGood()
    {
        foreach (var path in new[] { _cachePath, _cachePath + ".bak" })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var bytes = File.ReadAllBytes(path);
                var config = JsonSerializer.Deserialize<RemoteConfiguration>(bytes, JsonOptions);
                if (config is null) continue;
                Validate(config);
                _current = config;
                _activeHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                _status = $"已载入本地缓存的远程配置：{config.ConfigVersion}（修订号 {config.Revision}）。";
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "忽略无效的远程配置缓存文件 {Path}。", path);
            }
        }

        // The packaged manifest is the final offline fallback for a fresh install
        // that has neither a downloaded cache nor a backup yet.
        var pluginDirectory = Path.GetDirectoryName(typeof(RemoteConfigurationService).Assembly.Location) ?? AppContext.BaseDirectory;
        var bundledPath = Path.Combine(pluginDirectory, "Data", "remote-config.json");
        try
        {
            if (File.Exists(bundledPath))
            {
                var bytes = File.ReadAllBytes(bundledPath);
                var config = JsonSerializer.Deserialize<RemoteConfiguration>(bytes, JsonOptions);
                if (config is not null)
                {
                    Validate(config);
                    _current = config;
                    _activeHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                    _status = $"已载入随插件发布的离线配置：{config.ConfigVersion}（修订号 {config.Revision}）；联网恢复后将检查更新。";
                    _logger.LogInformation("已载入随插件发布的离线远程配置 {Version}（revision {Revision}）。", config.ConfigVersion, config.Revision);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "随插件发布的离线配置无效；继续使用内置默认配置。");
        }
    }

    private static void Validate(RemoteConfiguration config)
    {
        if (config.SchemaVersion != SupportedSchemaVersion)
            throw new InvalidDataException($"不支持的配置 schemaVersion：{config.SchemaVersion}。");
        if (config.Revision < 1 || string.IsNullOrWhiteSpace(config.ConfigVersion) || config.ConfigVersion.Length > 64)
            throw new InvalidDataException("配置版本字段无效。");
        config.Universities ??= new List<RemoteUniversity>();
        config.Sources ??= new List<SourceDefinition>();
        config.AdditionalBlockedImageTitleKeywords ??= new List<string>();
        if (config.Universities.Count > 10000 || config.Sources.Count > 100 || config.AdditionalBlockedImageTitleKeywords.Count > 200)
            throw new InvalidDataException("远程配置条目数量超过安全上限。");

        if (config.Model is not null &&
            (string.IsNullOrWhiteSpace(config.Model.Version) || config.Model.Version.Length > 64 ||
             string.IsNullOrWhiteSpace(config.Model.Sha256) || config.Model.Sha256.Length != 64 ||
             config.Model.Sha256.Any(c => !Uri.IsHexDigit(c)) ||
             config.Model.SizeBytes <= 0 || config.Model.SizeBytes > 20 * 1024 * 1024 ||
             config.Model.SourceRevision is { Length: > 128 }))
            throw new InvalidDataException("远程模型清单无效。");

        foreach (var school in config.Universities)
        {
            if (string.IsNullOrWhiteSpace(school.Id) || school.Id.Length > 128 ||
                string.IsNullOrWhiteSpace(school.Name) || school.Name.Length > 128)
                throw new InvalidDataException("远程高校目录包含无效条目。");
        }

        foreach (var source in config.Sources)
        {
            if (string.IsNullOrWhiteSpace(source.Name) || source.Name.Length > 128 ||
                string.IsNullOrWhiteSpace(source.Id) || source.Id.Length > 128 ||
                source.Kind is not ("website" or "feed" or "json") ||
                string.IsNullOrWhiteSpace(source.ImageUrlPath) || source.ImageUrlPath.Length > 256 ||
                string.IsNullOrWhiteSpace(source.TitlePath) || source.TitlePath.Length > 256 ||
                string.IsNullOrWhiteSpace(source.LicensePath) || source.LicensePath.Length > 256 ||
                string.IsNullOrWhiteSpace(source.ArtistPath) || source.ArtistPath.Length > 256 ||
                !Uri.TryCreate(source.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidDataException("远程图片来源必须具有名称、受支持类型和 HTTPS 地址。");
            source.IsBuiltIn = false;
            source.TrustUserAuthorizedContent = false;
        }

        if (config.AdditionalBlockedImageTitleKeywords.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 80))
            throw new InvalidDataException("远程图片标题拒绝关键词无效。");
    }
}

public sealed class RemoteConfiguration
{
    public static RemoteConfiguration Empty => new();
    public int SchemaVersion { get; set; } = 1;
    public long Revision { get; set; }
    public string ConfigVersion { get; set; } = "none";
    public List<RemoteUniversity> Universities { get; set; } = new();
    public List<SourceDefinition> Sources { get; set; } = new();
    public List<string> AdditionalBlockedImageTitleKeywords { get; set; } = new();
    public ModelDescriptor? Model { get; set; }
}

public sealed class ModelDescriptor
{
    public string Version { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? SourceRevision { get; set; }
}

public sealed class RemoteUniversity
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Location { get; set; } = "中国大陆";
    public string Description { get; set; } = "中国大陆高等教育机构";
    public string Source { get; set; } = "";
    public string? OfficialHomepage { get; set; }
    public string? Projects { get; set; }
    public string[]? OfficialPages { get; set; }
    public string? OfficialSummary { get; set; }
}
