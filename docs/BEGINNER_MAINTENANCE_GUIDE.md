# LanFileServer 新人维护指南

这份文档写给第一次接手这个项目的人。目标不是展示技术名词，而是让维护者知道“这个项目是什么、怎么运行、怎么打包、移动端应该怎么接、以后正式证书应该接在哪里”。

## 1. 项目是什么

LanFileServer 是一个 Windows 局域网文件服务端。

它做几件事：

- 在 Windows 电脑上常驻运行一个后端服务。
- 在局域网里广播自己，让 Android/iOS 客户端能发现它。
- 管理共享文件夹。
- 让移动端通过二维码配对。
- 给普通客户生成临时分享二维码。
- 支持资源管理器右键菜单临时分享文件或文件夹。

这里的“服务器”不是一台额外的大服务器，而是运行在被访问 Windows 电脑上的本地服务。

## 2. 最重要的运行方式

开发时可以直接运行：

```powershell
dotnet run
```

安装给普通用户时，先打包，然后让用户以管理员身份运行：

```bat
LanFileServer.Setup.cmd
```

安装后会做这些事：

- 注册 Windows 服务。
- 设置开机自启动。
- 注册资源管理器右键菜单。
- 注册本地文件夹选择协议。
- 添加 Windows 防火墙入站规则。

卸载时运行：

```bat
LanFileServer.Uninstall.cmd
```

## 3. HTTP 和 HTTPS 怎么设计

当前项目同时保留 HTTP 和 HTTPS。

### HTTP 用途

HTTP 主要用于：

- 管理页面。
- 临时分享二维码。
- 旧版移动端兼容。

临时分享二维码继续使用 HTTP，是因为普通客户扫码下载时通常不会安装证书。自签名 HTTPS 在浏览器里会有安全警告，反而会让普通用户困惑。

### 自签名 HTTPS 用途

自签名 HTTPS 主要用于：

- Android/iOS App 首次配对。
- App 后续长期访问。
- bearer token、文件列表、下载等 App 内请求。

服务端默认会启用 HTTPS，端口是：

```text
5443
```

证书会自动生成并保存到配置目录下：

```text
%ProgramData%\LanFileServer\Config\certificates\lanfileserver-selfsigned.pfx
```

移动端不能直接“信任”这个证书。正确做法是：

1. 服务端配对二维码中包含证书 SHA-256 指纹。
2. App 扫码后保存这个指纹。
3. App 访问 HTTPS 时允许这张自签名证书，但必须校验证书指纹等于保存的指纹。
4. 如果指纹变化，App 应该提示用户“服务器证书变化，请重新确认或重新配对”。

### 正式证书预留

以后正式商用时，可能会有域名和正式证书，例如：

```text
https://files.example.com
```

当前项目已经预留：

- `NetworkSecurityConfig.HttpsMode`
- `NetworkSecurityConfig.PfxPath`
- `NetworkSecurityConfig.PfxPassword`
- `NetworkSecurityConfig.PublicHttpsBaseUrl`
- `NetworkSecurityConfig.PublicHttpBaseUrl`
- `NetworkSecurityConfig.Endpoints`
- `/api/admin/network-security`

后续维护者可以继续做：

- 管理页面上传 PFX。
- 管理页面选择证书模式。
- 反向代理域名映射。
- 不同接口绑定不同域名。
- 关闭 HTTP，只保留正式 HTTPS。

## 4. 移动端应该怎么接

### 发现设备

客户端可以通过 UDP 广播发现服务端，也可以手动输入地址。

服务端 `/api/device` 会返回：

- 旧字段：`host`、`port`
- HTTP 信息：`http`
- HTTPS 信息：`https`
- App 推荐地址：`preferredAppBaseUrl`
- 临时分享推荐地址：`tempShareBaseUrl`
- 证书指纹：`certificateFingerprint`

旧移动端可以继续使用 `host + port`。

新移动端应该优先使用：

```text
preferredAppBaseUrl
```

如果 HTTPS 可用，它会是：

```text
https://局域网IP:5443
```

### 配对二维码

管理页面生成配对二维码后，二维码 payload 里也会包含：

- `pairCode`
- `preferredAppBaseUrl`
- `certificateFingerprint`
- `https`
- `http`

