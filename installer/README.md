# LanFileServer 安装说明

1. 运行 `Publish-Windows.ps1` 生成发布包。
2. 右键 `LanFileServer.Setup.cmd`，选择“以管理员身份运行”。
3. 安装器会复制程序到 `C:\ProgramData\LanFileServer\App`。
4. 安装器会注册并启动 `LanFileServer` Windows 服务，设置开机自启动。
5. 安装器会注册资源管理器右键菜单：`用 LanFileServer 临时分享`。
6. 安装器会添加 Windows 防火墙入站规则，允许本地子网访问服务端 HTTP 端口和发现端口。

已经安装过时，可以再次以管理员身份运行 `LanFileServer.Setup.cmd`。安装器会先卸载旧服务、旧右键菜单、旧协议和旧防火墙规则，再复制程序文件并重建服务；配置文件会保留，不需要先手动卸载。

安装包内的 `App\LanFileServer.exe` 是 self-contained 程序。目标电脑不需要安装 .NET SDK；即使只有 .NET Runtime 也可以安装运行。只有开发维护包需要 .NET SDK 来构建和发布。

安装完成后，普通用户只需要双击：

`C:\ProgramData\LanFileServer\App\LanFileServer.exe`

双击会打开管理器；后台服务会常驻运行。

卸载服务和右键菜单时，以管理员身份运行 `Uninstall-LanFileServer.cmd`。配置文件会保留在：

`C:\ProgramData\LanFileServer\Config`
