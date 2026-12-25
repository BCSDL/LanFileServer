using Microsoft.Data.Sqlite;

namespace LanFileServer;

/// <summary>独立保存最近 2000 条访问记录。服务运行时复用串行写连接，查询仍用独立快照。</summary>
internal sealed class AuditLogStore
{
    private const int Capacity = 2000;
    private const int CheckpointInterval = 64;
    private readonly string _connectionString;
    private readonly Lazy<bool> _initialized;
    private readonly object _writer = new();
    private SqliteConnection? _liveWriter;
    private Task _checkpoint = Task.CompletedTask;
    private int _commits;
    private ILogger? _logger;

    internal AuditLogStore(string configPath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Path.GetDirectoryName(configPath)!, "lanfileserver.audit.db"),
            Pooling = false,
            DefaultTimeout = 5
        }.ToString();
        _initialized = new Lazy<bool>(Initialize);
    }

    /// <summary>在临时目录验证单文件发布包能够加载 SQLite 原生库，不接触实际配置。</summary>
    internal static void CheckDeployment()
    {
        var directory = Directory.CreateTempSubdirectory("lanfile-audit-check-");
        try
        {
            var audit = new AuditLogStore(Path.Combine(directory.FullName, "check.json"));
            audit.StartWriter(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            try
            {
                audit.Append([new AccessLogEntry { LogId = "check" }]);
            }
            finally
            {
                audit.StopWriter();
            }
            if (audit.Search(id: "check").Total != 1)
            {
                throw new InvalidDataException("SQLite 读写自检失败");
            }
            Console.WriteLine("SQLite storage OK");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>仅在宿主运行期间持有写连接。启动前迁移、离线工具仍使用短连接。</summary>
    internal void StartWriter(ILogger logger)
    {
        lock (_writer)
        {
            _ = _initialized.Value;
            if (_liveWriter != null)
            {
                throw new InvalidOperationException("审计写连接已经启动");
            }
            var db = new SqliteConnection(_connectionString);
            try
            {
                db.Open();
                using var command = db.CreateCommand();
                command.CommandText = "PRAGMA journal_mode=WAL";
                if (!string.Equals(command.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("审计库无法启用 WAL，请检查配置目录和本地磁盘权限");
                }
                // 每笔事务等待 WAL 同步。正常由后台回写，异常积压时保留 SQLite 自身的回写保护。
                command.CommandText = "PRAGMA synchronous=FULL; PRAGMA wal_autocheckpoint=4096;";
                command.ExecuteNonQuery();
                _commits = 0;
                _logger = logger;
                _liveWriter = db;
            }
            catch
            {
                db.Dispose();
                throw;
            }
        }
    }

    internal void StopWriter()
    {
        lock (_writer)
        {
            try
            {
                _checkpoint.GetAwaiter().GetResult();
            }
            finally
            {
                _liveWriter?.Dispose();
                _liveWriter = null;
                _logger = null;
            }
        }
    }

    // 后台只回写已经提交的 WAL 页，不排队或持有任何尚未入库的日志。
    private void Checkpoint(ILogger logger)
    {
        try
        {
            using var db = new SqliteConnection(_connectionString);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(PASSIVE)";
            command.ExecuteNonQuery();
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "审计库回写失败，已提交记录仍在 WAL 中，下次回写将重试");
        }
    }

    private bool Initialize()
    {
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS audit (
                seq INTEGER PRIMARY KEY, log_id TEXT NOT NULL, ticks INTEGER NOT NULL,
                actor_id TEXT NOT NULL, actor_name TEXT NOT NULL, action TEXT NOT NULL,
                target TEXT NOT NULL, result TEXT NOT NULL, remote_ip TEXT NOT NULL,
                UNIQUE(log_id, ticks, actor_id, action, target)
            );
            CREATE INDEX IF NOT EXISTS audit_time ON audit(ticks DESC, seq DESC);
            """;
        command.ExecuteNonQuery();
        return true;
    }

    /// <summary>只有迁移旧 JSON 时允许去重，运行时的写入冲突必须报告错误。</summary>
    internal void Append(IEnumerable<AccessLogEntry> entries, bool importingLegacy = false)
    {
        // SQLite 同一时刻只能提交一个写事务，先在进程内排队，避免并发 Range 请求反复等待数据库锁。
        lock (_writer)
        {
            _ = _initialized.Value;
            if (_liveWriter == null)
            {
                using var db = new SqliteConnection(_connectionString);
                db.Open();
                AppendCore(db, entries, importingLegacy);
                return;
            }
            AppendCore(_liveWriter, entries, importingLegacy);
            if (++_commits >= CheckpointInterval && _checkpoint.IsCompleted)
            {
                _commits = 0;
                var logger = _logger!;
                // 不把当前 HTTP 请求的执行上下文带给回写任务。
                using (ExecutionContext.SuppressFlow())
                {
                    _checkpoint = Task.Run(() => Checkpoint(logger));
                }
            }
        }
    }

    private static void AppendCore(SqliteConnection db, IEnumerable<AccessLogEntry> entries, bool importingLegacy)
    {
        using var transaction = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO audit(log_id, ticks, actor_id, actor_name, action, target, result, remote_ip)
            VALUES ($log, $ticks, $actor, $name, $action, $target, $result, $ip)
            """;
        if (importingLegacy)
        {
            insert.CommandText += " ON CONFLICT(log_id, ticks, actor_id, action, target) DO NOTHING";
        }
        foreach (var key in new[] { "$log", "$actor", "$name", "$action", "$target", "$result", "$ip" })
        {
            insert.Parameters.Add(key, SqliteType.Text);
        }
        insert.Parameters.Add("$ticks", SqliteType.Integer);
        foreach (var entry in entries)
        {
            insert.Parameters["$log"].Value = entry.LogId ?? "";
            insert.Parameters["$ticks"].Value = entry.Time.Ticks;
            insert.Parameters["$actor"].Value = entry.ActorId ?? "";
            insert.Parameters["$name"].Value = entry.ActorName ?? "";
            insert.Parameters["$action"].Value = entry.Action ?? "";
            insert.Parameters["$target"].Value = entry.Target ?? "";
            insert.Parameters["$result"].Value = entry.Result ?? "";
            insert.Parameters["$ip"].Value = entry.RemoteIp ?? "";
            insert.ExecuteNonQuery();
        }
        using var trim = db.CreateCommand();
        trim.Transaction = transaction;
        trim.CommandText = "DELETE FROM audit WHERE seq IN (SELECT seq FROM audit ORDER BY ticks DESC, seq DESC LIMIT -1 OFFSET $limit)";
        trim.Parameters.AddWithValue("$limit", Capacity);
        trim.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>在同一读事务内统计和分页，保持原 API 的 Unicode 大小写与字面子串匹配规则。</summary>
    internal PagedResult<AccessLogEntry> Search(int? page = null, int? pageSize = null, string? client = null,
        DateTime? fromUtc = null, DateTime? toUtc = null, string? id = null, string? path = null)
    {
        _ = _initialized.Value;
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        db.CreateFunction<string, string, bool>("has_text",
            (text, part) => text.Contains(part, StringComparison.OrdinalIgnoreCase), isDeterministic: true);
        using var transaction = db.BeginTransaction(deferred: true);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        var filters = new List<string>();
        void Filter(string key, object? value, string condition)
        {
            if (value is null or "")
            {
                return;
            }
            command.Parameters.AddWithValue(key, value);
            filters.Add(condition);
        }
        Filter("$from", fromUtc?.Ticks, "ticks >= $from");
        Filter("$to", toUtc?.Ticks, "ticks <= $to");
        Filter("$client", client?.Trim(), "(has_text(actor_id, $client) OR has_text(actor_name, $client) OR has_text(remote_ip, $client))");
        Filter("$id", id?.Trim(), "(has_text(log_id, $id) OR has_text(actor_id, $id) OR has_text(target, $id))");
        Filter("$path", path?.Trim(), "has_text(target, $path)");
        string where = filters.Count == 0 ? "" : " WHERE " + string.Join(" AND ", filters);
        command.CommandText = "SELECT COUNT(*) FROM audit" + where;
        int total = Convert.ToInt32(command.ExecuteScalar());
        int size = Math.Clamp(pageSize ?? 20, 5, 200);
        var result = new PagedResult<AccessLogEntry>
        {
            Page = Math.Max(page ?? 1, 1),
            PageSize = size,
            Total = total,
            TotalPages = Math.Max(1, (total + size - 1) / size)
        };
        command.CommandText = "SELECT log_id,ticks,actor_id,actor_name,action,target,result,remote_ip FROM audit" +
            where + " ORDER BY ticks DESC,seq DESC LIMIT $size OFFSET $offset";
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$offset", (result.Page - 1L) * size);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            result.Items.Add(new AccessLogEntry
            {
                LogId = rows.GetString(0),
                Time = new DateTime(rows.GetInt64(1), DateTimeKind.Utc),
                ActorId = rows.GetString(2),
                ActorName = rows.GetString(3),
                Action = rows.GetString(4),
                Target = rows.GetString(5),
                Result = rows.GetString(6),
                RemoteIp = rows.GetString(7)
            });
        }
        return result;
    }
}

/// <summary>随 Web 宿主开启、关闭审计写连接，也处理启动中断和直接释放宿主的情况。</summary>
internal sealed class AuditWriter(ServerStore store, ILogger<AuditWriter> logger) : IHostedService, IDisposable
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        store.Audit.StartWriter(logger);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose() => store.Audit.StopWriter();
}
