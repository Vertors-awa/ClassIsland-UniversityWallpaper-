using System.IO;
using System.IO.Compression;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassIsland.UniversityWallpaper.Services;

public sealed record PublishedWallpaper(string ResourceId, string ImagePath, string MetadataPath,
    string UniversityName, string Location, string Description, string Title, string SourcePage,
    string License, string Artist);

/// <summary>Downloads the prevalidated, incrementally published gallery and exposes a local round-robin queue.</summary>
public sealed class PublishedResourceService : BackgroundService
{
    private const string PackageUrl = "https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-/releases/download/wallpaper-data-latest/university-wallpaper-data.zip";
    private const int MaxPackageBytes = 512 * 1024 * 1024;
    private readonly string _dataFolder;
    private readonly string _wallpapersFolder;
    private readonly string _statePath;
    private readonly PluginSettings _settings;
    private readonly ILogger<PublishedResourceService> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _selectionLock = new(1, 1);
    private string _status = "尚未检查高校资源包。";
    private DateTime? _lastSuccessfulUpdateUtc;

    public PublishedResourceService(PluginOptions options, PluginSettings settings, ILogger<PublishedResourceService> logger)
    {
        _dataFolder = Path.Combine(options.ConfigFolder, "PublishedData");
        _wallpapersFolder = Path.Combine(options.ConfigFolder, "Wallpapers");
        _statePath = Path.Combine(options.ConfigFolder, "published-gallery-state.json");
        _settings = settings;
        _logger = logger;
        Directory.CreateDirectory(_dataFolder);
        Directory.CreateDirectory(_wallpapersFolder);
    }

    public string Status => _status;
    public DateTime? LastSuccessfulUpdateUtc => _lastSuccessfulUpdateUtc;

