namespace LanFileServer;

/// <summary>
/// Permission constants and normalization helpers for shared roots and authorized clients.
/// </summary>
public static class Permissions
{
    /// <summary>Allows clients to list and download shared files.</summary>
    public const string ReadOnly = "readonly";

    /// <summary>Allows clients to list, download, upload, rename, and delete shared files.</summary>
    public const string ReadWrite = "readwrite";

    /// <summary>Allows full local administrative access.</summary>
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
    /// <summary>Schema version for future configuration migrations.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Stable server/device identifier advertised to clients.</summary>
    public string ServerId { get; set; } = "";

    /// <summary>Human-readable server/device name shown in discovery and pairing.</summary>
    public string ServerName { get; set; } = "";

    /// <summary>新建临时分享时使用的默认取件标题，不改变已有分享或文件名。</summary>
    public string DefaultPickupTitle { get; set; } = TempShare.DefaultTitle;

    /// <summary>服务端更新渠道及最近一次检查结果。未启用时不进行自动联网检查。</summary>
    public VersionPreferences Updates { get; set; } = new();

    /// <summary>旧版明文管理员 token，仅用于自动迁移，写盘前会被清空。</summary>
    public string AdminToken { get; set; } = "";

    /// <summary>管理员 token 的 SHA-256 hash，用于固定时间认证。</summary>
    public string AdminTokenHash { get; set; } = "";

    /// <summary>由 Windows DPAPI 保护的管理员 token，供本机桌面管理器取回。</summary>
    public string ProtectedAdminToken { get; set; } = "";

    /// <summary>HTTP port used by the local backend.</summary>
    public int Port { get; set; } = 5000;

    /// <summary>HTTP/HTTPS and certificate settings used by LAN clients.</summary>
    public NetworkSecurityConfig NetworkSecurity { get; set; } = new();

    /// <summary>Configured folders exposed through file-management APIs.</summary>
    public List<SharedRoot> SharedRoots { get; set; } = new();

    /// <summary>Paired clients allowed to access configured shared roots.</summary>
    public List<AuthorizedClient> Clients { get; set; } = new();

    /// <summary>Temporary links created for short-lived file sharing.</summary>
    public List<TempShare> TempShares { get; set; } = new();

    /// <summary>仅用于兼容旧 JSON。首次成功导入 SQLite 后该列表保持为空。</summary>
    public List<AccessLogEntry> AccessLogs { get; set; } = new();
}

/// <summary>Network and certificate settings for HTTP, self-signed HTTPS, and future domain certificates.</summary>
public sealed class NetworkSecurityConfig
{
    /// <summary>部署模式：局域网、公网直连或反向代理。</summary>
    public string DeploymentMode { get; set; } = DeploymentModes.Lan;

    /// <summary>反向代理类型，仅在 reverseproxy 模式使用。</summary>
    public string ReverseProxyProvider { get; set; } = ReverseProxyProviders.Caddy;

    /// <summary>Whether the plain HTTP listener is enabled for admin pages and temporary share QR codes.</summary>
    public bool EnableHttp { get; set; } = true;

    /// <summary>Whether the HTTPS listener is enabled for paired app traffic.</summary>
    public bool EnableHttps { get; set; } = true;

    /// <summary>HTTPS port used by mobile apps when certificate pinning is enabled.</summary>
    public int HttpsPort { get; set; } = AppPaths.DefaultHttpsPort;

    /// <summary>Certificate mode: selfsigned for local generated certs, or pfx for future official certificates.</summary>
    public string HttpsMode { get; set; } = HttpsModes.SelfSigned;

    /// <summary>PFX certificate path used when HttpsMode is pfx.</summary>
    public string? PfxPath { get; set; }

    /// <summary>PFX password used when HttpsMode is pfx. Prefer filling this through a local secret store later.</summary>
    public string? PfxPassword { get; set; }

    /// <summary>由 Windows DPAPI 保护的 PFX 密码；不得通过管理 API 返回。</summary>
    public string? ProtectedPfxPassword { get; set; }

