# LanFileServer 维护说明

这个项目是一个 Windows 局域网文件服务端，核心职责是：启动常驻后端、广播设备、管理共享路径、处理客户端配对、提供临时分享二维码，并注册 Windows 服务和右键菜单。

## 主要文件

- `Program.cs`：应用启动入口，只负责处理双击启动、创建 host、注册服务和映射端点。
- `LanFileServerStartup.cs`：ASP.NET Core host、Windows 服务、CORS、Kestrel 和启动日志配置。
- `LanFileServerEndpoints.cs`：管理接口、文件访问接口、配对接口和临时分享接口。
- `FileAccessHelpers.cs`：安全路径解析、文件元数据、下载响应和批量打包逻辑。
- `HtmlPages.cs`：内置首页、管理页面和临时分享页面 HTML。
- `QrCodeHelpers.cs`：二维码生成辅助逻辑。
- `DesktopLauncher.cs`：双击 `.exe` 后看到的 WinForms 管理器，以及右键临时分享弹窗。
- `ServerStore.cs`：配置文件读写、客户端授权、配对状态、临时分享、访问日志。
- `CertificateHelpers.cs`：HTTPS 证书加载、自签名证书生成和证书指纹计算。
- `ServerEventHub.cs`：SSE 实时事件总线，供移动端接收服务端状态变化。
- `SharedRootWatcherService.cs`：监听共享路径内文件变化，并发送防抖后的文件变动事件。
- `PreviewHelpers.cs`：文本摘要和图片缩略图生成逻辑。
- `WindowsIntegration.cs`：Windows 服务、开机自启动、右键菜单注册和卸载。
- `DiscoveryBroadcastService.cs`：局域网 UDP 设备广播。
- `Models.cs`：配置、授权、共享路径、临时分享和请求模型。
- `SecurityHelpers.cs`：token、id、配对码、hash 等安全辅助方法。
- `DeploymentSecurity.cs`：可信代理、Host、管理员网络、HTTPS、CORS、安全响应头和限流边界。
- `ReverseProxyConfigGenerator.cs`：Caddy、IIS、Nginx 与自定义代理模板。
- `LocalSecretProtector.cs`：使用 Windows DPAPI 保护 PFX 密码。
- `installer/`：安装、卸载、发布脚本。
- `scripts/New-Packages.ps1`：生成安装包和开发包；开发包会包含该脚本本身，便于后续维护者继续打包。

## 本地检查

每次修改后先运行：

```bat
LanFileServer.Check.cmd
```

这个脚本会依次执行：

- `dotnet restore`
- `dotnet format --verify-no-changes`
- `dotnet build -c Release`
- `dotnet test`
- PowerShell 安装脚本语法检查
- win-x64 self-contained publish smoke test
- XML doc comment 检查；主项目不再忽略 `CS1591`

当前测试项目是 `LanFileServer.Tests`，先覆盖权限、token/hash、首次配置创建这些基础行为。以后新增核心逻辑时，把对应测试放进这个项目。

## 发布

常规发布命令：

```powershell
dotnet publish LanFileServer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -o publish
```

也可以双击：

```bat
LanFileServer.Publish.cmd
```

发布后的 `LanFileServer.exe` 是 self-contained，可在同架构 Windows 机器运行；安装服务和右键菜单仍需要管理员权限。

## 打包

双击：

```bat
LanFileServer.Package.cmd
```

