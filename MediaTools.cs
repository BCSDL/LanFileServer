using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LanFileServer;

internal sealed record MediaPlan(string Mode, int Height, int Audio, double[] Points, string Codec)
{
    internal MediaTrack? Subtitle { get; init; }
    internal byte[]? Captions { get; init; }
    internal int SubtitleOffsetMs { get; init; }
    internal int SourceWidth { get; init; }
    internal int SourceHeight { get; init; }
    internal bool CudaCandidate { get; init; }

    internal string Playlist()
    {
        var max = Points.Zip(Points.Skip(1), (a, b) => b - a).Max();
        var text = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-PLAYLIST-TYPE:VOD\n");
        text.Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{Math.Ceiling(max)}\n");
        for (int i = 0; i < Points.Length - 1; i++)
        {
            if (i > 0)
            {
                text.Append("#EXT-X-DISCONTINUITY\n");
            }
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{Points[i + 1] - Points[i]:F6},\n{i}.ts\n");
        }
        return text.Append("#EXT-X-ENDLIST\n").ToString();
    }
}

/// <summary>使用固定的本机工具和参数，只读取一个已授权媒体。输出有大小、时间和并发上限。</summary>
internal static class MediaTools
{
    private static string DirectoryName =>
        Environment.GetEnvironmentVariable("LANFILESERVER_MEDIA_DIR") ??
        (OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LanFileServer", "Media")
            : "/usr/bin");

