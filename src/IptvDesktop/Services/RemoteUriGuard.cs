using System.Net;
using System.Net.Sockets;

namespace IptvDesktop.Services;

/// <summary>
/// 远端 HTTP/HTTPS 地址安全校验：防止 M3U 订阅导入、片源拉取与频道测活被用作本机回环或云元数据 SSRF 探测。
/// </summary>
internal static class RemoteUriGuard
{
    public static bool TryValidateHttpUri(
        string? url,
        out Uri? uri,
        out string? error,
        bool allowPrivateNetwork = false,
        bool allowLoopback = false)
    {
        uri = null;
        error = null;

        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            error = "仅支持 http/https 地址";
            return false;
        }

        var host = parsed.IdnHost.TrimEnd('.');
        if (string.IsNullOrWhiteSpace(host))
        {
            error = "地址缺少有效主机名";
            return false;
        }

        if (!allowLoopback && IsBlockedLocalHostName(host))
        {
            error = "安全策略禁止访问本机回环或本地主机名地址";
            return false;
        }

        if (IPAddress.TryParse(host, out var ip) && IsBlockedAddress(ip, allowPrivateNetwork, allowLoopback))
        {
            error = "安全策略禁止访问受限内网、回环或链路本地地址";
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>
    /// 为真实 TCP 出站连接增加 DNS 解析后置校验，防范域名重绑定到 127.0.0.0/8 或云元数据 169.254.169.254；
    /// 单元测试注入的 HttpMessageHandler 不经过 SocketsHttpHandler，因此不影响离线/本地测试桩。
    /// </summary>
    public static SocketsHttpHandler CreateGuardedHttpHandler(
        bool allowPrivateNetwork = true,
        bool allowLoopback = false)
    {
        return new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 64,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
            ConnectCallback = async (context, cancellationToken) =>
            {
                var host = context.DnsEndPoint.Host.TrimEnd('.');
                if (!allowLoopback && IsBlockedLocalHostName(host))
                    throw new HttpRequestException($"安全策略禁止访问本地主机名地址：{host}");

                IPAddress[] addresses = IPAddress.TryParse(host, out var literalIp)
                    ? [literalIp]
                    : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

                IPAddress? allowedAddress = null;
                foreach (var candidate in addresses)
                {
                    if (!IsBlockedAddress(candidate, allowPrivateNetwork, allowLoopback))
                    {
                        allowedAddress = candidate;
                        break;
                    }
                }

                if (allowedAddress is null)
                    throw new HttpRequestException($"域名 {host} 解析结果均位于受限回环或保留地址段，已阻止连接");

                var socket = new Socket(allowedAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(allowedAddress, context.DnsEndPoint.Port), cancellationToken)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }
        };
    }

    public static bool IsBlockedAddress(IPAddress address, bool allowPrivateNetwork, bool allowLoopback)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (!allowLoopback && IPAddress.IsLoopback(address))
            return true;

        if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            if (bytes[0] == 0)
                return true;
            if (!allowLoopback && bytes[0] == 127)
                return true;
            if (bytes[0] == 169 && bytes[1] == 254)
                return true;
            if (bytes[0] >= 224)
                return true;

            if (!allowPrivateNetwork)
            {
                if (bytes[0] == 10)
                    return true;
                if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                    return true;
                if (bytes[0] == 192 && bytes[1] == 168)
                    return true;
                if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127)
                    return true;
            }

            return false;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6Teredo)
                return true;

            if (!allowPrivateNetwork)
            {
                var bytes = address.GetAddressBytes();
                if ((bytes[0] & 0xFE) == 0xFC)
                    return true;
            }
        }

        return false;
    }

    private static bool IsBlockedLocalHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.Equals("ip6-localhost", StringComparison.OrdinalIgnoreCase)
        || host.Equals("localhost.localdomain", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
}
