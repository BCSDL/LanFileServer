using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LanFileServer.Tests;

// 与配置测试共用一个 xUnit 类，避免并行改动进程级配置目录。
public sealed partial class CoreBehaviorTests
{
    [Fact]
    public async Task PickupTitles_DefaultOverrideAndRenameDoNotChangeFileAccess()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        string file = temp.Create("original.txt", "sample");
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "samples" });
        var original = store.CreateTempShareForPath(file, null, 10);
        Assert.Equal("文件取件", original.Name);
        store.UpdateDevice(new() { DefaultPickupTitle = "  项目交付  " });
        store.UpdateDevice(new() { ServerName = "studio" });
        Assert.Equal("项目交付", new ServerStore(AppContext.BaseDirectory).Snapshot().DefaultPickupTitle);
        var request = new TempShareCreateRequest { Items = [new() { RootId = root.Id, Path = "/original.txt" }] };
        Assert.Equal("项目交付", store.CreateTempShare(request).Name);
        request.Name = "客户副本";
        Assert.Equal("客户副本", store.CreateTempShare(request).Name);
        Assert.Equal("项目交付", store.CreateTempShareForPath(file, "  ", 10).Name);
        Assert.Equal("文件取件", original.Name);

        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        string endpoint = $"/api/admin/temp-shares/{original.Id}/title";
        string url = $"/share/{original.Id}?key={original.Key}";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PutAsJsonAsync(endpoint, "visitor")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        Assert.True((await http.PutAsJsonAsync(endpoint, "Batch <42>")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(endpoint, new string('a', 81))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync(endpoint, "A\nB")).StatusCode);
        http.DefaultRequestHeaders.Authorization = null;
        string page = await http.GetStringAsync(url);
        Assert.Contains("<h1>Batch &lt;42&gt;</h1>", page);
        Assert.Contains("original.txt", page);
        Assert.Equal(0, original.DownloadCount);
        store.UpdateDevice(new() { DefaultPickupTitle = " " });
        Assert.Equal("文件取件", store.RenameTempShare(original.Id, ""));
    }

    [Fact]
    public void Audit_MigratesOnceAndDoesNotRewriteConfiguration()
    {
        using var temp = new TransferDirectory();
        var first = new ServerStore(AppContext.BaseDirectory);
        var legacy = first.Snapshot();
        DateTime time = DateTime.UtcNow;
        legacy.AccessLogs.Add(new AccessLogEntry
        {
            LogId = "legacy",
            ActorName = "手机 Android",
            Target = "报告 50%_01",
            Time = time
        });
        string original = System.Text.Json.JsonSerializer.Serialize(legacy);
        File.WriteAllText(first.ConfigPath, original);
        var store = new ServerStore(AppContext.BaseDirectory);
        Assert.Empty(store.Snapshot().AccessLogs);
        Assert.DoesNotContain("legacy", File.ReadAllText(first.ConfigPath));
        Assert.Single(store.Audit.Search().Items);

        // 模拟事务已提交，而启动进程尚未来得及替换 JSON。
        File.WriteAllText(first.ConfigPath, original);
        store = new ServerStore(AppContext.BaseDirectory);
        Assert.Equal(1, store.Audit.Search().Total);
        var config = File.ReadAllBytes(store.ConfigPath);
        var backup = File.ReadAllBytes(store.ConfigPath + ".bak");
        store.AddLog(new Microsoft.AspNetCore.Http.DefaultHttpContext().Request, new AuthContext(), "list", "/", "ok");
        Assert.Equal(config, File.ReadAllBytes(store.ConfigPath));
        Assert.Equal(backup, File.ReadAllBytes(store.ConfigPath + ".bak"));
        var restarted = new ServerStore(AppContext.BaseDirectory);
        Assert.Equal(2, restarted.Audit.Search().Total);
        var result = restarted.Audit.Search(client: "android", id: "LEGACY", path: "50%_", fromUtc: time, toUtc: time);
        Assert.Equal("legacy", Assert.Single(result.Items).LogId);
        Assert.Empty(restarted.Audit.Search(path: "50__").Items);
    }

    [Fact]
    public void Audit_UnavailableDatabaseLeavesLegacyJsonIntact()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var config = store.Snapshot();
        config.AccessLogs.Add(new AccessLogEntry { LogId = "preserve" });
        string original = System.Text.Json.JsonSerializer.Serialize(config);
        File.WriteAllText(store.ConfigPath, original);
        Directory.CreateDirectory(Path.Combine(AppPaths.ConfigDirectory, "lanfileserver.audit.db"));
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => new ServerStore(AppContext.BaseDirectory));
        Assert.Equal(original, File.ReadAllText(store.ConfigPath));
    }

    [Fact]
    public void Audit_DuplicateLiveRecordRollsBackTheWholeBatch()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var first = new AccessLogEntry { LogId = "already-committed", Time = DateTime.UtcNow };
        store.Audit.Append([first]);
        Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
            store.Audit.Append([new AccessLogEntry { LogId = "must-rollback" }, first]));
        Assert.Equal(first.LogId, Assert.Single(store.Audit.Search().Items).LogId);
    }

    [Fact]
    public async Task Audit_StreamCommitFailureReturnsNoFileAndNextRequestCanRecover()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "media" });
        temp.Create("audit.mp4", "fixture-content");
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        http.DefaultRequestHeaders.Range = new(0, 6);
        string url = $"/api/stream?rootId={root.Id}&path=/audit.mp4";
        using var db = OpenAuditDatabase();
        using var sql = db.CreateCommand();
        sql.CommandText = """
            CREATE TRIGGER audit_test_failure BEFORE INSERT ON audit
            BEGIN SELECT RAISE(ABORT, 'synthetic failure'); END;
            """;
        sql.ExecuteNonQuery();
        using var rejected = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, rejected.StatusCode);
        Assert.Null(rejected.Content.Headers.ContentRange);
        Assert.DoesNotContain("fixture", await rejected.Content.ReadAsStringAsync());
        Assert.Empty(store.Audit.Search().Items);
        sql.CommandText = "DROP TRIGGER audit_test_failure";
        sql.ExecuteNonQuery();
        using var accepted = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.PartialContent, accepted.StatusCode);
        Assert.Equal("fixture", await accepted.Content.ReadAsStringAsync());
        Assert.Equal("stream", Assert.Single(store.Audit.Search().Items).Action);
    }

    private static Microsoft.Data.Sqlite.SqliteConnection OpenAuditDatabase()
    {
        var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(AppPaths.ConfigDirectory, "lanfileserver.audit.db"),
            Pooling = false,
            Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadWrite
        }.ToString());
        db.Open();
        return db;
    }

    [Fact]
    public async Task Audit_WritesRemainVisibleAcrossCheckpointsAndRestart()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        await using (var app = await StartLoopbackAsync(store))
        {
            using var db = OpenAuditDatabase();
            using var query = db.CreateCommand();
            query.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", query.ExecuteScalar());
            // 持有旧快照，覆盖回写暂时不能合并新页的情况。
            using var snapshot = db.BeginTransaction(deferred: true);
            query.Transaction = snapshot;
            query.CommandText = "SELECT count(*) FROM audit";
            Assert.Equal(0L, query.ExecuteScalar());
            await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(() =>
            {
                for (int i = 0; i < 48; i++)
                {
                    store.AddLog(new Microsoft.AspNetCore.Http.DefaultHttpContext().Request,
                        new AuthContext { ActorId = "device" }, "stream", $"{worker}/{i}", "ok");
                }
            })));
            Assert.Equal(0L, query.ExecuteScalar());
            Assert.Equal(192, store.Audit.Search().Total);
            snapshot.Commit();
            query.Transaction = null;
            Assert.Equal(192L, query.ExecuteScalar());
        }
        var restarted = new ServerStore(AppContext.BaseDirectory);
        var logs = restarted.Audit.Search(pageSize: 200);
        Assert.Equal(192, logs.Items.Select(row => row.LogId).Distinct().Count());
        Assert.Equal(192, logs.Items.Select(row => row.Target).Distinct().Count());
        using var reopened = OpenAuditDatabase();
        using var check = reopened.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        Assert.Equal("ok", check.ExecuteScalar());
    }

    [Fact]
    public async Task Audit_RetainsNewestAndPagesConcurrentWrites()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var time = DateTime.UtcNow.AddDays(-1);
        store.Audit.Append(Enumerable.Range(0, 2001).Select(i => new AccessLogEntry
        {
            Time = time.AddTicks(i),
            LogId = $"event-{i}",
            Target = "old"
        }));
        Assert.Equal(2000, store.Audit.Search().Total);
        Assert.Equal("event-1", store.Audit.Search(10, 200).Items.Last().LogId);
        await Task.WhenAll(Enumerable.Range(1, 12).Select(i => Task.Run(() =>
            store.AddLog(new Microsoft.AspNetCore.Http.DefaultHttpContext().Request,
                new AuthContext { ActorId = "mobile" }, "list", $"/{i}", "ok"))));
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        var result = await http.GetFromJsonAsync<PagedResult<AccessLogEntry>>("/api/admin/logs/search?client=MOBILE&pageSize=5&page=3");
        Assert.Equal(12, result!.Total);
        Assert.Equal(3, result.TotalPages);
        Assert.Equal(2, result.Items.Count);
        Assert.Equal(2000, store.Audit.Search().Total);
    }

    [Theory]
    [InlineData("download")]
    [InlineData("view")]
    [InlineData("stream")]
    public async Task Resume_UsesListingVersionAndRestartsOnChange(string route)
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports" });
        string path = temp.Create("resume.txt", "abcdefghij");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        string url = $"/api/{route}?rootId={root.Id}&path=%2Fresume.txt";
        var list = await http.GetFromJsonAsync<FileItem[]>($"/api/files?rootId={root.Id}");
        string tag = $"\"{Assert.Single(list!).Etag}\"";
        http.DefaultRequestHeaders.Range = new(4, null);
        http.DefaultRequestHeaders.IfRange = new(new System.Net.Http.Headers.EntityTagHeaderValue(tag));
        using var partial = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal(tag, partial.Headers.ETag!.Tag);
        Assert.Equal("efghij", await partial.Content.ReadAsStringAsync());
        Assert.NotNull(partial.Content.Headers.LastModified);
        // Windows 上客户端收到最后一个字节可能早于服务器释放只读句柄。
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.WriteAllText(path, "0123456789");
                break;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 32 && attempt < 50)
            {
                await Task.Delay(20);
            }
        }
        using var replaced = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.NotEqual(tag, replaced.Headers.ETag!.Tag);
        Assert.Equal("0123456789", await replaced.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("abcdefghij")]
    public async Task DownloadMetadata_RequiresAuthAndMatchesGet(string content)
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports" });
        temp.Create("test file.txt", content);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        string url = $"/api/download?rootId={root.Id}&path=%2Ftest%20file.txt";
        using var denied = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(content.Length, head.Content.Headers.ContentLength);
        Assert.NotNull(head.Headers.ETag);
        Assert.True(head.Headers.CacheControl!.NoStore);
        using var full = await http.GetAsync(url);
        Assert.Equal(content, await full.Content.ReadAsStringAsync());
        Assert.Equal(head.Headers.ETag, full.Headers.ETag);
        http.DefaultRequestHeaders.Range = new(content.Length + 5, null);
        using var invalid = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalid.StatusCode);
    }

    [Theory]
    [InlineData("100.65.235.60", true)]
    [InlineData("192.168.137.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.31.5.1", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("::1", false)]
    [InlineData("203.0.113.1", false)]
    public void PairingOnlyOffersLocalAndSharedIpv4(string ip, bool allowed)
    {
        Assert.Equal(allowed, NetworkHelpers.IsPairingAddress(IPAddress.Parse(ip)));
    }

    [Fact]
    public async Task PairingAndSharedDirectory_SurviveStoreRestart()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports", Permission = Permissions.ReadOnly });
        temp.Create("result 01.txt", "saved");
        string admin = store.AdminToken;
        string clientToken;
        string fingerprint;
        await using (var app = await StartLoopbackAsync(store))
        {
            using var http = LoopbackClient(app);
            http.DefaultRequestHeaders.Authorization = new("Bearer", admin);
            using var start = await http.PostAsync("/api/admin/pairing/start", null);
            start.EnsureSuccessStatusCode();
            var ticket = await start.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.StartsWith("data:image/png;base64,", ticket.GetProperty("qrDataUrl").GetString());
            var payload = ticket.GetProperty("payload");
            var hosts = payload.GetProperty("pairingHosts").EnumerateArray().Select(x => x.GetString()!).ToArray();
            Assert.InRange(hosts.Length, 0, 5);
            Assert.DoesNotContain(payload.GetProperty("host").GetString(), hosts);
            Assert.Equal(hosts.Length, hosts.Distinct().Count());
            Assert.All(hosts, ip => Assert.True(NetworkHelpers.IsPairingAddress(IPAddress.Parse(ip))));
            Assert.Equal(payload.GetProperty("preferredAppBaseUrl").GetString(), payload.GetProperty("https").GetProperty("baseUrl").GetString());
            Assert.False(payload.GetProperty("https").TryGetProperty("endpoints", out _));
            var settings = store.NetworkSecuritySnapshot();
            settings.PublicHttpsBaseUrl = "https://files.example.org";
            Assert.Empty(NetworkHelpers.PairingAddresses(store, settings, "127.0.0.1"));
            var device = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/device");
            Assert.False(device.TryGetProperty("pairingHosts", out _));
            Assert.Equal(ticket.GetProperty("pairCode").GetString(), payload.GetProperty("pairCode").GetString());
            Assert.Matches("^[0-9]{8}$", ticket.GetProperty("manualCode").GetString());
            Assert.False(payload.TryGetProperty("manualCode", out _));
            fingerprint = ticket.GetProperty("payload").GetProperty("certificateFingerprint").GetString()!;
            Assert.Equal(64, fingerprint.Length);
            http.DefaultRequestHeaders.Authorization = null;
            using var pending = await http.PostAsJsonAsync("/api/pair/request", new
            {
                clientId = "portable-test",
                clientName = "test",
                pairCode = ticket.GetProperty("pairCode").GetString()
            });
            pending.EnsureSuccessStatusCode();
            var id = (await pending.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("requestId").GetString();
            http.DefaultRequestHeaders.Authorization = new("Bearer", admin);
            using var approve = await http.PostAsJsonAsync($"/api/admin/pairing/requests/{id}/approve", new { permission = "readonly" });
            approve.EnsureSuccessStatusCode();
            http.DefaultRequestHeaders.Authorization = null;
            var status = await http.GetFromJsonAsync<System.Text.Json.JsonElement>($"/api/pair/status?requestId={id}");
            clientToken = status.GetProperty("token").GetString()!;
        }

        var restarted = new ServerStore(AppContext.BaseDirectory);
        Assert.Equal(admin, restarted.AdminToken);
        Assert.Equal(fingerprint, CertificateHelpers.GetHttpsCertificateInfo(restarted).FingerprintSha256);
        await using var next = await StartLoopbackAsync(restarted);
        using var client = LoopbackClient(next);
        client.DefaultRequestHeaders.Authorization = new("Bearer", clientToken);
        var files = await client.GetFromJsonAsync<FileItem[]>($"/api/files?rootId={root.Id}");
        var file = Assert.Single(files!);
        Assert.Equal("result 01.txt", file.Name);
        Assert.Equal(Permissions.ReadOnly, file.Permission);
    }

    [Theory]
    [InlineData("mp4", "video/mp4")]
    [InlineData("mov", "video/quicktime")]
    public async Task VideoPreview_ReadOnlyClientCanProbeAndSeek(string extension, string mime)
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "media", Permission = Permissions.ReadOnly });
        string name = $"样片 01 #+%.{extension}";
        var data = new byte[2 * 1024 * 1024 + 15];
        new Random(73).NextBytes(data);
        File.WriteAllBytes(Path.Combine(temp.Data, name), data);
        var pending = store.CreatePairRequest(new PairRequest
        {
            PairCode = store.CreatePairTicket(TimeSpan.FromMinutes(2)).PairCode,
            ClientId = "video-test",
            ClientName = "player"
        });
        var approved = store.ApprovePairRequest(pending.RequestId, Permissions.ReadOnly);
        await using var app = await StartLoopbackAsync(store);
        using var client = LoopbackClient(app);
        string url = $"/api/stream?rootId={root.Id}&path={Uri.EscapeDataString("/" + name)}";
        client.DefaultRequestHeaders.Range = new(0, 1);
        using var denied = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", approved!.IssuedToken);
        foreach (var (first, last) in new[] { (0, 1), (data.Length - 15, data.Length - 1), (4000, 8500) })
        {
            client.DefaultRequestHeaders.Range = new(first, last);
            using var response = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal(mime, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal($"bytes {first}-{last}/{data.Length}", response.Content.Headers.ContentRange?.ToString());
            Assert.Equal(data[first..(last + 1)], await response.Content.ReadAsByteArrayAsync());
            client.DefaultRequestHeaders.IfRange = new(response.Headers.ETag!);
        }
    }

    [Fact]
    public async Task ReadOnlyMobileClient_CanPagePreviewAndSaveEscapedNames()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports", Permission = Permissions.ReadOnly });
        const string name = "报告 01 #50% & A+B.txt";
        const string contents = "分析结果 2026";
        temp.Create(name, contents);
        for (int i = 0; i < 50; i++)
        {
            temp.Create($"small-{i}.txt", "x");
        }

        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pending = store.CreatePairRequest(new PairRequest
        {
            PairCode = ticket.PairCode,
            ClientId = "harmony-test",
            ClientName = "鸿蒙设备"
        });
        var approved = store.ApprovePairRequest(pending.RequestId, Permissions.ReadOnly);
        await using var app = await StartLoopbackAsync(store);
        using var client = LoopbackClient(app);
        client.DefaultRequestHeaders.Authorization = new("Bearer", approved!.IssuedToken);
        const string listing = "/api/files?paged=true&pageSize=50";
        var roots = await client.GetFromJsonAsync<PagedResult<FileItem>>(listing + "&page=1&sort=name&direction=asc");
        var folder = Assert.Single(roots!.Items);
        Assert.Equal(root.Id, folder.RootId);
        Assert.Equal("folder", folder.Type);
        var page = await client.GetFromJsonAsync<PagedResult<FileItem>>(
            $"{listing}&page=2&sort=size&direction=asc&rootId={folder.RootId}&path={Uri.EscapeDataString(folder.Path)}");
        Assert.Equal(2, page!.TotalPages);
        var item = Assert.Single(page.Items);
        Assert.Equal(name, item.Name);
        Assert.Equal(Permissions.ReadOnly, item.Permission);
        var query = $"rootId={item.RootId}&path={Uri.EscapeDataString(item.Path)}";
        var preview = await client.GetFromJsonAsync<TextPreview>($"/api/preview/text?maxChars=16384&{query}");
        Assert.Equal(contents, preview!.Text);
        foreach (var route in new[] { "view", "download" })
        {
            var data = await client.GetByteArrayAsync($"/api/{route}?{query}");
            Assert.Equal(item.Size, data.LongLength);
            Assert.Equal(contents, System.Text.Encoding.UTF8.GetString(data));
        }
    }

    [Fact]
    public void Paths_RespectCaseAndKeepConfigurationOutsideShares()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var selected = FileAccessHelpers.NormalizeSelections([
            new FileSelection { RootId = "r", Path = "/Report.txt" },
            new FileSelection { RootId = "r", Path = "/report.txt" }
        ]);
        Assert.Equal(OperatingSystem.IsWindows() ? 1 : 2, selected.Count);
        if (OperatingSystem.IsLinux())
        {
            var first = store.AddRoot(new AddRootRequest { Path = Path.Combine(temp.Data, "A") });
            var second = store.AddRoot(new AddRootRequest { Path = Path.Combine(temp.Data, "a") });
            Assert.NotEqual(first.Id, second.Id);
            Assert.True(SharedRootSafety.IsProtectedSharedRoot("/etc"));
            Assert.True(SharedRootSafety.IsProtectedSharedRoot("/proc"));
        }
        if (!AppPaths.DesktopIntegration)
        {
            Assert.Throws<InvalidOperationException>(() => store.AddRoot(new AddRootRequest { Path = AppPaths.ConfigDirectory }));
            Assert.Throws<InvalidOperationException>(() => store.CreateTempShareForPath(store.ConfigPath, null, 10));
            Assert.Throws<InvalidOperationException>(() => store.AddRoot(new AddRootRequest { Path = Path.GetDirectoryName(AppPaths.ConfigDirectory)! }));
        }
    }

