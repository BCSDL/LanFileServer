# LanFileServer 安装说明

普通局域网升级可选 `LanFileServer.Update.cmd`，前提是已安装在标准路径，启用 HTTP 和自签名 HTTPS，服务运行中且没有传输。升级前关闭桌面管理器和分享窗口，断开移动客户端。先从可信来源取得完整安装包，解压后启动。没有内置远程下载或定时更新。若要变更网络、修复注册或首次安装，使用下方 Setup。

1. 运行 `Publish-Windows.ps1` 生成发布包。
2. 右键 `LanFileServer.Setup.cmd`，选择“以管理员身份运行”。
3. 安装器会复制程序到 `C:\ProgramData\LanFileServer\App`。
4. 安装器会注册并启动 `LanFileServer` Windows 服务，设置开机自启动。
5. 安装器会注册资源管理器右键菜单：`用 LanFileServer 临时分享`。
6. 安装器会按已保存的部署模式重建防火墙：局域网端口只允许本地子网，公网直连只开放正式 HTTPS，反向代理不会开放 LanFileServer 后端 TCP 端口；UDP 发现始终只允许本地子网。

已经安装过时，可以再次以管理员身份运行 `LanFileServer.Setup.cmd`。安装器会先卸载旧服务、旧右键菜单、旧协议和旧防火墙规则，再复制程序文件并重建服务；配置文件会保留，不需要先手动卸载。

安装包内的 `App\LanFileServer.exe` 是 self-contained 程序。目标电脑不需要安装 .NET SDK；即使只有 .NET Runtime 也可以安装运行。只有开发维护包需要 .NET SDK 来构建和发布。

安装完成后，普通用户只需要双击：

`C:\ProgramData\LanFileServer\App\LanFileServer.exe`

双击会打开管理器；后台服务会常驻运行。

配置域名、PFX 或 Caddy/IIS/Nginx 前，请阅读安装包中的 `docs\PUBLIC_DEPLOYMENT.md`。保存网络配置后要再次运行 setup，使监听方式和防火墙规则同步更新。

卸载服务和右键菜单时，以管理员身份运行 `Uninstall-LanFileServer.cmd`。配置文件会保留在：

`C:\ProgramData\LanFileServer\Config`
