# 兼容播放（2.0.0）

## 安装

1. 先升级服务端，再更新手机。只有直接播放失败或选择兼容、指定清晰度时才需要工具。安装包不内置第三方二进制，缺少工具不影响原片或下载。
2. 使用可信来源发布并校验过的 FFmpeg 和 FFprobe。两者须为同一版本，含 MPEG-TS、AAC、libx264。Windows 建议使用独立静态版。不要把服务指向下载目录、共享目录或其他普通用户能写入的位置。
3. Windows 管理员把两个程序放在 **C:\Program Files\LanFileServer\Media**，文件名为 ffmpeg.exe 和 ffprobe.exe。也可在普通局域网标准版更新时给 installer\Update-LanFileServer.ps1 传入 -MediaDir、-EncoderHash、-ProbeHash（两个 SHA256），它只安装缺失的工具目录，不覆盖不同的工具。更新前关闭桌面管理器并断开手机。
4. Linux 默认 /usr/bin；macOS、容器或其他位置用服务环境变量 LANFILESERVER_MEDIA_DIR 指向管理员管理的绝对目录，重启进程。容器需自行构建含工具的镜像。不要从浏览器配置可执行路径。
5. 管理页打开「兼容播放」，检查“已就绪”。自动模式尝试 NVIDIA，失败回退 CPU。Intel、AMD 可手选，依赖驱动和服务账户访问权限；部分机器只能软编。改设置并保存会结束所有兼容会话。

## 使用和排错

- 自动先直播放，解码不兼容才请求转换。原片模式只直播放。兼容模式强制转换；可选 1080p、720p 或 480p（上限，不放大小视频）。仅转换预览，不改源文件。倍速由原生播放器控制。
- 失败时先看同一文件能否下载，再检查服务端工具、读取权限和任务状态。授权错误或证书错误不能通过转码解决。长时间暂停后若会话失效，请重试。原片能播放就不占编码资源。
- 服务端只接收固定扩展名的本地单文件、时长不超过 24 小时，默认音轨为第一条。暂不烧录字幕、处理 DRM 或保证全部编码。大码率、异常时间戳、无时长或损坏文件可能需要直接下载。
- 同时最多运行一个转换进程，8 个会话（每个配对最多 3 个），每个会话缓存最近 3 段且总计不超过 32 MiB；无磁盘媒体缓存。空闲 3 分钟后回收，扫描间隔 15 秒。管理员按停止会中断当前进程，已缓冲在播放器中的数据无法收回。

## 接口与回归

POST /api/media/start 使用与 /api/stream 相同的 rootId 和 path，另可传 height、force、audio（从 0 起）。返回 id、mode、height 和 duration。通过 GET /api/media/{id}/index.m3u8 和同目录数字 .ts 读取；退出 DELETE /api/media/{id}。每个请求使用原配对 HTTPS Bearer，不在 URL 中传密钥。会话只对发起人有效，临时取件链接无此权限。iOS 的随机本机回环入口只在播放期间提供本次会话的清单和分段。

设置 LANFILESERVER_MEDIA_DIR 和 LFS_REQUIRE_MEDIA=1，然后运行 dotnet test LanFileServer.Tests/LanFileServer.Tests.csproj -c Release。Linux/macOS 加 -p:PortableServer=true。Media_HttpsSeekStopRevocationAndVersion 使用合成画面验证跳转、版本变化、撤销和停止。仅在连接了授权测试机并安装配套独立测试组件时设置 LFS_MEDIA_ANDROID=1；该项临时使用 adb reverse tcp:19847，结束后自动撤回。
