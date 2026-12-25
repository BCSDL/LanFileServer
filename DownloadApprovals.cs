namespace LanFileServer;

/// <summary>短期下载许可只驻留在内存，绑定设备、共享目录、文件版本和一次下载会话。</summary>
internal sealed class DownloadApprovals
{
    internal const string Header = "X-LFS-Approval";
    internal sealed record Ticket(Guid Id, string ClientId, string ClientName, string RootId, string Path,
        string Version, DateTime Expires, string State);
    private readonly Dictionary<Guid, Ticket> _tickets = new();
    private readonly object _gate = new();

    internal void Revoke(string? clientId, string? rootId)
    {
        lock (_gate)
        {
            foreach (var row in _tickets.Values.ToArray())
            {
                if ((clientId == null || clientId.Equals(row.ClientId, StringComparison.OrdinalIgnoreCase)) &&
                    (rootId == null || rootId.Equals(row.RootId, StringComparison.OrdinalIgnoreCase)))
                {
                    _tickets.Remove(row.Id);
                }
            }
        }
    }

    private void Prune()
    {
        foreach (var row in _tickets.Values.Where(x => x.Expires <= DateTime.UtcNow).ToArray())
        {
            _tickets.Remove(row.Id);
        }
    }

    internal Ticket[] Pending()
    {
        lock (_gate)
        {
            Prune();
            return _tickets.Values.Where(x => x.State == "pending").ToArray();
        }
    }

    internal Ticket? Decide(Guid id, bool allow)
    {
        lock (_gate)
        {
            Prune();
            if (!_tickets.TryGetValue(id, out var t) || t.State != "pending")
            {
                return null;
            }
            return _tickets[id] = t with
            {
                State = allow ? "approved" : "denied",
                Expires = DateTime.UtcNow.AddMinutes(allow ? 30 : 1)
            };
        }
    }

    internal Ticket? Request(AuthContext auth, SharedRoot root, string path, string full)
    {
        lock (_gate)
        {
            Prune();
            var info = new FileInfo(full);
            if (!info.Exists || _tickets.Count >= 512 || _tickets.Values.Count(t => t.ClientId == auth.ActorId) >= 16)
            {
                return null;
            }
            var id = Guid.NewGuid();
            return _tickets[id] = new Ticket(id, auth.ActorId, auth.ActorName, root.Id, path,
                FileAccessHelpers.FileVersion(info.Length, info.LastWriteTimeUtc), DateTime.UtcNow.AddMinutes(5), "pending");
        }
    }

    internal Ticket? Find(HttpRequest request, AuthContext auth, SharedRoot root, string path, string full, bool consume = false)
    {
        lock (_gate)
        {
            if (!Guid.TryParse(request.Headers[Header].ToString(), out var id) || !_tickets.TryGetValue(id, out var row) ||
                row.Expires <= DateTime.UtcNow || row.ClientId != auth.ActorId || row.RootId != root.Id || row.Path != path)
            {
                return null;
            }
            var info = new FileInfo(full);
            if (!info.Exists || row.Version != FileAccessHelpers.FileVersion(info.Length, info.LastWriteTimeUtc))
            {
                _tickets.Remove(id);
                return null;
            }
            if (consume && row.State == "approved")
            {
                _tickets.Remove(id);
            }
            return row;
        }
    }
}
