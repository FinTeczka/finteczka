using System.Net.Sockets;

namespace FinTeczka.Infrastructure.Net;

/// <summary>
/// Połączenie HTTP tylko z adresami spoza łącza lokalnego (<see cref="Application.Services.AiAnalysisService.IsLinkLocal"/>) - dla adresów podanych
/// przez użytkownika (serwer AI zgodny z OpenAI, własne źródła notowań): nazwa domeny wskazująca usługę metadanych chmury (169.254.x.x) nie przejdzie,
/// także po przekierowaniu (sprawdzane przy każdym połączeniu).
/// </summary>
internal static class PublicAddressConnect
{
    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = (await System.Net.Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct))
            .Where(a => !Application.Services.AiAnalysisService.IsLinkLocal(a)).ToArray();
        if (addresses.Length == 0)
        {
            throw new HttpRequestException("Adres serwera wskazuje adres niedozwolony (lokalny łącza).");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