#if !WINDOWS
    [Fact]
    public async Task PortableProcess_StartsOnLoopbackWithTheAdvertisedCertificate()
    {
        using var temp = new TransferDirectory();
        var config = new ServerStore(AppContext.BaseDirectory).Snapshot();
        using (var httpSocket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        using (var httpsSocket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            httpSocket.Start();
            httpsSocket.Start();
            config.Port = ((IPEndPoint)httpSocket.LocalEndpoint).Port;
            config.NetworkSecurity.HttpsPort = ((IPEndPoint)httpsSocket.LocalEndpoint).Port;
        }
        await File.WriteAllTextAsync(AppPaths.ConfigPath, System.Text.Json.JsonSerializer.Serialize(config));
        var start = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "LanFileServer.Server.dll"), "--local-only" }
        };
        using var server = System.Diagnostics.Process.Start(start)!;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config.Port}") };
            while (true)
            {
                Assert.False(server.HasExited, "Portable server exited during startup");
                try
                {
                    using var ping = await http.GetAsync("/api/ping", timeout.Token);
                    ping.EnsureSuccessStatusCode();
                    break;
                }
                catch (HttpRequestException ex) when (ex.InnerException is System.Net.Sockets.SocketException)
                {
                    await Task.Delay(150, timeout.Token);
                }
            }
            var device = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/device", timeout.Token);
            Assert.Equal(config.ServerId, device.GetProperty("deviceId").GetString());
            Assert.Equal("127.0.0.1", device.GetProperty("host").GetString());
            Assert.False(device.GetProperty("capabilities").GetProperty("thumbnails").GetBoolean());
            var fingerprint = device.GetProperty("certificateFingerprint").GetString();
            using var handler = new HttpClientHandler();
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert != null && CertificateHelpers.CertificateFingerprintSha256(cert) == fingerprint;
            using var https = new HttpClient(handler);
            https.DefaultRequestHeaders.Authorization = new("Bearer", PortableState.ReadAdminToken());
            var settings = await https.GetFromJsonAsync<System.Text.Json.JsonElement>(
                $"https://127.0.0.1:{config.NetworkSecurity.HttpsPort}/api/admin/config", timeout.Token);
            Assert.False(settings.GetProperty("desktopIntegration").GetBoolean());
        }
        finally
        {
            if (!server.HasExited)
            {
                server.Kill();
            }
            await server.WaitForExitAsync();
            await WaitForInstanceUnlockAsync();
        }
    }

    private static async Task WaitForInstanceUnlockAsync()
    {
        // Windows 可能在进程退出通知到达后才释放句柄。按实际可重启状态清理，不跳过持续占用。
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var instance = PortableState.LockInstance();
                return;
            }
            catch (IOException ex) when (OperatingSystem.IsWindows() &&
                (ex.HResult & 0xffff) == 32 && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(50);
            }
        }
    }

    [Fact]
    public void PortableState_RefusesLostKeyRingAndConcurrentWriters()
    {
        using var temp = new TransferDirectory();
        using var instance = PortableState.LockInstance();
        Assert.Throws<IOException>(() => { using var second = PortableState.LockInstance(); });
        var store = new ServerStore(AppContext.BaseDirectory);
        Assert.Equal(store.AdminToken, PortableState.ReadAdminToken());
        string original = File.ReadAllText(store.ConfigPath);
        Directory.Move(Path.Combine(AppPaths.ConfigDirectory, "keys"), Path.Combine(AppPaths.ConfigDirectory, "backup"));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => new ServerStore(AppContext.BaseDirectory));
        Assert.Equal(original, File.ReadAllText(store.ConfigPath));
    }
