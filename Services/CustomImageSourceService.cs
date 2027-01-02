using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace ClassIsland.UniversityWallpaper.Services;

public sealed record SourceImage(string Title, string DownloadUrl, string SourcePage, string License, string LicenseUrl, string Artist, string Credit, string AttributionRequired);

public sealed class CustomImageSourceService
{
    private readonly PluginSettings _settings;
    private readonly RemoteConfigurationService _remoteConfiguration;
    private readonly object _diagnosticsLock = new();
    private readonly List<string> _lastDiagnostics = new();
    private readonly ConcurrentDictionary<string, DateTime> _sourceCooldowns = new(StringComparer.OrdinalIgnoreCase);

    public CustomImageSourceService(PluginSettings settings, RemoteConfigurationService remoteConfiguration)
    {
        _settings = settings;
        _remoteConfiguration = remoteConfiguration;
    }

    public PluginSettings Settings => _settings;

    public IReadOnlyList<string> LastDiagnostics
    {
        get { lock (_diagnosticsLock) return _lastDiagnostics.ToArray(); }
    }

    public void ResetDiagnostics()
    {
        lock (_diagnosticsLock) _lastDiagnostics.Clear();
    }

    private void AddDiagnostic(string message)
    {
        lock (_diagnosticsLock)
        {
            _lastDiagnostics.Add(message);
            if (_lastDiagnostics.Count > 300)
                _lastDiagnostics.RemoveRange(0, _lastDiagnostics.Count - 300);
        }
    }

    public async Task<IReadOnlyList<SourceImage>> GetImagesAsync(string schoolName, CancellationToken ct, ISet<string>? excludedUrls = null)
    {
        var remoteSources = _remoteConfiguration.Current.Sources.Where(x => x.Enabled).OrderBy(x => x.Order);
        var localSources = _settings.Data.Sources.Where(x => x.Enabled && !x.IsBuiltIn).OrderBy(x => x.Order);
        var sources = remoteSources.Concat(localSources).ToList();
        var blockedKeywords = _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords;
        var results = new ConcurrentBag<(int Index, SourceImage Image)>();
        using var concurrency = new SemaphoreSlim(32, 32);

        if (sources.Count == 0)
            AddDiagnostic($"高校“{schoolName}”：没有启用远程或本地自定义图片来源。");

        var tasks = sources.Select(async (source, index) =>
        {
            await concurrency.WaitAsync(ct);
            var host = "(地址无效)";
            try
            {
                if (_sourceCooldowns.TryGetValue(source.Id, out var unavailableUntil) &&
                    DateTime.UtcNow < unavailableUntil)
                {
                    AddDiagnostic($"高校“{schoolName}” / 来源“{source.Name}”：此前请求失败，暂缓重试至 {unavailableUntil.ToLocalTime():HH:mm}。");
                    return;
                }

                var endpoint = source.Endpoint.Replace("{query}", Uri.EscapeDataString(schoolName), StringComparison.OrdinalIgnoreCase);
                var uri = ValidateUri(endpoint);
                host = uri.Host;
                var body = await ReadSafeAsync(uri, ct);
                var parsed = source.Kind.ToLowerInvariant() switch
                {
                    "feed" => ParseFeed(body, uri, source).ToList(),
                    "json" => ParseJson(body, uri, source).ToList(),
                    "website" => ParseWebsite(body, uri, source).ToList(),
                    _ => new List<SourceImage>()
                };

                var accepted = new List<SourceImage>();
                var rejectedReasons = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var image in parsed)
                {
                    var reason = GetRejectionReason(image);
                    if (reason is null && blockedKeywords.Any(keyword =>
                            image.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                        reason = "命中远程拒绝关键词";
                    if (reason is null && excludedUrls?.Contains(image.DownloadUrl) == true)
                        reason = "本轮已尝试过该图片地址";
                    if (reason is null) accepted.Add(image);
                    else rejectedReasons[reason] = rejectedReasons.GetValueOrDefault(reason) + 1;
                }

                AddDiagnostic($"高校“{schoolName}” / 来源“{source.Name}” ({host})：请求成功，解析 {parsed.Count} 项，许可/安全筛选通过 {accepted.Count} 项，拒绝 {parsed.Count - accepted.Count} 项" +
                    (rejectedReasons.Count == 0 ? "。" : "；拒绝原因：" +
                     string.Join("、", rejectedReasons.Select(x => $"{x.Key} {x.Value} 项")) + "。"));

                foreach (var image in accepted)
                    results.Add((index, image));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _sourceCooldowns[source.Id] = DateTime.UtcNow.AddMinutes(30);
                AddDiagnostic($"高校“{schoolName}” / 来源“{source.Name}” ({host})：请求或解析失败，30 分钟内暂缓重复请求：{DescribeException(ex)}");
            }
            finally { concurrency.Release(); }
        }).ToArray();

        await Task.WhenAll(tasks);
        return results.OrderBy(x => x.Index).Select(x => x.Image)
            .GroupBy(x => x.DownloadUrl, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.First()).ToList();
    }

    private static Uri ValidateUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException("来源地址必须是有效的 HTTP/HTTPS 绝对 URL。");
        return uri;
    }

