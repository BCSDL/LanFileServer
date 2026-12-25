using System.IO.Compression;
using System.Text.Json;

namespace LanFileServer.Tests;

public sealed partial class CoreBehaviorTests
{
    [Fact]
    public void EnterpriseGateRequiresExplicitIssuerAudienceAndLinkedSubject()
    {
        Assert.Null(EnterpriseIdentity.Parse(null, null));
        Assert.Throws<InvalidOperationException>(() => EnterpriseIdentity.Parse("http://example.invalid", "files"));
        Assert.Throws<InvalidOperationException>(() => EnterpriseIdentity.Parse("https://example.invalid", null));
        var gate = EnterpriseIdentity.Parse("https://example.invalid", "files")!;
        var client = new AuthorizedClient { Account = "alice" };
        var auth = new AuthContext { IsAuthenticated = true, Client = client };
        var identity = new System.Security.Claims.ClaimsIdentity("gateway");
        var principal = new System.Security.Claims.ClaimsPrincipal(identity);
        identity.AddClaim(new System.Security.Claims.Claim("iss", gate.Issuer));
        identity.AddClaim(new System.Security.Claims.Claim("sub", "alice"));
        Assert.True(gate.Matches(auth, principal));
        client.Account = "Alice";
        Assert.False(gate.Matches(auth, principal));
        client.Account = "";
        Assert.False(gate.Matches(auth, principal));
        Assert.False(gate.Matches(auth, null));
    }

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
    public void AccessPolicy_CombinesAdminClientRootAndAssignmentPermissions()
    {
        var writableRoot = new SharedRoot { Id = "root-write", Permission = Permissions.ReadWrite };
        var readonlyRoot = new SharedRoot { Id = "root-read", Permission = Permissions.ReadOnly };
        var client = new AuthorizedClient
        {
            ClientId = "client-a",
            Permission = Permissions.ReadWrite,
            RestrictToAssignedRoots = true,
            RootPermissions =
            [
                new ClientRootPermission { RootId = writableRoot.Id, Permission = Permissions.ReadWrite },
                new ClientRootPermission { RootId = readonlyRoot.Id, Permission = Permissions.ReadWrite }
            ]
        };
        var auth = new AuthContext
        {
            IsAuthenticated = true,
            ActorId = client.ClientId,
            Permission = client.Permission,
            Client = client
        };
        var unassignedRoot = new SharedRoot { Id = "root-other", Permission = Permissions.ReadWrite };

        Assert.Equal(Permissions.ReadWrite, AccessPolicy.EffectiveRootPermission(auth, writableRoot));
        Assert.True(AccessPolicy.CanWrite(auth, writableRoot));
        Assert.Equal(Permissions.ReadOnly, AccessPolicy.EffectiveRootPermission(auth, readonlyRoot));
        Assert.False(AccessPolicy.CanWrite(auth, readonlyRoot));
        Assert.Null(AccessPolicy.EffectiveRootPermission(auth, unassignedRoot));

        var admin = new AuthContext { IsAuthenticated = true, IsAdmin = true, Permission = Permissions.Admin };
        Assert.True(AccessPolicy.CanWrite(admin, readonlyRoot));
        Assert.Equal(Permissions.Admin, AccessPolicy.EffectiveRootPermission(admin, readonlyRoot));
    }

