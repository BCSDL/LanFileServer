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
        var config = _store.DeviceSnapshot();
        NetworkSecurityConfig security = config.NetworkSecurity;
        string host = NetworkHelpers.GetLocalIPv4();
        bool proxyMode = security.DeploymentMode == DeploymentModes.ReverseProxy;
        bool publicMode = security.DeploymentMode != DeploymentModes.Lan;
        var certificate = proxyMode
            ? new HttpsCertificateInfo { Available = false }
            : _store.ListenerCertificate ?? CertificateHelpers.GetHttpsCertificateInfo(_store);
        bool httpsAvailable = proxyMode
            ? !string.IsNullOrWhiteSpace(security.PublicHttpsBaseUrl)
            : security.EnableHttps && security.HttpsMode != HttpsModes.Disabled && certificate.Available;
        string httpsBaseUrl = publicMode && !string.IsNullOrWhiteSpace(security.PublicHttpsBaseUrl)
            ? security.PublicHttpsBaseUrl
            : $"https://{host}:{security.HttpsPort}";
        string? certificateFingerprint = !proxyMode && security.HttpsMode == HttpsModes.SelfSigned
            ? certificate.FingerprintSha256
            : null;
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
                enabled = !publicMode && security.EnableHttp,
                port = config.Port,
                baseUrl = $"http://{host}:{config.Port}"
            },
            https = new
            {
                enabled = httpsAvailable,
                port = Uri.TryCreate(httpsBaseUrl, UriKind.Absolute, out Uri? httpsUri)
                    ? httpsUri.Port
                    : security.HttpsPort,
                mode = proxyMode ? "proxy" : security.HttpsMode,
                baseUrl = httpsBaseUrl,
                certificateFingerprint
            },
            preferredAppBaseUrl = httpsAvailable
                ? httpsBaseUrl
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
    internal static bool LocalOnly { get; set; }

    // 仅设备配对使用。不要把多地址列表放入公开的设备发现、广播或取件链接。
    internal static string[] PairingAddresses(ServerStore store, NetworkSecurityConfig security, string primary)
    {
        if (LocalOnly || security.DeploymentMode != DeploymentModes.Lan ||
            !security.EnableHttps || security.HttpsMode != HttpsModes.SelfSigned ||
            !string.IsNullOrWhiteSpace(security.PublicHttpsBaseUrl))
        {
            return [];
        }

        var addresses = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or
                    NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT)
            .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(ip => IsPairingAddress(ip) && store.GuestPickup.Allows(ip, "/api/device"))
            .Select(ip => ip.ToString())
            .Where(ip => ip != primary)
            .Distinct()
            .Take(5);
        return addresses.ToArray();
    }

    internal static bool IsPairingAddress(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        // 除私有地址外，企业网也可能使用共享地址空间 100.64.0.0/10。
        var bytes = address.GetAddressBytes();
        return bytes[0] == 10 ||
            (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) ||
            (bytes[0] == 192 && bytes[1] == 168) ||
            (bytes[0] == 100 && bytes[1] is >= 64 and <= 127);
    }

    /// <summary>Returns the best available local IPv4 address, falling back to loopback when unavailable.</summary>
    public static string GetLocalIPv4()
    {
        if (LocalOnly)
        {
            return IPAddress.Loopback.ToString();
        }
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
