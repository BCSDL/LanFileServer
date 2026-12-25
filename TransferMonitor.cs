using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace LanFileServer;

/// <summary>只保留正在传输的任务和最近完成的记录，不记录密钥、查询串或磁盘绝对路径。</summary>
internal sealed class TransferMonitor
{
    private readonly record struct Key(string Owner, string Kind, Guid Id);
    private readonly Dictionary<Key, Activity> _entries = [];
    private readonly Dictionary<Key, DateTimeOffset> _saved = [];
    private readonly TransferHistory? _history;
    private DateTimeOffset _retryStorage;
    private readonly Lock _gate = new();

    internal TransferMonitor(string? path = null)
    {
        if (path == null)
        {
            return;
        }

        _history = new TransferHistory(path);
        List<(string Owner, Activity Value)> rows;
        try
        {
            rows = _history.Load();
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("无法加载传输历史；保留原数据库，本次服务仅使用内存监控。");
            _history = null;
            return;
        }
        foreach (var (owner, row) in rows)
        {
            var key = new Key(owner, row.Kind, row.Id);
            _entries[key] = row.Status is "active" or "verifying" or "receiving"
                ? row with { Status = "waiting", Speed = 0, Bytes = row.Confirmed ?? row.Bytes, LastError = row.LastError ?? "服务已重启，等待客户端继续" }
                : row;
        }
    }

    internal sealed record Activity(Guid Id, string Kind, string Actor, string Name, long Bytes,
        long? Total, string Status, DateTimeOffset Updated, double Speed, long? Confirmed = null,
        int Attempts = 1, string? LastError = null, string? Binding = null, ActivityEvent[]? History = null,
        ClientOutcome? Client = null);
    internal sealed record ClientOutcome(string State, int Attempt, string? Cause);
    internal sealed record ActivityEvent(DateTimeOffset At, string Status, long Bytes, string? Reason);

    internal void Report(Guid id, string kind, string actor, string name, long bytes, long? total,
        string status, DateTimeOffset? at = null, long? confirmed = null, string owner = "",
        string? error = null, bool begin = false, int? generation = null, string? binding = null)
    {
        lock (_gate)
        {
            var now = at ?? DateTimeOffset.UtcNow;
            var key = new Key(owner, kind, id);
            var last = _entries.GetValueOrDefault(key);
            if (generation != null && last?.Attempts != generation)
            {
                return;
            }

            double speed = 0;
            if (!begin && last != null && status is "active" or "receiving" &&
                last.Status is "active" or "receiving")
            {
                double seconds = (now - last.Updated).TotalSeconds;
                if (seconds < 0.25 && bytes != total && kind != "chunk")
                {
                    return;
                }
                speed = seconds >= 0.25 ? Math.Max(0, (bytes - last.Bytes) / seconds) : last.Speed;
            }
            var history = last?.History ?? [];
            bool milestone = begin || last == null || status != last.Status && status is "failed" or "cancelled" or "done" or "waiting" or "verifying"
                || error != null && error != last.LastError;
            if (milestone)
            {
                history = history.TakeLast(11).Append(new ActivityEvent(now, status, bytes, error)).ToArray();
            }
            var value = new Activity(id, kind, actor, name, bytes, total, status, now, speed, confirmed,
                last == null ? 1 : last.Attempts + (begin ? 1 : 0), error ?? last?.LastError, binding ?? last?.Binding, history, last?.Client);
            _entries[key] = value;
            if (_history != null && (milestone ||
                now - _saved.GetValueOrDefault(key) > TimeSpan.FromSeconds(15)))
            {
                Persist(owner, value);
                _saved[key] = now;
            }
            if (_entries.Count > 500 && milestone)
            {
                var oldest = _entries.Where(x => x.Value.Status is "done" or "failed" or "cancelled" or "waiting")
                    .MinBy(x => x.Value.Updated);
                if (oldest.Value != null)
                {
                    Persist(oldest.Key.Owner, oldest.Value, remove: true);
                    _entries.Remove(oldest.Key);
                    _saved.Remove(oldest.Key);
                }
            }
        }
    }