    public async Task<string> RefreshNowAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var bytes = await SafeHttp.GetBytesAsync(PackageUrl, MaxPackageBytes, cancellationToken, requireImage: false);
            var tempZip = Path.Combine(_dataFolder, "resource-package.tmp.zip");
            await File.WriteAllBytesAsync(tempZip, bytes, cancellationToken);
            var stage = Path.Combine(_dataFolder, "staging-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            try
            {
                using (var archive = ZipFile.OpenRead(tempZip))
                {
                    foreach (var entry in archive.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var destination = Path.GetFullPath(Path.Combine(stage, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                        var prefix = Path.GetFullPath(stage) + Path.DirectorySeparatorChar;
                        if (!destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("资源包包含越界路径。");
                        if (string.IsNullOrEmpty(entry.Name))
                        {
                            Directory.CreateDirectory(destination);
                            continue;
                        }
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        entry.ExtractToFile(destination, overwrite: true);
                    }
                }
                var stagedIndex = Path.Combine(stage, "index.json");
                using var index = JsonDocument.Parse(await File.ReadAllTextAsync(stagedIndex, cancellationToken));
                if (!index.RootElement.TryGetProperty("universities", out var schools) ||
                    schools.ValueKind != JsonValueKind.Array || schools.GetArrayLength() == 0)
                    throw new InvalidDataException("资源索引没有可展示高校。");
                foreach (var school in schools.EnumerateArray())
                {
                    if (!school.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array ||
                        images.GetArrayLength() is < 1 or > 10)
                        throw new InvalidDataException("资源索引中的高校图片数量无效。");
                }

                var current = Path.Combine(_dataFolder, "current");
                var backup = Path.Combine(_dataFolder, "previous");
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                if (Directory.Exists(current)) Directory.Move(current, backup);
                Directory.Move(stage, current);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
                _lastSuccessfulUpdateUtc = DateTime.UtcNow;
                _status = $"资源包更新成功：{schools.GetArrayLength()} 所高校；{bytes.Length:N0} bytes。";
                return _status;
            }
            finally
            {
                if (Directory.Exists(stage)) Directory.Delete(stage, true);
                if (File.Exists(tempZip)) File.Delete(tempZip);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _status = "资源包更新失败，保留上一次可用资源：" + ex.Message;
            _logger.LogWarning(ex, "高校资源包更新失败；保留现有资源。");
            return _status;
        }
        finally { _refreshLock.Release(); }
    }

    public async Task<PublishedWallpaper?> GetNextWallpaperAsync(CancellationToken cancellationToken)
    {
        await _selectionLock.WaitAsync(cancellationToken);
        try
        {
            var indexPath = Path.Combine(_dataFolder, "current", "index.json");
            if (!File.Exists(indexPath))
            {
                await RefreshNowAsync(cancellationToken);
                if (!File.Exists(indexPath)) return null;
            }

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(indexPath, cancellationToken));
            var candidates = new List<(JsonElement School, JsonElement Image)>();
            foreach (var school in document.RootElement.GetProperty("universities").EnumerateArray())
            {
                if (!IsCategoryEnabled(school)) continue;
                foreach (var image in school.GetProperty("images").EnumerateArray())
                    candidates.Add((school.Clone(), image.Clone()));
            }
            if (candidates.Count == 0) return null;

            var next = 0;
            try
            {
                if (File.Exists(_statePath))
                {
                    using var state = JsonDocument.Parse(await File.ReadAllTextAsync(_statePath, cancellationToken));
                    if (state.RootElement.TryGetProperty("nextIndex", out var value)) next = Math.Max(0, value.GetInt32());
                }
            }
            catch { next = 0; }
            var selectedIndex = next % candidates.Count;
            var selected = candidates[selectedIndex];
            var schoolId = selected.School.GetProperty("id").GetString() ?? "university";
            var schoolName = selected.School.GetProperty("name").GetString() ?? schoolId;
            var imageId = selected.Image.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N");
            var sourceRelative = selected.Image.GetProperty("file").GetString() ?? throw new InvalidDataException("图片路径缺失。");
            var sourcePath = ResolveCurrentPath(sourceRelative);
            if (!File.Exists(sourcePath)) return null;

            var localBase = "published-" + SafeName(schoolId) + "-" + SafeName(imageId);
            var localImage = Path.Combine(_wallpapersFolder, localBase + ".jpg");
            var localMetadata = Path.ChangeExtension(localImage, ".source.json");
            if (!File.Exists(localImage) || new FileInfo(localImage).Length == 0)
            {
                var tempImage = localImage + ".tmp";
                File.Copy(sourcePath, tempImage, true);
                File.Move(tempImage, localImage, true);
            }

            var subjectRelative = selected.Image.TryGetProperty("subjectFile", out var subjectValue) ? subjectValue.GetString() : null;
            if (!string.IsNullOrWhiteSpace(subjectRelative))
            {
                var sourceSubject = ResolveCurrentPath(subjectRelative);
                if (File.Exists(sourceSubject))
                {
                    var localSubject = Path.Combine(_wallpapersFolder, localBase + ".subject.png");
                    if (!File.Exists(localSubject) || new FileInfo(localSubject).Length == 0)
                    {
                        var tempSubject = localSubject + ".tmp";
                        File.Copy(sourceSubject, tempSubject, true);
                        File.Move(tempSubject, localSubject, true);
                    }
                }
            }

            var description = ReadDescription(selected.School);
            var title = ReadString(selected.Image, "title");
            var sourcePage = ReadString(selected.Image, "page");
            var license = ReadString(selected.Image, "license");
            var artist = ReadString(selected.Image, "artist");
            var metadata = new
            {
                ResourceId = schoolId + "-" + imageId,
                SchoolId = schoolId,
                Layout = Math.Abs(schoolId.GetHashCode(StringComparison.Ordinal)) % 4,
                Name = schoolName,
                Location = ReadString(selected.School, "location") is { Length: > 0 } location ? location : ReadString(selected.School, "province"),
                Description = description.Concise,
                OfficialSummary = description.Full,
                DescriptionSource = description.Source,
                Title = title,
                SourcePage = sourcePage,
                License = license,
                Artist = artist,
                Credit = $"{title} · {artist} · {license}",
                RetrievedAtUtc = DateTime.UtcNow
            };
            var tempMetadata = localMetadata + ".tmp";
            await File.WriteAllTextAsync(tempMetadata, JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
            File.Move(tempMetadata, localMetadata, true);

            await File.WriteAllTextAsync(_statePath, JsonSerializer.Serialize(new { nextIndex = selectedIndex + 1, updatedAtUtc = DateTime.UtcNow }), cancellationToken);
            return new PublishedWallpaper(schoolId + "-" + imageId, localImage, localMetadata, schoolName,
                metadata.Location, description.Concise, title, sourcePage, license, artist);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "读取已发布高校图库失败；将回退至在线来源扫描。");
            return null;
        }
        finally { _selectionLock.Release(); }
    }

    private bool IsCategoryEnabled(JsonElement school)
    {
        var projects = school.TryGetProperty("projects", out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : Array.Empty<string>();
        if (projects.Contains("985", StringComparer.OrdinalIgnoreCase)) return _settings.Data.Show985Universities;
        if (projects.Contains("211", StringComparer.OrdinalIgnoreCase)) return _settings.Data.Show211Universities;
        return _settings.Data.ShowOtherUniversities;
    }

    private (string Concise, string Full, string Source) ReadDescription(JsonElement school)
    {
        try
        {
            var relative = ReadString(school, "description");
            var path = ResolveCurrentPath(relative);
            using var description = JsonDocument.Parse(File.ReadAllText(path));
            var concise = ReadString(description.RootElement, "concise");
            var full = ReadString(description.RootElement, "full");
            var source = "";
            if (description.RootElement.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
                source = ReadString(sources[0], "url");
            return (concise, full, source);
        }
        catch { return ("", "", ""); }
    }

    private string ResolveCurrentPath(string relative)
    {
        var current = Path.GetFullPath(Path.Combine(_dataFolder, "current"));
        var path = Path.GetFullPath(Path.Combine(current, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(current + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源索引包含越界文件路径。");
        return path;
    }

    private static string ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static string SafeName(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RefreshNowAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await RefreshNowAsync(stoppingToken);
    }
}