    /// <summary>Public HTTPS base URL, such as https://files.example.com, reserved for formal deployments.</summary>
    public string? PublicHttpsBaseUrl { get; set; }

    /// <summary>Public HTTP base URL, reserved for reverse proxy or intranet DNS deployments.</summary>
    public string? PublicHttpBaseUrl { get; set; }

    /// <summary>管理员页面访问范围：仅本机或受信任私有网络。</summary>
    public string AdminAccessMode { get; set; } = AdminAccessModes.LocalOnly;

    /// <summary>允许访问管理面的私有 CIDR，仅在 trustednetworks 模式使用。</summary>
    public List<string> TrustedAdminNetworks { get; set; } = new();

    /// <summary>允许发送转发头的代理 IP。默认仅信任本机代理。</summary>
    public List<string> TrustedProxyAddresses { get; set; } = new() { "127.0.0.1", "::1" };

    /// <summary>公网模式下额外允许的 HTTP Host 名称。</summary>
    public List<string> AllowedHosts { get; set; } = new();

    /// <summary>确有跨域前端时允许的 HTTPS Origin；原生 App 不需要配置。</summary>
    public List<string> AllowedCorsOrigins { get; set; } = new();

    /// <summary>是否要求所有非本机公网请求使用 HTTPS。</summary>
    public bool RequireHttpsForRemote { get; set; } = true;

    /// <summary>是否启用分接口请求限流。</summary>
    public bool EnableRateLimiting { get; set; } = true;

    /// <summary>新配对客户端凭据的有效天数。</summary>
    public int ClientTokenLifetimeDays { get; set; } = 180;

    /// <summary>单次上传请求允许的最大字节数。</summary>
    public long MaxUploadBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>Future endpoint mappings for sites that expose different API groups under different domains.</summary>
    public List<NetworkEndpointMapping> Endpoints { get; set; } = new();
}

/// <summary>服务支持的部署边界。</summary>
public static class DeploymentModes
{
    /// <summary>仅在局域网内提供发现和访问。</summary>
    public const string Lan = "lan";
    /// <summary>Kestrel 使用正式 PFX 证书直接监听公网 HTTPS。</summary>
    public const string PublicDirect = "publicdirect";
    /// <summary>公网 HTTPS 由本机反向代理终止，应用只监听回环地址。</summary>
    public const string ReverseProxy = "reverseproxy";

    /// <summary>规范化部署模式，未知值回退到局域网。</summary>
    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        PublicDirect => PublicDirect,
        ReverseProxy => ReverseProxy,
        _ => Lan
    };
}

/// <summary>可生成配置模板的反向代理类型。</summary>
public static class ReverseProxyProviders
{
    /// <summary>Caddy 自动 HTTPS 代理。</summary>
    public const string Caddy = "caddy";
    /// <summary>Windows IIS 与 ARR 代理。</summary>
    public const string Iis = "iis";
    /// <summary>Nginx 代理。</summary>
    public const string Nginx = "nginx";
    /// <summary>由管理员自行维护的其他代理。</summary>
    public const string Custom = "custom";

    /// <summary>规范化代理类型，未知值回退到 Caddy。</summary>
    public static string Normalize(string? provider) => provider?.Trim().ToLowerInvariant() switch
    {
        Iis => Iis,
        Nginx => Nginx,
        Custom => Custom,
        _ => Caddy
    };
}

/// <summary>管理员控制面的可访问范围。</summary>
public static class AdminAccessModes
{
    /// <summary>只允许操作系统本机访问管理控制面。</summary>
    public const string LocalOnly = "localonly";
    /// <summary>允许本机和管理员明确填写的私有 CIDR。</summary>
    public const string TrustedNetworks = "trustednetworks";

    /// <summary>规范化管理面访问模式，未知值回退到仅本机。</summary>
    public static string Normalize(string? mode) =>
        string.Equals(mode?.Trim(), TrustedNetworks, StringComparison.OrdinalIgnoreCase)
            ? TrustedNetworks
            : LocalOnly;
}

