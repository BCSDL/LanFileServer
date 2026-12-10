using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LanFileServer.Tests;

// 与配置测试共用一个 xUnit 类，避免并行改动进程级配置目录。
public sealed partial class CoreBehaviorTests
{
    [Fact]
    public async Task InterruptedUpload_PreservesOriginalAndRemovesStagingFile()
    {
        using var temp = new TransferDirectory();
        string target = temp.Create("old result.txt", "old");
        await using var source = new BrokenUpload();
        await Assert.ThrowsAsync<IOException>(() => FileAccessHelpers.SaveUploadAsync(source, target, default));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Single(Directory.GetFiles(temp.Data));
    }

    [Fact]
    public async Task Archive_PreservesEmptyFoldersAndDistinctRootsWithSameName()
    {
        using var temp = new TransferDirectory();
        var zip = new ZipDownload(default);
        foreach (string id in new[] { "one", "two" })
        {
            string directory = Path.Combine(temp.Data, id);
            Directory.CreateDirectory(Path.Combine(directory, "empty"));
            File.WriteAllText(Path.Combine(directory, "result.txt"), id);
            File.WriteAllText(Path.Combine(directory, $".lfs-{Guid.NewGuid():N}.part"), "unfinished");
            var root = new SharedRoot { PhysicalPath = directory, Id = id, Name = "报告" };
            Assert.True(zip.Add(directory, "/", root));
            Assert.True(zip.Add(Path.Combine(directory, "result.txt"), "result.txt", root));
        }
        using var output = new MemoryStream();
        await zip.WriteAsync(output);
        output.Position = 0;
        using var archive = new ZipArchive(output, ZipArchiveMode.Read);
        Assert.Equal(6, archive.Entries.Count);
        Assert.NotNull(archive.GetEntry("报告/empty/"));
        Assert.NotNull(archive.GetEntry("报告 (2)/result.txt"));
    }

    [Fact]
    public async Task ShareSelection_DownloadsOnlyCheckedFilesAndConsumesOneUse()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var share = store.CreateTempShareForPaths(
            [temp.Create("一 号.txt", "first"), temp.Create("two.txt", "second"), temp.Create("3.png", "third")],
            null, 10, maxDownloads: 1);
        await using var app = await StartLoopbackAsync(store);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        string url = $"/share/{share.Id}/download-selected?key={share.Key}";
        using var invalid = await http.PostAsync(url, Selection("0", "99"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0, share.DownloadCount);
        using var valid = await http.PostAsync(url, Selection("2", "0", "2"));
        valid.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", valid.Content.Headers.ContentType?.MediaType);
        using var zip = new ZipArchive(await valid.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(["01-一 号.txt", "03-3.png"], zip.Entries.Select(entry => entry.FullName));
        using var reader = new StreamReader(zip.Entries[0].Open());
        Assert.Equal("first", await reader.ReadToEndAsync());
        Assert.Equal(1, share.DownloadCount);
        using var repeat = await http.PostAsync(url, Selection("1"));
        Assert.Equal(HttpStatusCode.NotFound, repeat.StatusCode);

        static FormUrlEncodedContent Selection(params string[] ids) =>
            new(ids.Select(id => KeyValuePair.Create("item", id)));
    }

    [Fact]
    public async Task Archive_StreamsLargeFileAcrossMultipleBuffersWithoutChangingBytes()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        byte[] data = new byte[2 * 1024 * 1024 + 17];
        new Random(42).NextBytes(data);
        string path = Path.Combine(temp.Data, "scan.png");
        await File.WriteAllBytesAsync(path, data);
        var share = store.CreateTempShareForPaths([path, temp.Create("last.txt", "last")], "reports", 10);
        await using var app = await StartLoopbackAsync(store);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var result = await http.GetAsync($"/share/{share.Id}/download-all?key={share.Key}");
        result.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(await result.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(2, zip.Entries.Count);
        var entry = zip.GetEntry("01-scan.png")!;
        Assert.Equal(entry.Length, entry.CompressedLength);
        using var received = new MemoryStream();
        await using var stream = entry.Open();
        await stream.CopyToAsync(received);
        Assert.True(data.AsSpan().SequenceEqual(received.ToArray()));
        Assert.Equal(1, share.DownloadCount);
    }

    [Fact]
    public async Task Archive_MissingItemDoesNotChargeOrReturnPartialArchive()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var share = store.CreateTempShareForPaths(
            [temp.Create("present.txt", "text"), Path.Combine(temp.Data, "gone.txt")], "files", 10);
        await using var app = await StartLoopbackAsync(store);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var result = await http.GetAsync($"/share/{share.Id}/download-all?key={share.Key}");
        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
        Assert.Equal(0, share.DownloadCount);
    }

