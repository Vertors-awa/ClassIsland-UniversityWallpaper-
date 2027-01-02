using System.Collections.Concurrent;
using System.IO;
using System.Text.RegularExpressions;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClassIsland.UniversityWallpaper.Services;

/// <summary>从 Wikidata 获取中国大陆高校基本信息，从 Wikimedia Commons 获取有明确开放许可的校园照片。</summary>
public sealed class CampusResourceRefreshReport
{
    public DateTime StartedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public bool Succeeded { get; set; }
    public string? FailureReason { get; set; }
    public int UniversityCount { get; set; }
    public int UniversitiesTried { get; set; }
    public int ImagesFound { get; set; }
    public int ImageDownloadFailures { get; set; }
    public int ImageProcessingFailures { get; set; }
    public List<string> SourceDiagnostics { get; set; } = new();
    public string? UniversityName { get; set; }
    public string? UniversityLocation { get; set; }
    public string? UniversityDescription { get; set; }
    public string? UniversityFullDescription { get; set; }
    public string? ImageTitle { get; set; }
    public string? ImageSource { get; set; }
    public string? License { get; set; }
    public string? Artist { get; set; }
    public string? Credit { get; set; }
    public bool AttributionRequired { get; set; }
    public string? WallpaperPath { get; set; }
    public bool MetadataSaved { get; set; }
}

public sealed class CampusContentService
{
    public CampusResourceRefreshReport LastRefreshReport { get; private set; } = new();

    private readonly string _configFolder;
    private readonly string _wallpapersFolder;
    private readonly string _cacheFolder;
    private readonly string _historyFile;
    private readonly string _activeManifestFile;
    private readonly Random _random = new();
    private readonly CustomImageSourceService _customSources;
    private readonly RemoteConfigurationService _remoteConfiguration;
    private readonly PublishedResourceService _publishedResources;
    private static readonly SemaphoreSlim MonoRollGate = new(1, 1);
    private static List<LicensedImage>? _monoRollCache;
    private static DateTime _monoRollCacheExpiresUtc;
    private static readonly Uri MonoRollPage = new("https://thisis.host/monoroll/");
    private static readonly Uri MonoRollModule = new("https://exam.thisis.host/monoroll.js");
    private static readonly Uri MonoRollGallery = new("https://exam.thisis.host/config/gallery.js");
    private static readonly Uri MonoRollLicense = new("https://creativecommons.org/licenses/by-nc-sa/4.0/deed.zh");
    private static string LastMonoRollDiagnostic = "MonoRoll 尚未检查。";
    private static string LastOpenverseDiagnostic = "Openverse 尚未检查。";
    private static string LastCommonsDiagnostic = "Wikimedia Commons 尚未检查。";
    private static DateTime OpenverseUnavailableUntilUtc = DateTime.MinValue;
    private static DateTime CommonsUnavailableUntilUtc = DateTime.MinValue;
    private static readonly ConcurrentDictionary<string, DateTime> OfficialSourceCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (string Html, DateTime ExpiresUtc)> OfficialPageCache = new(StringComparer.OrdinalIgnoreCase);


    public CampusContentService(string configFolder, CustomImageSourceService customSources, RemoteConfigurationService remoteConfiguration, PublishedResourceService publishedResources)
    {
        _customSources = customSources;
        _remoteConfiguration = remoteConfiguration;
        _publishedResources = publishedResources;
        _configFolder = configFolder;
        _wallpapersFolder = Path.Combine(configFolder, "Wallpapers");
        _cacheFolder = Path.Combine(configFolder, "Cache");
        _historyFile = Path.Combine(configFolder, "history.json");
        _activeManifestFile = Path.Combine(_wallpapersFolder, "active-resource.json");
        Directory.CreateDirectory(_wallpapersFolder);
        Directory.CreateDirectory(_cacheFolder);
    }

    public async Task<string?> RefreshAsync(CancellationToken cancellationToken)
    {
        var report = new CampusResourceRefreshReport();
        LastRefreshReport = report;
        _customSources.ResetDiagnostics();
        lock (LastSourceDiagnosticsLock) LastCustomImageDiagnostics.Clear();
        Interlocked.Exchange(ref LastPrefetchedImageCount, 0);
        LastMonoRollDiagnostic = "MonoRoll 尚未检查。";
        LastOpenverseDiagnostic = "Openverse 尚未检查。";
        LastCommonsDiagnostic = "Wikimedia Commons 尚未检查。";
        LastOfficialSourceDiagnostic = "高校官网/省级招考平台图片来源尚未检查。";

        try
        {
            var personalSettings = _customSources.Settings.Data;
            var usePersonalSources = personalSettings.EnablePersonalUseOfficialImages &&
                personalSettings.UsePersonalUseSourcesNextRefresh;
            if (personalSettings.EnablePersonalUseOfficialImages)
            {
                personalSettings.UsePersonalUseSourcesNextRefresh = !personalSettings.UsePersonalUseSourcesNextRefresh;
                _customSources.Settings.Save();
            }

            if (!usePersonalSources)
            {
                var publishedPath = ApplyPublishedResource(
                    await _publishedResources.GetNextWallpaperAsync(cancellationToken), report);
                if (publishedPath is not null) return publishedPath;
            }

            var schools = FilterUniversitiesByCategory(await GetUniversitiesAsync(cancellationToken));
            report.UniversityCount = schools.Count;
            if (schools.Count == 0)
            {
                report.FailureReason = "高校目录为空：请检查内置目录、远程目录及高校分类筛选设置。";
                return null;
            }

            // Scan every school, including schools used in previous rounds. History only
            // affects ordering; it must never shorten this round's catalog traversal.
            var history = LoadHistory();
            var orderedSchools = schools
                .OrderBy(school => history.Contains(school.Id) ? 1 : 0)
                .ThenBy(school => (school.Projects ?? string.Empty).Contains("985", StringComparison.OrdinalIgnoreCase) ? 0 :
                    (school.Projects ?? string.Empty).Contains("211", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ThenBy(_ => _random.Next())
                .ToList();

            var discovered = new List<(University School, LicensedImage Image, string ImagePath, int Score)>();
            foreach (var school in orderedSchools)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.UniversitiesTried++;
                var rejectedImageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<LicensedImage> images;
                try
                {
                    images = await FindLicensedImagesAsync(school, cancellationToken, rejectedImageUrls);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    report.SourceDiagnostics.Add($"高校“{school.Name}”来源扫描失败，继续遍历后续高校：{DescribeException(ex)}");
                    continue;
                }
                report.SourceDiagnostics.Add($"高校“{school.Name}”：来源检索完成，获得 {images.Count} 张候选。");
                foreach (var image in images)
                {
                    report.ImagesFound++;
                    try
                    {
                        var imagePath = await CacheImageAsync(image, cancellationToken);
                        discovered.Add((school, image, imagePath, ScoreImageCandidate(school, image, imagePath)));
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        report.ImageDownloadFailures++;
                        report.SourceDiagnostics.Add($"图片下载/解码失败（{school.Name} / {image.Title}）：{DescribeException(ex)}");
                        rejectedImageUrls.Add(image.DownloadUrl);
                    }
                }
            }

            report.SourceDiagnostics.Add($"高校目录遍历完成：{report.UniversitiesTried}/{report.UniversityCount} 所；收集 {discovered.Count} 张通过下载和图像解码校验的候选。");
            report.SourceDiagnostics.Add($"图片候选并发上限：32；本轮预取成功 {Volatile.Read(ref LastPrefetchedImageCount)} 张。");
            report.SourceDiagnostics.AddRange(_customSources.LastDiagnostics.TakeLast(24));
            lock (LastSourceDiagnosticsLock) report.SourceDiagnostics.AddRange(LastCustomImageDiagnostics.TakeLast(24));
            if (!string.Equals(LastOfficialSourceDiagnostic, "高校官网/省级招考平台图片来源尚未检查。", StringComparison.Ordinal))
                report.SourceDiagnostics.Add(LastOfficialSourceDiagnostic);
            if (!string.IsNullOrWhiteSpace(LastMonoRollDiagnostic)) report.SourceDiagnostics.Add(LastMonoRollDiagnostic);
            if (_customSources.Settings.Data.EnableInternationalSources)
            {
                if (!string.Equals(LastOpenverseDiagnostic, "Openverse 尚未检查。", StringComparison.Ordinal))
                    report.SourceDiagnostics.Add(LastOpenverseDiagnostic);
                if (!string.Equals(LastCommonsDiagnostic, "Wikimedia Commons 尚未检查。", StringComparison.Ordinal))
                    report.SourceDiagnostics.Add(LastCommonsDiagnostic);
            }

            if (discovered.Count == 0)
            {
                if (usePersonalSources)
                {
                    var publishedFallback = ApplyPublishedResource(
                        await _publishedResources.GetNextWallpaperAsync(cancellationToken), report);
                    if (publishedFallback is not null) return publishedFallback;
                }
                report.FailureReason = $"已完整遍历 {report.UniversitiesTried}/{report.UniversityCount} 所高校及其启用来源，但没有图片通过相关性、许可、安全、下载和解码校验。旧壁纸保持不变。";
                return null;
            }

            // Selection happens only after the complete catalog scan. Try candidates in
            // descending relevance/quality order; a failed composition falls through to
            // the next fully downloaded candidate without publishing a partial resource.
            foreach (var selected in discovered.OrderByDescending(item => item.Score))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var school = selected.School;
                var image = selected.Image;
                var resourceId = Guid.NewGuid().ToString("N");
                var output = Path.Combine(_wallpapersFolder, $"campus-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{SafeName(school.Id)}-{resourceId[..8]}.jpg");
                var pendingImage = Path.Combine(_cacheFolder, $"campus-{resourceId}.pending");
                var metadataPath = Path.ChangeExtension(output, ".source.json");
                var pendingMetadata = metadataPath + ".tmp";
                try
                {
                    var imageResolutionScale = CopyImageForWallpaper(selected.ImagePath, pendingImage);
                    var metadata = JsonSerializer.Serialize(new
                    {
                        ResourceId = resourceId,
                        SchoolId = school.Id,
                        Layout = GetLayout(school.Id),
                        school.Name, school.Location, school.Description, school.Source, school.Projects,
                        school.OfficialHomepage, school.OfficialPages, school.OfficialSummary, school.AdmissionsSourcePage,
                        school.DescriptionSource, school.DescriptionRetrievedAtUtc,
                        ImageResolutionScale = imageResolutionScale,
                        image.Title, image.SourcePage, image.License, image.LicenseUrl,
                        image.Artist, image.Credit, image.AttributionRequired,
                        SelectionScore = selected.Score,
                        CatalogUniversitiesScanned = report.UniversitiesTried,
                        RetrievedAtUtc = DateTime.UtcNow
                    }, new JsonSerializerOptions { WriteIndented = true });
                    await File.WriteAllTextAsync(pendingMetadata, metadata, cancellationToken);
                    File.Move(pendingMetadata, metadataPath, true);
                    File.Move(pendingImage, output);
                    ActivateResource(resourceId, output, metadataPath);
                    history.Add(school.Id);
                    try { SaveHistory(history); } catch { /* History is advisory after resource commit. */ }

                    report.UniversityName = school.Name;
                    report.UniversityLocation = school.Location;
                    report.UniversityDescription = school.Description;
                    report.UniversityFullDescription = string.IsNullOrWhiteSpace(school.OfficialSummary) ? school.Description : school.OfficialSummary;
                    report.ImageTitle = image.Title;
                    report.ImageSource = image.SourcePage;
                    report.License = image.License;
                    report.Artist = image.Artist;
                    report.Credit = image.Credit;
                    report.AttributionRequired =
                        image.AttributionRequired.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                        image.AttributionRequired.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                        image.AttributionRequired.Equals("required", StringComparison.OrdinalIgnoreCase);
                    report.Succeeded = true;
                    report.MetadataSaved = File.Exists(metadataPath);
                    report.WallpaperPath = output;
                    report.CompletedAtUtc = DateTime.UtcNow;
                    report.SourceDiagnostics.Add($"已完成全目录扫描并评分；最终选择“{school.Name} / {image.Title}”（评分 {selected.Score}）。");
                    return output;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    report.ImageProcessingFailures++;
                    report.SourceDiagnostics.Add($"图片处理/资源提交失败（{school.Name} / {image.Title}）：{DescribeException(ex)}；继续尝试下一候选，旧活动资源保持不变。");
                }
                finally
                {
                    if (File.Exists(pendingImage)) File.Delete(pendingImage);
                    if (File.Exists(pendingMetadata)) File.Delete(pendingMetadata);
                }
            }

            report.FailureReason = $"已完整遍历 {report.UniversitiesTried}/{report.UniversityCount} 所高校并筛选 {discovered.Count} 张候选，但所有候选均未能成功合成/提交壁纸；旧壁纸保持不变。";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            report.FailureReason = $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            report.CompletedAtUtc ??= DateTime.UtcNow;
        }
        return null;
    }