/// <summary>Supported HTTPS certificate modes.</summary>
public static class HttpsModes
{
    /// <summary>Do not configure an HTTPS listener.</summary>
    public const string Disabled = "disabled";

    /// <summary>Use a Windows-generated self-signed certificate and app-side fingerprint pinning.</summary>
    public const string SelfSigned = "selfsigned";

    /// <summary>Use a configured PFX certificate, usually issued for a real domain.</summary>
    public const string Pfx = "pfx";

    /// <summary>Normalizes a raw HTTPS mode string.</summary>
    public static string Normalize(string? mode)
    {
        return mode?.Trim().ToLowerInvariant() switch
        {
            Disabled => Disabled,
            Pfx => Pfx,
            _ => SelfSigned
        };
    }
}

/// <summary>Future domain mapping for API groups or deployment sites.</summary>
public sealed class NetworkEndpointMapping
{
    /// <summary>Purpose of this endpoint, such as app, admin, temp-share, api, or reverse-proxy.</summary>
    public string Purpose { get; set; } = "";

    /// <summary>Base URL exposed to clients for this purpose.</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Certificate fingerprint or certificate name expected for this mapping.</summary>
    public string? CertificateFingerprint { get; set; }

    /// <summary>Free-form note for future maintainers.</summary>
    public string? Note { get; set; }
}

/// <summary>A configured physical folder that can be exposed to authorized clients.</summary>
public sealed class SharedRoot
{
    /// <summary>Stable identifier used by API requests.</summary>
    public string Id { get; set; } = "";

    /// <summary>Display name shown in the admin UI and clients.</summary>
    public string Name { get; set; } = "";

    /// <summary>Absolute Windows folder path backing this shared root.</summary>
    public string PhysicalPath { get; set; } = "";

    /// <summary>Permission granted for this root.</summary>
    public string Permission { get; set; } = Permissions.ReadWrite;

    /// <summary>UTC time when this root was added.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A paired client device with its stored token hash and permission level.</summary>
public sealed class AuthorizedClient
{
    /// <summary>本地账号绑定；同一账号的设备共用角色，但各自独立配对。</summary>
    public string Account { get; set; } = "";
    /// <summary>同账号共用的访问角色。</summary>
    public string Role { get; set; } = "custom";

    /// <summary>Stable client/device identifier.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>Human-readable client/device name.</summary>
    public string ClientName { get; set; } = "";

    /// <summary>SHA-256 hash of the client's bearer token.</summary>
    public string TokenHash { get; set; } = "";

    /// <summary>Permission granted to the client.</summary>
    public string Permission { get; set; } = Permissions.ReadOnly;

    /// <summary>逐项授权，旧配置不自动开放删除、覆盖和改名。</summary>
    public FileRights Rights { get; set; } = new();

    /// <summary>Whether this client can currently authenticate.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>为 true 时，客户端只能访问 RootPermissions 中明确列出的共享目录。</summary>
    public bool RestrictToAssignedRoots { get; set; }

    /// <summary>客户端对各共享目录的独立权限；客户端总权限和目录全局权限仍作为上限。</summary>
    public List<ClientRootPermission> RootPermissions { get; set; } = new();

    /// <summary>UTC time when the client was paired.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time when the client last authenticated successfully.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>当前 bearer token 的到期时间；到期后必须重新配对或由管理员延期。</summary>
    public DateTime TokenExpiresAt { get; set; } = DateTime.UtcNow.AddDays(180);

    /// <summary>当前 token 最后签发或轮换的时间。</summary>
    public DateTime TokenRotatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>一个客户端对一个共享目录的独立授权。</summary>
public sealed class ClientRootPermission
{
    /// <summary>共享目录 ID。</summary>
    public string RootId { get; set; } = "";