或运行：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\New-Packages.ps1
```

该脚本会先发布服务端程序，然后生成：

- `LanFileServer-Install.zip`：安装包，包含发布后的 `App/LanFileServer.exe`、安装/卸载脚本和说明。
- `LanFileServer-Dev.zip`：开发维护包，包含源码、测试、文档、脚本和打包脚本本身，不包含 exe、`bin/`、`obj/` 或 `publish/`。

## 代码规范

- C# 使用 `.editorconfig` 统一格式和基础代码风格。
- 公开服务、模型和工具类必须写 XML doc comment，也就是 C# 的 docstring；新增代码优先使用中文注释，方便后续中文维护者理解。
- PowerShell 脚本尽量使用 ASCII 输出，避免 Windows PowerShell 在非 UTF-8 环境下解析中文字符串出错。
- 不要提交 `.vs/`、`bin/`、`obj/`、`publish/`、`publish-check/`、`publish-output/`、`LanFileServer-Package/`、`LanFileServer-Package.zip`、`lanfileserver.config.json`。

## 维护建议

- 新增 API 时，在 `LanFileServerEndpoints.cs` 中保持认证逻辑清晰：管理接口必须检查 `auth.IsAdmin`，文件读写接口必须检查 `CanRead` / `CanWrite`。
- 目录权限统一由 `AccessPolicy.cs` 计算。管理员不受共享目录读写上限限制；客户端有效权限取“客户端总权限、共享目录全局权限、客户端逐目录授权”三者中最低的一层。不要在单个接口里重新发明权限判断。
- `AuthorizedClient.RestrictToAssignedRoots=false` 是旧客户端兼容模式，表示可看到全部共享目录；设为 `true` 后只能访问 `RootPermissions` 明确列出的目录。删除共享目录时必须同步清理客户端授权。
- 同一个物理路径只能对应一个 `SharedRoot`。再次添加会更新原记录；启动配置迁移会合并历史重复项，并重映射临时分享和客户端目录授权中的旧 rootId。
- 涉及真实文件路径时必须经过 `SafePath`，不要直接拼接用户传入路径。
- `SafePath` 同时拒绝共享路径链上的符号链接和 junction，目录列表也隐藏重解析点；不要为了兼容特殊目录而移除这层检查，否则可能通过共享目录内的链接跳出授权边界。
- 临时分享是操作者主动生成的一次性随机链接，只保留 token、过期时间和撤销作为主要边界；不要在创建阶段阻止系统路径或暂时不可见的路径。
- 临时分享页提供两种多文件方式：`全部打包 ZIP` 会在服务端压缩并按一次下载计数；`直接下载所选` 会为每个勾选项目建立独立下载，每个项目各消耗一次下载次数。浏览器可能要求用户允许同一站点自动下载多个文件。
- 敏感二维码不作为长期凭据：配对二维码只能被一个客户端请求占用，批准或拒绝后失效；临时分享二维码受有效期、最大下载次数和手动撤销共同限制。
- 局域网模式的临时分享可继续走 HTTP；公网直连和反向代理模式统一使用公共 HTTPS，绝不能把随机 URL 当作传输加密。
- 公网直连必须使用匹配域名且至少还有 7 天有效期的 PFX；PFX 密码只保存 DPAPI 密文。反向代理模式只信任回环代理，并强制管理面仅本机。
- 管理员 token 也不再以明文写入 JSON：配置只保存 DPAPI 密文和 SHA-256 hash，浏览器通过 URL fragment 接收后只放在当前标签页的 `sessionStorage`。
- `DeploymentSecurity` 是公网零信任执行层。不要绕过它单独新增公网监听；新增高成本接口还要挂接配对、管理或传输限流策略。
- 客户端 token 默认 180 天到期。旧配置会迁移出宽限期；管理员可以延期，过期或撤销后所有 API 都必须返回 `401`。
- 配对码在局域网是短数字码，在公网模式是高熵随机值；批准后的明文 token 最多在内存中保留 5 分钟。
- 公网模式配置采用事务保存，验证失败不得改变运行中的旧配置。配置每次原子写入前还会保存 `.bak` 备份。
- 客户端实时同步优先接入 `GET /api/events`。该接口使用 SSE，要求客户端 bearer token，事件只提示“哪里变了”，客户端仍通过原 API 刷新真实数据。目录和客户端事件会按当前客户端授权过滤，不得恢复为全量广播。
- 配对前客户端没有 token，因此配对阶段使用 `GET /api/pair/events?requestId=...` 监听 `pair.status`，收到批准后再调用 `/api/pair/status` 取 token。
- 当前事件类型包括 `device.updated`、`network-security.changed`、`roots.changed`、`files.changed`、`pair.requested`、`pair.status`、`clients.changed`、`temp-shares.changed`。
- 移动端预览可使用 `GET /api/preview/text` 获取文本摘要、`GET /api/thumbnail` 获取图片缩略图、`GET /api/stream` 做音视频或 PDF 的 range 流式读取。
- `GET /api/files` 返回的每个项目都包含共享根目录的有效 `permission`，移动端应据此隐藏或禁用上传、删除和重命名入口。
- 移动端写操作使用 `POST /api/upload`、`POST /api/files/delete` 和 `POST /api/files/rename`；三者都要求客户端与共享根目录同时具有写权限，且禁止删除或重命名共享根目录本身。无效或撤销的 token 返回 `401`，已认证但权限不足返回 `403`。
- 新增 Windows 注册表或服务逻辑时，必须同步检查安装和卸载路径。
- 改动安装脚本后先运行 `LanFileServer.Check.cmd`，避免再次出现脚本编码或语法错误。

更详细的接手指南见 `docs/BEGINNER_MAINTENANCE_GUIDE.md`。
公网部署步骤见 `docs/PUBLIC_DEPLOYMENT.md`。
