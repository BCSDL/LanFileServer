using System.Text.Json;
using System.Net;

namespace LanFileServer;

/// <summary>
/// Thread-safe store for device configuration, client authorization, pairing state, temp shares, and access logs.
/// </summary>
public sealed partial class ServerStore
{
    private const int DefaultTempShareTtlMinutes = 10;

    internal DownloadApprovals Approvals { get; } = new();
    private readonly object _sync = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true
    };
    private readonly List<PairTicket> _pairTickets = new();
    private readonly List<PendingPairRequest> _pairRequests = new();
    private readonly Dictionary<Guid, (string Client, string? Root, HttpContext Context)> _activeReads = new();

    // 在鉴权前登记进行中的原件读取；批量请求可能跨目录，变更任一目录时保守中断。
    internal Guid RegisterRead(HttpContext context, string? rootId)
    {
        lock (_sync)
        {
            var auth = Authenticate(context.Request);
            if (auth.Client == null)
            {
                return Guid.Empty;
            }
            var id = Guid.NewGuid();
            _activeReads[id] = (auth.ActorId, string.IsNullOrWhiteSpace(rootId) ? null : rootId.Trim(), context);
            return id;
        }
    }

    internal void FinishRead(Guid id)
    {
        lock (_sync)
        {
            _activeReads.Remove(id);
        }
    }

    private void InterruptReads(string? clientId = null, string? rootId = null)
    {
        Approvals.Revoke(clientId, rootId);
        foreach (var read in _activeReads.Values.ToArray())
        {
            if ((clientId == null || read.Client.Equals(clientId, StringComparison.OrdinalIgnoreCase)) &&
                (rootId == null || read.Root == null || read.Root.Equals(rootId, StringComparison.OrdinalIgnoreCase)))
            {
                read.Context.Abort();
            }
        }
    }

    private ServerConfig _config;

    /// <summary>Loads existing configuration or creates a new local server configuration.</summary>
    public ServerStore(string contentRootPath)
    {
        ConfigPath = AppPaths.ConfigPath;
        Audit = new AuditLogStore(ConfigPath);
        Transfers = new TransferMonitor(Path.Combine(Path.GetDirectoryName(ConfigPath)!, "transfer-history.db"));
        _config = LoadOrCreateConfig();
    }

    /// <summary>The JSON configuration path currently used by the service.</summary>
    public string ConfigPath { get; }

    internal AuditLogStore Audit { get; }
    internal TransferMonitor Transfers { get; }
    internal GuestPickup GuestPickup { get; } = new();

    /// <summary>返回配置深拷贝。访问记录单独从 Audit 查询，不再随配置复制。</summary>
    public ServerConfig Snapshot()
    {
        lock (_sync)
        {
            return JsonSerializer.Deserialize<ServerConfig>(
                JsonSerializer.Serialize(_config, _jsonOptions),
                _jsonOptions) ?? new ServerConfig();
        }
    }

    // 广播和目录监听每隔几秒运行一次，避免为此复制所有日志和客户端记录。
    internal ServerConfig DeviceSnapshot()
    {
        lock (_sync)
        {
            return new ServerConfig
            {
                Version = _config.Version,
                ServerId = _config.ServerId,
                ServerName = _config.ServerName,
                Port = _config.Port,
                NetworkSecurity = NetworkSecuritySnapshot()
            };
        }
    }

    internal SharedRoot[] RootSnapshot()
    {
        lock (_sync)
        {
            return _config.SharedRoots.Select(root => new SharedRoot
            {
                Id = root.Id,
                PhysicalPath = root.PhysicalPath,
                Permission = root.Permission,
                Name = root.Name,
                CreatedAt = root.CreatedAt
            }).ToArray();
        }
    }

    internal HttpsCertificateInfo? ListenerCertificate { get; set; }

    /// <summary>返回仅包含网络安全设置的深拷贝，供逐请求安全中间件低成本读取。</summary>
    public NetworkSecurityConfig NetworkSecuritySnapshot()
    {
        lock (_sync)
        {
            return JsonSerializer.Deserialize<NetworkSecurityConfig>(
                JsonSerializer.Serialize(_config.NetworkSecurity, _jsonOptions),
                _jsonOptions) ?? new NetworkSecurityConfig();
        }
    }

    /// <summary>返回当前是否启用请求限流，不复制完整配置。</summary>
    public bool IsRateLimitingEnabled
    {
        get
        {
            lock (_sync)
            {
                return _config.NetworkSecurity.EnableRateLimiting;
            }
        }
    }

    /// <summary>The admin bearer token used by the local management UI.</summary>
    public string AdminToken
    {
        get
        {
            lock (_sync)
            {
                return LocalSecretProtector.Unprotect(_config.ProtectedAdminToken) ?? "";
            }
        }
    }

    /// <summary>The HTTP port loaded from configuration.</summary>
    public int Port
    {
        get
        {
            lock (_sync)
            {
                return _config.Port;
            }
        }
    }

    /// <summary>The HTTPS port loaded from the network security configuration.</summary>
    public int HttpsPort
    {
        get
        {
            lock (_sync)
            {
                return _config.NetworkSecurity.HttpsPort;
            }
        }
    }

    /// <summary>Returns true when the HTTP listener should be configured on startup.</summary>
    public bool IsHttpEnabled
    {
        get
        {
            lock (_sync)
            {
                return _config.NetworkSecurity.EnableHttp || !IsHttpsEnabled;
            }
        }
    }

    /// <summary>Returns true when HTTPS should be configured on startup.</summary>
    public bool IsHttpsEnabled
    {
        get
        {
            lock (_sync)
            {
                return _config.NetworkSecurity.EnableHttps &&
                    !string.Equals(_config.NetworkSecurity.HttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>Authenticates an HTTP request against the admin token or paired client token hashes.</summary>
    public AuthContext Authenticate(HttpRequest request)
    {
        string token = SecurityHelpers.ExtractBearerToken(request);

        if (string.IsNullOrWhiteSpace(token))
        {
            return new AuthContext();
        }

        lock (_sync)
        {
            if (SecurityHelpers.FixedTimeEquals(SecurityHelpers.Sha256(token), _config.AdminTokenHash))
            {
                return new AuthContext
                {
                    IsAuthenticated = true,
                    IsAdmin = true,
                    ActorId = "admin",
                    ActorName = AppPaths.AdministratorName,
                    Permission = Permissions.Admin
                };
            }

            string tokenHash = SecurityHelpers.Sha256(token);
            var client = _config.Clients.FirstOrDefault(x =>
                x.Enabled &&
                x.TokenExpiresAt > DateTime.UtcNow &&
                SecurityHelpers.FixedTimeEquals(x.TokenHash, tokenHash));

            if (client == null)
            {
                return new AuthContext();
            }

            DateTime now = DateTime.UtcNow;
            if (!client.LastSeenAt.HasValue || now - client.LastSeenAt.Value >= TimeSpan.FromMinutes(1))
            {
                client.LastSeenAt = now;
                SaveLocked();
            }

            return new AuthContext
            {
                IsAuthenticated = true,
                ActorId = client.ClientId,
                ActorName = client.Account.Length == 0 ? client.ClientName : $"{client.Account} / {client.ClientName}",
                Permission = Permissions.Normalize(client.Permission),
                Client = client
            };
        }
    }

    internal bool HasAdminToken(HttpRequest request)
    {
        string token = SecurityHelpers.ExtractBearerToken(request);
        lock (_sync)
        {
            return token.Length != 0 && SecurityHelpers.FixedTimeEquals(SecurityHelpers.Sha256(token), _config.AdminTokenHash);
        }
    }

    /// <summary>Finds a shared root by id.</summary>
    public SharedRoot? FindRoot(string rootId)
    {
        lock (_sync)
        {
            return _config.SharedRoots.FirstOrDefault(x =>
                string.Equals(x.Id, rootId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Returns the first configured shared root, used when clients omit rootId.</summary>
    public SharedRoot? FirstRoot()
    {
        lock (_sync)
        {
            return _config.SharedRoots.FirstOrDefault();
        }
    }

    /// <summary>Updates device metadata such as the advertised server name.</summary>
    public ServerConfig UpdateDevice(DeviceUpdateRequest request)
    {
        lock (_sync)
        {
            if (request.DefaultPickupTitle != null)
            {
                _config.DefaultPickupTitle = ResolveTitle(request.DefaultPickupTitle, TempShare.DefaultTitle);
            }
            string? name = request.ServerName?.Trim();
            if (!string.IsNullOrWhiteSpace(name))
            {
                _config.ServerName = name;
            }

            SaveLocked();
            return Snapshot();
        }
    }

    /// <summary>Updates HTTP/HTTPS and certificate settings stored for the next service restart.</summary>
    public NetworkSecurityConfig UpdateNetworkSecurity(NetworkSecurityUpdateRequest request)
    {
        lock (_sync)
        {
            var settings = JsonSerializer.Deserialize<NetworkSecurityConfig>(
                JsonSerializer.Serialize(_config.NetworkSecurity, _jsonOptions),
                _jsonOptions) ?? new NetworkSecurityConfig();
            string nextDeploymentMode = string.IsNullOrWhiteSpace(request.DeploymentMode)
                ? settings.DeploymentMode
                : DeploymentModes.Normalize(request.DeploymentMode);
            bool nextEnableHttp = request.EnableHttp ?? settings.EnableHttp;
            string nextHttpsMode = string.IsNullOrWhiteSpace(request.HttpsMode)
                ? settings.HttpsMode
                : HttpsModes.Normalize(request.HttpsMode);
            bool nextEnableHttps = request.EnableHttps ?? settings.EnableHttps;
            if (string.Equals(nextHttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase))
            {
                nextEnableHttps = false;
            }
            if (!nextEnableHttp && !nextEnableHttps)
            {
                throw new InvalidOperationException("HTTP 和 HTTPS 至少需要启用一个");
            }

            if (!string.IsNullOrWhiteSpace(request.DeploymentMode))
            {
                settings.DeploymentMode = nextDeploymentMode;
            }

            if (!string.IsNullOrWhiteSpace(request.ReverseProxyProvider))
            {
                settings.ReverseProxyProvider = ReverseProxyProviders.Normalize(request.ReverseProxyProvider);
            }

            if (request.EnableHttp.HasValue)
            {
                settings.EnableHttp = nextEnableHttp;
            }

            if (request.EnableHttps.HasValue || string.Equals(nextHttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase))
            {
                settings.EnableHttps = nextEnableHttps;
            }

            if (request.HttpsPort.HasValue)
            {
                settings.HttpsPort = NormalizePort(request.HttpsPort.Value, AppPaths.DefaultHttpsPort);
            }

            if (!string.IsNullOrWhiteSpace(request.HttpsMode))
            {
                settings.HttpsMode = nextHttpsMode;
            }

            if (request.PfxPath != null)
            {
                settings.PfxPath = string.IsNullOrWhiteSpace(request.PfxPath) ? null : request.PfxPath.Trim();
            }

            if (request.PfxPassword != null)
            {
                settings.ProtectedPfxPassword = string.IsNullOrEmpty(request.PfxPassword)
                    ? null
                    : LocalSecretProtector.Protect(request.PfxPassword);
                settings.PfxPassword = null;
            }

            if (request.PublicHttpsBaseUrl != null)
            {
                settings.PublicHttpsBaseUrl = NormalizeOptionalUrl(request.PublicHttpsBaseUrl);
            }

            if (request.PublicHttpBaseUrl != null)
            {
                settings.PublicHttpBaseUrl = NormalizeOptionalUrl(request.PublicHttpBaseUrl);
            }

            if (!string.IsNullOrWhiteSpace(request.AdminAccessMode))
            {
                settings.AdminAccessMode = AdminAccessModes.Normalize(request.AdminAccessMode);
            }

            if (request.TrustedAdminNetworks != null)
            {
                settings.TrustedAdminNetworks = NormalizeStringList(request.TrustedAdminNetworks);
            }

            if (request.TrustedProxyAddresses != null)
            {
                settings.TrustedProxyAddresses = NormalizeStringList(request.TrustedProxyAddresses);
            }

            if (request.AllowedHosts != null)
            {
                settings.AllowedHosts = NormalizeStringList(request.AllowedHosts)
                    .Select(value => value.Trim().TrimEnd('.'))
                    .ToList();
            }

            if (request.AllowedCorsOrigins != null)
            {
                settings.AllowedCorsOrigins = NormalizeStringList(request.AllowedCorsOrigins)
                    .Select(NormalizeRequiredHttpsOrigin)
                    .ToList();
            }

            if (request.RequireHttpsForRemote.HasValue)
            {
                settings.RequireHttpsForRemote = request.RequireHttpsForRemote.Value;
            }

            if (request.EnableRateLimiting.HasValue)
            {
                settings.EnableRateLimiting = request.EnableRateLimiting.Value;
            }

            if (request.ClientTokenLifetimeDays.HasValue)
            {
                settings.ClientTokenLifetimeDays = Math.Clamp(request.ClientTokenLifetimeDays.Value, 1, 3650);
            }

            if (request.MaxUploadBytes.HasValue)
            {
                settings.MaxUploadBytes = Math.Clamp(request.MaxUploadBytes.Value, 1024 * 1024, 1024L * 1024 * 1024 * 1024);
            }

            if (request.Endpoints != null)
            {
                settings.Endpoints = request.Endpoints
                    .Where(endpoint => !string.IsNullOrWhiteSpace(endpoint.Purpose) && !string.IsNullOrWhiteSpace(endpoint.BaseUrl))
                    .Select(endpoint => new NetworkEndpointMapping
                    {
                        Purpose = endpoint.Purpose.Trim(),
                        BaseUrl = endpoint.BaseUrl.Trim(),
                        CertificateFingerprint = string.IsNullOrWhiteSpace(endpoint.CertificateFingerprint) ? null : endpoint.CertificateFingerprint.Trim(),
                        Note = string.IsNullOrWhiteSpace(endpoint.Note) ? null : endpoint.Note.Trim()
                    })
                    .ToList();
            }

            NormalizeNetworkSecurity(settings);
            ValidateNetworkSecurity(settings);

            _config.NetworkSecurity = settings;
            SaveLocked();
            return settings;
        }
    }

    /// <summary>Adds a new shared root, creating the directory when needed.</summary>
    public SharedRoot AddRoot(AddRootRequest request)
    {
        string? physicalPath = request.Path?.Trim();
        if (string.IsNullOrWhiteSpace(physicalPath))
        {
            throw new InvalidOperationException("共享路径不能为空");
        }

        string fullPath = NormalizeRootPath(physicalPath);
        SharedRootSafety.EnsureSharedRootAllowed(fullPath);
        Directory.CreateDirectory(fullPath);

        lock (_sync)
        {
            var existing = _config.SharedRoots.FirstOrDefault(root => SamePhysicalPath(root.PhysicalPath, fullPath));
            if (existing != null)
            {
                if (!string.IsNullOrWhiteSpace(request.Name))
                {
                    existing.Name = request.Name.Trim();
                }

                existing.PhysicalPath = fullPath;
                if (!string.IsNullOrWhiteSpace(request.Permission))
                {
                    existing.Permission = Permissions.Normalize(request.Permission);
                }
                SaveLocked();
                InterruptReads(rootId: existing.Id);
                return existing;
            }

            var root = new SharedRoot
            {
                Id = SecurityHelpers.NewId("root", 5),
                Name = string.IsNullOrWhiteSpace(request.Name) ? Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar)) : request.Name.Trim(),
                PhysicalPath = fullPath,
                Permission = Permissions.Normalize(request.Permission),
                CreatedAt = DateTime.UtcNow
            };

            _config.SharedRoots.Add(root);
            SaveLocked();
            return root;
        }
    }

    /// <summary>按规范化后的物理路径查找共享目录。</summary>
    public SharedRoot? FindRootByPath(string? physicalPath)
    {
        if (string.IsNullOrWhiteSpace(physicalPath))
        {
            return null;
        }

        lock (_sync)
        {
            return _config.SharedRoots.FirstOrDefault(root => SamePhysicalPath(root.PhysicalPath, physicalPath));
        }
    }

    /// <summary>Updates a shared root's name, physical path, or permission.</summary>
    public SharedRoot? UpdateRoot(string rootId, UpdateRootRequest request)
    {
        lock (_sync)
        {
            var root = _config.SharedRoots.FirstOrDefault(x =>
                string.Equals(x.Id, rootId, StringComparison.OrdinalIgnoreCase));
            if (root == null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                root.Name = request.Name.Trim();
            }

            if (!string.IsNullOrWhiteSpace(request.Path))
            {
                string fullPath = NormalizeRootPath(request.Path);
                SharedRootSafety.EnsureSharedRootAllowed(fullPath);
                if (_config.SharedRoots.Any(other =>
                    !string.Equals(other.Id, root.Id, StringComparison.OrdinalIgnoreCase) &&
                    SamePhysicalPath(other.PhysicalPath, fullPath)))
                {
                    throw new InvalidOperationException("该文件夹已经作为共享路径存在");
                }

                Directory.CreateDirectory(fullPath);
                root.PhysicalPath = fullPath;
            }

            if (!string.IsNullOrWhiteSpace(request.Permission))
            {
                root.Permission = Permissions.Normalize(request.Permission);
            }

            SaveLocked();
            InterruptReads(rootId: root.Id);
            return root;
        }
    }

    /// <summary>Removes a shared root by id.</summary>
    public bool RemoveRoot(string rootId)
    {
        lock (_sync)
        {
            int removed = _config.SharedRoots.RemoveAll(x =>
                string.Equals(x.Id, rootId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                foreach (var client in _config.Clients)
                {
                    client.RootPermissions.RemoveAll(permission =>
                        string.Equals(permission.RootId, rootId, StringComparison.OrdinalIgnoreCase));
                }

                SaveLocked();
                InterruptReads(rootId: rootId);
            }

            return removed > 0;
        }
    }

    /// <summary>Creates a short-lived pairing ticket and code for QR-based device pairing.</summary>
    public PairTicket CreatePairTicket(TimeSpan ttl)
    {
        CleanupExpiredPairs();

        var ticket = new PairTicket
        {
            TicketId = SecurityHelpers.NewId("pair", 6),
            PairCode = SecurityHelpers.NewToken(18),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(ttl)
        };

        lock (_sync)
        {
            if (SupportsManualPairing())
            {
                ticket.Manual = new ManualPairing();
            }
            _pairTickets.RemoveAll(x => string.IsNullOrWhiteSpace(x.ClaimedRequestId));
            _pairTickets.Add(ticket);
        }

        return ticket;
    }

    /// <summary>Creates a pending pairing request after validating the submitted pair code.</summary>
    public PendingPairRequest CreatePairRequest(PairRequest request)
    {
        CleanupExpiredPairs();

        string pairCode = request.PairCode?.Trim() ?? "";
        string clientId = string.IsNullOrWhiteSpace(request.ClientId)
            ? SecurityHelpers.NewId("client", 8)
            : request.ClientId.Trim();
        string clientName = string.IsNullOrWhiteSpace(request.ClientName)
            ? "Android Client"
            : request.ClientName.Trim();

        lock (_sync)
        {
            var ticket = _pairTickets.FirstOrDefault(x =>
                (SecurityHelpers.FixedTimeEquals(x.PairCode, pairCode) ||
                 (SupportsManualPairing() && x.Manual?.Accepts(pairCode) == true)) &&
                x.ExpiresAt > DateTime.UtcNow);

            if (ticket == null)
            {
                throw new InvalidOperationException("配对码不存在或已过期");
            }

            if (!string.IsNullOrWhiteSpace(ticket.ClaimedRequestId))
            {
                var existingPending = _pairRequests.FirstOrDefault(x =>
                    string.Equals(x.RequestId, ticket.ClaimedRequestId, StringComparison.OrdinalIgnoreCase));

                if (existingPending != null &&
                    string.Equals(existingPending.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
                {
                    return existingPending;
                }

                throw new InvalidOperationException("配对二维码已被使用，请重新生成二维码");
            }

            var pending = new PendingPairRequest
            {
                RequestId = SecurityHelpers.NewId("request", 12),
                TicketId = ticket.TicketId,
                PairCode = pairCode,
                ClientId = clientId,
                ClientName = clientName,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = ticket.ExpiresAt
            };

            ticket.Manual = null;
            ticket.ClaimedRequestId = pending.RequestId;
            ticket.ClaimedClientId = pending.ClientId;
            ticket.ClaimedAt = DateTime.UtcNow;
            _pairRequests.Add(pending);
            return pending;
        }
    }

    /// <summary>Returns pending and recently handled pairing requests sorted newest first.</summary>
    public List<PendingPairRequest> PairRequests()
    {
        CleanupExpiredPairs();

        lock (_sync)
        {
            return _pairRequests
                .OrderByDescending(x => x.CreatedAt)
                .ToList();
        }
    }

    /// <summary>Returns the current status of a pairing request.</summary>
    public PendingPairRequest? PairStatus(string requestId)
    {
        CleanupExpiredPairs();

        lock (_sync)
        {
            return _pairRequests.FirstOrDefault(x =>
                string.Equals(x.RequestId, requestId, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Approves a pending pairing request and issues a new client token.</summary>
    public PendingPairRequest? ApprovePairRequest(string requestId, string? permission)
    {
        CleanupExpiredPairs();

        lock (_sync)
        {
            var pending = _pairRequests.FirstOrDefault(x =>
                string.Equals(x.RequestId, requestId, StringComparison.OrdinalIgnoreCase));
            if (pending == null || pending.Status != PairStatuses.Pending)
            {
                return pending;
            }

            string token = SecurityHelpers.NewToken();
            string normalizedPermission = Permissions.Normalize(permission);

            var existing = _config.Clients.FirstOrDefault(x =>
                string.Equals(x.ClientId, pending.ClientId, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {
                _config.Clients.Add(new AuthorizedClient
                {
                    ClientId = pending.ClientId,
                    ClientName = pending.ClientName,
                    Permission = normalizedPermission,
                    TokenHash = SecurityHelpers.Sha256(token),
                    Enabled = true,
                    CreatedAt = DateTime.UtcNow,
                    LastSeenAt = DateTime.UtcNow,
                    TokenRotatedAt = DateTime.UtcNow,
                    TokenExpiresAt = DateTime.UtcNow.AddDays(_config.NetworkSecurity.ClientTokenLifetimeDays)
                });
            }
            else
            {
                existing.ClientName = pending.ClientName;
                // 重新配对只轮换凭据，不放宽已设置的限制。
                existing.Rights = existing.Rights with { Delete = false, RenameFile = false, RenameFolder = false, Overwrite = false };
                InterruptReads(clientId: existing.ClientId);
                existing.Permission = normalizedPermission;
                existing.TokenHash = SecurityHelpers.Sha256(token);
                existing.Enabled = true;
                existing.LastSeenAt = DateTime.UtcNow;
                existing.TokenRotatedAt = DateTime.UtcNow;
                existing.TokenExpiresAt = DateTime.UtcNow.AddDays(_config.NetworkSecurity.ClientTokenLifetimeDays);
            }

            pending.Permission = normalizedPermission;
            pending.IssuedToken = token;
            pending.TokenDeliveryExpiresAt = DateTime.UtcNow.AddMinutes(5);
            pending.ClientTokenExpiresAt = DateTime.UtcNow.AddDays(_config.NetworkSecurity.ClientTokenLifetimeDays);
            pending.Status = PairStatuses.Approved;
            CompletePairTicketLocked(pending.TicketId);
            SaveLocked();
            return pending;
        }
    }

    /// <summary>Marks a pending pairing request as denied.</summary>
    public PendingPairRequest? DenyPairRequest(string requestId)
    {
        CleanupExpiredPairs();

        lock (_sync)
        {
            var pending = _pairRequests.FirstOrDefault(x =>
                string.Equals(x.RequestId, requestId, StringComparison.OrdinalIgnoreCase));
            if (pending == null)
            {
                return null;
            }

            pending.Status = PairStatuses.Denied;
            CompletePairTicketLocked(pending.TicketId);
            return pending;
        }
    }

    /// <summary>Returns paired clients sorted newest first.</summary>
    public List<AuthorizedClient> Clients()
    {
        lock (_sync)
        {
            return _config.Clients.OrderByDescending(x => x.CreatedAt).ToList();
        }
    }

    /// <summary>Updates an authorized client's permission or enabled state.</summary>
    public AuthorizedClient? UpdateClient(string clientId, ClientPermissionRequest request)
    {
        lock (_sync)
        {
            var client = _config.Clients.FirstOrDefault(x =>
                string.Equals(x.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
            if (client == null)
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(request.Permission))
            {
                client.Permission = Permissions.Normalize(request.Permission);
            }

            if (request.Enabled.HasValue)
            {
                client.Enabled = request.Enabled.Value;
            }

            if (request.Account != null && request.Role != null)
            {
                client.Account = request.Account.Trim();
                client.Role = request.Role;
                InterruptReads(clientId: clientId);
                if (client.Account.Length != 0)
                {
                    foreach (var peer in _config.Clients.Where(c => c.Account.Equals(client.Account, StringComparison.OrdinalIgnoreCase) && c.Role != client.Role))
                    {
                        peer.Role = client.Role;
                        InterruptReads(clientId: peer.ClientId);
                    }
                }
            }
            if (request.Rights != null)
            {
                client.Rights = request.Rights;
            }
            if (request.RestrictToAssignedRoots.HasValue)
            {
                client.RestrictToAssignedRoots = request.RestrictToAssignedRoots.Value;
            }

            if (request.RootPermissions != null)
            {
                var rootIds = _config.SharedRoots
                    .Select(root => root.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                client.RootPermissions = request.RootPermissions
                    .Where(permission => !string.IsNullOrWhiteSpace(permission.RootId) && rootIds.Contains(permission.RootId.Trim()))
                    .Select(permission => new ClientRootPermission
                    {
                        RootId = permission.RootId.Trim(),
                        Permission = Permissions.Normalize(permission.Permission)
                    })
                    .GroupBy(permission => permission.RootId, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.Last())
                    .ToList();
            }

            if (request.ExtendTokenLifetime == true)
            {
                client.TokenExpiresAt = DateTime.UtcNow.AddDays(_config.NetworkSecurity.ClientTokenLifetimeDays);
            }

            SaveLocked();
            if (request.Permission != null || request.Rights != null || request.Enabled == false ||
                request.RestrictToAssignedRoots.HasValue || request.RootPermissions != null)
            {
                InterruptReads(clientId: clientId);
            }
            return client;
        }
    }

    /// <summary>Removes a paired client's authorization.</summary>
    public bool RemoveClient(string clientId)
    {
        lock (_sync)
        {
            int removed = _config.Clients.RemoveAll(x =>
                string.Equals(x.ClientId, clientId, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveLocked();
                InterruptReads(clientId: clientId);
            }

            return removed > 0;
        }
    }

    /// <summary>Creates a temporary share from selected files or folders inside configured shared roots.</summary>
    public TempShare CreateTempShare(TempShareCreateRequest request, AuthContext? creator = null)
    {
        var items = request.Items
            .Where(x => !string.IsNullOrWhiteSpace(x.RootId))
            .Select(x => new FileSelection { RootId = x.RootId.Trim(), Path = x.Path?.Trim() ?? "" })
            .DistinctBy(x => $"{x.RootId}:{x.Path}", SharedRootSafety.Comparer)
            .ToList();

        if (items.Count == 0)
        {
            throw new InvalidOperationException("临时分享至少需要选择一个文件或文件夹");
        }

        ValidateSelections(items);

        int ttl = Math.Clamp(request.TtlMinutes ?? DefaultTempShareTtlMinutes, 1, 24 * 60);
        var share = new TempShare
        {
            Id = SecurityHelpers.NewId("share", 6),
            Key = SecurityHelpers.NewToken(18),
            Items = items,
            CreatorId = creator?.ActorId ?? "admin",
            CreatorName = creator?.ActorName ?? AppPaths.AdministratorName,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(ttl),
            MaxDownloads = NormalizeMaxDownloads(request.MaxDownloads, items.Count)
        };

        lock (_sync)
        {
            share.Name = ResolveTitle(request.Name, _config.DefaultPickupTitle);
            _config.TempShares.Add(share);
            SaveLocked();
        }

        return share;
    }

    /// <summary>Creates a temporary share for an arbitrary Explorer right-click path.</summary>
    public TempShare CreateTempShareForPath(string physicalPath, string? name, int? ttlMinutes, AuthContext? creator = null, int? maxDownloads = null)
    {
        return CreateTempShareForPaths(new[] { physicalPath }, name, ttlMinutes, creator, maxDownloads);
    }

    /// <summary>Creates a temporary share for one or more arbitrary Explorer right-click paths.</summary>
    public TempShare CreateTempShareForPaths(IEnumerable<string> physicalPaths, string? name, int? ttlMinutes, AuthContext? creator = null, int? maxDownloads = null)
    {
        var fullPaths = physicalPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(SharedRootSafety.NormalizePhysicalPath)
            .Distinct(SharedRootSafety.Comparer)
            .ToList();

        if (fullPaths.Any(SharedRootSafety.IsBlockedDirectPath))
        {
            throw new InvalidOperationException("所选项目包含系统目录或服务端配置。");
        }
        if (fullPaths.Count == 0)
        {
            throw new InvalidOperationException("临时分享至少需要选择一个文件或文件夹");
        }

        int ttl = Math.Clamp(ttlMinutes ?? DefaultTempShareTtlMinutes, 1, 24 * 60);

        var share = new TempShare
        {
            Id = SecurityHelpers.NewId("share", 6),
            Key = SecurityHelpers.NewToken(18),
            CreatorId = creator?.ActorId ?? "admin",
            CreatorName = creator?.ActorName ?? AppPaths.AdministratorName,
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(ttl),
            MaxDownloads = NormalizeMaxDownloads(maxDownloads, fullPaths.Count),
            Items = fullPaths.Select((fullPath, index) =>
                new FileSelection
                {
                    RootId = "direct",
                    Path = DirectShareItemPath(fullPath, index, fullPaths.Count),
                    PhysicalPath = fullPath,
                    DirectoryAtCreation = Directory.Exists(fullPath)
                }).ToList()
        };

        lock (_sync)
        {
            share.Name = ResolveTitle(name, _config.DefaultPickupTitle);
            _config.TempShares.Add(share);
            SaveLocked();
        }

        return share;
    }

    private static string ResolveTitle(string? value, string fallback)
    {
        var title = value?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            return fallback;
        }
        if (title.Length > TempShare.TitleMaxLength || title.Any(char.IsControl))
        {
            throw new ArgumentException($"取件名称须为不超过 {TempShare.TitleMaxLength} 个字符的单行文字。");
        }
        return title;
    }

    /// <summary>仅修改分享的展示名称；不换密钥、不重置次数，也不改动文件。</summary>
    internal string? RenameTempShare(string id, string? title)
    {
        lock (_sync)
        {
            var share = _config.TempShares.FirstOrDefault(x => x.Id == id);
            if (share == null)
            {
                return null;
            }
            share.Name = ResolveTitle(title, _config.DefaultPickupTitle);
            SaveLocked();
            return share.Name;
        }
    }

    private static string DirectShareItemPath(string fullPath, int index, int totalCount)
    {
        string name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(name))
        {
            name = (Path.GetPathRoot(fullPath) ?? fullPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Replace(Path.DirectorySeparatorChar, '-')
                .Replace(Path.AltDirectorySeparatorChar, '-')
                .Replace(":", "", StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            name = "direct-path";
        }

        return totalCount == 1 ? name : $"{index + 1:D2}-{name}";
    }

    private static int NormalizeMaxDownloads(int? maxDownloads, int itemCount)
    {
        int defaultCount = Math.Max(3, itemCount);
        return Math.Clamp(maxDownloads ?? defaultCount, 1, 1000);
    }

    private static bool HasDownloadQuota(TempShare share)
    {
        return share.MaxDownloads <= 0 || share.DownloadCount < share.MaxDownloads;
    }

    private void CompletePairTicketLocked(string ticketId)
    {
        _pairTickets.RemoveAll(x =>
            string.Equals(x.TicketId, ticketId, StringComparison.OrdinalIgnoreCase));
    }

    private void ValidateSelections(IEnumerable<FileSelection> items)
    {
        List<SharedRoot> roots;
        lock (_sync)
        {
            roots = _config.SharedRoots.ToList();
        }

        foreach (var item in items)
        {
            var root = roots.FirstOrDefault(x =>
                string.Equals(x.Id, item.RootId, StringComparison.OrdinalIgnoreCase));
            if (root == null)
            {
                throw new InvalidOperationException("共享路径已不存在，请刷新后重试");
            }

            SharedRootSafety.EnsureSharedRootAllowed(root.PhysicalPath);
            item.DirectoryAtCreation = Directory.Exists(FileAccessHelpers.SafePath(root.PhysicalPath, item.Path));
        }
    }

    /// <summary>Returns temporary shares sorted newest first.</summary>
    public List<TempShare> TempShares()
    {
        lock (_sync)
        {
            return _config.TempShares
                .OrderByDescending(x => x.CreatedAt)
                .ToList();
        }
    }

    /// <summary>Returns a live temporary share only when id, key, expiry, and revocation status are valid.</summary>
    public TempShare? GetTempShare(string id, string? key)
    {
        lock (_sync)
        {
            var share = _config.TempShares.FirstOrDefault(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));

            if (share == null ||
                share.Revoked ||
                share.ExpiresAt <= DateTime.UtcNow ||
                !HasDownloadQuota(share))
            {
                return null;
            }

            if (!SecurityHelpers.FixedTimeEquals(share.Key, key ?? ""))
            {
                return null;
            }

            return share;
        }
    }

    /// <summary>Revokes a temporary share so its link can no longer be used.</summary>
    public bool RevokeTempShare(string id)
    {
        lock (_sync)
        {
            var share = _config.TempShares.FirstOrDefault(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (share == null)
            {
                return false;
            }

            share.Revoked = true;
            SaveLocked();
            return true;
        }
    }

    /// <summary>Records one successful temporary-share download when the link still has remaining quota.</summary>
    public bool TryRecordTempShareDownload(string id)
    {
        lock (_sync)
        {
            var share = _config.TempShares.FirstOrDefault(x =>
                string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (share == null ||
                share.Revoked ||
                share.ExpiresAt <= DateTime.UtcNow ||
                !HasDownloadQuota(share))
            {
                return false;
            }

            share.DownloadCount += 1;
            SaveLocked();
            return true;
        }
    }

    /// <summary>Adds a bounded audit log entry for user-visible or security-relevant operations.</summary>
    public void AddLog(HttpRequest request, AuthContext auth, string action, string target, string result)
    {
        Audit.Append([
            new AccessLogEntry
            {
                LogId = SecurityHelpers.NewId("log", 6),
                Time = DateTime.UtcNow,
                ActorId = auth.ActorId,
                ActorName = auth.ActorName,
                Action = action,
                Target = target,
                Result = result,
                RemoteIp = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? ""
            }
        ]);
    }

    private ServerConfig LoadOrCreateConfig()
    {
        if (File.Exists(ConfigPath))
        {
            string json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<ServerConfig>(json, _jsonOptions);
            if (config != null)
            {
                config.Updates ??= new();
                bool containsLegacySecrets = !string.IsNullOrWhiteSpace(config.AdminToken) ||
                    !string.IsNullOrEmpty(config.NetworkSecurity?.PfxPassword);
                EnsureConfig(config);
                if (config.AccessLogs.Count > 0)
                {
                    // 数据库先提交，再替换 JSON；任一步失败都能从原配置重试。
                    Audit.Append(config.AccessLogs, importingLegacy: true);
                    config.AccessLogs.Clear();
                }
                // 桌面管理器和右键菜单也会打开配置。纯读取不能覆盖服务刚更新的状态或备份。
                if (containsLegacySecrets || !string.Equals(json, JsonSerializer.Serialize(config, _jsonOptions), StringComparison.Ordinal))
                {
                    WriteConfigFile(config, createBackup: !containsLegacySecrets);
                }
                if (containsLegacySecrets)
                {
                    File.Delete(ConfigPath + ".bak");
                }
                return config;
            }
        }

        var created = new ServerConfig
        {
            Version = 1,
            ServerId = SecurityHelpers.NewId("server", 8),
            ServerName = Environment.MachineName,
            AdminToken = SecurityHelpers.NewToken(),
            Port = 5000
        };

        EnsureConfig(created);
        WriteConfigFile(created);
        return created;
    }

    private static void EnsureConfig(ServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.ServerId))
        {
            config.ServerId = SecurityHelpers.NewId("server", 8);
        }

        if (string.IsNullOrWhiteSpace(config.ServerName))
        {
            config.ServerName = Environment.MachineName;
        }

        if (string.IsNullOrWhiteSpace(config.ProtectedAdminToken))
        {
            string adminToken = string.IsNullOrWhiteSpace(config.AdminToken)
                ? SecurityHelpers.NewToken()
                : config.AdminToken;
            config.ProtectedAdminToken = LocalSecretProtector.Protect(adminToken);
            config.AdminTokenHash = SecurityHelpers.Sha256(adminToken);
            config.AdminToken = "";
        }
        else
        {
            string adminToken = LocalSecretProtector.Unprotect(config.ProtectedAdminToken) ??
                throw new InvalidOperationException("无法读取本机管理员密钥");
            string hash = SecurityHelpers.Sha256(adminToken);
            if (!string.IsNullOrWhiteSpace(config.AdminTokenHash) && !SecurityHelpers.FixedTimeEquals(config.AdminTokenHash, hash))
            {
                throw new InvalidDataException("管理员密钥与配置不匹配，请恢复同一实例的配置。");
            }
            config.AdminTokenHash = hash;
        }

        if (config.Port <= 0)
        {
            config.Port = 5000;
        }

        config.NetworkSecurity ??= new NetworkSecurityConfig();
        NormalizeNetworkSecurity(config.NetworkSecurity);

        config.SharedRoots ??= new List<SharedRoot>();
        config.Clients ??= new List<AuthorizedClient>();
        config.TempShares ??= new List<TempShare>();
        config.AccessLogs ??= new List<AccessLogEntry>();

        foreach (var share in config.TempShares)
        {
            share.Items ??= new List<FileSelection>();
        }
        foreach (var client in config.Clients)
        {
            client.RootPermissions ??= new List<ClientRootPermission>();
            if (client.TokenRotatedAt == default)
            {
                client.TokenRotatedAt = client.CreatedAt == default ? DateTime.UtcNow : client.CreatedAt;
            }
            if (client.TokenExpiresAt == default)
            {
                client.TokenExpiresAt = DateTime.UtcNow.AddDays(config.NetworkSecurity.ClientTokenLifetimeDays);
            }
        }

        NormalizeSharedRoots(config);

        var rootIds = config.SharedRoots
            .Select(root => root.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var client in config.Clients)
        {
            client.Permission = Permissions.Normalize(client.Permission);
            client.Rights ??= new();
            client.RootPermissions ??= new List<ClientRootPermission>();
            client.RootPermissions = client.RootPermissions
                .Where(permission => !string.IsNullOrWhiteSpace(permission.RootId) && rootIds.Contains(permission.RootId.Trim()))
                .Select(permission => new ClientRootPermission
                {
                    RootId = permission.RootId.Trim(),
                    Permission = Permissions.Normalize(permission.Permission)
                })
                .GroupBy(permission => permission.RootId, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.Last())
                .ToList();
        }

        foreach (var share in config.TempShares)
        {
            if (share.MaxDownloads <= 0)
            {
                share.MaxDownloads = NormalizeMaxDownloads(null, share.Items.Count);
            }
        }
    }

    private static void NormalizeSharedRoots(ServerConfig config)
    {
        var uniqueRoots = new List<SharedRoot>();
        var remappedRootIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in config.SharedRoots)
        {
            root.Id = string.IsNullOrWhiteSpace(root.Id) ? SecurityHelpers.NewId("root", 5) : root.Id.Trim();
            root.Permission = Permissions.Normalize(root.Permission);
            if (!string.IsNullOrWhiteSpace(root.PhysicalPath))
            {
                try
                {
                    root.PhysicalPath = NormalizeRootPath(root.PhysicalPath);
                }
                catch
                {
                    root.PhysicalPath = root.PhysicalPath.Trim();
                }
            }

            var existing = uniqueRoots.FirstOrDefault(candidate => SamePhysicalPath(candidate.PhysicalPath, root.PhysicalPath));
            if (existing == null || string.IsNullOrWhiteSpace(root.PhysicalPath))
            {
                uniqueRoots.Add(root);
                continue;
            }

            remappedRootIds[root.Id] = existing.Id;
            if (!string.IsNullOrWhiteSpace(root.Name))
            {
                existing.Name = root.Name.Trim();
            }
            existing.PhysicalPath = root.PhysicalPath;
            existing.Permission = root.Permission;
        }

        config.SharedRoots = uniqueRoots;
        if (remappedRootIds.Count == 0)
        {
            return;
        }

        foreach (var share in config.TempShares)
        {
            foreach (var item in share.Items)
            {
                if (remappedRootIds.TryGetValue(item.RootId, out string? canonicalRootId))
                {
                    item.RootId = canonicalRootId;
                }
            }
        }

        foreach (var client in config.Clients)
        {
            client.RootPermissions ??= new List<ClientRootPermission>();
            foreach (var permission in client.RootPermissions)
            {
                if (remappedRootIds.TryGetValue(permission.RootId, out string? canonicalRootId))
                {
                    permission.RootId = canonicalRootId;
                }
            }
        }
    }

    private void CleanupExpiredPairs()
    {
        lock (_sync)
        {
            DateTime now = DateTime.UtcNow;
            foreach (var request in _pairRequests.Where(x => x.Status == PairStatuses.Pending && x.ExpiresAt <= now))
            {
                request.Status = PairStatuses.Expired;
            }

            _pairTickets.RemoveAll(x => x.ExpiresAt <= now);
            foreach (PendingPairRequest request in _pairRequests.Where(request =>
                request.TokenDeliveryExpiresAt.HasValue && request.TokenDeliveryExpiresAt <= now))
            {
                request.IssuedToken = null;
                request.TokenDeliveryExpiresAt = null;
            }
        }
    }

    private void SaveLocked()
    {
        WriteConfigFile(_config);
    }

    private void WriteConfigFile(ServerConfig config, bool createBackup = true)
    {
        string tempPath = ConfigPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(config, _jsonOptions));
        if (createBackup && File.Exists(ConfigPath))
        {
            File.Copy(ConfigPath, ConfigPath + ".bak", overwrite: true);
        }
        File.Move(tempPath, ConfigPath, overwrite: true);
    }

    private static int NormalizePort(int port, int fallback)
    {
        return port is >= 1 and <= 65535 ? port : fallback;
    }

    private static string? NormalizeOptionalUrl(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('/');
    }

    private static void NormalizeNetworkSecurity(NetworkSecurityConfig security)
    {
        security.DeploymentMode = DeploymentModes.Normalize(security.DeploymentMode);
        security.ReverseProxyProvider = ReverseProxyProviders.Normalize(security.ReverseProxyProvider);
        security.AdminAccessMode = AdminAccessModes.Normalize(security.AdminAccessMode);
        security.HttpsPort = NormalizePort(security.HttpsPort, AppPaths.DefaultHttpsPort);
        security.HttpsMode = HttpsModes.Normalize(security.HttpsMode);
        if (string.Equals(security.HttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase))
        {
            security.EnableHttps = false;
        }

        security.PublicHttpsBaseUrl = NormalizeOptionalUrl(security.PublicHttpsBaseUrl);
        security.PublicHttpBaseUrl = NormalizeOptionalUrl(security.PublicHttpBaseUrl);
        if (!string.IsNullOrEmpty(security.PfxPassword))
        {
            security.ProtectedPfxPassword = LocalSecretProtector.Protect(security.PfxPassword);
            security.PfxPassword = null;
        }
        security.TrustedAdminNetworks = NormalizeStringList(security.TrustedAdminNetworks);
        security.TrustedProxyAddresses = NormalizeStringList(security.TrustedProxyAddresses);
        if (security.TrustedProxyAddresses.Count == 0)
        {
            security.TrustedProxyAddresses.AddRange(new[] { "127.0.0.1", "::1" });
        }
        security.AllowedHosts = NormalizeStringList(security.AllowedHosts);
        security.AllowedCorsOrigins = NormalizeStringList(security.AllowedCorsOrigins);
        security.ClientTokenLifetimeDays = Math.Clamp(security.ClientTokenLifetimeDays, 1, 3650);
        security.MaxUploadBytes = Math.Clamp(security.MaxUploadBytes, 1024 * 1024, 1024L * 1024 * 1024 * 1024);
        security.Endpoints ??= new List<NetworkEndpointMapping>();
    }

    private static void ValidateNetworkSecurity(NetworkSecurityConfig security)
    {
        if (security.DeploymentMode == DeploymentModes.Lan)
        {
            return;
        }

        if (!Uri.TryCreate(security.PublicHttpsBaseUrl, UriKind.Absolute, out Uri? publicUri) ||
            !string.Equals(publicUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            publicUri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(publicUri.Query) ||
            !string.IsNullOrEmpty(publicUri.Fragment))
        {
            throw new InvalidOperationException("公网模式必须填写不含查询参数的 HTTPS 公网基础地址");
        }

        if (!security.RequireHttpsForRemote)
        {
            throw new InvalidOperationException("公网模式不能关闭远程 HTTPS 强制要求");
        }
        if (!string.IsNullOrWhiteSpace(security.PublicHttpBaseUrl))
        {
            throw new InvalidOperationException("公网模式不允许发布明文 HTTP 地址");
        }

        foreach (string network in security.TrustedAdminNetworks)
        {
            if (!IpNetwork.IsPrivateNetwork(network))
            {
                throw new InvalidOperationException($"管理员网段必须是有效的私有 CIDR：{network}");
            }
        }

        foreach (NetworkEndpointMapping endpoint in security.Endpoints)
        {
            if (endpoint.Purpose.Equals("admin", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("管理员控制面不能配置为公网端点");
            }
            if (!Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out Uri? endpointUri) ||
                endpointUri.Scheme != Uri.UriSchemeHttps || endpointUri.AbsolutePath != "/")
            {
                throw new InvalidOperationException($"公网端点必须使用根路径 HTTPS 地址：{endpoint.BaseUrl}");
            }
        }

        if (security.DeploymentMode == DeploymentModes.PublicDirect)
        {
            if (!security.EnableHttps || security.HttpsMode != HttpsModes.Pfx)
            {
                throw new InvalidOperationException("公网直连必须启用 PFX 正式证书 HTTPS");
            }
            if (string.IsNullOrWhiteSpace(security.PfxPath) || !File.Exists(security.PfxPath))
            {
                throw new InvalidOperationException("公网直连使用的 PFX 证书文件不存在");
            }
            if (publicUri.Port != security.HttpsPort)
            {
                throw new InvalidOperationException($"公网地址端口 {publicUri.Port} 必须与本机 HTTPS 端口 {security.HttpsPort} 一致");
            }
            CertificateHelpers.ValidatePublicPfx(
                security.PfxPath,
                LocalSecretProtector.Unprotect(security.ProtectedPfxPassword),
                publicUri.Host);
        }

        if (security.DeploymentMode == DeploymentModes.ReverseProxy)
        {
            if (!security.EnableHttp)
            {
                throw new InvalidOperationException("反向代理模式必须启用本机回环 HTTP 后端");
            }
            if (security.TrustedProxyAddresses.Count == 0)
            {
                throw new InvalidOperationException("反向代理模式至少需要一个可信代理 IP");
            }
            if (security.TrustedProxyAddresses.Any(address =>
                !IPAddress.TryParse(address, out IPAddress? parsed) || !IPAddress.IsLoopback(parsed)))
            {
                throw new InvalidOperationException("本机反向代理模式只允许信任 127.0.0.1 或 ::1");
            }
            if (security.AdminAccessMode != AdminAccessModes.LocalOnly)
            {
                throw new InvalidOperationException("反向代理模式的管理页面必须保持仅本机访问");
            }
        }

        if (security.AdminAccessMode == AdminAccessModes.TrustedNetworks && security.TrustedAdminNetworks.Count == 0)
        {
            throw new InvalidOperationException("受信任网络管理模式至少需要一个 CIDR 网段");
        }
    }

    private static List<string> NormalizeStringList(IEnumerable<string>? values)
    {
        return (values ?? Array.Empty<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(100)
            .ToList();
    }

    private static string NormalizeRequiredHttpsOrigin(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            uri.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException($"跨域来源必须是 HTTPS Origin：{value}");
        }
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static bool SamePhysicalPath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        try
        {
            string normalizedLeft = NormalizeRootPath(left);
            string normalizedRight = NormalizeRootPath(right);
            return string.Equals(normalizedLeft, normalizedRight, SharedRootSafety.Comparison);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), SharedRootSafety.Comparison);
        }
    }

    private static string NormalizeRootPath(string physicalPath)
    {
        return Path.TrimEndingDirectorySeparator(SharedRootSafety.NormalizeConfiguredPhysicalPath(physicalPath));
    }
}