移动端推荐流程：

1. 扫二维码。
2. 读取 `preferredAppBaseUrl`。
3. 读取 `certificateFingerprint`。
4. 用 HTTPS 发起 `/api/pair/request`。
5. 通过 `/api/pair/events?requestId=...` 或 `/api/pair/status` 等待批准。
6. 批准后拿 token。
7. 保存 token、服务器信息和证书指纹。

### 后续访问

后续 App 请求应该带：

```text
Authorization: Bearer <token>
```

主要接口：

- `GET /api/files`
- `GET /api/download`
- `GET /api/view`
- `POST /api/upload`
- `POST /api/files/delete`
- `POST /api/files/rename`
- `POST /api/download-zip`
- `GET /api/events`
- `GET /api/preview/text`
- `GET /api/thumbnail`
- `GET /api/stream`

`/api/events` 是 SSE 实时事件流。它只告诉客户端“哪里变了”，不直接返回完整文件列表。客户端收到事件后，再调用 `/api/files` 刷新。

### 客户端和目录权限

本机管理页面使用管理员 token，始终可以管理所有已配置目录中的文件。配对客户端的权限分三层：

1. 客户端总权限：控制该客户端最高是只读还是读写。
2. 共享目录全局权限：控制这个目录对客户端最高是只读还是读写。
3. 客户端逐目录权限：启用“仅指定目录”后，决定该客户端能看到哪些目录，以及每个目录最高是只读还是读写。

最终权限取三层中限制最严格的一层。例如客户端总权限为读写，但目录全局权限是只读，客户端仍然只能读取。没有出现在逐目录授权列表中的目录会从根目录列表隐藏，直接请求也会返回 `403`。

旧客户端升级后默认仍可看到全部共享目录。管理员在管理页面点击客户端的“目录权限”，保存一次后即可切换为仅指定目录模式。

## 5. 打包方法

双击：

```bat
LanFileServer.Package.cmd
```

它会生成两个包：

```text
LanFileServer-Install.zip
LanFileServer-Dev.zip
```

安装包给普通用户：

- 包含 `App/LanFileServer.exe`
- 包含安装脚本
- 包含卸载脚本
- 包含 README

开发包给维护者：

- 包含源码
- 包含测试
- 包含文档
- 包含安装脚本
- 包含打包脚本本身
- 不包含 exe
- 不包含 `bin/`
- 不包含 `obj/`
- 不包含 `publish/`

## 6. 每次改完怎么检查

运行：

```bat
LanFileServer.Check.cmd
```

它会检查：

- restore
- 格式
- Release 构建
- 单元测试
- PowerShell 脚本语法
- self-contained 发布冒烟测试

如果这个脚本失败，不要打包给别人用。

## 7. 常见问题

### 手机能发现设备但连不上

先检查 Windows 防火墙。安装脚本会添加 HTTP、HTTPS 和 UDP 发现规则。

如果手动改过端口，需要重新运行：

```bat
LanFileServer.Setup.cmd
```

或者重启服务并重新添加防火墙规则。

### HTTPS 证书被手机认为不可信

这是自签名证书的正常现象。浏览器不会默认信任它。

App 不应该要求系统信任这个证书，而应该做证书指纹固定。

### 临时分享为什么不用自签名 HTTPS

因为普通客户扫码下载时不会安装证书。自签名 HTTPS 会让浏览器弹警告。当前策略是：

- 临时分享：HTTP + 随机 key + 过期 + 下载次数限制。
- App 长期访问：自签名 HTTPS + 证书指纹固定。

### 正式商用怎么办

正式商用建议使用域名和正式证书。当前代码已经预留 PFX 和公开域名字段，但管理页面上传证书、域名验证、反向代理映射还需要后续开发。

## 8. 不要轻易改的地方

- `FileAccessHelpers.SafePath`：防止路径穿越。
- `SharedRootSafety`：防止共享磁盘根目录或系统目录。
- `ServerStore.Authenticate`：token 校验入口。
- `WindowsIntegration`：安装、卸载、服务、防火墙、右键菜单。
- `CertificateHelpers`：证书生成和指纹计算。

改这些地方后必须跑完整检查。
