using System.IO.Compression;
using System.Text.Json;

namespace LanFileServer;

/// <summary>
/// Registers all HTTP endpoints exposed by the LAN file server backend.
/// </summary>
public static class LanFileServerEndpoints
{
    /// <summary>The single CORS policy used by the local LAN backend.</summary>
    public const string CorsPolicyName = "AllowAll";

    /// <summary>Maps the service home page, admin page, API endpoints, pairing flow, and temp-share routes.</summary>
    public static WebApplication MapLanFileServerEndpoints(this WebApplication app)
    {
        var store = app.Services.GetRequiredService<ServerStore>();

        app.MapGet("/", () => Results.Content(HtmlPages.Home(), "text/html; charset=utf-8"));
        app.MapGet("/admin", () => Results.Content(HtmlPages.Admin(), "text/html; charset=utf-8"));

        MapDeviceEndpoints(app, store);
        MapAdminEndpoints(app, store);
        MapFileEndpoints(app, store);
        MapPairingEndpoints(app, store);
        MapTempShareEndpoints(app, store);

        return app;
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
            var config = store.Snapshot();
            return Results.Ok(new
            {
                scheme = "lan-file-access",
                version = config.Version,
                deviceId = config.ServerId,
                deviceName = config.ServerName,
                host = NetworkHelpers.GetLocalIPv4(),
                port = config.Port,
                discoveryPort = DiscoveryBroadcastService.BroadcastPort
            });
        });
    }

    private static void MapAdminEndpoints(WebApplication app, ServerStore store)
    {
        app.MapGet("/api/admin/config", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var config = store.Snapshot();
            string baseUrl = LocalBaseUrl(config.Port);

            return Results.Ok(new
            {
                config.Version,
                config.ServerId,
                config.ServerName,
                config.Port,
                host = NetworkHelpers.GetLocalIPv4(),
                configPath = store.ConfigPath,
                discoveryPort = DiscoveryBroadcastService.BroadcastPort,
                sharedRoots = config.SharedRoots,
                clients = config.Clients.Select(x => new
                {
                    x.ClientId,
                    x.ClientName,
                    x.Permission,
                    x.Enabled,
                    x.CreatedAt,
                    x.LastSeenAt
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
                logs = config.AccessLogs.OrderByDescending(x => x.Time).Take(80)
            });
        });

        app.MapPost("/api/admin/device", (HttpRequest request, DeviceUpdateRequest update) =>
        {
            var auth = store.Authenticate(request);
            return auth.IsAdmin ? Results.Ok(store.UpdateDevice(update)) : Results.Unauthorized();
        });

        app.MapPost("/api/admin/roots", (HttpRequest request, AddRootRequest add) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            try
            {
                return Results.Ok(store.AddRoot(add));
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
                return root == null ? Results.NotFound("共享路径不存在") : Results.Ok(root);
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

            return store.RemoveRoot(rootId)
                ? Results.Ok(new { message = "共享路径已删除" })
                : Results.NotFound("共享路径不存在");
        });

        app.MapGet("/api/admin/clients", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            return auth.IsAdmin ? Results.Ok(store.Clients()) : Results.Unauthorized();
        });

        app.MapPost("/api/admin/clients/{clientId}", (HttpRequest request, string clientId, ClientPermissionRequest update) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var client = store.UpdateClient(clientId, update);
            return client == null ? Results.NotFound("客户端不存在") : Results.Ok(client);
        });

        app.MapDelete("/api/admin/clients/{clientId}", (HttpRequest request, string clientId) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            return store.RemoveClient(clientId)
                ? Results.Ok(new { message = "客户端授权已撤销" })
                : Results.NotFound("客户端不存在");
        });

        app.MapGet("/api/admin/logs", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            return auth.IsAdmin
                ? Results.Ok(store.Snapshot().AccessLogs.OrderByDescending(x => x.Time).Take(200))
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

            var logs = store.Snapshot().AccessLogs.AsEnumerable();
            logs = FilterTimeRange(logs, from, to, log => log.Time);
            if (!string.IsNullOrWhiteSpace(client))
            {
                logs = logs.Where(log =>
                    Contains(log.ActorId, client) ||
                    Contains(log.ActorName, client) ||
                    Contains(log.RemoteIp, client));
            }

            if (!string.IsNullOrWhiteSpace(id))
            {
                logs = logs.Where(log =>
                    Contains(log.LogId, id) ||
                    Contains(log.ActorId, id) ||
                    Contains(log.Target, id));
            }

            if (!string.IsNullOrWhiteSpace(path))
            {
                logs = logs.Where(log => Contains(log.Target, path));
            }

            return Results.Ok(ToPagedResult(
                logs.OrderByDescending(x => x.Time),
                page,
                pageSize));
        });

        app.MapGet("/api/admin/startup-command", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            string exe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "LanFileServer.exe");
            return Results.Ok(new
            {
                note = "以管理员身份运行 PowerShell 或 CMD 后执行以下命令，可注册为开机自启动 Windows 服务。",
                command = $"sc.exe create LanFileServer binPath= \"{exe}\" start= auto DisplayName= \"LanFileServer\""
            });
        });
    }

    private static void MapFileEndpoints(WebApplication app, ServerStore store)
    {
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
                var roots = store.Snapshot().SharedRoots
                    .Select(ToSharedRootFileItem)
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

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound("文件夹不存在");
            }

            var items = Directory.GetFileSystemEntries(fullPath)
                .Select(p => FileAccessHelpers.ToFileItem(root, p))
                .ToList();

            store.AddLog(request, auth, "list", $"{root.Id}:{path ?? "/"}", "ok");
            var sortedItems = SortFileItems(items, sort, direction);
            return paged == true
                ? Results.Ok(ToPagedResult(sortedItems, page, pageSize))
                : Results.Ok(sortedItems);
        });

        app.MapGet("/api/download", (HttpRequest request, string? rootId, string? path) =>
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

            if (!EnsureRootAllowed(root, out string rootMessage))
            {
                return Results.BadRequest(rootMessage);
            }

            string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            if (!File.Exists(fullPath))
            {
                return Results.NotFound("文件不存在");
            }

            store.AddLog(request, auth, "download", $"{root.Id}:{path}", "ok");
            return FileAccessHelpers.FileResult(fullPath, download: true);
        });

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
            return FileAccessHelpers.FileResult(fullPath, download: false);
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

            if (!CanWrite(auth, root))
            {
                return Results.Unauthorized();
            }

            if (!request.HasFormContentType)
            {
                return Results.BadRequest("只支持 FormData 上传");
            }

            var form = await request.ReadFormAsync();
            if (form.Files.Count == 0)
            {
                return Results.BadRequest("未找到上传文件");
            }

            string targetFolder = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            Directory.CreateDirectory(targetFolder);

            var saved = new List<string>();
            foreach (var file in form.Files)
            {
                if (file.Length <= 0)
                {
                    continue;
                }

                string safeName = SafeUploadRelativePath(file.FileName);
                string savePath = FileAccessHelpers.SafePath(targetFolder, safeName);
                Directory.CreateDirectory(Path.GetDirectoryName(savePath) ?? targetFolder);
                await using var stream = new FileStream(savePath, FileMode.Create, FileAccess.Write, FileShare.None);
                await file.CopyToAsync(stream);
                saved.Add(safeName);
            }

            store.AddLog(request, auth, "upload", $"{root.Id}:{path ?? "/"}", $"ok:{saved.Count}");
            return Results.Ok(new { message = "文件上传成功", count = saved.Count, files = saved });
        });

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

            foreach (var item in items)
            {
                var root = ResolveRoot(store, item.RootId);
                if (root == null)
                {
                    return Results.BadRequest("共享路径已不存在，请刷新后重试");
                }

                if (!CanWrite(auth, root))
                {
                    return Results.Unauthorized();
                }

                if (!EnsureRootAllowed(root, out string rootMessage))
                {
                    return Results.BadRequest(rootMessage);
                }

                string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, item.Path);
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                    deleted.Add(item);
                }
                else if (Directory.Exists(fullPath))
                {
                    Directory.Delete(fullPath, recursive: true);
                    deleted.Add(item);
                }
                else
                {
                    missing.Add(item);
                }
            }

            store.AddLog(request, auth, "delete", $"{deleted.Count} item(s)", "ok");
            return Results.Ok(new { message = "批量删除完成", deletedCount = deleted.Count, missingCount = missing.Count, deleted, missing });
        });

        app.MapPost("/api/download-zip", (HttpRequest request, BatchFileRequest batch) =>
        {
            var auth = store.Authenticate(request);
            if (!CanRead(auth))
            {
                return Results.Unauthorized();
            }

            var items = FileAccessHelpers.NormalizeSelections(batch.Items);
            if (items.Count == 0)
            {
                return Results.BadRequest("未选择文件或文件夹");
            }

            var memoryStream = new MemoryStream();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var item in items)
                {
                    var root = ResolveRoot(store, item.RootId);
                    if (root == null)
                    {
                        memoryStream.Dispose();
                        return Results.BadRequest("共享路径已不存在，请刷新后重试");
                    }

                    if (!EnsureRootAllowed(root, out string rootMessage))
                    {
                        memoryStream.Dispose();
                        return Results.BadRequest(rootMessage);
                    }

                    string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, item.Path);
                    FileAccessHelpers.AddToZip(archive, root, fullPath, added);
                }
            }

            if (added.Count == 0)
            {
                memoryStream.Dispose();
                return Results.NotFound("没有可下载的文件");
            }

            memoryStream.Position = 0;
            string fileName = $"LanFileServer-selected-{DateTime.Now:yyyyMMddHHmmss}.zip";
            store.AddLog(request, auth, "download-zip", $"{items.Count} item(s)", "ok");
            return Results.File(memoryStream, "application/zip", fileName);
        });
    }

    private static void MapPairingEndpoints(WebApplication app, ServerStore store)
    {
        app.MapPost("/api/admin/pairing/start", (HttpRequest request) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
            var config = store.Snapshot();
            var payload = new
            {
                scheme = "lan-file-access",
                version = config.Version,
                serverId = config.ServerId,
                serverName = config.ServerName,
                host = NetworkHelpers.GetLocalIPv4(),
                port = config.Port,
                fingerprint = SecurityHelpers.Sha256(config.ServerId)[..16],
                pairCode = ticket.PairCode,
                expiresAt = new DateTimeOffset(ticket.ExpiresAt).ToUnixTimeMilliseconds()
            };
            string text = JsonSerializer.Serialize(payload);

            return Results.Ok(new
            {
                ticket.TicketId,
                ticket.PairCode,
                ticket.ExpiresAt,
                payload,
                qrDataUrl = QrCodeHelpers.ToDataUrl(text)
            });
        });

        app.MapPost("/api/pair/request", (HttpRequest request, PairRequest pairRequest) =>
        {
            try
            {
                var pending = store.CreatePairRequest(pairRequest);
                store.AddLog(request, new AuthContext { ActorId = pending.ClientId, ActorName = pending.ClientName }, "pair-request", pending.RequestId, "pending");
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
        });

        app.MapGet("/api/pair/status", (string requestId) =>
        {
            var pending = store.PairStatus(requestId);
            if (pending == null)
            {
                return Results.NotFound("配对请求不存在");
            }

            var config = store.Snapshot();
            return Results.Ok(new
            {
                pending.RequestId,
                pending.Status,
                pending.Permission,
                pending.ExpiresAt,
                token = pending.Status == PairStatuses.Approved ? pending.IssuedToken : null,
                server = pending.Status == PairStatuses.Approved ? new
                {
                    config.ServerId,
                    config.ServerName,
                    host = NetworkHelpers.GetLocalIPv4(),
                    config.Port,
                    fingerprint = SecurityHelpers.Sha256(config.ServerId)[..16]
                } : null
            });
        });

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
            return pending == null ? Results.NotFound("配对请求不存在") : Results.Ok(new { pending.RequestId, pending.Status, pending.Permission });
        });

        app.MapPost("/api/admin/pairing/requests/{requestId}/deny", (HttpRequest request, string requestId) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            var pending = store.DenyPairRequest(requestId);
            return pending == null ? Results.NotFound("配对请求不存在") : Results.Ok(new { pending.RequestId, pending.Status });
        });
    }

    private static void MapTempShareEndpoints(WebApplication app, ServerStore store)
    {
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

            string baseUrl = LocalBaseUrl(store.Port);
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
                string url = TempShareUrl(LocalBaseUrl(store.Port), share);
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
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (paths.Count == 0)
            {
                return Results.BadRequest("分享路径不能为空");
            }

            try
            {
                var share = store.CreateTempShareForPaths(paths, create.Name, create.TtlMinutes, auth, create.MaxDownloads);
                string url = TempShareUrl(LocalBaseUrl(store.Port), share);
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

        app.MapDelete("/api/admin/temp-shares/{id}", (HttpRequest request, string id) =>
        {
            var auth = store.Authenticate(request);
            if (!auth.IsAdmin)
            {
                return Results.Unauthorized();
            }

            return store.RevokeTempShare(id)
                ? Results.Ok(new { message = "临时分享已撤销" })
                : Results.NotFound("临时分享不存在");
        });

        app.MapGet("/share/{id}", (string id, string? key) =>
        {
            var share = store.GetTempShare(id, key);
            if (share == null)
            {
                return Results.NotFound("临时分享不存在、已撤销、已过期或下载次数已用尽");
            }

            return Results.Content(HtmlPages.TempShare(share), "text/html; charset=utf-8");
        });

        app.MapGet("/share/{id}/download-all", (string id, string? key) =>
        {
            var share = store.GetTempShare(id, key);
            if (share == null)
            {
                return Results.NotFound("临时分享不存在、已撤销、已过期或下载次数已用尽");
            }

            var memoryStream = new MemoryStream();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var item in share.Items)
                {
                    AddTempShareItemToZip(archive, store, item, added);
                }
            }

            if (added.Count == 0)
            {
                memoryStream.Dispose();
                return Results.NotFound("没有可下载的文件或文件夹");
            }

            memoryStream.Position = 0;
            if (!store.TryRecordTempShareDownload(id))
            {
                memoryStream.Dispose();
                return Results.BadRequest("下载次数已用尽");
            }

            string zipName = $"{SafeFileName(share.Name)}-{DateTime.Now:yyyyMMddHHmmss}.zip";
            return Results.File(memoryStream, "application/zip", zipName);
        });

        app.MapGet("/share/{id}/download", (string id, string? key, string? rootId, string? path) =>
        {
            var share = store.GetTempShare(id, key);
            if (share == null)
            {
                return Results.NotFound("临时分享不存在、已撤销、已过期或下载次数已用尽");
            }

            var item = share.Items.FirstOrDefault(x =>
                string.Equals(x.RootId, rootId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(FileAccessHelpers.NormalizeRelativePath(x.Path), FileAccessHelpers.NormalizeRelativePath(path), StringComparison.OrdinalIgnoreCase));

            if (item == null)
            {
                return Results.Unauthorized();
            }

            string fullPath;
            SharedRoot? root = null;

            if (!string.IsNullOrWhiteSpace(item.PhysicalPath))
            {
                fullPath = item.PhysicalPath;
            }
            else
            {
                root = ResolveRoot(store, rootId);
                if (root == null)
                {
                    return Results.NotFound("共享路径不存在");
                }

                if (!EnsureRootAllowed(root, out string rootMessage))
                {
                    return Results.BadRequest(rootMessage);
                }

                fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, path);
            }

            if (File.Exists(fullPath))
            {
                if (!store.TryRecordTempShareDownload(id))
                {
                    return Results.BadRequest("下载次数已用尽");
                }

                return FileAccessHelpers.FileResult(fullPath, download: true);
            }

            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound("文件或文件夹不存在");
            }

            var memoryStream = new MemoryStream();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                if (root == null)
                {
                    FileAccessHelpers.AddDirectPathToZip(archive, fullPath, added);
                }
                else
                {
                    FileAccessHelpers.AddToZip(archive, root, fullPath, added);
                }
            }

            if (added.Count == 0)
            {
                memoryStream.Dispose();
                return Results.NotFound("文件夹为空");
            }

            memoryStream.Position = 0;
            if (!store.TryRecordTempShareDownload(id))
            {
                memoryStream.Dispose();
                return Results.BadRequest("下载次数已用尽");
            }

            string zipName = root == null
                ? $"{Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))}-{DateTime.Now:yyyyMMddHHmmss}.zip"
                : $"{root.Name}-{DateTime.Now:yyyyMMddHHmmss}.zip";
            return Results.File(memoryStream, "application/zip", zipName);
        });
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

    private static bool CanWrite(AuthContext auth, SharedRoot root)
    {
        return auth.IsAuthenticated && Permissions.CanWrite(auth.Permission) && Permissions.CanWrite(root.Permission);
    }

    private static string LocalBaseUrl(int port)
    {
        return $"http://{NetworkHelpers.GetLocalIPv4()}:{port}";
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
                ? grouped.ThenByDescending(item => item.Type).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                : grouped.ThenBy(item => item.Type).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase),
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

    private static FileItem ToSharedRootFileItem(SharedRoot root)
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
            Etag = $"root-{modifiedUtc.Ticks}"
        };
    }

    private static void AddTempShareItemToZip(
        ZipArchive archive,
        ServerStore store,
        FileSelection item,
        HashSet<string> added)
    {
        if (!string.IsNullOrWhiteSpace(item.PhysicalPath))
        {
            FileAccessHelpers.AddDirectPathToZip(archive, item.PhysicalPath, added, item.Path);
            return;
        }

        var root = ResolveRoot(store, item.RootId);
        if (root == null)
        {
            return;
        }

        if (SharedRootSafety.IsProtectedSharedRoot(root.PhysicalPath))
        {
            return;
        }

        string fullPath = FileAccessHelpers.SafePath(root.PhysicalPath, item.Path);
        FileAccessHelpers.AddToZip(archive, root, fullPath, added);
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