#endif

    [Fact]
    public async Task InterruptedUpload_PreservesOriginalAndRemovesStagingFile()
    {
        using var temp = new TransferDirectory();
        string target = temp.Create("old result.txt", "old");
        await using var source = new BrokenUpload();
        await Assert.ThrowsAsync<IOException>(() => FileAccessHelpers.SaveUploadAsync(source, target, default));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Single(Directory.GetFiles(temp.Data));
    }

    [Fact]
    public async Task Archive_PreservesEmptyFoldersAndDistinctRootsWithSameName()
    {
        using var temp = new TransferDirectory();
        var zip = new ZipDownload(default);
        foreach (string id in new[] { "one", "two" })
        {
            string directory = Path.Combine(temp.Data, id);
            Directory.CreateDirectory(Path.Combine(directory, "empty"));
            File.WriteAllText(Path.Combine(directory, "result.txt"), id);
            File.WriteAllText(Path.Combine(directory, $".lfs-{Guid.NewGuid():N}.part"), "unfinished");
            var root = new SharedRoot { PhysicalPath = directory, Id = id, Name = "报告" };
            Assert.True(zip.Add(directory, "/", root));
            Assert.True(zip.Add(Path.Combine(directory, "result.txt"), "result.txt", root));
        }
        using var output = new MemoryStream();
        await zip.WriteAsync(output);
        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read);
        Assert.Equal(6, archive.Entries.Count);
        Assert.NotNull(archive.GetEntry("报告/empty/"));
        Assert.NotNull(archive.GetEntry("报告 (2)/result.txt"));
    }

    [Fact]
    public async Task Pickup_FileCannotBecomeDirectoryAfterCreation()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var path = temp.Create("report", "sample");
        var share = store.CreateTempShareForPath(path, null, 10);
        File.Delete(path);
        Directory.CreateDirectory(path);
        await using var app = await StartLoopbackAsync(store);
        using var client = LoopbackClient(app);
        foreach (var action in new[] { "download", "download-all" })
        {
            using var response = await client.GetAsync($"/share/{share.Id}/{action}?key={share.Key}&item=0");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.Equal(0, share.DownloadCount);
    }

    [Fact]
    public async Task GuestPickup_OnlySelectedItemsAndFinishedResponsesCount()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var share = store.CreateTempShareForPaths([temp.Create("a b.txt", "first"), temp.Create("two.txt", "second")], null, 10);
        await using var app = await StartLoopbackAsync(store);
        using var publicClient = LoopbackClient(app);
        using var admin = LoopbackClient(app);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        string pickup = $"/api/admin/temp-shares/{share.Id}/pickup";
        string page = $"/share/{share.Id}";
        string download = $"{page}/download?key={share.Key}&item=";
        Assert.Equal(HttpStatusCode.Unauthorized, (await publicClient.PostAsync(pickup, null)).StatusCode);
        (await admin.PostAsync(pickup, null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync(pickup, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync(pickup + "?address=127.0.0.1", null)).StatusCode);
        var local = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .FirstOrDefault(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip));
        if (local != null)
        {
            (await admin.PutAsync(pickup + "?address=" + local, null)).EnsureSuccessStatusCode();
            Assert.True(store.GuestPickup.Allows(local, page));
            Assert.False(store.GuestPickup.Allows(local, page + "-other/download"));
            Assert.False(store.GuestPickup.Allows(local, "/api/device"));
            Assert.DoesNotContain(local.ToString(), NetworkHelpers.PairingAddresses(store, store.NetworkSecuritySnapshot(), "127.0.0.1"));
            Assert.False(store.GuestPickup.Allows(local.MapToIPv6(), "/admin"));
        }
        using var landing = await publicClient.GetAsync($"{page}?key={share.Key}");
        Assert.True(landing.Headers.CacheControl!.NoStore);
        Assert.DoesNotContain(temp.Data, await landing.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await publicClient.GetAsync(download + "2")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await publicClient.GetAsync(download + "0&path=/other")).StatusCode);
        Assert.Equal(0, share.DownloadCount);
        Assert.Equal("first", await publicClient.GetStringAsync(download + "0"));
        Assert.Equal("first", await publicClient.GetStringAsync(download + "0"));
        Assert.Equal(1, store.GuestPickup.Read(share.Id)!.Delivered);
        (await publicClient.GetAsync($"{page}/download-all?key={share.Key}")).EnsureSuccessStatusCode();
        Assert.Equal(2, store.GuestPickup.Read(share.Id)!.Delivered);
        (await admin.DeleteAsync(pickup)).EnsureSuccessStatusCode();
        Assert.Null(store.GuestPickup.Read(share.Id));
        Assert.Throws<InvalidOperationException>(() => store.CreateTempShareForPath(store.ConfigPath, null, 10));
    }

    [Fact]
    public async Task ShareSelection_DownloadsOnlyCheckedFilesAndConsumesOneUse()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var share = store.CreateTempShareForPaths(
            [temp.Create("一 号.txt", "first"), temp.Create("two.txt", "second"), temp.Create("3.png", "third")],
            null, 10, maxDownloads: 1);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        string url = $"/share/{share.Id}/download-selected?key={share.Key}";
        using var invalid = await http.PostAsync(url, Selection("0", "99"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0, share.DownloadCount);
        using var valid = await http.PostAsync(url, Selection("2", "0", "2"));
        valid.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", valid.Content.Headers.ContentType?.MediaType);
        using var zip = new ZipArchive(await valid.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(["01-一 号.txt", "03-3.png"], zip.Entries.Select(entry => entry.FullName));
        using var reader = new StreamReader(zip.Entries[0].Open());
        Assert.Equal("first", await reader.ReadToEndAsync());
        Assert.Equal(1, share.DownloadCount);
        using var repeat = await http.PostAsync(url, Selection("1"));
        Assert.Equal(HttpStatusCode.NotFound, repeat.StatusCode);

        static FormUrlEncodedContent Selection(params string[] ids) =>
            new(ids.Select(id => KeyValuePair.Create("item", id)));
    }

    [Fact]
    public async Task Archive_StreamsLargeFileAcrossMultipleBuffersWithoutChangingBytes()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        byte[] data = new byte[2 * 1024 * 1024 + 17];
        new Random(42).NextBytes(data);
        string path = Path.Combine(temp.Data, "scan.png");
        await File.WriteAllBytesAsync(path, data);
        var share = store.CreateTempShareForPaths([path, temp.Create("last.txt", "last")], "reports", 10);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        using var result = await http.GetAsync($"/share/{share.Id}/download-all?key={share.Key}");
        result.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(await result.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(2, zip.Entries.Count);
        var entry = zip.GetEntry("01-scan.png")!;
        Assert.Equal(entry.Length, entry.CompressedLength);
        using var received = new MemoryStream();
        await using var stream = entry.Open();
        await stream.CopyToAsync(received);
        Assert.True(data.AsSpan().SequenceEqual(received.ToArray()));
        Assert.Equal(1, share.DownloadCount);
    }

    [Fact]
    public async Task Archive_MissingItemDoesNotChargeOrReturnPartialArchive()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var share = store.CreateTempShareForPaths(
            [temp.Create("present.txt", "text"), Path.Combine(temp.Data, "gone.txt")], "files", 10);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        using var result = await http.GetAsync($"/share/{share.Id}/download-all?key={share.Key}");
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal(0, share.DownloadCount);
    }

    [Fact]
    public async Task Upload_RejectsDuplicateNamesBeforeReplacingAndSavesEmptyFiles()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports" });
        string target = temp.Create("old.txt", "original");
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        string url = $"/api/upload?rootId={root.Id}";
        using var duplicate = new MultipartFormDataContent
        {
            { new StringContent("one"), "files", "old.txt" },
            { new StringContent("two"), "files", OperatingSystem.IsLinux() ? "old.txt" : "OLD.txt" }
        };
        using var conflict = await http.PostAsync(url, duplicate);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("original", File.ReadAllText(target));
        using var upload = new MultipartFormDataContent
        {
            { new StringContent("new"), "files", "old.txt" },
            { new StringContent(""), "files", "empty.bin" }
        };
        using var result = await http.PostAsync(url, upload);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal("original", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(temp.Data, "empty.bin")));
        http.DefaultRequestHeaders.Add("X-LFS-Overwrite", "1");
        using var confirmed = await http.PostAsync(url, upload);
        confirmed.EnsureSuccessStatusCode();
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(0, new FileInfo(Path.Combine(temp.Data, "empty.bin")).Length);
        var sorted = await http.GetFromJsonAsync<FileItem[]>($"/api/files?rootId={root.Id}&sort=type&direction=desc");
        Assert.Equal(["old.txt", "empty.bin"], sorted!.Select(file => file.Name));
        using var response = await http.PostAsJsonAsync("/api/download-zip", new { items = sorted });
        response.EnsureSuccessStatusCode();
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(2, archive.Entries.Count);
    }

    [Fact]
    public async Task EventStream_EndsWhenClientIsRevoked()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var request = store.CreatePairRequest(new PairRequest { ClientId = "mobile", PairCode = ticket.PairCode });
        var approved = store.ApprovePairRequest(request.RequestId, Permissions.ReadOnly)!;
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", approved.IssuedToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        Assert.True(store.RemoveClient("mobile"));
        app.Services.GetRequiredService<ServerEventHub>().Publish("device.updated");
        string events = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.Contains("events.connected", events);
        Assert.Contains("clients.changed", events);
        Assert.DoesNotContain("device.updated", events);
    }

    [Fact]
    public async Task DownloadVerification_BindsAuthorizationVersionAndActualBytes()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "files" });
        var file = temp.Create("test file.txt", "abcdef");
        var timestamp = File.GetLastWriteTimeUtc(file);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        string query = $"?rootId={root.Id}&path=%2Ftest%20file.txt";
        async Task<int> Verify(string tag, string digest)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/download/verify" + query);
            req.Headers.TryAddWithoutValidation("If-Match", tag);
            req.Headers.Add("X-Content-SHA256", digest);
            using var result = await http.SendAsync(req);
            return (int)result.StatusCode;
        }
        string hash = Hash("abcdef"u8.ToArray()).ToLowerInvariant();
        Assert.Equal(401, await Verify("*", hash));
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/download" + query));
        string version = head.Headers.ETag!.Tag;
        Assert.Equal("sha256", head.Headers.GetValues("X-LFS-Verify").Single());
        Assert.Equal(400, await Verify(version, "invalid"));
        Assert.Equal(412, await Verify("*", hash));
        Assert.Equal(204, await Verify(version, hash));
        File.WriteAllText(file, "abcdeX");
        File.SetLastWriteTimeUtc(file, timestamp);
        Assert.Equal(422, await Verify(version, hash));
        File.AppendAllText(file, "x");
        Assert.Equal(412, await Verify(version, hash));
        Assert.True(store.RemoveRoot(root.Id));
        Assert.Equal(403, await Verify(version, hash));
    }

    [Fact]
    public async Task Upload_VerifiesEachPartAndChecksAuthorityBeforeReplacing()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "files" });
        var file = temp.Create("test.txt", "original");
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        var bytes = "replacement"u8.ToArray();
        http.DefaultRequestHeaders.Add("X-LFS-Overwrite", "1");
        async Task<int> Upload(string digest)
        {
            using var form = new MultipartFormDataContent();
            var content = new ByteArrayContent(bytes);
            content.Headers.Add("X-Content-SHA256", digest);
            form.Add(content, "files", "test.txt");
            using var result = await http.PostAsync($"/api/upload?rootId={root.Id}&path=/", form);
            return (int)result.StatusCode;
        }
        Assert.Equal(400, await Upload("invalid"));
        Assert.Equal(422, await Upload(Hash([])));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            FileAccessHelpers.SaveUploadAsync(new MemoryStream(bytes), file, default, () => false, Hash(bytes)));
        Assert.Equal("original", File.ReadAllText(file));
        Assert.Empty(Directory.EnumerateFiles(temp.Data, "*.part"));
        Assert.Equal(200, await Upload(Hash(bytes)));
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Transfer_AndroidLoopback()
    {
        if (Environment.GetEnvironmentVariable("LFS_INTEGRITY_ANDROID") != "1")
        {
            return;
        }
        using var temp = new TransferDirectory();
        var first = new ServerStore(AppContext.BaseDirectory);
        var config = first.Snapshot();
        config.SharedRoots = [new SharedRoot { Id = "test", Name = "fixtures", PhysicalPath = temp.Data }];
        config.Clients = [new AuthorizedClient { ClientId = "sample-download", TokenHash = SecurityHelpers.Sha256("sample-only") }];
        File.WriteAllText(first.ConfigPath, JsonSerializer.Serialize(config));
        var store = new ServerStore(AppContext.BaseDirectory);
        File.WriteAllBytes(Path.Combine(temp.Data, "test + #中.bin"),
            Enumerable.Range(0, 1024 * 1024 + 17).Select(i => (byte)i).ToArray());
        using (var large = File.Create(Path.Combine(temp.Data, "large.bin")))
        {
            large.SetLength(32 * 1024 * 1024);
        }
        await using var app = await StartLoopbackAsync(store);
        int port = new Uri(app.Urls.Single()).Port;
        async Task<string> Adb(params string[] args)
        {
            var cmd = new ProcessStartInfo("adb") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            cmd.ArgumentList.Add("-d");
            foreach (string arg in args)
            {
                cmd.ArgumentList.Add(arg);
            }
            using var command = Process.Start(cmd)!;
            var output = await command.StandardOutput.ReadToEndAsync();
            await command.WaitForExitAsync();
            Assert.Equal(0, command.ExitCode);
            return output;
        }
        Assert.DoesNotContain("tcp:19847", await Adb("reverse", "--list"));
        await Adb("reverse", "tcp:19847", $"tcp:{port}");
        try
        {
            var result = await Adb("shell", "am", "instrument", "-w", "-e", "integrity", "server", "-e", "testTlsPin",
                store.ListenerCertificate!.FingerprintSha256, "com.jetbrains.kmpapp.queuecheck.test/com.jetbrains.kmpapp.downloads.QueueCheckRunner");
            Console.WriteLine(result);
            Assert.Contains("PASS: interrupted resume, mismatch rejected, retry and shared stream", result);
        }
        finally
        {
            await Adb("reverse", "--remove", "tcp:19847");
        }
    }

    [Fact]
    public async Task RestrictedAccount_BindsApprovalToDeviceFileAndVersion()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        temp.Create("report.txt", "first");
        await using var app = await StartLoopbackAsync(store);
        using var admin = LoopbackClient(app);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        async Task<HttpClient> Pair(string id, string role)
        {
            var pair = store.CreatePairRequest(new PairRequest { ClientId = id, PairCode = store.CreatePairTicket(TimeSpan.FromMinutes(2)).PairCode });
            var phone = LoopbackClient(app);
            phone.DefaultRequestHeaders.Authorization = new("Bearer", store.ApprovePairRequest(pair.RequestId, Permissions.ReadWrite)!.IssuedToken);
            (await admin.PostAsJsonAsync("/api/admin/clients/" + id, new { account = "staff", role })).EnsureSuccessStatusCode();
            return phone;
        }
        using var first = await Pair("one", "custom");
        using var second = await Pair("two", "restricted");
        var query = $"?rootId={root.Id}&path=/report.txt";
        string url = "/api/download" + query;
        Assert.Equal(HttpStatusCode.Forbidden, (await first.GetAsync("/api/stream" + query)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await first.GetAsync(url)).StatusCode);
        using var pending = await first.PostAsync("/api/download-requests" + query, null);
        Assert.Equal(HttpStatusCode.Accepted, pending.StatusCode);
        string ticket = pending.Headers.GetValues("X-LFS-Approval").Single();
        var approve = $"/api/admin/download-requests/{ticket}?allow=true";
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.PostAsync(approve, null)).StatusCode);
        (await admin.PostAsync(approve, null)).EnsureSuccessStatusCode();
        first.DefaultRequestHeaders.Add("X-LFS-Approval", ticket);
        second.DefaultRequestHeaders.Add("X-LFS-Approval", ticket);
        Assert.Equal(HttpStatusCode.Forbidden, (await second.GetAsync(url)).StatusCode);
        Assert.Equal("first", await first.GetStringAsync(url));
        var batch = new { items = new[] { new { rootId = root.Id, path = "/report.txt" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsJsonAsync("/api/download-zip", batch)).StatusCode);
        File.WriteAllText(Path.Combine(temp.Data, "report.txt"), "second version");
        Assert.Equal(HttpStatusCode.Forbidden, (await first.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Mutations_RequireVersionAndReturnPerItemResults()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        temp.Create("a.txt", "v1");
        temp.Create("b.txt", "v2");
        temp.Create("c.txt", "v3");
        Directory.CreateDirectory(Path.Combine(temp.Data, "folder"));
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        var items = await http.GetFromJsonAsync<List<FileItem>>($"/api/files?rootId={root.Id}");
        Assert.NotNull(items);
        var a = items.Single(x => x.Name == "a.txt");
        var b = items.Single(x => x.Name == "b.txt");
        const string rename = "/api/files/rename";
        const string delete = "/api/files/delete";
        var unversioned = new { a.RootId, a.Path, newName = "x.txt" };
        Assert.Equal(428, (int)(await http.PostAsJsonAsync(rename, unversioned)).StatusCode);
        var invalid = new { items = new object[] { b, unversioned } };
        Assert.Equal(428, (int)(await http.PostAsJsonAsync(delete, invalid)).StatusCode);
        Assert.True(File.Exists(Path.Combine(temp.Data, "b.txt")));
        string file = Path.Combine(temp.Data, "a.txt");
        File.WriteAllText(file, "new version");
        Directory.SetLastWriteTimeUtc(Path.Combine(temp.Data, "folder"), DateTime.UtcNow.AddMinutes(-5));
        File.Delete(Path.Combine(temp.Data, "c.txt"));
        Assert.Equal(412, (int)(await http.PostAsJsonAsync(rename, new { a.RootId, a.Path, a.Etag, newName = "x.txt" })).StatusCode);
        Assert.Equal(412, (int)(await http.PostAsJsonAsync(delete, new { items = new[] { a } })).StatusCode);
        using var response = await http.PostAsJsonAsync(delete, new { items });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        var outcomes = result.GetProperty("results").EnumerateArray()
            .ToDictionary(x => x.GetProperty("path").GetString()!, x => x.GetProperty("status").GetString());
        Assert.Equal("ok", outcomes["/b.txt"]);
        Assert.Equal("missing", outcomes["/c.txt"]);
        Assert.Equal("changed", outcomes["/a.txt"]);
        Assert.Equal("changed", outcomes["/folder"]);
        Assert.Equal("new version", File.ReadAllText(file));
        Assert.False(File.Exists(Path.Combine(temp.Data, "b.txt")));
        Assert.True(Directory.Exists(Path.Combine(temp.Data, "folder")));
        var refreshed = FileAccessHelpers.ToFileItem(root, file);
        (await http.PostAsJsonAsync(delete, new { items = new[] { refreshed } })).EnsureSuccessStatusCode();
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task OperationRights_AreIndependentAndRevocable()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        var pair = store.CreatePairRequest(new PairRequest { ClientId = "phone", PairCode = store.CreatePairTicket(TimeSpan.FromMinutes(2)).PairCode });
        var token = store.ApprovePairRequest(pair.RequestId, Permissions.ReadWrite)!.IssuedToken;
        temp.Create("file.txt", "original");
        temp.Create("plain", "plain");
        Directory.CreateDirectory(Path.Combine(temp.Data, "dir"));
        await using var app = await StartLoopbackAsync(store);
        using var phone = LoopbackClient(app);
        phone.DefaultRequestHeaders.Authorization = new("Bearer", token);
        using var admin = LoopbackClient(app);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        async Task Grant(FileRights rights)
        {
            using var response = await admin.PostAsJsonAsync("/api/admin/clients/phone", new { rights });
            response.EnsureSuccessStatusCode();
            Assert.DoesNotContain("tokenHash", await response.Content.ReadAsStringAsync());
        }
        async Task<int> Rename(string path, string newName)
        {
            string etag = FileAccessHelpers.ToFileItem(root, Path.Combine(temp.Data, path)).Etag;
            using var response = await phone.PostAsJsonAsync("/api/files/rename", new { rootId = root.Id, path, newName, etag });
            return (int)response.StatusCode;
        }
        Assert.Equal(403, await Rename("file.txt", "new.txt"));
        var rights = new FileRights(Preview: false, Download: false, RenameFile: true);
        await Grant(rights);
        string query = $"?rootId={root.Id}&path=/file.txt";
        foreach (var path in new[] { "download", "stream", "view", "thumbnail", "preview/text" })
        {
            using var denied = await phone.GetAsync("/api/" + path + query);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        var batch = new { items = new[] { new { rootId = root.Id, path = "/file.txt" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsJsonAsync("/api/download-zip", batch)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.PostAsJsonAsync("/api/files/delete", batch)).StatusCode);
        var list = await phone.GetFromJsonAsync<FileItem[]>($"/api/files?rootId={root.Id}");
        Assert.All(list!, item => Assert.Equal(rights, item.Rights));
        Assert.Equal(403, await Rename("dir", "other"));
        Assert.Equal(400, await Rename("plain", "new.txt"));
        Assert.Equal(400, await Rename("file.txt", "new"));
        Assert.Equal(400, await Rename("file.txt", "new.pdf"));
        Assert.Equal(200, await Rename("file.txt", "new.txt"));
        Assert.Equal("original", File.ReadAllText(Path.Combine(temp.Data, "new.txt")));
        await Grant(new FileRights(RenameFolder: true));
        Assert.Equal(403, await Rename("new.txt", "file.txt"));
        Assert.Equal(200, await Rename("dir", "other"));
        store.UpdateRoot(root.Id, new UpdateRootRequest { Permission = Permissions.ReadOnly });
        Assert.Equal(403, await Rename("other", "dir"));
        Assert.True(new ServerStore(AppContext.BaseDirectory).Clients().Single().Rights.RenameFolder);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    private static async Task<HttpResponseMessage> ChunkAsync(HttpClient http, string url, long offset, byte[] bytes,
        bool finish = false, string? digest = null)
    {
        using var message = new HttpRequestMessage(finish ? HttpMethod.Post : HttpMethod.Put, finish ? url + "/complete" : url);
        message.Headers.Add("X-Content-SHA256", digest ?? Hash(bytes));
        message.Headers.Add("Upload-Offset", offset.ToString());
        if (!finish)
        {
            message.Content = new ByteArrayContent(bytes);
        }
        return await http.SendAsync(message);
    }

    [Fact]
    public async Task ResumableUpload_RestartReplayAndIntegrity()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        byte[] first = new byte[ResumableUploads.ChunkBytes];
        Random.Shared.NextBytes(first);
        byte[] all = [.. first, 4, 5];
        var start = new { rootId = root.Id, path = "/", name = "分块 1.bin", size = all.Length };
        string url = $"/api/uploads/{Guid.NewGuid()}";
        await using (var app = await StartLoopbackAsync(store))
        {
            using var http = LoopbackClient(app);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync(url, start)).StatusCode);
            http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
            (await http.PostAsJsonAsync(url, start)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest, (await ChunkAsync(http, url, 0, [1])).StatusCode);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ChunkAsync(http, url, 0, first, digest: Hash([]))).StatusCode);
            (await ChunkAsync(http, url, 0, first)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict, (await ChunkAsync(http, url, 0, first)).StatusCode);
            Assert.Empty((await http.GetFromJsonAsync<FileItem[]>($"/api/files?rootId={root.Id}"))!);
            Assert.Single(Directory.GetFiles(temp.Data, "*.part"));
        }
        var restarted = new ServerStore(AppContext.BaseDirectory);
        await using var next = await StartLoopbackAsync(restarted);
        using var client = LoopbackClient(next);
        client.DefaultRequestHeaders.Authorization = new("Bearer", restarted.AdminToken);
        var open = await client.PostAsJsonAsync(url, start);
        var state = await open.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(first.Length, state.GetProperty("offset").GetInt64());
        Assert.Equal(HttpStatusCode.Conflict, (await ChunkAsync(client, url, 0, all, true)).StatusCode);
        (await ChunkAsync(client, url, first.Length, [4, 5])).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await ChunkAsync(client, url, 0, first, true)).StatusCode);
        Assert.False(File.Exists(Path.Combine(temp.Data, start.name)));
        (await ChunkAsync(client, url, 0, all, true)).EnsureSuccessStatusCode();
        (await ChunkAsync(client, url, 0, all, true)).EnsureSuccessStatusCode();
        Assert.Equal(all, File.ReadAllBytes(Path.Combine(temp.Data, start.name)));
        Assert.Empty(Directory.GetFiles(temp.Data, "*.part"));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/uploads/{Guid.NewGuid()}", start)).StatusCode);
        var snapshot = await client.GetFromJsonAsync<TransferMonitor.Activity[]>("/api/admin/transfers");
        Assert.Contains(snapshot!, x => x.Status == "done" && x.Bytes == all.Length);
        var task = Assert.Single(snapshot!, x => url.EndsWith(x.Id.ToString(), StringComparison.Ordinal));
        Assert.Equal(2, task.Attempts);
        Assert.Contains(task.History!, h => h.Status == "failed" && h.Reason!.Contains("校验", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UploadSessions_IsolateOwnersAndRecheckGrants()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var request = store.CreatePairRequest(new PairRequest { ClientId = "mobile", PairCode = ticket.PairCode });
        var approved = store.ApprovePairRequest(request.RequestId, Permissions.ReadWrite)!;
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", approved.IssuedToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/admin/transfers")).StatusCode);
        string url = $"/api/uploads/{Guid.NewGuid()}";
        var start = new { rootId = root.Id, path = "/", name = "empty.txt", size = 0 };
        (await http.PostAsJsonAsync(url, start)).EnsureSuccessStatusCode();
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync(url, start)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", approved.IssuedToken);
        store.UpdateRoot(root.Id, new UpdateRootRequest { Permission = Permissions.ReadOnly });
        Assert.Equal(HttpStatusCode.Forbidden, (await ChunkAsync(http, url, 0, [], true)).StatusCode);
        (await http.DeleteAsync(url)).EnsureSuccessStatusCode();
        Assert.Empty(Directory.GetFiles(temp.Data));
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        (await http.PostAsJsonAsync(url, start)).EnsureSuccessStatusCode();
        (await ChunkAsync(http, url, 0, [], true)).EnsureSuccessStatusCode();
        Assert.Equal(0, new FileInfo(Path.Combine(temp.Data, start.name)).Length);
        var bad = new { rootId = root.Id, path = "/", name = "../test", size = 1 };
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(url, bad)).StatusCode);
        var large = new { rootId = root.Id, path = "/", name = "large", size = long.MaxValue };
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await http.PostAsJsonAsync($"/api/uploads/{Guid.NewGuid()}", large)).StatusCode);
    }

    [Fact]
    public void Monitor_StalledRequestDoesNotBecomeAResumableWaitOrKeepStaleSpeed()
    {
        var monitor = new TransferMonitor();
        var id = Guid.NewGuid();
        var start = DateTimeOffset.UtcNow;
        monitor.Report(id, "chunk", "client", "f", 0, 200, "receiving", start, 0);
        monitor.Report(id, "chunk", "client", "f", 100, 200, "receiving", start.AddSeconds(1), 0);
        Assert.Equal(100d, Assert.Single(monitor.Snapshot(start.AddSeconds(2))).Speed);
        var stalled = Assert.Single(monitor.Snapshot(start.AddMinutes(1)));
        Assert.Equal("receiving", stalled.Status);
        Assert.Equal(0d, stalled.Speed);
        monitor.Report(id, "chunk", "client", "f", 200, 200, "active", start.AddMinutes(2), 200);
        var waiting = Assert.Single(monitor.Snapshot(start.AddMinutes(3)));
        Assert.Equal("waiting", waiting.Status);
        Assert.Equal(200L, waiting.Confirmed);
    }

    [Fact]
    public async Task Monitor_PartialChunkIsVisibleButNeverAResumeCheckpoint()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        var url = $"/api/uploads/{Guid.NewGuid()}";
        byte[] bytes = new byte[256 * 1024];
        var start = new { rootId = root.Id, path = "/", name = "slow.bin", size = bytes.Length };
        (await http.PostAsJsonAsync(url, start)).EnsureSuccessStatusCode();
        using var body = new GatedChunk(bytes);
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = body };
        request.Headers.Add("Upload-Offset", "0");
        request.Headers.Add("X-Content-SHA256", Hash([1]));
        var sending = http.SendAsync(request);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            TransferMonitor.Activity row;
            do
            {
                await Task.Delay(25, timeout.Token);
                row = Assert.Single((await http.GetFromJsonAsync<TransferMonitor.Activity[]>("/api/admin/transfers", timeout.Token))!);
            } while (row.Status != "receiving" || row.Bytes == 0);
            Assert.InRange(row.Bytes, 1, bytes.Length / 2);
            Assert.Equal(0L, row.Confirmed);
        }
        finally
        {
            body.Continue.TrySetResult();
            await sending;
        }
        using var rejected = await sending;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        var failed = Assert.Single(store.Transfers.Snapshot());
        Assert.Equal("failed", failed.Status);
        Assert.Equal(0L, failed.Bytes);
        Assert.Equal(0L, failed.Confirmed);
        (await ChunkAsync(http, url, 0, bytes)).EnsureSuccessStatusCode();
        Assert.Equal(bytes.Length, Assert.Single(store.Transfers.Snapshot()).Confirmed);
    }

    [Fact]
    public async Task Upload_RevokedDuringMultipartReadPreservesOriginal()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Permission = Permissions.ReadWrite });
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pairing = store.CreatePairRequest(new PairRequest { ClientId = "mobile", PairCode = ticket.PairCode });
        var approved = store.ApprovePairRequest(pairing.RequestId, Permissions.ReadWrite)!;
        string file = temp.Create("test.bin", "original");
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", approved.IssuedToken);
        var content = new GatedChunk(new byte[128 * 1024]);
        using var form = new MultipartFormDataContent { { content, "files", "test.bin" } };
        var upload = http.PostAsync($"/api/upload?rootId={root.Id}", form);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            // 前 250 ms 的进度会合并。分别等待客户端写出半包和服务端完成初次鉴权。
            await content.Flushed.Task.WaitAsync(timeout.Token);
            while (!store.Transfers.Snapshot().Any(x => x.Kind == "upload" && x.Status == "active"))
            {
                await Task.Delay(20, timeout.Token);
            }
            store.UpdateRoot(root.Id, new UpdateRootRequest { Permission = Permissions.ReadOnly });
        }
        finally
        {
            content.Continue.TrySetResult();
        }
        using var result = await upload;
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Equal("original", File.ReadAllText(file));
        Assert.Empty(Directory.EnumerateFiles(temp.Data, "*.part"));
    }

    private sealed class GatedChunk(byte[] bytes) : HttpContent
    {
        internal readonly TaskCompletionSource Flushed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            int half = bytes.Length / 2;
            await stream.WriteAsync(bytes.AsMemory(0, half));
            await stream.FlushAsync();
            Flushed.TrySetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await stream.WriteAsync(bytes.AsMemory(half));
        }
    }

    [Fact]
    public async Task Monitor_TracksRangesAndLegacyUploadsWithoutRecordingPaths()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports" });
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        using var form = new MultipartFormDataContent { { new StringContent("abcdef"), "files", "test.txt" } };
        (await http.PostAsync($"/api/upload?rootId={root.Id}", form)).EnsureSuccessStatusCode();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/download?rootId={root.Id}&path=/test.txt");
        request.Headers.Range = new(3, null);
        using var response = await http.SendAsync(request);
        Assert.Equal("def", await response.Content.ReadAsStringAsync());
        TransferMonitor.Activity[] items = [];
        for (int attempt = 0; attempt < 30; attempt++)
        {
            items = (await http.GetFromJsonAsync<TransferMonitor.Activity[]>("/api/admin/transfers"))!;
            if (items.Length == 2 && items.All(x => x.Status == "done"))
            {
                break;
            }
            await Task.Delay(25);
        }
        Assert.Contains(items, x => x.Kind == "download" && x.Bytes == 3 && x.Total == 3 && x.Status == "done");
        Assert.Contains(items, x => x.Kind == "upload" && x.Bytes > 0 && x.Total == x.Bytes && x.Status == "done");
        Assert.All(items, x => Assert.DoesNotContain(temp.Data, x.Name));
    }

    [Fact]
    public async Task CorrelatedDownload_ResumesAcrossRestartAndIsScopedToThePairing()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports" });
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pairing = store.CreatePairRequest(new PairRequest { ClientId = "phone", PairCode = ticket.PairCode });
        var issued = store.ApprovePairRequest(pairing.RequestId, Permissions.ReadOnly)!.IssuedToken;
        var id = Guid.NewGuid();
        var url = $"/api/download?rootId={root.Id}&path=/sample.txt";
        var lookup = $"/api/transfers/download/{id}";
        async Task<string> ReadRange(HttpClient client, long start, long? end)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new(start, end);
            using var result = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, result.StatusCode);
            return await result.Content.ReadAsStringAsync();
        }
        await using (var app = await StartLoopbackAsync(store))
        {
            using var http = LoopbackClient(app);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(lookup)).StatusCode);
            http.DefaultRequestHeaders.Authorization = new("Bearer", issued);
            http.DefaultRequestHeaders.Add("X-Transfer-Id", id.ToString());
            Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(url)).StatusCode);
            temp.Create("sample.txt", "abcdef");
            Assert.Equal("abc", await ReadRange(http, 0, 2));
        }
        store = new ServerStore(AppContext.BaseDirectory);
        await using var restarted = await StartLoopbackAsync(store);
        using var client = LoopbackClient(restarted);
        client.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(lookup)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", issued);
        client.DefaultRequestHeaders.Add("X-Transfer-Id", id.ToString());
        Assert.Equal("def", await ReadRange(client, 3, null));
        var row = await client.GetFromJsonAsync<TransferMonitor.Activity>(lookup);
        Assert.Equal(id, row!.Id);
        Assert.Equal((6L, (long?)6, "done", 3, "HTTP 404"), (row.Bytes, row.Total, row.Status, row.Attempts, row.LastError));
        Assert.Single(store.Transfers.Snapshot());
        Assert.Contains(row.History!, h => h.Status == "waiting" && h.Bytes == 3);
        using var outcome = await client.PostAsJsonAsync(lookup + "/outcome", new { state = "failed", attempt = 3, cause = "storage" });
        outcome.EnsureSuccessStatusCode();
        using var older = await client.PostAsJsonAsync(lookup + "/outcome", new { state = "retry", attempt = 2, cause = "network" });
        older.EnsureSuccessStatusCode();
        var reported = await client.GetFromJsonAsync<TransferMonitor.Activity>(lookup);
        Assert.Equal("storage", reported!.Client!.Cause);
        Assert.Contains(reported.History!, h => h.Status == "client-failed" && h.Reason == "手机保存失败");
        using var mismatch = await client.PostAsJsonAsync(lookup + "/outcome", new { state = "retry", attempt = 4, cause = "integrity" });
        mismatch.EnsureSuccessStatusCode();
        Assert.Equal("integrity", (await client.GetFromJsonAsync<TransferMonitor.Activity>(lookup))!.Client!.Cause);
        Assert.Equal("done", reported.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(url.Replace("sample.txt", "other.txt"))).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Transfer-Id");
        client.DefaultRequestHeaders.Add("X-Transfer-Id", "not-a-guid");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task DirectoryUpload_ConcurrentCreationAndStorageVisibility()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports", Permission = Permissions.ReadWrite });
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pairing = store.CreatePairRequest(new PairRequest { ClientId = "mobile", PairCode = ticket.PairCode });
        var approved = store.ApprovePairRequest(pairing.RequestId, Permissions.ReadWrite)!;
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        Task<HttpResponseMessage> Create(string path) => http.PostAsJsonAsync("/api/files/directories",
            new { rootId = root.Id, path = "/", relativePath = path });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Create("x")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", approved.IssuedToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/admin/storage")).StatusCode);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Create("一 级/sub/empty")));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NoContent, r.StatusCode));
        Assert.True(Directory.Exists(Path.Combine(temp.Data, "一 级", "sub", "empty")));
        temp.Create("existing", "original");
        Assert.Equal(HttpStatusCode.Conflict, (await Create("existing/folder")).StatusCode);
        foreach (var path in new[] { "../x", "bad/../x", "bad//x", "/x", @"bad\file", "C:/bad" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await Create(path)).StatusCode);
        }
        Assert.False(Directory.Exists(Path.Combine(temp.Data, "bad")));
        store.UpdateRoot(root.Id, new UpdateRootRequest { Permission = Permissions.ReadOnly });
        Assert.Equal(HttpStatusCode.Forbidden, (await Create("blocked")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        var usage = Assert.Single((await http.GetFromJsonAsync<StorageCapacity[]>("/api/admin/storage"))!);
        Assert.Equal(root.Id, usage.RootId);
        Assert.True(usage.Total > 0 && usage.Free >= 0);
        Assert.True(StorageCapacity.Insufficient(temp.Data, long.MaxValue));
        const long maximum = 1024L * 1024 * 1024 * 1024;
        if (usage.Total < maximum)
        {
            store.UpdateNetworkSecurity(new NetworkSecurityUpdateRequest { MaxUploadBytes = maximum });
            using var denied = await http.PostAsJsonAsync($"/api/uploads/{Guid.NewGuid()}", new
            {
                rootId = root.Id,
                path = "/",
                name = "space-test.bin",
                size = maximum
            });
            Assert.Equal(HttpStatusCode.InsufficientStorage, denied.StatusCode);
            Assert.Empty(Directory.EnumerateFiles(temp.Data, "*.part"));
        }
        Assert.True(new StorageCapacity("id", "name", 100, 10).Low);
        Assert.False(new StorageCapacity("id", "name", 100, 11).Low);
        Assert.False(new StorageCapacity("id", "name", null, null).Low);
    }

    [Fact]
    public async Task Stream_RangeEventsReportOnlyNumericResponseIntervals()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "media" });
        temp.Create("sample.mp4", "abcdefghij");
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        using var listener = new RangeListener();
        listener.EnableEvents(StreamRangeEvents.Log, System.Diagnostics.Tracing.EventLevel.Informational);
        string url = $"/api/stream?rootId={root.Id}&path=/sample.mp4";
        http.DefaultRequestHeaders.Range = new(1, 5);
        Assert.Equal("bcdef", await http.GetStringAsync(url));
        http.DefaultRequestHeaders.Range = new(3, 15);
        Assert.Equal("defghij", await http.GetStringAsync(url));
        http.DefaultRequestHeaders.Range = new(100, 200);
        using var invalid = await http.GetAsync(url);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalid.StatusCode);
        var rows = listener.Rows.OrderBy(row => row[0]).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(new long[] { 1, 5, 5, 10 }, rows[0][..4]);
        Assert.Equal(new long[] { 3, 7, 7, 10 }, rows[1][..4]);
        Assert.All(rows, row =>
        {
            Assert.Equal(7, row.Length);
            Assert.True(row[4] >= 0 && row[5] >= row[4]);
            Assert.Equal(206, row[6]);
        });
    }

    private sealed class RangeListener : System.Diagnostics.Tracing.EventListener
    {
        internal readonly System.Collections.Concurrent.ConcurrentQueue<long[]> Rows = new();

        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs args)
        {
            if (args.EventId == 1 && args.EventSource.Name == "LanFileServer-StreamRanges")
            {
                Rows.Enqueue(args.Payload!.Select(Convert.ToInt64).ToArray());
            }
        }
    }

    [Fact]
    public async Task Stream_SessionCacheRequiresExplicitDirectDownloadOnEveryRange()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "media" });
        temp.Create("sample.mp4", "abcdefghij");
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pair = store.CreatePairRequest(new PairRequest { ClientId = "cache", PairCode = ticket.PairCode });
        string? token = store.ApprovePairRequest(pair.RequestId, Permissions.ReadOnly)!.IssuedToken;
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        http.DefaultRequestHeaders.Range = new(1, 3);
        async Task Check(FileRights rights, bool allowed)
        {
            store.UpdateClient("cache", new ClientPermissionRequest { Rights = rights });
            using var response = await http.GetAsync($"/api/stream?rootId={root.Id}&path=/sample.mp4");
            Assert.Equal(rights.Preview ? HttpStatusCode.PartialContent : HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(allowed, response.Headers.Contains("X-LFS-Session-Cache"));
            if (allowed)
            {
                Assert.Equal("allow", response.Headers.GetValues("X-LFS-Session-Cache").Single());
            }
        }
        await Check(new FileRights(), true);
        await Check(new FileRights(RequireApproval: true), false);
        await Check(new FileRights(Download: false), false);
        await Check(new FileRights(ProtectScreen: true), false);
        await Check(new FileRights(Preview: false), false);
        await Check(new FileRights(), true);
    }

    [Fact]
    public async Task Stream_PairedRangePlaybackDoesNotSpendOrdinaryApiBudget()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "media" });
        temp.Create("fixture.mp4", "abcdefghij");
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pair = store.CreatePairRequest(new PairRequest { ClientId = "video", PairCode = ticket.PairCode });
        string? token = store.ApprovePairRequest(pair.RequestId, Permissions.ReadOnly)!.IssuedToken;
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", token);
        string url = $"/api/stream?rootId={root.Id}&path=/fixture.mp4";
        // 快速磁盘上的两字节请求会耗尽独立的播放令牌桶。只按服务声明的短等待重试，
        // 仍要求全部 721 段成功，且普通 API 的 600 次额度完全独立。
        async Task ReadRange(int offset)
        {
            for (int attempt = 0; ; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new(offset, offset + 1);
                using var response = await http.SendAsync(request);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt < 2)
                {
                    Assert.Equal("frequency", response.Headers.GetValues("X-LFS-Limit").Single());
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero;
                    Assert.InRange(wait, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
                    await Task.Delay(wait);
                    continue;
                }
                Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
                Assert.Equal(2, response.Content.Headers.ContentLength);
                return;
            }
        }
        for (int i = 1; i <= 720; i++)
        {
            await ReadRange(i % 8);
        }
        using var list = await http.GetAsync($"/api/files?rootId={root.Id}");
        list.EnsureSuccessStatusCode();
        for (int i = 1; i < 600; i++)
        {
            using var ping = await http.GetAsync("/api/ping");
            ping.EnsureSuccessStatusCode();
        }
        using var limited = await http.GetAsync("/api/ping");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("frequency", limited.Headers.GetValues("X-LFS-Limit").Single());
        Assert.NotNull(limited.Headers.RetryAfter);
        await ReadRange(4);
        Assert.Equal(721, store.Audit.Search(path: "fixture.mp4").Total);
    }

    [Fact]
    public async Task Stream_OptionalLoopbackThroughput()
    {
        if (Environment.GetEnvironmentVariable("LFS_BENCH_STREAM") != "1")
        {
            return;
        }
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "bench" });
        const int size = 128 * 1024 * 1024;
        using (var file = File.Create(Path.Combine(temp.Data, "sample.bin")))
        {
            var block = new byte[1024 * 1024];
            new Random(123).NextBytes(block);
            for (int i = 0; i < size; i += block.Length)
            {
                file.Write(block);
            }
        }
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        async Task Read(int start, int bytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/stream?rootId={root.Id}&path=/sample.bin");
            request.Headers.Range = new(start, start + bytes - 1);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal(bytes, response.Content.Headers.ContentLength);
            await response.Content.CopyToAsync(Stream.Null);
        }
        await Read(0, 1024 * 1024);
        foreach (int lanes in new[] { 1, 4 })
        {
            var rates = new List<double>();
            for (int i = 0; i < 5; i++)
            {
                var timer = Stopwatch.StartNew();
                await Task.WhenAll(Enumerable.Range(0, lanes).Select(n => Read(n * (size / lanes), size / lanes)));
                rates.Add(size * 8d / timer.Elapsed.TotalSeconds / 1e6);
            }
            Console.WriteLine($"LFS_BENCH streams={lanes} median={rates.Order().ElementAt(2):F0} Mbps min={rates.Min():F0}");
        }
    }

    private static HttpClient LoopbackClient(WebApplication app)
    {
        var store = app.Services.GetRequiredService<ServerStore>();
        string? pin = store.ListenerCertificate!.FingerprintSha256;
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            certificate != null && CertificateHelpers.CertificateFingerprintSha256(certificate) == pin
        };
        return new HttpClient(handler) { BaseAddress = new Uri(app.Urls.Single()) };
    }

    [Fact]
    public async Task PlainHttp_PairingAndPairedRequestsDeniedButTempDownloadsWork()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var share = store.CreateTempShareForPaths([temp.Create("test.txt", "sample")], "sample", 10);
        await using var app = await StartLoopbackAsync(store, httpOnly: true);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await http.PostAsJsonAsync("/api/pair/request", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await http.GetAsync("/api/pair/status?requestId=test")).StatusCode);
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await http.GetAsync("/api/pair/events?requestId=test")).StatusCode);
        var item = Assert.Single(share.Items);
        Assert.Equal("sample", await http.GetStringAsync($"/share/{share.Id}/download?key={share.Key}&rootId={Uri.EscapeDataString(item.RootId)}&path={Uri.EscapeDataString(item.Path)}"));
        http.DefaultRequestHeaders.Authorization = new("Bearer", "synthetic-test");
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await http.GetAsync("/api/files")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        (await http.GetAsync("/api/admin/config")).EnsureSuccessStatusCode();
    }

    private static async Task<WebApplication> StartLoopbackAsync(ServerStore store, bool httpOnly = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole().SetMinimumLevel(LogLevel.Error);
        var cert = httpOnly ? null : CertificateHelpers.LoadHttpsCertificate(store)!;
        if (cert == null)
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        }
        else
        {
            store.ListenerCertificate = CertificateHelpers.FromCertificate(cert);
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(cert)));
        }
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<ServerEventHub>();
        builder.Services.AddHostedService<AuditWriter>();
        builder.Services.AddDeploymentSecurity(store);
        var app = builder.Build();
        if (cert != null)
        {
            app.Lifetime.ApplicationStopped.Register(cert.Dispose);
        }
        app.UseRouting();
        app.UseDeploymentSecurity(store);
        app.MapLanFileServerEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class BrokenUpload : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(new byte[100], cancellationToken);
            throw new IOException("interrupted");
        }
    }

    private sealed class TransferDirectory : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("lfs-transfer-");
        private readonly string? _previous = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
        public string Data => Path.Combine(_folder.FullName, "data");

        public TransferDirectory()
        {
            Directory.CreateDirectory(Data);
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", Path.Combine(_folder.FullName, "config"));
        }

        public string Create(string name, string contents)
        {
            string path = Path.Combine(Data, name);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", _previous);
            _folder.Delete(recursive: true);
        }
    }
}
