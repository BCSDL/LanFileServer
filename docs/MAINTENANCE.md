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
- `WindowsIntegration.cs`：Windows 服务、开机自启动、右键菜单注册和卸载。
- `DiscoveryBroadcastService.cs`：局域网 UDP 设备广播。
- `Models.cs`：配置、授权、共享路径、临时分享和请求模型。
- `SecurityHelpers.cs`：token、id、配对码、hash 等安全辅助方法。
- `installer/`：安装、卸载、发布脚本。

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

## 代码规范

- C# 使用 `.editorconfig` 统一格式和基础代码风格。
- 公开服务、模型和工具类必须写 XML doc comment，也就是 C# 的 docstring。
- PowerShell 脚本尽量使用 ASCII 输出，避免 Windows PowerShell 在非 UTF-8 环境下解析中文字符串出错。
- 不要提交 `.vs/`、`bin/`、`obj/`、`publish/`、`publish-check/`、`publish-output/`、`LanFileServer-Package/`、`LanFileServer-Package.zip`、`lanfileserver.config.json`。

## 维护建议

- 新增 API 时，在 `LanFileServerEndpoints.cs` 中保持认证逻辑清晰：管理接口必须检查 `auth.IsAdmin`，文件读写接口必须检查 `CanRead` / `CanWrite`。
- 涉及真实文件路径时必须经过 `SafePath`，不要直接拼接用户传入路径。
- 临时分享是操作者主动生成的一次性随机链接，只保留 token、过期时间和撤销作为主要边界；不要在创建阶段阻止系统路径或暂时不可见的路径。
- 敏感二维码不作为长期凭据：配对二维码只能被一个客户端请求占用，批准或拒绝后失效；临时分享二维码受有效期、最大下载次数和手动撤销共同限制。
- 新增 Windows 注册表或服务逻辑时，必须同步检查安装和卸载路径。
- 改动安装脚本后先运行 `LanFileServer.Check.cmd`，避免再次出现脚本编码或语法错误。
