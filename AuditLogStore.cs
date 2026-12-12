using Microsoft.Data.Sqlite;

namespace LanFileServer;

/// <summary>独立保存最近 2000 条访问记录。短连接避免服务停止后仍占用数据库文件。</summary>
internal sealed class AuditLogStore
{
    private const int Capacity = 2000;
    private readonly string _connectionString;
    private readonly Lazy<bool> _initialized;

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
            audit.Append([new AccessLogEntry { LogId = "check" }]);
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

    /// <summary>单条写入和旧 JSON 迁移使用同一事务；重复导入同一份旧配置不会产生重复记录。</summary>
    internal void Append(IEnumerable<AccessLogEntry> entries)
    {
        _ = _initialized.Value;
        using var db = new SqliteConnection(_connectionString);
        db.Open();
        using var transaction = db.BeginTransaction();
        using var insert = db.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO audit(log_id, ticks, actor_id, actor_name, action, target, result, remote_ip)
            VALUES ($log, $ticks, $actor, $name, $action, $target, $result, $ip)
            ON CONFLICT(log_id, ticks, actor_id, action, target) DO NOTHING;
            """;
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
