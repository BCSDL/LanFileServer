using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LanFileServer.Tests;

public sealed partial class CoreBehaviorTests
{
    private static async Task<byte[]> MediaCommand(string tool, params string[] args)
    {
        var settings = new ProcessStartInfo(MediaTools.Tool(tool))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        foreach (var arg in args)
        {
            settings.ArgumentList.Add(arg);
        }
        using var process = Process.Start(settings)!;
        using var buffer = new MemoryStream();
        await process.StandardOutput.BaseStream.CopyToAsync(buffer);
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return buffer.ToArray();
    }

    // 生成一条 320x180 的 PGS 测试轨：4 到 10 秒显示白色条块，覆盖分段边界。
    private static void WriteBitmapSample(string path)
    {
        using var file = File.Create(path);
        void Packet(int second, byte type, byte[] bytes)
        {
            int pts = second * 90000;
            file.Write([0x50, 0x47, (byte)(pts >> 24), (byte)(pts >> 16), (byte)(pts >> 8), (byte)pts,
                0, 0, 0, 0, type, (byte)(bytes.Length >> 8), (byte)bytes.Length]);
            file.Write(bytes);
        }
        Packet(4, 0x16, [1, 64, 0, 180, 0x20, 0, 0, 0x80, 0, 0, 1, 0, 1, 0, 0, 0, 120, 0, 140]);
        Packet(4, 0x17, [1, 0, 0, 120, 0, 140, 0, 48, 0, 12]);
        Packet(4, 0x14, [0, 0, 0, 16, 128, 128, 0, 1, 235, 128, 128, 255]);
        byte[] rows = Enumerable.Range(0, 12).SelectMany(_ => new byte[] { 0, 0xb0, 1, 0, 0 }).ToArray();
        Packet(4, 0x15, [0, 1, 0, 0xc0, 0, 0, 64, 0, 48, 0, 12, .. rows]);
        Packet(4, 0x80, []);
        Packet(10, 0x16, [1, 64, 0, 180, 0x20, 0, 1, 0, 0, 0, 0]);
        Packet(10, 0x80, []);
    }

    private static async Task<string> TrackSample(string directory)
    {
        string path = Path.Combine(directory, "样片 #1+2.mkv");
        string captions = Path.ChangeExtension(path, "zh.srt");
        string bitmap = Path.Combine(directory, "synthetic.sup");
        WriteBitmapSample(bitmap);
        File.WriteAllText(captions, "1\n00:00:04,000 --> 00:00:10,000\nCROSS SEGMENT\n\n");
        await MediaCommand("ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=black:s=320x180:r=24",
            "-f", "lavfi", "-i", "anullsrc=r=48000:cl=mono", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-f", "srt", "-i", captions, "-itsoffset", "4", "-f", "sup", "-i", bitmap,
            "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
            "-c:v", "libx264", "-g", "24", "-c:a", "aac", "-metadata:s:a:0", "language=eng",
            "-metadata:s:a:1", "language=zho", "-c:s:0", "srt", "-c:s:1", "copy", "-t", "16", path);
        File.WriteAllText(captions, "1\n00:00:11,000 --> 00:00:15,000\nEXTERNAL\n\n");
        File.WriteAllText(Path.Combine(directory, "other.srt"), "not a matching file");
        return path;
    }

