using System.Net;
using System.Security.Cryptography;
using Windows.Devices.WiFiDirect;
using Windows.Networking.Connectivity;
using Windows.Networking.NetworkOperators;
using Windows.Security.Credentials;

namespace LanFileServer;

/// <summary>只持有本窗口启动的 Wi-Fi Direct 本地接入点，不修改系统热点配置，不启用互联网共享。</summary>
internal sealed class GuestRadio : IDisposable
{
    private readonly WiFiDirectAdvertisementPublisher _publisher = new();
    private readonly WiFiDirectConnectionListener _listener = new();
    private readonly Lock _gate = new();
    private readonly List<WiFiDirectDevice> _clients = [];
    private bool _disposed;
    private bool _requested;
    private IPAddress? _address;
    internal string Ssid { get; } = "Pickup-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
    internal string Password { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
    internal WiFiDirectAdvertisementPublisherStatus Status => _publisher.Status;
    internal IPAddress? Address { get { lock (_gate) { return _address; } } }

    internal void Start()
    {
        var profile = NetworkInformation.GetInternetConnectionProfile();
        if (profile != null && NetworkOperatorTetheringManager.GetTetheringCapabilityFromConnectionProfile(profile) == TetheringCapability.Enabled &&
            NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile).TetheringOperationalState != TetheringOperationalState.Off)
        {
            throw new InvalidOperationException("系统热点正在使用中，请继续使用现有网络。");
        }

        var advertisement = _publisher.Advertisement;
        advertisement.IsAutonomousGroupOwnerEnabled = true;
        advertisement.LegacySettings.IsEnabled = true;
        advertisement.LegacySettings.Ssid = Ssid;
        advertisement.LegacySettings.Passphrase = new PasswordCredential { Password = Password };
        _listener.ConnectionRequested += OnConnection;
        _requested = true;
        _publisher.Start();
    }

    private async void OnConnection(WiFiDirectConnectionListener sender, WiFiDirectConnectionRequestedEventArgs args)
    {
        try
        {
            using var request = args.GetConnectionRequest();
            var device = await WiFiDirectDevice.FromIdAsync(request.DeviceInformation.Id);
            if (device == null)
            {
                return;
            }

            lock (_gate)
            {
                var address = device.GetConnectionEndpointPairs().Select(p => p.LocalHostName?.CanonicalName)
                    .Select(s => IPAddress.TryParse(s, out var ip) ? ip : null)
                    .FirstOrDefault(ip => ip?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip));
                if (_disposed || address == null || _clients.Count >= 8) { device.Dispose(); return; }
                _clients.Add(device);
                _address = address;
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // 连接取消、设备离开或驱动正关闭。窗口仍可限时退出，不回退猜测网关地址。
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _address = null;
            _listener.ConnectionRequested -= OnConnection;
            foreach (var device in _clients)
            {
                device.Dispose();
            }

            _clients.Clear();
        }
        if (_requested)
        {
            _publisher.Stop();
        }
    }
}