    internal Activity[] Snapshot(DateTimeOffset? at = null)
    {
        lock (_gate)
        {
            var now = at ?? DateTimeOffset.UtcNow;
            return _entries.Values.Select(x => x.Kind == "chunk" && x.Status == "active" &&
                now - x.Updated > TimeSpan.FromSeconds(15)
                ? x with { Status = "waiting", Speed = 0 }
                : x.Speed > 0 && now - x.Updated > TimeSpan.FromSeconds(4) ? x with { Speed = 0 } : x)
                .OrderByDescending(x => x.Status is "active" or "receiving" or "verifying")
                .ThenByDescending(x => x.Updated).ToArray();
        }
    }

    internal Activity? Find(string owner, Guid id, string kind)
    {
        lock (_gate)
        {
            var row = _entries.GetValueOrDefault(new(owner, kind, id));
            if (row == null)
            {
                return null;
            }

            var age = DateTimeOffset.UtcNow - row.Updated;
            return row.Kind == "chunk" && row.Status == "active" && age.TotalSeconds > 15
                ? row with { Status = "waiting", Speed = 0 } : age.TotalSeconds > 4 ? row with { Speed = 0 } : row;
        }
    }

    internal IResult NoteClient(string owner, Guid id, string kind, ClientOutcome note)
    {
        if (note.Attempt < 1 || note.State is not ("done" or "failed" or "retry") ||
            (note.State == "done" ? note.Cause != null : note.Cause is not ("network" or "source" or "storage" or "permission" or "certificate" or "server" or "integrity" or "other")))
        {
            return Results.BadRequest();
        }
        lock (_gate)
        {
            var key = new Key(owner, kind, id);
            if (!_entries.TryGetValue(key, out var row))
            {
                return Results.NotFound();
            }
            if (row.Client == note || row.Client is { } prior &&
                (prior.Attempt > note.Attempt || prior.Attempt == note.Attempt && prior.State == "done"))
            {
                return Results.NoContent();
            }
            var events = (row.History ?? []).TakeLast(11).Append(new ActivityEvent(DateTimeOffset.UtcNow,
                "client-" + note.State, row.Bytes, note.Cause switch
                {
                    "network" => "网络中断",
                    "integrity" => "文件校验失败",
                    "source" => "源文件不可读或已变更",
                    "storage" => "手机保存失败",
                    "permission" => "权限不足",
                    "certificate" => "证书校验失败",
                    "server" => "服务器返回错误",
                    "other" => "传输未完成",
                    _ => null
                })).ToArray();
            var updated = row with { Client = note, History = events };
            _entries[key] = updated;
            Persist(owner, updated);
            return Results.NoContent();
        }
    }

    internal IResult Download(IResult result, string actor, string name) =>
        new TrackedResult(this, () => result, actor, name, Guid.NewGuid(), "", null);

    private void Persist(string owner, Activity row, bool remove = false)
    {
        if (_history == null || DateTimeOffset.UtcNow < _retryStorage)
        {
            return;
        }
        try
        {
            _history.Save(owner, row, remove);
        }
        catch (Exception e) when (e is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException)
        {
            _retryStorage = DateTimeOffset.UtcNow.AddSeconds(15);
            Console.Error.WriteLine("传输历史暂时无法落盘，本次文件传输仍继续。");
        }
    }

