namespace LanFileServer;

/// <summary>客户端可执行的文件操作。写入操作还必须通过共享目录和设备写权限判断。</summary>
public sealed record FileRights(bool Preview = true, bool Download = true, bool Upload = true,
    bool CreateFolder = true, bool Delete = false, bool RenameFile = false, bool RenameFolder = false,
    bool Overwrite = false, bool RequireApproval = false, bool ProtectScreen = false, string Watermark = "");

/// <summary>
/// 统一计算管理员和客户端对共享目录的有效权限，并过滤客户端可见的实时事件。
/// </summary>
public static class AccessPolicy
{
    private static readonly FileRights Full = new(true, true, true, true, true, true, true, true);
    private static readonly FileRights None = new(false, false, false, false);

    /// <summary>统一计算普通文件、预览、批量下载及各类写入的有效权限。</summary>
    public static FileRights Effective(AuthContext auth, SharedRoot root)
    {
        if (!CanRead(auth, root))
        {
            return None;
        }
        if (auth.IsAdmin)
        {
            return Full;
        }
        var rights = auth.Client?.Rights ?? None;
        if (auth.Client is not { } client)
        {
            return None;
        }
        bool strict = client.Role == "restricted";
        bool protectedView = strict || rights.ProtectScreen;
        var effective = CanWrite(auth, root) ? rights : None with { Preview = rights.Preview, Download = rights.Download };
        return effective with
        {
            Preview = effective.Preview && !strict,
            RequireApproval = strict || rights.RequireApproval,
            ProtectScreen = protectedView,
            Watermark = protectedView ? (client.Account.Length > 0 ? client.Account : client.ClientName) : ""
        };
    }

    /// <summary>返回对指定共享目录的有效权限；null 表示完全不可见。</summary>
    public static string? EffectiveRootPermission(AuthContext auth, SharedRoot root)
    {
        if (!auth.IsAuthenticated)
        {
            return null;
        }

        if (auth.IsAdmin)
        {
            return Permissions.Admin;
        }

        var client = auth.Client;
        if (client == null)
        {
            return null;
        }

        ClientRootPermission? rootGrant = null;
        if (client.RestrictToAssignedRoots)
        {
            rootGrant = client.RootPermissions.FirstOrDefault(permission =>
                string.Equals(permission.RootId, root.Id, StringComparison.OrdinalIgnoreCase));
            if (rootGrant == null)
            {
                return null;
            }
        }

        if (client.Role is not ("custom" or "reader" or "restricted"))
        {
            return null;
        }
        bool canWrite = client.Role == "custom" && Permissions.CanWrite(auth.Permission) &&
            Permissions.CanWrite(root.Permission) &&
            (rootGrant == null || Permissions.CanWrite(rootGrant.Permission));
        return canWrite ? Permissions.ReadWrite : Permissions.ReadOnly;
    }

    /// <summary>判断请求身份能否读取指定共享目录。</summary>
    public static bool CanRead(AuthContext auth, SharedRoot root)
    {
        return EffectiveRootPermission(auth, root) != null;
    }

    /// <summary>判断请求身份能否修改指定共享目录中的文件。</summary>
    public static bool CanWrite(AuthContext auth, SharedRoot root)
    {
        return EffectiveRootPermission(auth, root) is string permission && Permissions.CanWrite(permission);
    }

    /// <summary>判断一个实时事件是否允许发送给当前身份。</summary>
    public static bool CanReceiveServerEvent(AuthContext auth, ServerEvent serverEvent)
    {
        if (auth.IsAdmin)
        {
            return true;
        }

        if (string.Equals(serverEvent.Type, "clients.changed", StringComparison.OrdinalIgnoreCase))
        {
            string clientId = EventValue(serverEvent, "clientId");
            return auth.Client != null && string.Equals(clientId, auth.Client.ClientId, StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(serverEvent.Type, "roots.changed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(serverEvent.Type, "files.changed", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(serverEvent.Type, "roots.changed", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(EventValue(serverEvent, "action"), "removed", StringComparison.OrdinalIgnoreCase))
            {
                return auth.IsAuthenticated;
            }

            if (auth.Client == null)
            {
                return false;
            }

            if (!auth.Client.RestrictToAssignedRoots)
            {
                return auth.IsAuthenticated;
            }

            string rootId = EventValue(serverEvent, "rootId");
            return auth.Client.RootPermissions.Any(permission =>
                string.Equals(permission.RootId, rootId, StringComparison.OrdinalIgnoreCase));
        }

        return auth.IsAuthenticated &&
            serverEvent.Type is not "pair.requested" and
            not "pair.status" and
            not "temp-shares.changed";
    }

    private static string EventValue(ServerEvent serverEvent, string key)
    {
        return serverEvent.Data.TryGetValue(key, out object? value)
            ? Convert.ToString(value) ?? ""
            : "";
    }
}
