using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace ClassIsland.UniversityWallpaper.Services;

internal static class SafeHttp
{
    private static readonly HttpClient Client = CreateClient();
    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClassIsland-UniversityWallpaper/0.3");
        return client;
    }

    public static async Task<byte[]> GetBytesAsync(string address, int maxBytes, CancellationToken ct, bool requireImage, string? accept = null, TimeSpan? timeout = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        var requestToken = timeoutCts.Token;
        var uri = new Uri(address, UriKind.Absolute);
        for (var hop = 0; hop <= 4; hop++)
        {
            await ValidatePublicHostAsync(uri, requestToken);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(accept))
                request.Headers.Accept.ParseAdd(accept);
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is null) throw new HttpRequestException("重定向缺少目标地址。");
                uri = response.Headers.Location.IsAbsoluteUri ? response.Headers.Location : new Uri(uri, response.Headers.Location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length > maxBytes) throw new InvalidDataException("响应超过大小限制。");
            if (requireImage && response.Content.Headers.ContentType?.MediaType is string media && !media.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("服务器返回的内容不是图片。");
            await using var input = await response.Content.ReadAsStreamAsync(requestToken);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, requestToken)) > 0)
            {
                if (output.Length + read > maxBytes) throw new InvalidDataException("响应超过大小限制。");
                output.Write(buffer, 0, read);
            }
            var bytes = output.ToArray();
            if (requireImage && !LooksLikeImage(bytes)) throw new InvalidDataException("图片文件签名无效。");
            return bytes;
        }
        throw new HttpRequestException("重定向次数超过限制。");
    }

    private static async Task ValidatePublicHostAsync(Uri uri, CancellationToken ct)
    {
        if (uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host)) throw new InvalidOperationException("仅允许有效的 HTTP/HTTPS 地址。");
        var host = uri.DnsSafeHost.Trim('[', ']').ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) || host.EndsWith(".local", StringComparison.Ordinal))
            throw new InvalidOperationException("禁止访问本机地址。");
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? new[] { literal } : await Dns.GetHostAddressesAsync(host, ct);
        if (addresses.Length == 0 || addresses.Any(IsNonPublic)) throw new InvalidOperationException("主机解析到非公网地址，已拒绝请求。");
    }

    private static bool IsNonPublic(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip) || (ip.IsIPv4MappedToIPv6 && IsNonPublic(ip.MapToIPv4()))) return true;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 || b[0] == 169 && b[1] == 254 ||
                   b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && (b[1] == 168 || b[1] == 0 || b[1] == 88 && b[2] == 99) ||
                   b[0] == 100 && b[1] is >= 64 and <= 127 || b[0] == 198 && b[1] is 18 or 19 ||
                   b[0] == 198 && b[1] == 51 && b[2] == 100 || b[0] == 203 && b[1] == 0 && b[2] == 113;
        return ip.AddressFamily == AddressFamily.InterNetworkV6 &&
               (ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast ||
                (b[0] & 0xFE) == 0xFC || (b[0] & 0xE0) != 0x20 ||
                b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8);
    }

    private static bool LooksLikeImage(byte[] b)
    {
        if (b.Length < 12) return false;
        return b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ||
               b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ||
               b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 ||
               b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[3] == 0x46 && b[8] == 0x57 && b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50;
    }
}