    /// <summary>授予该目录的权限，只支持 readonly 或 readwrite。</summary>
    public string Permission { get; set; } = Permissions.ReadOnly;
}

/// <summary>A short-lived pairing ticket shown as a QR/pairing code on the server side.</summary>
public sealed class PairTicket
{
    /// <summary>Stable pairing ticket identifier.</summary>
    public string TicketId { get; set; } = "";

    [System.Text.Json.Serialization.JsonIgnore]
    internal ManualPairing? Manual { get; set; }

    /// <summary>Short code encoded in the pairing QR code.</summary>
    public string PairCode { get; set; } = "";

    /// <summary>UTC time when the ticket was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time when the ticket expires.</summary>
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(2);

    /// <summary>Pairing request that claimed this ticket, if any.</summary>
    public string? ClaimedRequestId { get; set; }

    /// <summary>Client id that claimed this ticket, if any.</summary>
    public string? ClaimedClientId { get; set; }

    /// <summary>UTC time when the ticket was first claimed.</summary>
    public DateTime? ClaimedAt { get; set; }
}

/// <summary>A client request waiting for the server user to approve or deny pairing.</summary>
public sealed class PendingPairRequest
{
    /// <summary>Stable request identifier used by approve/deny APIs.</summary>
    public string RequestId { get; set; } = "";

    /// <summary>Pairing ticket identifier that produced this request.</summary>
    public string TicketId { get; set; } = "";

    /// <summary>Pairing code submitted by the client.</summary>
    public string PairCode { get; set; } = "";

    /// <summary>Stable client/device identifier supplied by the client.</summary>
    public string ClientId { get; set; } = "";

    /// <summary>Human-readable client/device name supplied by the client.</summary>
    public string ClientName { get; set; } = "";

    /// <summary>Current approval lifecycle status.</summary>
    public string Status { get; set; } = PairStatuses.Pending;

    /// <summary>Permission selected by the administrator.</summary>
    public string Permission { get; set; } = Permissions.ReadOnly;

    /// <summary>UTC time when the request was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time when the request expires.</summary>
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(2);

    /// <summary>Plain token issued only in the approval response.</summary>
    public string? IssuedToken { get; set; }

    /// <summary>批准后明文 token 最晚可领取到此时间，之后仅保留 hash。</summary>
    public DateTime? TokenDeliveryExpiresAt { get; set; }

    /// <summary>签发给客户端的长期 token 到期时间。</summary>
    public DateTime? ClientTokenExpiresAt { get; set; }
}

/// <summary>String constants for the lifecycle of a pairing request.</summary>
public static class PairStatuses
{
    /// <summary>The request is waiting for administrator approval.</summary>
    public const string Pending = "pending";

    /// <summary>The request has been approved and a token was issued.</summary>
    public const string Approved = "approved";

    /// <summary>The request was denied by the administrator.</summary>
    public const string Denied = "denied";

    /// <summary>The request expired before approval.</summary>
    public const string Expired = "expired";
}

/// <summary>A temporary share link that can expose selected files or folders until expiry or revocation.</summary>
public sealed class TempShare
{
    internal const string DefaultTitle = "文件取件";
    internal const int TitleMaxLength = 80;

    /// <summary>Stable temporary-share identifier used in URLs.</summary>
    public string Id { get; set; } = "";

    /// <summary>Display name shown on the temporary-share page.</summary>
    public string Name { get; set; } = "";

    /// <summary>Secret URL key required to access this share.</summary>
    public string Key { get; set; } = "";

    /// <summary>Files or folders exposed by this temporary share.</summary>
    public List<FileSelection> Items { get; set; } = new();

    /// <summary>Identifier of the administrator or client that created the share.</summary>
    public string CreatorId { get; set; } = "";

    /// <summary>Display name of the administrator or client that created the share.</summary>
    public string CreatorName { get; set; } = "";

    /// <summary>UTC time when the share was created.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>UTC time when the share expires.</summary>
    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(30);

    /// <summary>Number of successful download operations.</summary>
    public int DownloadCount { get; set; }

