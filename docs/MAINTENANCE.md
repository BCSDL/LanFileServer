# LanFileServer 维护说明

## 配对传输核对与恢复（2.3.0）

已有能力：Android 有持久队列、Range/If-Range 续传、分块上传和整文件校验；服务端已有客户端与目录权限交集、传输 ID、任务历史和暂存文件。2.3 沿用这些机制，不另建队列或任务库。Windows 和无桌面服务端共用同一套接口。

1. 在管理页确认手机已获授权。配对 HTTPS 的 `/api/device` 返回 `capabilities.downloadVerification=true`。普通文件的 GET、HEAD 和范围响应通过 `X-LFS-Verify: sha256` 声明需要校验。旧版没有这个头时按原协议处理，不能当作已经校验。
2. 客户端收完文件后读取完整暂存副本，向同一配对地址发送 `POST /api/download/verify?rootId=...&path=...`。使用相同身份，`If-Match` 原样携带带引号的 ETag，`X-Content-SHA256` 为 64 位十六进制。不要把摘要和凭据写进 URL、日志或问题截图。只有 204 才能提交文件。
3. 401 重新配对；403 核对授权；404/412 刷新源目录；422 内容不符，废弃该暂存副本；429/503 稍后再试。Android 保留网络异常时的暂存文件，重试时重新核对版本。iOS 流式暂存，失败清理本项，队列重试跳过本批已保存的文件，不支持跨进程字节续传。
4. 核对管理页的传输编号与客户端结果。服务端发送完并不代表手机保存成功。校验写入 `download-verify` 审计事件，不再增加一条下载。服务端同时最多校验两个下载，等候 2 秒、单次读取限 5 分钟；无摘要缓存，源盘额外顺序读一次。慢盘超大文件可能超时，不可跳过失败的校验。
5. 普通 multipart 上传可在每个文件分段添加同名摘要头。暂存副本校验成功、目录和写权限仍有效时才替换该文件；旧客户端仍可不带摘要。按文件提交，不是整批回滚。Android 分块上传继续使用原有分块和完成校验。

边界：只保障参与协商的配对文件传输。浏览器临时取件、动态 ZIP、媒体预览及未接入新协议的客户端（含鸿蒙）不提供此整文件核对。复核授权不等于能够收回已经发出的数据。若代理转发配对接口，需保留上述自定义头、ETag 和条件请求。

回归：本机执行 `dotnet test LanFileServer.Tests/LanFileServer.Tests.csproj -c Release`；加 `-p:PortableServer=true` 复测无桌面版。真机联调只在授权的独立测试包上设置 `LFS_INTEGRITY_ANDROID=1` 并单独运行 `Transfer_AndroidLoopback`，使用合成数据和临时回环证书。默认测试不会连接手机。

## 临时热点取件

第二码只在本机服务确认热点接口地址后显示。对该接口上的 LanFileServer 请求，仅允许本次分享的路径；仍要验证分享密钥、次数、有效期和项目范围。这个限制不等于操作系统防火墙，不能限制其他 Windows 服务。Windows 桌面构建目标为 Windows 10 2004（19041）或更新版本，无桌面版保持 net10.0。

1. 同时选好这位客户的文件，右键临时分享。同一可互访网络直接扫取件码；仅需浏览器。选目录表示允许取走该目录下载时的内容，并非拍摄不可变快照。客户数据应按人分目录；给个人发报告时优先直接选文件。
2. 客户未加入公司网络时，在 Windows 小窗点击「开启临时热点」。这是本地 Wi-Fi Direct 接入点，不是 Windows 互联网连接共享，不改系统热点密码。仅适用于有可用 Wi-Fi Direct 驱动、局域网部署且启用 HTTP 的 Windows 桌面。每次生成独立、随机的 SSID 和口令。程序不检测未连接客户、不切换驱动、不强停其他热点。网卡被接管时不要试开；改用可互访的访客网络或独立取件设备。不要为了临时分享关闭防火墙。
3. 客户用系统相机或 Wi-Fi 设置扫第一码，确认加入；若提示“无法访问互联网”，保持连接。Windows 得到该连接的真实本机 IPv4 后才显示第二码。再次扫码或手动打开该网址，不依赖微信内置浏览器，不自动执行脚本。拿到口令并不等于拿到带随机密钥的下载链接。HTTP 不是端到端加密，敏感资料应使用受信网络与受信 HTTPS。
4. 客户只取部分文件时可点「结束热点取件」；全部项目响应发送完成（不是手机已保存）、次数用尽且无在途请求、链接撤销、到期或关闭窗口时结束。手动结束会撤销原取件链接。选择新一批文件会得到新链接和热点凭据。不同客户不要共用同一个小窗。过期时硬性关闭热点，特别大的文件应使用足够长的有效期或配对传输。进程异常退出时热点对象随进程释放，原链接以服务端有效期为准。
5. 热点不转发互联网并不代表整台 Windows 主机被隔离：仍需检查主机在该接口上可达的 SMB、远程桌面和第三方服务。默认拒绝不必要的入站服务；不要把公司子网配置为管理页面受信任网络来解决热点连接问题。本应用不自动添加公网防火墙例外。现场首用请用另一台空闲测试机验证加入、地址、下载、结束后旧口令不可用；手机打开网页后并不会自动改变其 Wi-Fi。
6. 排查速度时记录手机显示的协商速率、频段、实际下载用时与字节数。160 Mbps 约 20 MB/s，不能直接等同于无线链路标称值。先对同一个本地大文件做直接下载；再对照 ZIP、小文件、限速设置和磁盘使用率。不要根据一次应用测试承诺千兆吞吐。