    [Fact]
    public async Task Media_TracksAudioAndCaptionTiming()
    {
        if (!MediaTools.Available)
        {
            Assert.NotEqual("1", Environment.GetEnvironmentVariable("LFS_REQUIRE_MEDIA"));
            return;
        }
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "samples" });
        var path = await TrackSample(temp.Data);
        var times = await MediaCommand("ffprobe", "-v", "error", "-select_streams", "s:1",
            "-show_entries", "packet=pts_time", "-of", "csv=p=0", path);
        var stamps = System.Text.Encoding.ASCII.GetString(times).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => double.Parse(v, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.InRange(stamps.First(), 3.9, 4.1);
        Assert.InRange(stamps.Last(), 9.9, 10.1);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        string query = $"?rootId={root.Id}&path={Uri.EscapeDataString("/" + Path.GetFileName(path))}";
        string start = "/api/media/start" + query;
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/media/tracks" + query)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        (await http.PutAsJsonAsync("/api/admin/media", new { enabled = true, height = 720, engine = "cpu" })).EnsureSuccessStatusCode();
        var list = await http.GetFromJsonAsync<JsonElement>("/api/media/tracks" + query);
        Assert.Equal(2, list.GetProperty("audio").GetArrayLength());
        Assert.Contains("zho", list.GetProperty("audio")[1].GetProperty("label").GetString());
        var captions = list.GetProperty("subtitles");
        Assert.Equal(30000, list.GetProperty("subtitleOffsetLimitMs").GetInt32());
        Assert.Equal(3, captions.GetArrayLength());
        Assert.Equal("s0", captions[0].GetProperty("id").GetString());
        Assert.Contains("PGS", captions[1].GetProperty("label").GetString());
        string external = captions[2].GetProperty("id").GetString()!;
        Assert.StartsWith("f", external);
        Assert.False(captions[2].TryGetProperty("sidecar", out _));
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(start + "&subtitle=s0", null)).StatusCode);
        start += "&revision=" + list.GetProperty("revision").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(start + "&subtitle=other.srt", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(start + "&audio=2", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(start + "&subtitleOffsetMs=100", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(start + "&subtitle=s1&subtitleOffsetMs=-30001", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsync(start + "&subtitle=s1&subtitleOffsetMs=30001", null)).StatusCode);
        async Task<string> Open(int audio, string caption, int shift = 0)
        {
            using var response = await http.PostAsync(start + $"&audio={audio}&subtitle={caption}&subtitleOffsetMs={shift}", null);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(audio, result.GetProperty("audio").GetInt32());
            Assert.Equal(caption, result.GetProperty("subtitle").GetString());
            Assert.Equal(shift, result.GetProperty("subtitleOffsetMs").GetInt32());
            Assert.Equal(caption == "" ? "remux" : "video", result.GetProperty("mode").GetString());
            return "/api/media/" + result.GetProperty("id").GetString();
        }
        var ts = Path.Combine(temp.Data, "output.ts");
        for (int i = 0; i <= 1; i++)
        {
            var url = await Open(i, "");
            File.WriteAllBytes(ts, await http.GetByteArrayAsync(url + "/0.ts"));
            var probe = await MediaCommand("ffprobe", "-v", "error", "-select_streams", "a:0", "-show_entries",
                "stream=channels", "-of", "json", ts);
            using var doc = JsonDocument.Parse(probe);
            Assert.Equal(i + 1, doc.RootElement.GetProperty("streams")[0].GetProperty("channels").GetInt32());
            (await http.DeleteAsync(url)).EnsureSuccessStatusCode();
        }
        async Task<bool> Lit(string url, int part, int offset)
        {
            File.WriteAllBytes(ts, await http.GetByteArrayAsync($"{url}/{part}.ts"));
            var frame = await MediaCommand("ffmpeg", "-v", "error", "-i", ts, "-ss", offset.ToString(),
                "-frames:v", "1", "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1");
            Assert.Equal(320 * 180, frame.Length);
            return frame.Count(p => p > 100) > 10;
        }
        var embedded = await Open(1, "s0");
        Assert.True(await Lit(embedded, 1, 2));
        Assert.False(await Lit(embedded, 1, 5));
        Assert.True(await Lit(embedded, 0, 5));
        Assert.False(await Lit(embedded, 0, 1));
        (await http.DeleteAsync(embedded)).EnsureSuccessStatusCode();
        foreach (var id in new[] { "s1", "s0" })
        {
            var late = await Open(1, id, 2000);
            Assert.True(await Lit(late, 1, 5), $"Delayed {id} missing at 11s");
            Assert.False(await Lit(late, 0, 5), $"Delayed {id} visible at 5s");
            Assert.False(await Lit(late, 2, 1), $"Delayed {id} visible at 13s");
            (await http.DeleteAsync(late)).EnsureSuccessStatusCode();
            var early = await Open(1, id, -2000);
            Assert.True(await Lit(early, 1, 1), $"Early {id} missing at 7s");
            Assert.True(await Lit(early, 0, 3), $"Early {id} missing at 3s");
            Assert.False(await Lit(early, 1, 3), $"Early {id} visible at 9s");
            (await http.DeleteAsync(early)).EnsureSuccessStatusCode();
        }
        var sidecar = await Open(1, external);
        Assert.True(await Lit(sidecar, 2, 1));
        Assert.False(await Lit(sidecar, 1, 2));
        var beyond = await Open(1, "s1", 30000);
        Assert.False(await Lit(beyond, 1, 2));
        (await http.DeleteAsync(beyond)).EnsureSuccessStatusCode();
        var before = await Open(1, "s1", -30000);
        Assert.False(await Lit(before, 0, 2));
        (await http.DeleteAsync(before)).EnsureSuccessStatusCode();
        File.Delete(Path.ChangeExtension(path, "zh.srt"));
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync(sidecar + "/2.ts")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync(start + "&subtitle=" + external, null)).StatusCode);
        Assert.Empty(Directory.GetDirectories(AppPaths.ConfigDirectory, "captions-*"));
    }

    [Fact]
    public async Task Media_BitmapSeekAndClear()
    {
        if (!MediaTools.Available)
        {
            Assert.NotEqual("1", Environment.GetEnvironmentVariable("LFS_REQUIRE_MEDIA"));
            return;
        }
        using var temp = new TransferDirectory();
        var path = await TrackSample(temp.Data);
        var sample = Path.Combine(temp.Data, "late.mkv");
        await MediaCommand("ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=black:s=320x180:r=24",
            "-itsoffset", "66", "-fix_sub_duration", "-i", path, "-map", "0:v", "-map", "1:s:1", "-map", "1:s:1",
            "-map", "1:s:1", "-c:v", "libx264", "-g", "24", "-c:s:0", "dvdsub", "-c:s:1", "dvbsub", "-c:s:2", "copy",
            "-t", "90", sample);
        var tracks = await MediaTools.Inspect(new FileInfo(sample), default);
        Assert.Equal(3, tracks.Subtitles.Length);
        foreach (var track in tracks.Subtitles)
        {
            Assert.True(track.Bitmap);
            var plan = await MediaTools.Plan(sample, tracks, 480, 0, false, track, default);
            Assert.Null(plan.Captions);
            var segment = await MediaTools.Segment(sample, plan, 12, "cpu", default);
            string ts = Path.Combine(temp.Data, "bitmap.ts");
            File.WriteAllBytes(ts, segment.Data);
            var frames = await MediaCommand("ffmpeg", "-v", "error", "-i", ts, "-vf", "fps=1", "-pix_fmt",
                "gray", "-f", "rawvideo", "pipe:1");
            const int frameSize = 320 * 180;
            Assert.Equal(6 * frameSize, frames.Length);
            Assert.True(frames.Take(frameSize).Count(b => b > 50) > 10, $"Seek failed: {track.Codec}");
            Assert.True(frames.TakeLast(frameSize).All(b => b < 50), $"Clear failed: {track.Codec}");
            var empty = await MediaTools.Segment(sample, plan, 0, "cpu", default);
            Assert.Equal(0x47, empty.Data[0]);
        }
    }

    // 显卡实测需要显式启用，回退软编或仅硬编码均不能冒充完整的 GPU 管线。
    [Fact]
    public async Task Media_NvidiaPipeline()
    {
        if (Environment.GetEnvironmentVariable("LFS_MEDIA_NVIDIA") != "1")
        {
            return;
        }
        using var temp = new TransferDirectory();
        string sample = Path.Combine(temp.Data, "scale.mp4");
        await MediaCommand("ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "color=black:s=1920x1080:r=24",
            "-c:v", "libx264", "-preset", "ultrafast", "-t", "8", sample);
        File.WriteAllText(Path.ChangeExtension(sample, "srt"), "1\n00:00:01,000 --> 00:00:05,000\nGPU\n\n");
        var tracks = await MediaTools.Inspect(new FileInfo(sample), default);
        foreach (var track in new MediaTrack?[] { null, tracks.Subtitles.Single() })
        {
            var plan = await MediaTools.Plan(sample, tracks, 720, 0, false, track, default);
            var segment = await MediaTools.Segment(sample, plan, 0, "auto", default);
            Assert.Equal("NVDEC + CUDA + NVENC", segment.Encoder);
            string ts = Path.Combine(temp.Data, "gpu.ts");
            File.WriteAllBytes(ts, segment.Data);
            var pixels = await MediaCommand("ffmpeg", "-v", "error", "-i", ts, "-ss", "3", "-frames:v", "1",
                "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1");
            Assert.Equal(1280 * 720, pixels.Length);
            Assert.Equal(track != null, pixels.Count(b => b > 100) > 10);
        }
    }

    // 可选联调：只对 USB 反向映射开放临时回环实例，测试包和服务器仅共享合成数据。
    [Fact]
    public async Task Media_AndroidLoopback()
    {
        if (Environment.GetEnvironmentVariable("LFS_MEDIA_ANDROID") != "1")
        {
            return;
        }
        using var temp = new TransferDirectory();
        var first = new ServerStore(AppContext.BaseDirectory);
        var config = first.Snapshot();
        config.SharedRoots = [new SharedRoot { Id = "test", Name = "fixtures", PhysicalPath = temp.Data }];
        config.Clients = [new AuthorizedClient { ClientId = "sample-player", TokenHash = SecurityHelpers.Sha256("sample-only") }];
        File.WriteAllText(first.ConfigPath, JsonSerializer.Serialize(config));
        var store = new ServerStore(AppContext.BaseDirectory);
        await TrackSample(temp.Data);
        await MediaCommand("ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-c:a", "pcm_s16be", "-t", "16", Path.Combine(temp.Data, "样片 #1+2.aiff"));
        await using var app = await StartLoopbackAsync(store);
        int port = new Uri(app.Urls.Single()).Port;
        async Task<string> Adb(params string[] args)
        {
            var cmd = new ProcessStartInfo("adb") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            cmd.ArgumentList.Add("-d");
            foreach (string arg in args)
            {
                cmd.ArgumentList.Add(arg);
            }
            using var command = Process.Start(cmd)!;
            var output = await command.StandardOutput.ReadToEndAsync();
            await command.WaitForExitAsync();
            Assert.Equal(0, command.ExitCode);
            return output;
        }
        Assert.DoesNotContain("tcp:19847", await Adb("reverse", "--list"));
        await Adb("reverse", "tcp:19847", $"tcp:{port}");
        try
        {
            var result = await Adb("shell", "am", "instrument", "-w", "-e", "media", "server", "-e", "testTlsPin",
                store.ListenerCertificate!.FingerprintSha256, "com.jetbrains.kmpapp.queuecheck.test/com.jetbrains.kmpapp.downloads.QueueCheckRunner");
            Assert.Contains("PASS: server segments", result);
        }
        finally
        {
            await Adb("reverse", "--remove", "tcp:19847");
        }
    }

    [Fact]
    public async Task Media_AccessAndSettings()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "samples" });
        temp.Create("list.m3u8", "#EXTM3U");
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        string start = $"/api/media/start?rootId={root.Id}&path=/list.m3u8";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync(start, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/media/id/0.ts")).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsync(start, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PutAsJsonAsync("/api/admin/media", new { engine = "unknown" })).StatusCode);
        (await http.PutAsJsonAsync("/api/admin/media", new { height = 720, engine = "cpu", enabled = false })).EnsureSuccessStatusCode();
        temp.Create("test.mp4", "sample");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http.PostAsync(start.Replace("list.m3u8", "test.mp4"), null)).StatusCode);
        Assert.False((await http.GetFromJsonAsync<JsonElement>("/api/admin/media")).GetProperty("settings").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Media_HttpsSeekStopRevocationAndVersion()
    {
        if (!MediaTools.Available)
        {
            Assert.NotEqual("1", Environment.GetEnvironmentVariable("LFS_REQUIRE_MEDIA"));
            return;
        }
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "samples" });
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var pairing = store.CreatePairRequest(new PairRequest { ClientId = "phone", PairCode = ticket.PairCode });
        var issued = store.ApprovePairRequest(pairing.RequestId, Permissions.ReadOnly)!.IssuedToken;
        await using var app = await StartLoopbackAsync(store);
        using var phone = LoopbackClient(app);
        using var admin = LoopbackClient(app);
        phone.DefaultRequestHeaders.Authorization = new("Bearer", issued);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync("/api/admin/media")).StatusCode);
        (await admin.PutAsJsonAsync("/api/admin/media", new { enabled = true, height = 720, engine = "cpu" })).EnsureSuccessStatusCode();
        string path = Path.Combine(temp.Data, "测试 +#1.mkv");
        var input = new ProcessStartInfo(MediaTools.Tool("ffmpeg")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-v", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24",
            "-t", "13", "-c:v", "libx264", "-g", "24", "-an", path })
        {
            input.ArgumentList.Add(arg);
        }
        using var process = Process.Start(input)!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        async Task<string> Open(bool force)
        {
            var response = await phone.PostAsync($"/api/media/start?rootId={root.Id}&path={Uri.EscapeDataString("/测试 +#1.mkv")}&force={force}", null);
            response.EnsureSuccessStatusCode();
            var info = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(force ? "video" : "remux", info.GetProperty("mode").GetString());
            Assert.Equal(-1, info.GetProperty("audio").GetInt32());
            return info.GetProperty("id").GetString()!;
        }
        var id = await Open(false);
        string prefix = $"/api/media/{id}";
        string playlist = await phone.GetStringAsync(prefix + "/index.m3u8");
        Assert.Contains("1.ts", playlist);
        Assert.DoesNotContain(issued!, playlist);
        Assert.DoesNotContain(temp.Data, playlist);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(prefix + "/1.ts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync(prefix + "/10000.ts")).StatusCode);
        var later = await phone.GetByteArrayAsync(prefix + "/1.ts");
        Assert.Equal(0x47, later[0]);
        Assert.Equal(later, await phone.GetByteArrayAsync(prefix + "/1.ts"));
        Assert.True((await phone.GetByteArrayAsync(prefix + "/0.ts")).Length > 188);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync(prefix + "/1.ts")).StatusCode);
        id = await Open(true);
        Assert.Equal(0x47, (await phone.GetByteArrayAsync($"/api/media/{id}/1.ts"))[0]);
        (await admin.DeleteAsync("/api/admin/media/" + id)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await phone.GetAsync($"/api/media/{id}/0.ts")).StatusCode);
        id = await Open(false);
        Assert.True(store.RemoveRoot(root.Id));
        Assert.Equal(HttpStatusCode.Forbidden, (await phone.GetAsync($"/api/media/{id}/0.ts")).StatusCode);
        Assert.True(store.RemoveClient("phone"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync($"/api/media/{id}/index.m3u8")).StatusCode);
    }
}