    private static async Task<string> ReadSafeAsync(Uri uri, CancellationToken ct)
    {
        var bytes = await SafeHttp.GetBytesAsync(uri.ToString(), 5_000_000, ct, requireImage: false);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private static IEnumerable<SourceImage> ParseFeed(string body, Uri page, SourceDefinition source)
    {
        var xml = XDocument.Parse(body);
        foreach (var item in xml.Descendants().Where(x => x.Name.LocalName is "item" or "entry"))
        {
            var title = item.Elements().FirstOrDefault(x => x.Name.LocalName == "title")?.Value ?? source.Name;
            var link = item.Elements().FirstOrDefault(x => x.Name.LocalName == "link")?.Attribute("href")?.Value
                ?? item.Elements().FirstOrDefault(x => x.Name.LocalName == "link")?.Value ?? page.ToString();
            var image = item.Descendants().FirstOrDefault(x => x.Name.LocalName is "content" or "thumbnail" or "enclosure")?.Attribute("url")?.Value
                ?? ExtractImage(item.Value);
            if (image is null) continue;
            yield return new SourceImage(title, new Uri(page, image).ToString(), new Uri(page, link).ToString(),
                FindMeta(item, "license"), FindMeta(item, "licenseurl"), FindMeta(item, "author"), "", "");
        }
    }

    private static IEnumerable<SourceImage> ParseWebsite(string body, Uri page, SourceDefinition source)
    {
        // A page-level license does not establish the license of every embedded image.
        foreach (Match match in Regex.Matches(body, "<img\\b[^>]*>", RegexOptions.IgnoreCase))
        {
            var tag = match.Value;
            string? Attr(string name)
            {
                var m = Regex.Match(tag, "\\b" + Regex.Escape(name) + "=['\\\"]([^'\\\"]+)['\\\"]", RegexOptions.IgnoreCase);
                return m.Success ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;
            }
            var image = Attr("src") ?? Attr("data-src");
            var license = Attr("data-license");
            var artist = Attr("data-author") ?? Attr("data-artist");
            if (string.IsNullOrWhiteSpace(image) || string.IsNullOrWhiteSpace(license) || string.IsNullOrWhiteSpace(artist)) continue;
            yield return new SourceImage(Attr("alt") ?? source.Name, new Uri(page, image).ToString(), page.ToString(),
                license, Attr("data-license-url") ?? "", artist, "", "");
        }
    }

    private static IEnumerable<SourceImage> ParseJson(string body, Uri page, SourceDefinition source)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
                if (TryJsonImage(item, page, source, out var image)) yield return image;
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            var items = GetPath(root, "items") ?? GetPath(root, "results") ?? root;
            if (items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                    if (TryJsonImage(item, page, source, out var image)) yield return image;
            }
            else if (TryJsonImage(items, page, source, out var image))
            {
                yield return image;
            }
        }
    }

    private static bool TryJsonImage(JsonElement item, Uri page, SourceDefinition source, out SourceImage image)
    {
        image = null!;
        var url = GetPath(item, source.ImageUrlPath);
        if (url is null || url.Value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(url.Value.GetString())) return false;

        string Value(string path)
        {
            var v = GetPath(item, path);
            return v is null ? "" : v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString() ?? "" : v.Value.ToString();
        }

        image = new SourceImage(Value(source.TitlePath), new Uri(page, url.Value.GetString()!).ToString(),
            Value(source.SourcePagePath) is { Length: > 0 } link ? new Uri(page, link).ToString() : page.ToString(),
            Value(source.LicensePath), Value(source.LicenseUrlPath), Value(source.ArtistPath), "", "");
        return true;
    }

    private static JsonElement? GetPath(JsonElement root, string path)
    {
        var current = root;
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(part, out var next)) return null;
            current = next;
        }
        return current;
    }

    private static string? ExtractImage(string html)
    {
        var match = Regex.Match(html, "<img\\b[^>]*src=['\\\"]([^'\\\"]+)", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }

    private static string FindMeta(XElement item, string key) =>
        item.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";

    private static string? GetRejectionReason(SourceImage image)
    {
        var license = image.License?.Trim() ?? "";
        var open = new[] { "CC BY 2.0", "CC BY 3.0", "CC BY 4.0", "CC BY-SA 2.0", "CC BY-SA 3.0", "CC BY-SA 4.0", "CC0" }
            .Any(prefix => license.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            license.Contains("public domain", StringComparison.OrdinalIgnoreCase) ||
            license.Contains("公有领域", StringComparison.OrdinalIgnoreCase);
        if (!open) return string.IsNullOrWhiteSpace(license) ? "缺少许可信息" : $"不支持的许可“{license}”";
        if (license.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase) &&
            string.IsNullOrWhiteSpace(image.Artist))
            return "CC BY/CC BY-SA 缺少作者署名";

        if (!Uri.TryCreate(image.DownloadUrl, UriKind.Absolute, out var download) ||
            download.Scheme is not ("https" or "http"))
            return "图片 URL 无效或协议不受支持";
        if (!Uri.TryCreate(image.SourcePage, UriKind.Absolute, out var page) ||
            page.Scheme is not ("https" or "http"))
            return "来源页面 URL 无效或协议不受支持";

        if (IPAddress.TryParse(download.DnsSafeHost.Trim('[', ']'), out var address) &&
            (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal ||
             address.IsIPv6Multicast || address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
             (address.GetAddressBytes()[0] == 10 || address.GetAddressBytes()[0] == 172 &&
              address.GetAddressBytes()[1] is >= 16 and <= 31 || address.GetAddressBytes()[0] == 192 &&
              address.GetAddressBytes()[1] == 168)))
            return "图片 URL 指向本机或内网地址";

        return null;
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
}
