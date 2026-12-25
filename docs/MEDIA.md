# 兼容播放（2.2.0）

## 安装

1. 先升级服务端，再更新手机。查看轨道、切换音轨、烧录字幕和兼容播放需要工具。安装包不内置第三方二进制，缺少工具不影响原片或下载。
2. 使用可信来源发布并校验过的 FFmpeg 和 FFprobe。两者须为同一版本，含 MPEG-TS、AAC、libx264。Windows 建议使用独立静态版。不要把服务指向下载目录、共享目录或其他普通用户能写入的位置。
3. Windows 管理员把两个程序放在 **C:\Program Files\LanFileServer\Media**，文件名为 ffmpeg.exe 和 ffprobe.exe。也可在普通局域网标准版更新时给 installer\Update-LanFileServer.ps1 传入 -MediaDir、-EncoderHash、-ProbeHash（两个 SHA256），它只安装缺失的工具目录，不覆盖不同的工具。更新前关闭桌面管理器并断开手机。
4. Linux 默认 /usr/bin；macOS、容器或其他位置用服务环境变量 LANFILESERVER_MEDIA_DIR 指向管理员管理的绝对目录，重启进程。容器需自行构建含工具的镜像。不要从浏览器配置可执行路径。
5. 管理页打开「兼容播放」，检查“已就绪”。自动模式尝试 NVIDIA，失败回退 CPU。Intel、AMD 可手选，依赖驱动和服务账户访问权限；部分机器只能软编。改设置并保存会结束所有兼容会话。

## 使用和排错

- 自动先直播放，解码不兼容才请求转换。原片模式只直播放。兼容模式强制转换；可选 1080p、720p 或 480p（上限，不放大小视频）。仅转换预览，不改源文件。倍速由原生播放器控制。
- 失败时先看同一文件能否下载，再检查服务端工具、读取权限和任务状态。授权错误或证书错误不能通过转码解决。长时间暂停后若会话失效，请重试。原片能播放就不占编码资源。
- 服务端只接收固定扩展名的本地媒体，时长不超过 24 小时，优先默认音轨，没有标记时用第一条。不处理 DRM。大码率、异常时间戳、无时长或损坏文件可能需要直接下载。
- 同时最多运行一个转换进程，8 个会话（每个配对最多 3 个），每个会话缓存最近 3 段且总计不超过 32 MiB；无磁盘媒体缓存。空闲 3 分钟后回收，扫描间隔 15 秒。管理员按停止会中断当前进程，已缓冲在播放器中的数据无法收回。

## 音轨和烧录字幕

打开“自动”或“兼容”，在播放器上方选择音轨或字幕，等待重新缓冲。音轨切换时如视频可复用，会尽量避免重新编码画面。字幕只烧入预览分段，不会写回视频。管理页“兼容播放”可查看本次会话的音轨编号（从 1 起）与字幕。原片模式不应用服务端选轨。

- 选择字幕后，点「同步」调整到提前或延后最多 30 秒。拖动粗调，点按钮以 0.1 秒微调，点「应用」只重新缓冲一次。字幕提前出现时选择延后，晚出现时选择提前。「归零」后再点「应用」恢复原时间。切换字幕轨会清除本次偏移。
- 内嵌图形支持蓝光 PGS、DVD/VobSub、DVB。按原画布比例叠加后再缩放，向前读取最多 60 秒字幕来还原跳转位置，超长静态字幕或时间戳异常的文件可能需要从前面开始播放。暂不读取外挂 SUP、IDX/SUB 或进行 OCR。FFmpeg 需要对应解码器和 overlay 滤镜。
- 内嵌文本支持 SubRip、ASS、SSA、mov_text、text、WebVTT。不会安装视频附带字体。请确认 FFmpeg 的 `ffmpeg -filters` 列表包含 `ass`，系统有对应语言字体；Linux 容器显示中文可安装 fonts-noto-cjk。
- 外挂用 UTF-8，和视频放在同一目录。例如「旅行.mkv」可搭配「旅行.srt」「旅行.zh-CN.ass」「旅行.en.vtt」「旅行.ssa」。后缀仅用字母、数字、点、连字符、下划线。扫描前 10000 个文件，音轨、字幕各最多 32 条；单个外挂及转换后的 ASS 各限 4 MiB。内嵌轨需先提取，超时可改用外挂。
- 服务端把所选字幕暂存在会话内存，按段渲染时在配置目录创建随机子目录，渲染结束删除临时 ASS。异常断电后应在停止服务时检查残留的 captions- 目录。字幕变动后请重新打开文件。

