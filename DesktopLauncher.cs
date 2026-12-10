using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace LanFileServer;

/// <summary>
/// Handles desktop-mode command routing before the process starts the ASP.NET Core backend.
/// </summary>
public static class DesktopLauncher
{
    private const int ShareBatchQuietMilliseconds = 700;
    private const int ShareBatchMaxWaitMilliseconds = 3500;
    private const string ShareBatchMutexName = @"Local\LanFileServerTempShareBatch";

    private static string ShareBatchPath => Path.Combine(AppPaths.ConfigDirectory, "temp-share-pending.json");

    /// <summary>
    /// Executes desktop commands such as install, uninstall, admin-page launch, or context-menu sharing.
    /// </summary>
    /// <returns>True when the command was handled and the web backend should not be started.</returns>
    public static bool TryHandle(string[] args)
    {
        if (WindowsServiceHelpers.IsWindowsService() || args.Contains("--service", StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        string command = args.FirstOrDefault() ?? "";
        if (command.StartsWith("lanfileserver://", StringComparison.OrdinalIgnoreCase))
        {
            HandleProtocolCommand(command);
            return true;
        }

        if (string.Equals(command, "--install", StringComparison.OrdinalIgnoreCase))
        {
            WindowsIntegration.InstallServiceAndContextMenu();
            ShowInfo("LanFileServer 已安装并启动。右键菜单也已经注册。");
            return true;
        }

        if (string.Equals(command, "--uninstall", StringComparison.OrdinalIgnoreCase))
        {
            WindowsIntegration.UninstallServiceAndContextMenu();
            ShowInfo("LanFileServer 服务和右键菜单已移除。");
            return true;
        }

        if (string.Equals(command, "--share", StringComparison.OrdinalIgnoreCase))
        {
            ShareFromExplorer(args.Skip(1));
            return true;
        }

        if (string.Equals(command, "--open-admin", StringComparison.OrdinalIgnoreCase))
        {
            OpenAdminPage();
            return true;
        }

        ShowManager();
        return true;
    }

    private static void ShowManager()
    {
        RunSta(() =>
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new ManagerForm());
        });
    }

    private static void HandleProtocolCommand(string uriText)
    {
        try
        {
            var uri = new Uri(uriText);
            if (string.Equals(uri.Host, "pick-folder", StringComparison.OrdinalIgnoreCase))
            {
                PickFolderAndAddRoot(uri);
                return;
            }

            ShowError("不支持的 LanFileServer 操作。");
        }
        catch (Exception ex)
        {
            ShowError($"执行 LanFileServer 操作失败：{ex.Message}");
        }
    }

    private static void PickFolderAndAddRoot(Uri uri)
    {
        var parameters = ParseQuery(uri.Query);
        string token = parameters.GetValueOrDefault("token", "");
        var store = new ServerStore(AppContext.BaseDirectory);
        string name = parameters.GetValueOrDefault("name", "");
        string permission = parameters.GetValueOrDefault("permission", Permissions.ReadOnly);
        bool promptPermission = string.Equals(parameters.GetValueOrDefault("promptPermission", ""), "1", StringComparison.OrdinalIgnoreCase);

        string? selectedPath = null;
        string selectedPermission = Permissions.Normalize(permission);
        RunSta(() =>
        {
            if (promptPermission)
            {
                using var permissionDialog = new RootPermissionForm(selectedPermission);
                if (permissionDialog.ShowDialog() != DialogResult.OK)
                {
                    return;
                }

                selectedPermission = permissionDialog.SelectedPermission;
            }

            using var dialog = new FolderBrowserDialog
            {
                Description = "选择要作为共享路径的文件夹",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true
            };

            if (dialog.ShowDialog() == DialogResult.OK)
            {
                selectedPath = dialog.SelectedPath;
            }
        });

        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            ShowError("缺少管理密钥，请从管理页面重新打开文件夹选择。");
            return;
        }

        using var client = CreateLocalHttpClient(store, TimeSpan.FromSeconds(10));
        var request = new AddRootRequest
        {
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(selectedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) : name,
            Path = selectedPath,
            Permission = selectedPermission
        };