        private string? ApplyPublishedResource(PublishedWallpaper? published, CampusResourceRefreshReport report)
    {
        if (published is null) return null;
        ActivateResource(published.ResourceId, published.ImagePath, published.MetadataPath);
        report.UniversityCount = 112;
        report.UniversitiesTried = 112;
        report.ImagesFound = 1;
        report.Succeeded = true;
        report.UniversityName = published.UniversityName;
        report.UniversityLocation = published.Location;
        report.UniversityDescription = published.Description;
        report.UniversityFullDescription = string.IsNullOrWhiteSpace(published.FullDescription) ? published.Description : published.FullDescription;
        report.ImageTitle = published.Title;
        report.ImageSource = published.SourcePage;
        report.License = published.License;
        report.Artist = published.Artist;
        report.Credit = $"{published.Title} · {published.Artist} · {published.License}";
        report.AttributionRequired = published.License.Contains("BY", StringComparison.OrdinalIgnoreCase);
        report.WallpaperPath = published.ImagePath;
        report.MetadataSaved = File.Exists(published.MetadataPath);
        report.SourceDiagnostics.Add(_publishedResources.Status);
        report.SourceDiagnostics.Add("已从预制高校图库选择一张图片；后续刷新将轮换图库资源。");
        report.CompletedAtUtc = DateTime.UtcNow;
        return published.ImagePath;
    }

