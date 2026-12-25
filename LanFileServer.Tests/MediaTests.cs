using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace LanFileServer.Tests;

public sealed partial class CoreBehaviorTests
{
    [Theory]
    [InlineData("video.mkv")]
    [InlineData("sound.flac")]
    [InlineData("photo.heic")]
    [InlineData("slides.pptx")]
    [InlineData("report.pdf")]
    [InlineData("table.xlsx")]
    [InlineData("letter.doc")]
    public async Task OriginalPreview_NeverReencodesOrStartsConverters(string name)
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var root = store.AddRoot(new AddRootRequest { Path = temp.Data });
        var bytes = new byte[8193];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(Path.Combine(temp.Data, name), bytes);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        var caps = (await http.GetFromJsonAsync<JsonElement>("/api/device")).GetProperty("capabilities");
        foreach (var key in new[] { "mediaHls", "mediaTracks", "thumbnails" })
        {
            Assert.False(caps.GetProperty(key).GetBoolean());
        }
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        string query = $"?rootId={root.Id}&path=/{name}";
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/api/media/start" + query, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotImplemented, (await http.GetAsync("/api/thumbnail" + query)).StatusCode);
        Assert.Equal(bytes, await http.GetByteArrayAsync("/api/stream" + query));
        http.DefaultRequestHeaders.Range = new(4000, 4098);
        Assert.Equal(bytes[4000..4099], await http.GetByteArrayAsync("/api/stream" + query));
    }
}
