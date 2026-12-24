using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LanFileServer.Tests;

public sealed partial class CoreBehaviorTests
{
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
        foreach (string ext in new[] { "mkv", "aiff" })
        {
            var gen = new ProcessStartInfo(MediaTools.Tool("ffmpeg")) { UseShellExecute = false, CreateNoWindow = true };
            string[] settings = ext == "mkv" ? ["testsrc2=size=320x180:rate=24", "-c:v", "libx264", "-g", "24"] :
                ["anullsrc=r=48000:cl=stereo", "-c:a", "pcm_s16be"];
            foreach (string param in new[] { "-v", "error", "-f", "lavfi", "-i" }.Concat(settings).Append("-t").Append("16")
                .Append(Path.Combine(temp.Data, $"样片 #1+2.{ext}")))
            {
                gen.ArgumentList.Add(param);
            }
            using var child = Process.Start(gen)!;
            await child.WaitForExitAsync();
            Assert.Equal(0, child.ExitCode);
        }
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
