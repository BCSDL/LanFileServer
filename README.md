# LanFileServer

Windows 局域网安全文件访问服务端。它提供常驻后台服务、共享路径管理、客户端配对、临时分享二维码、右键菜单临时分享和本地管理页面。

## 快速检查

```bat
LanFileServer.Check.cmd
```

该命令会执行格式检查、Release 构建、单元测试、安装脚本语法检查和 self-contained 发布冒烟测试。

## 发布和安装

```bat
LanFileServer.Publish.cmd
```

发布后以管理员身份运行 `LanFileServer.Setup.cmd`，即可安装 Windows 服务、开机自启动、资源管理器右键菜单和本地文件夹选择协议。
安装器也会添加 Windows 防火墙入站规则，允许本地子网访问服务端端口。
已经安装过的电脑可以直接再次运行 `LanFileServer.Setup.cmd` 来升级覆盖；安装器会先移除旧服务和旧注册项，再重建服务，不需要先手动卸载。

更多维护说明见 `docs/MAINTENANCE.md`。
