# LanFileServer

配套移动端：[LanFileServer Mobile 源码](https://github.com/BCSDL/LanFileServer-Mobile-App) · [Android 和 iOS 客户端下载](https://github.com/BCSDL/LanFileServer-Mobile-App/releases)。

[服务端 3.1.2 下载](https://github.com/BCSDL/LanFileServer/releases/tag/v3.1.2) · [更新日志](CHANGELOG.md)。从旧版升级时请先更新移动端，再更新服务端，避免旧客户端因缺少文件版本而无法删除或重命名。

服务端项目采用 [MIT 许可证](LICENSE)。第三方依赖保留各自的许可证。

Windows 取件：右键选中的项目生成分享。同一网络直接扫取件码；无线网卡空闲时，可在小窗中选择「开启临时热点」。客户用系统相机先加入临时 Wi-Fi，再扫取件码。无需 App，不运行扫码脚本。热点是可选的，详情见 [现场使用和验证](docs/MAINTENANCE.md#临时热点取件)。

LanFileServer 提供共享路径管理、客户端配对、临时分享二维码和本地管理页面，可由管理员选择局域网、公网直连或反向代理部署。

从 3.1.1 起，管理页从「系统设置 → 版本更新」选择更新渠道或开启每日检查；默认关闭，安装仍由用户决定。首次使用没有共享目录时进入「共享授权」，添加后可到「文件管理」查看。配对与临时分享是两个独立入口。

管理页「传输日志」中的“传输任务”可查看上传和下载合计速度，并区分分块接收进度与安全续传点。详见[监控读数与故障排查](docs/MAINTENANCE.md)。

| 使用场景 | 入口 |
| --- | --- |
| Windows 常驻服务、桌面管理、资源管理器右键分享 | 使用下方原有的 Windows 安装流程 |
| Linux、macOS、Docker 或无桌面 Windows（预览） | [无桌面服务端：启动、备份与验证](docs/PORTABLE_SERVER.md) |

两个版本使用相同的文件和配对 API，但配置目录、凭据保护方式不同。不要直接复制 Windows 安装目录到其他系统。下方涉及 CMD、服务注册和 Windows 防火墙的操作仅适用于 Windows 桌面版。

共享路径按规范化后的物理路径保持唯一；重复添加同一文件夹会更新原配置。管理员可为每个客户端选择可见共享目录并分别授予只读或读写权限，本机管理页面始终保留完整管理权。

## 临时分享怎么选

新建分享默认显示「文件取件」。在管理页的「设备设置 → 默认取件名称」填写常用标题并保存，例如「项目交付」；留空保存可恢复默认值。这个设置只影响之后创建的分享。

只改一次时，可在「文件管理 → 本次取件名称」填写后生成二维码。Windows 右键分享也可以直接在二维码小窗顶部修改并点「保存名称」。接收方重新打开或刷新原链接就能看到新标题；文件名、下载权限和剩余次数不变。

分享多个文件时，在接收页面勾选需要的项目。大文件不想打包，点“直接下载所选”，浏览器可能要求允许多个下载。每个项目分别计次。只剩一次下载机会时，勾选部分文件后点“打包所选 ZIP”，或全选后点“全部打包 ZIP”，整个压缩包只计一次。仅打开页面不扣次数，开始下载后即使中断也会计次。

版本变化、升级检查和技术参考见 [更新日志](CHANGELOG.md)。

## 快速检查

```bat
LanFileServer.Check.cmd
```

该命令会执行格式检查、Release 构建、单元测试、安装脚本语法检查和 self-contained 发布冒烟测试。

## 发布和安装

**已有本机局域网服务，只更新程序**：从可信来源获取最新安装包，完整解压，关闭管理器和分享窗口，断开客户端后双击 `LanFileServer.Update.cmd`。它检查本地包、备份程序与配置、就地更新并核对服务身份；检测到启动或兼容性检查失败时会尝试恢复。它不会联网自动下载，不重建防火墙和服务。适用条件及恢复方法见 [维护说明](docs/MAINTENANCE.md#局域网就地升级)。

**首次安装、修改网络配置或重建右键菜单**：使用以下 Setup 流程。

```bat
LanFileServer.Publish.cmd
```

发布后以管理员身份运行 `LanFileServer.Setup.cmd`，即可安装 Windows 服务、开机自启动、资源管理器右键菜单和本地文件夹选择协议。
安装器会按管理员保存的部署模式重建 Windows 防火墙规则：局域网仅允许本地子网，公网直连只开放正式 HTTPS，反向代理不开放应用后端 TCP 端口。
已经安装过的电脑可以直接再次运行 `LanFileServer.Setup.cmd` 来升级覆盖；安装器会先移除旧服务和旧注册项，再重建服务，不需要先手动卸载。

## 打包

```bat
LanFileServer.Package.cmd
```

该命令会重新发布 self-contained Windows 程序，并生成两个压缩包：

- `LanFileServer-Install.zip`：给普通用户安装，包含 `App/LanFileServer.exe`、安装脚本和说明。
- `LanFileServer-Dev.zip`：给维护开发使用，包含源码、测试、文档、安装脚本和打包脚本本身，不包含 exe、`bin/`、`obj/`、`publish/`。

也可以在 GitHub 的 Actions → CI 中打开对应提交的成功记录，下载 `LanFileServer-win-x64` 构建产物，解压后按用途选其中一个 ZIP。

## 网络安全模式

- `局域网`：保留 HTTP 临时分享，并为 App 提供自签名 HTTPS 和证书指纹固定。
- `公网直连`：Kestrel 直接使用匹配域名的 PFX 正式证书；公网只开放 HTTPS，HTTP 管理后端仅监听本机。
- `反向代理`：Caddy、IIS、Nginx 或自定义代理负责公网证书，LanFileServer 后端只监听 `127.0.0.1`。
- 管理页面默认仅本机可访问；反向代理模式强制保持仅本机，代理模板也会拒绝 `/admin` 和 `/api/admin`。
- 所有模式都按请求验证 token 和目录权限；公网模式额外启用 Host 校验、HTTPS 强制、可信代理、严格 CORS、请求限流和客户端 token 到期。
- PFX 密码使用 Windows DPAPI 加密保存，公网模式的临时分享也必须使用 HTTPS。

完整配置步骤见 `docs/PUBLIC_DEPLOYMENT.md`，维护说明见 `docs/MAINTENANCE.md`。
