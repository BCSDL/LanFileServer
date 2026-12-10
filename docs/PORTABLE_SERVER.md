# 无桌面服务端（2.0 预览）

## 用哪个版本

需要双击安装、Windows 右键菜单、文件夹选择框或图片缩略图时，继续用 Windows 桌面版。这里的版本只运行后台服务，用浏览器管理。没有新增第三种分享协议。手机仍使用原有的扫码、配对审批和授权目录 API。

首轮目标为 Linux、macOS、Windows 的 x64 和 ARM64。CI 会在每种系统的默认运行器上跑测试，再交叉发布两种架构。生成归档不代表另一种架构也实机测试过。容器示例针对支持 host 网络的原生 Linux Docker。macOS 安装器、系统服务自动注册和 NAS 厂商套件不在本次预览内。

## 在本机试用

使用单独的普通用户运行，先确认 5000、5443 没有被原服务或其他软件占用。默认不会自动避开已占用端口。不要以 root 运行，不要在共享目录或源码树内存放配置。

**从源码运行**需要 .NET 10 SDK。在仓库根目录执行：

```sh
dotnet publish src/LanFileServer.Server/LanFileServer.Server.csproj -c Release -p:UseAppHost=false -o dist/server
cd dist/server
dotnet LanFileServer.Server.dll --init
dotnet LanFileServer.Server.dll --show-admin-token
dotnet LanFileServer.Server.dll --local-only
```

只拿到框架依赖版 ZIP 时解压进入目录，安装 ASP.NET Core Runtime 10 后从上述第三条开始。拿到 CI 生成的对应架构自包含包时，解压后将 `dotnet LanFileServer.Server.dll` 换成 `./LanFileServer.Server`，Windows 为 `.\LanFileServer.Server.exe`。

1. `--init` 只初始化并显示配置路径，不监听端口。若已有 Windows 服务，可在**新版本未运行时**用文本编辑器修改新配置的顶层 `Port` 和 `NetworkSecurity.HttpsPort`，例如改为 15000 和 15443。
2. `--show-admin-token` 只在交互终端显示本实例的管理密钥，不要截图、转发或写入日志。服务已启动时也能在同一账号和配置目录下另开终端执行。
3. `--local-only` 只绑定回环地址，不发发现广播。打开启动时显示的管理地址（默认 http://127.0.0.1:5000/admin），输入管理密钥。此模式生成的本地二维码不供另一台手机连接。
4. 输入服务器上的绝对路径，例如 `/srv/reports`，权限先选只读。远程管理时输入的不是浏览器所在电脑的路径。建议先用不含隐私数据的样本测试。
5. 按 Ctrl+C 停止。确认处于可信局域网、主机访问策略已配置后，去掉 `--local-only` 启动。默认 HTTP 5000、HTTPS 5443、UDP 50501 用于局域网；管理页面仍默认限本机。此版本不会改动主机防火墙。不要把默认局域网配置直接暴露在公网。

没有桌面的服务器可以通过已有的 SSH 管理通道将服务器回环地址上的管理端口转发到管理员电脑；无需开放管理页面给整个局域网。公网部署前先阅读 [部署边界](PUBLIC_DEPLOYMENT.md)，其中 Windows 安装和防火墙命令不适用于无桌面版。

## 持久化与恢复

- 默认使用当前用户本地应用数据目录下的 `LanFileServer.Server`。可用环境变量 `LANFILESERVER_CONFIG_DIR` 覆盖，所有命令必须指向同一个绝对路径。Unix 要求专用目录权限为 0700、无符号链接。macOS 下使用实际路径，例如 `/Users/用户名/Library/Application Support/LanFileServer.Server`。
- 配置目录包含 JSON、密钥环 `keys/`、证书 `certificates/` 等。使用 ASP.NET Core Data Protection 保护管理密钥和 PFX 密码。密钥环与密文位于同一持久卷，**只靠此机制不能防止整卷被复制后读取**。限制目录访问，使用加密存储及加密备份。不要把目录提交到 Git、打入开发包或配置成共享路径。
- 停服务后完整备份整个目录，恢复时检查所有者及权限。不要只还原 JSON，丢失密钥环时服务会拒绝启动。不要混用 Windows DPAPI 版配置；首次从桌面版切换应创建新实例、重新添加目录和配对。切回旧版时先停止新实例，再使用旧版原配置。
- 一个目录只允许一个运行实例。管理命令不会覆盖正在运行的服务配置。不要同时运行两个指向同一批可写文件的实例。

## Linux Docker

从仓库根目录运行，下面将宿主机已有的报告目录只读挂载到容器的 `/srv/reports`。服务以容器内非 root 账号运行，该账号需要有报告目录的读取权限。登录后添加共享路径时输入容器内的 `/srv/reports`，选择只读。

```sh
export LFS_REPORTS_DIR=/srv/reports
docker compose -f docker/compose.yaml config -q
docker compose -f docker/compose.yaml up -d --build
docker compose -f docker/compose.yaml exec server dotnet LanFileServer.Server.dll --show-admin-token
```

示例默认只监听宿主机回环地址，配置保存在命名卷 `state`。仅在确认需要局域网访问时，给 Compose 的 `server` 添加与 `restart` 同级的 `command: []` 来取消默认参数，然后重新执行 `up -d`。使用 host 网络，不再设置 `ports`。操作完用 `docker compose -f docker/compose.yaml down` 停止并保留卷。不要加 `-v`，否则会删除持久化数据。

## 开发验证

```sh
dotnet test LanFileServer.Tests/LanFileServer.Tests.csproj -c Release -p:PortableServer=true
dotnet publish src/LanFileServer.Server/LanFileServer.Server.csproj -c Release -r linux-arm64 --self-contained true
```

Windows 桌面版仍使用 `LanFileServer.Check.cmd`。无桌面版测试会在临时目录启动回环进程，检查设备信息、HTTPS 指纹及管理接口。独立的配对测试验证审批、重载凭据和目录读取。移动端可读取 `GET /api/device` 的 `capabilities.thumbnails`；为 false 时不要请求缩略图，旧端点返回 501，原文件接口和文本预览不变。

实现参考：[ASP.NET Core 独立密钥提供程序](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/non-di-scenarios?view=aspnetcore-10.0)、[.NET 容器构建](https://learn.microsoft.com/en-us/dotnet/core/docker/build-container)。