    internal IResult Download(HttpRequest request, AuthContext auth, string resource, string name, Func<IResult> result)
    {
        if (!request.Headers.TryGetValue("X-Transfer-Id", out var header))
        {
            return new TrackedResult(this, result, auth.ActorName, name, Guid.NewGuid(), "", null);
        }

        if (!Guid.TryParseExact(header.ToString(), "D", out var id) || id == Guid.Empty)
        {
            return Results.BadRequest();
        }

        var binding = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(resource)));
        return new TrackedResult(this, result, auth.ActorName, name, id, ResumableUploads.Owner(auth), binding);
    }

    private sealed class TrackedResult(TransferMonitor monitor, Func<IResult> result, string actor, string name,
        Guid id, string owner, string? binding) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var response = context.Response;
            var original = response.Body;
            int attempt;
            Activity? previous;
            lock (monitor._gate)
            {
                var key = new Key(owner, "download", id);
                previous = monitor._entries.GetValueOrDefault(key);
                if (previous != null && previous.Binding != binding)
                {
                    response.StatusCode = 409;
                    return;
                }
                monitor.Report(id, "download", actor, name, previous?.Bytes ?? 0, previous?.Total, "active",
                    owner: owner, begin: true, binding: binding);
                attempt = monitor._entries[key].Attempts;
            }
            long written = 0;
            long offset = 0;
            long? total = null;
            bool initialized = false;
            void Record(string state, string? error = null)
            {
                if (response.StatusCode >= 400)
                {
                    if (state != "active")
                    {
                        monitor.Report(id, "download", actor, name, previous?.Bytes ?? 0, previous?.Total,
                        "failed", owner: owner, error: $"HTTP {response.StatusCode}", generation: attempt);
                    }

                    return;
                }
                if (!initialized)
                {
                    total = response.ContentLength;
                    if (binding != null && response.StatusCode == 206 &&
                        System.Net.Http.Headers.ContentRangeHeaderValue.TryParse(response.Headers.ContentRange.ToString(), out var range))
                    {
                        offset = range.From ?? 0;
                        total = range.Length;
                    }
                    initialized = true;
                }
                if (state == "done" && total != null && offset + written < total)
                {
                    state = "waiting";
                }

                monitor.Report(id, "download", actor, name, offset + written, total, state, owner: owner, error: error, generation: attempt);
            }
            response.Body = new CountingStream(original, count =>
            {
                written += count;
                Record("active");
            });
            try
            {
                await result().ExecuteAsync(context);
                if (context.RequestAborted.IsCancellationRequested)
                {
                    Record("cancelled", "客户端中断连接");
                }
                else if (response.StatusCode is not (200 or 206))
                {
                    Record("failed", $"HTTP {response.StatusCode}");
                }
                else if (response.ContentLength != null && written != response.ContentLength)
                {
                    Record("failed", "响应未完整发送");
                }
                else
                {
                    Record("done");
                }
            }
            catch
            {
                Record(context.RequestAborted.IsCancellationRequested ? "cancelled" : "failed", "连接中断或读取文件失败");
                throw;
            }
            finally
            {
                response.Body = original;
            }
        }
    }

    /// <summary>按实际写入的字节计数，保留流式 ZIP 和 Range，不缓存整个响应。</summary>
    internal sealed class CountingStream(Stream target, Action<int> record) : Stream
    {
        public override bool CanRead => target.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => target.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = target.Read(buffer, offset, count);
            record(read);
            return read;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await target.ReadAsync(buffer, cancellationToken);
            record(read);
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => target.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => target.FlushAsync(cancellationToken);
        public override void Write(byte[] buffer, int offset, int count)
        {
            target.Write(buffer, offset, count);
            record(count);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await target.WriteAsync(buffer, cancellationToken);
            record(buffer.Length);
        }
    }
}

/// <summary>仅在本机诊断监听器启用时测量流式读取，不输出路径、凭据、设备地址或文件内容。</summary>
[EventSource(Name = "LanFileServer-StreamRanges", Guid = "457bcf1f-e042-4ab5-b515-cc672300da67")]
internal sealed class StreamRangeEvents : EventSource
{
    internal static readonly StreamRangeEvents Log = new();

    private StreamRangeEvents() : base(EventSourceSettings.EtwSelfDescribingEventFormat) { }

    [Event(1, Level = EventLevel.Informational)]
    public void RangeSent(long start, long requested, long written, long size, long auditUs, long elapsedUs, int status)
        => WriteEvent(1, start, requested, written, size, auditUs, elapsedUs, status);

    internal static IResult Measure(IResult result, long started, long audited) =>
        new MeasuredResult(result, started, audited);

    private sealed class MeasuredResult(IResult result, long started, long audited) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            var response = context.Response;
            var original = response.Body;
            long written = 0;
            response.Body = new TransferMonitor.CountingStream(original, count => written += count);
            try
            {
                await result.ExecuteAsync(context);
            }
            finally
            {
                response.Body = original;
                if (Log.IsEnabled() && response.StatusCode == StatusCodes.Status206PartialContent &&
                    System.Net.Http.Headers.ContentRangeHeaderValue.TryParse(response.Headers.ContentRange.ToString(), out var range) &&
                    range.From is long first && range.To is long last && range.Length is long length)
                {
                    Log.RangeSent(first, last - first + 1, written, length,
                        Stopwatch.GetElapsedTime(started, audited).Ticks / 10,
                        Stopwatch.GetElapsedTime(started).Ticks / 10, context.RequestAborted.IsCancellationRequested ? 499 : 206);
                }
            }
        }
    }
}
