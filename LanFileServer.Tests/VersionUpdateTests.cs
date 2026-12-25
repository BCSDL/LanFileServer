using System.Net;
using System.Net.Http.Json;
using System.Text;

namespace LanFileServer.Tests;

public sealed partial class CoreBehaviorTests
{
    [Fact]
    public async Task Updates_OnlyAdminsCanChangeChannelOrCheck()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        await using var app = await StartLoopbackAsync(store);
        using var http = LoopbackClient(app);
        var choice = new UpdateChoice(false, "https://example.org/edition.json");
        const string path = "/api/admin/updates";
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync(path, choice)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsync(path + "/check?manual=true", null)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", store.AdminToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await http.PostAsJsonAsync(path, choice with { Channel = "http://example.org" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsJsonAsync(path, choice)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync(path + "/check?manual=false", null)).StatusCode);
        var info = await http.GetFromJsonAsync<System.Text.Json.JsonElement>(path);
        Assert.Equal(VersionPreferences.Current, info.GetProperty("current").GetString());
        Assert.Equal(choice.Channel, info.GetProperty("channel").GetString());
        Assert.False(info.GetProperty("enabled").GetBoolean());
        var stored = new ServerStore(AppContext.BaseDirectory).UpdatePreferences();
        Assert.Equal(choice.Channel, stored.Channel);
        Assert.Null(stored.LastCheck);
    }

    [Fact]
    public async Task Updates_OptInSkipManualRetryAndIgnoreLateResponse()
    {
        using var temp = new TransferDirectory();
        var store = new ServerStore(AppContext.BaseDirectory);
        var count = 0;
        Task<VersionPreferences> Fake(VersionPreferences source, CancellationToken ct)
        {
            count++;
            return Task.FromResult(ReleaseFeed.Parse(source, """{"tag_name":"v3.10.0"}"""u8.ToArray()));
        }

        await store.CheckVersionAsync(false, default, Fake);
        Assert.Equal(0, count);
        store.SetUpdates(new(true, ""));
        var first = await store.CheckVersionAsync(false, default, Fake);
        Assert.True(first.Available);
        Assert.True((first with { Skipped = "3.9.9" }).Available);
        Assert.False(first.Due(first.LastCheck!.Value.AddHours(23)));
        Assert.True(first.Due(first.LastCheck.Value.AddHours(24)));
        Assert.False(store.SetUpdates(new(true, "", "3.10.0"))!.Available);
        Assert.False((await store.CheckVersionAsync(false, default, Fake)).Available);
        Assert.Equal(1, count);
        Assert.True((await store.CheckVersionAsync(true, default, Fake)).Available);
        var slow = new TaskCompletionSource<VersionPreferences>();
        var pending = store.CheckVersionAsync(true, default, (_, _) => slow.Task);
        var changed = store.SetUpdates(new(false, "https://example.org/new"));
        slow.SetResult(first);
        Assert.Equal(changed, await pending);
        var failure = await store.CheckVersionAsync(true, default, (_, _) => throw new HttpRequestException());
        Assert.True(failure.Failed);
        Assert.False(failure.Available);
        Assert.Equal(changed!.Channel, failure.Channel);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:192.168.1.1")]
    [InlineData("172.31.255.255")]
    [InlineData("100.64.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("fc00::1")]
    [InlineData("fe80::f")]
    public void Updates_RejectNonPublicAddresses(string ip) =>
        Assert.False(ReleaseFeed.PublicAddress(IPAddress.Parse(ip)));

    [Fact]
    public void Updates_StableNoticesRequireSameHttpsOrigin()
    {
        var source = new VersionPreferences(Channel: "https://example.org/feed.json");
        Assert.True(ReleaseFeed.PublicAddress(IPAddress.Parse("1.1.1.1")));
        Assert.True(ReleaseFeed.PublicAddress(IPAddress.Parse("2606:4700:4700::1111")));
        Assert.False(ReleaseFeed.IsFeed("https://user@example.org"));
        Assert.False(ReleaseFeed.IsFeed("https://example.org:444/feed"));
        Assert.False(ReleaseFeed.IsFeed("https://example.org/feed?token=x"));
        Assert.False(ReleaseFeed.IsFeed("https://127.0.0.1/feed"));
        const string json = """{"version":"3.10.0","url":"https://example.org/releases"}""";
        Assert.True(ReleaseFeed.Parse(source, Encoding.UTF8.GetBytes(json)).Available);
        Assert.Throws<InvalidDataException>(() => ReleaseFeed.Parse(source, Encoding.UTF8.GetBytes(json.Replace("example.org", "other.org"))));
        Assert.Throws<InvalidDataException>(() => ReleaseFeed.Parse(source, Encoding.UTF8.GetBytes(json.Replace("3.10.0", "4.0.0-beta"))));
        Assert.Throws<InvalidDataException>(() => ReleaseFeed.Parse(source, new byte[131073]));
    }
}
