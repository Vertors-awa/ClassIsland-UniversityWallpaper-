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


    public CampusContentService(string configFolder, CustomImageSourceService customSources, RemoteConfigurationService remoteConfiguration)
    {
        _customSources = customSources;
        _remoteConfiguration = remoteConfiguration;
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
            var schools = FilterUniversitiesByCategory(await GetUniversitiesAsync(cancellationToken));
            report.UniversityCount = schools.Count;
            if (schools.Count == 0)
            {
                report.FailureReason = "高校目录为空：请检查内置目录、远程目录及高校分类筛选设置。";
                return null;
            }

            var history = LoadHistory();
            var candidates = schools.Where(x => !history.Contains(x.Id)).ToList();
            if (candidates.Count == 0) { history.Clear(); candidates = schools; }
            candidates = candidates.OrderBy(x => (x.Projects ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(p => p.Equals("985", StringComparison.OrdinalIgnoreCase)) ? 0 : (x.Projects ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Any(p => p.Equals("211", StringComparison.OrdinalIgnoreCase)) ? 1 : 2).ThenBy(_ => _random.Next()).ToList();

            foreach (var school in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report.UniversitiesTried++;
                var rejectedImageUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                LicensedImage? image = null;
                string? imagePath = null;
                while (true)
                {
                    image = await FindLicensedImageAsync(school, cancellationToken, rejectedImageUrls);
                    if (image is null) break;
                    report.ImagesFound++;
                    report.UniversityName = school.Name;
                    report.UniversityLocation = school.Location;
                    report.UniversityDescription = school.Description;
                    report.ImageTitle = image.Title;
                    report.ImageSource = image.SourcePage;
                    report.License = image.License;
                    report.Artist = image.Artist;
                    report.Credit = image.Credit;
                    report.AttributionRequired =
                        image.AttributionRequired.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                        image.AttributionRequired.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                        image.AttributionRequired.Equals("required", StringComparison.OrdinalIgnoreCase);

                    try
                    {
                        imagePath = await CacheImageAsync(image, cancellationToken);
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        report.ImageDownloadFailures++;
                        report.SourceDiagnostics.Add($"图片下载失败（{image.Title}）：{DescribeException(ex)}；继续尝试该校其他图片来源。");
                        rejectedImageUrls.Add(image.DownloadUrl);
                    }
                }
                if (image is null || imagePath is null) continue;
                var resourceId = Guid.NewGuid().ToString("N");
                var output = Path.Combine(_wallpapersFolder, $"campus-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{SafeName(school.Id)}-{resourceId[..8]}.jpg");
                var pendingImage = Path.Combine(_cacheFolder, $"campus-{resourceId}.pending");
                var metadataPath = Path.ChangeExtension(output, ".source.json");
                var pendingMetadata = metadataPath + ".tmp";
                try
                {
                    ComposeWallpaper(imagePath, pendingImage, school, image);
                    var metadata = JsonSerializer.Serialize(new
                    {
                        ResourceId = resourceId,
                        SchoolId = school.Id,
                        Layout = GetLayout(school.Id),
                        school.Name, school.Location, school.Description, school.Source, school.Projects,
                        school.OfficialHomepage, school.OfficialPages, school.OfficialSummary, school.AdmissionsSourcePage,
                        image.Title, image.SourcePage, image.License, image.LicenseUrl,
                        image.Artist, image.Credit, image.AttributionRequired,
                        RetrievedAtUtc = DateTime.UtcNow
                    }, new JsonSerializerOptions { WriteIndented = true });
                    await File.WriteAllTextAsync(pendingMetadata, metadata, cancellationToken);
                    // Publish both files first. The active pointer is the commit point:
                    // until it is atomically replaced, readers continue using the prior resource.
                    File.Move(pendingMetadata, metadataPath, true);
                    File.Move(pendingImage, output);
                    ActivateResource(resourceId, output, metadataPath);
                    history.Add(school.Id);
                    try { SaveHistory(history); }
                    catch { /* History is advisory; it must not invalidate a committed resource. */ }
                    report.SourceDiagnostics.Add($"本轮并发下载并通过图像解码校验的候选图片：{Volatile.Read(ref LastPrefetchedImageCount)} 张；下载并发上限 4。");
                    report.SourceDiagnostics.AddRange(_customSources.LastDiagnostics.TakeLast(12));
                    lock (LastSourceDiagnosticsLock) report.SourceDiagnostics.AddRange(LastCustomImageDiagnostics.TakeLast(12));
                    report.Succeeded = true;
                    report.MetadataSaved = File.Exists(metadataPath);
                    report.WallpaperPath = output;
                    report.CompletedAtUtc = DateTime.UtcNow;
                    return output;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    report.ImageProcessingFailures++;
                    report.SourceDiagnostics.Add($"图片处理/资源提交失败（{school.Name}）：{DescribeException(ex)}；旧活动资源保持不变。");
                    continue;
                }
                finally
                {
                    if (File.Exists(pendingImage)) File.Delete(pendingImage);
                    if (File.Exists(pendingMetadata)) File.Delete(pendingMetadata);
                }
            }

            report.SourceDiagnostics.AddRange(_customSources.LastDiagnostics.TakeLast(12));
            lock (LastSourceDiagnosticsLock) report.SourceDiagnostics.AddRange(LastCustomImageDiagnostics.TakeLast(12));
            if (!string.Equals(LastOfficialSourceDiagnostic, "高校官网/省级招考平台图片来源尚未检查。", StringComparison.Ordinal)) report.SourceDiagnostics.Add(LastOfficialSourceDiagnostic);
            if (!string.IsNullOrWhiteSpace(LastMonoRollDiagnostic))
                report.SourceDiagnostics.Add(LastMonoRollDiagnostic);
            if (_customSources.Settings.Data.EnableInternationalSources &&
                !string.Equals(LastOpenverseDiagnostic, "Openverse 尚未检查。", StringComparison.Ordinal))
                report.SourceDiagnostics.Add(LastOpenverseDiagnostic);
            if (_customSources.Settings.Data.EnableInternationalSources &&
                !string.Equals(LastCommonsDiagnostic, "Wikimedia Commons 尚未检查。", StringComparison.Ordinal))
                report.SourceDiagnostics.Add(LastCommonsDiagnostic);
            report.FailureReason = $"已检查全部 {report.UniversitiesTried}/{report.UniversityCount} 所高校；发现 {report.ImagesFound} 个通过许可/标题初筛的图片候选，图片下载失败 {report.ImageDownloadFailures} 次，图片处理失败 {report.ImageProcessingFailures} 次。" +
                (report.SourceDiagnostics.Count == 0 ? "没有来源诊断记录。" : "详细来源诊断：" + string.Join(" | ", report.SourceDiagnostics.TakeLast(8)));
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
        return merged.Concat(remoteSchools)
            .Where(x => !string.IsNullOrWhiteSpace(x.Id) && !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => System.Text.RegularExpressions.Regex.Replace(x.Name, @"[（(].*?[）)]", "").Trim(),
                StringComparer.OrdinalIgnoreCase)
            .Select(MergeUniversityRecords)
            .ToList();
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
            AdmissionsSourcePage = entries.Select(item => item.AdmissionsSourcePage).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
        };
    }

    private async Task<LicensedImage?> FindOpenverseImageAsync(string schoolName, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        if (DateTime.UtcNow < OpenverseUnavailableUntilUtc)
        {
            LastOpenverseDiagnostic = $"Openverse：此前网络请求失败，暂缓重试至 {OpenverseUnavailableUntilUtc.ToLocalTime():HH:mm}。";
            return null;
        }
        try
        {
            var query = Uri.EscapeDataString($"\"{schoolName}\" campus");
            var endpoint = "https://api.openverse.org/v1/images/?q=" + query +
                "&license=cc-by,cc-by-sa,cc0&category=photograph&aspect_ratio=wide&size=large&page_size=20";
            var bytes = await SafeHttp.GetBytesAsync(endpoint, 5_000_000, ct, requireImage: false,
                accept: "application/json", timeout: TimeSpan.FromSeconds(18));
            using var document = JsonDocument.Parse(bytes);
            if (!document.RootElement.TryGetProperty("results", out var results) ||
                results.ValueKind != JsonValueKind.Array)
            {
                LastOpenverseDiagnostic = "Openverse：API 响应缺少 results 数组。";
                return null;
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
                var evidence = title + " " + tags;
                if (!IsUniversityPhotoCandidate(evidence, schoolName, Array.Empty<string>()))
                {
                    rejected++;
                    continue;
                }

                var width = Number("width");
                var height = Number("height");
                if (width < 320 || height < 180)
                {
                    rejected++;
                    continue;
                }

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

                LastOpenverseDiagnostic = $"Openverse：返回 {results.GetArrayLength()} 项，筛选拒绝 {rejected} 项，选中“{title}”（{width}×{height}，{license}）。";
                return new LicensedImage(title, imageUrl, sourcePage, license, Get("license_url"),
                    artist, Get("attribution"), license.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase) ? "true" : "false");
            }

            LastOpenverseDiagnostic = $"Openverse：返回 {results.GetArrayLength()} 项，未找到同时满足高校相关性、横向构图、分辨率和许可要求的图片；拒绝 {rejected} 项。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            OpenverseUnavailableUntilUtc = DateTime.UtcNow.AddHours(6);
            LastOpenverseDiagnostic = "Openverse 请求/解析失败，6 小时内不重复触发超时请求：" + DescribeException(ex);
        }
        return null;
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

    private async Task<LicensedImage?> FindLicensedImageAsync(University school, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var schoolName = school.Name;
        // Discover official-site, every configured custom source, and MonoRoll together.
        // This avoids stopping at the first source category and allows the image bytes to
        // be downloaded/decoded concurrently before choosing the first usable candidate.
        var officialTask = FindOfficialSiteImagesAsync(school, ct, excludedUrls);
        var customTask = _customSources.GetImagesAsync(schoolName, ct, excludedUrls);
        var monoTask = FindMonoRollImageAsync(schoolName, ct, excludedUrls);
        await Task.WhenAll(officialTask, customTask, monoTask);

        var candidates = new List<LicensedImage>();
        candidates.AddRange(officialTask.Result);
        candidates.AddRange(customTask.Result.Select(candidate => new LicensedImage(
            candidate.Title, candidate.DownloadUrl, candidate.SourcePage, candidate.License,
            candidate.LicenseUrl, candidate.Artist, candidate.Credit, candidate.AttributionRequired)));
        if (monoTask.Result is { } monoImage) candidates.Add(monoImage);

        candidates = candidates.GroupBy(x => x.DownloadUrl, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First()).ToList();
        if (candidates.Count > 0)
        {
            var usable = new System.Collections.Concurrent.ConcurrentDictionary<int, LicensedImage>();
            await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Count),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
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
                            LastCustomImageDiagnostics.Add("图片候选下载/解码失败（" + candidates[index].Title + "）：" + DescribeException(ex));
                    }
                });

            foreach (var item in usable.OrderBy(x => x.Key))
                return item.Value;
            LastOfficialSourceDiagnostic = $"高校“{schoolName}”：官网、自定义来源及 MonoRoll 共返回 {candidates.Count} 个候选，但并发下载/解码均失败；继续检查国际图库。";
        }

        if (!_customSources.Settings.Data.EnableInternationalSources) return null;

        var openverseImage = await FindOpenverseImageAsync(schoolName, ct, excludedUrls);
        if (openverseImage is not null) return openverseImage;
        if (DateTime.UtcNow < CommonsUnavailableUntilUtc)
        {
            LastCommonsDiagnostic = $"Wikimedia Commons：此前网络请求失败，暂缓重试至 {CommonsUnavailableUntilUtc.ToLocalTime():HH:mm}。";
            return null;
        }
        try
        {
        var search = Uri.EscapeDataString($"\"{schoolName}\" campus");
        var url = "https://commons.wikimedia.org/w/api.php?action=query&generator=search&gsrsearch=" + search +
                  "&gsrnamespace=6&gsrlimit=8&prop=imageinfo&iiprop=url|extmetadata&iiurlwidth=2400&format=json";
        var responseBody = await GetTextSafeAsync(url, 8_000_000, ct, "application/json");
        using var doc = JsonDocument.Parse(responseBody);
        if (!doc.RootElement.TryGetProperty("query", out var query) || !query.TryGetProperty("pages", out var pages))
        {
            LastCommonsDiagnostic = $"Wikimedia Commons：高校“{schoolName}”没有返回匹配图片。";
            return null;
        }
        foreach (var page in pages.EnumerateObject())
        {
            if (!page.Value.TryGetProperty("imageinfo", out var infos) || infos.GetArrayLength() == 0) continue;
            var info = infos[0];
            if (info.TryGetProperty("width", out var imageWidth) && imageWidth.GetInt32() < 320) continue;
            if (info.TryGetProperty("height", out var imageHeight) && imageHeight.GetInt32() < 180) continue;
            if (!info.TryGetProperty("extmetadata", out var meta)) continue;
            string Get(string key) => meta.TryGetProperty(key, out var v) ? StripHtml(v.TryGetProperty("value", out var val) ? val.GetString() ?? "" : "") : "";
            var fileTitle = page.Value.GetProperty("title").GetString() ?? "";
            if (fileTitle.Contains("watermark", StringComparison.OrdinalIgnoreCase) || fileTitle.Contains("logo", StringComparison.OrdinalIgnoreCase)) continue;
            if (_remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords.Any(keyword => fileTitle.Contains(keyword, StringComparison.OrdinalIgnoreCase))) continue;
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
            var imageUrl = info.TryGetProperty("thumburl", out var thumb) ? thumb.GetString() :
                info.GetProperty("url").GetString();
            if (string.IsNullOrWhiteSpace(imageUrl) || excludedUrls?.Contains(imageUrl) == true) continue;
            LastCommonsDiagnostic = $"Wikimedia Commons：高校“{schoolName}”选中“{fileTitle}”（许可 {license}）。";
            return new LicensedImage(fileTitle.Length > 0 ? fileTitle : "Wikimedia Commons image",
                imageUrl, info.GetProperty("descriptionurl").GetString() ?? "https://commons.wikimedia.org/",
                license, Get("LicenseUrl"), artist, Get("Credit"), Get("AttributionRequired"));
        }
        LastCommonsDiagnostic = $"Wikimedia Commons：高校“{schoolName}”返回结果，但没有图片通过分辨率、相关性和许可筛选。";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            CommonsUnavailableUntilUtc = DateTime.UtcNow.AddHours(6);
            LastCommonsDiagnostic = "Wikimedia Commons 请求/解析失败，6 小时内不重复触发超时请求：" + DescribeException(ex);
        }
        return null;
    }

    private async Task<LicensedImage?> FindMonoRollImageAsync(string schoolName, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var images = await GetMonoRollImagesAsync(ct);
        if (images.Count == 0) return null;
        var blockedKeywords = _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords;
        var candidates = images.Where(image => IsUniversityPhotoCandidate(image.Title, schoolName, blockedKeywords) &&
            excludedUrls?.Contains(image.DownloadUrl) != true).ToList();
        if (candidates.Count == 0)
        {
            LastMonoRollDiagnostic = $"MonoRoll：图库清单 {images.Count} 项；高校“{schoolName}”没有同时满足学校身份与校园场景证据的标题候选。";
            return null;
        }
        LastMonoRollDiagnostic = $"MonoRoll：高校“{schoolName}”匹配到 {candidates.Count} 项高校校园候选。";
        return candidates[_random.Next(candidates.Count)];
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
        if (rejected.Any(word => value.Contains(word, StringComparison.OrdinalIgnoreCase))) return false;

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
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidDataException("图片格式或分辨率校验失败。", failure);
    }

    private static void ComposeWallpaper(string imagePath, string outputPath, University school, LicensedImage image)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { ComposeWallpaperCore(imagePath, outputPath, school, image); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new InvalidOperationException("生成校园壁纸失败。", failure);
    }

    private static void ComposeWallpaperCore(string imagePath, string outputPath, University school, LicensedImage image)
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
    }

    private static string BuildUniversityIntroduction(University school)
    {
        var sections = new List<string>();
        if (!string.IsNullOrWhiteSpace(school.Description))
            sections.Add("学校概况\n" + school.Description.Trim());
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
        string? OfficialSummary = null, string? AdmissionsSourcePage = null);
    private sealed record LicensedImage(string Title, string DownloadUrl, string SourcePage, string License, string LicenseUrl, string Artist, string Credit, string AttributionRequired);
}
