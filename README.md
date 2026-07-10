# LanFileServer

Windows 局域网安全文件访问服务端。它提供常驻后台服务、共享路径管理、客户端配对、临时分享二维码、右键菜单临时分享和本地管理页面。

共享路径按规范化后的物理路径保持唯一；重复添加同一文件夹会更新原配置。管理员可为每个客户端选择可见共享目录并分别授予只读或读写权限，本机管理页面始终保留完整管理权。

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

## 打包

```bat
LanFileServer.Package.cmd
```

该命令会重新发布 self-contained Windows 程序，并生成两个压缩包：

- `LanFileServer-Install.zip`：给普通用户安装，包含 `App/LanFileServer.exe`、安装脚本和说明。
- `LanFileServer-Dev.zip`：给维护开发使用，包含源码、测试、文档、安装脚本和打包脚本本身，不包含 exe、`bin/`、`obj/`、`publish/`。

## 网络安全模式

- 临时分享二维码默认继续使用 HTTP，方便普通客户扫码下载。
- App 长期配对优先使用自签名 HTTPS，配对二维码和 `/api/device` 会提供 HTTPS 地址和证书 SHA-256 指纹。
- 正式域名证书暂时通过 PFX 配置字段和 `/api/admin/network-security` 预留接口，后续接手的人可以继续开发域名、反向代理或多端点映射。

更多维护说明见 `docs/MAINTENANCE.md`。
