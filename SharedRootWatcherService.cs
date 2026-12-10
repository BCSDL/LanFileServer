using System.Collections.Concurrent;

namespace LanFileServer;

/// <summary>监听共享路径里的文件变化，并向移动端发送防抖后的刷新事件。</summary>
public sealed class SharedRootWatcherService : BackgroundService
{
    private static readonly TimeSpan SyncInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(800);

    private readonly ServerEventHub _events;
    private readonly ILogger<SharedRootWatcherService> _logger;
    private readonly ConcurrentDictionary<string, PendingRootChange> _pendingChanges = new(StringComparer.OrdinalIgnoreCase);
    private readonly ServerStore _store;
    private readonly Dictionary<string, RootWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _watcherSync = new();

    /// <summary>创建共享路径监听后台服务。</summary>
    public SharedRootWatcherService(
        ServerStore store,
        ServerEventHub events,
        ILogger<SharedRootWatcherService> logger)
    {
        _store = store;
        _events = events;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                SyncWatchers();
                FlushDueChanges();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "同步共享路径监听器失败");
            }

            await Task.Delay(SyncInterval, stoppingToken);
        }
    }

    /// <inheritdoc />
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_watcherSync)
        {
            foreach (var watcher in _watchers.Values)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
        }

        return base.StopAsync(cancellationToken);
    }

    private void SyncWatchers()
    {
        var activeRoots = _store.RootSnapshot()
            .Where(root => Directory.Exists(root.PhysicalPath))
            .Where(root => !SharedRootSafety.IsProtectedSharedRoot(root.PhysicalPath))
            .ToDictionary(root => root.Id, StringComparer.OrdinalIgnoreCase);

        lock (_watcherSync)
        {
            foreach (string rootId in _watchers.Keys.Except(activeRoots.Keys, StringComparer.OrdinalIgnoreCase).ToList())
            {
                RemoveWatcher(rootId);
            }

            foreach (var root in activeRoots.Values)
            {
                if (_watchers.TryGetValue(root.Id, out var existing) &&
                    string.Equals(existing.PhysicalPath, root.PhysicalPath, StringComparison.OrdinalIgnoreCase))
                {
                    existing.RootName = root.Name;
                    continue;
                }

                RemoveWatcher(root.Id);
                AddWatcher(root);
            }
        }
    }

    private void AddWatcher(SharedRoot root)
    {
        try
        {
            var watcher = new FileSystemWatcher(root.PhysicalPath)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName |
                    NotifyFilters.DirectoryName |
                    NotifyFilters.LastWrite |
                    NotifyFilters.Size |
                    NotifyFilters.CreationTime
            };

            watcher.Created += (_, args) => TrackChange(root.Id, root.Name, root.PhysicalPath, args.FullPath, "created");
            watcher.Changed += (_, args) => TrackChange(root.Id, root.Name, root.PhysicalPath, args.FullPath, "changed");
            watcher.Deleted += (_, args) => TrackChange(root.Id, root.Name, root.PhysicalPath, args.FullPath, "deleted");
            watcher.Renamed += (_, args) =>
            {
                TrackChange(root.Id, root.Name, root.PhysicalPath, args.OldFullPath, "renamed-from");
                TrackChange(root.Id, root.Name, root.PhysicalPath, args.FullPath, "renamed-to");
            };
            watcher.Error += (_, args) =>
            {
                _logger.LogWarning(args.GetException(), "共享路径监听器失败: {RootId}", root.Id);
                TrackChange(root.Id, root.Name, root.PhysicalPath, root.PhysicalPath, "resync");
            };

            watcher.EnableRaisingEvents = true;
            _watchers[root.Id] = new RootWatcher(root.Id, root.Name, root.PhysicalPath, watcher);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "无法监听共享路径: {RootId}", root.Id);
        }
    }

    private void RemoveWatcher(string rootId)
    {
        if (_watchers.Remove(rootId, out var watcher))
        {
            watcher.Dispose();
        }
    }

    private void TrackChange(string rootId, string rootName, string rootPath, string fullPath, string change)
    {
        if (FileAccessHelpers.IsUploadStage(fullPath))
        {
            return;
        }
        string relativePath = ToRelativePath(rootPath, fullPath);
        var pending = _pendingChanges.GetOrAdd(rootId, _ => new PendingRootChange(rootId, rootName));
        pending.RootName = rootName;
        pending.Touch(relativePath, change);
    }

    private void FlushDueChanges()
    {
        DateTime now = DateTime.UtcNow;
        foreach (var pair in _pendingChanges.ToArray())
        {
            if (now - pair.Value.UpdatedAt < DebounceWindow)
            {
                continue;
            }

            if (!_pendingChanges.TryRemove(pair.Key, out var change))
            {
                continue;
            }

            _events.Publish("files.changed", new Dictionary<string, object?>
            {
                ["source"] = "watcher",
                ["rootId"] = change.RootId,
                ["rootName"] = change.RootName,
                ["paths"] = change.Paths.Take(25).ToList(),
                ["changes"] = change.Changes.Take(25).ToList(),
                ["count"] = change.Count
            });
        }
    }

    private static string ToRelativePath(string rootPath, string fullPath)
    {
        try
        {
            string relative = Path.GetRelativePath(rootPath, fullPath);
            return relative == "." ? "/" : "/" + relative.Replace("\\", "/", StringComparison.Ordinal);
        }
        catch
        {
            return "/";
        }
    }

    private sealed class PendingRootChange
    {
        private readonly object _sync = new();
        private readonly HashSet<string> _changes = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);

        public PendingRootChange(string rootId, string rootName)
        {
            RootId = rootId;
            RootName = rootName;
        }

        public string RootId { get; }

        public string RootName { get; set; }

        public DateTime UpdatedAt { get; private set; } = DateTime.UtcNow;

        public int Count { get; private set; }

        public List<string> Paths
        {
            get
            {
                lock (_sync)
                {
                    return _paths.ToList();
                }
            }
        }

        public List<string> Changes
        {
            get
            {
                lock (_sync)
                {
                    return _changes.ToList();
                }
            }
        }

        public void Touch(string path, string change)
        {
            lock (_sync)
            {
                Count++;
                UpdatedAt = DateTime.UtcNow;
                _paths.Add(string.IsNullOrWhiteSpace(path) ? "/" : path);
                _changes.Add(change);
            }
        }
    }

    private sealed class RootWatcher : IDisposable
    {
        public RootWatcher(string rootId, string rootName, string physicalPath, FileSystemWatcher watcher)
        {
            RootId = rootId;
            RootName = rootName;
            PhysicalPath = physicalPath;
            Watcher = watcher;
        }

        public string RootId { get; }

        public string RootName { get; set; }

        public string PhysicalPath { get; }

        private FileSystemWatcher Watcher { get; }

        public void Dispose()
        {
            Watcher.Dispose();
        }
    }
}
