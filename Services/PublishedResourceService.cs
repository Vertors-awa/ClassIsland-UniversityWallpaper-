using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassIsland.UniversityWallpaper.Services;

public sealed record PublishedWallpaper(string ResourceId, string ImagePath, string MetadataPath,
    string UniversityName, string Location, string Description, string FullDescription, string Title, string SourcePage,
    string License, string Artist);
public sealed record SpecialResourceCandidate(string Title, string Url, string Page, string License,
    string LicenseUrl, string Artist, string Credit, string SourceType);

/// <summary>Downloads the small release index and lazily fetches hash-verified per-university packages.</summary>
public sealed class PublishedResourceService : BackgroundService
{
    private const string IndexUrl = "https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-/releases/download/wallpaper-data-latest/index.json";
    private const string AssetBaseUrl = "https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-/releases/download/wallpaper-data-latest/";
    private const string SpecialIndexUrl = "https://github.com/Vertors-awa/ClassIsland-UniversityWallpaper-/releases/download/wallpaper-data-special-latest/special-index.json";
    private const int MaxIndexBytes = 8 * 1024 * 1024;
    private const int MaxPackageBytes = 512 * 1024 * 1024;
    private readonly string _dataFolder;
    private readonly string _schoolCacheFolder;
    private readonly string _wallpapersFolder;
    private readonly string _statePath;
    private readonly string _indexPath;
    private readonly string _specialIndexPath;
    private readonly PluginSettings _settings;
    private readonly ILogger<PublishedResourceService> _logger;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _selectionLock = new(1, 1);
    private string _status = "尚未检查高校资源索引。";
    private DateTime? _lastSuccessfulUpdateUtc;

    public PublishedResourceService(PluginOptions options, PluginSettings settings, ILogger<PublishedResourceService> logger)
    {
        _dataFolder = Path.Combine(options.ConfigFolder, "PublishedData");
        _schoolCacheFolder = Path.Combine(_dataFolder, "schools");
        _wallpapersFolder = Path.Combine(options.ConfigFolder, "Wallpapers");
        _statePath = Path.Combine(options.ConfigFolder, "published-gallery-state.json");
        _indexPath = Path.Combine(_dataFolder, "index.json");
        _specialIndexPath = Path.Combine(_dataFolder, "special-index.json");
        _settings = settings;
        _logger = logger;
        Directory.CreateDirectory(_schoolCacheFolder);
        Directory.CreateDirectory(_wallpapersFolder);
    }

    public string Status => _status;
    public DateTime? LastSuccessfulUpdateUtc => _lastSuccessfulUpdateUtc;

    public async Task<(bool Success, string Status)> RefreshSpecialIndexNowAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var bytes = await SafeHttp.GetBytesAsync(SpecialIndexUrl, MaxIndexBytes, cancellationToken, requireImage: false);
            using var document = JsonDocument.Parse(bytes);
            if (!document.RootElement.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 1 ||
                !document.RootElement.TryGetProperty("universities", out var universities) ||
                universities.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("特殊资源索引结构无效。");

            var candidateCount = 0;
            foreach (var school in universities.EnumerateArray())
            {
                if (!school.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("特殊资源索引缺少候选列表。");
                foreach (var candidate in candidates.EnumerateArray())
                {
                    var url = ReadString(candidate, "url");
                    var page = ReadString(candidate, "page");
                    if (Uri.TryCreate(url, UriKind.Absolute, out var imageUri) && imageUri.Scheme == Uri.UriSchemeHttps &&
                        Uri.TryCreate(page, UriKind.Absolute, out var pageUri) && pageUri.Scheme == Uri.UriSchemeHttps)
                        candidateCount++;
                }
            }

            var temporary = _specialIndexPath + ".tmp";
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, _specialIndexPath, true);
            return (true, $"特殊资源索引获取成功：{universities.GetArrayLength()} 所高校，{candidateCount} 个来源候选。图片将在启用后按需从原始来源获取；未授权图片不会由公开资源包分发。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var cached = File.Exists(_specialIndexPath) ? "；保留上一次有效特殊索引" : "；尚无本地特殊索引缓存";
            return (false, "特殊资源索引获取失败：" + ex.Message + cached);
        }
    }