    /// <summary>Maximum number of successful download operations allowed before the link stops working.</summary>
    public int MaxDownloads { get; set; } = 3;

    /// <summary>Whether the share has been manually revoked.</summary>
    public bool Revoked { get; set; }
}

/// <summary>A selected file or folder inside a shared root, or a direct physical path for context-menu sharing.</summary>
public sealed class FileSelection
{
    /// <summary>文件列表返回的版本标识，删除和重命名时必填。</summary>
    public string? Etag { get; set; }

    /// <summary>Shared-root id, or direct for Explorer context-menu shares.</summary>
    public string RootId { get; set; } = "";

    /// <summary>Relative virtual path under a shared root, or display path for direct shares.</summary>
    public string Path { get; set; } = "";

    /// <summary>Absolute physical path used only for direct Explorer context-menu shares.</summary>
    public string? PhysicalPath { get; set; }

    /// <summary>新分享授权时的项目类型；旧记录为 null。不允许文件被替换成目录后扩大分享范围。</summary>
    public bool? DirectoryAtCreation { get; set; }
}

/// <summary>A compact audit entry for file access, pairing, and administrative changes.</summary>
public sealed class AccessLogEntry
{
    /// <summary>Stable log identifier used by search filters.</summary>
    public string LogId { get; set; } = "";

    /// <summary>UTC time when the event occurred.</summary>
    public DateTime Time { get; set; } = DateTime.UtcNow;

    /// <summary>Actor identifier, such as admin or a client id.</summary>
    public string ActorId { get; set; } = "";

    /// <summary>Human-readable actor name.</summary>
    public string ActorName { get; set; } = "";

    /// <summary>Action name recorded for the event.</summary>
    public string Action { get; set; } = "";

    /// <summary>Target file, path, client, or share affected by the event.</summary>
    public string Target { get; set; } = "";

    /// <summary>Operation result, usually success or failure text.</summary>
    public string Result { get; set; } = "";

    /// <summary>Remote IP address observed for the request.</summary>
    public string RemoteIp { get; set; } = "";
}

/// <summary>Authentication result attached to an incoming HTTP request.</summary>
public sealed class AuthContext
{
    /// <summary>Whether the request supplied a valid token.</summary>
    public bool IsAuthenticated { get; init; }

    /// <summary>Whether the authenticated token is the administrator token.</summary>
    public bool IsAdmin { get; init; }

    /// <summary>Actor identifier attached to the request.</summary>
    public string ActorId { get; init; } = "";

    /// <summary>Human-readable actor name attached to the request.</summary>
    public string ActorName { get; init; } = "";

    /// <summary>Normalized permission granted to the actor.</summary>
    public string Permission { get; init; } = Permissions.ReadOnly;

    /// <summary>Authorized client record when the actor is a paired client.</summary>
    public AuthorizedClient? Client { get; init; }
}

/// <summary>Metadata returned to clients when listing a shared directory.</summary>
public sealed class FileItem
{
    /// <summary>Shared-root id containing the item.</summary>
    public string RootId { get; set; } = "";

    /// <summary>File or folder name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Virtual slash-based path used by file APIs.</summary>
    public string Path { get; set; } = "";

    /// <summary>Item type, either file or folder.</summary>
    public string Type { get; set; } = "";

    /// <summary>File size in bytes, or zero for folders.</summary>
    public long Size { get; set; }

    /// <summary>Last modified time as Unix milliseconds.</summary>
    public long ModifiedTime { get; set; }

    /// <summary>Lightweight change token derived from size and modification time.</summary>
    public string Etag { get; set; } = "";

    /// <summary>客户端操作和目录上限的交集。</summary>
    public FileRights Rights { get; set; } = new();

    /// <summary>Effective permission configured for the containing shared root.</summary>
    public string Permission { get; set; } = Permissions.ReadOnly;
}

/// <summary>Request body for updating the advertised server/device name.</summary>
public sealed class DeviceUpdateRequest
{
    /// <summary>省略表示保留现有标题，空白表示恢复内置默认值。</summary>
    public string? DefaultPickupTitle { get; set; }

