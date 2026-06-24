using System.IO.Compression;

namespace LanFileServer.Tests;

public sealed class CoreBehaviorTests
{
    [Theory]
    [InlineData(null, Permissions.ReadOnly)]
    [InlineData("", Permissions.ReadOnly)]
    [InlineData("readonly", Permissions.ReadOnly)]
    [InlineData("READWRITE", Permissions.ReadWrite)]
    [InlineData(" admin ", Permissions.Admin)]
    [InlineData("unexpected", Permissions.ReadOnly)]
    public void NormalizePermission_ReturnsSupportedPermission(string? raw, string expected)
    {
        Assert.Equal(expected, Permissions.Normalize(raw));
    }

    [Theory]
    [InlineData(Permissions.ReadOnly, true, false)]
    [InlineData(Permissions.ReadWrite, true, true)]
    [InlineData(Permissions.Admin, true, true)]
    [InlineData("bad", false, false)]
    public void PermissionChecks_MatchExpectedAccess(string permission, bool canRead, bool canWrite)
    {
        Assert.Equal(canRead, Permissions.CanRead(permission));
        Assert.Equal(canWrite, Permissions.CanWrite(permission));
    }

    [Fact]
    public void SecurityHelpers_CreateUrlSafeTokensAndStableHashes()
    {
        string token = SecurityHelpers.NewToken();
        string hash = SecurityHelpers.Sha256("abc");

        Assert.NotEmpty(token);
        Assert.DoesNotContain("+", token);
        Assert.DoesNotContain("/", token);
        Assert.DoesNotContain("=", token);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", hash);
    }