    [Fact]
    public void AccessPolicy_FiltersRestrictedClientEvents()
    {
        var client = new AuthorizedClient
        {
            ClientId = "client-a",
            RestrictToAssignedRoots = true,
            RootPermissions = [new ClientRootPermission { RootId = "root-a", Permission = Permissions.ReadOnly }]
        };
        var auth = new AuthContext
        {
            IsAuthenticated = true,
            ActorId = client.ClientId,
            Permission = Permissions.ReadOnly,
            Client = client
        };

        Assert.True(AccessPolicy.CanReceiveServerEvent(auth, Event("files.changed", "rootId", "root-a")));
        Assert.False(AccessPolicy.CanReceiveServerEvent(auth, Event("files.changed", "rootId", "root-b")));
        Assert.True(AccessPolicy.CanReceiveServerEvent(auth, Event("clients.changed", "clientId", "client-a")));
        Assert.False(AccessPolicy.CanReceiveServerEvent(auth, Event("clients.changed", "clientId", "client-b")));
        Assert.False(AccessPolicy.CanReceiveServerEvent(auth, Event("temp-shares.changed", "shareId", "share-a")));
        Assert.True(AccessPolicy.CanReceiveServerEvent(auth, new ServerEvent
        {
            Type = "roots.changed",
            Data = new Dictionary<string, object?> { ["rootId"] = "root-b", ["action"] = "removed" }
        }));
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
        Assert.Contains("&amp;item=0", html, StringComparison.Ordinal);
        Assert.DoesNotContain("&amp;path=", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HtmlPages_AdminContainsRootAndPerClientPermissionEditors()
    {
        string html = HtmlPages.Admin();

        Assert.Contains("data-save-root", html, StringComparison.Ordinal);
        Assert.Contains("id=\"client-root-editor\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"client-all-roots\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"save-client-roots\"", html, StringComparison.Ordinal);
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
    public void FileAccessHelpers_SafePathBlocksSymbolicLinkEscape()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string sharedRoot = Path.Combine(testRoot, "shared");
        string outsideRoot = Path.Combine(testRoot, "outside");
        string linkPath = Path.Combine(sharedRoot, "outside-link");

        try
        {
            Directory.CreateDirectory(sharedRoot);
            Directory.CreateDirectory(outsideRoot);
            File.WriteAllText(Path.Combine(outsideRoot, "secret.txt"), "secret");
            try
            {
                Directory.CreateSymbolicLink(linkPath, outsideRoot);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                return;
            }

            Assert.True(FileAccessHelpers.PathTraversesReparsePoint(linkPath));
            Assert.Throws<UnauthorizedAccessException>(() =>
                FileAccessHelpers.SafePath(sharedRoot, "outside-link/secret.txt"));
        }
        finally
        {
            if (Directory.Exists(linkPath))
            {
                Directory.Delete(linkPath);
            }
            if (Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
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
    public async Task ZipDownload_KeepsDuplicateFileNamesDistinct()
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
            var zip = new ZipDownload(CancellationToken.None);
            Assert.True(zip.Add(firstFile, "01-result.txt"));
            Assert.True(zip.Add(secondFile, "02-result.txt"));
            await zip.WriteAsync(memoryStream);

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
            Assert.Equal("文件取件", share.Name);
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
    public void ServerStore_AddingSameRootUpdatesExistingPermission()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);
            SharedRoot first = store.AddRoot(new AddRootRequest
            {
                Name = "初始名称",
                Path = dataDirectory,
                Permission = Permissions.ReadOnly
            });
            SharedRoot updated = store.AddRoot(new AddRootRequest
            {
                Name = "更新名称",
                Path = dataDirectory + Path.DirectorySeparatorChar,
                Permission = Permissions.ReadWrite
            });

            Assert.Equal(first.Id, updated.Id);
            Assert.Equal("更新名称", updated.Name);
            Assert.Equal(Permissions.ReadWrite, updated.Permission);
            Assert.Single(store.Snapshot().SharedRoots);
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
    public void ServerStore_LoadMergesDuplicateRootsAndRemapsReferences()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string configDirectory = Path.Combine(tempDirectory, "config");
        string dataDirectory = Path.Combine(tempDirectory, "data");
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            CreatePrivateDirectory(configDirectory);
            Directory.CreateDirectory(dataDirectory);
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", configDirectory);
            var config = new ServerConfig
            {
                ServerId = "server-test",
                ServerName = "Test",
                AdminToken = "admin-token",
                SharedRoots =
                [
                    new SharedRoot { Id = "root-old", Name = "旧名称", PhysicalPath = dataDirectory, Permission = Permissions.ReadOnly },
                    new SharedRoot { Id = "root-new", Name = "新名称", PhysicalPath = dataDirectory + Path.DirectorySeparatorChar, Permission = Permissions.ReadWrite }
                ],
                Clients =
                [
                    new AuthorizedClient
                    {
                        ClientId = "client-a",
                        RestrictToAssignedRoots = true,
                        RootPermissions = [new ClientRootPermission { RootId = "root-new", Permission = Permissions.ReadWrite }]
                    }
                ],
                TempShares =
                [
                    new TempShare
                    {
                        Id = "share-a",
                        Key = "key-a",
                        Items = [new FileSelection { RootId = "root-new", Path = "/result.txt" }]
                    }
                ]
            };
            string configPath = Path.Combine(configDirectory, "lanfileserver.config.json");
            File.WriteAllText(configPath, JsonSerializer.Serialize(config));

            var store = new ServerStore(AppContext.BaseDirectory);
            ServerConfig migrated = store.Snapshot();

            SharedRoot root = Assert.Single(migrated.SharedRoots);
            Assert.Equal("root-old", root.Id);
            Assert.Equal("新名称", root.Name);
            Assert.Equal(Permissions.ReadWrite, root.Permission);
            Assert.Equal("root-old", Assert.Single(Assert.Single(migrated.Clients).RootPermissions).RootId);
            Assert.Equal("root-old", Assert.Single(Assert.Single(migrated.TempShares).Items).RootId);

            AuthorizedClient updatedClient = Assert.IsType<AuthorizedClient>(store.UpdateClient("client-a", new ClientPermissionRequest
            {
                RestrictToAssignedRoots = true,
                RootPermissions =
                [
                    new ClientRootPermission { RootId = "root-old", Permission = Permissions.ReadWrite },
                    new ClientRootPermission { RootId = "root-old", Permission = Permissions.ReadOnly },
                    new ClientRootPermission { RootId = "missing-root", Permission = Permissions.ReadWrite }
                ]
            }));
            ClientRootPermission updatedGrant = Assert.Single(updatedClient.RootPermissions);
            Assert.Equal("root-old", updatedGrant.RootId);
            Assert.Equal(Permissions.ReadOnly, updatedGrant.Permission);

            var reloaded = new ServerStore(AppContext.BaseDirectory).Snapshot();
            Assert.Single(reloaded.SharedRoots);
            Assert.Equal("root-old", Assert.Single(reloaded.SharedRoots).Id);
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
    public void ServerStore_CreateDirectTempShareRejectsDriveRoot()
    {
        if (!AppPaths.DesktopIntegration)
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

            Assert.Throws<InvalidOperationException>(() => store.CreateTempShareForPaths([driveRoot], null, 30));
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
            Assert.Equal("文件取件", share.Name);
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
            var info = CertificateHelpers.GetHttpsCertificateInfo(store);
            Assert.True(info.Available);
            Assert.Equal(CertificateHelpers.CertificateFingerprintSha256(certificate), info.FingerprintSha256);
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
    public void ServerStore_PreservesDisabledHttpAcrossReload()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);
            store.UpdateNetworkSecurity(new NetworkSecurityUpdateRequest { EnableHttp = false });

            var reloaded = new ServerStore(AppContext.BaseDirectory);

            Assert.False(reloaded.Snapshot().NetworkSecurity.EnableHttp);
            Assert.False(reloaded.IsHttpEnabled);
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
    public void ServerStore_RejectsDisablingBothHttpAndHttps()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");

        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);

            InvalidOperationException error = Assert.Throws<InvalidOperationException>(() =>
                store.UpdateNetworkSecurity(new NetworkSecurityUpdateRequest
                {
                    EnableHttp = false,
                    EnableHttps = false,
                    HttpsMode = HttpsModes.Disabled
                }));

            Assert.Contains("至少需要启用一个", error.Message, StringComparison.Ordinal);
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
            Assert.Empty(snapshot.AdminToken);
            Assert.NotEmpty(snapshot.AdminTokenHash);
            Assert.NotEmpty(snapshot.ProtectedAdminToken);
            Assert.NotEmpty(store.AdminToken);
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
    public void HtmlPages_AdminContainsDeploymentAndZeroTrustControls()
    {
        string html = HtmlPages.Admin();

        Assert.Contains("id=\"deployment-mode\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"proxy-provider\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"trusted-proxies\"", html, StringComparison.Ordinal);
        Assert.Contains("id=\"token-lifetime\"", html, StringComparison.Ordinal);
        Assert.Contains("/api/admin/network-security/proxy-config", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ReverseProxyConfigGenerator_BlocksAdminAndUsesLoopbackBackend()
    {
        var config = new ServerConfig
        {
            Port = 5000,
            NetworkSecurity = new NetworkSecurityConfig
            {
                DeploymentMode = DeploymentModes.ReverseProxy,
                ReverseProxyProvider = ReverseProxyProviders.Caddy,
                PublicHttpsBaseUrl = "https://files.example.com"
            }
        };

        string generated = ReverseProxyConfigGenerator.Generate(config);

        Assert.Contains("files.example.com", generated, StringComparison.Ordinal);
        Assert.Contains("/api/admin", generated, StringComparison.Ordinal);
        Assert.Contains("respond @admin 403", generated, StringComparison.Ordinal);
        Assert.Contains("127.0.0.1:5000", generated, StringComparison.Ordinal);
    }

    [Fact]
    public void ServerStore_InvalidPublicConfigurationDoesNotPartiallyReplaceLanConfiguration()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);

            Assert.Throws<InvalidOperationException>(() => store.UpdateNetworkSecurity(new NetworkSecurityUpdateRequest
            {
                DeploymentMode = DeploymentModes.ReverseProxy,
                PublicHttpsBaseUrl = ""
            }));

            Assert.Equal(DeploymentModes.Lan, store.Snapshot().NetworkSecurity.DeploymentMode);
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
    public void ServerStore_ReverseProxyModeUsesLongPairingSecretAndPersistsSecurityBoundary()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
        try
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            var store = new ServerStore(AppContext.BaseDirectory);
            store.UpdateNetworkSecurity(new NetworkSecurityUpdateRequest
            {
                DeploymentMode = DeploymentModes.ReverseProxy,
                ReverseProxyProvider = ReverseProxyProviders.Nginx,
                PublicHttpsBaseUrl = "https://files.example.com",
                TrustedProxyAddresses = new List<string> { "127.0.0.1", "::1" }
            });

            PairTicket ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
            NetworkSecurityConfig security = new ServerStore(AppContext.BaseDirectory).Snapshot().NetworkSecurity;

            Assert.Equal(DeploymentModes.ReverseProxy, security.DeploymentMode);
            Assert.Equal(ReverseProxyProviders.Nginx, security.ReverseProxyProvider);
            Assert.True(ticket.PairCode.Length >= 20);
            Assert.False(ticket.PairCode.All(char.IsDigit));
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
    public void ServerStore_RejectsExpiredClientToken()
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), "LanFileServer.Tests", Guid.NewGuid().ToString("N"));
        string? previousOverride = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
        try
        {
            CreatePrivateDirectory(tempDirectory);
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", tempDirectory);
            const string token = "expired-client-token";
            var config = new ServerConfig
            {
                ServerId = "server-test",
                ServerName = "Test",
                AdminToken = "admin-token",
                Clients = new List<AuthorizedClient>
                {
                    new()
                    {
                        ClientId = "client-test",
                        ClientName = "Expired",
                        TokenHash = SecurityHelpers.Sha256(token),
                        TokenExpiresAt = DateTime.UtcNow.AddMinutes(-1),
                        Enabled = true
                    }
                }
            };
            File.WriteAllText(
                Path.Combine(tempDirectory, "lanfileserver.config.json"),
                JsonSerializer.Serialize(config));

            var store = new ServerStore(AppContext.BaseDirectory);
            var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            context.Request.Headers.Authorization = $"Bearer {token}";

            Assert.False(store.Authenticate(context.Request).IsAuthenticated);
            string migratedJson = File.ReadAllText(Path.Combine(tempDirectory, "lanfileserver.config.json"));
            Assert.DoesNotContain("admin-token", migratedJson, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(tempDirectory, "lanfileserver.config.json.bak")));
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
    public void LocalSecretProtector_RoundTripsMachineProtectedValue()
    {
        using var temp = new TransferDirectory();
        string protectedValue = LocalSecretProtector.Protect("certificate-password");

        Assert.NotEqual("certificate-password", protectedValue);
        Assert.Equal("certificate-password", LocalSecretProtector.Unprotect(protectedValue));
    }

    private static void CreatePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void DeploymentSecurity_AdminAccessRequiresLoopbackOrExplicitPrivateCidr()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse("192.168.10.25");
        var localOnly = new NetworkSecurityConfig { AdminAccessMode = AdminAccessModes.LocalOnly };
        var trusted = new NetworkSecurityConfig
        {
            AdminAccessMode = AdminAccessModes.TrustedNetworks,
            TrustedAdminNetworks = new List<string> { "192.168.10.0/24" }
        };

        Assert.False(DeploymentSecurity.IsAdminRequestAllowed(context, localOnly));
        Assert.True(DeploymentSecurity.IsAdminRequestAllowed(context, trusted));

        context.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
        Assert.True(DeploymentSecurity.IsAdminRequestAllowed(context, localOnly));
    }

    private static ServerEvent Event(string type, string key, object? value)
    {
        return new ServerEvent
        {
            Type = type,
            Data = new Dictionary<string, object?> { [key] = value }
        };
    }
}
