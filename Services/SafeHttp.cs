using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.Http;
using System.Text;

namespace ClassIsland.UniversityWallpaper.Services;

internal static class SafeHttp
{
    // Resolve and connect to the exact validated public IP. This prevents a DNS
    // rebinding window between validation and the HTTP client's own DNS lookup.
    private static readonly SemaphoreSlim RequestGate = new(32, 32);
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            ConnectCallback = ConnectToValidatedPublicAddressAsync
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("ClassIsland-UniversityWallpaper/0.4");
        return client;
    }

    public static async Task<byte[]> GetBytesAsync(string address, int maxBytes, CancellationToken ct,
        bool requireImage, string? accept = null, TimeSpan? timeout = null, string? userAgent = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));
        var requestToken = timeoutCts.Token;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri))
            throw new InvalidOperationException("请求地址不是有效的绝对 URL。");

        await RequestGate.WaitAsync(requestToken);
        try
        {
        for (var hop = 0; hop <= 4; hop++)
        {
            ValidateUri(uri);
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (!string.IsNullOrWhiteSpace(userAgent))
            {
                request.Headers.UserAgent.Clear();
                request.Headers.UserAgent.ParseAdd(userAgent);
            }
            if (!string.IsNullOrWhiteSpace(accept))
                request.Headers.Accept.ParseAdd(accept);

            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (response.Headers.Location is null)
                    throw new HttpRequestException("重定向缺少目标地址。");
                var next = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(uri, response.Headers.Location);
                ValidateUri(next);
                uri = next;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length > maxBytes)
                throw new InvalidDataException($"响应大小 {length} bytes 超过限制 {maxBytes} bytes。");
            if (requireImage && response.Content.Headers.ContentType?.MediaType is string media &&
                !media.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !media.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"服务器返回的媒体类型为 {media}，不是图片或通用二进制流。");

            await using var input = await response.Content.ReadAsStreamAsync(requestToken);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, requestToken)) > 0)
            {
                if (output.Length + read > maxBytes)
                    throw new InvalidDataException($"响应超过 {maxBytes} bytes 大小限制。");
                output.Write(buffer, 0, read);
            }

            var bytes = output.ToArray();
            if (requireImage && !LooksLikeImage(bytes))
                throw new InvalidDataException("响应内容不是受支持的 JPEG、PNG、GIF 或 WebP 图片文件。");
            return bytes;
        }

        throw new HttpRequestException("重定向次数超过限制（最多 4 次）。");
        }
        finally
        {
            RequestGate.Release();
        }
    }

    private static void ValidateUri(Uri uri)
    {
        if (uri.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException("仅允许有效的 HTTP/HTTPS 地址。");

        var host = uri.DnsSafeHost.Trim('[', ']').ToLowerInvariant();
        if (host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal) ||
            host.EndsWith(".local", StringComparison.Ordinal))
            throw new InvalidOperationException("禁止访问本机地址。");

        if (IPAddress.TryParse(host, out var literal) && IsNonPublic(literal))
            throw new InvalidOperationException($"主机 {host} 是非公网 IP，已拒绝请求。");
    }

    private static async ValueTask<Stream> ConnectToValidatedPublicAddressAsync(
        SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host.Trim('[', ']').ToLowerInvariant();
        IPAddress[] resolved;
        if (IPAddress.TryParse(host, out var literal))
        {
            resolved = new[] { literal };
        }
        else
        {
            try
            {
                resolved = await Dns.GetHostAddressesAsync(host, cancellationToken);
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                throw new HttpRequestException($"DNS 解析 {host} 失败：{ex.Message}", ex);
            }
        }

        // Steam++ / Watt Toolkit Hosts mode deliberately maps accelerated domains
        // to its local reverse proxy. Permit loopback only inside its managed hosts block.
        var steamHosts = IsSteamPlusManagedHost(host);
        var normalizedAddresses = resolved.Select(address =>
            steamHosts && address.Equals(IPAddress.Any) ? IPAddress.Loopback : address).ToArray();
        var allowedAddresses = normalizedAddresses.Where(address =>
            !IsNonPublic(address) ||
            steamHosts && (IPAddress.IsLoopback(address) ||
                address.IsIPv4MappedToIPv6 && IPAddress.IsLoopback(address.MapToIPv4()))).ToArray();
        if (allowedAddresses.Length == 0)
        {
            var details = resolved.Length == 0 ? "没有返回任何 IP 地址" :
                "返回地址：" + string.Join(", ", resolved.Select(x => x.ToString()));
            throw new InvalidOperationException($"主机 {host} 未解析到可用公网地址或受信任的 Steam++ Hosts 代理地址，已拒绝请求（{details}）。");
        }

        Exception? lastError = null;
        foreach (var address in allowedAddresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true
            };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                socket.Dispose();
                if (ex is OperationCanceledException) throw;
                lastError = ex;
            }
        }

        throw new HttpRequestException(
            $"主机 {host} 的可用地址均连接失败：{string.Join("; ", allowedAddresses.Select(x => x.ToString()))}。",
            lastError);
    }

    private static bool IsSteamPlusManagedHost(string host)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"drivers\etc\hosts");
        if (!File.Exists(hostsPath)) return false;

        try
        {
            var inManagedBlock = false;
            foreach (var rawLine in File.ReadLines(hostsPath, Encoding.UTF8))
            {
                var line = rawLine.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("#", StringComparison.Ordinal))
                {
                    if (line.Contains("Steam++ Start", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("Watt Toolkit Start", StringComparison.OrdinalIgnoreCase))
                        inManagedBlock = true;
                    else if (line.Contains("Steam++ End", StringComparison.OrdinalIgnoreCase) ||
                             line.Contains("Watt Toolkit End", StringComparison.OrdinalIgnoreCase))
                        inManagedBlock = false;
                    continue;
                }

                if (!inManagedBlock) continue;
                var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 2 || !IPAddress.TryParse(fields[0], out var address) ||
                    !(IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)))
                    continue;
                if (fields.Skip(1).Any(name => name.TrimEnd('.').Equals(host, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static bool IsNonPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            return IsNonPublic(ip.MapToIPv4());
        if (IPAddress.IsLoopback(ip))
            return true;

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                   b[0] == 169 && b[1] == 254 ||
                   b[0] == 172 && b[1] is >= 16 and <= 31 ||
                   b[0] == 192 && (b[1] == 168 || b[1] == 0 || b[1] == 2 || b[1] == 88 && b[2] == 99) ||
                   b[0] == 100 && b[1] is >= 64 and <= 127 ||
                   b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100) ||
                   b[0] == 203 && b[1] == 0 && b[2] == 113;
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
            return true;

        return ip.Equals(IPAddress.IPv6Any) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal ||
               ip.IsIPv6Multicast || (b[0] & 0xFE) == 0xFC ||
               (b[0] & 0xE0) != 0x20 ||
               b[0] == 0x20 && b[1] == 0x01 &&
               (b[2] <= 0x01 || b[2] == 0x0D && b[3] == 0xB8) ||
               b[0] == 0x20 && b[1] == 0x02;
    }

    private static bool LooksLikeImage(byte[] b)
    {
        if (b.Length < 12) return false;
        return b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF ||
               b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 ||
               b[0] == 0x47 && b[1] == 0x49 && b[2] == 0x46 ||
               b[0] == 0x52 && b[1] == 0x49 && b[2] == 0x46 && b[8] == 0x57 &&
               b[9] == 0x45 && b[10] == 0x42 && b[11] == 0x50;
    }
}
