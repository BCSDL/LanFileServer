using System.Text.Json;

namespace LanFileServer;

/// <summary>
/// 注册局域网文件服务端暴露的 HTTP/HTTPS 接口。
/// </summary>
public static class LanFileServerEndpoints
{
    /// <summary>The single CORS policy used by the local LAN backend.</summary>
    public const string CorsPolicyName = "AllowAll";

    private static readonly JsonSerializerOptions SseJsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan SseHeartbeatInterval = TimeSpan.FromSeconds(15);

    /// <summary>Maps the service home page, admin page, API endpoints, pairing flow, and temp-share routes.</summary>
    public static WebApplication MapLanFileServerEndpoints(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ServerStore>();
        var eventHub = app.Services.GetRequiredService<ServerEventHub>();

        app.MapGet("/", () => Results.Content(HtmlPages.Home(), "text/html; charset=utf-8"));
        app.MapGet("/admin", () => Results.Content(HtmlPages.Admin(), "text/html; charset=utf-8"));

        MapEventEndpoints(app, store, eventHub);
        MapDeviceEndpoints(app, store);
        MapAdminEndpoints(app, store, eventHub);
        MapFileEndpoints(app, store, eventHub);
        MapPairingEndpoints(app, store, eventHub);
        MapTempShareEndpoints(app, store, eventHub);

        return app;
    }

    private static void MapEventEndpoints(WebApplication app, ServerStore store, ServerEventHub eventHub)
    {
        app.MapGet("/api/events", async (HttpRequest request, HttpResponse response) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var initial = new ServerEvent
            {
                Type = "events.connected",
                Data = new Dictionary<string, object?>
                {
                    ["actorId"] = auth.ActorId,
                    ["permission"] = auth.Permission
                }
            };

            await WriteSseStream(
                response,
                eventHub.Subscribe(),
                serverEvent => AccessPolicy.CanReceiveServerEvent(auth, serverEvent),
                new[] { initial },
                request.HttpContext.RequestAborted,
                () =>
                {
                    auth = store.Authenticate(request);
                    return CanRead(auth) ? null : new ServerEvent
                    {
                        Type = "clients.changed",
                        Data = new() { ["actorId"] = initial.Data["actorId"], ["clientId"] = initial.Data["actorId"], ["enabled"] = false }
                    };
                });
        });