    /// <summary>New advertised server/device name.</summary>
    public string? ServerName { get; set; }
}

/// <summary>Request body for changing HTTP/HTTPS ports and certificate settings.</summary>
public sealed class NetworkSecurityUpdateRequest
{
    /// <summary>新的部署模式。</summary>
    public string? DeploymentMode { get; set; }

    /// <summary>新的反向代理类型。</summary>
    public string? ReverseProxyProvider { get; set; }

    /// <summary>Whether to keep HTTP enabled for admin pages and temporary shares.</summary>
    public bool? EnableHttp { get; set; }

    /// <summary>Whether to enable the HTTPS listener.</summary>
    public bool? EnableHttps { get; set; }

    /// <summary>Replacement HTTPS port. Restart is required after changing it.</summary>
    public int? HttpsPort { get; set; }

    /// <summary>Replacement HTTPS mode: selfsigned, pfx, or disabled.</summary>
    public string? HttpsMode { get; set; }

    /// <summary>PFX certificate path for formal certificate deployments.</summary>
    public string? PfxPath { get; set; }

    /// <summary>PFX certificate password for formal certificate deployments.</summary>
    public string? PfxPassword { get; set; }

    /// <summary>Public HTTPS base URL reserved for domain or reverse-proxy deployments.</summary>
    public string? PublicHttpsBaseUrl { get; set; }

    /// <summary>Public HTTP base URL reserved for domain or reverse-proxy deployments.</summary>
    public string? PublicHttpBaseUrl { get; set; }

    /// <summary>新的管理面访问范围。</summary>
    public string? AdminAccessMode { get; set; }

    /// <summary>替换管理员私有 CIDR 白名单。</summary>
    public List<string>? TrustedAdminNetworks { get; set; }

    /// <summary>替换可信代理 IP 白名单。</summary>
    public List<string>? TrustedProxyAddresses { get; set; }

    /// <summary>替换额外允许的 Host。</summary>
    public List<string>? AllowedHosts { get; set; }

    /// <summary>替换允许的跨域 HTTPS Origin。</summary>
    public List<string>? AllowedCorsOrigins { get; set; }

    /// <summary>是否强制远程请求使用 HTTPS。</summary>
    public bool? RequireHttpsForRemote { get; set; }

    /// <summary>是否启用请求限流。</summary>
    public bool? EnableRateLimiting { get; set; }

    /// <summary>新配对客户端 token 的有效天数。</summary>
    public int? ClientTokenLifetimeDays { get; set; }

    /// <summary>单次上传请求的最大字节数。</summary>
    public long? MaxUploadBytes { get; set; }

    /// <summary>Optional replacement endpoint mappings.</summary>
    public List<NetworkEndpointMapping>? Endpoints { get; set; }
}

/// <summary>Request body for adding a shared root from the admin UI.</summary>
public sealed class AddRootRequest
{
    /// <summary>Display name for the shared folder.</summary>
    public string? Name { get; set; }

    /// <summary>Absolute physical folder path to share.</summary>
    public string? Path { get; set; }

    /// <summary>Requested permission for the shared folder.</summary>
    public string? Permission { get; set; }
}

/// <summary>Request body for editing an existing shared root.</summary>
public sealed class UpdateRootRequest
{
    /// <summary>Replacement display name for the shared folder.</summary>
    public string? Name { get; set; }

    /// <summary>Replacement absolute physical folder path.</summary>
    public string? Path { get; set; }

    /// <summary>Replacement permission for the shared folder.</summary>
    public string? Permission { get; set; }
}

/// <summary>Request body for batch file operations such as delete and download as zip.</summary>
public sealed class BatchFileRequest
{
    /// <summary>Selected files or folders to process.</summary>
    public List<FileSelection> Items { get; set; } = new();
}

/// <summary>Request body for renaming one file or folder inside a shared root.</summary>
public sealed class FileRenameRequest
{
    /// <summary>文件列表返回的版本标识，删除和重命名时必填。</summary>
    public string? Etag { get; set; }