## 手机和电脑对账（2.0.0-preview.8）

1. 先更新服务端，再安装 Android 1.6.0。手机传输队列显示完整 UUID，电脑管理页的「传输监控」支持用其前几位搜索。即使同名，也不要按文件名合并任务。
2. 下载重试仍传同一个 `X-Transfer-Id`（规范 UUID），上传沿用 `/api/uploads/{id}`。HEAD 成功不计作下载。206 以实际 Content-Range 的起点和完整长度展示进度，200 则从零计算。ZIP 可重试，不能断点拼接。服务端按配对身份隔离编号，同编号不能改指另一个下载资源。
3. 在电脑展开「传输历史」，或在手机点击「查询电脑端记录」。电脑的“已发送”只代表服务端响应已发送，不能证明手机保存成功；另列的“手机报告”仅由原配对身份回报。手机与服务器的尝试次数各自计数：未连上服务器的尝试只会出现在手机上。
4. 对接：用现有配对 HTTPS 凭据 GET `/api/transfers/{kind}/{id}`，kind 为 download 或 chunk。返回 bytes、total、confirmed（已确认的上传偏移）、attempts、lastError、history、client；无凭据 401，未知编号或其他配对的任务 404。可 POST 到同一路径加 `/outcome`，例如 `{"state":"failed","attempt":2,"cause":"storage"}`。仅接受预定义状态和原因，不接受自由文本、文件路径或任意字节计数。旧版本客户端和匿名临时分享不会回报手机状态。
5. 数据文件是配置目录里的 `transfer-history.db`。常规进度每约 15 秒设置一次检查点；开始、等待、失败、完成等事件及时保存。保留约 500 条任务摘要、每条最多 12 个关键事件，活跃传输优先保留。异常断电后显示最近检查点，而非保证每一字节都已发送。升级前的无编号下载记录无法可靠补配；清理手机队列不会删除电脑端记录。不建议把数据库放进开发包。

## HTTPS 配对与 HTTP 分享（2.0.0-preview.7）

Android 1.5.0 扫设备配对码，经 HTTPS 提交与审批。使用自签名证书时用设备屏幕上的二维码取得指纹；正式域名可以直接输入 HTTPS 地址。旧的 HTTP 配对不会自动切换端口或发送旧令牌，请在手机重新扫码。只启用 HTTP 的部署仍能做临时分享，但不能用于长期配对。排查 426 时先检查服务端是否启用 HTTPS、端口是否可达、证书是否正确；不能以关闭校验代替。

局域网临时分享使用单独的 /share 链接和有效期、次数限制，不使用客户端令牌。HTTP 不加密文件内容，私密报告应选受信网络或 HTTPS 分享。公网已有的 HTTPS 强制策略保持不变。只有标准的本机回环管理界面可以继续用管理员凭据访问 HTTP；反向代理应终止 TLS 并配置正确的可信代理地址与转发协议，不应将后端端口直接暴露到公网。

## 读懂传输监控（2.0.0-preview.6）

打开管理页的“传输任务”，输入文件名或客户端名称可缩小列表。右侧上传、下载速率是所有活动任务的合计，不随筛选条件变化。连续 4 秒没有进展时不再显示旧的速度；这不是连接超时。