    public IReadOnlyList<SpecialResourceCandidate> GetSpecialCandidates(string schoolId)
    {
        if (!File.Exists(_specialIndexPath)) return Array.Empty<SpecialResourceCandidate>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(_specialIndexPath));
            if (!document.RootElement.TryGetProperty("universities", out var schools)) return Array.Empty<SpecialResourceCandidate>();
            foreach (var school in schools.EnumerateArray())
            {
                if (!string.Equals(ReadString(school, "id"), schoolId, StringComparison.OrdinalIgnoreCase) ||
                    !school.TryGetProperty("candidates", out var candidates) || candidates.ValueKind != JsonValueKind.Array)
                    continue;
                var result = new List<SpecialResourceCandidate>();
                foreach (var item in candidates.EnumerateArray())
                {
                    var url = ReadString(item, "url");
                    var page = ReadString(item, "page");
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var imageUri) || imageUri.Scheme != Uri.UriSchemeHttps ||
                        !Uri.TryCreate(page, UriKind.Absolute, out var pageUri) || pageUri.Scheme != Uri.UriSchemeHttps)
                        continue;
                    result.Add(new SpecialResourceCandidate(ReadString(item, "title"), url, page,
                        ReadString(item, "license"), ReadString(item, "licenseUrl"), ReadString(item, "artist"),
                        ReadString(item, "credit"), ReadString(item, "sourceType")));
                }
                return result;
            }
        }
        catch (Exception ex) { _logger.LogWarning(ex, "读取特殊资源索引失败。"); }
        return Array.Empty<SpecialResourceCandidate>();
    }

    public async Task<string> RefreshNowAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            var bytes = await SafeHttp.GetBytesAsync(IndexUrl, MaxIndexBytes, cancellationToken, requireImage: false);
            using var index = JsonDocument.Parse(bytes);
            if (!index.RootElement.TryGetProperty("schemaVersion", out var schema) || schema.GetInt32() != 1 ||
                !index.RootElement.TryGetProperty("universities", out var schools) ||
                schools.ValueKind != JsonValueKind.Array || schools.GetArrayLength() == 0)
                throw new InvalidDataException("远程高校资源索引结构无效。");
            foreach (var school in schools.EnumerateArray())
            {
                var id = ReadString(school, "id");
                var asset = ReadString(school, "packageAsset");
                var hash = ReadString(school, "packageSha256");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(asset) ||
                    !string.Equals(asset, Path.GetFileName(asset), StringComparison.Ordinal) ||
                    hash.Length != 64 || hash.Any(c => !Uri.IsHexDigit(c)) ||
                    !school.TryGetProperty("packageSizeBytes", out var size) || !size.TryGetInt64(out var bytesCount) ||
                    bytesCount <= 0 || bytesCount > MaxPackageBytes ||
                    !school.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array ||
                    images.GetArrayLength() is < 1 or > 10)
                    throw new InvalidDataException($"高校资源索引条目无效：{id}。");
            }

            var temporary = _indexPath + ".tmp";
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            File.Move(temporary, _indexPath, true);
            _lastSuccessfulUpdateUtc = DateTime.UtcNow;
            _status = $"资源索引更新成功：{schools.GetArrayLength()} 所高校；{bytes.Length:N0} bytes。图片包按需下载并校验。";
            return _status;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _status = "资源索引更新失败，继续使用上一次有效索引：" + ex.Message;
            _logger.LogWarning(ex, "高校资源索引更新失败；保留上一次有效索引。");
            return _status;
        }
        finally { _refreshLock.Release(); }
    }

    public async Task<PublishedWallpaper?> GetNextWallpaperAsync(CancellationToken cancellationToken)
    {
        await _selectionLock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_indexPath))
            {
                await RefreshNowAsync(cancellationToken);
                if (!File.Exists(_indexPath)) return null;
            }

            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(_indexPath, cancellationToken));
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

            for (var offset = 0; offset < candidates.Count; offset++)
            {
                var selectedIndex = (next + offset) % candidates.Count;
                var selected = candidates[selectedIndex];
                try
                {
                    var schoolCache = await EnsureSchoolPackageAsync(selected.School, cancellationToken);
                    var schoolId = ReadString(selected.School, "id");
                    var schoolName = ReadString(selected.School, "name");
                    var imageId = ReadString(selected.Image, "id");
                    var imageRelative = ReadString(selected.Image, "packageImagePath");
                    var sourcePath = ResolvePackagePath(schoolCache, imageRelative);
                    if (!File.Exists(sourcePath)) throw new FileNotFoundException("高校图片包缺少索引指定的图片。", sourcePath);

                    var localBase = "published-" + SafeName(schoolId) + "-" + SafeName(imageId);
                    var localImage = Path.Combine(_wallpapersFolder, localBase + ".jpg");
                    var localMetadata = Path.ChangeExtension(localImage, ".source.json");
                    CopyAtomically(sourcePath, localImage);

                    CopyOptionalPackageAsset(selected.Image, schoolCache, "packageSubjectPath",
                        Path.Combine(_wallpapersFolder, localBase + ".subject.png"));
                    CopyOptionalPackageAsset(selected.Image, schoolCache, "packageMaskPath",
                        Path.Combine(_wallpapersFolder, localBase + ".mask.png"));

                    var description = ReadDescription(schoolCache);
                    var title = ReadString(selected.Image, "title");
                    var sourcePage = ReadString(selected.Image, "page");
                    var license = ReadString(selected.Image, "license");
                    var artist = ReadString(selected.Image, "artist");
                    var projects = selected.School.TryGetProperty("projects", out var projectsValue) &&
                        projectsValue.ValueKind == JsonValueKind.Array
                        ? string.Join(",", projectsValue.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)))
                        : "";
                    var schoolLocation = ReadString(selected.School, "location");
                    if (string.IsNullOrWhiteSpace(schoolLocation)) schoolLocation = ReadString(selected.School, "province");
                    var layout = schoolId.Aggregate(0, (sum, c) => sum + c) % 4;
                    var metadata = new
                    {
                        ResourceId = schoolId + "-" + imageId,
                        SchoolId = schoolId,
                        Layout = layout,
                        Name = schoolName,
                        Location = schoolLocation,
                        Description = description.Concise,
                        OfficialSummary = description.Full,
                        DescriptionSource = description.Source,
                        Projects = projects,
                        OfficialHomepage = ReadString(selected.School, "officialHomepage"),
                        ImageResolutionScale = 1.0,
                        Title = title,
                        SourcePage = sourcePage,
                        License = license,
                        LicenseUrl = ReadString(selected.Image, "licenseUrl"),
                        Artist = artist,
                        Credit = $"{title} · {artist} · {license}",
                        AttributionRequired = license.Contains("BY", StringComparison.OrdinalIgnoreCase),
                        RetrievedAtUtc = DateTime.UtcNow
                    };
                    var tempMetadata = localMetadata + ".tmp";
                    await File.WriteAllTextAsync(tempMetadata,
                        JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);
                    File.Move(tempMetadata, localMetadata, true);
                    await File.WriteAllTextAsync(_statePath,
                        JsonSerializer.Serialize(new { nextIndex = selectedIndex + 1, updatedAtUtc = DateTime.UtcNow }), cancellationToken);

                    return new PublishedWallpaper(schoolId + "-" + imageId, localImage, localMetadata, schoolName,
                        schoolLocation, description.Concise, description.Full, title, sourcePage, license, artist);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "高校图库资源不可用，继续尝试下一个候选：{School}", ReadString(selected.School, "name"));
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "读取已发布高校图库失败；将回退至在线来源扫描。");
            return null;
        }
        finally { _selectionLock.Release(); }
    }

    private async Task<string> EnsureSchoolPackageAsync(JsonElement school, CancellationToken cancellationToken)
    {
        var schoolId = ReadString(school, "id");
        var asset = ReadString(school, "packageAsset");
        var expectedHash = ReadString(school, "packageSha256").ToLowerInvariant();
        var expectedSize = school.GetProperty("packageSizeBytes").GetInt64();
        var destination = Path.Combine(_schoolCacheFolder, SafeName(schoolId));
        var marker = Path.Combine(destination, ".package-manifest.json");
        try
        {
            if (File.Exists(marker))
            {
                using var existing = JsonDocument.Parse(await File.ReadAllTextAsync(marker, cancellationToken));
                if (ReadString(existing.RootElement, "sha256").Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    var allPresent = true;
                    foreach (var image in school.GetProperty("images").EnumerateArray())
                    {
                        try
                        {
                            VerifyFileHash(ResolvePackagePath(destination, ReadString(image, "packageImagePath")),
                                ReadString(image, "sha256"), schoolId);
                            var subjectRelative = ReadString(image, "packageSubjectPath");
                            if (!string.IsNullOrWhiteSpace(subjectRelative))
                                VerifyFileHash(ResolvePackagePath(destination, subjectRelative), ReadString(image, "subjectSha256"), schoolId);
                            var maskRelative = ReadString(image, "packageMaskPath");
                            if (!string.IsNullOrWhiteSpace(maskRelative))
                                VerifyFileHash(ResolvePackagePath(destination, maskRelative), ReadString(image, "maskSha256"), schoolId);
                        }
                        catch { allPresent = false; break; }
                    }
                    if (allPresent) return destination;
                }
            }
        }
        catch { }

        var url = AssetBaseUrl + Uri.EscapeDataString(asset);
        var bytes = await SafeHttp.GetBytesAsync(url, MaxPackageBytes, cancellationToken, requireImage: false);
        if (bytes.LongLength != expectedSize)
            throw new InvalidDataException($"高校资源包大小校验失败：{schoolId}。");
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"高校资源包 SHA-256 校验失败：{schoolId}。");

        var temporaryZip = Path.Combine(_dataFolder, "school-" + SafeName(schoolId) + ".tmp.zip");
        var stage = Path.Combine(_schoolCacheFolder, "stage-" + SafeName(schoolId) + "-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(temporaryZip, bytes, cancellationToken);
        Directory.CreateDirectory(stage);
        try
        {
            using (var archive = ZipFile.OpenRead(temporaryZip))
            {
                foreach (var entry in archive.Entries)
                {
                    var path = ResolvePackagePath(stage, entry.FullName);
                    if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(path); continue; }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    entry.ExtractToFile(path, overwrite: true);
                }
            }
            foreach (var image in school.GetProperty("images").EnumerateArray())
            {
                var relative = ReadString(image, "packageImagePath");
                var imagePath = ResolvePackagePath(stage, relative);
                if (!File.Exists(imagePath))
                    throw new InvalidDataException($"高校资源包缺少图片：{schoolId}/{relative}");
                VerifyFileHash(imagePath, ReadString(image, "sha256"), schoolId);
                var subjectRelative = ReadString(image, "packageSubjectPath");
                if (!string.IsNullOrWhiteSpace(subjectRelative))
                    VerifyFileHash(ResolvePackagePath(stage, subjectRelative), ReadString(image, "subjectSha256"), schoolId);
                var maskRelative = ReadString(image, "packageMaskPath");
                if (!string.IsNullOrWhiteSpace(maskRelative))
                    VerifyFileHash(ResolvePackagePath(stage, maskRelative), ReadString(image, "maskSha256"), schoolId);
            }
            await File.WriteAllTextAsync(Path.Combine(stage, ".package-manifest.json"),
                JsonSerializer.Serialize(new { sha256 = expectedHash, sizeBytes = expectedSize, cachedAtUtc = DateTime.UtcNow }), cancellationToken);
            var backup = destination + ".previous";
            if (Directory.Exists(backup)) Directory.Delete(backup, true);
            if (Directory.Exists(destination)) Directory.Move(destination, backup);
            try
            {
                Directory.Move(stage, destination);
                if (Directory.Exists(backup)) Directory.Delete(backup, true);
            }
            catch
            {
                if (!Directory.Exists(destination) && Directory.Exists(backup)) Directory.Move(backup, destination);
                throw;
            }
            return destination;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, true);
            if (File.Exists(temporaryZip)) File.Delete(temporaryZip);
        }
    }

    private static void VerifyFileHash(string path, string expectedHash, string schoolId)
    {
        if (!File.Exists(path)) throw new InvalidDataException($"高校资源包文件缺失：{schoolId}/{Path.GetFileName(path)}");
        if (string.IsNullOrWhiteSpace(expectedHash)) return;
        var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        if (!actual.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"高校资源文件 SHA-256 校验失败：{schoolId}/{Path.GetFileName(path)}");
    }

    private void CopyOptionalPackageAsset(JsonElement image, string packageFolder, string propertyName, string destination)
    {
        var relative = ReadString(image, propertyName);
        if (string.IsNullOrWhiteSpace(relative)) return;
        var source = ResolvePackagePath(packageFolder, relative);
        if (File.Exists(source)) CopyAtomically(source, destination);
    }

    private static void CopyAtomically(string source, string destination)
    {
        if (File.Exists(destination) && new FileInfo(destination).Length == new FileInfo(source).Length &&
            SHA256.HashData(File.ReadAllBytes(destination)).SequenceEqual(SHA256.HashData(File.ReadAllBytes(source)))) return;
        var temporary = destination + ".tmp";
        File.Copy(source, temporary, true);
        File.Move(temporary, destination, true);
    }

    private bool IsCategoryEnabled(JsonElement school)
    {
        var projects = school.TryGetProperty("projects", out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : Array.Empty<string>();
        if (projects.Contains("985", StringComparer.OrdinalIgnoreCase)) return _settings.Data.Show985Universities;
        if (projects.Contains("211", StringComparer.OrdinalIgnoreCase)) return _settings.Data.Show211Universities;
        return _settings.Data.ShowOtherUniversities;
    }

    private (string Concise, string Full, string Source) ReadDescription(string packageFolder)
    {
        try
        {
            var path = Path.Combine(packageFolder, "description.json");
            using var description = JsonDocument.Parse(File.ReadAllText(path));
            var concise = ReadString(description.RootElement, "concise");
            var full = ReadString(description.RootElement, "full");
            var source = "";
            if (description.RootElement.TryGetProperty("sources", out var sources) &&
                sources.ValueKind == JsonValueKind.Array && sources.GetArrayLength() > 0)
                source = ReadString(sources[0], "url");
            return (concise, full, source);
        }
        catch { return ("", "", ""); }
    }

    private static string ResolvePackagePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) throw new InvalidDataException("资源包内路径为空。");
        var basePath = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(basePath, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("资源包包含越界文件路径。");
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