        using var message = new HttpRequestMessage(HttpMethod.Post, $"{LocalAdminBaseUrl(store)}/api/admin/roots")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        using HttpResponseMessage response = client.Send(message);
        string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(body);
        }

        ShowInfo("共享路径已添加，管理页面会自动刷新。");
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        return query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Where(parts => parts.Length == 2)
            .ToDictionary(
                parts => DecodeQueryValue(parts[0]),
                parts => DecodeQueryValue(parts[1]),
                StringComparer.OrdinalIgnoreCase);
    }

    private static string DecodeQueryValue(string value)
    {
        return Uri.UnescapeDataString(value.Replace("+", " ", StringComparison.Ordinal));
    }

    private static void ShareFromExplorer(IEnumerable<string> targetPaths)
    {
        try
        {
            var paths = NormalizeTargetPaths(targetPaths);
            if (paths.Count == 0)
            {
                ShowError("没有收到要分享的文件路径。");
                return;
            }

            QueueAndShareAfterExplorerBatch(paths);
        }
        catch (Exception ex)
        {
            ShowError($"临时分享失败：{ex.Message}");
        }
    }

    private static void SharePaths(IReadOnlyList<string> targetPaths)
    {
        if (targetPaths.Count == 0)
        {
            ShowError("没有收到要分享的文件路径。");
            return;
        }

        try
        {
            EnsureBackendAvailable();
            var store = new ServerStore(AppContext.BaseDirectory);
            using var client = CreateLocalHttpClient(store, TimeSpan.FromSeconds(10));

            var request = new TempSharePathRequest
            {
                Path = targetPaths[0],
                Paths = targetPaths.ToList(),
                Name = ShareName(targetPaths),
                TtlMinutes = 10,
                MaxDownloads = Math.Max(3, targetPaths.Count)
            };

            using var message = new HttpRequestMessage(HttpMethod.Post, $"{LocalAdminBaseUrl(store)}/api/admin/temp-shares/path")
            {
                Content = JsonContent.Create(request)
            };
            message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", store.AdminToken);

            using HttpResponseMessage response = client.Send(message);
            string body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(body);
            }

            var result = JsonSerializer.Deserialize<TempShareCreatedResponse>(body, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? throw new InvalidOperationException("临时分享响应无法解析");

            RunSta(() =>
            {
                ApplicationConfiguration.Initialize();
                Application.Run(new ShareResultForm(ShareResultDisplay(targetPaths), result.Url, result.QrDataUrl));
            });
        }
        catch (Exception ex)
        {
            ShowError($"临时分享失败：{ex.Message}");
        }
    }

    private static List<string> NormalizeTargetPaths(IEnumerable<string> targetPaths)
    {
        return SharedRootSafety.NormalizeCommandLinePaths(targetPaths);
    }

    private static void QueueAndShareAfterExplorerBatch(IReadOnlyList<string> targetPaths)
    {
        Directory.CreateDirectory(AppPaths.ConfigDirectory);
        using var mutex = new Mutex(initiallyOwned: false, ShareBatchMutexName);

        if (!TryEnterShareBatchMutex(mutex))
        {
            SharePaths(targetPaths);
            return;
        }

        try
        {
            var state = ReadShareBatch();
            state.Paths.AddRange(targetPaths);
            state.Paths = state.Paths
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            state.UpdatedAtUtc = DateTime.UtcNow;
            WriteShareBatch(state);
        }
        finally
        {
            mutex.ReleaseMutex();
        }

        DrainShareBatchAfterQuietPeriod(mutex);
    }

    private static void DrainShareBatchAfterQuietPeriod(Mutex mutex)
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(ShareBatchMaxWaitMilliseconds);

        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(ShareBatchQuietMilliseconds);

            if (!TryEnterShareBatchMutex(mutex))
            {
                return;
            }

            List<string>? pathsToShare = null;
            TimeSpan waitFor = TimeSpan.Zero;

            try
            {
                var state = ReadShareBatch();
                if (state.Paths.Count == 0)
                {
                    return;
                }

                TimeSpan quietFor = DateTime.UtcNow - state.UpdatedAtUtc;
                if (quietFor < TimeSpan.FromMilliseconds(ShareBatchQuietMilliseconds))
                {
                    waitFor = TimeSpan.FromMilliseconds(ShareBatchQuietMilliseconds) - quietFor;
                }
                else
                {
                    pathsToShare = state.Paths
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    File.Delete(ShareBatchPath);
                }
            }
            finally
            {
                mutex.ReleaseMutex();
            }

            if (pathsToShare != null)
            {
                SharePaths(pathsToShare);
                return;
            }

            if (waitFor > TimeSpan.Zero)
            {
                Thread.Sleep(waitFor);
            }
        }
    }

    private static bool TryEnterShareBatchMutex(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(TimeSpan.FromSeconds(5));
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
    }

    private static ShareBatchState ReadShareBatch()
    {
        if (!File.Exists(ShareBatchPath))
        {
            return new ShareBatchState();
        }

        try
        {
            return JsonSerializer.Deserialize<ShareBatchState>(File.ReadAllText(ShareBatchPath)) ?? new ShareBatchState();
        }
        catch
        {
            return new ShareBatchState();
        }
    }

    private static void WriteShareBatch(ShareBatchState state)
    {
        File.WriteAllText(ShareBatchPath, JsonSerializer.Serialize(state));
    }

    private static string ShareName(IReadOnlyList<string> targetPaths)
    {
        if (targetPaths.Count == 1)
        {
            return Path.GetFileName(targetPaths[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        return $"临时分享 {targetPaths.Count} 个项目";
    }

    private static string ShareResultDisplay(IReadOnlyList<string> targetPaths)
    {
        if (targetPaths.Count == 1)
        {
            return targetPaths[0];
        }

        var names = targetPaths
            .Take(6)
            .Select(path => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        string suffix = targetPaths.Count > 6 ? "\r\n..." : "";
        return $"{targetPaths.Count} 个项目\r\n{string.Join("\r\n", names)}{suffix}";
    }

    private static void OpenAdminPage()
    {
        try
        {
            EnsureBackendAvailable();
            var store = new ServerStore(AppContext.BaseDirectory);
            string url = $"{LocalAdminBaseUrl(store)}/admin#token={Uri.EscapeDataString(store.AdminToken)}";
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowError($"打开管理页面失败：{ex.Message}");
        }
    }

    private static void EnsureBackendAvailable()
    {
        var store = new ServerStore(AppContext.BaseDirectory);
        if (WaitForPing(store, TimeSpan.FromSeconds(1)))
        {
            return;
        }

        WindowsIntegration.StartService();
        if (WaitForPing(store, TimeSpan.FromSeconds(8)))
        {
            return;
        }

        StartUserBackend();
        if (WaitForPing(store, TimeSpan.FromSeconds(8)))
        {
            return;
        }

        throw new InvalidOperationException("后台服务没有启动，请先点击“一键安装并启动服务”。");
    }

    private static void StartUserBackend()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = AppPaths.CurrentExePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("--service");
            Process.Start(psi);
        }
        catch
        {
            // The caller will surface the ping failure.
        }
    }

    private static bool WaitForPing(ServerStore store, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow.Add(timeout);
        using var client = CreateLocalHttpClient(store, TimeSpan.FromMilliseconds(800));
        string baseUrl = LocalAdminBaseUrl(store);

        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using HttpResponseMessage response = client.GetAsync($"{baseUrl}/api/ping").GetAwaiter().GetResult();
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch
            {
                Thread.Sleep(300);
            }
        }

        return false;
    }

    private static string LocalAdminBaseUrl(ServerStore store)
    {
        NetworkSecurityConfig security = store.NetworkSecuritySnapshot();
        return security.DeploymentMode != DeploymentModes.Lan || store.IsHttpEnabled
            ? $"http://127.0.0.1:{store.Port}"
            : $"https://localhost:{store.HttpsPort}";
    }

    private static HttpClient CreateLocalHttpClient(ServerStore store, TimeSpan timeout)
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        if (!store.IsHttpEnabled && store.IsHttpsEnabled)
        {
            var expected = CertificateHelpers.GetHttpsCertificateInfo(store);
            handler.ServerCertificateCustomValidationCallback = (message, certificate, _, _) =>
                message.RequestUri?.IsLoopback == true && certificate != null && expected.Available &&
                SecurityHelpers.FixedTimeEquals(expected.FingerprintSha256, CertificateHelpers.CertificateFingerprintSha256(certificate));
        }
        return new HttpClient(handler) { Timeout = timeout };
    }

    private static void RunSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception != null)
        {
            throw exception;
        }
    }

    private static void ShowInfo(string message)
    {
        RunSta(() => MessageBox.Show(message, "LanFileServer", MessageBoxButtons.OK, MessageBoxIcon.Information));
    }

    private static void ShowError(string message)
    {
        RunSta(() => MessageBox.Show(message, "LanFileServer", MessageBoxButtons.OK, MessageBoxIcon.Error));
    }

    private sealed class TempShareCreatedResponse
    {
        public string Url { get; set; } = "";
        public string QrDataUrl { get; set; } = "";
    }

    private sealed class ShareBatchState
    {
        public List<string> Paths { get; set; } = new();
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    }

    private sealed class RootPermissionForm : Form
    {
        private readonly RadioButton _readOnly = new();
        private readonly RadioButton _readWrite = new();

        public RootPermissionForm(string defaultPermission)
        {
            Text = "选择共享权限";
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new System.Drawing.Size(360, 190);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;

            var title = new Label
            {
                Text = "请选择这个共享文件夹的权限",
                Left = 18,
                Top = 18,
                Width = 320,
                Height = 24,
                Font = new System.Drawing.Font(Font.FontFamily, 10, System.Drawing.FontStyle.Bold)
            };

            _readWrite.Text = "读写：允许浏览、下载、上传和删除";
            _readWrite.Left = 22;
            _readWrite.Top = 58;
            _readWrite.Width = 300;
            _readWrite.Height = 24;

            _readOnly.Text = "只读：只允许浏览和下载";
            _readOnly.Left = 22;
            _readOnly.Top = 90;
            _readOnly.Width = 300;
            _readOnly.Height = 24;

            if (Permissions.Normalize(defaultPermission) == Permissions.ReadOnly)
            {
                _readOnly.Checked = true;
            }
            else
            {
                _readWrite.Checked = true;
            }

            var ok = new Button
            {
                Text = "下一步",
                DialogResult = DialogResult.OK,
                Left = 158,
                Top = 136,
                Width = 92,
                Height = 32
            };

            var cancel = new Button
            {
                Text = "取消",
                DialogResult = DialogResult.Cancel,
                Left = 260,
                Top = 136,
                Width = 72,
                Height = 32
            };

            AcceptButton = ok;
            CancelButton = cancel;
            Controls.AddRange(new Control[] { title, _readWrite, _readOnly, ok, cancel });
        }

        public string SelectedPermission => _readOnly.Checked ? Permissions.ReadOnly : Permissions.ReadWrite;
    }

    private sealed class ManagerForm : Form
    {
        private readonly Label _status = new();
        private readonly TextBox _token = new();

        public ManagerForm()
        {
            Text = "LanFileServer 管理器";
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new System.Drawing.Size(680, 410);
            MinimumSize = new System.Drawing.Size(700, 450);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;

            var title = new Label
            {
                Text = "LanFileServer 局域网安全文件服务",
                AutoSize = true,
                Font = new System.Drawing.Font(Font.FontFamily, 13, System.Drawing.FontStyle.Bold),
                Left = 18,
                Top = 18
            };

            var intro = new Label
            {
                Text = "双击这个程序即可管理服务。安装后后台会常驻运行并开机自启动，右键文件可生成临时分享二维码。",
                Left = 18,
                Top = 52,
                Width = 630,
                Height = 48
            };

            _status.Left = 18;
            _status.Top = 112;
            _status.Width = 630;
            _status.Height = 42;

            _token.Left = 18;
            _token.Top = 168;
            _token.Width = 630;
            _token.ReadOnly = true;

            var install = Button("一键安装/更新服务和右键菜单", 18, 214, (_, _) =>
            {
                WindowsIntegration.RelaunchElevated("--install");
                Close();
            });

            var openAdmin = Button("打开管理页面", 346, 214, (_, _) => OpenAdminPage());
            var shareFile = Button("选择文件生成临时分享", 18, 264, (_, _) => PickAndShareFile());
            var copyToken = Button("复制管理密钥", 346, 264, (_, _) =>
            {
                Clipboard.SetText(_token.Text);
                MessageBox.Show("管理密钥已复制。", "LanFileServer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            });

            var uninstall = Button("卸载服务和右键菜单", 18, 314, (_, _) =>
            {
                if (MessageBox.Show("确定要卸载服务和右键菜单吗？配置文件不会删除。", "LanFileServer", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                {
                    WindowsIntegration.RelaunchElevated("--uninstall");
                    Close();
                }
            });

            Controls.AddRange(new Control[] { title, intro, _status, _token, install, openAdmin, shareFile, copyToken, uninstall });
            RefreshStatus();
        }

        private Button Button(string text, int left, int top, EventHandler click)
        {
            var button = new Button
            {
                Text = text,
                Left = left,
                Top = top,
                Width = 310,
                Height = 34
            };
            button.Click += click;
            return button;
        }

        private void RefreshStatus()
        {
            var store = new ServerStore(AppContext.BaseDirectory);
            _token.Text = store.AdminToken;
            bool installed = WindowsIntegration.IsServiceInstalled();
            bool running = WaitForPing(store, TimeSpan.FromMilliseconds(900));
            _status.Text = $"配置文件：{store.ConfigPath}\r\n服务状态：{(running ? "运行中" : installed ? "已安装但未响应" : "未安装")}";
        }

        private static void PickAndShareFile()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "选择要临时分享的文件",
                CheckFileExists = true,
                Multiselect = true
            };

            if (dialog.ShowDialog() == DialogResult.OK)
            {
                SharePaths(dialog.FileNames);
            }
        }
    }

    private sealed class ShareResultForm : Form
    {
        public ShareResultForm(string targetPath, string url, string qrDataUrl)
        {
            Text = "临时分享二维码";
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new System.Drawing.Size(560, 420);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;

            var title = new Label
            {
                Text = "临时分享已生成",
                Left = 18,
                Top = 18,
                AutoSize = true,
                Font = new System.Drawing.Font(Font.FontFamily, 12, System.Drawing.FontStyle.Bold)
            };

            var file = new Label
            {
                Text = targetPath,
                Left = 18,
                Top = 48,
                Width = 520,
                Height = 56
            };

            var picture = new PictureBox
            {
                Left = 190,
                Top = 110,
                Width = 180,
                Height = 180,
                SizeMode = PictureBoxSizeMode.Zoom,
                Image = DecodeQrImage(qrDataUrl)
            };

            var link = new TextBox
            {
                Text = url,
                Left = 18,
                Top = 304,
                Width = 520,
                ReadOnly = true
            };

            var copy = new Button { Text = "复制链接", Left = 18, Top = 352, Width = 160, Height = 34 };
            copy.Click += (_, _) =>
            {
                Clipboard.SetText(url);
                MessageBox.Show("链接已复制。", "LanFileServer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            var open = new Button { Text = "打开链接", Left = 202, Top = 352, Width = 160, Height = 34 };
            open.Click += (_, _) => Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });

            var close = new Button { Text = "关闭", Left = 386, Top = 352, Width = 134, Height = 34 };
            close.Click += (_, _) => Close();

            Controls.AddRange(new Control[] { title, file, picture, link, copy, open, close });
        }

        private static System.Drawing.Image DecodeQrImage(string dataUrl)
        {
            string base64 = dataUrl.Contains(',') ? dataUrl[(dataUrl.IndexOf(',') + 1)..] : dataUrl;
            byte[] bytes = Convert.FromBase64String(base64);
            return System.Drawing.Image.FromStream(new MemoryStream(bytes));
        }
    }
}