“接收分块”表示请求仍在处理。进度条包括当前块已读入的字节；“已确认可续传”只计通过校验并成功落盘、保存了会话元数据的字节。网络中断或校验失败后，进度回到最后一个确认点是正常的。两次分块请求相隔超过 15 秒才显示“等待续传”；最后整文件校验单列为“校验中”。管理接口仍为 `GET /api/admin/transfers`，分块活动新增可空字段 `confirmed` 和状态 `receiving`，其他传输不提供确认偏移。任务监控不是永久审计记录。

## 目录上传与磁盘容量（2.0.0-preview.5）

- 安卓 1.3.0 选中整个文件夹时会保留顶层文件夹。文件独立排队；每个文件先确认父目录，空目录单独入队。同名目录合并，分块上传从不覆盖同名文件。整批不是一次事务，取消或失败不会撤回已经发布的项目。
- 新能力字段为 `capabilities.directoryUploads`。接口 `POST /api/files/directories` 使用配对 Bearer，JSON 传入 rootId、path（已存在的共享目录内位置）和 relativePath（不带开头斜线的目录链）。成功返回 204，重复请求不报错。最多 64 层，不接受空段、绝对路径、上级目录、符号链接或保留的暂存名。只读、撤销或未分配目录不可创建。目录变化会发出原有文件列表刷新事件。
- 管理页“共享目录磁盘容量”每 30 秒刷新，可手动刷新。只允许管理员调用 `GET /api/admin/storage`。每行是共享目录所处文件系统的总量和服务身份可用字节，不是这个文件夹本身大小；同盘多行不能相加。剩余空间不超过 10% 提醒，但仅当空间放不下本次上传剩余数据或分块时返回 507。腾出空间后在 App 点重试。预检不预留空间；并发写入仍可能遇到磁盘 I/O 错误。断开的设备或不支持容量查询的存储显示“容量不可用”。
- 传输队列的并发和带宽设置属于每台安卓手机；不会限速其他客户端或浏览器，也不会修改服务器现有公网访问、权限或并发保护规则。不同客户端同时上传到同名目标最多一方能发布。旧客户端可继续使用原有接口。

## 分块上传与监控（2.0.0-preview.4）

### 操作与排查

1. 先升级服务端，确认 `GET /api/device` 的 `capabilities.resumableUploads` 为 true。为客户端授权具体目录的读写权限，再使用 Android 1.2.0 在此目录选择文件上传。旧版客户端的表单上传仍然可用，行为不变。
2. 管理页的“传输任务”位于访问日志上方。每 3 秒刷新，切到隐藏标签时停止轮询。每页 6 项，可筛选方向、状态、文件名和客户端。仅管理员可读取 `GET /api/admin/transfers`，返回不含令牌、分享链接及物理路径。监控记录主要保存在内存，通常保留最近 100 项，活跃任务较多时优先保留未完成任务。长期记录查访问日志。
3. 速度按最近采样估算。分块任务超过 15 秒无更新显示“等待续传”，不代表已经取消。下载按单次 HTTP 响应计量，Range 请求只显示该段大小，ZIP 完成前可能没有总长度。已完成表示服务端写完响应，不表示手机已经保存。预览和 HEAD 不作为下载任务。
4. 每个上传使用约一份文件大小的服务端空间。未完成文件位于目标目录，格式为 `.lfs-随机GUID.part`，不通过文件列表、分享或下载接口暴露。会话元数据存放于配置目录的 uploads 子目录。请勿在任务进行时移动目录或清除暂存文件；迁移时停服并同时保留共享目录及配置。设备断网或取消而未能通知服务端时，服务启动和每 15 分钟会检查一次未活动超过 24 小时的会话并尝试清理。清理不删除已发布文件。
5. 401 检查配对是否有效；403 检查客户端及目录写权限；404 检查接口版本、目录和任务；409 检查同名冲突或偏移；413 检查最大上传字节数；422 校验不符，取消后检查源文件并重选；429 等待其他任务或限流窗口结束。分块上传不允许覆盖同名文件。大文件校验需预留磁盘读取时间，代理应允许 PUT、POST、DELETE、授权和下面的自定义头，单次请求体上限不小于 4 MiB，并设置足够的读取超时。

### 移动端协议

所有请求均携带配对的 Bearer 凭据。使用新的随机 UUID 标识每个任务，不要使用文件名当 ID。除取消外，成功响应含 `offset`（下一字节位置）、`chunkBytes` 和 `done`。版本升级不影响既有下载协议。

