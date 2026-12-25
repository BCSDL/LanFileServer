using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LanFileServer;

/// <summary>独立于移动客户端的更新偏好。只通知，不下载、执行或覆盖程序。</summary>
public sealed record VersionPreferences(
    bool Enabled = false, string Channel = "", string Skipped = "",
    DateTimeOffset? LastCheck = null, string Latest = "", string Page = "", bool Failed = false)
{
    /// <summary>实际运行的服务器版本，不是配置文件的架构版本。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public static string Current => typeof(ServerStore).Assembly.GetName().Version!.ToString(3);

    internal bool Due(DateTimeOffset now) => Enabled && (LastCheck == null || LastCheck > now || now - LastCheck >= TimeSpan.FromDays(1));

    internal bool Available => Latest != Skipped && Version.TryParse(Latest, out var next)
        && next > Version.Parse(Current) && ReleaseFeed.IsPage(Channel, Page);

    internal object Summary() => new
    {
        current = Current,
        Enabled,
        Channel,
        LastCheck,
        Failed,
        Latest,
        Skipped,
        available = Available,
        page = Available ? Page : ""
    };
}

internal sealed record UpdateChoice(bool Enabled, string? Channel, string? Skip = null);

internal static class ReleaseFeed
{
    private const string Official = "https://api.github.com/repos/BCSDL/LanFileServer/releases/latest";
    private const string Releases = "https://github.com/BCSDL/LanFileServer/releases/latest";
    private const int MaxBytes = 131072;

    internal static bool IsFeed(string value) => value is { Length: > 0 and <= 512 }
        && Regex.IsMatch(value, @"\Ahttps://[A-Za-z0-9.-]+(?:/[A-Za-z0-9._~/-]*)?\z")
        && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns
        && uri.Host.Contains('.') && uri.Host.Split('.').All(s => s.Length > 0 && !s.StartsWith('-') && !s.EndsWith('-'));

    internal static bool IsPage(string channel, string page) => channel == "" ? page == Releases :
        IsFeed(channel) && IsFeed(page) && new Uri(channel).Host == new Uri(page).Host;

    // 在建立连接时检查实际目标 IP；不允许重定向、代理或第二次 DNS 解析改变目标。
    internal static bool PublicAddress(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && (b[1] == 2 ||
                (b[1] == 1 && (b[2] < 2 || (b[2] == 13 && b[3] == 184)))));
        }
        return b[0] is not (0 or 10 or 127 or >= 224)
            && !(b[0] == 100 && b[1] is >= 64 and <= 127)
            && !(b[0] == 169 && b[1] == 254)
            && !(b[0] == 172 && b[1] is >= 16 and <= 31)
            && !(b[0] == 192 && b[1] is 0 or 88 or 168)
            && !(b[0] == 198 && (b[1] is 18 or 19 || (b[1] == 51 && b[2] == 100)))
            && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(ctx.DnsEndPoint.Host, ct);
        if (addresses.Length == 0 || !addresses.All(PublicAddress))
        {
            throw new HttpRequestException("更新源须解析到公开地址");
        }
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(addresses, 443, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static VersionPreferences Parse(VersionPreferences source, byte[] payload)
    {
        if (payload.Length > MaxBytes)
        {
            throw new InvalidDataException();
        }
        using var doc = JsonDocument.Parse(payload);
        var root = doc.RootElement;
        var official = source.Channel == "";
        var version = root.GetProperty(official ? "tag_name" : "version").GetString() ?? "";
        var page = official ? Releases : root.GetProperty("url").GetString() ?? "";
        if (version.StartsWith('v'))
        {
            version = version[1..];
        }
        if (!Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,5})(\.(0|[1-9][0-9]{0,5})){2}\z") ||
            !IsPage(source.Channel, page) || (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) ||
            (root.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()))
        {
            throw new InvalidDataException();
        }
        return source with { Latest = version, Page = page, Failed = false };
    }

    internal static async Task<VersionPreferences> ReadAsync(VersionPreferences source, CancellationToken ct)
    {
        if (source.Channel != "" && !IsFeed(source.Channel))
        {
            throw new InvalidDataException();
        }
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = ConnectAsync
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = MaxBytes
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LanFileServer-Updates");
        using var response = await client.GetAsync(source.Channel == "" ? Official : source.Channel, ct);
        if (source.Channel == "" && response.StatusCode == HttpStatusCode.NotFound)
        {
            return source with { Latest = "", Page = "", Failed = false };
        }
        response.EnsureSuccessStatusCode();
        return Parse(source, await response.Content.ReadAsByteArrayAsync(ct));
    }
}

public sealed partial class ServerStore
{
    private bool _checkingVersion;

    internal VersionPreferences UpdatePreferences()
    {
        lock (_sync)
        {
            return _config.Updates;
        }
    }

    internal VersionPreferences? SetUpdates(UpdateChoice input)
    {
        lock (_sync)
        {
            var old = _config.Updates;
            var channel = input.Channel?.Trim() ?? "";
            if (input.Skip != null)
            {
                if (!old.Available || old.Latest != input.Skip || old.Channel != channel)
                {
                    return null;
                }
                _config.Updates = old with { Skipped = old.Latest };
            }
            else
            {
                if (channel != "" && !ReleaseFeed.IsFeed(channel))
                {
                    return null;
                }
                _config.Updates = channel == old.Channel && input.Enabled
                    ? old with { Enabled = true }
                    : new VersionPreferences(input.Enabled, channel, old.Channel == channel ? old.Skipped : "");
            }
            SaveLocked();
            return _config.Updates;
        }
    }

    internal async Task<VersionPreferences> CheckVersionAsync(bool manual, CancellationToken ct,
        Func<VersionPreferences, CancellationToken, Task<VersionPreferences>>? fetch = null)
    {
        VersionPreferences start;
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            if (_checkingVersion || (!manual && !_config.Updates.Due(now)))
            {
                return _config.Updates;
            }
            _checkingVersion = true;
            start = _config.Updates;
        }
        try
        {
            VersionPreferences result;
            try
            {
                result = await (fetch ?? ReleaseFeed.ReadAsync)(start, ct);
                if (manual)
                {
                    result = result with { Skipped = "" };
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                result = start with { Failed = true };
            }
            lock (_sync)
            {
                // 检查期间管理员可能已经切换渠道、跳过版本或关闭提醒。
                if (ReferenceEquals(start, _config.Updates))
                {
                    _config.Updates = result with { LastCheck = DateTimeOffset.UtcNow };
                    SaveLocked();
                }
                return _config.Updates;
            }
        }
        finally
        {
            lock (_sync)
            {
                _checkingVersion = false;
            }
        }
    }
}

internal sealed class VersionWorker(ServerStore store, ILogger<VersionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            try
            {
                await store.CheckVersionAsync(false, stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("无法保存版本检查结果");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