## 硬件加速

「自动加速」和「NVIDIA」在 8 位 yuv420p 的 H.264、HEVC、VP9、AV1 视频需要降低高度时，优先用 NVDEC 解码、CUDA 缩放、NVENC 编码。无字幕时避免下载原始画面到 CPU。文本字幕只取回缩小后的画面交给 libass。图形字幕用 CPU 合成后可用硬件编码。转封装不需要显卡。

管理页显示实际路径。「NVDEC + CUDA + NVENC」为三阶段硬件加速，h264_nvenc 为仅硬件编码，libx264 为软件回退。硬件初始化可能增加首段等待时间。快速路径失败后，本次会话后续分段沿用成功的回退路径。可在管理页选择 CPU、Intel QSV 或 AMD AMF。只有本机驱动、服务账户权限和 FFmpeg 功能同时满足时才能硬编。

## 接口与回归

2.2 的轨道列表返回 subtitleOffsetLimitMs（30000）。有字幕时可在启动请求传整数 subtitleOffsetMs，正数延后，负数提前，默认 0。服务端回显实际偏移；超出范围、未选字幕却设置非零偏移返回 400。旧服务器缺少上限时不展示调节入口。原有接口、选轨 ID 和配对方式不变。

Media_BitmapSeekAndClear 验证 PGS、DVD、DVB 直接跳转后叠加和消失；Media_TracksAudioAndCaptionTiming 验证提前、延后和边界。已安装 NVIDIA 驱动的机器可额外设置 LFS_MEDIA_NVIDIA=1，运行 Media_NvidiaPipeline，验证实际硬件路径、画面尺寸与字幕像素。USB 联调只在单独授权的测试设备上进行。

GET /api/media/tracks?rootId=...&path=... 返回 revision 和 audio、subtitles 两个数组（每项有 id、label）。只使用列表返回的编号。POST /api/media/start 选择轨道时附带 revision、audio（数字）或 subtitle（字符串），例如 audio=1、subtitle=s0；不传字幕表示关闭。响应回显实际 audio 和 subtitle。文件版本变化返回 409，请重新查询；无效选轨返回 400；工具不可用返回 503。2.0 的纯音轨参数仍兼容。

POST /api/media/start 使用与 /api/stream 相同的 rootId 和 path，另可传 height、force、audio（从 0 起；无音轨的响应返回 -1）。返回 id、mode、height 和 duration。通过 GET /api/media/{id}/index.m3u8 和同目录数字 .ts 读取；退出 DELETE /api/media/{id}。每个请求使用原配对 HTTPS Bearer，不在 URL 中传密钥。会话只对发起人有效，临时取件链接无此权限。iOS 的随机本机回环入口只在播放期间提供本次会话的清单和分段。

设置 LANFILESERVER_MEDIA_DIR 和 LFS_REQUIRE_MEDIA=1，然后运行 dotnet test LanFileServer.Tests/LanFileServer.Tests.csproj -c Release。Linux/macOS 加 -p:PortableServer=true。Media_HttpsSeekStopRevocationAndVersion 使用合成画面验证跳转、版本变化、撤销和停止。仅在连接了授权测试机并安装配套独立测试组件时设置 LFS_MEDIA_ANDROID=1；该项临时使用 adb reverse tcp:19847，结束后自动撤回。
