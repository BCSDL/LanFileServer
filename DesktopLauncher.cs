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
                if (Permissions.CanWrite(selectedPermission) && MessageBox.Show(
                    $"高风险：将共享目录设为读写。\n{dialog.SelectedPath}\n获授权的客户端可新增文件，另有授权时还可删除、改名或覆盖原件。确定继续？",
                    "确认读写权限", MessageBoxButtons.YesNo, MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                {
                    return;
                }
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
                Application.Run(new ShareResultForm(targetPaths.Count, result, store, client));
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
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public DateTimeOffset ExpiresAt { get; set; }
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
        private readonly PictureBox _qr = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.White };
        private readonly Label _status = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        private readonly Label _hint = new() { Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleCenter };
        private readonly TextBox _value = new() { Dock = DockStyle.Fill, ReadOnly = true };
        private readonly Button _hotspot = new() { Text = "开启临时热点", AutoSize = true };
        private readonly Button _step = new() { Text = "查看入网码", AutoSize = true, Visible = false };
        private readonly Button _copy = new() { Text = "复制网址", AutoSize = true };
        private readonly Button _open = new() { Text = "打开网址", AutoSize = true };
        private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
        private readonly TempShareCreatedResponse _share;
        private readonly ServerStore _store;
        private readonly HttpClient _http;
        private GuestRadio? _radio;
        private bool _busy, _wifiPage, _lease, _ending, _finished;
        private string _payload = "";
        private DateTime _started;
        private DateTime? _completed;
        private string? _guestUrl;

        public ShareResultForm(int count, TempShareCreatedResponse share, ServerStore store, HttpClient client)
        {
            _share = share;
            _store = store;
            _http = client;
            Text = "文件取件 · LanFileServer";
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = new Font("Microsoft YaHei UI", 10);
            BackColor = Color.FromArgb(248, 250, 252);
            ForeColor = Color.FromArgb(26, 45, 52);
            _hint.ForeColor = Color.FromArgb(12, 103, 97);
            _status.ForeColor = Color.FromArgb(67, 86, 99);
            foreach (var action in new[] { _hotspot, _step, _copy, _open })
            {
                action.FlatStyle = FlatStyle.Flat;
                action.BackColor = Color.White;
                action.FlatAppearance.BorderColor = Color.FromArgb(177, 196, 197);
                action.Padding = new Padding(3, 1, 3, 1);
            }
            _copy.BackColor = Color.FromArgb(14, 107, 100);
            _copy.ForeColor = Color.White;
            ClientSize = new Size(510, 610);
            MinimumSize = new Size(440, 540);
            StartPosition = FormStartPosition.CenterScreen;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(20), ColumnCount = 1, RowCount = 7 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int h in new[] { 45, 40, 0, 36, 36, 50, 44 })
            {
                layout.RowStyles.Add(new RowStyle(h == 0 ? SizeType.Percent : SizeType.Absolute, h == 0 ? 100 : h));
            }

            var titleRow = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill };
            titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            titleRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var title = new TextBox
            {
                Text = share.Name,
                AccessibleName = "本次取件名称",
                MaxLength = TempShare.TitleMaxLength,
                Font = new Font(Font.FontFamily, 14, FontStyle.Bold),
                Dock = DockStyle.Fill
            };
            var saveTitle = new Button { Text = "保存名称", AutoSize = true, Enabled = false };
            title.TextChanged += (_, _) => saveTitle.Enabled = title.Text != share.Name;
            saveTitle.Click += async (_, _) =>
            {
                title.ReadOnly = true;
                saveTitle.Enabled = false;
                try
                {
                    using var response = await Control(HttpMethod.Put, "/title", JsonContent.Create(title.Text));
                    response.EnsureSuccessStatusCode();
                    var saved = await response.Content.ReadFromJsonAsync<TempShareCreatedResponse>();
                    share.Name = saved?.Name ?? throw new InvalidDataException("服务端未返回取件名称。");
                    title.Text = share.Name;
                    _status.Text = "名称已保存，原二维码仍有效。";
                }
                catch (Exception ex) { _status.Text = $"名称未保存：{ex.Message}"; }
                finally { title.ReadOnly = false; saveTitle.Enabled = title.Text != share.Name; }
            };
            titleRow.Controls.Add(title, 0, 0);
            titleRow.Controls.Add(saveTitle, 1, 0);
            layout.Controls.Add(titleRow, 0, 0);
            layout.Controls.Add(new Label { Text = $"{count} 个项目   ·   只读取件   ·   {share.ExpiresAt.LocalDateTime:HH:mm} 到期", Dock = DockStyle.Fill }, 0, 1);
            layout.Controls.Add(_qr, 0, 2);
            layout.Controls.Add(_hint, 0, 3);
            layout.Controls.Add(_value, 0, 4);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill };
            actions.Controls.AddRange([_hotspot, _step, _copy, _open]);
            _open.Click += (_, _) => Process.Start(new ProcessStartInfo { FileName = _guestUrl ?? _share.Url, UseShellExecute = true });
            layout.Controls.Add(actions, 0, 5);
            layout.Controls.Add(_status, 0, 6);
            Controls.Add(layout);
            _hotspot.Enabled = store.IsHttpEnabled && store.NetworkSecuritySnapshot().DeploymentMode == DeploymentModes.Lan;
            _status.Text = _hotspot.Enabled ? "客户不在同一网络时，可选择临时热点。" : "当前部署未启用局域网 HTTP 取件。";
            _hotspot.Click += async (_, _) => await ToggleHotspot();
            _step.Click += (_, _) => { _wifiPage = !_wifiPage; Render(); };
            _copy.Click += (_, _) =>
            {
                try { Clipboard.SetText(_value.Text); _status.Text = "已复制。"; }
                catch (System.Runtime.InteropServices.ExternalException) { _status.Text = "剪贴板忙，请手动复制。"; }
            };
            _clock.Tick += async (_, _) => await TickAsync();
            _clock.Start();
            FormClosing += async (_, e) =>
            {
                if (_busy || _ending) { e.Cancel = true; return; }
                if (_radio == null)
                {
                    return;
                }

                e.Cancel = true;
                _ending = true;
                await EndGuest("热点已关闭。");
                _ending = false;
                BeginInvoke(Close);
            };
            FormClosed += (_, _) => { _clock.Dispose(); StopRadio(); _qr.Image?.Dispose(); };
            Render();
        }

        private async Task<HttpResponseMessage> Control(HttpMethod method, string suffix, HttpContent? content = null)
        {
            using var req = new HttpRequestMessage(method, $"{LocalAdminBaseUrl(_store)}/api/admin/temp-shares/{Uri.EscapeDataString(_share.Id)}{suffix}");
            req.Headers.Authorization = new("Bearer", _store.AdminToken);
            req.Content = content;
            return await _http.SendAsync(req);
        }

        private async Task ToggleHotspot()
        {
            if (_busy)
            {
                return;
            }

            if (_radio == null && MessageBox.Show(this,
                "仅在无线网卡空闲、且允许客户连接本机时开启。网卡被其他程序接管时，请取消。本程序不会停止其他热点或共享公司网络。",
                "开启本次取件热点？", MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            {
                return;
            }

            _busy = true;
            _hotspot.Enabled = false;
            try
            {
                if (_radio != null)
                {
                    await EndGuest("本次热点已关闭。");
                    return;
                }
                using var lease = await Control(HttpMethod.Post, "/pickup");
                lease.EnsureSuccessStatusCode();
                _lease = true;
                if (IsDisposed)
                {
                    return;
                }

                _radio = new GuestRadio();
                _radio.Start();
                _started = DateTime.UtcNow;
                _wifiPage = true;
                _hotspot.Text = "结束热点取件";
                _status.Text = "正在等待 Windows 确认热点已启动…";
                Render();
            }
            catch (Exception)
            {
                StopRadio();
                if (_lease)
                {
                    await ReleaseLease();
                }

                if (!IsDisposed) { _status.Text = "无法启动：请检查网卡占用、驱动及服务端版本。原链接仍可使用。"; Render(); }
            }
            finally
            {
                _busy = false; if (!IsDisposed)
                {
                    _hotspot.Enabled = !_finished && DateTimeOffset.UtcNow < _share.ExpiresAt;
                }
            }
        }

        private async Task ReleaseLease()
        {
            _lease = false;
            try { using var result = await Control(HttpMethod.Delete, "/pickup"); }
            catch (Exception) { /* 服务端租约最迟随分享过期。 */ }
        }

        private void StopRadio()
        {
            try { _radio?.Dispose(); } catch (Exception) { /* 不调用全局热点停止或驱动重置。 */ }
            _radio = null;
            _guestUrl = null;
            _step.Visible = false;
            _wifiPage = false;
            _hotspot.Text = "开启临时热点";
        }

        private async Task EndGuest(string message)
        {
            StopRadio();
            _clock.Stop();
            DisableShare(message);
            try
            {
                using var result = await Control(HttpMethod.Delete, "");
                if (!result.IsSuccessStatusCode)
                {
                    throw new HttpRequestException();
                }
            }
            catch (Exception)
            {
                if (!IsDisposed)
                {
                    _status.Text = "热点已关闭；无法确认链接已撤销，请在管理页检查。";
                }
            }
            if (_lease)
            {
                await ReleaseLease();
            }
        }

        private void DisableShare(string text)
        {
            _finished = true;
            _payload = "";
            _qr.Image?.Dispose();
            _qr.Image = null;
            _value.Clear();
            _hint.Text = "";
            _hotspot.Enabled = _copy.Enabled = false;
            _open.Enabled = false;
            _status.Text = text;
        }

        private async Task TickAsync()
        {
            if (_busy)
            {
                return;
            }

            if (DateTimeOffset.UtcNow >= _share.ExpiresAt)
            {
                _clock.Stop();
                StopRadio();
                DisableShare("分享已到期。");
                return;
            }
            if (_radio == null)
            {
                return;
            }

            _busy = true;
            try
            {
                var state = _radio.Status;
                if (state is Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus.Aborted or Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus.Stopped ||
                    state != Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus.Started && DateTime.UtcNow - _started > TimeSpan.FromSeconds(10))
                {
                    StopRadio();
                    await ReleaseLease();
                    if (!IsDisposed) { Render(); _status.Text = "网卡不可用或已被占用，已返回原网络取件。"; }
                    return;
                }
                if (state != Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus.Started)
                {
                    return;
                }

                if (_guestUrl == null && _radio.Address is { } address)
                {
                    using var bound = await Control(HttpMethod.Put, "/pickup?address=" + Uri.EscapeDataString(address.ToString()));
                    bound.EnsureSuccessStatusCode();
                    if (IsDisposed)
                    {
                        return;
                    }

                    _guestUrl = new UriBuilder(_share.Url) { Scheme = "http", Host = address.ToString(), Port = _store.Port }.Uri.AbsoluteUri;
                    _wifiPage = false;
                }
                Render();
                using var response = await Control(HttpMethod.Get, "/pickup");
                if (IsDisposed)
                {
                    return;
                }

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    await EndGuest("分享已结束。");
                    return;
                }
                response.EnsureSuccessStatusCode();
                var p = await response.Content.ReadFromJsonAsync<PickupStatus>();
                if (p == null || IsDisposed)
                {
                    return;
                }

                if (p.Active == 0 && (p.Delivered >= p.Total || p.Remaining == 0))
                {
                    _completed ??= DateTime.UtcNow;
                    _status.Text = "传输结束，热点即将关闭。";
                    if (DateTime.UtcNow - _completed.Value >= TimeSpan.FromSeconds(5))
                    {
                        await EndGuest("取件已结束，热点已关闭，旧链接已撤销。");
                    }
                }
                else
                {
                    _completed = null;
                    _status.Text = _guestUrl == null ? "等待手机连接；没有互联网时请选择保持连接。" : $"服务端已发送 {p.Delivered} / {p.Total} 项";
                }
            }
            catch (Exception)
            {
                if (!IsDisposed)
                {
                    await EndGuest("服务状态不可确认，已结束热点。");
                }
            }
            finally { _busy = false; }
        }

        private sealed record PickupStatus(int Delivered, int Total, int Active, int Remaining);

        private void Render()
        {
            bool wifi = _radio != null && _wifiPage;
            _open.Visible = !wifi;
            if (wifi && _radio!.Status != Windows.Devices.WiFiDirect.WiFiDirectAdvertisementPublisherStatus.Started)
            {
                _qr.Image?.Dispose(); _qr.Image = null; _payload = ""; _value.Clear(); _copy.Enabled = false;
                _hint.Text = "正在准备临时热点";
                return;
            }
            string data = wifi ? $"WIFI:T:WPA;S:{_radio!.Ssid};P:{_radio.Password};;" : _guestUrl ?? _share.Url;
            _hint.Text = wifi ? "1 · 扫码加入临时 Wi-Fi" : _radio == null ? "同一网络 · 扫码取件" : "2 · 扫码打开取件页";
            _value.Text = wifi ? $"{_radio!.Ssid}    密码：{_radio.Password}" : data;
            _copy.Text = wifi ? "复制入网信息" : "复制网址";
            _copy.Enabled = true;
            _step.Visible = _guestUrl != null;
            _step.Text = wifi ? "查看取件码" : "查看入网码";
            if (_payload == data)
            {
                return;
            }

            _payload = data;
            var raw = Convert.FromBase64String(QrCodeHelpers.ToDataUrl(data).Split(',')[1]);
            using var bytes = new MemoryStream(raw);
            using var image = Image.FromStream(bytes);
            var old = _qr.Image;
            _qr.Image = new Bitmap(image);
            old?.Dispose();
        }
    }
}
