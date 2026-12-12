using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace ProjectTracking.Services.Security;

public sealed record SecurityUptimeResult(string Status, string Detail, int? ResponseMilliseconds = null, int? HttpStatusCode = null, int? FailedCheckMilliseconds = null);

public static class SecurityUptimeProbe
{
    public static bool TryGetUrl(string? value, out Uri? url)
    {
        return Uri.TryCreate(value?.Trim(), UriKind.Absolute, out url)
            && url.Scheme is "http" or "https"
            && url.HostNameType == UriHostNameType.Dns
            && url.IdnHost.Contains('.')
            && url.IsDefaultPort
            && url.UserInfo.Length == 0
            && url.Fragment.Length == 0
            && url.Query.Length == 0;
    }

    public static async Task<SecurityUptimeResult> CheckAsync(string value, CancellationToken ct)
    {
        if (!TryGetUrl(value, out var url))
            return new("Unknown", "URL ไม่ตรงตามรูปแบบที่รองรับ");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(url!.IdnHost, AddressFamily.InterNetwork, timeout.Token);
            if (addresses.Length == 0 || addresses.Any(address => !IsPublicIpv4(address)))
                return new("Unknown", "ต้องเป็นโดเมนที่ชี้ไปยัง IPv4 สาธารณะ");

            // Connect only to the validated address, retaining the original hostname for HTTP and TLS.
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                UseCookies = false,
                ConnectCallback = async (context, token) =>
                {
                    if (!string.Equals(context.DnsEndPoint.Host, url.IdnHost, StringComparison.OrdinalIgnoreCase)
                        || context.DnsEndPoint.Port != url.Port)
                        throw new HttpRequestException("Unexpected probe destination");
                    var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        await socket.ConnectAsync(new IPEndPoint(addresses[0], url.Port), token);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            };
            using var client = new HttpClient(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd("ProjectTracking-Uptime/1.0");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var code = (int)response.StatusCode;
            var ms = (int)stopwatch.ElapsedMilliseconds;
            if (code >= 500 || code is 404 or 410)
                return new("Down", $"HTTP {code}", ms, code);
            if (code is < 200 or >= 300)
                return new("Unknown", $"HTTP {code}", ms, code);
            return new(ms >= 5000 ? "Slow" : "Up", $"HTTP {code}", ms, code);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new("Down", "หมดเวลารอการตอบกลับ", FailedCheckMilliseconds: (int)stopwatch.ElapsedMilliseconds);
        }
        catch (SocketException)
        {
            return new("Down", "ค้นหาโดเมนไม่สำเร็จ", FailedCheckMilliseconds: (int)stopwatch.ElapsedMilliseconds);
        }
        catch (HttpRequestException)
        {
            return new("Down", "เชื่อมต่อ HTTP หรือ HTTPS ไม่สำเร็จ", FailedCheckMilliseconds: (int)stopwatch.ElapsedMilliseconds);
        }
    }

    private static bool IsPublicIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        var a = bytes[0];
        var b = bytes[1];
        return a is > 0 and < 224 && a is not (10 or 127)
            && !(a == 100 && b is >= 64 and <= 127)
            && !(a == 169 && b == 254)
            && !(a == 172 && b is >= 16 and <= 31)
            && !(a == 192 && (b == 168 || (b == 0 && bytes[2] is 0 or 2) || (b == 88 && bytes[2] == 99)))
            && !(a == 198 && (b is 18 or 19 || (b == 51 && bytes[2] == 100)))
            && !(a == 203 && b == 0 && bytes[2] == 113);
    }
}