1. `POST /api/uploads/{id}`，JSON 字段为 `rootId`、`path`（已有目录的虚拟路径）、`name`（单一文件名）、`size`（总字节）。重复相同请求查询已确认的偏移，服务重启或响应丢失后先调用此接口。每个身份最多 16 个未完成任务，整个服务最多 128 个未完成任务。
2. `PUT /api/uploads/{id}`，发送原始二进制，提供 Content-Length、Upload-Offset 和 X-Content-SHA256（该块的十六进制 SHA-256）。每次必须正好 4 MiB，末块除外。顺序提交，按服务端回执前进；同一任务不能并行上传。零字节文件跳过此步。
3. `POST /api/uploads/{id}/complete`，X-Content-SHA256 改为源文件的完整 SHA-256。校验完整长度和摘要、复查授权后原子改名，再发布文件变动事件。重复提交完成请求不会再次覆盖文件。
4. `DELETE /api/uploads/{id}` 只允许原身份清理尚未提交的任务。服务端已经完成的文件需要通过正常文件管理操作删除。

## 安卓断点续传

1. 在已配对的 Android 1.1.0 上下载一个大文件，在通知中暂停，进入“下载队列”继续。后台任务重新读取配对信息，先对同一路径发 HEAD 确认权限和文件版本，再用 GET 携带 Range、If-Range 取得剩余内容。代理需要原样转发这些请求和 ETag、Content-Length、Content-Range；不要压缩或转换下载内容。
2. 版本一致应返回 206；版本不符应返回完整 200，客户端会截断旧片段。416 只回退一次。HEAD 不支持的旧服务器可以通过 GET 校验。版本由大小和最后写入时间确定，不是内容哈希；不要用新内容替换文件后刻意保留相同的大小和时间戳。
3. 401 需要检查配对，403 需要检查目录授权，404 需要确认文件是否已移动。不要通过关闭证书校验解决连接错误。动态 ZIP 与浏览器临时分享不使用该续传协议。

## 局域网就地升级

1. 只使用自己构建或已核实来源的安装包。完整解压，确认根目录有 `App`、`installer`、`LanFileServer.Update.cmd`。源码目录下运行该命令会先发布本地源码，安装包不需要 SDK。
2. 适用于默认路径、服务正在运行、局域网 HTTP 和自签名 HTTPS 均已启用且不更改网络配置的安装。首次安装、早期没有部署模式字段的旧版、反向代理、公网、仅 HTTPS、自定义配置目录请先停服备份，再走原有 Setup 或人工部署。
3. 停止传输，断开客户端并关闭管理器、分享窗口和管理页。升级前检查非回环连接只是一刻的快照，不能保证没有新连接。双击 Update 并确认管理员提示。程序相同时不重启；不同则先停服，按文件哈希校验备份，再替换 EXE、PDB、XML。保留 appsettings、服务、菜单、证书和防火墙设置。
4. 核验服务报告的设备 ID、自签名指纹、续传能力、共享目录、客户端和日志迁移状态。失败时尝试还原升级前程序、配置、数据库及证书。若升级中断或自动恢复失败，停止服务，在管理员权限下检查 `%ProgramData%\LanFileServer-Recovery-日期时间-随机码` 中的 App、Config，确认完整后整套恢复，避免混入新库，再启动服务。Next 是升级包，failed-* 是失败现场，均不是原备份。备份含敏感数据，不要上传；验证无误后按自己的保留周期清理。
5. 验证管理页、日志、Android 配对后的浏览和下载。原始 JSON 中 AccessLogs 为空是迁移后的正常现象。备份时停服复制整个 Config，包含 `lanfileserver.audit.db`、可能的 SQLite 日志文件、JSON 和 certificates。只还原 JSON 会丢失或混入其他时间点的日志。数据库不是加密文件，应限制配置目录访问。

### 日志和续传契约

Windows 发布后执行 `LanFileServer.exe --check-storage`，应打印 `SQLite storage OK` 并正常退出。该自检仅创建临时库，不启动网络监听，不操作现有服务。

- SQLite 事务导入旧记录，成功后清空旧 JSON 的 AccessLogs，保留最近 2000 条。查询接口和筛选字段不变。日志写入不再重写配置；客户端最后在线时间仍最多每分钟更新一次。出错时保留原文件，检查磁盘空间和权限，勿直接删除数据库。
- 已授权的 `/api/download`、`/api/view`、`/api/stream` 返回带引号的 ETag，与列表 etag 对应。客户端续传时携带 Range 和上次响应的 If-Range 验证值，只有 206 且 Content-Range 起点一致才追加；200 必须从头写，416 重新读取元数据。该标识使用大小和 UTC 修改时间，不能替代内容哈希。临时链接不承诺断线重试免扣次数。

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