    internal static string Tool(string name) => Path.Combine(DirectoryName, OperatingSystem.IsWindows() ? name + ".exe" : name);
    internal static bool Available => Path.IsPathFullyQualified(DirectoryName) && File.Exists(Tool("ffprobe")) && File.Exists(Tool("ffmpeg"));
    internal static bool Accepts(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".mp4" or ".m4v" or ".mov" or ".qt" or ".webm" or ".mkv" or ".avi" or ".3gp" or ".3gpp" or ".3g2" or
        ".mpg" or ".mpeg" or ".m2ts" or ".mts" or ".flv" or ".wmv" or ".ogv" or ".mp3" or ".m4a" or ".m4b" or
        ".aac" or ".wav" or ".wave" or ".flac" or ".ogg" or ".oga" or ".opus" or ".aif" or ".aiff" or ".aifc" or
        ".caf" or ".amr" or ".ac3" or ".eac3" or ".mka" or ".weba" or ".wma" or ".ape";

    private static readonly string[] InputOptions = ["-protocol_whitelist", "file", "-format_whitelist",
        "mov,mp4,m4a,3gp,3g2,mj2,matroska,webm,avi,mpeg,mpegvideo,mpegts,flv,asf,ogg,mp3,aac,wav,flac,aiff,caf,amr,ac3,eac3,ape",
        "-threads", "2"];

    private static async Task<byte[]> Run(string tool, IEnumerable<string> args, int maxBytes, int seconds,
        CancellationToken cancel, string? workingDirectory = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = timeout.Token;
        var info = new ProcessStartInfo(Tool(tool))
        {
            WorkingDirectory = workingDirectory ?? DirectoryName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true
        };
        info.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "LANG", "LD_LIBRARY_PATH" })
        {
            if (Environment.GetEnvironmentVariable(key) is string value)
            {
                info.Environment[key] = value;
            }
        }
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(info) ?? throw new IOException("媒体工具启动失败");
        try
        {
            child.StandardInput.Close();
            var drain = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            using var output = new MemoryStream();
            var buffer = new byte[65536];
            while (await child.StandardOutput.BaseStream.ReadAsync(buffer, token) is int count && count > 0)
            {
                if (output.Length + count > maxBytes)
                {
                    throw new IOException("媒体分段过大");
                }
                output.Write(buffer, 0, count);
            }
            await child.WaitForExitAsync(token);
            await drain;
            if (child.ExitCode != 0 || output.Length == 0)
            {
                throw new IOException("媒体格式无法转换");
            }
            return output.ToArray();
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new IOException("媒体处理超时");
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(true);
                await child.WaitForExitAsync();
            }
        }
    }

    internal static async Task<MediaTracks> Inspect(FileInfo file, CancellationToken cancel)
    {
        byte[] json = await Run("ffprobe", ["-v", "error", .. InputOptions, "-show_entries",
            "format=duration:stream=codec_type,codec_name,width,height,pix_fmt:stream_disposition=attached_pic,default:stream_tags=language,title",
            "-of", "json", "-i", file.FullName],
            262144, 12, cancel);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.GetProperty("format").TryGetProperty("duration", out var duration) ||
            !double.TryParse(duration.GetString(), CultureInfo.InvariantCulture, out double length) ||
            !double.IsFinite(length) || length is <= 0 or > 86400)
        {
            throw new IOException("媒体时长无效");
        }
        return MediaTracks.Parse(file, length, root.GetProperty("streams"), cancel);
    }

    internal static async Task<MediaPlan> Plan(string path, MediaTracks tracks, int height, int audio, bool force,
        MediaTrack? subtitle, CancellationToken cancel, int subtitleOffsetMs = 0)
    {
        double length = tracks.Length;
        if (tracks.Height > 0 && !force && subtitle == null && tracks.Video == "h264" &&
            tracks.Height <= height && tracks.Yuv420)
        {
            var keys = await Keyframes(path, length, cancel);
            if (keys != null)
            {
                bool copy = tracks.Audio.Length == 0 || tracks.Audio[audio].Codec == "aac";
                return new(copy ? "remux" : "audio", height, tracks.Audio.Length == 0 ? -1 : audio, keys, tracks.Video);
            }
        }
        var points = Enumerable.Range(0, (int)Math.Ceiling(length / 6)).Select(i => i * 6.0).Append(length).ToArray();
        return new(tracks.Height > 0 ? "video" : "audio", height, tracks.Audio.Length == 0 ? -1 : audio, points, tracks.Video)
        {
            Subtitle = subtitle,
            SubtitleOffsetMs = subtitleOffsetMs,
            SourceWidth = tracks.Width,
            SourceHeight = tracks.Height,
            CudaCandidate = tracks.Height > height && tracks.Yuv420 && tracks.Video is "h264" or "hevc" or "vp9" or "av1",
            Captions = subtitle == null || subtitle.Bitmap ? null : await ExtractCaptions(path, subtitle, cancel)
        };
    }

    private static Task<byte[]> ExtractCaptions(string path, MediaTrack track, CancellationToken cancel)
    {
        if (!track.Current())
        {
            throw new IOException("字幕已更改");
        }
        string[] input = track.Sidecar is FileInfo sidecar
            ? ["-protocol_whitelist", "file", "-f", track.Codec, "-i", sidecar.FullName, "-map", "0:s:0"]
            : [.. InputOptions, "-i", path, "-map", $"0:s:{track.Index}"];
        return Run("ffmpeg", ["-nostdin", "-v", "error", .. input, "-c:s", "ass", "-f", "ass", "pipe:1"],
            MediaTracks.CaptionLimit, 20, cancel);
    }

    private static async Task<double[]?> Keyframes(string path, double length, CancellationToken cancel)
    {
        try
        {
            var data = await Run("ffprobe", ["-v", "error", .. InputOptions, "-select_streams", "V:0", "-skip_frame", "nokey",
                "-show_entries", "frame=best_effort_timestamp_time", "-of", "csv=p=0", "-i", path], 1024 * 1024, 4, cancel);
            var points = new List<double> { 0 };
            foreach (string line in Encoding.UTF8.GetString(data).Split('\n'))
            {
                if (double.TryParse(line.Split(',')[0], CultureInfo.InvariantCulture, out var at) &&
                    at >= points[^1] + 5 && at < length - 0.25)
                {
                    points.Add(at);
                }
            }
            points.Add(length);
            return points.Zip(points.Skip(1), (a, b) => b - a).All(d => d <= 12) ? points.ToArray() : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string Seconds(double value) => value.ToString("F6", CultureInfo.InvariantCulture);

    // 第二路仅解码所选图形字幕。预读可找回段首已在显示的图形，不需要解码前面的整段视频。
    private static void BitmapInput(List<string> args, string path, MediaPlan plan, double time, double duration, string scale)
    {
        double seek = Math.Max(0, time - 60);
        double lead = Math.Max(0, time - seek);
        double delay = Math.Max(0, -time);
        args.AddRange(InputOptions);
        args.AddRange(["-ss", Seconds(seek), "-t", Seconds(lead + duration + 2), "-an", "-vn", "-dn",
            "-i", path, "-filter_complex_threads", "2", "-filter_complex",
            $"[0:V:0]setpts=PTS+{Seconds(lead)}/TB[base];" +
            $"[1:s:{plan.Subtitle!.Index}]setpts=PTS+{Seconds(delay)}/TB,scale={plan.SourceWidth}:{plan.SourceHeight}[sub];" +
            $"[base][sub]overlay=eof_action=pass:repeatlast=0,setpts=PTS-{Seconds(lead)}/TB,scale={scale},format=yuv420p[out]",
            "-map", "[out]"]);
    }

    internal static async Task<(byte[] Data, string Encoder)> Segment(string path, MediaPlan plan, int index, string engine, CancellationToken cancel)
    {
        bool encode = plan.Mode == "video";
        string scale = $"w='min(iw,{plan.Height * 16 / 9})':h='min(ih,{plan.Height})':force_original_aspect_ratio=decrease:force_divisible_by=2";
        double start = plan.Points[index];
        double duration = plan.Points[index + 1] - start;
        double time = start - plan.SubtitleOffsetMs / 1000.0;
        bool bitmap = plan.Subtitle?.Bitmap == true && time + duration > 0 && time < plan.Points[^1];
        var args = new List<string> { "-nostdin", "-v", "error", "-filter_threads", "2" };
        args.AddRange(InputOptions);
        args.AddRange(["-ss", Seconds(start), "-i", path]);
        if (bitmap)
        {
            BitmapInput(args, path, plan, time, duration, scale);
        }
        else
        {
            args.AddRange(["-map", "0:V:0?"]);
        }
        args.AddRange(["-t", Seconds(duration), "-sn", "-dn", "-map_metadata", "-1"]);
        if (plan.Audio >= 0)
        {
            args.AddRange(["-map", $"0:a:{plan.Audio}"]);
        }
        string overlay = "";
        if (encode)
        {
            int rate = plan.Height switch { 480 => 1400, 720 => 3000, _ => 5500 };
            // 字幕使用原片时间轴，叠加后恢复为从零起算的独立分段。
            if (plan.Captions != null)
            {
                overlay = $",setpts=PTS+({Seconds(time)})/TB,ass=filename=overlay.ass,setpts=PTS-({Seconds(time)})/TB";
            }
            args.AddRange(["-b:v", $"{rate}k", "-maxrate", $"{rate * 2}k", "-bufsize", $"{rate * 2}k", "-threads:v", "3"]);
        }
        args.AddRange(["-c:a", plan.Mode == "remux" ? "copy" : "aac", "-b:a", "160k", "-ac", "2", "-ar", "48000",
            "-muxdelay", "0", "-f", "mpegts"]);
        string? work = null;
        Task<byte[]> Render(string encoder, bool cuda = false)
        {
            var options = new List<string>(args);
            if (encode && !bitmap)
            {
                string filter = $"scale={scale}{overlay},format=yuv420p";
                if (cuda)
                {
                    options.InsertRange(0, ["-hwaccel", "cuda", "-hwaccel_output_format", "cuda"]);
                    filter = $"scale_cuda={scale}:format=nv12:interp_algo=bilinear";
                    if (overlay != "")
                    {
                        filter += $",hwdownload,format=nv12,format=yuv420p{overlay}";
                    }
                }
                options.AddRange(["-vf", filter]);
            }
            options.AddRange(["-c:v", encoder]);
            if (encoder == "libx264")
            {
                options.AddRange(["-preset", "veryfast"]);
            }
            options.Add("pipe:1");
            return Run("ffmpeg", options, 32 * 1024 * 1024, 30, cancel, work);
        }
        if (!encode)
        {
            return (await Render("copy"), plan.Mode == "remux" ? "copy" : "AAC");
        }
        try
        {
            if (plan.Captions != null)
            {
                work = Path.Combine(AppPaths.ConfigDirectory, "captions-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(work);
                await File.WriteAllBytesAsync(Path.Combine(work, "overlay.ass"), plan.Captions, cancel);
            }
            if (engine is not "cpu")
            {
                if (!bitmap && plan.CudaCandidate && engine is "auto" or "nvidia")
                {
                    try
                    {
                        return (await Render("h264_nvenc", true), "NVDEC + CUDA + NVENC");
                    }
                    catch (IOException)
                    {
                        cancel.ThrowIfCancellationRequested();
                    }
                }
                string hardware = engine switch { "intel" => "h264_qsv", "amd" => "h264_amf", _ => "h264_nvenc" };
                try
                {
                    return (await Render(hardware), hardware);
                }
                catch (IOException)
                {
                    cancel.ThrowIfCancellationRequested();
                }
            }
            return (await Render("libx264"), "libx264");
        }
        finally
        {
            if (work != null && Directory.Exists(work))
            {
                File.Delete(Path.Combine(work, "overlay.ass"));
                Directory.Delete(work);
            }
        }
    }
}
