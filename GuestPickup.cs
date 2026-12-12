using System.Net;
using System.Net.NetworkInformation;

namespace LanFileServer;

/// <summary>仅对已启动热点接待的分享统计完整发送的项目。不把打开页面或下载开始当作传输完成。</summary>
internal sealed class GuestPickup
{
    private sealed class Session(DateTime expires, int count)
    {
        public DateTime Expires { get; } = expires;
        public int Count { get; } = count;
        public HashSet<int> Delivered { get; } = [];
        public int Active { get; set; }
        public HashSet<IPAddress> Addresses { get; } = [];
    }
    private readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    internal sealed record Progress(int Delivered, int Total, int Active);

    internal bool Begin(TempShare share)
    {
        lock (_gate)
        {
            foreach (var id in _sessions.Where(k => k.Value.Expires <= DateTime.UtcNow).Select(k => k.Key).ToArray())
            {
                _sessions.Remove(id);
            }

            return _sessions.Count == 0 && _sessions.TryAdd(share.Id, new(share.ExpiresAt, share.Items.Count));
        }
    }

    internal Progress? Read(string id)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(id, out var s) ? new(s.Delivered.Count, s.Count, s.Active) : null;
        }
    }

    internal bool Bind(string id, IPAddress address)
    {
        // 只接收本机实际接口的地址；只影响该接口，不信任请求的 Host 或转发标头。
        var addresses = NetworkInterface.GetAllNetworkInterfaces().Select(n => n.GetIPProperties().UnicastAddresses)
            .FirstOrDefault(all => all.Any(a => a.Address.Equals(address)));
        if (addresses == null || IPAddress.IsLoopback(address))
        {
            return false;
        }

        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var s) || s.Expires <= DateTime.UtcNow)
            {
                return false;
            }

            s.Addresses.UnionWith(addresses.Select(a => a.Address));
            return true;
        }
    }

    internal bool Allows(IPAddress? local, PathString path)
    {
        if (local == null)
        {
            return true;
        }

        local = local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local;
        lock (_gate)
        {
            foreach (var (id, s) in _sessions)
            {
                if (s.Addresses.Contains(local))
                {
                    return s.Expires > DateTime.UtcNow && path.StartsWithSegments("/share/" + id);
                }
            }
        }
        return true;
    }

    internal void End(string id)
    {
        lock (_gate)
        {
            _sessions.Remove(id);
        }
    }

    internal IResult Track(string id, IEnumerable<int> items, IResult result)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(id, out var s) ? new Delivery(this, s, items.ToArray(), result) : result;
        }
    }

    private sealed class Delivery(GuestPickup owner, Session session, int[] indices, IResult result) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            lock (owner._gate)
            {
                session.Active++;
            }

            try
            {
                await result.ExecuteAsync(context);
                if (!context.RequestAborted.IsCancellationRequested && context.Response.StatusCode == 200)
                {
                    lock (owner._gate)
                    {
                        session.Delivered.UnionWith(indices);
                    }
                }
            }
            finally
            {
                lock (owner._gate)
                {
                    session.Active--;
                }
            }
        }
    }
}
