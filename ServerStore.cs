using System.Text.Json;

namespace LanFileServer;

/// <summary>
/// Thread-safe store for device configuration, client authorization, pairing state, temp shares, and access logs.
/// </summary>
public sealed class ServerStore
{
    private const int DefaultTempShareTtlMinutes = 10;

    private readonly object _sync = new();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        WriteIndented = true
    };
    private readonly List<PairTicket> _pairTickets = new();
    private readonly List<PendingPairRequest> _pairRequests = new();

    private ServerConfig _config;

    /// <summary>Loads existing configuration or creates a new local server configuration.</summary>
    public ServerStore(string contentRootPath)
    {
        ConfigPath = AppPaths.ConfigPath;
        _config = LoadOrCreateConfig();
    }

    /// <summary>The JSON configuration path currently used by the service.</summary>
    public string ConfigPath { get; }

    /// <summary>Returns a deep copy of the current configuration for read-only use by handlers.</summary>
    public ServerConfig Snapshot()
    {
        lock (_sync)
        {
            return JsonSerializer.Deserialize<ServerConfig>(
                JsonSerializer.Serialize(_config, _jsonOptions),
                _jsonOptions) ?? new ServerConfig();
        }
    }

    /// <summary>The admin bearer token used by the local management UI.</summary>
    public string AdminToken
    {
        get
        {
            lock (_sync)
            {
                return _config.AdminToken;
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
            if (string.Equals(token, _config.AdminToken, StringComparison.Ordinal))
            {
                return new AuthContext
                {
                    IsAuthenticated = true,
                    IsAdmin = true,
                    ActorId = "admin",
                    ActorName = "Windows 管理员",
                    Permission = Permissions.Admin
                };
            }

            string tokenHash = SecurityHelpers.Sha256(token);
            var client = _config.Clients.FirstOrDefault(x =>
                x.Enabled && string.Equals(x.TokenHash, tokenHash, StringComparison.OrdinalIgnoreCase));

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
                ActorName = client.ClientName,
                Permission = Permissions.Normalize(client.Permission),
                Client = client
            };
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
            var settings = _config.NetworkSecurity;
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
                settings.PfxPassword = request.PfxPassword;
            }

            if (request.PublicHttpsBaseUrl != null)
            {
                settings.PublicHttpsBaseUrl = NormalizeOptionalUrl(request.PublicHttpsBaseUrl);
            }

            if (request.PublicHttpBaseUrl != null)
            {
                settings.PublicHttpBaseUrl = NormalizeOptionalUrl(request.PublicHttpBaseUrl);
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
            PairCode = SecurityHelpers.NewPairCode(),
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.Add(ttl)
        };

        lock (_sync)
        {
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
                string.Equals(x.PairCode, pairCode, StringComparison.Ordinal) &&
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
                RequestId = SecurityHelpers.NewId("request", 7),
                TicketId = ticket.TicketId,
                PairCode = pairCode,
                ClientId = clientId,
                ClientName = clientName,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = ticket.ExpiresAt
            };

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
                    LastSeenAt = DateTime.UtcNow
                });
            }
            else
            {
                existing.ClientName = pending.ClientName;
                existing.Permission = normalizedPermission;
                existing.TokenHash = SecurityHelpers.Sha256(token);
                existing.Enabled = true;
                existing.LastSeenAt = DateTime.UtcNow;
            }

            pending.Permission = normalizedPermission;
            pending.IssuedToken = token;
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

            SaveLocked();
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
            .DistinctBy(x => $"{x.RootId}:{x.Path}", StringComparer.OrdinalIgnoreCase)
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
            Name = string.IsNullOrWhiteSpace(request.Name) ? "临时分享" : request.Name.Trim(),
            Key = SecurityHelpers.NewToken(18),
            Items = items,
            CreatorId = creator?.ActorId ?? "admin",
            CreatorName = creator?.ActorName ?? "Windows 管理员",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(ttl),
            MaxDownloads = NormalizeMaxDownloads(request.MaxDownloads, items.Count)
        };

        lock (_sync)
        {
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
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (fullPaths.Count == 0)
        {
            throw new InvalidOperationException("临时分享至少需要选择一个文件或文件夹");
        }

        int ttl = Math.Clamp(ttlMinutes ?? DefaultTempShareTtlMinutes, 1, 24 * 60);
        string displayName = string.IsNullOrWhiteSpace(name)
            ? DefaultTempShareName(fullPaths)
            : name.Trim();

        var share = new TempShare
        {
            Id = SecurityHelpers.NewId("share", 6),
            Name = string.IsNullOrWhiteSpace(displayName) ? "临时分享" : displayName,
            Key = SecurityHelpers.NewToken(18),
            CreatorId = creator?.ActorId ?? "admin",
            CreatorName = creator?.ActorName ?? "Windows 管理员",
            CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(ttl),
            MaxDownloads = NormalizeMaxDownloads(maxDownloads, fullPaths.Count),
            Items = fullPaths.Select((fullPath, index) =>
                new FileSelection
                {
                    RootId = "direct",
                    Path = DirectShareItemPath(fullPath, index, fullPaths.Count),
                    PhysicalPath = fullPath
                }).ToList()
        };

        lock (_sync)
        {
            _config.TempShares.Add(share);
            SaveLocked();
        }

        return share;
    }

    private static string DefaultTempShareName(IReadOnlyCollection<string> fullPaths)
    {
        if (fullPaths.Count == 1)
        {
            string fullPath = fullPaths.First();
            return Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return $"临时分享 {fullPaths.Count} 个项目";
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
            _ = FileAccessHelpers.SafePath(root.PhysicalPath, item.Path);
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

            if (!string.Equals(share.Key, key ?? "", StringComparison.Ordinal))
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
        lock (_sync)
        {
            _config.AccessLogs.Add(new AccessLogEntry
            {
                LogId = SecurityHelpers.NewId("log", 6),
                Time = DateTime.UtcNow,
                ActorId = auth.ActorId,
                ActorName = auth.ActorName,
                Action = action,
                Target = target,
                Result = result,
                RemoteIp = request.HttpContext.Connection.RemoteIpAddress?.ToString() ?? ""
            });

            if (_config.AccessLogs.Count > 2000)
            {
                _config.AccessLogs = _config.AccessLogs
                    .OrderByDescending(x => x.Time)
                    .Take(2000)
                    .OrderBy(x => x.Time)
                    .ToList();
            }

            SaveLocked();
        }
    }

    private ServerConfig LoadOrCreateConfig()
    {
        if (File.Exists(ConfigPath))
        {
            string json = File.ReadAllText(ConfigPath);
            var config = JsonSerializer.Deserialize<ServerConfig>(json, _jsonOptions);
            if (config != null)
            {
                EnsureConfig(config);
                WriteConfigFile(config);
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

        if (string.IsNullOrWhiteSpace(config.AdminToken))
        {
            config.AdminToken = SecurityHelpers.NewToken();
        }

        if (config.Port <= 0)
        {
            config.Port = 5000;
        }

        config.NetworkSecurity ??= new NetworkSecurityConfig();
        config.NetworkSecurity.HttpsPort = NormalizePort(config.NetworkSecurity.HttpsPort, AppPaths.DefaultHttpsPort);
        config.NetworkSecurity.HttpsMode = HttpsModes.Normalize(config.NetworkSecurity.HttpsMode);
        if (string.Equals(config.NetworkSecurity.HttpsMode, HttpsModes.Disabled, StringComparison.OrdinalIgnoreCase))
        {
            config.NetworkSecurity.EnableHttps = false;
        }

        config.NetworkSecurity.PublicHttpsBaseUrl = NormalizeOptionalUrl(config.NetworkSecurity.PublicHttpsBaseUrl);
        config.NetworkSecurity.PublicHttpBaseUrl = NormalizeOptionalUrl(config.NetworkSecurity.PublicHttpBaseUrl);
        config.NetworkSecurity.Endpoints ??= new List<NetworkEndpointMapping>();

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
        }

        NormalizeSharedRoots(config);

        var rootIds = config.SharedRoots
            .Select(root => root.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var client in config.Clients)
        {
            client.Permission = Permissions.Normalize(client.Permission);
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
        }
    }

    private void SaveLocked()
    {
        WriteConfigFile(_config);
    }

    private void WriteConfigFile(ServerConfig config)
    {
        string tempPath = ConfigPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(config, _jsonOptions));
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
            return string.Equals(normalizedLeft, normalizedRight, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static string NormalizeRootPath(string physicalPath)
    {
        return Path.TrimEndingDirectorySeparator(SharedRootSafety.NormalizeConfiguredPhysicalPath(physicalPath));
    }
}
