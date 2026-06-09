using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LanFileServer;

/// <summary>
/// Periodically broadcasts this server's device metadata on the local network for client discovery.
/// </summary>
public sealed class DiscoveryBroadcastService : BackgroundService
{
    /// <summary>The UDP port used for LAN discovery broadcasts.</summary>
    public const int BroadcastPort = 50501;

    private readonly ServerStore _store;
    private readonly ILogger<DiscoveryBroadcastService> _logger;

    /// <summary>Creates the background discovery broadcaster.</summary>
    public DiscoveryBroadcastService(ServerStore store, ILogger<DiscoveryBroadcastService> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await BroadcastOnce(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "局域网设备广播失败");
            }

            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    private async Task BroadcastOnce(CancellationToken cancellationToken)
    {
        var config = _store.Snapshot();
        string host = NetworkHelpers.GetLocalIPv4();
        var certificate = CertificateHelpers.GetHttpsCertificateInfo(_store);
        bool httpsAvailable = config.NetworkSecurity.EnableHttps &&
            !string.Equals(config.NetworkSecurity.HttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase) &&
            certificate.Available;
        var payload = new
        {
            scheme = "lan-file-access",
            version = config.Version,
            deviceId = config.ServerId,
            deviceName = config.ServerName,
            host,
            port = config.Port,
            discoveryPort = BroadcastPort,
            http = new
            {
                enabled = config.NetworkSecurity.EnableHttp,
                port = config.Port,
                baseUrl = $"http://{host}:{config.Port}"
            },
            https = new
            {
                enabled = httpsAvailable,
                port = config.NetworkSecurity.HttpsPort,
                mode = config.NetworkSecurity.HttpsMode,
                baseUrl = $"https://{host}:{config.NetworkSecurity.HttpsPort}",
                certificateFingerprint = certificate.FingerprintSha256
            },
            preferredAppBaseUrl = httpsAvailable
                ? $"https://{host}:{config.NetworkSecurity.HttpsPort}"
                : $"http://{host}:{config.Port}"
        };

        byte[] data = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));

        using var udp = new UdpClient(AddressFamily.InterNetwork);
        udp.EnableBroadcast = true;
        await udp.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Broadcast, BroadcastPort));
    }
}

/// <summary>
/// Provides network helpers used by discovery, pairing payloads, and generated local URLs.
/// </summary>
public static class NetworkHelpers
{
    /// <summary>Returns the best available local IPv4 address, falling back to loopback when unavailable.</summary>
    public static string GetLocalIPv4()
    {
        try
        {
            using Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            socket.Connect("8.8.8.8", 65530);
            return (socket.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "127.0.0.1";
        }
        catch
        {
            foreach (var netInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (netInterface.OperationalStatus != OperationalStatus.Up ||
                    netInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var addr in netInterface.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return addr.Address.ToString();
                    }
                }
            }
        }

        return "127.0.0.1";
    }
}
