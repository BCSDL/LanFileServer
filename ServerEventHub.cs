using System.Collections.Concurrent;
using System.Threading.Channels;

namespace LanFileServer;

/// <summary>服务端推送给移动端的小型实时事件。</summary>
public sealed class ServerEvent
{
    /// <summary>服务进程内递增的事件编号。</summary>
    public long Id { get; init; }

    /// <summary>事件类型，例如 files.changed 或 pair.status。</summary>
    public string Type { get; init; } = "";

    /// <summary>事件创建时间，UTC。</summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>轻量事件数据；客户端据此判断需要刷新哪个接口。</summary>
    public Dictionary<string, object?> Data { get; init; } = new();
}

/// <summary>一个实时事件订阅连接。</summary>
public sealed class ServerEventSubscription : IAsyncDisposable
{
    private readonly Action<string> _unsubscribe;

    internal ServerEventSubscription(
        string subscriptionId,
        ChannelReader<ServerEvent> reader,
        Action<string> unsubscribe)
    {
        SubscriptionId = subscriptionId;
        Reader = reader;
        _unsubscribe = unsubscribe;
    }

    /// <summary>订阅连接在当前进程内的编号。</summary>
    public string SubscriptionId { get; }

    /// <summary>事件读取器，SSE 接口会持续读取这里的数据。</summary>
    public ChannelReader<ServerEvent> Reader { get; }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _unsubscribe(SubscriptionId);
        return ValueTask.CompletedTask;
    }
}

/// <summary>把服务端状态变化广播给所有 SSE 客户端。</summary>
public sealed class ServerEventHub
{
    private readonly ConcurrentDictionary<string, Channel<ServerEvent>> _subscriptions = new();
    private long _lastEventId;

    /// <summary>当前连接中的订阅数量。</summary>
    public int SubscriberCount => _subscriptions.Count;

    /// <summary>创建一个有界事件订阅，避免客户端断线时无限占用内存。</summary>
    public ServerEventSubscription Subscribe()
    {
        string subscriptionId = SecurityHelpers.NewId("sub", 6);
        var channel = Channel.CreateBounded<ServerEvent>(new BoundedChannelOptions(128)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _subscriptions[subscriptionId] = channel;
        return new ServerEventSubscription(subscriptionId, channel.Reader, Unsubscribe);
    }

    /// <summary>发布一个事件到所有当前订阅者。</summary>
    public ServerEvent Publish(string type, IEnumerable<KeyValuePair<string, object?>>? data = null)
    {
        var serverEvent = new ServerEvent
        {
            Id = Interlocked.Increment(ref _lastEventId),
            Type = string.IsNullOrWhiteSpace(type) ? "message" : type.Trim(),
            CreatedAt = DateTime.UtcNow,
            Data = data?.ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<string, object?>()
        };

        foreach (var pair in _subscriptions)
        {
            if (!pair.Value.Writer.TryWrite(serverEvent))
            {
                _subscriptions.TryRemove(pair.Key, out _);
            }
        }

        return serverEvent;
    }

    private void Unsubscribe(string subscriptionId)
    {
        if (_subscriptions.TryRemove(subscriptionId, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }
}
