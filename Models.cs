namespace LanFileServer;

/// <summary>
/// Permission constants and normalization helpers for shared roots and authorized clients.
/// </summary>
public static class Permissions
{
    public const string ReadOnly = "readonly";
    public const string ReadWrite = "readwrite";
    public const string Admin = "admin";

    /// <summary>Returns true when the permission grants read access.</summary>
    public static bool CanRead(string permission)
    {
        return permission is ReadOnly or ReadWrite or Admin;
    }

    /// <summary>Returns true when the permission grants write access.</summary>
    public static bool CanWrite(string permission)
    {
        return permission is ReadWrite or Admin;
    }

    /// <summary>Normalizes a raw permission string into one of the supported permission constants.</summary>
    public static string Normalize(string? permission)
    {
        return permission?.Trim().ToLowerInvariant() switch
        {
            ReadWrite => ReadWrite,
            Admin => Admin,
            _ => ReadOnly
        };
    }
}

/// <summary>Root JSON configuration persisted for the local service.</summary>
public sealed class ServerConfig
{
    public int Version { get; set; } = 1;
    public string ServerId { get; set; } = "";
    public string ServerName { get; set; } = "";
    public string AdminToken { get; set; } = "";
    public int Port { get; set; } = 5000;
    public List<SharedRoot> SharedRoots { get; set; } = new();
    public List<AuthorizedClient> Clients { get; set; } = new();
    public List<TempShare> TempShares { get; set; } = new();
    public List<AccessLogEntry> AccessLogs { get; set; } = new();
}

/// <summary>A configured physical folder that can be exposed to authorized clients.</summary>
public sealed class SharedRoot
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string PhysicalPath { get; set; } = "";
    public string Permission { get; set; } = Permissions.ReadWrite;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A paired client device with its stored token hash and permission level.</summary>
public sealed class AuthorizedClient
{
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public string Permission { get; set; } = Permissions.ReadOnly;
    public bool Enabled { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastSeenAt { get; set; }
}

/// <summary>A short-lived pairing ticket shown as a QR/pairing code on the server side.</summary>
public sealed class PairTicket
{
    public string TicketId { get; set; } = "";
    public string PairCode { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(2);
}

/// <summary>A client request waiting for the server user to approve or deny pairing.</summary>
public sealed class PendingPairRequest
{
    public string RequestId { get; set; } = "";
    public string TicketId { get; set; } = "";
    public string PairCode { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientName { get; set; } = "";
    public string Status { get; set; } = PairStatuses.Pending;
    public string Permission { get; set; } = Permissions.ReadOnly;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(2);
    public string? IssuedToken { get; set; }
}

/// <summary>String constants for the lifecycle of a pairing request.</summary>
public static class PairStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Denied = "denied";
    public const string Expired = "expired";
}

/// <summary>A temporary share link that can expose selected files or folders until expiry or revocation.</summary>
public sealed class TempShare
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
    public List<FileSelection> Items { get; set; } = new();
    public string CreatorId { get; set; } = "";
    public string CreatorName { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(30);
    public int DownloadCount { get; set; }
    public bool Revoked { get; set; }
}

/// <summary>A selected file or folder inside a shared root, or a direct physical path for context-menu sharing.</summary>
public sealed class FileSelection
{
    public string RootId { get; set; } = "";
    public string Path { get; set; } = "";
    public string? PhysicalPath { get; set; }
}

/// <summary>A compact audit entry for file access, pairing, and administrative changes.</summary>
public sealed class AccessLogEntry
{
    public string LogId { get; set; } = "";
    public DateTime Time { get; set; } = DateTime.UtcNow;
    public string ActorId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
    public string Result { get; set; } = "";
    public string RemoteIp { get; set; } = "";
}

/// <summary>Authentication result attached to an incoming HTTP request.</summary>
public sealed class AuthContext
{
    public bool IsAuthenticated { get; init; }
    public bool IsAdmin { get; init; }
    public string ActorId { get; init; } = "";
    public string ActorName { get; init; } = "";
    public string Permission { get; init; } = Permissions.ReadOnly;
    public AuthorizedClient? Client { get; init; }
}

/// <summary>Metadata returned to clients when listing a shared directory.</summary>
public sealed class FileItem
{
    public string RootId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string Type { get; set; } = "";
    public long Size { get; set; }
    public long ModifiedTime { get; set; }
    public string Etag { get; set; } = "";
}

/// <summary>Request body for updating the advertised server/device name.</summary>
public sealed class DeviceUpdateRequest
{
    public string? ServerName { get; set; }
}

/// <summary>Request body for adding a shared root from the admin UI.</summary>
public sealed class AddRootRequest
{
    public string? Name { get; set; }
    public string? Path { get; set; }
    public string? Permission { get; set; }
}

/// <summary>Request body for editing an existing shared root.</summary>
public sealed class UpdateRootRequest
{
    public string? Name { get; set; }
    public string? Path { get; set; }
    public string? Permission { get; set; }
}

/// <summary>Request body for batch file operations such as delete and download as zip.</summary>
public sealed class BatchFileRequest
{
    public List<FileSelection> Items { get; set; } = new();
}

/// <summary>Request body submitted by a client that is trying to pair with the server.</summary>
public sealed class PairRequest
{
    public string? PairCode { get; set; }
    public string? ClientId { get; set; }
    public string? ClientName { get; set; }
}

/// <summary>Request body used by the admin UI when approving a pending pairing request.</summary>
public sealed class PairDecisionRequest
{
    public string? Permission { get; set; }
}

/// <summary>Request body for updating a paired client's permission or enabled state.</summary>
public sealed class ClientPermissionRequest
{
    public string? Permission { get; set; }
    public bool? Enabled { get; set; }
}

/// <summary>Request body for creating a temporary share from selected shared-root items.</summary>
public sealed class TempShareCreateRequest
{
    public string? Name { get; set; }
    public int? TtlMinutes { get; set; }
    public List<FileSelection> Items { get; set; } = new();
}

/// <summary>Request body for creating a temporary share from an arbitrary Explorer right-click path.</summary>
public sealed class TempSharePathRequest
{
    public string? Path { get; set; }
    public List<string> Paths { get; set; } = new();
    public string? Name { get; set; }
    public int? TtlMinutes { get; set; }
}

/// <summary>Generic paged result used by admin list APIs.</summary>
public sealed class PagedResult<T>
{
    public List<T> Items { get; set; } = new();
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 20;
    public int Total { get; set; }
    public int TotalPages { get; set; }
}