    [Fact]
    public async Task Upload_RejectsDuplicateNamesBeforeReplacingAndSavesEmptyFiles()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data, Name = "reports" });
        string target = temp.Create("old.txt", "original");
        await using var app = await StartLoopbackAsync(store);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        string url = $"/api/upload?rootId={root.Id}";
        using var duplicate = new MultipartFormDataContent
        {
            { new StringContent("one"), "files", "old.txt" },
            { new StringContent("two"), "files", "OLD.txt" }
        };
        using var conflict = await http.PostAsync(url, duplicate);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("original", File.ReadAllText(target));
        using var upload = new MultipartFormDataContent
        {
            { new StringContent("new"), "files", "old.txt" },
            { new StringContent(""), "files", "empty.bin" }
        };
        using var result = await http.PostAsync(url, upload);
        result.EnsureSuccessStatusCode();
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(0, new FileInfo(Path.Combine(temp.Data, "empty.bin")).Length);
        var sorted = await http.GetFromJsonAsync<FileItem[]>($"/api/files?rootId={root.Id}&sort=type&direction=desc");
        Assert.Equal(["old.txt", "empty.bin"], sorted!.Select(file => file.Name));
        using var response = await http.PostAsJsonAsync("/api/download-zip", new { items = sorted });
        response.EnsureSuccessStatusCode();
        using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(2, archive.Entries.Count);
    }

    [Fact]
    public async Task EventStream_EndsWhenClientIsRevoked()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var ticket = store.CreatePairTicket(TimeSpan.FromMinutes(2));
        var request = store.CreatePairRequest(new PairRequest { ClientId = "mobile", PairCode = ticket.PairCode });
        var approved = store.ApprovePairRequest(request.RequestId, Permissions.ReadOnly)!;
        await using var app = await StartLoopbackAsync(store);
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", approved.IssuedToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        Assert.True(store.RemoveClient("mobile"));
        app.Services.GetRequiredService<ServerEventHub>().Publish("device.updated");
        string events = await response.Content.ReadAsStringAsync(timeout.Token);
        Assert.Contains("events.connected", events);
        Assert.Contains("clients.changed", events);
        Assert.DoesNotContain("device.updated", events);
    }

    private static async Task<WebApplication> StartLoopbackAsync(ServerStore store)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddConsole().SetMinimumLevel(LogLevel.Error);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<ServerEventHub>();
        builder.Services.AddDeploymentSecurity(store);
        var app = builder.Build();
        app.UseRouting();
        app.UseDeploymentSecurity(store);
        app.MapLanFileServerEndpoints();
        await app.StartAsync();
        return app;
    }

    private sealed class BrokenUpload : MemoryStream
    {
        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await destination.WriteAsync(new byte[100], cancellationToken);
            throw new IOException("interrupted");
        }
    }

    private sealed class TransferDirectory : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("lfs-transfer-");
        private readonly string? _previous = Environment.GetEnvironmentVariable("LANFILESERVER_CONFIG_DIR");
        public string Data => Path.Combine(_folder.FullName, "data");

        public TransferDirectory()
        {
            Directory.CreateDirectory(Data);
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", _folder.FullName);
        }

        public string Create(string name, string contents)
        {
            string path = Path.Combine(Data, name);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("LANFILESERVER_CONFIG_DIR", _previous);
            _folder.Delete(recursive: true);
        }
    }
}
