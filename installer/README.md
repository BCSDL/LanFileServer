# LanFileServer 安装说明

1. 运行 `Publish-Windows.ps1` 生成发布包。
2. 右键 `Install-LanFileServer.cmd`，选择“以管理员身份运行”。
3. 安装器会复制程序到 `C:\ProgramData\LanFileServer\App`。
4. 安装器会注册并启动 `LanFileServer` Windows 服务，设置开机自启动。
5. 安装器会注册资源管理器右键菜单：`用 LanFileServer 临时分享`。

安装完成后，普通用户只需要双击：

`C:\ProgramData\LanFileServer\App\LanFileServer.exe`

双击会打开管理器；后台服务会常驻运行。

卸载服务和右键菜单时，以管理员身份运行 `Uninstall-LanFileServer.cmd`。配置文件会保留在：

`C:\ProgramData\LanFileServer\Config`
