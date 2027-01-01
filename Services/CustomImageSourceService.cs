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
    public CustomImageSourceService(PluginSettings settings, RemoteConfigurationService remoteConfiguration)
    {
        _settings = settings;
        _remoteConfiguration = remoteConfiguration;
    }
    public PluginSettings Settings => _settings;

    public async Task<IReadOnlyList<SourceImage>> GetImagesAsync(string schoolName, CancellationToken ct)
    {
        var result = new List<SourceImage>();
        var remoteSources = _remoteConfiguration.Current.Sources.Where(x => x.Enabled).OrderBy(x => x.Order);
        var localSources = _settings.Data.Sources.Where(x => x.Enabled && !x.IsBuiltIn).OrderBy(x => x.Order);
        var blockedKeywords = _remoteConfiguration.Current.AdditionalBlockedImageTitleKeywords;
        foreach (var source in remoteSources.Concat(localSources))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var endpoint = source.Endpoint.Replace("{query}", Uri.EscapeDataString(schoolName), StringComparison.OrdinalIgnoreCase);
                var uri = ValidateUri(endpoint);
                var body = await ReadSafeAsync(uri, ct);
                IEnumerable<SourceImage> images = source.Kind.ToLowerInvariant() switch
                {
                    "feed" => ParseFeed(body, uri, source),
                    "json" => ParseJson(body, uri, source),
                    "website" => ParseWebsite(body, uri, source),
                    _ => Array.Empty<SourceImage>()
                };
                result.AddRange(images.Where(IsAcceptable).Where(image =>
                    !blockedKeywords.Any(keyword => image.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase))));
                if (result.Count > 0) break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        return result;
    }

    private static Uri ValidateUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) throw new InvalidOperationException("仅允许 HTTP/HTTPS。");
        var host = uri.DnsSafeHost.ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".localhost") || host.EndsWith(".local") ||
            System.Net.IPAddress.TryParse(host, out var ip) && (System.Net.IPAddress.IsLoopback(ip) || IsPrivate(ip)))
            throw new InvalidOperationException("禁止访问本机或内网地址。");
        return uri;
    }

    private static bool IsPrivate(System.Net.IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
            (b[0] == 10 || b[0] == 127 || b[0] == 0 || b[0] == 169 && b[1] == 254 ||
             b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168);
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
            foreach (var item in root.EnumerateArray()) if (TryJsonImage(item, page, source, out var image)) yield return image;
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
        if (url is null || url.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(url.Value.GetString())) return false;
        string Value(string path) { var v = GetPath(item, path); return v is null ? "" : v.Value.ValueKind == JsonValueKind.String ? v.Value.GetString() ?? "" : v.Value.ToString(); }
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

    private static string? Meta(string html, string key)
    {
        var pattern = "<meta\\b(?=[^>]*(?:property|name)=['\\\"]" + Regex.Escape(key) + "['\\\"])[^>]*content=['\\\"]([^'\\\"]+)";
        var match = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
    private static string? ExtractImage(string html)
    {
        var match = Regex.Match(html, "<img\\b[^>]*src=['\\\"]([^'\\\"]+)", RegexOptions.IgnoreCase);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value) : null;
    }
    private static string FindMeta(XElement item, string key) =>
        item.Descendants().FirstOrDefault(x => x.Name.LocalName.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value ?? "";
    private static bool IsAcceptable(SourceImage image)
    {
        var license = image.License;
        var open = new[] { "CC BY 2.0", "CC BY 3.0", "CC BY 4.0", "CC BY-SA 2.0", "CC BY-SA 3.0", "CC BY-SA 4.0", "CC0" }
            .Any(prefix => license.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            license.Contains("public domain", StringComparison.OrdinalIgnoreCase) || license.Contains("公有领域", StringComparison.OrdinalIgnoreCase);
        var requiresCredit = license.StartsWith("CC BY", StringComparison.OrdinalIgnoreCase);
        if (!open || requiresCredit && string.IsNullOrWhiteSpace(image.Artist)) return false;
        try { _ = ValidateUri(image.DownloadUrl); _ = ValidateUri(image.SourcePage); return true; }
        catch { return false; }
    }
}