    /// <summary>Shared-root id containing the source item.</summary>
    public string? RootId { get; set; }

    /// <summary>Current virtual path under the shared root.</summary>
    public string? Path { get; set; }

    /// <summary>Replacement file or folder name without directory separators.</summary>
    public string? NewName { get; set; }
}

/// <summary>Request body submitted by a client that is trying to pair with the server.</summary>
public sealed class PairRequest
{
    /// <summary>Pairing code decoded from the server QR code.</summary>
    public string? PairCode { get; set; }

    /// <summary>Stable client/device identifier.</summary>
    public string? ClientId { get; set; }

    /// <summary>Human-readable client/device name.</summary>
    public string? ClientName { get; set; }
}

/// <summary>Request body used by the admin UI when approving a pending pairing request.</summary>
public sealed class PairDecisionRequest
{
    /// <summary>Permission to grant when approving the request.</summary>
    public string? Permission { get; set; }
}

/// <summary>Request body for updating a paired client's permission or enabled state.</summary>
public sealed class ClientPermissionRequest
{
    /// <summary>可选的设备归属账号。</summary>
    public string? Account { get; set; }
    /// <summary>指定账号的角色上限。</summary>
    public string? Role { get; set; }

    /// <summary>省略时保留已有的操作授权。</summary>
    public FileRights? Rights { get; set; }

    /// <summary>Replacement permission for the client.</summary>
    public string? Permission { get; set; }

    /// <summary>Whether the client should be enabled or disabled.</summary>
    public bool? Enabled { get; set; }

    /// <summary>是否只允许访问 RootPermissions 中明确列出的共享目录。</summary>
    public bool? RestrictToAssignedRoots { get; set; }

    /// <summary>替换客户端现有的逐目录授权列表。</summary>
    public List<ClientRootPermission>? RootPermissions { get; set; }

    /// <summary>为 true 时按当前安全策略延长现有 token，不改变 token 本身。</summary>
    public bool? ExtendTokenLifetime { get; set; }
}

/// <summary>Request body for creating a temporary share from selected shared-root items.</summary>
public sealed class TempShareCreateRequest
{
    /// <summary>Display name for the temporary share.</summary>
    public string? Name { get; set; }

    /// <summary>Link lifetime in minutes.</summary>
    public int? TtlMinutes { get; set; }

    /// <summary>Maximum successful download operations before the link expires by use count.</summary>
    public int? MaxDownloads { get; set; }

    /// <summary>Selected shared-root files or folders to expose.</summary>
    public List<FileSelection> Items { get; set; } = new();
}

/// <summary>Request body for creating a temporary share from an arbitrary Explorer right-click path.</summary>
public sealed class TempSharePathRequest
{
    /// <summary>Single absolute path from Explorer context-menu invocation.</summary>
    public string? Path { get; set; }

    /// <summary>Multiple absolute paths from a batched Explorer context-menu invocation.</summary>
    public List<string> Paths { get; set; } = new();

    /// <summary>Display name for the temporary share.</summary>
    public string? Name { get; set; }

    /// <summary>Link lifetime in minutes.</summary>
    public int? TtlMinutes { get; set; }

    /// <summary>Maximum successful download operations before the link expires by use count.</summary>
    public int? MaxDownloads { get; set; }
}

/// <summary>Generic paged result used by admin list APIs.</summary>
public sealed class PagedResult<T>
{
    /// <summary>Items on the current page.</summary>
    public List<T> Items { get; set; } = new();

    /// <summary>Current one-based page number.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Maximum number of items returned per page.</summary>
    public int PageSize { get; set; } = 20;

    /// <summary>Total number of items matching the query.</summary>
    public int Total { get; set; }

    /// <summary>Total number of available pages.</summary>
    public int TotalPages { get; set; }
}