    [Fact]
    public void HtmlPages_TempShareOffersSelectedDirectAndZipDownloads()
    {
        var share = new TempShare
        {
            Id = "share-test",
            Key = "secret-key",
            Name = "测试分享",
            ExpiresAt = DateTime.UtcNow.AddMinutes(10),
            MaxDownloads = 5,
            Items =
            [
                new FileSelection { RootId = "root-1", Path = "/first file.txt" },
                new FileSelection { RootId = "root-1", Path = "/second.png" }
            ]
        };

        string html = HtmlPages.TempShare(share);

        Assert.Contains("id=\"download-selected\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"select-all\"", html, StringComparison.Ordinal);
        Assert.Contains("class=\"item-check\"", html, StringComparison.Ordinal);
        Assert.Contains("全部打包 ZIP", html, StringComparison.Ordinal);
        Assert.Contains("first%20file.txt", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ServerStore_PairTicketAllowsOnlyOneClientRequest()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);
            PairTicket ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));

            PendingPairRequest first = store.CreatePairRequest(new PairRequest
            {
                PairCode = ticket.PairCode,
                ClientId = "client-a",
                ClientName = "Client A"
            });
            PendingPairRequest retry = store.CreatePairRequest(new PairRequest
            {
                PairCode = ticket.PairCode,
                ClientId = "client-a",
                ClientName = "Client A"
            });

            Assert.Equal(first.RequestId, retry.RequestId);
            Assert.Throws<InvalidOperationException>(() => store.CreatePairRequest(new PairRequest
            {
                PairCode = ticket.PairCode,
                ClientId = "client-b",
                ClientName = "Client B"
            }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void FileAccessHelpers_SafePathBlocksTraversalOutsideRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);

            string insidePath = FileAccessHelpers.SafePath(root, "reports/result.txt");

            Assert.StartsWith(Path.GetFullPath(root), insidePath, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<UnauthorizedAccessException>(() => FileAccessHelpers.SafePath(root, "../secret.txt"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void FileAccessHelpers_ToFileItemIncludesSharedRootPermission()
    {
        string rootPath = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(rootPath);
            string filePath = Path.Combine(rootPath, "readonly.txt");
            File.WriteAllText(filePath, "content");
            var root = new SharedRoot
            {
                Id = "root-readonly",
                Name = "只读目录",
                PhysicalPath = rootPath,
                Permission = Permissions.ReadOnly
            };

            FileItem item = FileAccessHelpers.ToFileItem(root, filePath);

            Assert.Equal(Permissions.ReadOnly, item.Permission);
        }
        finally
        {
            if (Directory.Exists(rootPath))
            {
                Directory.Delete(rootPath, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(" report.txt ", true, "report.txt")]
    [InlineData("", false, "")]
    [InlineData("..", false, "..")]
    [InlineData("folder/name.txt", false, "folder/name.txt")]
    [InlineData("name.", false, "name.")]
    public void FileAccessHelpers_EntryNameValidationRejectsPathsAndInvalidNames(
        string raw,
        bool expected,
        string normalized)
    {
        bool valid = FileAccessHelpers.TryNormalizeEntryName(raw, out string actual);

        Assert.Equal(expected, valid);
        Assert.Equal(normalized, actual);
    }

    [Fact]
    public void FileAccessHelpers_AddDirectPathToZipKeepsDuplicateFileNamesDistinct()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));

        try
        {
            string firstDirectory = Path.Combine(tempDirectory, "first");
            string secondDirectory = Path.Combine(tempDirectory, "second");
            Directory.CreateDirectory(firstDirectory);
            Directory.CreateDirectory(secondDirectory);
            string firstFile = Path.Combine(firstDirectory, "result.txt");
            string secondFile = Path.Combine(secondDirectory, "result.txt");
            File.WriteAllText(firstFile, "first");
            File.WriteAllText(secondFile, "second");

            using var memoryStream = new MemoryStream();
            var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var archive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                FileAccessHelpers.AddDirectPathToZip(archive, firstFile, added, "01-result.txt");
                FileAccessHelpers.AddDirectPathToZip(archive, secondFile, added, "02-result.txt");
            }

            memoryStream.Position = 0;
            using var readArchive = new ZipArchive(memoryStream, ZipArchiveMode.Read);

            Assert.Contains(readArchive.Entries, entry => entry.FullName == "01-result.txt");
            Assert.Contains(readArchive.Entries, entry => entry.FullName == "02-result.txt");
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void SharedRootSafety_RejoinsCommandLinePathSplitAtSpaces()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(tempDirectory);
            string spacedFile = Path.Combine(tempDirectory, "customer result final.txt");
            File.WriteAllText(spacedFile, "result");

            string[] splitArguments = spacedFile.Split(' ');
            List<string> paths = SharedRootSafety.NormalizeCommandLinePaths(splitArguments);

            string path = Assert.Single(paths);
            Assert.Equal(Path.GetFullPath(spacedFile), path);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreatesOneDirectTempShareForMultiplePaths()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            Directory.CreateDirectory(dataDirectory);
            string firstFile = Path.Combine(dataDirectory, "a.txt");
            string secondFile = Path.Combine(dataDirectory, "b.txt");
            File.WriteAllText(firstFile, "a");
            File.WriteAllText(secondFile, "b");

            var store = new ServerStore(AppContext.BaseDirectory);
            TempShare share = store.CreateTempShareForPaths(new[] { firstFile, secondFile }, null, 30);

            Assert.Equal(2, share.Items.Count);
            Assert.Equal("临时分享 2 个项目", share.Name);
            Assert.Equal(3, share.MaxDownloads);
            Assert.All(share.Items, item => Assert.Equal("direct", item.RootId));
            Assert.All(share.Items, item => Assert.False(string.IsNullOrWhiteSpace(item.PhysicalPath)));
            Assert.Equal(2, share.Items.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreatesOneDirectTempShareForPathWithSpaces()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            Directory.CreateDirectory(dataDirectory);
            string spacedFile = Path.Combine(dataDirectory, "customer result final.txt");
            File.WriteAllText(spacedFile, "result");

            var store = new ServerStore(AppContext.BaseDirectory);
            TempShare share = store.CreateTempShareForPaths(new[] { spacedFile }, null, 30);

            FileSelection item = Assert.Single(share.Items);
            Assert.Equal("direct", item.RootId);
            Assert.Equal("customer result final.txt", item.Path);
            Assert.Equal(Path.GetFullPath(spacedFile), item.PhysicalPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_TempShareStopsAfterMaxDownloads()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            Directory.CreateDirectory(dataDirectory);
            string file = Path.Combine(dataDirectory, "result.txt");
            File.WriteAllText(file, "result");

            var store = new ServerStore(AppContext.BaseDirectory);
            TempShare share = store.CreateTempShareForPaths(new[] { file }, null, 10, maxDownloads: 1);

            Assert.NotNull(store.GetTempShare(share.Id, share.Key));
            Assert.True(store.TryRecordTempShareDownload(share.Id));
            Assert.Null(store.GetTempShare(share.Id, share.Key));
            Assert.False(store.TryRecordTempShareDownload(share.Id));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_AddRootNormalizesWindowsDriveShorthand()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);

            string shorthandPath = dataDirectory.Remove(1, 1);
            var store = new ServerStore(AppContext.BaseDirectory);
            SharedRoot root = store.AddRoot(new AddRootRequest
            {
                Name = "data",
                Path = shorthandPath,
                Permission = Permissions.ReadWrite
            });

            Assert.Equal(Path.GetFullPath(dataDirectory), root.PhysicalPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreateDirectTempShareNormalizesWindowsDriveShorthand()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);

            string shorthandPath = dataDirectory.Remove(1, 1);
            var store = new ServerStore(AppContext.BaseDirectory);
            TempShare share = store.CreateTempShareForPaths(new[] { shorthandPath }, null, 30);

            FileSelection item = Assert.Single(share.Items);
            Assert.Equal(Path.GetFullPath(dataDirectory), item.PhysicalPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_AddRootRejectsDriveRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            string driveRoot = Path.GetPathRoot(tempDirectory) ?? "C:\\";
            var store = new ServerStore(AppContext.BaseDirectory);

            Assert.Throws<InvalidOperationException>(() => store.AddRoot(new AddRootRequest
            {
                Name = "drive",
                Path = driveRoot,
                Permission = Permissions.ReadWrite
            }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreateDirectTempShareAllowsDriveRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            string driveRoot = Path.GetPathRoot(tempDirectory) ?? "C:\\";
            var store = new ServerStore(AppContext.BaseDirectory);

            TempShare share = store.CreateTempShareForPaths(new[] { driveRoot }, null, 30);

            FileSelection item = Assert.Single(share.Items);
            Assert.Equal("direct", item.RootId);
            Assert.Equal(Path.GetFullPath(driveRoot), item.PhysicalPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreateDirectTempShareAllowsLargeBatch()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            Directory.CreateDirectory(dataDirectory);

            var paths = Enumerable.Range(0, 101)
                .Select(index =>
                {
                    string path = Path.Combine(dataDirectory, $"result-{index:D3}.txt");
                    File.WriteAllText(path, "result");
                    return path;
                })
                .ToList();

            var store = new ServerStore(AppContext.BaseDirectory);

            TempShare share = store.CreateTempShareForPaths(paths, null, 30);

            Assert.Equal(101, share.Items.Count);
            Assert.Equal("临时分享 101 个项目", share.Name);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreateTempShareRejectsRemovedRootSelection()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(Path.Combine(dataDirectory, "result.txt"), "result");

            var store = new ServerStore(AppContext.BaseDirectory);
            SharedRoot root = store.AddRoot(new AddRootRequest
            {
                Name = "data",
                Path = dataDirectory,
                Permission = Permissions.ReadWrite
            });

            Assert.True(store.RemoveRoot(root.Id));

            Assert.Throws<InvalidOperationException>(() => store.CreateTempShare(new TempShareCreateRequest
            {
                Name = "stale",
                Items = new List<FileSelection>
                {
                    new() { RootId = root.Id, Path = "/result.txt" }
                }
            }));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreatesInitialNetworkSecurityDefaults()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);

            var store = new ServerStore(AppContext.BaseDirectory);
            var security = store.Snapshot().NetworkSecurity;

            Assert.True(security.EnableHttp);
            Assert.True(security.EnableHttps);
            Assert.Equal(AppPaths.DefaultHttpsPort, security.HttpsPort);
            Assert.Equal(HttpsModes.SelfSigned, security.HttpsMode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void CertificateHelpers_LoadHttpsCertificateCreatesSelfSignedPfx()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);

            using var certificate = CertificateHelpers.LoadHttpsCertificate(store);

            Assert.NotNull(certificate);
            Assert.True(File.Exists(AppPaths.SelfSignedCertificatePath));
            Assert.True(certificate.HasPrivateKey);
            Assert.Equal(64, CertificateHelpers.CertificateFingerprintSha256(certificate).Length);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_UpdateNetworkSecurityCanDisableHttps()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);

            store.UpdateNetworkSecurity(new NetworkSecurityUpdateRequest
            {
                EnableHttps = false,
                HttpsMode = HttpsModes.Disabled
            });
            var reloaded = new ServerStore(AppContext.BaseDirectory);
            var security = reloaded.Snapshot().NetworkSecurity;

            Assert.False(security.EnableHttps);
            Assert.Equal(HttpsModes.Disabled, security.HttpsMode);
            Assert.False(reloaded.IsHttpsEnabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ServerEventHub_DeliversPublishedEventsToSubscribers()
    {
        var hub = new ServerEventHub();
        await using var subscription = hub.Subscribe();

        ServerEvent published = hub.Publish("files.changed", new Dictionary<string, object?>
        {
            ["rootId"] = "root-1",
            ["path"] = "/result.txt"
        });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        Assert.True(await subscription.Reader.WaitToReadAsync(timeout.Token));
        Assert.True(subscription.Reader.TryRead(out ServerEvent? received));
        Assert.Equal(published.Id, received.Id);
        Assert.Equal("files.changed", received.Type);
        Assert.Equal("root-1", received.Data["rootId"]);
        Assert.Equal("/result.txt", received.Data["path"]);
    }

    [Fact]
    public async Task PreviewHelpers_ReadTextPreviewCapsLargeText()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(tempDirectory);
            string file = Path.Combine(tempDirectory, "result.txt");
            File.WriteAllText(file, new string('a', 1000));

            TextPreview preview = await PreviewHelpers.ReadTextPreviewAsync(file, 200, CancellationToken.None);

            Assert.Equal("result.txt", preview.Name);
            Assert.Equal(200, preview.Text.Length);
            Assert.True(preview.Truncated);
        }
        finally
        {
            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerStore_CreatesInitialConfigInOverrideDirectory()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);

            var store = new ServerStore(AppContext.BaseDirectory);
            var snapshot = store.Snapshot();

            Assert.True(File.Exists(Path.Combine(tempDirectory, "lanfileserver.config.json")));
            Assert.Equal(AppPaths.DefaultPort, snapshot.Port);
            Assert.StartsWith("server-", snapshot.ServerId, StringComparison.Ordinal);
            Assert.NotEmpty(snapshot.AdminToken);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", previousOverride);

            if (Directory.Exists(tempDirectory))
            {
                Directory.Delete(tempDirectory, recursive: true);
            }
        }
    }
}
