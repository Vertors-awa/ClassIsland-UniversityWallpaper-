using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ClassIsland.UniversityWallpaper.Services;

/// <summary>
/// Incrementally discovers university profile links from the 31 official provincial
/// education examination authorities. This is a directory-discovery source only:
/// it does not treat admissions-page images as licensed wallpaper assets.
/// </summary>
internal sealed class ProvincialAdmissionsCatalogService
{
    private static readonly Regex AnchorRegex = new(
        @"<a\b(?<attrs>[^>]*)>(?<text>.*?)</a\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HrefRegex = new(
        @"\bhref\s*=\s*[""'](?<url>[^""']+)[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex StripTagsRegex = new(
        @"<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly string[] DirectoryKeywords =
    {
        "院校介绍", "学校介绍", "高校介绍", "招生院校", "院校库", "高校名单",
        "普通高校", "高校招生", "招生章程", "志愿填报", "院校信息", "学校名单"
    };
    private static readonly string[] ExcludedNames =
    {
        "招生学院", "院校介绍", "高校介绍", "大学简介", "学院简介", "大学名单",
        "院校名单", "高校名单", "大学招生", "学院招生", "大学专业", "学院专业"
    };

    private readonly string _cacheFolder;

    public ProvincialAdmissionsCatalogService(string cacheFolder) => _cacheFolder = cacheFolder;

    public async Task<IReadOnlyList<UniversityDirectoryEntry>> DiscoverAsync(
        string pluginDirectory, CancellationToken cancellationToken, bool enableProvincialSources = true)
    {
        var indexPath = Path.Combine(pluginDirectory, "Data", "provincial-admissions.json");
        var cachePath = Path.Combine(_cacheFolder, "provincial-universities.json");
        var statePath = Path.Combine(_cacheFolder, "provincial-scan-state.json");
        if (!File.Exists(indexPath)) return Array.Empty<UniversityDirectoryEntry>();

        List<UniversityDirectoryEntry> cached = new();
        try
        {
            if (File.Exists(cachePath))
                cached = JsonSerializer.Deserialize<List<UniversityDirectoryEntry>>(
                    await File.ReadAllTextAsync(cachePath, cancellationToken)) ?? new();
        }
        catch { }

        var keyUniversities = await LoadKeyUniversitiesAsync(pluginDirectory, cancellationToken);
        if (!enableProvincialSources)
        {
            return keyUniversities.Concat(cached)
                .Where(item => !string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Name))
                .GroupBy(item => Regex.Replace(item.Name, @"[（(].*?[）)]", "").Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(MergeEntries)
                .ToList();
        }

        List<ProvinceSource> sources;
        try
        {
            sources = JsonSerializer.Deserialize<List<ProvinceSource>>(
                await File.ReadAllTextAsync(indexPath, cancellationToken),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();
        }
        catch { return cached; }

        if (sources.Count == 0) return cached;
        var nextIndex = 0;
        try
        {
            if (File.Exists(statePath))
                nextIndex = JsonSerializer.Deserialize<ScanState>(
                    await File.ReadAllTextAsync(statePath, cancellationToken))?.NextIndex ?? 0;
        }
        catch { }

        // Rotate through five provinces per refresh. This avoids a long blocking sweep
        // across 31 independent sites while covering the whole country over successive refreshes.
        const int batchSize = 5;
        var selected = Enumerable.Range(0, Math.Min(batchSize, sources.Count))
            .Select(offset => sources[(nextIndex + offset) % sources.Count])
            .Where(source => source.Enabled)
            .ToList();

        using var concurrency = new SemaphoreSlim(3, 3);
        var tasks = selected.Select(async source =>
        {
            await concurrency.WaitAsync(cancellationToken);
            try { return await DiscoverProvinceAsync(source, cancellationToken); }
            finally { concurrency.Release(); }
        });
        var discovered = (await Task.WhenAll(tasks)).SelectMany(items => items).ToList();

        // CHSI's official university directory covers the national admissions-unit index.
        // Rotate three 20-school pages per refresh; it is a directory, not an image-license source.
        var chsiStatePath = Path.Combine(_cacheFolder, "chsi-scan-state.json");
        var chsiStart = 0;
        try
        {
            if (File.Exists(chsiStatePath))
                chsiStart = JsonSerializer.Deserialize<ScanState>(
                    await File.ReadAllTextAsync(chsiStatePath, cancellationToken))?.NextIndex ?? 0;
        }
        catch { }
        var chsiSource = new ProvinceSource("全国", "chsi", "https://yz.chsi.com.cn/sch/", true);
        for (var page = 0; page < 3; page++)
        {
            var start = (chsiStart + page * 20) % 940;
            var pageUrl = "https://yz.chsi.com.cn/sch/?start=" + start;
            var html = await ReadPageAsync(pageUrl, cancellationToken);
            if (html is not null) AddSchoolLinks(html, chsiSource, pageUrl, discovered);
        }

        // Resolve the official website from CHSI's school-introduction page, then
        // inspect the official homepage for campus/profile sections. Limit work per refresh.
        var enrichmentCandidates = discovered.Concat(cached)
            .Where(item => item.Projects is null && item.OfficialHomepage is null &&
                item.Source.Contains("schoolInfo--schId-", StringComparison.OrdinalIgnoreCase))
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderByDescending(item => keyUniversities.Any(key =>
                string.Equals(key.Name, item.Name, StringComparison.OrdinalIgnoreCase)))
            .Take(20);
        using var enrichmentConcurrency = new SemaphoreSlim(4, 4);
        var enrichedTasks = enrichmentCandidates.Select(async item =>
        {
            await enrichmentConcurrency.WaitAsync(cancellationToken);
            try { return await EnrichOfficialUniversityAsync(item, cancellationToken); }
            finally { enrichmentConcurrency.Release(); }
        });
        var enriched = (await Task.WhenAll(enrichedTasks)).ToList();

        var merged = keyUniversities.Concat(cached).Concat(enriched)
            .Where(item => !string.IsNullOrWhiteSpace(item.Id) && !string.IsNullOrWhiteSpace(item.Name))
            .GroupBy(item => Regex.Replace(item.Name, @"[（(].*?[）)]", "").Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(MergeEntries)
            .ToList();

        try
        {
            await File.WriteAllTextAsync(cachePath,
                JsonSerializer.Serialize(merged, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);
            await File.WriteAllTextAsync(statePath,
                JsonSerializer.Serialize(new ScanState((nextIndex + batchSize) % sources.Count)),
                cancellationToken);
            await File.WriteAllTextAsync(chsiStatePath,
                JsonSerializer.Serialize(new ScanState((chsiStart + 60) % 940)),
                cancellationToken);
        }
        catch { }

        return merged;
    }

    private static UniversityDirectoryEntry MergeEntries(IEnumerable<UniversityDirectoryEntry> source)
    {
        var entries = source.ToList();
        var best = entries.OrderByDescending(item => !string.IsNullOrWhiteSpace(item.OfficialHomepage))
            .ThenByDescending(item => item.OfficialPages?.Length ?? 0)
            .ThenByDescending(item => !string.IsNullOrWhiteSpace(item.Projects))
            .First();
        return best with
        {
            Projects = entries.Select(item => item.Projects).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            OfficialHomepage = entries.Select(item => item.OfficialHomepage).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            OfficialPages = entries.SelectMany(item => item.OfficialPages ?? Array.Empty<string>())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            OfficialSummary = entries.Select(item => item.OfficialSummary).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            AdmissionsSourcePage = entries.Select(item => item.AdmissionsSourcePage).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
        };
    }

    private static async Task<List<UniversityDirectoryEntry>> LoadKeyUniversitiesAsync(
        string pluginDirectory, CancellationToken cancellationToken)
    {
        var path = Path.Combine(pluginDirectory, "Data", "key-universities.json");
        if (!File.Exists(path)) return new();
        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken);
            var catalog = JsonSerializer.Deserialize<KeyUniversityCatalog>(json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return catalog?.Universities?.Where(item => !string.IsNullOrWhiteSpace(item.Name))
                .Select(item => new UniversityDirectoryEntry(
                    item.Id,
                    item.Name,
                    item.Province ?? "中国大陆",
                    "教育部历史工程名单：" + string.Join("、", item.Projects ?? Array.Empty<string>()),
                    item.OfficialListSource,
                    item.OfficialHomepage,
                    string.Join(",", item.Projects ?? Array.Empty<string>()),
                    item.OfficialImagePages))
                .ToList() ?? new();
        }
        catch { return new(); }
    }

    private static async Task<UniversityDirectoryEntry> EnrichOfficialUniversityAsync(
        UniversityDirectoryEntry item, CancellationToken cancellationToken)
    {
        try
        {
            var profile = await ReadPageAsync(item.Source, cancellationToken);
            if (profile is null) return item;

            var introLink = ExtractLinks(profile, item.Source).FirstOrDefault(link =>
                link.Text.Contains("院校简介", StringComparison.OrdinalIgnoreCase) ||
                link.Text.Contains("学校简介", StringComparison.OrdinalIgnoreCase));
            var intro = introLink.Url is null ? profile :
                await ReadPageAsync(introLink.Url, cancellationToken) ?? profile;

            var officialLink = ExtractLinks(intro, introLink.Url ?? item.Source)
                .Where(link => IsPlausibleOfficialHomepage(link.Url))
                .OrderByDescending(link => new[] { "学校主页", "学校官网", "官方网站", "学校网站", "主页", "官网" }
                    .Any(keyword => link.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                .ThenByDescending(link => link.Url.Contains(".edu.cn", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault();
            var official = UpgradeOfficialHomepageToHttps(officialLink.Url);
            if (official is null) return item;

            var homepage = await ReadPageAsync(official, cancellationToken);
            if (homepage is null) return item with { OfficialHomepage = official };

            var keywords = new[] { "校园风光", "校园风貌", "校园景色", "校园景观", "校园文化", "校园掠影",
                "校园美图", "校园图片", "校园影像", "校园摄影", "光影校园", "美丽校园",
                "学校风光", "学校简介", "走进学校", "走进校园", "校园全景", "校园生活",
                "校区介绍", "图片新闻", "校园VR", "虚拟校园" };
            var pages = ExtractLinks(homepage, official!)
                .Where(link => keywords.Any(keyword =>
                    (link.Text + " " + link.Url).Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                .Select(link => link.Url)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToArray();

            var summary = ExtractMetaDescription(homepage);
            return item with { OfficialHomepage = official, OfficialPages = pages, OfficialSummary = summary };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return item; }
    }

    private static string? ExtractMetaDescription(string html)
    {
        var match = Regex.Match(html,
            @"<meta\b(?=[^>]*(?:name|property)=['""](?:description|og:description)['""])[^>]*content=['""]([^'""]+)['""]",
            RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : null;
    }

    private static bool IsPlausibleOfficialHomepage(string? address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            return false;
        var host = uri.DnsSafeHost.ToLowerInvariant();
        return !host.Contains("chsi.com.cn") && !host.Contains("moe.gov.cn") &&
               !host.Contains("bjeea.cn") && !host.Contains("sceea.cn") &&
               !host.Contains("zhaokao.net") && !host.Contains("eea.");
    }

    private static string? UpgradeOfficialHomepageToHttps(string? address)
    {
        if (!IsPlausibleOfficialHomepage(address) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri))
            return null;
        var builder = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 };
        return builder.Uri.ToString();
    }

    private static async Task<List<UniversityDirectoryEntry>> DiscoverProvinceAsync(
        ProvinceSource source, CancellationToken cancellationToken)
    {
        var results = new List<UniversityDirectoryEntry>();
        var pages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var homepage = await ReadPageAsync(source.Homepage, cancellationToken);
        if (homepage is null) return results;

        AddSchoolLinks(homepage, source, source.Homepage, results);
        foreach (var link in ExtractLinks(homepage, source.Homepage)
                     .Where(link => DirectoryKeywords.Any(keyword =>
                         (link.Text + " " + link.Url).Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                     .Take(2))
        {
            if (!pages.Add(link.Url)) continue;
            var page = await ReadPageAsync(link.Url, cancellationToken);
            if (page is not null) AddSchoolLinks(page, source, link.Url, results);
        }

        return results;
    }

    private static async Task<string?> ReadPageAsync(string address, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(7));
            var bytes = await SafeHttp.GetBytesAsync(address, 2_000_000, timeout.Token, requireImage: false);
            return DecodeHtml(bytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private static string DecodeHtml(byte[] bytes)
    {
        // Most current provincial portals are UTF-8. Recognize common legacy GBK pages too.
        var prefix = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        var charset = Regex.Match(prefix, @"charset\s*=\s*[""']?(?<name>[-\w]+)",
            RegexOptions.IgnoreCase).Groups["name"].Value;
        if (charset.Contains("gb", StringComparison.OrdinalIgnoreCase) ||
            charset.Contains("936", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding("GBK").GetString(bytes);
            }
            catch { }
        }
        return new UTF8Encoding(false, false).GetString(bytes);
    }

    private static IEnumerable<(string Text, string Url)> ExtractLinks(string html, string baseUrl)
    {
        foreach (Match match in AnchorRegex.Matches(html))
        {
            var href = HrefRegex.Match(match.Groups["attrs"].Value);
            if (!href.Success) continue;
            var rawUrl = WebUtility.HtmlDecode(href.Groups["url"].Value.Trim());
            if (rawUrl.Length == 0 || rawUrl.StartsWith("#", StringComparison.Ordinal) ||
                rawUrl.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                rawUrl.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(new Uri(baseUrl), rawUrl, out var uri) ||
                uri.Scheme is not ("http" or "https") ||
                uri.AbsolutePath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.EndsWith(".doc", StringComparison.OrdinalIgnoreCase) ||
                uri.AbsolutePath.EndsWith(".docx", StringComparison.OrdinalIgnoreCase)) continue;

            var text = WebUtility.HtmlDecode(StripTagsRegex.Replace(match.Groups["text"].Value, " "));
            text = Regex.Replace(text, @"\s+", " ").Trim();
            yield return (text, uri.ToString());
        }
    }

    private static void AddSchoolLinks(string html, ProvinceSource source, string pageUrl,
        List<UniversityDirectoryEntry> results)
    {
        foreach (var link in ExtractLinks(html, pageUrl))
        {
            var name = Regex.Replace(link.Text, @"\s+", "").Trim('·', '-', '—', ':', '：');
            if (name.Length is < 3 or > 36 ||
                ExcludedNames.Any(excluded => name.Contains(excluded, StringComparison.OrdinalIgnoreCase)) ||
                !(name.Contains("大学", StringComparison.Ordinal) ||
                  name.Contains("学院", StringComparison.Ordinal) ||
                  name.Contains("高等专科学校", StringComparison.Ordinal) ||
                  name.Contains("职业技术学校", StringComparison.Ordinal)))
                continue;

            // Only preserve links actually discovered on the official admissions portal.
            // Their target may be a school profile page rather than the university homepage.
            var stable = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                source.Code + "|" + name + "|" + link.Url))).ToLowerInvariant()[..16];
            results.Add(new UniversityDirectoryEntry(
                "prov-" + source.Code + "-" + stable,
                name,
                source.Province,
                "由省级教育招生考试机构页面发现；学校官网及校园图片仍需独立核验。",
                link.Url,
                AdmissionsSourcePage: pageUrl));
        }
    }

    private sealed record ProvinceSource(string Province, string Code, string Homepage, bool Enabled);
    private sealed record ScanState(int NextIndex);
}

internal sealed record KeyUniversityCatalog(KeyUniversityRecord[]? Universities);
internal sealed record KeyUniversityRecord(
    string Id, string Name, string[]? Projects, string OfficialListSource,
    string? OfficialHomepage, string? Province, string[]? OfficialImagePages = null);
internal sealed record UniversityDirectoryEntry(
    string Id, string Name, string Location, string Description, string Source,
    string? OfficialHomepage = null, string? Projects = null, string[]? OfficialPages = null,
    string? OfficialSummary = null, string? AdmissionsSourcePage = null);