        app.MapGet("/api/pair/events", async (HttpRequest request, HttpResponse response, string? requestId) =>
        {
            if (string.IsNullOrWhiteSpace(requestId))
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
                await response.WriteAsync("requestId is required", request.HttpContext.RequestAborted);
                return;
            }

            // 先订阅再读状态，避免漏掉同时到达的审批结果。
            var subscription = eventHub.Subscribe();
            var pending = store.PairStatus(requestId.Trim());
            if (pending == null)
            {
                await subscription.DisposeAsync();
                response.StatusCode = StatusCodes.Status404NotFound;
                await response.WriteAsync("配对请求不存在", request.HttpContext.RequestAborted);
                return;
            }

            ServerEvent? FinalStatus()
            {
                var latest = store.PairStatus(pending.RequestId) ?? pending;
                return latest.Status == PairStatuses.Pending ? null : PairStatusEvent(latest);
            }

            await WriteSseStream(response, subscription,
                serverEvent => PairEventMatches(serverEvent, requestId),
                new[] { PairStatusEvent(pending) }, request.HttpContext.RequestAborted, FinalStatus);
        }).RequireRateLimiting(DeploymentSecurity.PairStatusRatePolicy);
    }

    private static void MapDeviceEndpoints(WebApplication app, ServerStore store)
    {
        app.MapGet("/api/ping", () => Results.Ok(new
        {
            message = "LanFileServer running",
            time = DateTime.Now
        }));

        app.MapGet("/api/device", () =>
        {
            var config = store.DeviceSnapshot();
            string host = NetworkHelpers.GetLocalIPv4();
            var network = NetworkPayload(store, config, host);
            return Results.Ok(new
            {
                scheme = "lan-file-access",
                serverVersion = "3.0.0",
                capabilities = new { thumbnails = false, validatedRanges = true, downloadMetadata = true, downloadVerification = true, resumableUploads = true, directoryUploads = true, transferHistory = true, mediaHls = false, mediaTracks = false },
                version = config.Version,
                deviceId = config.ServerId,
                deviceName = config.ServerName,
                host,
                port = config.Port,
                discoveryPort = DiscoveryBroadcastService.BroadcastPort,
                http = network.http,
                https = network.https,
                preferredAppBaseUrl = network.preferredAppBaseUrl,
                tempShareBaseUrl = network.tempShareBaseUrl,
                serverFingerprint = SecurityHelpers.Sha256(config.ServerId)[..16],
                certificateFingerprint = network.certificateFingerprint
            });
        });
    }

    private static void MapAdminEndpoints(WebApplication app, ServerStore store, ServerEventHub eventHub)
    {
        app.MapGet("/api/admin/updates", (HttpRequest request) =>
        {
            if (!store.Authenticate(request).IsAdmin)
            {
                return Results.Unauthorized();
            }
            return Results.Ok(store.UpdatePreferences().Summary());
        });

        app.MapPost("/api/admin/updates", (HttpRequest request, UpdateChoice input) =>
        {
            if (!store.Authenticate(request).IsAdmin)
            {
                return Results.Unauthorized();
            }
            var updated = store.SetUpdates(input);
            return updated == null ? Results.BadRequest("请核对 HTTPS 清单地址或刷新版本信息。") : Results.Ok(updated.Summary());
        });

        app.MapPost("/api/admin/updates/check", async (HttpRequest request, bool manual, CancellationToken ct) =>
        {
            if (!store.Authenticate(request).IsAdmin)
            {
                return Results.Unauthorized();
            }
            var result = await store.CheckVersionAsync(manual, ct);
            return Results.Ok(result.Summary());
        });

        app.MapGet("/api/admin/config", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var config = store.Snapshot();
            string host = NetworkHelpers.GetLocalIPv4();
            var network = NetworkPayload(store, config, host);
            string baseUrl = network.tempShareBaseUrl;

            return Results.Ok(new
            {
                config.Version,
                config.ServerId,
                config.ServerName,
                config.DefaultPickupTitle,
                updates = config.Updates.Summary(),
                config.Port,
                host,
                configPath = store.ConfigPath,
                desktopIntegration = AppPaths.DesktopIntegration,
                windowsPaths = OperatingSystem.IsWindows(),
                discoveryPort = DiscoveryBroadcastService.BroadcastPort,
                networkSecurity = SafeNetworkSecurity(config.NetworkSecurity),
                http = network.http,
                https = network.https,
                preferredAppBaseUrl = network.preferredAppBaseUrl,
                tempShareBaseUrl = network.tempShareBaseUrl,
                sharedRoots = config.SharedRoots,
                clients = config.Clients.Select(x => new
                {
                    x.ClientId,
                    x.ClientName,
                    x.Permission,
                    x.Enabled,
                    x.Rights,
                    x.Account,
                    x.Role,
                    x.RestrictToAssignedRoots,
                    x.RootPermissions,
                    x.CreatedAt,
                    x.LastSeenAt,
                    x.TokenExpiresAt,
                    x.TokenRotatedAt
                }),
                tempShares = config.TempShares.Select(x => new
                {
                    x.Id,
                    x.Name,
                    x.Items,
                    x.CreatedAt,
                    x.ExpiresAt,
                    x.DownloadCount,
                    x.MaxDownloads,
                    x.Revoked,
                    url = TempShareUrl(baseUrl, x)
                }),
                logs = store.Audit.Search(pageSize: 80).Items
            });
        });

        app.MapPost("/api/admin/device", (HttpRequest request, DeviceUpdateRequest update) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            ServerConfig config;
            try { config = store.UpdateDevice(update); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
            eventHub.Publish("device.updated", new Dictionary<string, object?>
            {
                ["serverId"] = config.ServerId,
                ["serverName"] = config.ServerName
            });
            return Results.Ok(config);
        });

        app.MapGet("/api/admin/network-security", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var config = store.Snapshot();
            string host = NetworkHelpers.GetLocalIPv4();
            var network = NetworkPayload(store, config, host);
            return Results.Ok(new
            {
                settings = SafeNetworkSecurity(config.NetworkSecurity),
                certificate = config.NetworkSecurity.DeploymentMode == DeploymentModes.ReverseProxy
                    ? new HttpsCertificateInfo { Available = false }
                    : CertificateHelpers.GetHttpsCertificateInfo(store),
                http = network.http,
                https = network.https,
                preferredAppBaseUrl = network.preferredAppBaseUrl,
                tempShareBaseUrl = network.tempShareBaseUrl
            });
        }).RequireRateLimiting(DeploymentSecurity.AdminRatePolicy);

        app.MapGet("/api/admin/network-security/proxy-config", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            ServerConfig config = store.Snapshot();
            return Results.Ok(new
            {
                provider = config.NetworkSecurity.ReverseProxyProvider,
                content = ReverseProxyConfigGenerator.Generate(config)
            });
        }).RequireRateLimiting(DeploymentSecurity.AdminRatePolicy);

        app.MapPost("/api/admin/network-security", (HttpRequest request, NetworkSecurityUpdateRequest update) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            try
            {
                var settings = store.UpdateNetworkSecurity(update);
                eventHub.Publish("network-security.changed", new Dictionary<string, object?>
                {
                    ["enableHttp"] = settings.EnableHttp,
                    ["enableHttps"] = settings.EnableHttps,
                    ["httpsMode"] = settings.HttpsMode,
                    ["httpsPort"] = settings.HttpsPort,
                    ["restartRequired"] = true
                });
                return Results.Ok(new
                {
                    message = "网络安全配置已保存，端口或证书变化需要重启服务后生效。",
                    restartRequired = true,
                    settings = SafeNetworkSecurity(settings)
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        }).RequireRateLimiting(DeploymentSecurity.AdminRatePolicy);

        app.MapPost("/api/admin/roots", (HttpRequest request, AddRootRequest add) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            try
            {
                bool existed = store.FindRootByPath(add.Path) != null;
                var root = store.AddRoot(add);
                store.AddLog(request, auth, "root-grant", root.Id, root.Permission);
                PublishRootChanged(eventHub, existed ? "updated" : "added", root);
                return Results.Ok(root);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPut("/api/admin/roots/{rootId}", (HttpRequest request, string rootId, UpdateRootRequest update) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            try
            {
                var root = store.UpdateRoot(rootId, update);
                if (root == null)
                {
                    return Results.NotFound("共享路径不存在");
                }

                store.AddLog(request, auth, "root-grant", root.Id, root.Permission);
                PublishRootChanged(eventHub, "updated", root);
                return Results.Ok(root);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapDelete("/api/admin/roots/{rootId}", (HttpRequest request, string rootId) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            if (!store.RemoveRoot(rootId))
            {
                return Results.NotFound("共享路径不存在");
            }

            store.AddLog(request, auth, "root-revoke", rootId, "ok");
            PublishRootChanged(eventHub, "removed", rootId: rootId);
            return Results.Ok(new { message = "共享路径已删除" });
        });

        app.MapGet("/api/admin/clients", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            return auth.IsAdmin
                ? Results.Ok(store.Clients().Select(client => new
                {
                    client.ClientId,
                    client.ClientName,
                    client.Permission,
                    client.Enabled,
                    client.Rights,
                    client.Account,
                    client.Role,
                    client.RestrictToAssignedRoots,
                    client.RootPermissions,
                    client.CreatedAt,
                    client.LastSeenAt,
                    client.TokenExpiresAt,
                    client.TokenRotatedAt
                }))
                : Results.Unauthorized();
        });

        app.MapPost("/api/admin/clients/{clientId}", (HttpRequest request, string clientId, ClientPermissionRequest update) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            if ((update.Account == null) != (update.Role == null) ||
                update.Role is not (null or "custom" or "reader" or "restricted") ||
                update.Account is { } name && (name.Length > 64 || name.Any(char.IsControl)))
            {
                return Results.BadRequest("账号或角色无效");
            }
            var client = store.UpdateClient(clientId, update);
            if (client == null)
            {
                return Results.NotFound("客户端不存在");
            }

            store.AddLog(request, auth, "client-grant", clientId, JsonSerializer.Serialize(new { client.Account, client.Role, client.Enabled, client.Permission, client.Rights, client.RestrictToAssignedRoots, client.RootPermissions }));
            PublishClientChanged(eventHub, "updated", client);
            if (update.Role != null && client.Account.Length > 0)
            {
                foreach (var peer in store.Clients().Where(c => c.ClientId != clientId && c.Account.Equals(client.Account, StringComparison.OrdinalIgnoreCase)))
                {
                    PublishClientChanged(eventHub, "updated", peer);
                }
            }
            return Results.Ok(new { client.ClientId, client.Permission, client.Rights, client.Enabled, client.RestrictToAssignedRoots, client.RootPermissions });
        });

        app.MapDelete("/api/admin/clients/{clientId}", (HttpRequest request, string clientId) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            if (!store.RemoveClient(clientId))
            {
                return Results.NotFound("客户端不存在");
            }

            store.AddLog(request, auth, "client-revoke", clientId, "ok");
            eventHub.Publish("clients.changed", new Dictionary<string, object?>
            {
                ["action"] = "removed",
                ["clientId"] = clientId
            });
            return Results.Ok(new { message = "客户端授权已撤销" });
        });

        app.MapGet("/api/admin/storage", (HttpRequest request) =>
        {
            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return store.Authenticate(request).IsAdmin
                ? Results.Ok(store.RootSnapshot().Select(StorageCapacity.Read).ToArray())
                : Results.Unauthorized();
        });

        app.MapPost("/api/transfers/{kind}/{id:guid}/outcome", (HttpRequest request, string kind, Guid id, TransferMonitor.ClientOutcome outcome) =>
        {
            var auth = store.Authenticate(request);
            return auth.IsAuthenticated ? store.Transfers.NoteClient(ResumableUploads.Owner(auth), id, kind, outcome) : Results.Unauthorized();
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapGet("/api/transfers/{kind}/{id:guid}", (HttpRequest request, string kind, Guid id) =>
        {
            request.HttpContext.Response.Headers.CacheControl = "private, no-store";
            var auth = store.Authenticate(request);
            if (!auth.IsAuthenticated)
            {
                return Results.Unauthorized();
            }

            var task = store.Transfers.Find(ResumableUploads.Owner(auth), id, kind);
            return task == null ? Results.NotFound() : Results.Ok(task);
        });

        app.MapGet("/api/admin/transfers", (HttpRequest request) =>
        {
            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return store.Authenticate(request).IsAdmin
                ? Results.Ok(store.Transfers.Snapshot())
                : Results.Unauthorized();
        });

        app.MapGet("/api/admin/logs", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            return auth.IsAdmin
                ? Results.Ok(store.Audit.Search(pageSize: 200).Items)
                : Results.Unauthorized();
        });

        app.MapGet("/api/admin/logs/search", (
            HttpRequest request,
            int? page,
            int? pageSize,
            string? client,
            string? from,
            string? to,
            string? id,
            string? path) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(store.Audit.Search(page, pageSize, client, ParseQueryTime(from), ParseQueryTime(to), id, path));
        });

        app.MapGet("/api/admin/startup-command", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            if (!AppPaths.DesktopIntegration)
            {
                return Results.Ok(new { note = "请通过系统服务管理器或容器配置自动启动。", command = "" });
            }
            string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LanFileServer.exe");
            return Results.Ok(new
            {
                note = "以管理员身份运行 PowerShell 或 CMD 后执行以下命令，可注册为开机自启动 Windows 服务。",
                command = $"sc.exe create LanFileServer binPath= \"{exe}\" start= auto DisplayName= \"LanFileServer\""
            });
        });
    }

    private sealed record DirectoryUpload(string RootId, string Path, string RelativePath);

    /// <summary>从已存在的授权目录逐层创建子目录，允许并发任务重复请求同一目录。</summary>
    private static IResult EnsureUploadDirectory(ServerStore store, ServerEventHub events, HttpRequest request, DirectoryUpload input)
    {
        var auth = store.Authenticate(request);
        if (!auth.IsAuthenticated)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(input.RootId) || input.Path is not { Length: <= 4096 } ||
            input.RelativePath is not { Length: > 0 and <= 4096 } || input.Path.Contains(':') ||
            input.Path.Replace('\\', '/').Split('/').Any(x => x is "." or ".."))
        {
            return Results.BadRequest();
        }
        var root = store.FindRoot(input.RootId);
        if (root == null || !AccessPolicy.Effective(auth, root).CreateFolder || !EnsureRootAllowed(root, out _))
        {
            return WriteAccessDenied(auth);
        }
        var names = input.RelativePath.Split('/');
        if (names.Length > 64 || names.Any(name => !FileAccessHelpers.TryNormalizeEntryName(name, out string clean)
            || clean != name || name.Length > 255 || name.Contains(':') || FileAccessHelpers.IsUploadStage(name)))
        {
            return Results.BadRequest();
        }
        try
        {
            string current = FileAccessHelpers.SafePath(root.PhysicalPath, input.Path);
            if (!Directory.Exists(current))
            {
                return Results.NotFound();
            }
            bool created = false;
            foreach (var name in names)
            {
                current = FileAccessHelpers.SafePath(current, name);
                if (File.Exists(current))
                {
                    return Results.Conflict();
                }
                if (!Directory.Exists(current))
                {
                    Directory.CreateDirectory(current);
                    created = true;
                }
            }
            if (created)
            {
                store.AddLog(request, auth, "mkdir", $"{root.Id}:{FileAccessHelpers.ToVirtualPath(root.PhysicalPath, current)}", "ok");
                PublishFilesChanged(events, "api-mkdir", root, input.Path, 1);
            }
            return Results.NoContent();
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(403);
        }
        catch (Exception e) when (e is ArgumentException or PathTooLongException)
        {
            return Results.BadRequest();
        }
        catch (IOException)
        {
            return Results.Conflict();
        }
    }

    private static bool ValidDigest(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);

    /// <summary>在下载结束后比较暂存副本和当前源文件，不缓存摘要，也不延迟首字节。</summary>
    private static async Task<IResult> VerifyDownloadAsync(ServerStore store, SemaphoreSlim slots,
        HttpRequest request, string rootId, string path)
    {
        request.HttpContext.Response.Headers.CacheControl = "private, no-store";
        var auth = store.Authenticate(request);
        var root = store.FindRoot(rootId);
        if (root == null || !AccessPolicy.Effective(auth, root).Download || !EnsureRootAllowed(root, out _))
        {
            return WriteAccessDenied(auth);
        }
        string digest = request.Headers["X-Content-SHA256"].ToString();
        string tag = request.Headers.IfMatch.ToString();
        if (!ValidDigest(digest) || string.IsNullOrEmpty(tag))
        {
            return Results.BadRequest("缺少版本号或摘要格式错误");
        }
        string physical = root.PhysicalPath;
        string full = FileAccessHelpers.SafePath(physical, path);
        if (AccessPolicy.Effective(auth, root).RequireApproval &&
            store.Approvals.Find(request, auth, root, path, full)?.State != "approved")
        {
            return WriteAccessDenied(auth);
        }
        IResult Finish(int code, string result)
        {
            store.AddLog(request, auth, "download-verify", $"{root.Id}:{path}", result);
            return Results.StatusCode(code);
        }
        bool SameVersion()
        {
            var info = new FileInfo(full);
            return info.Exists && tag == $"\"{FileAccessHelpers.FileVersion(info.Length, info.LastWriteTimeUtc)}\"";
        }
        var aborted = request.HttpContext.RequestAborted;
        if (!await slots.WaitAsync(TimeSpan.FromSeconds(2), aborted))
        {
            return Results.StatusCode(429);
        }
        try
        {
            if (!File.Exists(full))
            {
                return Finish(404, "missing");
            }

            if (!SameVersion())
            {
                return Finish(412, "changed");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(aborted);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            bool matches = await FileAccessHelpers.MatchesAsync(full, digest, timeout.Token);
            var current = store.FindRoot(rootId);
            var fresh = store.Authenticate(request);
            if (current == null || !AccessPolicy.Effective(fresh, current).Download || !EnsureRootAllowed(current, out _) ||
                !physical.Equals(current.PhysicalPath, SharedRootSafety.Comparison))
            {
                return Finish(fresh.IsAuthenticated ? 403 : 401, "denied");
            }
            FileAccessHelpers.SafePath(physical, path);
            if (!SameVersion())
            {
                return Finish(412, "changed");
            }

            if (matches && AccessPolicy.Effective(fresh, current).RequireApproval &&
                store.Approvals.Find(request, fresh, current, path, full, consume: true)?.State != "approved")
            {
                return Finish(403, "approval-expired");
            }
            return matches ? Finish(204, "ok") : Finish(422, "mismatch");
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            return Finish(503, "timeout");
        }
        catch (IOException)
        {
            return Finish(503, "io");
        }
        finally
        {
            slots.Release();
        }
    }

    private static void MapFileEndpoints(WebApplication app, ServerStore store, ServerEventHub eventHub)
    {
        app.MapGet("/api/admin/download-requests", (HttpRequest request) =>
            store.Authenticate(request).IsAdmin ? Results.Ok(store.Approvals.Pending()) : Results.Unauthorized());

        app.MapPost("/api/admin/download-requests/{id:guid}", (HttpRequest request, Guid id, bool allow) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }
            var row = store.Approvals.Decide(id, allow);
            if (row == null)
            {
                return Results.NotFound();
            }
            store.AddLog(request, auth, "download-review", $"{row.ClientId}:{row.RootId}:{row.Path}", row.State);
            return Results.NoContent();
        });

        app.MapPost("/api/download-requests", (HttpRequest request, string rootId, string path) =>
        {
            var auth = store.Authenticate(request);
            var root = store.FindRoot(rootId);
            if (root == null || AccessPolicy.Effective(auth, root) is not { Download: true, RequireApproval: true } ||
                !EnsureRootAllowed(root, out _))
            {
                return WriteAccessDenied(auth);
            }
            var full = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(full))
            {
                return Results.NotFound();
            }
            request.HttpContext.Response.Headers.CacheControl = "no-store";
            bool fresh = !request.Headers.ContainsKey(DownloadApprovals.Header);
            var row = fresh ? store.Approvals.Request(auth, root, path, full) : store.Approvals.Find(request, auth, root, path, full);
            if (row == null)
            {
                return Results.StatusCode(fresh ? 429 : 410);
            }
            if (fresh)
            {
                store.AddLog(request, auth, "download-request", $"{root.Id}:{path}", "pending");
            }
            request.HttpContext.Response.Headers[DownloadApprovals.Header] = row.Id.ToString();
            return Results.StatusCode(row.State switch { "approved" => 204, "pending" => 202, _ => 403 });
        });

        app.MapPost("/api/files/directories", (HttpRequest request, DirectoryUpload input) =>
            EnsureUploadDirectory(store, eventHub, request, input)).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        var uploads = new ResumableUploads(app, store, store.Transfers);
        var uploadRoutes = app.MapGroup("/api/uploads/{id:guid}")
            .RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);
        uploadRoutes.MapPost("", (HttpRequest request, Guid id, ResumableUploads.Start start) =>
            uploads.Handle(request, id, "open", start));
        uploadRoutes.MapPut("", (HttpRequest request, Guid id) => uploads.Handle(request, id, "chunk"));
        uploadRoutes.MapDelete("", (HttpRequest request, Guid id) => uploads.Handle(request, id, "cancel"));
        uploadRoutes.MapPost("/complete", (HttpRequest request, Guid id) =>
            uploads.Handle(request, id, "complete", published: (root, path) =>
                PublishFilesChanged(eventHub, "api-upload", root, path, 1)));

        app.MapGet("/api/files", (
            HttpRequest request,
            string? rootId,
            string? path,
            bool? paged,
            int? page,
            int? pageSize,
            string? sort,
            string? direction) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(rootId))
            {
                var roots = store.RootSnapshot()
                    .Select(root => new { Root = root, Permission = EffectiveRootPermission(auth, root) })
                    .Where(entry => entry.Permission != null)
                    .Select(entry => ToSharedRootFileItem(entry.Root, entry.Permission!, AccessPolicy.Effective(auth, entry.Root)))
                    .ToList();

                store.AddLog(request, auth, "list-roots", "/", "ok");
                var sortedRoots = SortFileItems(roots, sort, direction);
                return paged == true
                    ? Results.Ok(ToPagedResult(sortedRoots, page, pageSize))
                    : Results.Ok(sortedRoots);
            }

            var root = ResolveRoot(store, rootId);
            if (root == null)
            {
                return Results.BadRequest("请先在管理页面添加共享路径");
            }

            string? effectivePermission = EffectiveRootPermission(auth, root);
            if (effectivePermission == null)
            {
                return WriteAccessDenied(auth);
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound("文件夹不存在");
            }

            var rights = AccessPolicy.Effective(auth, root);
            var items = Directory.GetFileSystemEntries(fullPath)
                .Where(p => !FileAccessHelpers.IsUploadStage(p) && !FileAccessHelpers.IsReparsePoint(p))
                .Select(p => FileAccessHelpers.ToFileItem(root, p, effectivePermission, rights))
                .ToList();

            store.AddLog(request, auth, "list", $"{root.Id}:{path ?? "/"}", "ok");
            var sortedItems = SortFileItems(items, sort, direction);
            return paged == true
                ? Results.Ok(ToPagedResult(sortedItems, page, pageSize))
                : Results.Ok(sortedItems);
        });

        app.MapMethods("/api/download", new[] { HttpMethods.Get, HttpMethods.Head }, (HttpRequest request, string? rootId, string? path) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            IResult Send(Func<IResult> result) => store.Transfers.Download(request, auth,
                System.Text.Json.JsonSerializer.Serialize(new[] { rootId, path }), Path.GetFileName(path ?? ""), result);
            IResult Track(IResult error) => request.Headers.ContainsKey("X-Transfer-Id") ? Send(() => error) : error;

            var root = ResolveRoot(store, rootId);
            if (root == null)
            {
                return Track(Results.BadRequest("共享路径不存在"));
            }

            if (!AccessPolicy.Effective(auth, root).Download)
            {
                return Track(WriteAccessDenied(auth));
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Track(Results.BadRequest(rootMessage));
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(fullPath))
            {
                return Track(Results.NotFound("文件不存在"));
            }

            if (AccessPolicy.Effective(auth, root).RequireApproval &&
                store.Approvals.Find(request, auth, root, path!, fullPath)?.State != "approved")
            {
                return Track(WriteAccessDenied(auth));
            }
            // 续传预检与 GET 使用相同的授权和版本校验，但不重复计入下载记录。
            if (!HttpMethods.IsHead(request.Method))
            {
                store.AddLog(request, auth, "download", $"{root.Id}:{path}", "ok");
            }

            request.HttpContext.Response.Headers.CacheControl = "private, no-store";
            request.HttpContext.Response.Headers["X-LFS-Verify"] = "sha256";
            IResult OpenFile() => FileAccessHelpers.FileResult(fullPath, download: true, includeValidators: true);
            return HttpMethods.IsHead(request.Method) ? OpenFile() : Send(OpenFile);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        var verificationSlots = new SemaphoreSlim(2, 2);
        app.MapPost("/api/download/verify", (HttpRequest request, string rootId, string path) =>
            VerifyDownloadAsync(store, verificationSlots, request, rootId, path))
            .RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapGet("/api/view", (HttpRequest request, string? rootId, string? path) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            var root = ResolveRoot(store, rootId);
            if (root == null)
            {
                return Results.BadRequest("共享路径不存在");
            }

            if (!AccessPolicy.Effective(auth, root).Preview)
            {
                return WriteAccessDenied(auth);
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(fullPath))
            {
                return Results.NotFound("文件不存在");
            }

            store.AddLog(request, auth, "view", $"{root.Id}:{path}", "ok");
            return FileAccessHelpers.FileResult(fullPath, download: false, includeValidators: true);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapGet("/api/stream", (HttpRequest request, string? rootId, string? path) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            var root = ResolveRoot(store, rootId);
            if (root == null)
            {
                return Results.BadRequest("共享路径不存在");
            }

            var rights = AccessPolicy.Effective(auth, root);
            if (!rights.Preview)
            {
                return WriteAccessDenied(auth);
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(fullPath))
            {
                return Results.NotFound("文件不存在");
            }

            long started = StreamRangeEvents.Log.IsEnabled() ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            try
            {
                store.AddLog(request, auth, "stream", $"{root.Id}:{path}", "ok");
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                // 未提交审计记录前不打开原件，避免将存储异常误报为客户端网络超时。
                app.Logger.LogError(ex, "流式读取的审计记录未能提交");
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "审计存储暂不可用，请稍后重试");
            }
            long audited = started == 0 ? 0 : System.Diagnostics.Stopwatch.GetTimestamp();
            var result = FileAccessHelpers.FileResult(fullPath, download: false, includeValidators: true);
            // 仅向可直接下载的请求明确授权会话缓存。旧客户端和普通 HTTP 缓存不依赖这个提示。
            if (rights is { Download: true, RequireApproval: false, ProtectScreen: false })
            {
                request.HttpContext.Response.Headers["X-LFS-Session-Cache"] = "allow";
            }
            return started == 0 ? result : StreamRangeEvents.Measure(result, started, audited);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapGet("/api/preview/text", async (HttpRequest request, string? rootId, string? path, int? maxChars) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            var root = ResolveRoot(store, rootId);
            if (root == null)
            {
                return Results.BadRequest("共享路径不存在");
            }

            if (!AccessPolicy.Effective(auth, root).Preview)
            {
                return WriteAccessDenied(auth);
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(fullPath))
            {
                return Results.NotFound("文件不存在");
            }

            try
            {
                var preview = await PreviewHelpers.ReadTextPreviewAsync(fullPath, maxChars, request.HttpContext.RequestAborted);
                return Results.Ok(preview);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapGet("/api/thumbnail", (HttpRequest request, string? rootId, string? path, int? size) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            var root = ResolveRoot(store, rootId);
            if (root == null)
            {
                return Results.BadRequest("共享路径不存在");
            }

            if (!AccessPolicy.Effective(auth, root).Preview)
            {
                return WriteAccessDenied(auth);
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(fullPath))
            {
                return Results.NotFound("文件不存在");
            }

            return Results.StatusCode(StatusCodes.Status501NotImplemented);
        });

        app.MapPost("/api/upload", async (HttpRequest request, string? rootId, string? path) =>
        {
            var auth = store.Authenticate(request);
            var root = ResolveRoot(store, rootId);

            if (root == null)
            {
                return Results.BadRequest("共享路径不存在");
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            bool overwrite = request.Headers["X-LFS-Overwrite"].ToString() == "1";
            var rights = AccessPolicy.Effective(auth, root);
            if (!rights.Upload || (overwrite && !rights.Overwrite))
            {
                return WriteAccessDenied(auth);
            }

            string physical = root.PhysicalPath;
            bool StillWritable(bool needsFolder = false)
            {
                var current = store.FindRoot(root.Id);
                if (current == null || !physical.Equals(current.PhysicalPath, SharedRootSafety.Comparison) ||
                    !EnsureRootAllowed(current, out _))
                {
                    return false;
                }
                var latest = AccessPolicy.Effective(store.Authenticate(request), current);
                return latest.Upload && (!overwrite || latest.Overwrite) && (!needsFolder || latest.CreateFolder);
            }

            if (!request.HasFormContentType)
            {
                return Results.BadRequest("只支持 FormData 上传");
            }

            var cancellation = request.HttpContext.RequestAborted;
            var transferId = Guid.NewGuid();
            long received = 0;
            void Track(string state) => store.Transfers.Report(transferId, "upload", auth.ActorName,
                $"{root.Name}/{FileAccessHelpers.NormalizeRelativePath(path)}", received, request.ContentLength, state);
            Track("active");
            var original = request.Body;
            IFormCollection form;
            try
            {
                request.Body = new TransferMonitor.CountingStream(original, count =>
                {
                    received += count;
                    Track("active");
                });
                form = await request.ReadFormAsync(cancellation);
            }
            catch
            {
                Track(cancellation.IsCancellationRequested ? "cancelled" : "failed");
                throw;
            }
            finally
            {
                request.Body = original;
            }
            request.HttpContext.Response.OnCompleted(() =>
            {
                Track(request.HttpContext.Response.StatusCode == 200 ? "done" : "failed");
                return Task.CompletedTask;
            });
            if (form.Files.Count == 0)
            {
                return Results.BadRequest("未找到上传文件");
            }

            if (!StillWritable())
            {
                return WriteAccessDenied(store.Authenticate(request));
            }

            string targetFolder = FileAccessHelpers.SafePath(physical, path);
            if (!Directory.Exists(targetFolder))
            {
                return Results.NotFound("上传目标目录不存在");
            }

            var saved = new List<string>();
            var destinations = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
            foreach (var file in form.Files)
            {
                if (file.Headers.TryGetValue("X-Content-SHA256", out var hash) && !ValidDigest(hash.ToString()))
                {
                    return Results.BadRequest("文件摘要格式错误");
                }
                string safeName = SafeUploadRelativePath(file.FileName);
                string savePath = FileAccessHelpers.SafePath(targetFolder, safeName);
                if (!destinations.Add(savePath) || FileAccessHelpers.IsUploadStage(savePath))
                {
                    return Results.Conflict("本批次包含重名或保留名称，请重命名后重试");
                }
                if (!overwrite && (File.Exists(savePath) || Directory.Exists(savePath)))
                {
                    return Results.Conflict("同名文件已存在，未覆盖原件");
                }
                if (!Directory.Exists(Path.GetDirectoryName(savePath)) && !StillWritable(true))
                {
                    return WriteAccessDenied(store.Authenticate(request));
                }
                saved.Add(safeName);
            }

            for (int index = 0; index < saved.Count; index++)
            {
                if (!StillWritable())
                {
                    return WriteAccessDenied(store.Authenticate(request));
                }

                string ResolveDestination() => FileAccessHelpers.SafePath(FileAccessHelpers.SafePath(physical, path), saved[index]);
                string savePath = ResolveDestination();
                bool needsFolder = !Directory.Exists(Path.GetDirectoryName(savePath));
                if (!StillWritable(needsFolder))
                {
                    return WriteAccessDenied(store.Authenticate(request));
                }

                var file = form.Files[index];
                await using var source = file.OpenReadStream();
                try
                {
                    await FileAccessHelpers.SaveUploadAsync(source, savePath, cancellation,
                        () => StillWritable(needsFolder) && ResolveDestination() == savePath,
                        file.Headers["X-Content-SHA256"].FirstOrDefault(), overwrite);
                }
                catch (IOException) when (!overwrite && File.Exists(savePath))
                {
                    return Results.Conflict("同名文件已存在，未覆盖原件");
                }
                catch (InvalidDataException)
                {
                    store.AddLog(request, auth, "upload", $"{root.Id}:{path}", "mismatch");
                    return Results.UnprocessableEntity("上传内容校验失败，未替换该文件");
                }
                catch (UnauthorizedAccessException)
                {
                    store.AddLog(request, auth, "upload", $"{root.Id}:{path}", "denied");
                    return WriteAccessDenied(store.Authenticate(request));
                }
            }

            store.AddLog(request, auth, overwrite ? "overwrite" : "upload", $"{root.Id}:{path ?? "/"}", $"ok:{saved.Count}");
            PublishFilesChanged(eventHub, "api-upload", root, path, saved.Count);
            return Results.Ok(new { message = "文件上传成功", count = saved.Count, files = saved });
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapPost("/api/files/delete", (HttpRequest request, BatchFileRequest batch) =>
        {
            var auth = store.Authenticate(request);
            var items = FileAccessHelpers.NormalizeSelections(batch.Items);
            if (items.Count == 0)
            {
                return Results.BadRequest("未选择文件或文件夹");
            }

            var deleted = new List<FileSelection>();
            var missing = new List<FileSelection>();
            var resolvedItems = new List<(FileSelection Item, string FullPath)>();

            foreach (var item in items)
            {
                var root = ResolveRoot(store, item.RootId);
                if (root == null)
                {
                    return Results.BadRequest("共享路径已不存在，请刷新后重试");
                }

                if (!AccessPolicy.Effective(auth, root).Delete)
                {
                    return WriteAccessDenied(auth);
                }

                if (!EnsureRootAllowed(root, out string rootMessage))
                {
                    return Results.BadRequest(rootMessage);
                }

                string normalizedPath = FileAccessHelpers.NormalizeRelativePath(item.Path);
                if (string.IsNullOrWhiteSpace(normalizedPath))
                {
                    return Results.BadRequest("不能删除共享根目录");
                }

                string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, normalizedPath);
                resolvedItems.Add((item, fullPath));
            }

            if (items.Any(item => string.IsNullOrWhiteSpace(item.Etag)))
            {
                return Results.Text("缺少文件版本，请升级客户端并刷新列表", statusCode: 428);
            }

            var results = new List<object>();
            int failed = 0, changed = 0;
            foreach (var (item, fullPath) in resolvedItems)
            {
                void Record(string status, string message) =>
                    results.Add(new { item.RootId, path = "/" + item.Path, status, message });

                try
                {
                    lock (FileAccessHelpers.MutationGate)
                    {
                        var live = ResolveRoot(store, item.RootId);
                        if (live == null || !AccessPolicy.Effective(store.Authenticate(request), live).Delete ||
                            !EnsureRootAllowed(live, out _) || FileAccessHelpers.SafePath(live.PhysicalPath, item.Path) != fullPath)
                        {
                            failed++;
                            Record("failed", "共享路径或权限已变更");
                            continue;
                        }
                        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
                        {
                            missing.Add(item);
                            Record("missing", "已不存在，跳过");
                            continue;
                        }
                        var current = FileAccessHelpers.ToFileItem(live, fullPath);
                        if (current.Etag != item.Etag)
                        {
                            changed++;
                            Record("changed", "版本已变化，请刷新并重新确认");
                            continue;
                        }
                        if (current.Type == "folder")
                        {
                            Directory.Delete(fullPath, recursive: true);
                        }
                        else
                        {
                            File.Delete(fullPath);
                        }
                        deleted.Add(item);
                        Record("ok", "已删除");
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    Record("failed", "无法删除，请检查占用和权限后重试");
                }
            }

            var message = $"删除成功 {deleted.Count}，跳过 {missing.Count}，版本变化 {changed}，失败 {failed}";
            store.AddLog(request, auth, "delete", $"{items.Count} item(s)", message);
            foreach (var group in deleted.GroupBy(item => item.RootId, StringComparer.OrdinalIgnoreCase))
            {
                var changedRoot = ResolveRoot(store, group.Key);
                if (changedRoot != null)
                {
                    PublishFilesChanged(eventHub, "api-delete", changedRoot, "/", group.Count());
                }
            }

            if (items.Count == 1 && changed == 1)
            {
                return Results.Text("文件已变化，未删除。请刷新并重新确认", statusCode: 412);
            }
            return Results.Ok(new
            {
                message,
                deletedCount = deleted.Count,
                missingCount = missing.Count,
                failedCount = failed,
                changedCount = changed,
                results,
                deleted,
                missing
            });
        });

        app.MapPost("/api/files/rename", (HttpRequest request, FileRenameRequest rename) =>
        {
            var auth = store.Authenticate(request);
            var root = ResolveRoot(store, rename.RootId);
            if (root == null)
            {
                return Results.BadRequest("共享路径不存在");
            }

            var rights = AccessPolicy.Effective(auth, root);
            if (!rights.RenameFile && !rights.RenameFolder)
            {
                return WriteAccessDenied(auth);
            }

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string normalizedSource = FileAccessHelpers.NormalizeRelativePath(rename.Path);
            if (string.IsNullOrWhiteSpace(normalizedSource))
            {
                return Results.BadRequest("不能重命名共享根目录");
            }

            if (!FileAccessHelpers.TryNormalizeEntryName(rename.NewName, out string newName))
            {
                return Results.BadRequest("新名称无效，请勿包含路径分隔符或系统保留字符");
            }

            string sourcePath = FileAccessHelpers.SafePath(root.PhysicalPath, normalizedSource);
            bool isFile = File.Exists(sourcePath);
            bool isDirectory = Directory.Exists(sourcePath);
            if (!isFile && !isDirectory)
            {
                return Results.NotFound("文件或文件夹不存在");
            }

            if (!(isFile ? rights.RenameFile : rights.RenameFolder))
            {
                return WriteAccessDenied(auth);
            }
            if (isFile && !string.Equals(Path.GetExtension(sourcePath), Path.GetExtension(newName), StringComparison.Ordinal))
            {
                return Results.BadRequest("重命名不能新增、删除或更改扩展名");
            }

            string parentRelative = Path.GetDirectoryName(normalizedSource.Replace('/', Path.DirectorySeparatorChar))?
                .Replace('\\', '/') ?? "";
            string targetRelative = string.IsNullOrWhiteSpace(parentRelative)
                ? newName
                : $"{parentRelative}/{newName}";
            string targetPath = FileAccessHelpers.SafePath(root.PhysicalPath, targetRelative);

            if (string.Equals(sourcePath, targetPath, StringComparison.Ordinal))
            {
                return Results.BadRequest("新名称与当前名称相同");
            }

            if (!string.Equals(sourcePath, targetPath, SharedRootSafety.Comparison) &&
                (File.Exists(targetPath) || Directory.Exists(targetPath)))
            {
                return Results.Conflict("同名文件或文件夹已经存在");
            }

            if (string.IsNullOrWhiteSpace(rename.Etag))
            {
                return Results.Text("缺少文件版本，请升级客户端并刷新列表", statusCode: 428);
            }
            try
            {
                lock (FileAccessHelpers.MutationGate)
                {
                    var live = ResolveRoot(store, rename.RootId);
                    if (live == null || !EnsureRootAllowed(live, out _) ||
                        FileAccessHelpers.SafePath(live.PhysicalPath, normalizedSource) != sourcePath ||
                        FileAccessHelpers.SafePath(live.PhysicalPath, targetRelative) != targetPath)
                    {
                        return Results.StatusCode(403);
                    }
                    var allowed = AccessPolicy.Effective(store.Authenticate(request), live);
                    if (!(isFile ? allowed.RenameFile : allowed.RenameFolder))
                    {
                        return Results.StatusCode(403);
                    }
                    var current = FileAccessHelpers.ToFileItem(live, sourcePath);
                    if (current.Etag != rename.Etag || (current.Type == "file") != isFile)
                    {
                        return Results.Text("文件已变化，未重命名。请刷新并重新确认", statusCode: 412);
                    }
                    if (isFile)
                    {
                        File.Move(sourcePath, targetPath);
                    }
                    else
                    {
                        Directory.Move(sourcePath, targetPath);
                    }
                }
            }
            catch (IOException ex)
            {
                return Results.Conflict(ex.Message);
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.BadRequest(ex.Message);
            }

            string changedPath = FileAccessHelpers.ToVirtualPath(
                root.PhysicalPath,
                Path.GetDirectoryName(targetPath) ?? root.PhysicalPath);
            store.AddLog(request, auth, "rename", $"{root.Id}:{rename.Path}", $"ok:{newName}");
            PublishFilesChanged(eventHub, "api-rename", root, changedPath, 1);
            return Results.Ok(new
            {
                message = "重命名成功",
                item = FileAccessHelpers.ToFileItem(root, targetPath, EffectiveRootPermission(auth, root), AccessPolicy.Effective(auth, root))
            });
        });

        app.MapPost("/api/download-zip", (HttpRequest request, BatchFileRequest batch) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            var items = FileAccessHelpers.NormalizeSelections(batch.Items);
            IResult Track(IResult result, string name = "LanFileServer-selected.zip") =>
                result is IStatusCodeHttpResult { StatusCode: >= 400 } && !request.Headers.ContainsKey("X-Transfer-Id")
                    ? result : store.Transfers.Download(request, auth, System.Text.Json.JsonSerializer.Serialize(items), name, () => result);
            if (items.Count == 0)
            {
                return Track(Results.BadRequest("未选择文件或文件夹"));
            }

            var zip = new ZipDownload(request.HttpContext.RequestAborted);
            foreach (var item in items)
            {
                var root = ResolveRoot(store, item.RootId);
                if (root == null)
                {
                    return Track(Results.BadRequest("共享路径已不存在，请刷新后重试"));
                }
                if (AccessPolicy.Effective(auth, root) is not { Download: true, RequireApproval: false })
                {
                    return Track(WriteAccessDenied(auth));
                }
                if (!EnsureRootAllowed(root, out string rootMessage))
                {
                    return Track(Results.BadRequest(rootMessage));
                }
                if (!zip.Add(FileAccessHelpers.SafePath(root.PhysicalPath, item.Path), item.Path, root))
                {
                    return Track(Results.NotFound("选中的文件或目录已不可用，请刷新后重试"));
                }
            }
            string fileName = $"LanFileServer-selected-{DateTime.Now:yyyyMMddHHmmss}.zip";
            store.AddLog(request, auth, "download-zip", $"{items.Count} item(s)", "started");
            return Track(zip.Result(fileName), fileName);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);
    }

    private static void MapPairingEndpoints(WebApplication app, ServerStore store, ServerEventHub eventHub)
    {
        app.MapPost("/api/admin/pairing/start", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var config = store.DeviceSnapshot();
            string host = NetworkHelpers.GetLocalIPv4();
            var alternates = NetworkHelpers.PairingAddresses(store, config.NetworkSecurity, host);
            if (config.NetworkSecurity.DeploymentMode == DeploymentModes.Lan &&
                !store.GuestPickup.Allows(System.Net.IPAddress.Parse(host), "/api/device"))
            {
                if (alternates.Length == 0)
                {
                    return Results.BadRequest("当前网络仅供临时取件，请在其他网络配对");
                }
                host = alternates[0];
                alternates = alternates[1..];
            }
            var network = NetworkPayload(store, config, host);
            var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
            // 配对码只携带连接必要字段，省去证书描述、服务映射等大体积重复数据。
            var endpoint = network.https;
            var payload = new
            {
                scheme = "lan-file-access",
                version = config.Version,
                serverId = config.ServerId,
                serverName = config.ServerName,
                host,
                port = config.Port,
                fingerprint = SecurityHelpers.Sha256(config.ServerId)[..16],
                http = network.http,
                https = new { endpoint.enabled, endpoint.host, endpoint.port, endpoint.mode, endpoint.baseUrl },
                pairingHosts = alternates,
                preferredAppBaseUrl = network.preferredAppBaseUrl,
                tempShareBaseUrl = network.tempShareBaseUrl,
                certificateFingerprint = network.certificateFingerprint,
                pairCode = ticket.PairCode,
                expiresAt = new DateTimeOffset(ticket.ExpiresAt).ToUnixTimeMilliseconds()
            };
            string text = JsonSerializer.Serialize(payload);

            return Results.Ok(new
            {
                ticket.TicketId,
                ticket.PairCode,
                manualCode = ticket.Manual?.Code,
                ticket.ExpiresAt,
                payload,
                qrDataUrl = QrCodeHelpers.ToDataUrl(text)
            });
        });

        app.MapGet("/api/pair/manual/info", (HttpRequest request) =>
            ManualPairing.Exchange(request, store.ManualInfo))
            .RequireRateLimiting(DeploymentSecurity.PairingRatePolicy);

        app.MapPost("/api/pair/manual/start", (HttpRequest request, ManualHello hello) =>
            ManualPairing.Exchange(request, () => store.ManualStart(hello)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048))
            .RequireRateLimiting(DeploymentSecurity.PairingRatePolicy);

        app.MapPost("/api/pair/manual/finish", (HttpRequest request, ManualProof proof) =>
            ManualPairing.Exchange(request, () => store.ManualFinish(proof)))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(2048))
            .RequireRateLimiting(DeploymentSecurity.PairingRatePolicy);

        app.MapPost("/api/pair/request", (HttpRequest request, PairRequest pairRequest) =>
        {
            try
            {
                var pending = store.CreatePairRequest(pairRequest);
                store.AddLog(request, new AuthContext { ActorId = pending.ClientId, ActorName = pending.ClientName }, "pair-request", pending.RequestId, "pending");
                eventHub.Publish("pair.requested", PairEventData(pending));
                eventHub.Publish("pair.status", PairEventData(pending));
                return Results.Ok(new
                {
                    pending.RequestId,
                    pending.Status,
                    pending.ExpiresAt
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        }).RequireRateLimiting(DeploymentSecurity.PairingRatePolicy);

        app.MapGet("/api/pair/status", (string requestId) =>
        {
            var pending = store.PairStatus(requestId);
            if (pending == null)
            {
                return Results.NotFound("配对请求不存在");
            }

            var config = store.DeviceSnapshot();
            string host = NetworkHelpers.GetLocalIPv4();
            var network = NetworkPayload(store, config, host);
            return Results.Ok(new
            {
                pending.RequestId,
                pending.Status,
                pending.Permission,
                pending.ExpiresAt,
                pending.ClientTokenExpiresAt,
                token = pending.Status == PairStatuses.Approved ? pending.IssuedToken : null,
                server = pending.Status == PairStatuses.Approved ? new
                {
                    config.ServerId,
                    config.ServerName,
                    host,
                    config.Port,
                    fingerprint = SecurityHelpers.Sha256(config.ServerId)[..16],
                    http = network.http,
                    https = network.https,
                    preferredAppBaseUrl = network.preferredAppBaseUrl,
                    certificateFingerprint = network.certificateFingerprint
                } : null
            });
        }).RequireRateLimiting(DeploymentSecurity.PairStatusRatePolicy);

        app.MapGet("/api/admin/pairing/requests", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(store.PairRequests().Select(x => new
            {
                x.RequestId,
                x.ClientId,
                x.ClientName,
                x.Status,
                x.Permission,
                x.CreatedAt,
                x.ExpiresAt
            }));
        });

        app.MapPost("/api/admin/pairing/requests/{requestId}/approve", (HttpRequest request, string requestId, PairDecisionRequest decision) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var pending = store.ApprovePairRequest(requestId, decision.Permission);
            if (pending == null)
            {
                return Results.NotFound("配对请求不存在");
            }

            store.AddLog(request, auth, "pair-approved", pending.ClientId, pending.Permission);
            eventHub.Publish("pair.status", PairEventData(pending));
            eventHub.Publish("clients.changed", new Dictionary<string, object?>
            {
                ["action"] = "paired",
                ["clientId"] = pending.ClientId,
                ["clientName"] = pending.ClientName,
                ["permission"] = pending.Permission,
                ["enabled"] = true
            });
            return Results.Ok(new { pending.RequestId, pending.Status, pending.Permission });
        });

        app.MapPost("/api/admin/pairing/requests/{requestId}/deny", (HttpRequest request, string requestId) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var pending = store.DenyPairRequest(requestId);
            if (pending == null)
            {
                return Results.NotFound("配对请求不存在");
            }

            eventHub.Publish("pair.status", PairEventData(pending));
            return Results.Ok(new { pending.RequestId, pending.Status });
        });
    }

    private static void MapTempShareEndpoints(WebApplication app, ServerStore store, ServerEventHub eventHub)
    {
        app.MapMethods("/api/admin/temp-shares/{id}/pickup", ["GET", "POST", "PUT", "DELETE"], (HttpRequest request, string id, string? address) =>
        {
            if (request.HttpContext.Connection.RemoteIpAddress is not { } peer ||
                !System.Net.IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer) ||
                !store.Authenticate(request).IsAdmin)
            {
                return Results.Unauthorized();
            }

            request.HttpContext.Response.Headers.CacheControl = "no-store";
            if (HttpMethods.IsPut(request.Method))
            {
                return System.Net.IPAddress.TryParse(address, out var ip) && store.GuestPickup.Bind(id, ip)
                    ? Results.NoContent() : Results.BadRequest();
            }
            if (HttpMethods.IsDelete(request.Method))
            {
                store.GuestPickup.End(id);
                return Results.NoContent();
            }
            var share = store.TempShares().FirstOrDefault(x => x.Id == id);
            if (share == null || share.Revoked || share.ExpiresAt <= DateTime.UtcNow)
            {
                return Results.NotFound();
            }

            if (HttpMethods.IsPost(request.Method) && (RemainingDownloads(share) == 0 || !store.GuestPickup.Begin(share)))
            {
                return Results.Conflict();
            }

            var progress = store.GuestPickup.Read(id);
            return progress == null ? Results.NotFound() : Results.Ok(new
            {
                progress.Delivered,
                progress.Total,
                progress.Active,
                remaining = RemainingDownloads(share)
            });
        });
        app.MapGet("/api/admin/temp-shares", (
            HttpRequest request,
            int? page,
            int? pageSize,
            string? client,
            string? from,
            string? to,
            string? id,
            string? path) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            string baseUrl = TempShareBaseUrl(store);
            var shares = store.TempShares().AsEnumerable();
            shares = FilterTimeRange(shares, from, to, share => share.CreatedAt);
            if (!string.IsNullOrWhiteSpace(client))
            {
                shares = shares.Where(share =>
                    Contains(share.CreatorId, client) ||
                    Contains(share.CreatorName, client));
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                shares = shares.Where(share => Contains(share.Id, id) || Contains(share.Name, id));
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                shares = shares.Where(share => Contains(TempSharePathText(share), path));
            }

            var projected = shares
                .OrderByDescending(x => x.CreatedAt)
                .Select(share => new
                {
                    share.Id,
                    share.Name,
                    share.Items,
                    share.CreatorId,
                    share.CreatorName,
                    share.CreatedAt,
                    share.ExpiresAt,
                    share.DownloadCount,
                    share.MaxDownloads,
                    remainingDownloads = RemainingDownloads(share),
                    limitReached = share.MaxDownloads > 0 && share.DownloadCount >= share.MaxDownloads,
                    share.Revoked,
                    url = TempShareUrl(baseUrl, share),
                    pathText = TempSharePathText(share)
                });

            return Results.Ok(ToPagedResult(projected, page, pageSize));
        });

        app.MapPost("/api/admin/temp-shares", (HttpRequest request, TempShareCreateRequest create) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            try
            {
                var share = store.CreateTempShare(create, auth);
                string url = TempShareUrl(TempShareBaseUrl(store), share);
                PublishTempShareChanged(eventHub, "created", share);
                return Results.Ok(new
                {
                    share.Id,
                    share.Name,
                    share.Items,
                    share.ExpiresAt,
                    share.MaxDownloads,
                    url,
                    qrDataUrl = QrCodeHelpers.ToDataUrl(url)
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPost("/api/admin/temp-shares/path", (HttpRequest request, TempSharePathRequest create) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var paths = create.Paths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .ToList();
            if (!string.IsNullOrWhiteSpace(create.Path))
            {
                paths.Add(create.Path);
            }

            paths = paths
                .Distinct(SharedRootSafety.Comparer)
                .ToList();

            if (paths.Count == 0)
            {
                return Results.BadRequest("分享路径不能为空");
            }

            try
            {
                var share = store.CreateTempShareForPaths(paths, create.Name, create.TtlMinutes, auth, create.MaxDownloads);
                string url = TempShareUrl(TempShareBaseUrl(store), share);
                PublishTempShareChanged(eventHub, "created", share);
                return Results.Ok(new
                {
                    share.Id,
                    share.Name,
                    share.Items,
                    share.ExpiresAt,
                    share.MaxDownloads,
                    url,
                    qrDataUrl = QrCodeHelpers.ToDataUrl(url)
                });
            }
            catch (Exception ex)
            {
                return Results.BadRequest(ex.Message);
            }
        });

        app.MapPut("/api/admin/temp-shares/{id}/title", (HttpRequest request, string id, [Microsoft.AspNetCore.Mvc.FromBody] string title) =>
        {
            if (!store.Authenticate(request).IsAdmin)
            {
                return Results.Unauthorized();
            }
            try
            {
                string? name = store.RenameTempShare(id, title);
                return name == null ? Results.NotFound() : Results.Ok(new { name });
            }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });

        app.MapDelete("/api/admin/temp-shares/{id}", (HttpRequest request, string id) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            if (!store.RevokeTempShare(id))
            {
                return Results.NotFound("临时分享不存在");
            }

            eventHub.Publish("temp-shares.changed", new Dictionary<string, object?>
            {
                ["action"] = "revoked",
                ["shareId"] = id
            });
            return Results.Ok(new { message = "临时分享已撤销" });
        });

        app.MapGet("/share/{id}", (string id, string? key) =>
        {
            var share = store.GetTempShare(id, key);
            if (share == null)
            {
                return Results.NotFound("临时分享不存在、已撤销、已过期或下载次数已用尽");
            }

            return Results.Content(HtmlPages.TempShare(share), "text/html; charset=utf-8");
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapGet("/share/{id}/download-all", (string id, string? key, CancellationToken cancellation) =>
        {
            var share = store.GetTempShare(id, key);
            return share == null
                ? Results.NotFound("临时分享不存在、已撤销、已过期或下载次数已用尽")
                : ShareArchive(store, eventHub, share, share.Items, share.Name, cancellation);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapPost("/share/{id}/download-selected", async (HttpRequest request, string id, string? key, CancellationToken cancellation) =>
        {
            var share = store.GetTempShare(id, key);
            if (share == null)
            {
                return Results.NotFound("临时分享已失效或下载次数已用尽");
            }
            if (!request.HasFormContentType || request.ContentLength is not (>= 1 and <= 65536))
            {
                return Results.BadRequest("请选择要打包的项目");
            }

            var form = await request.ReadFormAsync(cancellation);
            var selected = new SortedSet<int>();
            foreach (string? value in form["item"])
            {
                if (!int.TryParse(value, out int index) || index < 0 || index >= share.Items.Count)
                {
                    return Results.BadRequest("选择的项目无效");
                }
                selected.Add(index);
            }
            return selected.Count == 0
                ? Results.BadRequest("请选择要打包的项目")
                : ShareArchive(store, eventHub, share, selected.Select(i => share.Items[i]), share.Name, cancellation);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);

        app.MapGet("/share/{id}/download", (string id, string? key, string? rootId, string? path, int? item, CancellationToken cancellation) =>
        {
            var share = store.GetTempShare(id, key);
            if (share == null)
            {
                return Results.NotFound("临时分享不存在、已撤销、已过期或下载次数已用尽");
            }

            var selected = item.HasValue
                ? item.Value >= 0 && item.Value < share.Items.Count && rootId == null && path == null ? share.Items[item.Value] : null
                : share.Items.FirstOrDefault(x =>
                string.Equals(x.RootId, rootId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(FileAccessHelpers.NormalizeRelativePath(x.Path), FileAccessHelpers.NormalizeRelativePath(path), SharedRootSafety.Comparison));

            if (selected == null)
            {
                return Results.Unauthorized();
            }

            string fullPath;
            SharedRoot? root = null;

            if (!string.IsNullOrWhiteSpace(selected.PhysicalPath))
            {
                fullPath = selected.PhysicalPath;
                if (SharedRootSafety.IsBlockedDirectPath(fullPath) || FileAccessHelpers.PathTraversesReparsePoint(fullPath) || FileAccessHelpers.IsUploadStage(fullPath))
                {
                    return Results.NotFound("所选项目已不可用");
                }
            }
            else
            {
                root = store.FindRoot(selected.RootId);
                if (root == null)
                {
                    return Results.NotFound("共享路径不存在");
                }

                if (!EnsureRootAllowed(root, out string rootMessage))
                {
                    return Results.BadRequest(rootMessage);
                }

                fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, selected.Path);
            }

            if (selected.DirectoryAtCreation is bool expected && Directory.Exists(fullPath) != expected)
            {
                return Results.NotFound("分享项目类型已改变，请重新分享。");
            }

            if (File.Exists(fullPath))
            {
                if (!store.TryRecordTempShareDownload(id))
                {
                    return Results.BadRequest("下载次数已用尽");
                }

                PublishTempShareChanged(eventHub, "downloaded", share);
                return store.GuestPickup.Track(id, [share.Items.IndexOf(selected)], store.Transfers.Download(
                    FileAccessHelpers.FileResult(fullPath, download: true), "临时分享", Path.GetFileName(fullPath)));
            }

            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound("文件或文件夹不存在");
            }

            string name = root?.Name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
            return ShareArchive(store, eventHub, share, [selected], name, cancellation);
        }).RequireRateLimiting(DeploymentSecurity.TransferRatePolicy);
    }

    private static async Task WriteSseStream(
        HttpResponse response,
        ServerEventSubscription subscription,
        Func<ServerEvent, bool> shouldSend,
        IEnumerable<ServerEvent> initialEvents,
        CancellationToken cancellationToken,
        Func<ServerEvent?> terminalEvent)
    {
        response.ContentType = "text/event-stream; charset=utf-8";
        response.Headers.CacheControl = "no-cache";
        response.Headers.TryAdd("X-Accel-Buffering", "no");

        await using (subscription)
        {
            try
            {
                if (terminalEvent() is { } final)
                {
                    await WriteSseEvent(response, final, cancellationToken);
                    return;
                }
                foreach (var initialEvent in initialEvents)
                {
                    await WriteSseEvent(response, initialEvent, cancellationToken);
                }

                using var heartbeat = new PeriodicTimer(SseHeartbeatInterval);
                Task<bool> eventReady = subscription.Reader.WaitToReadAsync(cancellationToken).AsTask();
                Task<bool> heartbeatReady = heartbeat.WaitForNextTickAsync(cancellationToken).AsTask();

                while (!cancellationToken.IsCancellationRequested)
                {
                    await Task.WhenAny(eventReady, heartbeatReady);
                    if (heartbeatReady.IsCompleted)
                    {
                        if (!await heartbeatReady)
                        {
                            break;
                        }

                        if (terminalEvent() is { } expired)
                        {
                            await WriteSseEvent(response, expired, cancellationToken);
                            return;
                        }
                        await response.WriteAsync(": heartbeat\n\n", cancellationToken);
                        await response.Body.FlushAsync(cancellationToken);
                        heartbeatReady = heartbeat.WaitForNextTickAsync(cancellationToken).AsTask();
                    }

                    if (eventReady.IsCompleted)
                    {
                        if (!await eventReady)
                        {
                            break;
                        }

                        if (subscription.Reader.TryRead(out ServerEvent? serverEvent))
                        {
                            if (terminalEvent() is { } changed)
                            {
                                await WriteSseEvent(response, changed, cancellationToken);
                                return;
                            }
                            if (shouldSend(serverEvent))
                            {
                                await WriteSseEvent(response, serverEvent, cancellationToken);
                            }
                        }

                        eventReady = subscription.Reader.WaitToReadAsync(cancellationToken).AsTask();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Client closed the SSE connection.
            }
            catch (IOException)
            {
                // Client closed the SSE connection.
            }
        }
    }

    private static async Task WriteSseEvent(HttpResponse response, ServerEvent serverEvent, CancellationToken cancellationToken)
    {
        if (serverEvent.Id > 0)
        {
            await response.WriteAsync($"id: {serverEvent.Id}\n", cancellationToken);
        }

        await response.WriteAsync($"event: {serverEvent.Type}\n", cancellationToken);
        string json = JsonSerializer.Serialize(serverEvent, SseJsonOptions);
        foreach (string line in json.Split('\n'))
        {
            await response.WriteAsync($"data: {line}\n", cancellationToken);
        }

        await response.WriteAsync("\n", cancellationToken);
        await response.Body.FlushAsync(cancellationToken);
    }

    private static ServerEvent PairStatusEvent(PendingPairRequest pending)
    {
        return new ServerEvent
        {
            Type = "pair.status",
            Data = PairEventData(pending)
        };
    }

    private static Dictionary<string, object?> PairEventData(PendingPairRequest pending)
    {
        return new Dictionary<string, object?>
        {
            ["requestId"] = pending.RequestId,
            ["clientId"] = pending.ClientId,
            ["clientName"] = pending.ClientName,
            ["status"] = pending.Status,
            ["permission"] = pending.Permission,
            ["expiresAt"] = pending.ExpiresAt
        };
    }

    private static bool PairEventMatches(ServerEvent serverEvent, string requestId)
    {
        return string.Equals(serverEvent.Type, "pair.status", StringComparison.OrdinalIgnoreCase) &&
            serverEvent.Data.TryGetValue("requestId", out object? value) &&
            string.Equals(value?.ToString(), requestId.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static void PublishRootChanged(ServerEventHub eventHub, string action, SharedRoot? root = null, string? rootId = null)
    {
        eventHub.Publish("roots.changed", new Dictionary<string, object?>
        {
            ["action"] = action,
            ["rootId"] = root?.Id ?? rootId ?? "",
            ["rootName"] = root?.Name ?? "",
            ["permission"] = root?.Permission ?? ""
        });
    }

    private static void PublishClientChanged(ServerEventHub eventHub, string action, AuthorizedClient client)
    {
        eventHub.Publish("clients.changed", new Dictionary<string, object?>
        {
            ["action"] = action,
            ["clientId"] = client.ClientId,
            ["clientName"] = client.ClientName,
            ["permission"] = client.Permission,
            ["enabled"] = client.Enabled,
            ["restrictToAssignedRoots"] = client.RestrictToAssignedRoots,
            ["rootPermissions"] = client.RootPermissions.Select(permission => new
            {
                permission.RootId,
                permission.Permission
            }).ToList()
        });
    }

    private static void PublishFilesChanged(ServerEventHub eventHub, string source, SharedRoot root, string? path, int count)
    {
        eventHub.Publish("files.changed", new Dictionary<string, object?>
        {
            ["source"] = source,
            ["rootId"] = root.Id,
            ["rootName"] = root.Name,
            ["path"] = ToEventPath(path),
            ["count"] = count
        });
    }

    private static void PublishTempShareChanged(ServerEventHub eventHub, string action, TempShare share)
    {
        eventHub.Publish("temp-shares.changed", new Dictionary<string, object?>
        {
            ["action"] = action,
            ["shareId"] = share.Id,
            ["name"] = share.Name,
            ["downloadCount"] = share.DownloadCount,
            ["maxDownloads"] = share.MaxDownloads,
            ["revoked"] = share.Revoked,
            ["expiresAt"] = share.ExpiresAt
        });
    }

    private static string ToEventPath(string? path)
    {
        string normalized = FileAccessHelpers.NormalizeRelativePath(path);
        return string.IsNullOrWhiteSpace(normalized) ? "/" : "/" + normalized.TrimStart('/');
    }

    private static dynamic NetworkPayload(ServerStore store, ServerConfig config, string host)
    {
        var security = config.NetworkSecurity;
        bool publicMode = security.DeploymentMode != DeploymentModes.Lan;
        bool proxyMode = security.DeploymentMode == DeploymentModes.ReverseProxy;
        string httpBaseUrl = string.IsNullOrWhiteSpace(security.PublicHttpBaseUrl)
            ? $"http://{host}:{config.Port}"
            : security.PublicHttpBaseUrl!;
        string httpsBaseUrl = string.IsNullOrWhiteSpace(security.PublicHttpsBaseUrl)
            ? $"https://{host}:{security.HttpsPort}"
            : security.PublicHttpsBaseUrl!;
        var certificate = proxyMode
            ? new HttpsCertificateInfo { Available = false }
            : store.ListenerCertificate ?? CertificateHelpers.GetHttpsCertificateInfo(store);
        int publicHttpsPort = Uri.TryCreate(httpsBaseUrl, UriKind.Absolute, out Uri? publicHttpsUri)
            ? publicHttpsUri.Port
            : security.HttpsPort;
        bool localHttpsAvailable = security.EnableHttps &&
            security.HttpsMode != HttpsModes.Disabled && certificate.Available;
        bool httpsAvailable = proxyMode
            ? !string.IsNullOrWhiteSpace(security.PublicHttpsBaseUrl)
            : localHttpsAvailable;
        string? certificateFingerprint = security.HttpsMode == HttpsModes.SelfSigned && !proxyMode
            ? certificate.FingerprintSha256
            : null;

        var http = new
        {
            enabled = publicMode ? !string.IsNullOrWhiteSpace(security.PublicHttpBaseUrl) : security.EnableHttp,
            host,
            port = config.Port,
            baseUrl = httpBaseUrl,
            purpose = "admin,temp-share,compat"
        };
        var https = new
        {
            enabled = httpsAvailable,
            host,
            port = publicHttpsPort,
            mode = proxyMode ? "proxy" : security.HttpsMode,
            baseUrl = httpsBaseUrl,
            certificateFingerprint,
            certificateSubject = certificate.Subject,
            certificateNotAfter = certificate.NotAfter,
            publicBaseUrl = security.PublicHttpsBaseUrl,
            endpoints = security.Endpoints
        };

        return new
        {
            http,
            https,
            preferredAppBaseUrl = httpsAvailable ? httpsBaseUrl : httpBaseUrl,
            tempShareBaseUrl = publicMode && httpsAvailable
                ? httpsBaseUrl
                : security.EnableHttp ? httpBaseUrl : httpsBaseUrl,
            certificateFingerprint
        };
    }

    private static object SafeNetworkSecurity(NetworkSecurityConfig security)
    {
        return new
        {
            security.EnableHttp,
            security.EnableHttps,
            security.DeploymentMode,
            security.ReverseProxyProvider,
            security.HttpsPort,
            security.HttpsMode,
            security.PfxPath,
            hasPfxPassword = !string.IsNullOrEmpty(security.ProtectedPfxPassword) ||
                !string.IsNullOrEmpty(security.PfxPassword),
            security.PublicHttpsBaseUrl,
            security.PublicHttpBaseUrl,
            security.AdminAccessMode,
            security.TrustedAdminNetworks,
            security.TrustedProxyAddresses,
            security.AllowedHosts,
            security.AllowedCorsOrigins,
            security.RequireHttpsForRemote,
            security.EnableRateLimiting,
            security.ClientTokenLifetimeDays,
            security.MaxUploadBytes,
            security.Endpoints
        };
    }

    private static SharedRoot? ResolveRoot(ServerStore store, string? rootId)
    {
        if (!string.IsNullOrWhiteSpace(rootId))
        {
            return store.FindRoot(rootId.Trim());
        }

        return store.FirstRoot();
    }

    private static bool CanRead(AuthContext auth)
    {
        return auth.IsAuthenticated && Permissions.CanRead(auth.Permission);
    }

    private static string? EffectiveRootPermission(AuthContext auth, SharedRoot root)
    {
        return AccessPolicy.EffectiveRootPermission(auth, root);
    }

    private static IResult WriteAccessDenied(AuthContext auth)
    {
        return auth.IsAuthenticated
            ? Results.StatusCode(StatusCodes.Status403Forbidden)
            : Results.Unauthorized();
    }

    private static string LocalBaseUrl(int port)
    {
        return $"http://{NetworkHelpers.GetLocalIPv4()}:{port}";
    }

    private static string TempShareBaseUrl(ServerStore store)
    {
        var config = store.DeviceSnapshot();
        string host = NetworkHelpers.GetLocalIPv4();
        var network = NetworkPayload(store, config, host);
        return network.tempShareBaseUrl;
    }

    private static string TempShareUrl(string baseUrl, TempShare share)
    {
        return $"{baseUrl}/share/{Uri.EscapeDataString(share.Id)}?key={Uri.EscapeDataString(share.Key)}";
    }

    private static PagedResult<T> ToPagedResult<T>(IEnumerable<T> source, int? page, int? pageSize)
    {
        int normalizedPage = Math.Max(page ?? 1, 1);
        int normalizedPageSize = Math.Clamp(pageSize ?? 20, 5, 200);
        var items = source.ToList();
        int total = items.Count;

        return new PagedResult<T>
        {
            Items = items
                .Skip((normalizedPage - 1) * normalizedPageSize)
                .Take(normalizedPageSize)
                .ToList(),
            Page = normalizedPage,
            PageSize = normalizedPageSize,
            Total = total,
            TotalPages = total == 0 ? 1 : (int)Math.Ceiling(total / (double)normalizedPageSize)
        };
    }

    private static IEnumerable<T> FilterTimeRange<T>(
        IEnumerable<T> source,
        string? from,
        string? to,
        Func<T, DateTime> timeSelector)
    {
        DateTime? fromUtc = ParseQueryTime(from);
        DateTime? toUtc = ParseQueryTime(to);
        if (fromUtc.HasValue)
        {
            source = source.Where(item => timeSelector(item) >= fromUtc.Value);
        }

        if (toUtc.HasValue)
        {
            source = source.Where(item => timeSelector(item) <= toUtc.Value);
        }

        return source;
    }

    private static DateTime? ParseQueryTime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, out var offset))
        {
            return offset.UtcDateTime;
        }

        if (DateTime.TryParse(value, out var dateTime))
        {
            return DateTime.SpecifyKind(dateTime, DateTimeKind.Local).ToUniversalTime();
        }

        return null;
    }

    private static bool Contains(string? value, string? query)
    {
        return !string.IsNullOrWhiteSpace(query) &&
            (value ?? "").Contains(query.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<FileItem> SortFileItems(IEnumerable<FileItem> items, string? sort, string? direction)
    {
        bool descending = string.Equals(direction, "desc", StringComparison.OrdinalIgnoreCase);
        string sortKey = (sort ?? "name").Trim().ToLowerInvariant();
        var grouped = items.OrderByDescending(item => item.Type == "folder");

        return sortKey switch
        {
            "type" => descending
                ? grouped.ThenByDescending(FileExtension, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(FileExtension, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            "size" => descending
                ? grouped.ThenByDescending(item => item.Size).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.Size).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            "modified" => descending
                ? grouped.ThenByDescending(item => item.ModifiedTime).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.ModifiedTime).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
            _ => descending
                ? grouped.ThenByDescending(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
        };

        static string FileExtension(FileItem item) => item.Type == "folder" ? "" : Path.GetExtension(item.Name);
    }

    private static bool EnsureRootAllowed(SharedRoot root, out string message)
    {
        if (SharedRootSafety.IsProtectedSharedRoot(root.PhysicalPath))
        {
            message = "该共享路径指向磁盘根目录或系统目录，已被安全策略阻止。请在共享路径中改为明确的业务文件夹。";
            return false;
        }

        message = "";
        return true;
    }

    private static string TempSharePathText(TempShare share)
    {
        return string.Join(" ", share.Items.Select(item =>
            string.IsNullOrWhiteSpace(item.PhysicalPath)
                ? $"{item.RootId}:{item.Path}"
                : item.PhysicalPath));
    }

    private static int RemainingDownloads(TempShare share)
    {
        return share.MaxDownloads <= 0
            ? int.MaxValue
            : Math.Max(share.MaxDownloads - share.DownloadCount, 0);
    }

    private static FileItem ToSharedRootFileItem(SharedRoot root, string effectivePermission, FileRights rights)
    {
        DateTime modifiedUtc = Directory.Exists(root.PhysicalPath)
            ? Directory.GetLastWriteTimeUtc(root.PhysicalPath)
            : root.CreatedAt;

        return new FileItem
        {
            RootId = root.Id,
            Name = string.IsNullOrWhiteSpace(root.Name) ? root.Id : root.Name,
            Path = "/",
            Type = "folder",
            Size = 0,
            ModifiedTime = new DateTimeOffset(modifiedUtc).ToUnixTimeMilliseconds(),
            Etag = $"root-{modifiedUtc.Ticks}",
            Permission = effectivePermission,
            Rights = rights
        };
    }

    private static IResult ShareArchive(ServerStore store, ServerEventHub events, TempShare share,
        IEnumerable<FileSelection> items, string name, CancellationToken cancellation)
    {
        var zip = new ZipDownload(cancellation);
        foreach (var item in items)
        {
            cancellation.ThrowIfCancellationRequested();
            SharedRoot? root = null;
            string? path = item.PhysicalPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                root = store.FindRoot(item.RootId);
                if (root == null || !EnsureRootAllowed(root, out _))
                {
                    return Results.NotFound("共享路径已不可用");
                }
                path = FileAccessHelpers.SafePath(root.PhysicalPath, item.Path);
            }
            if ((item.DirectoryAtCreation is bool expected && Directory.Exists(path) != expected) ||
                (root == null && SharedRootSafety.IsBlockedDirectPath(path)) || !zip.Add(path, item.Path, root))
            {
                return Results.NotFound("所选项目已不可用，请重新选择");
            }
        }

        if (share.Items.Count == 0)
        {
            return Results.NotFound("没有可下载的项目");
        }
        cancellation.ThrowIfCancellationRequested();
        if (!store.TryRecordTempShareDownload(share.Id))
        {
            return Results.BadRequest("临时分享已失效或下载次数已用尽");
        }
        PublishTempShareChanged(events, "downloaded", share);
        string fileName = $"{SafeFileName(name)}-{DateTime.Now:yyyyMMddHHmmss}.zip";
        return store.GuestPickup.Track(share.Id, items.Select(item => share.Items.IndexOf(item)),
            store.Transfers.Download(zip.Result(fileName), "临时分享", fileName));
    }

    private static string SafeFileName(string value)
    {
        string fileName = string.IsNullOrWhiteSpace(value) ? "temp-share" : value.Trim();
        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            fileName = fileName.Replace(invalid, '-');
        }

        return fileName;
    }

    private static string SafeUploadRelativePath(string value)
    {
        string normalized = FileAccessHelpers.NormalizeRelativePath(value);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return "upload.bin";
        }

        var safeSegments = normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(segment =>
            {
                string safeSegment = segment;
                foreach (char invalid in Path.GetInvalidFileNameChars())
                {
                    safeSegment = safeSegment.Replace(invalid, '-');
                }

                return safeSegment.Trim();
            })
            .Where(segment => !string.IsNullOrWhiteSpace(segment) && segment != "." && segment != "..")
            .ToList();

        return safeSegments.Count == 0 ? "upload.bin" : string.Join("/", safeSegments);
    }
}