    public string? GetActiveFullDescription()
    {
        try
        {
            if (!File.Exists(_activeManifestFile)) return null;
            using var manifest = JsonDocument.Parse(File.ReadAllText(_activeManifestFile));
            if (!manifest.RootElement.TryGetProperty("ActiveMetadataFileName", out var nameValue) ||
                nameValue.ValueKind != JsonValueKind.String) return null;
            var name = nameValue.GetString();
            if (string.IsNullOrWhiteSpace(name) || !string.Equals(name, Path.GetFileName(name), StringComparison.Ordinal))
                return null;
            var metadataPath = Path.Combine(_wallpapersFolder, name);
            if (!File.Exists(metadataPath)) return null;
            using var metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
            foreach (var field in new[] { "OfficialSummary", "FullDescription", "Description" })
            {
                if (metadata.RootElement.TryGetProperty(field, out var value) &&
                    value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString();
            }
        }
        catch { }
        return null;
    }

    private void ActivateResource(string resourceId, string imagePath, string metadataPath)
    {
        string? previousFileName = null;
        if (File.Exists(_activeManifestFile))
        {
            using var current = JsonDocument.Parse(File.ReadAllText(_activeManifestFile));
            foreach (var propertyName in new[] { "ActiveFileName", "PreviousFileName" })
            {
                if (!current.RootElement.TryGetProperty(propertyName, out var value) ||
                    value.ValueKind != JsonValueKind.String)
                    continue;
                var candidate = value.GetString();
                if (string.IsNullOrWhiteSpace(candidate) ||
                    !string.Equals(candidate, Path.GetFileName(candidate), StringComparison.Ordinal))
                    continue;
                var candidatePath = Path.Combine(_wallpapersFolder, candidate);
                if (File.Exists(candidatePath) && new FileInfo(candidatePath).Length > 0 &&
                    File.Exists(Path.ChangeExtension(candidatePath, ".source.json")))
                {
                    previousFileName = candidate;
                    break;
                }
            }
        }
        else
        {
            // Preserve the best existing legacy cache as the rollback target on first upgrade.
            previousFileName = Directory.EnumerateFiles(_wallpapersFolder)
                .Where(path => !string.Equals(Path.GetFullPath(path), Path.GetFullPath(imagePath), StringComparison.OrdinalIgnoreCase))
                .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".bmp")
                .Where(path => File.Exists(Path.ChangeExtension(path, ".source.json")) && new FileInfo(path).Length > 0)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Select(path => Path.GetFileName(path))
                .FirstOrDefault();
        }

        var manifest = JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            ActiveResourceId = resourceId,
            ActiveFileName = Path.GetFileName(imagePath),
            ActiveMetadataFileName = Path.GetFileName(metadataPath),
            PreviousFileName = previousFileName,
            ActivatedAtUtc = DateTime.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true });
        var temporary = _activeManifestFile + ".tmp";
        File.WriteAllText(temporary, manifest);
        File.Move(temporary, _activeManifestFile, true);
    }

    private List<University> FilterUniversitiesByCategory(List<University> schools)
    {
        var settings = _customSources.Settings.Data;
        return schools.Where(school =>
        {
            var projects = (school.Projects ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var is985 = projects.Any(project => project.Equals("985", StringComparison.OrdinalIgnoreCase));
            var is211 = projects.Any(project => project.Equals("211", StringComparison.OrdinalIgnoreCase));
            if (is985) return settings.Show985Universities;
            if (is211) return settings.Show211Universities;
            return settings.ShowOtherUniversities;
        }).ToList();
    }

    private async Task<List<University>> GetUniversitiesAsync(CancellationToken ct)
    {
        var pluginDirectory = Path.GetDirectoryName(typeof(CampusContentService).Assembly.Location) ?? AppContext.BaseDirectory;
        var bundledPath = Path.Combine(pluginDirectory, "Data", "universities.json");
        var cachePath = Path.Combine(_cacheFolder, "universities.json");
        var list = new List<University>();
        try
        {
            var discovered = await new ProvincialAdmissionsCatalogService(_cacheFolder)
                .DiscoverAsync(pluginDirectory, ct, _customSources.Settings.Data.EnableProvincialAdmissionsSources);
            list.AddRange(discovered.Select(item => new University(
                item.Id, item.Name, item.Location, item.Description, item.Source,
                item.OfficialHomepage, item.Projects, item.OfficialPages, item.OfficialSummary, item.AdmissionsSourcePage)));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* Online directories are optional; keep bundled and cached directories. */ }
        try { if (File.Exists(bundledPath)) list.AddRange(JsonSerializer.Deserialize<List<University>>(await File.ReadAllTextAsync(bundledPath, ct)) ?? new()); } catch { }
        try { if (File.Exists(cachePath)) list.AddRange(JsonSerializer.Deserialize<List<University>>(await File.ReadAllTextAsync(cachePath, ct)) ?? new()); } catch { }
        // Wikidata is opt-in; default mainland-first startup makes no international directory request.
        if (_customSources.Settings.Data.EnableInternationalSources)
        {
        try
        {
        var query = "SELECT ?school ?schoolLabel ?cityLabel ?description WHERE { ?school wdt:P17 wd:Q148; wdt:P31/wdt:P279* ?institutionType. VALUES ?institutionType { wd:Q3918 wd:Q38723 }. OPTIONAL { ?school wdt:P131 ?city. } OPTIONAL { ?school schema:description ?description. FILTER(LANG(?description) = 'zh') } SERVICE wikibase:label { bd:serviceParam wikibase:language 'zh,en'. } } LIMIT 3000";
        var url = "https://query.wikidata.org/sparql?format=json&query=" + Uri.EscapeDataString(query);
        var responseBody = await GetTextSafeAsync(url, 8_000_000, ct, "application/sparql-results+json,application/json");
        using var doc = JsonDocument.Parse(responseBody);
        var online = new List<University>();
        foreach (var row in doc.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray())
        {
            var idUrl = row.GetProperty("school").GetProperty("value").GetString() ?? "";
            var id = idUrl.Split('/').LastOrDefault() ?? "";
            var name = row.GetProperty("schoolLabel").GetProperty("value").GetString() ?? "";
            var city = row.TryGetProperty("cityLabel", out var cityValue) ? cityValue.GetProperty("value").GetString() : null;
            var description = row.TryGetProperty("description", out var descriptionValue) ? descriptionValue.GetProperty("value").GetString() : null;
            if (id.Length > 0 && name.Length > 1 && !name.StartsWith("Q", StringComparison.Ordinal))
                online.Add(new University(id, name, city ?? "中国大陆", description ?? "中国大陆高等教育机构", idUrl));
        }
        list.AddRange(online);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { /* International service unavailable: keep bundled and cached data. */ }
        }
        var merged = list.Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => System.Text.RegularExpressions.Regex.Replace(x.Name, @"[（(].*?[）)]", "").Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(MergeUniversityRecords)
            .ToList();
        // Persist only locally discovered/bundled schools. Remote entries remain separate so
        // disabling remote configuration immediately removes them from the active catalog.
        if (merged.Count > 0) try { await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(merged), ct); } catch { }
        var remoteSchools = _remoteConfiguration.Current.Universities.Select(item => new University(
            item.Id, item.Name, item.Location, item.Description, item.Source,
            item.OfficialHomepage, item.Projects, item.OfficialPages, item.OfficialSummary));
        var combined = merged.Concat(remoteSchools)
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => System.Text.RegularExpressions.Regex.Replace(x.Name, @"[（(].*?[）)]", "").Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(MergeUniversityRecords)
            .ToList();
        return await EnrichDescriptionsFromBaiduBaikeAsync(combined, ct);
    }

    private async Task<List<University>> EnrichDescriptionsFromBaiduBaikeAsync(List<University> schools, CancellationToken ct)
    {
        var cachePath = Path.Combine(_cacheFolder, "baidu-baike-cache.json");
        Dictionary<string, BaiduBaikeCacheEntry> cache;
        try
        {
            cache = File.Exists(cachePath)
                ? JsonSerializer.Deserialize<Dictionary<string, BaiduBaikeCacheEntry>>(await File.ReadAllTextAsync(cachePath, ct)) ?? new()
                : new();
        }
        catch { cache = new(); }

        var updates = new ConcurrentDictionary<string, BaiduBaikeCacheEntry>(StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(schools,
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct },
            async (school, token) =>
            {
                if (cache.TryGetValue(school.Id, out var cached) &&
                    DateTime.UtcNow - cached.RetrievedAtUtc < TimeSpan.FromDays(30) &&
                    !string.IsNullOrWhiteSpace(cached.Summary))
                {
                    updates[school.Id] = cached;
                    return;
                }

                var url = "https://baike.baidu.com/item/" + Uri.EscapeDataString(school.Name);
                try
                {
                    var bytes = await SafeHttp.GetBytesAsync(url, 3_000_000, token,
                        requireImage: false, accept: "text/html,application/xhtml+xml", timeout: TimeSpan.FromSeconds(12),
                        userAgent: "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                    var html = DecodeOfficialPage(bytes);
                    var titleMatch = Regex.Match(html, @"<h1\b[^>]*>(?<title>.*?)</h1>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                    var pageTitle = titleMatch.Success
                        ? CleanBaikeText(titleMatch.Groups["title"].Value)
                        : CleanBaikeText(Regex.Match(html, @"<title\b[^>]*>(?<title>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline).Groups["title"].Value);
                    if (string.IsNullOrWhiteSpace(pageTitle) ||
                        !pageTitle.Contains(school.Name, StringComparison.OrdinalIgnoreCase))
                        return;

                    var summary = ExtractBaikeSummary(html);
                    if (summary.Length < 25) return;
                    if (summary.Length > 520) summary = summary[..520].TrimEnd() + "…";
                    updates[school.Id] = new BaiduBaikeCacheEntry(summary, url, DateTime.UtcNow);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    lock (LastSourceDiagnosticsLock)
                        LastCustomImageDiagnostics.Add($"百度百科“{school.Name}”资料获取失败，保留现有介绍：{DescribeException(ex)}");
                }
            });

        foreach (var item in updates) cache[item.Key] = item.Value;
        try { await File.WriteAllTextAsync(cachePath, JsonSerializer.Serialize(cache, new JsonSerializerOptions { WriteIndented = true }), ct); }
        catch (Exception ex)
        {
            lock (LastSourceDiagnosticsLock) LastCustomImageDiagnostics.Add("百度百科缓存写入失败：" + DescribeException(ex));
        }

        return schools.Select(school =>
        {
            if (!updates.TryGetValue(school.Id, out var entry)) return school;
            return school with
            {
                Description = entry.Summary,
                DescriptionSource = entry.SourceUrl,
                DescriptionRetrievedAtUtc = entry.RetrievedAtUtc
            };
        }).ToList();
    }

    private static string ExtractBaikeSummary(string html)
    {
        var opening = Regex.Match(html,
            @"<div\b(?=[^>]*class\s*=\s*['""][^'""]*\blemma-summary\b[^'""]*['""])[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (opening.Success)
        {
            var tail = html[opening.Index..];
            var divTags = Regex.Matches(tail, @"</?div\b[^>]*>", RegexOptions.IgnoreCase);
            var depth = 0;
            foreach (Match tag in divTags)
            {
                if (tag.Value.StartsWith("</", StringComparison.Ordinal)) depth--;
                else if (!tag.Value.EndsWith("/>", StringComparison.Ordinal)) depth++;
                if (depth == 0)
                    return CleanBaikeText(tail[..(tag.Index + tag.Length)]);
            }
        }

        foreach (var pattern in new[]
        {
            @"<meta\b(?=[^>]*(?:name|property)\s*=\s*['""]description['""])[^>]*content\s*=\s*['""](?<text>[^'""]+)['""]",
            @"<meta\b(?=[^>]*property\s*=\s*['""]og:description['""])[^>]*content\s*=\s*['""](?<text>[^'""]+)['""]"
        })
        {
            var match = Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
            if (match.Success)
            {
                var value = CleanBaikeText(match.Groups["text"].Value);
                if (value.Length >= 25) return value;
            }
        }
        return "";
    }

    private static string CleanBaikeText(string html)
    {
        var value = System.Net.WebUtility.HtmlDecode(Regex.Replace(html, "<.*?>", " "));
        value = Regex.Replace(value, @"\[\s*\d+\s*\]", " ");
        value = Regex.Replace(value, @"\s+", " ").Trim();
        return value;
    }

        private static University MergeUniversityRecords(IEnumerable<University> source)
    {
        var entries = source.ToList();
        var best = entries.OrderByDescending(item => !string.IsNullOrWhiteSpace(item.OfficialHomepage))
            .ThenByDescending(item => item.OfficialPages?.Length ?? 0)
            .ThenByDescending(item => !string.IsNullOrWhiteSpace(item.Projects))
            .First();
        return best with
        {
            Description = entries.OrderByDescending(item => item.Description?.Length ?? 0)
                .Select(item => item.Description).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? best.Description,
            OfficialHomepage = entries.Select(item => item.OfficialHomepage).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            Projects = entries.Select(item => item.Projects).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            OfficialPages = entries.SelectMany(item => item.OfficialPages ?? Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            OfficialSummary = entries.Select(item => item.OfficialSummary).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            AdmissionsSourcePage = entries.Select(item => item.AdmissionsSourcePage).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            DescriptionSource = entries.Select(item => item.DescriptionSource).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            DescriptionRetrievedAtUtc = entries.Select(item => item.DescriptionRetrievedAtUtc).FirstOrDefault(value => value.HasValue)
        };
    }

    private async Task<List<LicensedImage>> FindOpenverseImagesAsync(string schoolName, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var images = new List<LicensedImage>();
        if (DateTime.UtcNow < OpenverseUnavailableUntilUtc)
        {
            LastOpenverseDiagnostic = $"Openverse：此前网络请求失败，暂缓重试至 {OpenverseUnavailableUntilUtc.ToLocalTime():HH:mm}。";
            return images;
        }
        try
        {
            var query = Uri.EscapeDataString($"\"{schoolName}\" campus");
            var endpoint = "https://api.openverse.org/v1/images/?q=" + query +
                "&license=cc-by,cc-by-sa,cc0&category=photograph&aspect_ratio=wide&size=large&page_size=20";
            var bytes = await SafeHttp.GetBytesAsync(endpoint, 5_000_000, ct, requireImage: false,
                accept: "application/json", timeout: TimeSpan.FromSeconds(18));
            using var document = JsonDocument.Parse(bytes);
            if (!document.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                LastOpenverseDiagnostic = "Openverse：API 响应缺少 results 数组。";
                return images;
            }

            var rejected = 0;
            foreach (var item in results.EnumerateArray())
            {
                string Get(string name) => item.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                int Number(string name) => item.TryGetProperty(name, out var value) &&
                    value.TryGetInt32(out var number) ? number : 0;
                var title = Get("title");
                var tags = item.TryGetProperty("tags", out var tagArray) && tagArray.ValueKind == JsonValueKind.Array
                    ? string.Join(" ", tagArray.EnumerateArray().Select(tag =>
                        tag.TryGetProperty("name", out var name) ? name.GetString() : null).Where(x => !string.IsNullOrWhiteSpace(x)))
                    : "";
                if (!IsUniversityPhotoCandidate(title + " " + tags, schoolName, Array.Empty<string>()) ||
                    IsGraphicCandidate(title + " " + tags))
                {
                    rejected++;
                    continue;
                }
                var width = Number("width");
                var height = Number("height");
                if (width < 320 || height < 180) { rejected++; continue; }
                var licenseCode = Get("license").ToLowerInvariant();
                var licenseVersion = Get("license_version");
                var license = (licenseCode, licenseVersion) switch
                {
                    ("cc-by" or "by", "2.0" or "3.0" or "4.0") => "CC BY " + licenseVersion,
                    ("cc-by-sa" or "by-sa", "2.0" or "3.0" or "4.0") => "CC BY-SA " + licenseVersion,
                    ("cc0", "1.0") => "CC0",
                    _ => ""
                };
                var artist = Get("creator");
                var imageUrl = Get("url");
                var sourcePage = Get("foreign_landing_url");
                if (string.IsNullOrWhiteSpace(license) ||
                    string.IsNullOrWhiteSpace(artist) && license.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(imageUrl) || string.IsNullOrWhiteSpace(sourcePage) ||
                    excludedUrls?.Contains(imageUrl) == true)
                {
                    rejected++;
                    continue;
                }
                images.Add(new LicensedImage(title, imageUrl, sourcePage, license, Get("license_url"),
                    artist, Get("attribution"), license.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase) ? "true" : "false"));
            }
            LastOpenverseDiagnostic = $"Openverse：返回 {results.GetArrayLength()} 项，拒绝 {rejected} 项，保留 {images.Count} 个高校校园照片候选。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            OpenverseUnavailableUntilUtc = DateTime.UtcNow.AddHours(6);
            LastOpenverseDiagnostic = "Openverse 请求/解析失败，6 小时内不重复触发超时请求：" + DescribeException(ex);
        }
        return images;
    }

    private async Task<List<LicensedImage>> FindCommonsImagesAsync(string schoolName, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var images = new List<LicensedImage>();
        if (DateTime.UtcNow < CommonsUnavailableUntilUtc)
        {
            LastCommonsDiagnostic = $"Wikimedia Commons：此前网络请求失败，暂缓重试至 {CommonsUnavailableUntilUtc.ToLocalTime():HH:mm}。";
            return images;
        }
        try
        {
            var search = Uri.EscapeDataString($"\"{schoolName}\" campus");
            var url = "https://commons.wikimedia.org/w/api.php?action=query&generator=search&gsrsearch=" + search +
                "&gsrnamespace=6&gsrlimit=20&prop=imageinfo&iiprop=url|extmetadata&iiurlwidth=2400&format=json";
            var responseBody = await GetTextSafeAsync(url, 8_000_000, ct, "application/json");
            using var doc = JsonDocument.Parse(responseBody);
            if (!doc.RootElement.TryGetProperty("query", out var query) ||
                !query.TryGetProperty("pages", out var pages))
            {
                LastCommonsDiagnostic = $"Wikimedia Commons：高校“{schoolName}”没有返回匹配图片。";
                return images;
            }
            foreach (var page in pages.EnumerateObject())
            {
                if (!page.Value.TryGetProperty("imageinfo", out var infos) || infos.GetArrayLength() == 0) continue;
                var info = infos[0];
                if (info.TryGetProperty("width", out var imageWidth) && imageWidth.GetInt32() < 320) continue;
                if (info.TryGetProperty("height", out var imageHeight) && imageHeight.GetInt32() < 180) continue;
                if (!info.TryGetProperty("extmetadata", out var meta)) continue;
                string Get(string key) => meta.TryGetProperty(key, out var value)
                    ? StripHtml(value.TryGetProperty("value", out var inner) ? inner.GetString() ?? "" : "") : "";
                var fileTitle = page.Value.GetProperty("title").GetString() ?? "";
                if (IsGraphicCandidate(fileTitle) ||
                    _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords.Any(keyword =>
                        fileTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase)) ||
                    !IsUniversityPhotoCandidate(fileTitle, schoolName, Array.Empty<string>()))
                    continue;
                var license = Get("LicenseShortName");
                var artist = Get("Artist");
                var allowedLicense =
                    license.StartsWith("CC BY 2.0", StringComparison.OrdinalIgnoreCase) ||
                    license.StartsWith("CC BY 3.0", StringComparison.OrdinalIgnoreCase) ||
                    license.StartsWith("CC BY 4.0", StringComparison.OrdinalIgnoreCase) ||
                    license.StartsWith("CC BY-SA 2.0", StringComparison.OrdinalIgnoreCase) ||
                    license.StartsWith("CC BY-SA 3.0", StringComparison.OrdinalIgnoreCase) ||
                    license.StartsWith("CC BY-SA 4.0", StringComparison.OrdinalIgnoreCase) ||
                    license.StartsWith("CC0", StringComparison.OrdinalIgnoreCase) ||
                    license.Contains("Public domain", StringComparison.OrdinalIgnoreCase) ||
                    license.Contains("公有领域", StringComparison.OrdinalIgnoreCase);
                if (!allowedLicense || (license.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(artist)))
                    continue;
                var imageUrl = info.TryGetProperty("thumburl", out var thumb) ? thumb.GetString() : info.GetProperty("url").GetString();
                if (string.IsNullOrWhiteSpace(imageUrl) || excludedUrls?.Contains(imageUrl) == true) continue;
                images.Add(new LicensedImage(fileTitle, imageUrl,
                    info.GetProperty("descriptionurl").GetString() ?? "https://commons.wikimedia.org/",
                    license, Get("LicenseUrl"), artist, Get("Credit"), Get("AttributionRequired")));
            }
            LastCommonsDiagnostic = $"Wikimedia Commons：高校“{schoolName}”保留 {images.Count} 个通过许可和相关性筛选的候选。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            CommonsUnavailableUntilUtc = DateTime.UtcNow.AddHours(6);
            LastCommonsDiagnostic = "Wikimedia Commons 请求/解析失败，6 小时内不重复触发超时请求：" + DescribeException(ex);
        }
        return images;
    }

    private async Task<List<LicensedImage>> FindOfficialSiteImagesAsync(University school, CancellationToken ct, ISet<string>? excludedUrls)
    {
        if (!_customSources.Settings.Data.EnablePersonalUseOfficialImages)
            return new List<LicensedImage>();

        var pages = new List<(string Url, bool AdmissionsPage)>();
        if (school.OfficialPages is not null)
            pages.AddRange(school.OfficialPages.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => (x, false)));
        // University-owned campus pages and homepage always outrank admissions portals.
        if (!string.IsNullOrWhiteSpace(school.OfficialHomepage))
            pages.Add((school.OfficialHomepage, false));

        // Only pages discovered from the bundled provincial examination-authority index
        // may be treated as admissions sources. Respect the corresponding settings switch.
        if (_customSources.Settings.Data.EnableProvincialAdmissionsSources &&
            school.Id.StartsWith("prov-", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(school.Source, UriKind.Absolute, out var admissionsProfile) &&
                admissionsProfile.Scheme == Uri.UriSchemeHttps)
                pages.Add((school.Source, true));
            if (!string.IsNullOrWhiteSpace(school.AdmissionsSourcePage))
                pages.Add((school.AdmissionsSourcePage, true));
        }

        var blocked = _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords;
        var discoveredImages = new List<LicensedImage>();
        foreach (var (address, admissionsPage) in pages.DistinctBy(x => x.Url, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(address, UriKind.Absolute, out var pageUri) ||
                pageUri.Scheme != Uri.UriSchemeHttps)
                continue;

            // School pages must remain on the verified university domain (including its subdomains).
            // Admissions directory pages are accepted only when discovered directly from the
            // bundled list of provincial examination-authority homepages.
            if (!admissionsPage)
            {
                if (Uri.TryCreate(school.OfficialHomepage, UriKind.Absolute, out var officialUri))
                {
                    static string NormalizeHost(string value) =>
                        value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;
                    var host = NormalizeHost(pageUri.Host);
                    var officialHost = NormalizeHost(officialUri.Host);
                    if (!host.Equals(officialHost, StringComparison.OrdinalIgnoreCase) &&
                        !host.EndsWith("." + officialHost, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                else if (school.OfficialPages?.Contains(address, StringComparer.OrdinalIgnoreCase) != true)
                {
                    // Without a homepage, trust only the exact manually verified gallery URL.
                    continue;
                }
            }
            else if (!school.Id.StartsWith("prov-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (OfficialSourceCooldowns.TryGetValue(pageUri.Host, out var retryAt) && DateTime.UtcNow < retryAt)
                continue;

            try
            {
                string html;
                if (OfficialPageCache.TryGetValue(pageUri.ToString(), out var cachedPage) &&
                    DateTime.UtcNow < cachedPage.ExpiresUtc)
                {
                    html = cachedPage.Html;
                }
                else
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(4));
                    var bytes = await SafeHttp.GetBytesAsync(pageUri.ToString(), 2_000_000, timeout.Token, requireImage: false);
                    html = DecodeOfficialPage(bytes);
                    OfficialPageCache[pageUri.ToString()] = (html, DateTime.UtcNow.AddHours(1));
                    if (OfficialPageCache.Count > 128)
                    {
                        foreach (var entry in OfficialPageCache.Where(item => item.Value.ExpiresUtc <= DateTime.UtcNow)
                                     .Select(item => item.Key).ToArray())
                            OfficialPageCache.TryRemove(entry, out _);
                        if (OfficialPageCache.Count > 128)
                            OfficialPageCache.Clear();
                    }
                }
                if (Regex.IsMatch(html, "禁止下载|不得下载|禁止转载|未经许可不得转载|未经授权不得使用",
                    RegexOptions.IgnoreCase))
                {
                    reportOfficialSourceDiagnostic(school.Name, pageUri, "页面声明禁止下载/转载/使用，已跳过。");
                    continue;
                }

                var pageTitleMatch = Regex.Match(html, "<title[^>]*>(.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                var pageTitle = pageTitleMatch.Success
                    ? System.Net.WebUtility.HtmlDecode(Regex.Replace(pageTitleMatch.Groups[1].Value, "<.*?>", " ")).Trim()
                    : "";
                var tags = Regex.Matches(html, "<img\\b[^>]*>", RegexOptions.IgnoreCase);
                var imageCandidates = new List<(string Title, string Url, string Evidence)>();
                foreach (Match tagMatch in tags)
                {
                    var tag = tagMatch.Value;
                    string? Attr(string name)
                    {
                        var match = Regex.Match(tag, "\\b" + Regex.Escape(name) + "=['\\\"]([^'\\\"]+)['\\\"]", RegexOptions.IgnoreCase);
                        return match.Success ? System.Net.WebUtility.HtmlDecode(match.Groups[1].Value) : null;
                    }
                    var rawImage = Attr("src") ?? Attr("data-src") ?? Attr("data-original") ?? Attr("data-lazy-src");
                    if (string.IsNullOrWhiteSpace(rawImage) || rawImage.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!Uri.TryCreate(pageUri, rawImage, out var imageUri) ||
                        imageUri.Scheme is not ("https" or "http") ||
                        imageUri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
                        imageUri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var alt = Attr("alt") ?? Attr("title") ?? "";
                    var before = Math.Max(0, tagMatch.Index - 700);
                    var after = Math.Min(html.Length, tagMatch.Index + tagMatch.Length + 700);
                    var localContext = html.Substring(before, after - before);
                    if (admissionsPage && !localContext.Contains(school.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var evidence = System.Net.WebUtility.HtmlDecode(pageTitle + " " + alt + " " +
                        pageUri.AbsolutePath + " " + imageUri.AbsolutePath + " " +
                        Regex.Replace(localContext, "<.*?>", " "));
                    if (!IsUniversityPhotoCandidate(school.Name + " " + evidence, school.Name, blocked))
                        continue;
                    if (imageUri.AbsolutePath.Contains("logo", StringComparison.OrdinalIgnoreCase) ||
                        imageUri.AbsolutePath.Contains("avatar", StringComparison.OrdinalIgnoreCase) ||
                        imageUri.AbsolutePath.Contains("qrcode", StringComparison.OrdinalIgnoreCase))
                        continue;
                    imageCandidates.Add((string.IsNullOrWhiteSpace(alt) ? pageTitle : alt, imageUri.ToString(), evidence));
                }

                // OpenGraph images are considered only when the page itself is clearly a campus-photo page.
                var campusPage = Regex.IsMatch(pageTitle + " " + pageUri.AbsolutePath,
                    "校园|校园风光|校园风貌|校园景色|校园掠影|校园全景|校园图片|校园美景|校区介绍",
                    RegexOptions.IgnoreCase);
                if (campusPage)
                {
                    var og = Regex.Match(html,
                        "<meta\\b(?=[^>]*(?:property|name)=['\\\"](?:og:image|twitter:image)['\\\"])[^>]*content=['\\\"]([^'\\\"]+)['\\\"]",
                        RegexOptions.IgnoreCase);
                    if (og.Success && Uri.TryCreate(pageUri, System.Net.WebUtility.HtmlDecode(og.Groups[1].Value), out var ogUri) &&
                        (ogUri.Scheme is "https" or "http") && !ogUri.AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                        imageCandidates.Insert(0, (pageTitle, ogUri.ToString(), pageTitle));
                }

                foreach (var candidate in imageCandidates)
                {
                    if (excludedUrls?.Contains(candidate.Url) == true)
                        continue;
                    var institution = admissionsPage ? "省级招考/招生信息平台" : "高校官方网站";
                    var license = "未声明开放许可；仅作为用户本机个人非商业用途候选，须遵守来源网站条款（不代表获得再分发授权）";
                    var artist = "原网页未标注（来源机构：" + institution + "；请以原页面署名为准）";
                    var credit = "本机个人使用候选；来源页面：" + pageUri;
                    reportOfficialSourceDiagnostic(school.Name, pageUri,
                        $"发现候选“{candidate.Title}”，等待图片分辨率/文件有效性校验。");
                    discoveredImages.Add(new LicensedImage(
                        string.IsNullOrWhiteSpace(candidate.Title) ? school.Name + " 校园图片" : candidate.Title,
                        candidate.Url, pageUri.ToString(), license, "", artist, credit, "true"));
                }
                reportOfficialSourceDiagnostic(school.Name, pageUri, imageCandidates.Count > 0
                    ? $"页面已检查，发现 {imageCandidates.Count} 个校园相关图片候选（页面标题：{pageTitle}）。"
                    : $"页面已检查，未发现符合校园相关性筛选的图片（页面标题：{pageTitle}）。");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                OfficialSourceCooldowns[pageUri.Host] = DateTime.UtcNow.AddMinutes(30);
                reportOfficialSourceDiagnostic(school.Name, pageUri, "读取失败，30 分钟内暂缓重试：" + DescribeException(ex));
            }
        }
        return discoveredImages.GroupBy(x => x.DownloadUrl, StringComparer.OrdinalIgnoreCase).Select(x => x.First()).ToList();
    }

    private static string DecodeOfficialPage(byte[] bytes)
    {
        var prefix = System.Text.Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        var charset = Regex.Match(prefix, @"charset\s*=\s*['""]?(?<name>[-\w]+)", RegexOptions.IgnoreCase)
            .Groups["name"].Value;
        if (charset.Contains("gb", StringComparison.OrdinalIgnoreCase) || charset.Contains("936", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                return System.Text.Encoding.GetEncoding("GBK").GetString(bytes);
            }
            catch { }
        }
        return new System.Text.UTF8Encoding(false, false).GetString(bytes);
    }

    private void reportOfficialSourceDiagnostic(string schoolName, Uri page, string message)
    {
        LastOfficialSourceDiagnostic = $"高校“{schoolName}” / 官方图片来源“{page.Host}”：{message}";
    }

    private static string LastOfficialSourceDiagnostic = "高校官网/省级招考平台图片来源尚未检查。";
    private static readonly object LastSourceDiagnosticsLock = new();
    private static readonly List<string> LastCustomImageDiagnostics = new();
    private static int LastPrefetchedImageCount;

    private async Task<List<LicensedImage>> FindLicensedImagesAsync(University school, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var schoolName = school.Name;
        var officialTask = FindOfficialSiteImagesAsync(school, ct, excludedUrls);
        var customTask = _customSources.GetImagesAsync(schoolName, ct, excludedUrls);
        var monoTask = _customSources.Settings.Data.EnablePersonalUseOfficialImages
            ? FindMonoRollImagesAsync(schoolName, ct, excludedUrls)
            : Task.FromResult(new List<LicensedImage>());
        var internationalEnabled = _customSources.Settings.Data.EnableInternationalSources;
        var openverseTask = internationalEnabled
            ? FindOpenverseImagesAsync(schoolName, ct, excludedUrls)
            : Task.FromResult(new List<LicensedImage>());
        var commonsTask = internationalEnabled
            ? FindCommonsImagesAsync(schoolName, ct, excludedUrls)
            : Task.FromResult(new List<LicensedImage>());
        await Task.WhenAll(officialTask, customTask, monoTask, openverseTask, commonsTask);

        var candidates = new List<LicensedImage>();
        candidates.AddRange(officialTask.Result);
        candidates.AddRange(customTask.Result.Select(candidate => new LicensedImage(
            candidate.Title, candidate.DownloadUrl, candidate.SourcePage, candidate.License,
            candidate.LicenseUrl, candidate.Artist, candidate.Credit, candidate.AttributionRequired)));
        candidates.AddRange(monoTask.Result);
        if (_customSources.Settings.Data.EnablePersonalUseOfficialImages)
        {
            candidates.AddRange(_publishedResources.GetSpecialCandidates(school.Id).Select(candidate =>
                new LicensedImage(candidate.Title, candidate.Url, candidate.Page, candidate.License,
                    candidate.LicenseUrl, candidate.Artist, candidate.Credit, "true")));
        }
        candidates.AddRange(openverseTask.Result);
        candidates.AddRange(commonsTask.Result);

        var blocked = _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords;
        var filenameFiltered = new List<LicensedImage>();
        foreach (var image in candidates)
        {
            if (string.IsNullOrWhiteSpace(image.DownloadUrl) || excludedUrls?.Contains(image.DownloadUrl) == true)
                continue;

            var filenameSignal = EvaluateFilenameSignal(image.DownloadUrl);
            if (filenameSignal.Reject)
            {
                lock (LastSourceDiagnosticsLock)
                    LastCustomImageDiagnostics.Add($"文件名过滤拒绝候选（{schoolName} / {image.Title}）：{filenameSignal.Reason}");
                continue;
            }

            if (IsGraphicCandidate(image.Title + " " + image.DownloadUrl) ||
                !IsUniversityPhotoCandidate(schoolName + " " + image.Title + " " + image.SourcePage, schoolName, blocked))
                continue;

            if (filenameSignal.Penalty > 0)
            {
                lock (LastSourceDiagnosticsLock)
                    LastCustomImageDiagnostics.Add($"文件名宣传倾向降权（{schoolName} / {image.Title}）：-{filenameSignal.Penalty}；{filenameSignal.Reason}");
            }
            filenameFiltered.Add(image);
        }
        candidates = filenameFiltered
            .GroupBy(image => image.DownloadUrl, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();

        if (candidates.Count == 0) return new List<LicensedImage>();
        var usable = new ConcurrentDictionary<int, LicensedImage>();
        await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Count),
            new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct },
            async (index, token) =>
            {
                try
                {
                    await CacheImageAsync(candidates[index], token);
                    usable[index] = candidates[index];
                    Interlocked.Increment(ref LastPrefetchedImageCount);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    lock (LastSourceDiagnosticsLock)
                        LastCustomImageDiagnostics.Add($"图片候选下载/解码失败（{schoolName} / {candidates[index].Title}）：{DescribeException(ex)}");
                }
            });
        return usable.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToList();
    }

    private static int ScoreImageCandidate(University school, LicensedImage image, string imagePath)
    {
        var title = image.Title ?? string.Empty;
        var score = 0;
        var filenameSignal = EvaluateFilenameSignal(image.DownloadUrl);
        score -= filenameSignal.Penalty;
        if (title.Contains(school.Name, StringComparison.OrdinalIgnoreCase)) score += 80;
        var campusTerms = new[] { "校园", "校园风光", "校园风貌", "校园景色", "校区", "教学楼", "图书馆", "操场", "campus", "university grounds" };
        score += campusTerms.Count(term => title.Contains(term, StringComparison.OrdinalIgnoreCase)) * 12;
        if (Uri.TryCreate(school.OfficialHomepage, UriKind.Absolute, out var official) &&
            Uri.TryCreate(image.SourcePage, UriKind.Absolute, out var source) &&
            (source.Host.Equals(official.Host, StringComparison.OrdinalIgnoreCase) ||
             source.Host.EndsWith("." + official.Host, StringComparison.OrdinalIgnoreCase)))
            score += 30;
        if (image.License.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase) ||
            image.License.Equals("CC0", StringComparison.OrdinalIgnoreCase) ||
            image.License.Contains("Public domain", StringComparison.OrdinalIgnoreCase))
            score += 8;
        try
        {
            var info = new FileInfo(imagePath);
            if (info.Length > 2 * 1024 * 1024) score += 8;
            else if (info.Length > 700 * 1024) score += 4;
        }
        catch { }
        return score;
    }

    private static bool IsGraphicCandidate(string value)
    {
        // Strong graphic identifiers remain hard rejects regardless of the source site.
        // Generic publicity wording is deliberately handled as a filename score penalty below.
        string[] rejected =
        {
            "二维码", "扫码", "qrcode", "qr-code", "qr_code", "qr code",
            "截图", "截屏", "screenshot", "screen-shot",
            "logo", "校徽", "校标", "徽标", "标志", "emblem", "crest",
            "公众号", "微信", "wechat", "avatar", "头像",
            "证件照", "证书", "地图导览", "校园地图", "icon"
        };
        return rejected.Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase));
    }

    private static (bool Reject, int Penalty, string Reason) EvaluateFilenameSignal(string downloadUrl)
    {
        string fileName;
        try
        {
            if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
                return (false, 0, "无法从 URL 提取文件名，交由其他过滤方式判断。");

            var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
            var lastSegment = escapedPath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
            fileName = Uri.UnescapeDataString(lastSegment);
            fileName = System.IO.Path.GetFileNameWithoutExtension(fileName.Replace('\\', '/'));
        }
        catch
        {
            return (false, 0, "文件名解析失败，未据此拒绝候选。");
        }

        if (string.IsNullOrWhiteSpace(fileName))
            return (false, 0, "URL 不含可识别文件名，继续其他过滤。");

        string[] strongNegative =
        {
            "二维码", "扫码", "qrcode", "qr-code", "qr_code", "qr code",
            "logo", "校徽", "校标", "徽标", "标志", "emblem", "crest",
            "截图", "截屏", "screenshot", "screen-shot",
            "avatar", "头像", "icon", "证件照", "证书"
        };
        var hardMatch = strongNegative.FirstOrDefault(word =>
            fileName.Contains(word, StringComparison.OrdinalIgnoreCase));
        if (hardMatch is not null)
            return (true, 0, $"文件名“{fileName}”命中强负面关键词“{hardMatch}”。");

        string[] publicityTerms =
        {
            "poster", "海报", "宣传", "招生", "promotion", "promotional",
            "brochure", "flyer", "campaign", "advert", "advertisement", "广告"
        };
        var softMatches = publicityTerms
            .Where(word => fileName.Contains(word, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (softMatches.Length == 0)
            return (false, 0, $"文件名“{fileName}”未命中负面关键词。");

        // Multiple publicity terms increase the penalty, but never reject by filename alone.
        var penalty = Math.Min(45, 18 + (softMatches.Length - 1) * 9);
        return (false, penalty, $"文件名“{fileName}”命中宣传类关键词：{string.Join("、", softMatches)}；保留候选并降低排序。");
    }

    private async Task<List<LicensedImage>> FindMonoRollImagesAsync(string schoolName, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var images = await GetMonoRollImagesAsync(ct);
        var blockedKeywords = _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords;
        var candidates = images.Where(image =>
            IsUniversityPhotoCandidate(image.Title, schoolName, blockedKeywords) &&
            !IsGraphicCandidate(image.Title + " " + image.DownloadUrl) &&
            excludedUrls?.Contains(image.DownloadUrl) != true).ToList();
        LastMonoRollDiagnostic = candidates.Count == 0
            ? $"MonoRoll：图库清单 {images.Count} 项；高校“{schoolName}”没有符合校园照片规则的候选。"
            : $"MonoRoll：高校“{schoolName}”匹配到 {candidates.Count} 项校园照片候选。";
        return candidates;
    }

    private static bool IsUniversityPhotoCandidate(string title, string schoolName, IReadOnlyCollection<string> additionalBlockedKeywords)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        if (additionalBlockedKeywords.Any(keyword => title.Contains(keyword, StringComparison.OrdinalIgnoreCase))) return false;
        var value = title.Trim();

        // Explicitly reject known primary/secondary-school, tutoring and exam-only contexts.
        string[] rejected =
        {
            "小学", "中学", "初中", "高中", "职高", "中职", "幼儿园",
            "培训班", "补习班", "辅导班", "考场", "课桌", "书桌", "作业本"
        };
        if (rejected.Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase)) || IsGraphicCandidate(value)) return false;

        string[] institutionEvidence =
        {
            "大学", "学院", "高校", "研究生院", "本科生院",
            "university", "college", "institute"
        };
        string[] campusEvidence =
        {
            "校园", "校门", "操场", "教学楼", "图书馆", "宿舍", "校区", "校史馆",
            "campus", "building", "library", "dormitory", "residence", "gate",
            "hall", "walkway", "grounds", "student centre", "student center"
        };

        var hasCampusEvidence = campusEvidence.Any(word =>
            value.Contains(word, StringComparison.OrdinalIgnoreCase));
        var hasInstitutionEvidence = institutionEvidence.Any(word =>
            value.Contains(word, StringComparison.OrdinalIgnoreCase));
        var exactSchoolMatch = !string.IsNullOrWhiteSpace(schoolName) &&
            value.Contains(schoolName, StringComparison.OrdinalIgnoreCase);

        // Even an exact university name is insufficient by itself: require a campus-place
        // marker as well. This avoids selecting logos, portraits and unrelated university files.
        return hasCampusEvidence && (exactSchoolMatch || hasInstitutionEvidence);
    }

    private static async Task<List<LicensedImage>> GetMonoRollImagesAsync(CancellationToken ct)
    {
        await MonoRollGate.WaitAsync(ct);
        try
        {
            if (_monoRollCache is not null && DateTime.UtcNow < _monoRollCacheExpiresUtc)
            {
                LastMonoRollDiagnostic = $"MonoRoll：使用缓存图库清单，共 {_monoRollCache.Count} 项。";
                return _monoRollCache;
            }

            // Verify the upstream module still describes the documented data format before parsing it.
            var module = await GetTextSafeAsync(MonoRollModule.ToString(), 2_000_000, ct);
            if (!module.Contains("galleryCollections", StringComparison.Ordinal) ||
                !module.Contains("https://ooo.0x0.ooo/202", StringComparison.Ordinal))
            {
                LastMonoRollDiagnostic = "MonoRoll：上游图库脚本结构与当前解析器不匹配，未尝试下载图片。";
                return _monoRollCache = new List<LicensedImage>();
            }

            var gallery = await GetTextSafeAsync(MonoRollGallery.ToString(), 5_000_000, ct);
            var matches = System.Text.RegularExpressions.Regex.Matches(
                gallery,
                @"\[\s*""(?<author>(?:\\.|[^""])*)""\s*,\s*""(?<name>(?:\\.|[^""])*)""\s*,\s*""(?<path>(?:\\.|[^""])*)""\s*\]");
            var parsed = new List<LicensedImage>();
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                var author = System.Text.RegularExpressions.Regex.Unescape(match.Groups["author"].Value);
                var name = System.Text.RegularExpressions.Regex.Unescape(match.Groups["name"].Value);
                var path = System.Text.RegularExpressions.Regex.Unescape(match.Groups["path"].Value);
                if (string.IsNullOrWhiteSpace(author) || string.IsNullOrWhiteSpace(name) ||
                    !System.Text.RegularExpressions.Regex.IsMatch(path, @"^2/\d{2}/\d{2}/[A-Za-z0-9]+$"))
                    continue;

                var imageUrl = "https://ooo.0x0.ooo/202" + path + ".jpg";
                parsed.Add(new LicensedImage(
                    name,
                    imageUrl,
                    MonoRollPage.ToString(),
                    "CC BY-NC-SA 4.0",
                    MonoRollLicense.ToString(),
                    author,
                    $"《{name}》由 {author} 摄影，来自一卷图库（MonoRoll）。",
                    "true"));
            }

            _monoRollCache = parsed
                .GroupBy(x => x.DownloadUrl, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.First())
                .ToList();
            _monoRollCacheExpiresUtc = DateTime.UtcNow.AddHours(12);
            LastMonoRollDiagnostic = $"MonoRoll：图库清单解析 {parsed.Count} 项；按当前高校相关性规则筛选时逐校判断。";
            return _monoRollCache;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Mainland network restrictions or upstream outages must not block cached wallpapers.
            LastMonoRollDiagnostic = "MonoRoll 请求/解析失败：" + DescribeException(ex);
            return _monoRollCache ?? new List<LicensedImage>();
        }
        finally { MonoRollGate.Release(); }
    }

    private static async Task<string> GetTextSafeAsync(string address, int maxBytes, CancellationToken ct, string? accept = null)
    {
        var bytes = await SafeHttp.GetBytesAsync(address, maxBytes, ct, requireImage: false,
            accept: accept, timeout: TimeSpan.FromSeconds(35));
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private async Task<string> CacheImageAsync(LicensedImage image, CancellationToken ct)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(image.DownloadUrl))).ToLowerInvariant();
        var path = Path.Combine(_cacheFolder, key + ".jpg");
        var bytes = File.Exists(path)
            ? await File.ReadAllBytesAsync(path, ct)
            : await SafeHttp.GetBytesAsync(image.DownloadUrl, 25_000_000, ct, requireImage: true);
        try
        {
            ValidateImageBytes(bytes);
        }
        catch
        {
            if (File.Exists(path)) File.Delete(path);
            throw;
        }
        if (!File.Exists(path))
            await File.WriteAllBytesAsync(path, bytes, ct);
        return path;
    }

    private static void ValidateImageBytes(byte[] bytes)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (frame.PixelWidth < 320 || frame.PixelHeight < 180)
                    throw new InvalidDataException($"图片分辨率过低：{frame.PixelWidth}×{frame.PixelHeight}；最低要求 320×180。");

                try
                {
                    var scale = Math.Min(1.0, 1024.0 / Math.Max(frame.PixelWidth, frame.PixelHeight));
                    BitmapSource scanSource = frame;
                    if (scale < 1.0)
                        scanSource = new TransformedBitmap(frame, new System.Windows.Media.ScaleTransform(scale, scale));
                    var rgb = new FormatConvertedBitmap(scanSource, PixelFormats.Rgb24, null, 0);
                    var pixels = new byte[rgb.PixelWidth * rgb.PixelHeight * 3];
                    rgb.CopyPixels(pixels, rgb.PixelWidth * 3, 0);
                    var qrReader = new ZXing.BarcodeReaderGeneric();
                    qrReader.Options.PossibleFormats = new List<ZXing.BarcodeFormat> { ZXing.BarcodeFormat.QR_CODE };
                    qrReader.Options.TryHarder = true;
                    qrReader.Options.TryInverted = true;
                    var qr = qrReader.Decode(pixels, rgb.PixelWidth, rgb.PixelHeight, ZXing.RGBLuminanceSource.BitmapFormat.RGB24);
                    if (qr is not null)
                        throw new InvalidDataException("图片内容检测到 QR 二维码，已拒绝该候选。");
                }
                catch (InvalidDataException) { throw; }
                catch { /* A QR decoder failure must not invalidate an otherwise decodable photo. */ }
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidDataException("图片格式或分辨率校验失败。", failure);
    }

    private static double CopyImageForWallpaper(string imagePath, string outputPath)
    {
        var decoder = BitmapDecoder.Create(new Uri(Path.GetFullPath(imagePath)),
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (decoder.Frames.Count == 0) throw new InvalidDataException("图片没有可解码帧。");
        BitmapSource source = decoder.Frames[0];
        const double targetAspect = 16.0 / 9.0;
        var aspect = source.PixelWidth / (double)Math.Max(1, source.PixelHeight);
        if (aspect > targetAspect)
        {
            var cropWidth = Math.Max(1, (int)Math.Round(source.PixelHeight * targetAspect));
            source = new CroppedBitmap(source, new Int32Rect(Math.Max(0, (source.PixelWidth - cropWidth) / 2), 0, cropWidth, source.PixelHeight));
        }
        else if (aspect < targetAspect)
        {
            var cropHeight = Math.Max(1, (int)Math.Round(source.PixelWidth / targetAspect));
            source = new CroppedBitmap(source, new Int32Rect(0, Math.Max(0, (source.PixelHeight - cropHeight) / 2), source.PixelWidth, cropHeight));
        }
        var converted = new FormatConvertedBitmap(source, PixelFormats.Bgr24, null, 0);
        var encoder = new JpegBitmapEncoder { QualityLevel = 94 };
        encoder.Frames.Add(BitmapFrame.Create(converted));
        using (var stream = File.Create(outputPath)) encoder.Save(stream);
        return Math.Clamp(Math.Min(source.PixelWidth / 1920.0, source.PixelHeight / 1080.0), 0.5, 2.0);
    }

    private static double ComposeWallpaper(string imagePath, string outputPath, University school, LicensedImage image)
    {
        Exception? failure = null;
        var imageResolutionScale = 1.0;
        var thread = new Thread(() =>
        {
            try { imageResolutionScale = ComposeWallpaperCore(imagePath, outputPath, school, image); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("生成校园壁纸失败。", failure);
        return imageResolutionScale;
    }

    private static double ComposeWallpaperCore(string imagePath, string outputPath, University school, LicensedImage image)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = new Uri(imagePath);
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();
        if (bitmap.PixelWidth < 320 || bitmap.PixelHeight < 180)
            throw new InvalidDataException($"图片分辨率过低：{bitmap.PixelWidth}×{bitmap.PixelHeight}；最低要求 320×180。");

        // Keep a 16:9 desktop composition, but scale text sizing according to the
        // detected source pixel density so low-resolution and 4K photos both fit cleanly.
        var imageResolutionScale = Math.Clamp(
            Math.Sqrt((double)bitmap.PixelWidth * bitmap.PixelHeight / (1920d * 1080d)), 0.72, 1.28);
        const int width = 1920, height = 1080;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(0, 0, width, height));
            var layout = GetLayout(school.Id);
            if (layout == 0)
            {
                DrawCover(dc, bitmap, new Rect(0, 0, width, height));
                dc.DrawRectangle(new LinearGradientBrush(Color.FromArgb(220, 0, 0, 0), Color.FromArgb(0, 0, 0, 0), 90), null, new Rect(0, 0, width, height));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(210, 8, 15, 28)), null, new Rect(72, 660, 1120, 340));
                DrawText(dc, school.Name, 58, Brushes.White, new Rect(112, 710, 1020, 100), true);
                DrawText(dc, school.Location, 29, Brushes.White, new Rect(116, 820, 1000, 55), false);
                DrawText(dc, BuildUniversityIntroduction(school), AdaptiveFontSize(BuildUniversityIntroduction(school), 1000, 70, 21 * imageResolutionScale), Brushes.White, new Rect(116, 885, 1000, 70), false);
            }
            else if (layout == 1)
            {
                DrawCover(dc, bitmap, new Rect(0, 0, width, height));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(225, 8, 15, 28)), null, new Rect(1330, 0, 590, height));
                DrawText(dc, school.Name, 52, Brushes.White, new Rect(1380, 170, 480, 220), true);
                DrawText(dc, school.Location, 27, Brushes.White, new Rect(1380, 420, 470, 100), false);
                DrawText(dc, BuildUniversityIntroduction(school), AdaptiveFontSize(BuildUniversityIntroduction(school), 470, 250, 18 * imageResolutionScale), Brushes.White, new Rect(1380, 540, 470, 250), false);
            }
            else if (layout == 2)
            {
                DrawCover(dc, bitmap, new Rect(0, 0, width, 760));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(245, 10, 18, 32)), null, new Rect(0, 760, width, 320));
                DrawText(dc, school.Name, 52, Brushes.White, new Rect(76, 800, 800, 85), true);
                DrawText(dc, school.Location, 26, Brushes.White, new Rect(80, 895, 700, 50), false);
                DrawText(dc, BuildUniversityIntroduction(school), AdaptiveFontSize(BuildUniversityIntroduction(school), 980, 130, 19 * imageResolutionScale), Brushes.White, new Rect(850, 810, 980, 130), false);
            }
            else
            {
                DrawCover(dc, bitmap, new Rect(0, 0, 1180, height));
                dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(245, 10, 18, 32)), null, new Rect(1180, 0, 740, height));
                DrawText(dc, school.Name, 52, Brushes.White, new Rect(1250, 190, 600, 190), true);
                DrawText(dc, school.Location, 27, Brushes.White, new Rect(1250, 420, 600, 65), false);
                DrawText(dc, BuildUniversityIntroduction(school), AdaptiveFontSize(BuildUniversityIntroduction(school), 600, 260, 18 * imageResolutionScale), Brushes.White, new Rect(1250, 520, 600, 260), false);
            }
            DrawText(dc, $"图片：{image.Title}  ·  作者：{image.Artist}  ·  许可：{image.License}  ·  来源：{image.SourcePage}",
                12, Brushes.White, new Rect(35, 1038, 1850, 28), false);
        }

        var render = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        render.Render(visual);
        var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
        encoder.Frames.Add(BitmapFrame.Create(render));
        using var file = File.Create(outputPath);
        encoder.Save(file);
        return imageResolutionScale;
    }

    private static string BuildUniversityIntroduction(University school)
    {
        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(school.Description))
            sections.Add((string.IsNullOrWhiteSpace(school.DescriptionSource) ? "学校概况" : "学校概况（百度百科）") + "\n" + school.Description.Trim());
        if (!string.IsNullOrWhiteSpace(school.OfficialSummary))
            sections.Add("办学与发展\n" + school.OfficialSummary.Trim());
        if (!string.IsNullOrWhiteSpace(school.Projects))
            sections.Add("高校类别\n" + school.Projects.Replace(",", " · "));
        if (!string.IsNullOrWhiteSpace(school.Location))
            sections.Add("所在地\n" + school.Location.Trim());
        if (!string.IsNullOrWhiteSpace(school.OfficialHomepage))
            sections.Add("官方资料\n" + school.OfficialHomepage);
        var text = string.Join("\n\n", sections);
        return text.Length > 420 ? text[..420].TrimEnd() + "…" : text;
    }

    private static double AdaptiveFontSize(string text, double width, double height, double preferred)
    {
        var estimatedLines = Math.Max(1, text.Split('\n').Sum(line =>
            Math.Max(1, (int)Math.Ceiling(line.Length * preferred / Math.Max(1, width)))));
        var availableLines = Math.Max(1, height / (preferred * 1.45));
        var scale = Math.Min(1.0, Math.Sqrt(availableLines / estimatedLines));
        return Math.Clamp(preferred * scale, 13, preferred);
    }

    private static void DrawCover(DrawingContext dc, BitmapSource bitmap, Rect bounds)
    {
        var scale = Math.Max(bounds.Width / bitmap.PixelWidth, bounds.Height / bitmap.PixelHeight);
        var width = bitmap.PixelWidth * scale;
        var height = bitmap.PixelHeight * scale;
        dc.DrawImage(bitmap, new Rect(bounds.X + (bounds.Width - width) / 2,
            bounds.Y + (bounds.Height - height) / 2, width, height));
    }

    private static void DrawText(DrawingContext dc, string text, double size, Brush brush, Rect bounds, bool bold)
    {
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.GetCultureInfo("zh-CN"),
            FlowDirection.LeftToRight, new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), size, brush, 1.0);
        formatted.MaxTextWidth = bounds.Width; formatted.MaxTextHeight = bounds.Height; formatted.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(formatted, new Point(bounds.X, bounds.Y));
    }

    private HashSet<string> LoadHistory()
    {
        try { return File.Exists(_historyFile) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(_historyFile)) ?? new() : new(); }
        catch { return new(); }
    }
    private void SaveHistory(HashSet<string> history) => File.WriteAllText(_historyFile, JsonSerializer.Serialize(history));
    private static int GetLayout(string schoolId) => (int)((uint)schoolId.GetHashCode() % 4);
    private static string SafeName(string value) => string.Concat(value.Select(c => char.IsLetterOrDigit(c) ? c : '_'));
    private static string StripHtml(string value) => System.Text.RegularExpressions.Regex.Replace(value, "<.*?>", "").Trim();
    private static string DescribeException(Exception ex)
    {
        var parts = new List<string>();
        for (var current = ex; current is not null; current = current.InnerException!)
        {
            parts.Add($"{current.GetType().Name}: {current.Message}");
            if (current.InnerException is null) break;
        }
        return string.Join(" → ", parts);
    }
    private sealed record University(string Id, string Name, string Location, string Description, string Source,
        string? OfficialHomepage = null, string? Projects = null, string[]? OfficialPages = null,
        string? OfficialSummary = null, string? AdmissionsSourcePage = null,
        string? DescriptionSource = null, DateTime? DescriptionRetrievedAtUtc = null);
    private sealed record BaiduBaikeCacheEntry(string Summary, string SourceUrl, DateTime RetrievedAtUtc);
    private sealed record LicensedImage(string Title, string DownloadUrl, string SourcePage, string License, string LicenseUrl, string Artist, string Credit, string AttributionRequired);
}
