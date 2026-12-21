using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using WTelegram;

namespace MediaOrcestrator.Telegram;

internal static class TelegramConnection
{
    internal static Client CreateClient(int apiId, string apiHash, string sessionPath, string? socks5Proxy)
    {
        Uri? proxy = null;
        if (!string.IsNullOrWhiteSpace(socks5Proxy)
            && (!Uri.TryCreate(socks5Proxy, UriKind.Absolute, out proxy)
                || proxy.Scheme != "socks5" || proxy.Port is < 1 or > 65535
                || proxy.Host.Length == 0 || proxy.UserInfo.Length != 0
                || proxy.AbsolutePath != "/" || proxy.Query.Length != 0 || proxy.Fragment.Length != 0))
        {
            throw new ArgumentException("Укажите SOCKS5-прокси без авторизации в формате socks5://127.0.0.1:10808.");
        }

        var client = new Client(apiId, apiHash, sessionPath);
        if (proxy != null)
        {
            client.TcpHandler = (host, port) => ConnectThroughProxyAsync(proxy, host, port);
        }

        return client;
    }

    private static async Task<TcpClient> ConnectThroughProxyAsync(Uri proxy, string host, int port)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var client = new TcpClient();
        try
        {
            await client.ConnectAsync(proxy.IdnHost, proxy.Port, ct);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0 }, ct);
            var greeting = new byte[2];
            await stream.ReadExactlyAsync(greeting, ct);
            if (greeting[0] != 5 || greeting[1] != 0)
            {
                throw new IOException("SOCKS5-прокси не принимает подключения без авторизации.");
            }

            var address = IPAddress.TryParse(host, out var ipAddress)
                ? ipAddress.GetAddressBytes()
                : Encoding.ASCII.GetBytes(host);
            byte addressType = ipAddress?.AddressFamily switch
            {
                AddressFamily.InterNetwork => 1,
                AddressFamily.InterNetworkV6 => 4,
                _ => 3,
            };
            if (addressType == 3 && address.Length is < 1 or > 255)
            {
                throw new IOException("Недопустимая длина адреса Telegram для SOCKS5.");
            }

            var addressOffset = addressType == 3 ? 5 : 4;
            var request = new byte[addressOffset + address.Length + 2];
            request[0] = 5;
            request[1] = 1;
            request[3] = addressType;
            if (addressType == 3)
            {
                request[4] = (byte)address.Length;
            }

            address.CopyTo(request, addressOffset);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(request.Length - 2), checked((ushort)port));
            await stream.WriteAsync(request, ct);

            var reply = new byte[4];
            await stream.ReadExactlyAsync(reply, ct);
            if (reply[0] != 5 || reply[1] != 0 || reply[2] != 0)
            {
                throw new IOException($"SOCKS5-прокси не подключился к Telegram (код ответа: {reply[1]}).");
            }

            var replyAddressLength = reply[3] switch
            {
                1 => 4,
                4 => 16,
                3 => await ReadDomainLengthAsync(stream, ct),
                _ => throw new IOException("SOCKS5-прокси вернул неизвестный тип адреса."),
            };
            await stream.ReadExactlyAsync(new byte[replyAddressLength + 2], ct);
            return client;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException("Истекло время подключения к Telegram через SOCKS5.", ex);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<int> ReadDomainLengthAsync(NetworkStream stream, CancellationToken ct)
    {
        var length = new byte[1];
        await stream.ReadExactlyAsync(length, ct);
        return length[0];
    }
}
