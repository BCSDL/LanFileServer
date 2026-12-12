using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace LanFileServer;

/// <summary>按配对身份保存传输摘要；不保存令牌、绝对路径及每个分块的数据。</summary>
internal sealed class TransferHistory(string path)
{
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 1 }.ToString());
        db.Open();
        return db;
    }

    internal List<(string Owner, TransferMonitor.Activity Value)> Load()
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS tasks(owner TEXT, kind TEXT, id TEXT, payload TEXT NOT NULL, PRIMARY KEY(owner,kind,id))";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "SELECT owner,payload FROM tasks";
        using var rows = cmd.ExecuteReader();
        List<(string, TransferMonitor.Activity)> result = [];
        while (rows.Read())
        {
            if (JsonSerializer.Deserialize<TransferMonitor.Activity>(rows.GetString(1)) is { } value)
            {
                result.Add((rows.GetString(0), value));
            }
        }
        return result;
    }

    internal void Save(string owner, TransferMonitor.Activity value, bool remove = false)
    {
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = remove ? "DELETE FROM tasks WHERE owner=$o AND kind=$k AND id=$i" :
            "INSERT OR REPLACE INTO tasks VALUES($o,$k,$i,$v)";
        cmd.Parameters.AddWithValue("$o", owner);
        cmd.Parameters.AddWithValue("$k", value.Kind);
        cmd.Parameters.AddWithValue("$i", value.Id.ToString("D"));
        if (!remove)
        {
            cmd.Parameters.AddWithValue("$v", JsonSerializer.Serialize(value));
        }

        cmd.ExecuteNonQuery();
    }
}
