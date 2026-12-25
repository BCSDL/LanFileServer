using System.Security.Cryptography;
using System.Text.Json;

namespace LanFileServer;

/// <summary>按客户端和任务隔离，元数据原子落盘，暂存文件在同一目录中完成最后的原子改名。</summary>
internal sealed class ResumableUploads
{
    internal const int ChunkBytes = 4 * 1024 * 1024;
    private readonly ServerStore _store;
    private readonly TransferMonitor _monitor;
    private readonly string _directory;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, Session> _sessions = [];
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    internal sealed record Start(string RootId, string Path, string Name, long Size);
    private sealed record Session(Guid Id, string Owner, string Actor, Start File, string RootPath, Guid Stage,
        long Offset, DateTimeOffset Updated, string? Digest = null, bool Done = false)
    {
        public string StageName => $".lfs-{Stage:N}.part";
    }

    internal ResumableUploads(WebApplication app, ServerStore store, TransferMonitor monitor)
    {
        _store = store;
        _monitor = monitor;
        _directory = Path.Combine(Path.GetDirectoryName(store.ConfigPath)!, "uploads");
        Directory.CreateDirectory(_directory);
        foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
        {
            try
            {
                var item = JsonSerializer.Deserialize<Session>(File.ReadAllBytes(file));
                if (item == null || Path.GetFileName(file) != $"{item.Id:N}.json")
                {
                    continue;
                }
                _sessions[item.Id] = item;
                if (!item.Done)
                {
                    Report(item, "waiting");
                }
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                app.Logger.LogWarning("有无法读取的上传记录，已跳过并保留原件。");
            }
        }
        Sweep();
        var timer = new System.Threading.Timer(_ => Sweep(), null, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15));
        app.Lifetime.ApplicationStopping.Register(timer.Dispose);
    }

    private void Report(Session item, string state, string? error = null, bool begin = false) =>
        _monitor.Report(item.Id, "chunk", item.Actor, item.File.Name, item.Offset, item.File.Size, state,
            state == "waiting" && error == null ? item.Updated : null, confirmed: item.Offset, owner: item.Owner, error: error, begin: begin);

    private string Metadata(Guid id) => Path.Combine(_directory, $"{id:N}.json");
    private SemaphoreSlim Mutex(Guid id) => _locks[(uint)id.GetHashCode() % _locks.Length];

    private void Save(Session item)
    {
        string name = Metadata(item.Id);
        File.WriteAllBytes(name + ".tmp", JsonSerializer.SerializeToUtf8Bytes(item));
        File.Move(name + ".tmp", name, true);
        lock (_gate)
        {
            _sessions[item.Id] = item;
        }
    }

    private void Forget(Session item)
    {
        if (!item.Done)
        {
            string folder = FileAccessHelpers.SafePath(item.RootPath, item.File.Path);
            string stage = Path.Combine(folder, item.StageName);
            if (Directory.Exists(folder) && !FileAccessHelpers.IsReparsePoint(stage))
            {
                File.Delete(stage);
            }
            Report(item, "cancelled");
        }
        File.Delete(Metadata(item.Id));
        lock (_gate)
        {
            _sessions.Remove(item.Id);
        }
    }

    private void Sweep()
    {
        var cutoff = DateTimeOffset.UtcNow.AddHours(-24);
        Session[] stale;
        lock (_gate)
        {
            stale = _sessions.Values.Where(x => x.Updated < cutoff).ToArray();
        }
        foreach (var item in stale)
        {
            var mutex = Mutex(item.Id);
            if (!mutex.Wait(0))
            {
                continue;
            }
            try
            {
                lock (_gate)
                {
                    if (_sessions.GetValueOrDefault(item.Id) != item)
                    {
                        continue;
                    }
                }
                Forget(item);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 目录不可用时保留元数据，下一轮再次尝试。
            }
            finally
            {
                mutex.Release();
            }
        }
    }

    internal static string Owner(AuthContext auth) => auth.IsAdmin ? "admin" :
        $"client:{auth.Client!.CreatedAt.Ticks}:{auth.ActorId}";

    private static bool Valid(Start file) =>
        !string.IsNullOrWhiteSpace(file.RootId) && file.RootId.Length <= 128 &&
        file.Path is { Length: <= 4096 } && !file.Path.Contains(':') &&
        !file.Path.Replace('\\', '/').Split('/').Any(x => x is ".." or ".") &&
        FileAccessHelpers.TryNormalizeEntryName(file.Name, out string name) && name == file.Name &&
        name.Length <= 255 && !name.Contains(':') && !FileAccessHelpers.IsUploadStage(name) && file.Size >= 0;

    private static IResult State(Session item) => Results.Ok(new
    {
        offset = item.Offset,
        done = item.Done,
        chunkBytes = ChunkBytes
    });

    /// <summary>所有操作共用同一任务锁。重复打开同一任务只返回已确认的偏移，不创建第二份文件。</summary>
    internal async Task<IResult> Handle(HttpRequest request, Guid id, string action, Start? file = null,
        Action<SharedRoot, string>? published = null)
    {
        var auth = _store.Authenticate(request);
        if (!auth.IsAuthenticated)
        {
            return Results.Unauthorized();
        }
        var token = request.HttpContext.RequestAborted;
        var mutex = Mutex(id);
        await mutex.WaitAsync(token);
        Session? item = null;
        try
        {
            string owner = Owner(auth);
            lock (_gate)
            {
                item = _sessions.GetValueOrDefault(id);
            }
            if (item != null && item.Owner != owner)
            {
                return Results.NotFound();
            }
            if (action == "cancel")
            {
                if (item != null && !item.Done)
                {
                    Forget(item);
                }
                return Results.NoContent();
            }
            if (item == null && file == null)
            {
                return Results.NotFound();
            }
            if (file != null && (!Valid(file) || id == Guid.Empty))
            {
                return Results.BadRequest();
            }
            if (file != null && item != null && file != item.File)
            {
                return Results.Conflict();
            }
            file ??= item!.File;
            IResult Fail(IResult result, string reason)
            {
                _monitor.Report(id, "chunk", auth.ActorName, file.Name, item?.Offset ?? 0, file.Size, "failed",
                    confirmed: item?.Offset ?? 0, owner: owner, error: reason);
                return result;
            }
            var root = _store.FindRoot(file.RootId);
            if (root == null || !AccessPolicy.Effective(auth, root).Upload || SharedRootSafety.IsProtectedSharedRoot(root.PhysicalPath)
                || (item != null && item.RootPath != root.PhysicalPath))
            {
                return Fail(Results.StatusCode(403), "共享目录不可写或授权已变更");
            }
            if (file.Size > _store.NetworkSecuritySnapshot().MaxUploadBytes)
            {
                return Fail(Results.StatusCode(413), "文件超过上传限制");
            }

            string folder = FileAccessHelpers.SafePath(root.PhysicalPath, file.Path);
            string target = FileAccessHelpers.SafePath(folder, file.Name);
            if (!Directory.Exists(folder))
            {
                return Fail(Results.NotFound(), "目标目录不存在");
            }
            if (item?.Done == true)
            {
                return State(item);
            }
            if (action == "open" && StorageCapacity.Insufficient(folder, file.Size - (item?.Offset ?? 0)))
            {
                return Fail(Results.StatusCode(StatusCodes.Status507InsufficientStorage), "磁盘空间不足");
            }
            if (item == null)
            {
                if (File.Exists(target) || Directory.Exists(target))
                {
                    return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
                }
                item = new(id, owner, auth.ActorName, file, root.PhysicalPath, Guid.NewGuid(), 0, DateTimeOffset.UtcNow);
                lock (_gate)
                {
                    if (_sessions.Count >= 10000 || _sessions.Values.Count(x => !x.Done) >= 128 ||
                        _sessions.Values.Count(x => !x.Done && x.Owner == owner) >= 16)
                    {
                        return Fail(Results.StatusCode(429), "上传会话数量已达上限");
                    }
                    Save(item);
                }
            }
            if (action == "open")
            {
                Report(item, "active", begin: true);
            }

            string stage = Path.Combine(folder, item.StageName);
            if (FileAccessHelpers.IsReparsePoint(stage))
            {
                return Fail(Results.StatusCode(403), "共享目录不可写或授权已变更");
            }
            if (item.Digest != null && !File.Exists(stage) && File.Exists(target))
            {
                // 上一次进程可能在改名与写入完成记录之间退出。
                if (!await FileAccessHelpers.MatchesAsync(target, item.Digest, token))
                {
                    return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
                }
                item = item with { Done = true, Updated = DateTimeOffset.UtcNow };
                Save(item);
                Report(item, "done");
                return State(item);
            }
            if (File.Exists(target) || Directory.Exists(target))
            {

                return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
            }
            if (!File.Exists(stage))
            {
                if (item.Offset != 0)
                {
                    return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
                }
                using var empty = File.Open(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            if (action == "open")
            {
                return State(item);
            }
            string hash = request.Headers["X-Content-SHA256"].ToString();
            if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
            {
                return Fail(Results.BadRequest(), "分块长度或摘要格式无效");
            }
            if (action == "chunk")
            {
                if (!long.TryParse(request.Headers["Upload-Offset"], out long offset) || offset != item.Offset)
                {
                    return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
                }
                long length = request.ContentLength ?? -1;
                if (length <= 0 || length != Math.Min(ChunkBytes, file.Size - offset))
                {
                    return Fail(Results.BadRequest(), "分块长度或摘要格式无效");
                }
                var buffer = new byte[(int)length];
                if (StorageCapacity.Insufficient(folder, length))
                {

                    return Fail(Results.StatusCode(StatusCodes.Status507InsufficientStorage), "磁盘空间不足");
                }
                // 接收进度仅用于展示；校验和落盘成功之前绝不更新可续传偏移。
                int received = 0;
                long nextSample = 0;
                _monitor.Report(id, "chunk", item.Actor, file.Name, offset, file.Size, "receiving", confirmed: offset, owner: item.Owner);
                while (received < buffer.Length)
                {
                    int count = await request.Body.ReadAsync(buffer.AsMemory(received), token);
                    if (count == 0)
                    {
                        throw new EndOfStreamException();
                    }
                    received += count;
                    long tick = Environment.TickCount64;
                    if (tick >= nextSample || received == buffer.Length)
                    {
                        _monitor.Report(id, "chunk", item.Actor, file.Name, offset + received, file.Size, "receiving", confirmed: offset, owner: item.Owner);
                        nextSample = tick + 250;
                    }
                }
                if (!hash.Equals(Convert.ToHexString(SHA256.HashData(buffer)), StringComparison.OrdinalIgnoreCase))
                {

                    return Fail(Results.UnprocessableEntity(), "文件或分块校验失败");
                }
                if (!StillWritable(request, item))
                {

                    return Fail(Results.StatusCode(403), "共享目录不可写或授权已变更");
                }
                await using (var output = new FileStream(stage, FileMode.Open, FileAccess.Write, FileShare.None, 65536, true))
                {
                    if (output.Length < offset)
                    {

                        return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
                    }
                    // 中断后丢弃尚未确认的尾部，绝不按磁盘上未提交的长度推进。
                    output.SetLength(offset);
                    output.Position = offset;
                    await output.WriteAsync(buffer, token);
                    output.Flush(true);
                }
                item = item with { Offset = offset + length, Updated = DateTimeOffset.UtcNow };
                Save(item);
                Report(item, "active");
                return State(item);
            }
            if (item.Offset != file.Size || new FileInfo(stage).Length != file.Size)
            {
                return Fail(Results.Conflict(), "目标已存在或续传位置不匹配");
            }
            Report(item, "verifying");
            if (!await FileAccessHelpers.MatchesAsync(stage, hash, token))
            {

                return Fail(Results.UnprocessableEntity(), "文件或分块校验失败");
            }
            if (!StillWritable(request, item) || FileAccessHelpers.IsReparsePoint(stage))
            {

                return Fail(Results.StatusCode(403), "共享目录不可写或授权已变更");
            }
            token.ThrowIfCancellationRequested();
            item = item with { Digest = hash, Updated = DateTimeOffset.UtcNow };
            Save(item);
            lock (FileAccessHelpers.MutationGate)
            {
                if (!StillWritable(request, item) || FileAccessHelpers.IsReparsePoint(stage))
                {
                    return Fail(Results.StatusCode(403), "共享目录不可写或授权已变更");
                }
                File.Move(stage, target, false);
            }
            item = item with { Done = true };
            Save(item);
            Report(item, "done");
            _store.AddLog(request, auth, "upload", $"{root.Id}:{file.Path.TrimEnd('/')}/{file.Name}", "ok:chunked");
            published?.Invoke(root, file.Path);
            return State(item);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest();
        }
        catch (UnauthorizedAccessException)
        {
            if (item != null && !item.Done)
            {
                Report(item, "failed", "无法访问目标目录");
            }
            return Results.StatusCode(403);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (item != null && !item.Done)
            {
                Report(item, "waiting", "客户端中断连接");
            }
            throw;
        }
        catch (IOException)
        {
            if (item != null)
            {
                Report(item, "failed", "连接中断或磁盘读写失败");
            }
            return Results.StatusCode(503);
        }
        finally
        {
            mutex.Release();
        }
    }

    private bool StillWritable(HttpRequest request, Session item)
    {
        var auth = _store.Authenticate(request);
        var root = _store.FindRoot(item.File.RootId);
        if (root == null || !AccessPolicy.Effective(auth, root).Upload || Owner(auth) != item.Owner ||
            root.PhysicalPath != item.RootPath || SharedRootSafety.IsProtectedSharedRoot(root.PhysicalPath) ||
            item.File.Size > _store.NetworkSecuritySnapshot().MaxUploadBytes)
        {
            return false;
        }
        string folder = FileAccessHelpers.SafePath(root.PhysicalPath, item.File.Path);
        return Directory.Exists(folder) && !FileAccessHelpers.IsReparsePoint(Path.Combine(folder, item.StageName));
    }
}
